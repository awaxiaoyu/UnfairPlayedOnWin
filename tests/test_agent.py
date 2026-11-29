import asyncio
import contextlib
import io
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import AsyncMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "device-agent"))
import agent


class AgentTests(unittest.IsolatedAsyncioTestCase):
    async def test_container_list_preserves_actual_filenames_and_rejects_traversal(self):
        request = {"method": "container.list", "params": {"udid": "device", "bundleId": "dev.example.carrier",
                   "relativePath": "Documents/Decrypted"}}
        with patch.object(agent, "run_cli", AsyncMock(return_value={"stdout": '["BlackmagicCam-decrypted.ipa"]'})) as command:
            self.assertEqual(await asyncio.to_thread(agent.dispatch, request), ["BlackmagicCam-decrypted.ipa"])
            self.assertTrue(command.call_args.kwargs["capture_stdout"])
            self.assertIn("list-directory", command.call_args.args)
            request["params"]["relativePath"] = "../Decrypted"
            with self.assertRaises(ValueError):
                await asyncio.to_thread(agent.dispatch, request)
            self.assertEqual(command.await_count, 1)

    async def test_listing_json_is_complete_and_separate_from_stderr(self):
        filenames = [f"Export-{number:04d}-decrypted.ipa" for number in range(1000)]
        process = AsyncMock()
        process.returncode = 0
        process.stdout = asyncio.StreamReader()
        process.stdout.feed_data(json.dumps(filenames).encode())
        process.stdout.feed_eof()
        process.stderr = asyncio.StreamReader()
        process.stderr.feed_data(b"INFO: tunnel ready\n")
        process.stderr.feed_eof()
        with (patch.object(agent, "cli_path", return_value=Path("pymobiledevice3.exe")),
              patch.object(agent.asyncio, "create_subprocess_exec", AsyncMock(return_value=process)),
              contextlib.redirect_stdout(io.StringIO())):
            result = await agent.run_cli("list-directory", capture_stdout=True)
        self.assertEqual(json.loads(result["stdout"]), filenames)
        self.assertGreater(len(result["stdout"]), agent.MAX_ERROR_CHARS)

    def test_file_not_found_error_names_missing_output_without_dumping_plist(self):
        detail = "ERROR The device rejected the file request: {'ErrorCode': 260, 'ErrorDomain': 'NSCocoaErrorDomain', 'NSURL': b'bplist00...'}"
        summary = agent.summarize_cli_error(detail, 1)
        self.assertIn("不存在", summary)
        self.assertNotIn("bplist", summary)
        self.assertNotIn("不存在", agent.summarize_cli_error(detail.replace("260", "257"), 1))

    async def test_launch_rejects_original_id_when_only_resigned_app_exists(self):
        apps = [{"bundleId": "dev.unfairplayed.helper.TEAM123456", "displayName": "Unfairplayed"}]
        with patch.object(agent, "installed_apps", AsyncMock(return_value=apps)):
            with self.assertRaisesRegex(ValueError, "读取已安装 App"):
                await agent.require_installed_app("device", "dev.unfairplayed.helper")
            await agent.require_installed_app("device", apps[0]["bundleId"])

    async def test_failure_streams_full_traceback_but_returns_final_error_summary(self):
        detail = ('InvalidServiceError: old service unavailable\n'
                  'During handling of the above exception, another exception occurred:\n'
                  'Traceback (most recent call last):\n'
                  '    raise PasswordRequiredError("Unlock it")\n'
                  'DTXNsError: com.apple.dt.deviceprocesscontrolservice\n'
                  '  Failed to launch process with bundle identifier dev.unfairplayed.helper\n')
        process = AsyncMock()
        process.returncode = 1
        process.stdout = asyncio.StreamReader()
        process.stdout.feed_eof()
        process.stderr = asyncio.StreamReader()
        process.stderr.feed_data(detail.encode())
        process.stderr.feed_eof()
        output = io.StringIO()
        with (patch.object(agent, "cli_path", return_value=Path("pymobiledevice3.exe")),
              patch.object(agent.asyncio, "create_subprocess_exec", AsyncMock(return_value=process)),
              contextlib.redirect_stdout(output)):
            with self.assertRaisesRegex(RuntimeError, "设备拒绝启动 App") as raised:
                await agent.run_cli("developer", "dvt", "launch")
        events = [json.loads(line) for line in output.getvalue().splitlines()]
        self.assertEqual("".join(event["message"] for event in events), detail)
        self.assertNotIn("PasswordRequired", str(raised.exception))
        self.assertNotIn("\n", str(raised.exception))

    async def test_app_list_returns_actual_id_and_always_closes_services(self):
        lockdown = AsyncMock()
        proxy = AsyncMock()
        proxy.__aenter__.return_value = proxy
        proxy.browse.return_value = [{"CFBundleIdentifier": "dev.unfairplayed.helper.TEAM123456",
                                     "CFBundleDisplayName": "Unfairplayed"}]
        with (patch.object(agent, "create_using_usbmux", AsyncMock(return_value=lockdown)),
              patch.object(agent, "InstallationProxyService", return_value=proxy)):
            apps = await agent.installed_apps("device")
            self.assertEqual(proxy.browse.call_args.kwargs["options"], {"ApplicationType": "User"})
            proxy.browse.return_value.append({"CFBundleIdentifier": "com.apple.mobilesafari", "CFBundleDisplayName": "Safari"})
            all_apps = await agent.installed_apps("device", include_system=True)
            self.assertEqual(proxy.browse.call_args.kwargs["options"], {"ApplicationType": "Any"})
            self.assertEqual(all_apps[0], {"bundleId": "com.apple.mobilesafari", "displayName": "Safari"})
        self.assertEqual(apps, [{"bundleId": "dev.unfairplayed.helper.TEAM123456", "displayName": "Unfairplayed"}])
        self.assertEqual(lockdown.__aexit__.await_count, 2)
        self.assertEqual(proxy.__aexit__.await_count, 2)


if __name__ == "__main__":
    unittest.main()
