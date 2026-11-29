"""Mach-O inspection and load-command editing without Apple command-line tools."""

from __future__ import annotations

import struct


THIN = {b"\xce\xfa\xed\xfe": ("<", False), b"\xcf\xfa\xed\xfe": ("<", True),
        b"\xfe\xed\xfa\xce": (">", False), b"\xfe\xed\xfa\xcf": (">", True)}
FAT = {b"\xca\xfe\xba\xbe": (">", False), b"\xbe\xba\xfe\xca": ("<", False),
       b"\xca\xfe\xba\xbf": (">", True), b"\xbf\xba\xfe\xca": ("<", True)}
LOADS = (12, 0x80000018, 0x8000001F, 0x80000023)
ARM64 = 0x0100000C


def is_macho(data):
    return bytes(data[:4]) in THIN or bytes(data[:4]) in FAT


def slices(data):
    magic = bytes(data[:4])
    entries = [(0, len(data), None)]
    if magic in FAT:
        endian, wide = FAT[magic]
        if len(data) < 8:
            raise ValueError("FAT header is truncated")
        count = struct.unpack_from(endian + "I", data, 4)[0]
        stride = 32 if wide else 20
        table_end = 8 + count * stride
        if not 0 < count <= 128 or table_end > len(data):
            raise ValueError("Invalid FAT architecture table")
        entries = []
        for index in range(count):
            cpu, subtype, offset, size, align, *_ = struct.unpack_from(
                endian + ("IIQQII" if wide else "IIIII"), data, 8 + index * stride)
            if (offset < table_end or size < 28 or size > len(data) - offset
                    or align > 31 or offset % (1 << align)):
                raise ValueError("Invalid FAT slice range/alignment")
            if any(offset < other + length and other < offset + size for other, length, _ in entries):
                raise ValueError("Overlapping FAT slices")
            entries.append((offset, size, (cpu, subtype)))
    elif magic not in THIN:
        raise ValueError("Not a Mach-O image")
    result = []
    identities = set()
    for offset, size, identity in entries:
        format_info = THIN.get(bytes(data[offset:offset + 4]))
        if format_info is None:
            raise ValueError("Unsupported or truncated FAT slice")
        endian, wide = format_info
        header = 32 if wide else 28
        if size < header:
            raise ValueError("Mach-O header is truncated")
        _, cpu, subtype, kind, count, command_size, *_ = struct.unpack_from(
            endian + ("8I" if wide else "7I"), data, offset)
        if identity is not None and identity != (cpu, subtype):
            raise ValueError("FAT identity disagrees with slice header")
        if (cpu, subtype) in identities:
            raise ValueError("Duplicate architecture")
        identities.add((cpu, subtype))
        if command_size > size - header or count > command_size // 8:
            raise ValueError("Invalid load-command range")
        position = offset + header
        end = position + command_size
        commands = []
        encryption = []
        for _ in range(count):
            if position + 8 > end:
                raise ValueError("Truncated load command")
            command, length = struct.unpack_from(endian + "II", data, position)
            if length < 8 or length % (8 if wide else 4) or position + length > end:
                raise ValueError("Invalid load-command length")
            commands.append((command, position, length))
            if command in (0x21, 0x2C):
                if length < (24 if command == 0x2C else 20):
                    raise ValueError("Truncated encryption command")
                cryptoff, cryptsize, cryptid = struct.unpack_from(endian + "III", data, position + 8)
                if cryptoff > size or cryptsize > size - cryptoff:
                    raise ValueError("Encryption range exceeds slice")
                if cryptid and not cryptsize:
                    raise ValueError("Encrypted slice has an empty encryption range")
                encryption.append(dict(cryptoff=cryptoff, cryptsize=cryptsize, cryptid=cryptid))
            position += length
        if position != end or len(encryption) > 1:
            raise ValueError("Load-command size mismatch or duplicate encryption commands")
        architecture = {ARM64: "arm64e" if subtype & 0xFFFFFF == 2 else "arm64",
                        12: "arm", 7: "i386", 0x01000007: "x86_64", 0x0200000C: "arm64_32"}.get(cpu, f"cpu-0x{cpu:x}")
        result.append(dict(offset=offset, size=size, cpu=cpu, subtype=subtype, kind=kind,
                           endian=endian, wide=wide, header=header, count=count,
                           command_size=command_size, commands=commands, encryption=encryption,
                           architecture=architecture))
    return result


def dylib_name(data, item, position, length):
    if length < 24:
        raise ValueError("Truncated dylib command")
    start = struct.unpack_from(item["endian"] + "I", data, position + 8)[0]
    content = bytes(data[position + start:position + length])
    if start < 24 or start >= length or b"\0" not in content:
        raise ValueError("Invalid dylib path")
    return content.split(b"\0", 1)[0].decode("utf-8")


def validate_ios(data, kind):
    images = slices(data)
    for item in images:
        if item["cpu"] != ARM64 or item["kind"] != kind or item["endian"] != "<" or not item["wide"]:
            raise ValueError("Injection requires iOS arm64/arm64e executable or dylib slices")
        if any(value["cryptid"] for value in item["encryption"]):
            raise ValueError("不能注入加密的 Mach-O；请先导出并校验脱壳 IPA")
        for command, position, length in item["commands"]:
            if command == 0x32 and (length < 24 or struct.unpack_from("<I", data, position + 8)[0] != 2):
                raise ValueError("Injection requires iOS device code, not macOS/simulator/watchOS")
            if command in (0x24, 0x2F, 0x30):
                raise ValueError("Non-iOS platform load command")
    return images


def payload_offset(data, item):
    offsets = []
    for command, position, length in item["commands"]:
        if command == 0x19:
            if length < 72:
                raise ValueError("Truncated segment")
            fileoff, filesize = struct.unpack_from("<QQ", data, position + 40)
            if filesize and fileoff:
                offsets.append(fileoff)
            count = struct.unpack_from("<I", data, position + 64)[0]
            if count > (length - 72) // 80:
                raise ValueError("Truncated section table")
            for index in range(count):
                section = position + 72 + index * 80
                size = struct.unpack_from("<Q", data, section + 40)[0]
                offset = struct.unpack_from("<I", data, section + 48)[0]
                flags = struct.unpack_from("<I", data, section + 64)[0] & 0xFF
                if size and flags not in (1, 12, 18):
                    offsets.append(offset)
        elif command in (0x1D, 0x1E, 0x26, 0x29, 0x2B, 0x2E, 0x80000033, 0x80000034):
            if length < 16:
                raise ValueError("Truncated linkedit command")
            offset, size = struct.unpack_from("<II", data, position + 8)
            if size:
                offsets.append(offset)
        elif command == 2:
            if length < 24:
                raise ValueError("Truncated symbol table")
            symoff, nsyms, stroff, strsize = struct.unpack_from("<4I", data, position + 8)
            offsets.extend(offset for offset, size in ((symoff, nsyms), (stroff, strsize)) if size)
        elif command in (0x22, 0x80000022):
            if length < 48:
                raise ValueError("Truncated dyld info")
            values = struct.unpack_from("<10I", data, position + 8)
            offsets.extend(offset for offset, size in zip(values[::2], values[1::2]) if size)
        elif command == 0x80000028:
            if length < 24:
                raise ValueError("Truncated entry point")
            offsets.append(struct.unpack_from("<Q", data, position + 8)[0])
    if not offsets:
        raise ValueError("Cannot determine header padding safely")
    if min(offsets) < item["header"] + item["command_size"] or max(offsets) > item["size"]:
        raise ValueError("Invalid section/linkedit range")
    return min(offsets)


def name_command(command, name, original=None):
    encoded = name.encode("utf-8") + b"\0"
    size = (24 + len(encoded) + 7) & ~7
    versions = bytes(original[12:24]) if original is not None else struct.pack("<III", 2, 0, 0)
    return struct.pack("<III", command, size, 24) + versions + encoded + bytes(size - 24 - len(encoded))


def rewrite(data, *, kind, dependencies=None, install_id=None, loads=()):
    original = bytes(data)
    result = bytearray(data)
    for item in validate_ios(original, kind):
        commands = []
        existing = set()
        for command, position, length in item["commands"]:
            block = original[position:position + length]
            if command in (0x1D, 0x2B):
                continue
            if command in LOADS or command == 13:
                old = dylib_name(original, item, position, length)
                name = install_id if command == 13 and install_id else (dependencies or {}).get(old, old)
                block = name_command(command, name, block)
                if command in LOADS:
                    existing.add(name)
            commands.append(block)
        for name in loads:
            if name not in existing:
                commands.append(name_command(12, name))
                existing.add(name)
        replacement = b"".join(commands)
        start = item["offset"] + item["header"]
        old_end = start + item["command_size"]
        end = start + len(replacement)
        bound = item["offset"] + payload_offset(original, item)
        if end > bound or (end > old_end and any(original[old_end:end])):
            raise ValueError("Mach-O 头部空间不足，无法安全重定位加载命令；原文件未修改")
        result[start:max(old_end, end)] = replacement + bytes(max(0, old_end - end))
        struct.pack_into("<II", result, item["offset"] + 16, len(commands), len(replacement))
    validate_ios(result, kind)
    return bytes(result)


def thin_arm64(data):
    image = next((item for item in validate_ios(data, 6) if item["subtype"] & 0xFFFFFF == 0), None)
    if image is None:
        raise ValueError("Bundled runtime has no arm64 slice")
    return data[image["offset"]:image["offset"] + image["size"]]
