"""Windows debugger sessions: LLDB forwards RSD; Frida connects through Apple usbmux."""

import asyncio
from contextlib import asynccontextmanager
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import threading

from pymobiledevice3 import __main__ as mobile_main
from pymobiledevice3.cli import developer
from pymobiledevice3.cli.cli_common import ServiceProviderDep, async_command
from pymobiledevice3.services.dvt.instruments.dvt_provider import DvtProvider
from pymobiledevice3.services.dvt.instruments.process_control import ProcessControl
from pymobiledevice3.services.installation_proxy import InstallationProxyService
from pymobiledevice3.tcp_forwarder import LockdownTcpForwarder
from pymobiledevice3.usbmux import list_devices

from debug_tools import probe, session_gadget
from frida_usbmux import FridaUsbmuxBridge


REQUEST = {}


def validate_request(request):
    if request.get("tool") not in ("lldb", "frida"):
        raise ValueError("Choose LLDB or Frida")
    modes = ("attach", "launch") if request["tool"] == "lldb" else ("attach", "spawn")
    if request.get("mode") not in modes:
        raise ValueError("Unsupported debugger mode")
    if not re.fullmatch(r"[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+", request.get("bundleId", "")):
        raise ValueError("Invalid installed Bundle ID")
    if not re.fullmatch(r"[A-Za-z0-9-]+", request.get("udid", "")):
        raise ValueError("Invalid device UDID")
    if request.get("transport", "usb") not in ("usb", "wifi"):
        raise ValueError("Invalid transport")
    if request["tool"] == "frida" and request.get("transport", "usb") != "usb":
        raise ValueError("Frida sessions require USB")
    environment = request.get("environment", {})
    if not isinstance(environment, dict) or any(not isinstance(key, str) or not isinstance(value, str)
                                               or not key or "=" in key or "\0" in key + value
                                               for key, value in environment.items()):
        raise ValueError("Invalid process environment")
    return request


def command_arguments(request, pid, device_id=None):
    if request["tool"] != "frida":
        raise ValueError("Not a Frida session")
    arguments = [request["executable"], "-D", device_id or request["udid"]]
    if request["mode"] == "spawn":
        arguments += ["-f", request["bundleId"]]
        for key, value in request.get("environment", {}).items():
            arguments += ["--env", f"{key}={value}"]
    else:
        if not isinstance(pid, int) or pid <= 0:
            raise ValueError("No running target PID")
        arguments += ["-p", str(pid)]
    script = request.get("script", "")
    if script:
        arguments += ["-l", str(Path(script).resolve(strict=True))]
    return arguments


@asynccontextmanager
async def forward_debugger(provider):
    service = ("com.apple.internal.dt.remote.debugproxy" if int(provider.product_version.split(".")[0]) >= 17
               else "com.apple.debugserver.DVTSecureSocketProxy")
    listening = asyncio.Event()
    forwarder = LockdownTcpForwarder(provider, 0, service, listening_event=listening)
    forward_task = asyncio.create_task(forwarder.start(address="127.0.0.1"))
    ready_task = asyncio.create_task(listening.wait())
    try:
        await asyncio.wait({forward_task, ready_task}, timeout=30, return_when=asyncio.FIRST_COMPLETED)
        if not listening.is_set():
            if forward_task.done():
                forward_task.result()
            raise RuntimeError("Debugserver loopback forwarding did not become ready")
        yield forwarder.listening_port
    finally:
        ready_task.cancel()
        forwarder.stop()
        await asyncio.gather(forward_task, ready_task, return_exceptions=True)


def debugger_exit_message(code, output):
    failures = [line.strip() for line in output.splitlines()
                if line.strip().lower().startswith(("failed to attach:", "failed to spawn:", "error:"))]
    detail = failures[-1] if failures else "请查看本任务的完整调试器日志。"
    if "failed to open usb device" in detail.lower():
        return (f"Frida USB 传输连接失败（退出码 {code}），尚未完成 Attach/Spawn。"
                "请检查 USB 直连、Windows 驱动和其他设备工具的连接占用；"
                "pymobiledevice3 隧道成功不代表 Frida USB 可用。原始错误：" + detail)
    return f"调试器退出（退出码 {code}）。{detail}"


async def run_interactive(arguments, environment=None):
    process = subprocess.Popen(arguments, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                               creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), bufsize=0,
                               env=dict(os.environ, **(environment or {})))

    output_tail = bytearray()

    def relay_output():
        while block := os.read(process.stdout.fileno(), 4096):
            output_tail.extend(block)
            del output_tail[:-65536]
            sys.stdout.buffer.write(block)
            sys.stdout.buffer.flush()

    def relay_input():
        try:
            for line in sys.stdin.buffer:
                process.stdin.write(line)
                process.stdin.flush()
            process.stdin.close()
        except (BrokenPipeError, OSError, ValueError):
            pass

    output_thread = threading.Thread(target=relay_output, daemon=True)
    input_thread = threading.Thread(target=relay_input, daemon=True)
    output_thread.start()
    input_thread.start()
    print("调试器已启动；连接是否成功以调试器输出为准。", flush=True)
    try:
        code = await asyncio.to_thread(process.wait)
        await asyncio.to_thread(output_thread.join, 3)
        if code:
            raise RuntimeError(debugger_exit_message(code, output_tail.decode("utf-8", errors="replace")))
    finally:
        if process.poll() is None:
            process.terminate()
            await asyncio.to_thread(process.wait)
        process.stdout.close()
        if not process.stdin.closed:
            process.stdin.close()


@developer.cli.command("win-session")
@async_command
async def session(service_provider: ServiceProviderDep):
    request = validate_request(REQUEST)
    probe(request["executable"], request["tool"])
    if request.get("transport", "usb") == "usb":
        devices = await list_devices()
        if not any(item.serial == request["udid"] and item.is_usb for item in devices):
            raise ValueError("所选设备没有 USB 连接")
    async with InstallationProxyService(service_provider) as installation:
        apps = await installation.get_apps(bundle_identifiers=[request["bundleId"]])
    app = apps.get(request["bundleId"])
    if app is None:
        raise ValueError("目标 Bundle ID 未安装；请填写手动签名后实际安装的 Bundle ID")
    entitlements = app.get("Entitlements", {})
    if entitlements.get("get-task-allow") is False:
        raise ValueError("安装包不允许调试；请使用 get-task-allow=true 的 development 签名")
    print("目标：" + app.get("Path", request["bundleId"]), flush=True)
    print("目标签名允许调试（get-task-allow=true）。" if entitlements.get("get-task-allow") is True else
          "设备未返回 get-task-allow，尚未验证目标签名权限。", flush=True)
    debugger_environment = {}
    if request["tool"] == "frida":
        print("Frida 使用 Apple USBMUX 兼容通道，避开原生 USB 打开失败；pymobiledevice3 查询设备与进程。", flush=True)
        cache_root = request.get("gadgetCache", str(Path(request["sessionDirectory"]).parent / "frida-cache"))
        debugger_environment["XDG_CACHE_HOME"] = await asyncio.to_thread(session_gadget, request["executable"], cache_root)
        print("Frida 使用当前版本的独立 Gadget 缓存：" + debugger_environment["XDG_CACHE_HOME"], flush=True)
    pid = None
    if request["tool"] == "lldb" or request["mode"] == "attach":
        async with DvtProvider(service_provider) as provider, ProcessControl(provider) as control:
            if request["mode"] == "attach":
                pid = await control.process_identifier_for_bundle_identifier(request["bundleId"])
            if not pid or pid <= 0:
                pid = await control.launch(bundle_id=request["bundleId"],
                    kill_existing=request["mode"] == "launch", start_suspended=request["tool"] == "lldb",
                    environment=request.get("environment", {}))
            else:
                print(f"保留正在运行的 PID {pid}；Attach 不重启进程。", flush=True)
        if not isinstance(pid, int) or pid <= 0:
            raise RuntimeError("Device did not return a valid target PID")
    state_path = Path(request["sessionDirectory"]) / "session.json"
    state = dict(request, pid=pid, remotePath=app.get("Path"), state="starting")
    state_path.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")
    try:
        if request["tool"] == "frida":
            async with FridaUsbmuxBridge(request["udid"]) as bridge:
                debugger_environment["USBMUXD_SOCKET_ADDRESS"] = bridge.address
                state["fridaTransport"] = "apple-usbmux"
                print("USBMUX 兼容通道已就绪：" + bridge.address, flush=True)
                await run_interactive(command_arguments(request, pid, device_id=bridge.device_id),
                                      environment=debugger_environment)
        else:
            async with forward_debugger(service_provider) as port:
                script = Path(request["sessionDirectory"]) / "session.lldb"
                commands = ["platform select remote-ios"]
                local_binary = request.get("localBinary", "")
                if local_binary:
                    local_binary = str(Path(local_binary).resolve(strict=True)).replace("\\", "/")
                    if any(char in local_binary for char in '\n\r"'):
                        raise ValueError("Invalid local symbol file path")
                    commands.append(f'target create "{local_binary}"')
                commands += [f"process connect connect://127.0.0.1:{port}", f"process attach --pid {pid}"]
                script.write_text("\n".join(commands) + "\n", encoding="utf-8")
                await run_interactive([request["executable"], "--no-lldbinit", "--source", str(script)])
        state["state"] = "ended"
    except Exception:
        state["state"] = "failed"
        raise
    finally:
        state_path.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")


def main():
    global REQUEST
    REQUEST = validate_request(json.loads(Path(sys.argv[1]).read_text(encoding="utf-8-sig")))
    sys.argv = ["pymobiledevice3", "--no-color", "developer", "win-session", "--udid", REQUEST["udid"]]
    if REQUEST.get("transport") == "wifi":
        sys.argv += ["--mobdev2"]
    return mobile_main.main()


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(str(error), file=sys.stderr, flush=True)
        raise SystemExit(1)
