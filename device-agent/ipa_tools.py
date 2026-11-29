"""Offline IPA validation and unsigned injection preparation for Windows."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import plistlib
import stat
import sys
import zipfile

import macho


DIRECTORY = "UnfairplayedDylibs"
RUNTIME_HASHES = {
    "libsubstrate.dylib": "ddb437812d23e898de98ac7692d59edfb667d625a4663b619e6e9efe31e06e82",
    "libhooker.dylib": "854571b8277ae12922b18f5cc08a3db87ba9bf5546f5730b3ada6c7d40091838",
    "libblackjack.dylib": "b4405a500a47983ee89d51d81349655d5f99295ff92092ee8f306673acd9e1d7",
}


def sha256(path):
    with Path(path).open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def checked_archive(archive):
    seen = set()
    for entry in archive.infolist():
        name = entry.filename
        if (not name or name.startswith("/") or "\\" in name or ":" in name
                or any(part in (".", "..") for part in name.split("/"))
                or any(ord(char) < 32 for char in name)):
            raise ValueError("Unsafe archive path: " + name)
        if name.casefold() in seen:
            raise ValueError("Duplicate archive path: " + name)
        if stat.S_ISLNK(entry.external_attr >> 16):
            raise ValueError("Symbolic links are not supported in iOS IPA: " + name)
        seen.add(name.casefold())
    mains = [entry.filename.rsplit("/", 1)[0] for entry in archive.infolist()
             if entry.filename.startswith("Payload/") and entry.filename.count("/") == 2
             and entry.filename.endswith(".app/Info.plist")]
    if len(mains) != 1:
        raise ValueError("IPA must contain one Payload/*.app/Info.plist")
    return mains[0]


def executable_path(archive, plist_path):
    info = plistlib.loads(archive.read(plist_path))
    executable = info.get("CFBundleExecutable")
    if not isinstance(executable, str) or not executable or "/" in executable or "\\" in executable or executable in (".", ".."):
        raise ValueError("Missing/invalid CFBundleExecutable: " + plist_path)
    return plist_path.rsplit("/", 1)[0] + "/" + executable


def validate(path):
    path = Path(path).resolve(strict=True)
    files = []
    errors = []
    with zipfile.ZipFile(path) as archive:
        main = checked_archive(archive)
        required = set()
        for entry in archive.infolist():
            if entry.filename.endswith("/Info.plist") and entry.filename.rsplit("/", 1)[0].endswith((".app", ".appex", ".framework")):
                try:
                    required.add(executable_path(archive, entry.filename))
                except (ValueError, plistlib.InvalidFileException) as error:
                    errors.append(str(error))
        names = set(archive.namelist())
        errors.extend("Missing executable: " + name for name in sorted(required - names))
        for entry in archive.infolist():
            if entry.is_dir():
                continue
            with archive.open(entry) as source:
                prefix = source.read(4)
                if not macho.is_macho(prefix):
                    if entry.filename in required:
                        errors.append("Executable is not Mach-O: " + entry.filename)
                    continue
                data = prefix + source.read()
            try:
                images = macho.slices(data)
                details = [{key: item[key] for key in ("architecture", "cpu", "subtype", "offset", "size", "encryption")}
                           for item in images]
                encrypted = any(value["cryptid"] != 0 for item in images for value in item["encryption"])
                files.append(dict(path=entry.filename, state="encrypted" if encrypted else "clear", slices=details))
            except ValueError as error:
                errors.append(entry.filename + ": " + str(error))
                files.append(dict(path=entry.filename, state="malformed", slices=[]))
    encrypted_count = sum(value["cryptid"] != 0 for entry in files for item in entry["slices"] for value in item["encryption"])
    if not files:
        errors.append("No Mach-O images found")
    return dict(path=str(path), sha256=sha256(path), mainApp=main, files=files, errors=errors,
                sliceCount=sum(len(entry["slices"]) for entry in files), encryptedSlices=encrypted_count,
                status="invalid" if errors else "encrypted" if encrypted_count else "clear",
                note="clear 表示全部 Mach-O 切片结构有效且未声明加密；仅凭 cryptid 不能证明解密算法正确或签名可运行。")


def prepare(source, destination, libraries=(), runtime=True, compatibility="modern", keep_extensions=True,
            runtime_directory=None):
    source, destination = Path(source).resolve(strict=True), Path(destination).resolve()
    if source == destination:
        raise ValueError("输出不能覆盖输入 IPA")
    if compatibility not in ("modern", "legacy"):
        raise ValueError("Invalid compatibility mode")
    report = validate(source)
    retained_errors = [error for error in report["errors"]]
    if report["status"] != "clear":
        raise ValueError(f"注入需要所有切片未加密的有效 IPA：{report['status']}，加密切片 {report['encryptedSlices']}；" + "; ".join(retained_errors[:3]))
    replacements = {}
    provenance = []
    with zipfile.ZipFile(source) as archive:
        main = checked_archive(archive)
        binary = executable_path(archive, main + "/Info.plist")
        main_data = archive.read(binary)
        main_images = macho.validate_ios(main_data, 2)
        if any(name.startswith(main + "/" + DIRECTORY + "/") for name in archive.namelist()):
            raise ValueError("IPA 已有注入目录，请选择未注入的原包")
        selected = {}
        for value in libraries:
            path = Path(value).resolve(strict=True)
            if path.suffix.lower() != ".dylib" or any(ord(char) < 32 for char in path.name):
                raise ValueError("Invalid dylib: " + str(path))
            if path.name.casefold() in {name.casefold() for name in selected} or (runtime and path.name.casefold() in RUNTIME_HASHES):
                raise ValueError("Duplicate/reserved dylib filename: " + path.name)
            data = path.read_bytes()
            images = macho.validate_ios(data, 6)
            required = {item["subtype"] & 0xFFFFFF for item in main_images}
            available = {item["subtype"] & 0xFFFFFF for item in images}
            if any(subtype not in available and not (subtype == 2 and 0 in available) for subtype in required):
                raise ValueError("Dylib architecture mismatch: " + path.name)
            selected[path.name] = data
            provenance.append(dict(path=str(path), sha256=sha256(path)))
        if not selected:
            raise ValueError("至少选择一个自定义 dylib 或 Frida Gadget")
        custom_names = list(selected)
        if runtime:
            root = Path(runtime_directory) if runtime_directory else Path(__file__).parent.parent / "assets" / "InjectionRuntime"
            for name, expected in RUNTIME_HASHES.items():
                data = (root / name).read_bytes()
                if hashlib.sha256(data).hexdigest() != expected:
                    raise ValueError("Hook runtime SHA-256 mismatch: " + name)
                selected[name] = macho.thin_arm64(data) if compatibility == "modern" else data
        for name, data in selected.items():
            dependencies = {}
            for item in macho.validate_ios(data, 6):
                for command, position, length in item["commands"]:
                    if command not in macho.LOADS:
                        continue
                    old = macho.dylib_name(data, item, position, length)
                    dependency = old.rsplit("/", 1)[-1]
                    if dependency == "CydiaSubstrate" and runtime:
                        dependency = "libsubstrate.dylib"
                    if dependency in selected:
                        dependencies[old] = "@loader_path/" + dependency
                    elif dependency in (*RUNTIME_HASHES, "CydiaSubstrate") or old.startswith(("/Library/", "/var/jb/", "@executable_path/iPatchDylibs/")):
                        raise ValueError("缺少动态库依赖：" + old)
            replacements[main + "/" + DIRECTORY + "/" + name] = macho.rewrite(
                data, kind=6, dependencies=dependencies, install_id="@executable_path/" + DIRECTORY + "/" + name)
        loads = (["libsubstrate.dylib"] if runtime else []) + custom_names
        replacements[binary] = macho.rewrite(main_data, kind=2,
            loads=["@executable_path/" + DIRECTORY + "/" + name for name in loads])
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_name(destination.name + ".partial")
        removed = []
        try:
            with zipfile.ZipFile(temporary, "w", compression=zipfile.ZIP_DEFLATED, allowZip64=True) as output:
                for entry in archive.infolist():
                    parts = PurePosixPath(entry.filename).parts
                    if ("_CodeSignature" in parts or parts[-1] == "embedded.mobileprovision"
                            or (not keep_extensions and any(part.endswith(".appex") for part in parts))):
                        removed.append(entry.filename)
                        continue
                    if entry.filename not in replacements:
                        with archive.open(entry) as reader, output.open(entry, "w", force_zip64=True) as writer:
                            while block := reader.read(1024 * 1024):
                                writer.write(block)
                for name, data in replacements.items():
                    entry = zipfile.ZipInfo(name)
                    entry.compress_type = zipfile.ZIP_DEFLATED
                    entry.external_attr = (stat.S_IFREG | 0o755) << 16
                    output.writestr(entry, data)
            checked = validate(temporary)
            if checked["status"] != "clear":
                raise ValueError("注入产物未通过全架构检查：" + json.dumps(checked["errors"], ensure_ascii=False))
            os.replace(temporary, destination)
        finally:
            temporary.unlink(missing_ok=True)
    return dict(path=str(destination), sha256=sha256(destination), libraries=provenance,
                runtime=compatibility if runtime else "disabled", keepExtensions=keep_extensions,
                removed=removed, injected=list(replacements), sliceCount=checked["sliceCount"],
                signing="unsigned; sign every nested bundle and library with your signing tool")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("request", type=Path)
    arguments = parser.parse_args()
    request = json.loads(arguments.request.read_text(encoding="utf-8-sig"))
    if request["operation"] == "validate":
        result = validate(request["input"])
    elif request["operation"] == "inject":
        result = prepare(request["input"], request["output"], request.get("libraries", []),
                         request.get("runtime", True), request.get("compatibility", "modern"),
                         request.get("keepExtensions", True))
    else:
        raise ValueError("Unknown operation")
    report = Path(request["report"])
    report.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    if "status" in result:
        print(f"{result['status']}: {result['sliceCount']} slices, {result['encryptedSlices']} encrypted; report={report}", flush=True)
    else:
        print(f"Unsigned IPA: {result['path']}; report={report}", flush=True)
    return 2 if result.get("status") in ("invalid", "encrypted") else 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (ValueError, OSError, KeyError, zipfile.BadZipFile) as error:
        print(str(error), file=sys.stderr, flush=True)
        raise SystemExit(1)
