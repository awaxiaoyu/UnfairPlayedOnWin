# Device Agent

The Windows app speaks JSON Lines to `agent.py`; the agent owns the pinned `pymobiledevice3` process boundary.

## Development environment

```powershell
uv python install 3.12 --install-dir D:\pymobiledevice3\python --no-bin --no-registry
$env:UV_PYTHON_INSTALL_DIR = 'D:\pymobiledevice3\python'
uv venv D:\pymobiledevice3\agent --python D:\pymobiledevice3\python\cpython-3.12.16-windows-x86_64-none\python.exe --seed
uv pip install --python D:\pymobiledevice3\agent\Scripts\python.exe -r .\device-agent\requirements.txt
```

The current development pin is `pymobiledevice3==11.63.0`. The app reads the interpreter path from `UNFAIRPLAYED_DEVICE_AGENT_PYTHON`; the local developer default is `D:\pymobiledevice3\agent\Scripts\python.exe`.

Install the classic desktop iTunes package for Apple Mobile Device Service. Unlock the iPhone and accept its Trust prompt. On iOS 17.4+, pymobiledevice3 can establish its Windows userspace tunnel without an administrator session. iOS 17.0–17.3 requires the upstream Windows tunnel service and its documented driver.

Developer services require Developer Mode and a mounted Developer Disk Image. On iOS 17+, mount it with:

```powershell
pymobiledevice3 mounter auto-mount --udid <UDID>
```

`container.pull` reads through CoreDevice's `appDataContainer` file domain. App Store-signed apps are not container-accessible; the Carrier must be installed with a development profile.

## Protocol

One request and one response per line. Standard output is reserved for JSONL; diagnostics go to standard error. Requests are serialized by the desktop client.

Long commands also emit JSONL `{ "event": "log", "message": "..." }` records before the final response. The desktop writes every chunk to the task log and keeps reading until the final matching response. Cancelling discards the agent process and its children; the next operation uses a fresh protocol connection. Container downloads use a `.partial` file until the command succeeds.

Methods currently implemented:

- `health`
- `device.list`
- `app.list` (installed app display names and actual Bundle IDs; `includeSystem: true` also requests system apps)
- `app.install`
- `app.launch`
- `container.list`
- `container.push`
- `container.pull`

Use **读取已安装 App** in the Carrier page after selecting a device. A unique installed Carrier is selected automatically, including a signing tool's Bundle ID suffix; multiple copies require selection. Launch checks that the exact Bundle ID exists before calling the developer service. CLI tracebacks remain in the streamed task log; the final error and fixed-height status bar show a short summary.

Use **获取手机 App** beside the debugging Bundle ID field to read every app returned by the selected device, including system apps. The dropdown shows each app's display name and actual Bundle ID; selecting an entry fills only the ID. Manual input and saved debugging parameters still work. Being listed does not grant debugging entitlements.

Use **读取导出文件** to select the real IPA in `Documents/Decrypted`. Pull also refreshes the list, selects a sole IPA automatically, and requires an explicit selection when several exist. File listing captures complete stdout JSON independently of diagnostic stderr and the capped log tail. Missing files/directories (Cocoa error 260) produce a short actionable error.

## Offline IPA tools and debugging

`macho.py` and `ipa_tools.py` use only the Python standard library. `ipa_tools.py <request.json>` supports `validate` and `inject`, writes a complete JSON report, and exits with 2 when validation finds encryption or malformed Mach-O. It never clears cryptid to manufacture a successful result.

`debug_tools.py <request.json>` discovers LLDB/Frida environments and downloads version-matched official Gadget binaries. `debug_session.py <request.json>` registers a pinned pymobiledevice3 developer command to keep the selected device tunnel alive for an interactive session. LLDB uses a loopback debugserver forwarder. Windows Frida sessions automatically use `frida_usbmux.py` to reach Apple's USBMUX service through a session-local loopback bridge. They do not reuse the pymobiledevice3 tunnel. Windows pipes replace the upstream POSIX PTY launcher. Frida receives a version-specific `XDG_CACHE_HOME` so its jailed-device Gadget lookup uses the correct cached binary.

Debug targets must already be development-signed and installed. Attach reuses a running PID; LLDB Launch restarts suspended; Frida Spawn uses native `-f`. Session stdout/stderr/stdin are connected to the WPF console and persistent task log. Exit status alone is not proof that an attach succeeded.

Frida 17.28.1 can try native USB before USBMUX and abort on `failed to open USB device: Input/Output Error` without reaching the working Apple connection. The bridge gives the selected USBMUX discovery entry a trailing-hyphen alias to keep it separate from the native USB entry. Windows Frida's device-name lookup strips hyphens, so the alias still resolves the same physical device. Pair-record requests map back to the real UDID, and successful Connect streams are relayed without inspecting their contents. Only the debugger subprocess receives `USBMUXD_SOCKET_ADDRESS`; no global environment, driver, device identity or signature is changed. Closing the session closes active connections and the temporary listener. An existing TCP `USBMUXD_SOCKET_ADDRESS` is respected as the upstream endpoint.

On the connected test iPhone, the bridge restored Frida app enumeration and removed the native USB-open error. Telegram PID attach then returned `unable to attach to the specified process`; this is a separate failure and is not reported as successful debugging. App enumeration does not establish the target's debugging entitlement. The original debugger error is retained.

See [the implementation architecture](../docs/IMPLEMENTATION.md) for request lifecycle, task recovery semantics, and verification limits.
