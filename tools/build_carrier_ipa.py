from __future__ import annotations

import argparse
from pathlib import Path
import plistlib
import shutil
import tempfile
import zipfile


def find_app(root: Path) -> Path:
    apps = sorted((root / "Payload").glob("*.app"))
    if len(apps) != 1:
        raise ValueError(f"expected one Payload/*.app, found {len(apps)}")
    return apps[0]


def copy_tree(source: Path, destination: Path) -> None:
    if destination.exists():
        shutil.rmtree(destination)
    shutil.copytree(source, destination)


def replicate_sinf_paths(app: Path) -> int:
    manifest_path = app / "SC_Info" / "Manifest.plist"
    if not manifest_path.is_file():
        return 0

    try:
        with manifest_path.open("rb") as stream:
            manifest = plistlib.load(stream)
    except plistlib.InvalidFileException:
        return 0

    sinf_paths = manifest.get("SinfPaths") or []
    replication_paths = manifest.get("SinfReplicationPaths") or []
    if not sinf_paths:
        return 0

    main_sinf = app / sinf_paths[0]
    if not main_sinf.is_file():
        raise ValueError(f"main SINF is missing: {sinf_paths[0]}")

    copied = 0
    for value in replication_paths:
        relative = Path(value)
        if relative.parts and relative.parts[0] == "Watch":
            continue
        if any(part in (".", "..") for part in relative.parts):
            continue
        destination = app / relative
        if destination.exists():
            continue
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(main_sinf, destination)
        copied += 1
    return copied


def archive_directory(source: Path, output: Path) -> None:
    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        for path in sorted(source.rglob("*")):
            if path.is_dir():
                continue
            relative = path.relative_to(source).as_posix()
            archive.write(path, relative)


def embed(carrier_ipa: Path, target_ipa: Path, output: Path) -> dict[str, object]:
    carrier_ipa = carrier_ipa.resolve(strict=True)
    target_ipa = target_ipa.resolve(strict=True)
    output = output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory(prefix="unfairplayed-embed-") as directory:
        root = Path(directory)
        carrier_root = root / "carrier"
        target_root = root / "target"
        with zipfile.ZipFile(carrier_ipa) as archive:
            archive.extractall(carrier_root)
        with zipfile.ZipFile(target_ipa) as archive:
            archive.extractall(target_root)

        carrier_app = find_app(carrier_root)
        target_app = find_app(target_root)
        embedded_root = carrier_app / "EmbeddedPayload"
        embedded_root.mkdir(parents=True, exist_ok=True)
        embedded_name = target_app.name.removesuffix(".app")
        embedded_app = embedded_root / embedded_name
        copy_tree(target_app, embedded_app)
        replicated = replicate_sinf_paths(embedded_app)
        archive_directory(carrier_root, output)

    return {
        "carrier": str(carrier_ipa),
        "target": str(target_ipa),
        "output": str(output),
        "embeddedApp": embedded_name,
        "replicatedSinfPaths": replicated,
        "sizeBytes": output.stat().st_size,
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--carrier", type=Path, required=True)
    parser.add_argument("--target", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    result = embed(args.carrier, args.target, args.output)
    for key, value in result.items():
        print(f"{key}={value}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
