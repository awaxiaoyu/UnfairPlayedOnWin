"""Small JSONL adapter around pymobiledevice3 for the Windows desktop app."""

from __future__ import annotations

import asyncio
import codecs
import importlib.metadata
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import traceback
from typing import Any

from pymobiledevice3.usbmux import list_devices
from pymobiledevice3.lockdown import create_using_usbmux
from pymobiledevice3.services.installation_proxy import InstallationProxyService


AGENT_PROTOCOL = 1
MAX_REQUEST_BYTES = 64 * 1024
MAX_ERROR_CHARS = 12_000


def write_response(request_id: str | None, *, result: Any = None, error: dict | None = None) -> None:
    response = {"id": request_id, "ok": error is None}
    if error is None:
        response["result"] = result
    else:
        response["error"] = error
    sys.stdout.write(json.dumps(response, ensure_ascii=False, separators=(",", ":")) + "\n")
    sys.stdout.flush()


def cli_path() -> Path:
    executable = Path(sys.executable).with_name("pymobiledevice3.exe")
    if not executable.is_file():
        raise RuntimeError("pymobiledevice3 CLI is missing beside the configured Python interpreter.")
    return executable


def summarize_cli_error(detail: str, exit_code: int) -> str:
    if "NSCocoaErrorDomain" in detail and re.search(r"['\"]ErrorCode['\"]:\s*260\b", detail):
        return "设备上不存在请求的文件或目录。请读取导出文件列表并选择实际 IPA；若尚未生成，请先在手机上完成导出。"
    errors = list(re.finditer(r"(?m)^[A-Za-z_][\w.]*(?:Error|Exception):", detail))
    summary = " ".join((detail[errors[-1].start():] if errors else detail).split())
    if summary.startswith("DTXNsError:") and "Failed to launch process" in summary:
        return "设备拒绝启动 App。请核对签名后的实际 Bundle ID，并确认该 App 能在手机上打开；完整错误见任务日志。"
    return summary[:600] or f"Device command exited with {exit_code}."


async def installed_apps(udid: str, include_system: bool = False) -> list[dict[str, str]]:
    async with await create_using_usbmux(serial=udid) as lockdown:
        async with InstallationProxyService(lockdown) as proxy:
            apps = await proxy.browse(options={"ApplicationType": "Any" if include_system else "User"}, attributes=[
                "CFBundleIdentifier", "CFBundleDisplayName", "CFBundleName",
            ])
    return sorted([
        {"bundleId": app["CFBundleIdentifier"],
         "displayName": app.get("CFBundleDisplayName") or app.get("CFBundleName") or app["CFBundleIdentifier"]}
        for app in apps if app.get("CFBundleIdentifier")
    ], key=lambda app: app["bundleId"])


async def require_installed_app(udid: str, bundle_id: str) -> None:
    apps = await asyncio.wait_for(installed_apps(udid), timeout=30)
    if not any(app["bundleId"] == bundle_id for app in apps):
        raise ValueError(f"设备上未找到 {bundle_id}。签名工具可能修改了 Bundle ID；请点击“读取已安装 App”，选择实际安装的 Carrier 后重试。")


async def run_cli(*arguments: str, timeout: float = 900, capture_stdout: bool = False) -> dict[str, Any]:
    process = await asyncio.create_subprocess_exec(
        str(cli_path()),
        *arguments,
        stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.PIPE,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    tail: list[str] = []
    stdout_chunks: list[str] = []

    async def pump(reader, capture=False):
        decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
        while block := await reader.read(4096):
            text = decoder.decode(block)
            if capture:
                stdout_chunks.append(text)
            sys.stdout.write(json.dumps({"event": "log", "message": text}, ensure_ascii=False) + "\n")
            sys.stdout.flush()
            tail.append(text)
            while sum(len(item) for item in tail) > MAX_ERROR_CHARS and len(tail) > 1:
                tail.pop(0)

    try:
        await asyncio.wait_for(asyncio.gather(pump(process.stdout, capture_stdout), pump(process.stderr), process.wait()), timeout=timeout)
    except TimeoutError:
        process.kill()
        await process.wait()
        raise RuntimeError(f"Device command exceeded {timeout:.0f} seconds.") from None

    if process.returncode:
        detail = "".join(tail).strip()
        raise RuntimeError(summarize_cli_error(detail, process.returncode))

    result = {
        "exitCode": process.returncode,
        "output": "".join(tail)[-MAX_ERROR_CHARS:].strip(),
    }
    if capture_stdout:
        result["stdout"] = "".join(stdout_chunks)
    return result


def required_text(params: dict[str, Any], key: str) -> str:
    value = params.get(key)
    if not isinstance(value, str) or not value.strip():
        raise ValueError(f"'{key}' is required.")
    return value.strip()


def dispatch(request: dict[str, Any]) -> Any:
    method = request.get("method")
    params = request.get("params") or {}
    if not isinstance(params, dict):
        raise ValueError("'params' must be a JSON object.")

    if method == "health":
        return {
            "protocolVersion": AGENT_PROTOCOL,
            "pymobiledevice3Version": importlib.metadata.version("pymobiledevice3"),
            "pythonVersion": sys.version.split()[0],
            "appleMobileDeviceServicePresent": _amds_present(),
        }

    if method == "device.list":
        devices = asyncio.run(list_devices())
        return [
            {
                "udid": item.serial,
                "connectionType": item.connection_type,
                "isUsb": item.is_usb,
            }
            for item in devices
        ]

    if method == "app.install":
        udid = required_text(params, "udid")
        ipa = Path(required_text(params, "ipa")).resolve(strict=True)
        if ipa.suffix.lower() != ".ipa" or not ipa.is_file():
            raise ValueError("'ipa' must point to an existing .ipa file.")
        return asyncio.run(run_cli(
            "--no-color", "apps", "install", str(ipa),
            "--streaming", "--udid", udid,
        ))

    if method == "app.list":
        return asyncio.run(asyncio.wait_for(installed_apps(
            required_text(params, "udid"), include_system=params.get("includeSystem", False)), timeout=30))

    if method == "app.launch":
        udid = required_text(params, "udid")
        bundle_id = required_text(params, "bundleId")
        environment = params.get("environment") or {}
        if not isinstance(environment, dict):
            raise ValueError("'environment' must be a JSON object.")
        arguments: list[str] = ["--no-color", "developer", "dvt", "launch"]
        for key, value in environment.items():
            if not isinstance(key, str) or not isinstance(value, (str, int, float, bool)):
                raise ValueError("Environment variables must have string keys and scalar values.")
            arguments.extend(["--env", f"{key}={str(value)}"])
        arguments.extend(["--udid", udid, bundle_id])
        asyncio.run(require_installed_app(udid, bundle_id))
        return asyncio.run(run_cli(*arguments, timeout=180))

    if method == "container.list":
        udid = required_text(params, "udid")
        bundle_id = required_text(params, "bundleId")
        remote_path = required_text(params, "relativePath").replace("\\", "/")
        if remote_path.startswith("/") or any(part in (".", "..") for part in remote_path.split("/")):
            raise ValueError("'relativePath' must stay inside the app container.")
        result = asyncio.run(run_cli(
            "--no-color", "developer", "core-device", "list-directory",
            "appDataContainer", remote_path,
            "--identifier", bundle_id, "--udid", udid,
            timeout=90, capture_stdout=True,
        ))
        files = json.loads(result["stdout"])
        if not isinstance(files, list) or any(not isinstance(name, str) for name in files):
            raise RuntimeError("设备返回了无法识别的文件列表；完整结果见任务日志。")
        return files

    if method == "container.pull":
        udid = required_text(params, "udid")
        bundle_id = required_text(params, "bundleId")
        remote_path = required_text(params, "relativePath").replace("\\", "/")
        destination = Path(required_text(params, "destination")).resolve()
        if remote_path.startswith("/") or any(part in (".", "..") for part in remote_path.split("/")):
            raise ValueError("'relativePath' must stay inside the app container.")
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_name(destination.name + ".partial")
        try:
            result = asyncio.run(run_cli(
                "--no-color", "developer", "core-device", "read-file",
                "appDataContainer", remote_path,
                "--identifier", bundle_id,
                "--output", str(temporary),
                "--udid", udid,
                timeout=900,
            ))
            if not temporary.is_file():
                raise RuntimeError("Device command succeeded but the requested output file is missing.")
            os.replace(temporary, destination)
        finally:
            temporary.unlink(missing_ok=True)
        result["sizeBytes"] = destination.stat().st_size
        return result

    if method == "container.push":
        udid = required_text(params, "udid")
        bundle_id = required_text(params, "bundleId")
        local_file = Path(required_text(params, "localFile")).resolve(strict=True)
        remote_path = required_text(params, "relativePath").replace("\\", "/")
        if not local_file.is_file():
            raise ValueError("'localFile' must point to an existing file.")
        if remote_path.startswith("/") or any(part in (".", "..") for part in remote_path.split("/")):
            raise ValueError("'relativePath' must stay inside the app container.")
        if "/" in remote_path and not remote_path.startswith("Documents/"):
            raise ValueError("'relativePath' may only use the Documents directory.")
        return asyncio.run(run_cli(
            "--no-color", "developer", "core-device", "write-file",
            "appDataContainer", remote_path, str(local_file),
            "--identifier", bundle_id,
            "--udid", udid,
            timeout=900,
        ))

    raise ValueError(f"Unsupported method: {method!r}.")


def _amds_present() -> bool:
    if os.name != "nt":
        return False
    try:
        import winreg

        with winreg.OpenKey(
            winreg.HKEY_LOCAL_MACHINE,
            r"SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service",
        ):
            return True
    except OSError:
        return False


def main() -> int:
    for raw_line in sys.stdin.buffer:
        if len(raw_line) > MAX_REQUEST_BYTES:
            write_response(None, error={"code": "REQUEST_TOO_LARGE", "message": "Request exceeds the size limit."})
            continue

        request_id: str | None = None
        try:
            request = json.loads(raw_line)
            if not isinstance(request, dict):
                raise ValueError("Each request must be a JSON object.")
            request_id = request.get("id")
            if not isinstance(request_id, str) or not request_id:
                raise ValueError("'id' must be a non-empty string.")
            result = dispatch(request)
            write_response(request_id, result=result)
        except (ValueError, OSError, RuntimeError) as error:
            write_response(request_id, error={"code": "DEVICE_OPERATION_FAILED", "message": str(error)})
        except Exception as error:  # Keep unexpected failures inside the protocol boundary.
            traceback.print_exc(file=sys.stderr)
            write_response(request_id, error={"code": "DEVICE_AGENT_ERROR", "message": str(error)})

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
