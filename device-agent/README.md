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

Methods currently implemented:

- `health`
- `device.list`
- `app.install`
- `app.launch`
- `container.push`
- `container.pull`
