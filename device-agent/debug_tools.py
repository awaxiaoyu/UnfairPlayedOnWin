"""Discover Windows debugger environments and cache matching official Frida Gadget."""

from __future__ import annotations

import hashlib
import json
import lzma
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import urllib.request
import urllib.error

import macho


def run(arguments, timeout=20):
    result = subprocess.run(arguments, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            encoding="utf-8", errors="replace", timeout=timeout,
                            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if result.returncode:
        raise ValueError(result.stdout.strip() or f"Tool exited with {result.returncode}")
    return result.stdout.strip()


def probe(path, kind):
    path = str(Path(path).resolve(strict=True))
    version = run([path, "--version"])
    if kind == "frida" and not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("Cannot read Frida core version")
    if kind == "lldb":
        platforms = run([path, "--no-lldbinit", "--batch", "-o", "platform list"])
        if "remote-ios" not in platforms:
            raise ValueError("此 LLDB 不包含 remote-ios platform；请选择包含 Apple remote platform 的 LLVM LLDB")
    return dict(kind=kind, path=path, name=f"{kind} · {version.splitlines()[0]} · {path}", version=version, available=True)


def environments():
    candidates = set()
    for kind in ("lldb", "frida"):
        found = shutil.which(kind)
        if found:
            candidates.add((kind, found))
    roots = [Path(sys.executable).parent, Path(r"D:\frida\Scripts"), Path(r"D:\LLVM\bin"),
             Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "LLVM/bin"]
    prefixes = [Path.home() / name for name in ("miniconda3", "anaconda3", "miniforge3")]
    if os.environ.get("CONDA_PREFIX"):
        prefixes.append(Path(os.environ["CONDA_PREFIX"]))
    conda = shutil.which("conda.exe")
    if conda:
        try:
            prefixes.extend(Path(path) for path in json.loads(run([conda, "env", "list", "--json"]))["envs"])
        except (ValueError, KeyError, OSError, subprocess.TimeoutExpired):
            pass
    registry = Path.home() / ".conda/environments.txt"
    if registry.exists():
        prefixes.extend(Path(line.strip()) for line in registry.read_text(encoding="utf-8").splitlines() if line.strip())
    for prefix in prefixes:
        roots.append(prefix / "Scripts")
        roots.append(prefix / "Library/bin")
    for root in roots:
        for kind in ("lldb", "frida"):
            path = root / (kind + ".exe")
            if path.is_file():
                candidates.add((kind, str(path)))
    result = []
    seen = set()
    for kind, path in sorted(candidates):
        identity = (kind, str(Path(path).resolve()).casefold())
        if identity in seen:
            continue
        seen.add(identity)
        try:
            result.append(probe(path, kind))
        except (ValueError, OSError, subprocess.TimeoutExpired) as error:
            result.append(dict(kind=kind, path=path, name=f"{kind} · 不可用 · {path}", available=False, error=str(error)))
    return result


def gadget(frida_path, destination):
    version = probe(frida_path, "frida")["version"]
    destination = Path(destination).resolve()
    destination.mkdir(parents=True, exist_ok=True)
    target = destination / f"frida-gadget-{version}.dylib"
    receipt = target.with_suffix(".json")
    if target.exists() and receipt.exists():
        saved = json.loads(receipt.read_text(encoding="utf-8"))
        if hashlib.sha256(target.read_bytes()).hexdigest() == saved.get("sha256"):
            return saved
    headers = {"User-Agent": "UnfairPlayedOnWin", "Accept": "application/vnd.github+json"}
    url = "https://api.github.com/repos/frida/frida/releases/tags/" + version
    print("下载官方 Frida Gadget " + version, flush=True)
    name = f"frida-gadget-{version}-ios-universal.dylib.xz"
    try:
        with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=30) as response:
            release = json.load(response)
        asset = next((item for item in release.get("assets", []) if item.get("name") == name), None)
    except urllib.error.HTTPError as error:
        if error.code not in (403, 429):
            raise
        asset = {"browser_download_url": f"https://github.com/frida/frida/releases/download/{version}/{name}"}
        print("GitHub API 限流，使用相同版本的官方 release 下载地址。", flush=True)
    if not asset or not asset["browser_download_url"].startswith("https://github.com/frida/frida/releases/download/"):
        raise ValueError("官方 release 缺少匹配的 iOS Gadget")
    with urllib.request.urlopen(asset["browser_download_url"], timeout=60) as response:
        compressed = response.read()
    digest = asset.get("digest", "") or ""
    if digest.startswith("sha256:") and hashlib.sha256(compressed).hexdigest() != digest.removeprefix("sha256:"):
        raise ValueError("Frida Gadget release digest mismatch")
    data = lzma.decompress(compressed)
    macho.validate_ios(data, 6)
    temporary = target.with_suffix(".partial")
    temporary.write_bytes(data)
    os.replace(temporary, target)
    saved = dict(path=str(target), version=version, sha256=hashlib.sha256(data).hexdigest(),
                 source=asset["browser_download_url"], releaseDigestVerified=digest.startswith("sha256:"))
    receipt.write_text(json.dumps(saved, ensure_ascii=False, indent=2), encoding="utf-8")
    return saved


def session_gadget(frida_path, cache_directory):
    version = probe(frida_path, "frida")["version"]
    cache = Path(cache_directory).resolve() / version
    saved = gadget(frida_path, cache / "downloads")
    destination = cache / "frida" / "gadget-ios.dylib"
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not destination.exists() or hashlib.sha256(destination.read_bytes()).hexdigest() != saved["sha256"]:
        temporary = destination.with_suffix(".partial")
        shutil.copyfile(saved["path"], temporary)
        os.replace(temporary, destination)
    return str(cache)


def main():
    request = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8-sig"))
    if request["operation"] == "discover":
        result = environments()
    elif request["operation"] == "probe":
        result = probe(request["path"], request["kind"])
    elif request["operation"] == "gadget":
        result = gadget(request["frida"], request["destination"])
    else:
        raise ValueError("Unknown debug operation")
    Path(request["report"]).write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print(str(error), file=sys.stderr, flush=True)
        raise SystemExit(1)
