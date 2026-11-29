import asyncio
from contextlib import asynccontextmanager
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "device-agent"))
import debug_session


class FakeInstallation:
    def __init__(self, provider):
        self.provider = provider

    async def __aenter__(self):
        return self

    async def __aexit__(self, *arguments):
        pass

    async def get_apps(self, **arguments):
        return {"dev.example.test": {"Path": "/Applications/Test.app", "Entitlements": {"get-task-allow": True}}}


class FakeProvider(FakeInstallation):
    product_version = "27.0"


class FakeControl(FakeInstallation):
    running_pid = 42
    launch = AsyncMock(return_value=55)
    process_identifier_for_bundle_identifier = AsyncMock(return_value=42)


@asynccontextmanager
async def fake_forward(provider):
    yield 43210


@asynccontextmanager
async def fake_usbmux(udid):
    yield SimpleNamespace(device_id=udid + "-", address="127.0.0.1:54321")


class SessionTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.request = dict(tool="lldb", mode="attach", transport="usb", udid="1234-1234",
                            bundleId="dev.example.test", executable="lldb.exe", environment={"DEMO": "1"},
                            sessionDirectory=self.temporary.name)
        FakeControl.launch = AsyncMock(return_value=55)
        FakeControl.process_identifier_for_bundle_identifier = AsyncMock(return_value=42)

    def tearDown(self):
        self.temporary.cleanup()

    async def execute(self):
        debug_session.REQUEST = self.request
        device = type("Device", (), {"serial": self.request["udid"], "is_usb": True})()
        with (patch.object(debug_session, "probe"),
              patch.object(debug_session, "session_gadget", return_value=self.temporary.name),
              patch.object(debug_session, "InstallationProxyService", FakeInstallation),
              patch.object(debug_session, "DvtProvider", FakeProvider),
              patch.object(debug_session, "ProcessControl", FakeControl),
              patch.object(debug_session, "forward_debugger", fake_forward),
              patch.object(debug_session, "FridaUsbmuxBridge", fake_usbmux),
              patch.object(debug_session, "list_devices", AsyncMock(return_value=[device])),
              patch.object(debug_session, "run_interactive", AsyncMock()) as interactive):
            await debug_session.session.__wrapped__(FakeProvider(None))
            if self.request["tool"] == "frida":
                self.assertEqual(interactive.call_args.kwargs["environment"]["USBMUXD_SOCKET_ADDRESS"], "127.0.0.1:54321")
            return interactive.call_args.args[0]

    async def test_lldb_attach_preserves_running_pid(self):
        await self.execute()
        FakeControl.launch.assert_not_awaited()
        script = (Path(self.temporary.name) / "session.lldb").read_text()
        self.assertIn("connect://127.0.0.1:43210", script)
        self.assertIn("process attach --pid 42", script)

    async def test_lldb_launch_restarts_suspended_with_environment(self):
        self.request["mode"] = "launch"
        await self.execute()
        FakeControl.process_identifier_for_bundle_identifier.assert_not_awaited()
        FakeControl.launch.assert_awaited_once_with(bundle_id="dev.example.test", kill_existing=True,
                                                   start_suspended=True, environment={"DEMO": "1"})

    async def test_attach_missing_app_starts_without_killing(self):
        FakeControl.process_identifier_for_bundle_identifier.return_value = 0
        await self.execute()
        self.assertFalse(FakeControl.launch.call_args.kwargs["kill_existing"])

    async def test_frida_spawn_uses_native_spawn_without_dvt_launch(self):
        self.request.update(tool="frida", mode="spawn", executable="frida.exe")
        arguments = await self.execute()
        FakeControl.launch.assert_not_awaited()
        FakeControl.process_identifier_for_bundle_identifier.assert_not_awaited()
        self.assertEqual(arguments, ["frida.exe", "-D", "1234-1234-", "-f", "dev.example.test", "--env", "DEMO=1"])

    async def test_frida_attach_reuses_pid(self):
        self.request.update(tool="frida", executable="frida.exe")
        arguments = await self.execute()
        self.assertEqual(arguments[-2:], ["-p", "42"])
        FakeControl.launch.assert_not_awaited()

    async def test_wifi_frida_and_command_injection_inputs_rejected(self):
        for changes in (dict(tool="frida", transport="wifi"), dict(bundleId='test.app"\nquit'), dict(mode="spawn")):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                debug_session.validate_request(dict(self.request, **changes))

    async def test_real_windows_subprocess_output_lifetime(self):
        await debug_session.run_interactive([sys.executable, "-c", "print('session output', flush=True)"])

    async def test_usb_failure_reports_transport_error_and_keeps_original_detail(self):
        detail = "Failed to attach: failed to open USB device: Input/Output Error"
        script = f"import sys; print({detail!r}, flush=True); sys.exit(1)"
        with self.assertRaisesRegex(RuntimeError, "USB 传输连接失败") as raised:
            await debug_session.run_interactive([sys.executable, "-c", script])
        self.assertIn(detail, str(raised.exception))
        self.assertNotIn("检查 get-task-allow", str(raised.exception))

    def test_debugger_exit_preserves_other_errors_without_guessing_cause(self):
        for detail in ("Failed to spawn: unable to find process", "error: attach failed: permission denied"):
            with self.subTest(detail=detail):
                message = debug_session.debugger_exit_message(1, "Connected to Apple iPhone\n" + detail)
                self.assertIn(detail, message)
                self.assertNotIn("USB 传输连接失败", message)
                self.assertNotIn("get-task-allow", message)


if __name__ == "__main__":
    unittest.main()
