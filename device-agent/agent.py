"""Small JSONL adapter around pymobiledevice3 for the Windows desktop app."""

from __future__ import annotations

import asyncio
import importlib.metadata
import json
import os
from pathlib import Path
import subprocess
import sys
import traceback
from typing import Any

from pymobiledevice3.usbmux import list_devices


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


async def run_cli(*arguments: str, timeout: float = 900) -> dict[str, Any]:
    process = await asyncio.create_subprocess_exec(
        str(cli_path()),
        *arguments,
        stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.PIPE,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    try:
        stdout, stderr = await asyncio.wait_for(process.communicate(), timeout=timeout)
    except TimeoutError:
        process.kill()
        await process.wait()
        raise RuntimeError(f"Device command exceeded {timeout:.0f} seconds.") from None

    if process.returncode:
        detail = (stderr or stdout).decode("utf-8", errors="replace").strip()
        raise RuntimeError(detail[-MAX_ERROR_CHARS:] or f"Device command exited with {process.returncode}.")

    return {
        "exitCode": process.returncode,
        "output": stdout.decode("utf-8", errors="replace")[-MAX_ERROR_CHARS:].strip(),
    }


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
        return asyncio.run(run_cli(*arguments, timeout=180))

    if method == "container.pull":
        udid = required_text(params, "udid")
        bundle_id = required_text(params, "bundleId")
        remote_path = required_text(params, "relativePath").replace("\\", "/")
        destination = Path(required_text(params, "destination")).resolve()
        if remote_path.startswith("/") or any(part in (".", "..") for part in remote_path.split("/")):
            raise ValueError("'relativePath' must stay inside the app container.")
        destination.parent.mkdir(parents=True, exist_ok=True)
        result = asyncio.run(run_cli(
            "--no-color", "developer", "core-device", "read-file",
            "appDataContainer", remote_path,
            "--identifier", bundle_id,
            "--output", str(destination),
            "--udid", udid,
            timeout=900,
        ))
        if not destination.is_file():
            raise RuntimeError("Device command succeeded but the requested output file is missing.")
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
