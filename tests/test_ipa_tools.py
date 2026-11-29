import hashlib
from pathlib import Path
import plistlib
import struct
import sys
import tempfile
import unittest
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "device-agent"))
import ipa_tools
import macho


def image(*, wide=True, endian="<", cpu=macho.ARM64, subtype=0, cryptid=0, kind=2, dependencies=(), padding=4096):
    header_size = 32 if wide else 28
    segment_size = 72 + 80 if wide else 56 + 68
    segment = bytearray(segment_size)
    struct.pack_into(endian + "II", segment, 0, 0x19 if wide else 1, segment_size)
    if wide:
        struct.pack_into(endian + "QQ", segment, 40, 0, padding + 128)
        struct.pack_into(endian + "I", segment, 64, 1)
        struct.pack_into(endian + "Q", segment, 72 + 40, 128)
        struct.pack_into(endian + "I", segment, 72 + 48, padding)
    else:
        struct.pack_into(endian + "II", segment, 32, 0, padding + 128)
    encryption = struct.pack(endian + ("6I" if wide else "5I"),
                             *([0x2C if wide else 0x21, 24 if wide else 20, padding, 128, cryptid] + ([0] if wide else [])))
    commands = [bytes(segment), encryption]
    if wide:
        commands.extend(macho.name_command(12, name) for name in dependencies)
    command_data = b"".join(commands)
    if header_size + len(command_data) > padding:
        raise ValueError("Fixture padding too small")
    fields = [0xFEEDFACF if wide else 0xFEEDFACE, cpu, subtype, kind, len(commands), len(command_data), 0]
    if wide:
        fields.append(0)
    header = struct.pack(endian + ("8I" if wide else "7I"), *fields)
    return header + command_data + bytes(padding - header_size - len(command_data)) + b"\xAB" * 128


def universal(images, wide=False, endian=">"):
    stride = 32 if wide else 20
    output = bytearray(4096 * (len(images) + 1))
    struct.pack_into(endian + "II", output, 0, 0xCAFEBABF if wide else 0xCAFEBABE, len(images))
    for index, data in enumerate(images):
        item = macho.slices(data)[0]
        offset = 4096 * (index + 1)
        if len(data) > 4096:
            raise ValueError("Fixture slice too large")
        fields = [item["cpu"], item["subtype"], offset, len(data), 12]
        if wide:
            fields.append(0)
        struct.pack_into(endian + ("IIQQII" if wide else "IIIII"), output, 8 + index * stride, *fields)
        output[offset:offset + len(data)] = data
    return bytes(output)


def create_ipa(path, binary, extension=None):
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr("Payload/Test.app/Info.plist", plistlib.dumps({"CFBundleExecutable": "Test"}, fmt=plistlib.FMT_BINARY))
        archive.writestr("Payload/Test.app/Test", binary)
        archive.writestr("Payload/Test.app/_CodeSignature/CodeResources", b"old signature")
        if extension is not None:
            archive.writestr("Payload/Test.app/PlugIns/Widget.appex/Info.plist", plistlib.dumps({"CFBundleExecutable": "Widget"}))
            archive.writestr("Payload/Test.app/PlugIns/Widget.appex/Widget", extension)


class MachOTests(unittest.TestCase):
    def test_thin_32_and_64_both_byte_orders(self):
        for wide in (False, True):
            for endian in ("<", ">"):
                with self.subTest(wide=wide, endian=endian):
                    parsed = macho.slices(image(wide=wide, endian=endian, cryptid=1))[0]
                    self.assertEqual(parsed["encryption"][0]["cryptid"], 1)
                    self.assertEqual(parsed["wide"], wide)

    def test_fat32_fat64_all_architectures_and_byte_orders(self):
        for wide in (False, True):
            for endian in ("<", ">"):
                data = universal([image(padding=1024), image(subtype=2, cryptid=1, padding=1024)], wide, endian)
                parsed = macho.slices(data)
                self.assertEqual([part["encryption"][0]["cryptid"] for part in parsed], [0, 1])

    def test_reject_overlapping_or_mismatched_fat_slice(self):
        data = bytearray(universal([image(padding=1024), image(subtype=2, padding=1024)]))
        struct.pack_into(">I", data, 8 + 20 + 8, 4096)
        with self.assertRaisesRegex(ValueError, "Overlapping"):
            macho.slices(data)
        data = bytearray(universal([image(padding=1024)]))
        struct.pack_into(">I", data, 8, 7)
        with self.assertRaisesRegex(ValueError, "identity"):
            macho.slices(data)

    def test_truncated_commands_and_crypt_range_fail_closed(self):
        original = image()
        for position, value in ((20, 0xFFFF), (32 + 4, 3), (32 + 152 + 12, 0xFFFFFFF)):
            data = bytearray(original)
            struct.pack_into("<I", data, position, value)
            with self.subTest(position=position), self.assertRaises(ValueError):
                macho.slices(data)

    def test_rewrite_preserves_payload_and_all_slices(self):
        original = universal([image(padding=1024), image(subtype=2, padding=1024)], wide=True)
        rewritten = macho.rewrite(original, kind=2, loads=["@executable_path/UnfairplayedDylibs/test.dylib"])
        for item in macho.slices(rewritten):
            start = item["offset"] + 1024
            self.assertEqual(rewritten[start:start + 128], original[start:start + 128])
            names = [macho.dylib_name(rewritten, item, position, length)
                     for command, position, length in item["commands"] if command in macho.LOADS]
            self.assertEqual(names, ["@executable_path/UnfairplayedDylibs/test.dylib"])

    def test_rewrite_rejects_encrypted_or_insufficient_padding(self):
        with self.assertRaisesRegex(ValueError, "加密"):
            macho.rewrite(image(cryptid=1), kind=2, loads=["test"])
        original = image(padding=208)
        with self.assertRaisesRegex(ValueError, "空间不足"):
            macho.rewrite(original, kind=2, loads=["@executable_path/test.dylib"])


class IpaTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.source = self.root / "input.ipa"
        self.output = self.root / "output.ipa"
        self.library = self.root / "test.dylib"
        self.library.write_bytes(image(kind=6))

    def tearDown(self):
        self.temporary.cleanup()

    def test_validator_detects_encrypted_extension_and_second_slice(self):
        extension = universal([image(padding=1024), image(subtype=2, cryptid=1, padding=1024)])
        create_ipa(self.source, image(), extension)
        report = ipa_tools.validate(self.source)
        self.assertEqual(report["status"], "encrypted")
        self.assertEqual(report["encryptedSlices"], 1)
        self.assertEqual(report["sliceCount"], 3)
        with self.assertRaisesRegex(ValueError, "encrypted"):
            ipa_tools.prepare(self.source, self.output, [self.library], runtime=False)
        self.assertFalse(self.output.exists())

    def test_validator_requires_executable_not_just_any_macho(self):
        create_ipa(self.source, b"not a Mach-O", image())
        self.assertEqual(ipa_tools.validate(self.source)["status"], "invalid")

    def test_inject_extensions_modes_and_input_unchanged(self):
        create_ipa(self.source, image(), image())
        original_hash = ipa_tools.sha256(self.source)
        for keep in (False, True):
            ipa_tools.prepare(self.source, self.output, [self.library], runtime=False, keep_extensions=keep)
            with zipfile.ZipFile(self.output) as archive:
                self.assertEqual("Payload/Test.app/PlugIns/Widget.appex/Widget" in archive.namelist(), keep)
                self.assertFalse(any("_CodeSignature" in path for path in archive.namelist()))
                self.assertIn("Payload/Test.app/UnfairplayedDylibs/test.dylib", archive.namelist())
            self.assertEqual(ipa_tools.sha256(self.source), original_hash)
            self.assertEqual(ipa_tools.validate(self.output)["status"], "clear")

    def test_bundled_runtimes_hashes_thinning_and_dependency_relocation(self):
        create_ipa(self.source, image())
        self.library.write_bytes(image(kind=6, dependencies=["/Library/Frameworks/CydiaSubstrate.framework/CydiaSubstrate"]))
        for mode, count in (("modern", 1), ("legacy", 2)):
            with self.subTest(mode=mode):
                ipa_tools.prepare(self.source, self.output, [self.library], compatibility=mode)
                with zipfile.ZipFile(self.output) as archive:
                    data = archive.read("Payload/Test.app/UnfairplayedDylibs/libsubstrate.dylib")
                    self.assertEqual(len(macho.slices(data)), count)
                    data = archive.read("Payload/Test.app/UnfairplayedDylibs/test.dylib")
                    item = macho.slices(data)[0]
                    names = [macho.dylib_name(data, item, position, length)
                             for command, position, length in item["commands"] if command in macho.LOADS]
                    self.assertEqual(names, ["@loader_path/libsubstrate.dylib"])

    def test_missing_dependencies_do_not_publish_partial_output(self):
        create_ipa(self.source, image())
        self.library.write_bytes(image(kind=6, dependencies=["/var/jb/Library/Missing.dylib"]))
        with self.assertRaisesRegex(ValueError, "缺少"):
            ipa_tools.prepare(self.source, self.output, [self.library], runtime=False)
        self.assertFalse(self.output.exists())

    def test_archive_duplicate_path_rejected(self):
        create_ipa(self.source, image())
        with zipfile.ZipFile(self.source, "a") as archive:
            archive.writestr("Payload/Test.app/TEST", b"duplicate on Windows")
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            ipa_tools.validate(self.source)


if __name__ == "__main__":
    unittest.main()
