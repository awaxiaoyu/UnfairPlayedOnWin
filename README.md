# Unfairplayed.Windows

独立的 Windows 桌面版工程。iPhone 通过 USB 连接 Windows；GitHub Actions 的 macOS runner 负责构建和签名 iOS 辅助 App，不连接设备。

## 当前状态

- WPF / .NET 10 solution 已初始化。
- 本地 IPA 导入、ZIP 结构检查和 SHA-256 指纹已经实现。
- Device Agent 已接入 `pymobiledevice3` 11.63.0；健康检查与 Windows usbmux 设备枚举接口已经工作。
- App install、DVT launch 和 Documents pull 命令已封装在 Agent 中，仍需连接目标 iPhone 做实机操作验证。
- 当前开发机 Apple Mobile Device Service 正在运行；此刻没有发现连接的 iPhone。
- 完整目标架构见 [`WINDOWS_ARCHITECTURE.md`](WINDOWS_ARCHITECTURE.md)。

## 开发环境

- Windows 10/11 x64
- .NET SDK 10.0.401 或兼容的 .NET 10 feature band
- Device Agent 使用独立 Python 3.12 虚拟环境与锁定版 `pymobiledevice3`
- iPhone USB 驱动由 Apple Mobile Device Service 提供

## 构建

```powershell
dotnet restore .\Unfairplayed.Windows.slnx
dotnet build .\Unfairplayed.Windows.slnx -c Release
dotnet run --project .\src\Unfairplayed.Windows.App
```

运行设备探测前准备独立 Python 环境：

```powershell
uv python install 3.12 --install-dir D:\pymobiledevice3\python --no-bin --no-registry
$env:UV_PYTHON_INSTALL_DIR = 'D:\pymobiledevice3\python'
$env:UV_PROJECT_ENVIRONMENT = 'D:\pymobiledevice3\agent'
uv sync --project .\device-agent --locked `
  --python D:\pymobiledevice3\python\cpython-3.12.16-windows-x86_64-none\python.exe
```

`UNFAIRPLAYED_DEVICE_AGENT_PYTHON` 可覆盖 Agent Python 路径。Device Agent 的版本锁、协议和 Windows/iOS 前置条件见 [`device-agent/README.md`](device-agent/README.md)。

## 测试与发布

```powershell
dotnet test .\Unfairplayed.Windows.slnx -c Release
dotnet publish .\src\Unfairplayed.Windows.App\Unfairplayed.Windows.App.csproj `
  -c Release -r win-x64 --self-contained true -o .\artifacts\Unfairplayed.Windows
```

`.github/workflows/windows-ci.yml` 会在 Windows runner 上构建、测试并上传应用 artifact。
