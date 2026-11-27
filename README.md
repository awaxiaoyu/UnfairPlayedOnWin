# Unfairplayed.Windows

独立的 Windows 桌面版工程。iPhone 通过 USB 连接 Windows；GitHub Actions 的 macOS runner 负责构建和签名 iOS 辅助 App，不连接设备。

## 当前状态

- WPF / .NET 10 solution 已初始化。
- 本地 IPA 导入、ZIP 结构检查和 SHA-256 指纹已经实现。
- Device Agent 已接入 `pymobiledevice3` 11.63.0；健康检查与 Windows usbmux 设备枚举接口已经工作。
- UI 已提供选择已签名辅助 IPA、安装、发送 `FPD_AUTORUN=export` 启动请求、从 `Documents/Decrypted` 拉取文件和归档结构检查的分步操作。
- 2026-11-28 实测：iPhone 17,2 / iOS 27.0 可通过 USB 枚举、配对并建立 no-root userspace tunnel；Developer Mode 已启用，`developer dvt launch` 可启动 App，CoreDevice 可列出开发签名 App 的 `appDataContainer/Documents`。
- 尚未执行辅助 App 安装、目标 App 启动或导出；可用 AltStore/SideStore 安装 unsigned helper template，或配置 Apple 签名 Secrets 后由 macOS workflow 生成签名 helper IPA。
- 新增 `helper-template-build.yml`：在 macOS runner 构建未签名 helper IPA，可交给 AltStore/SideStore 或后续 Windows 签名流程处理。
- 当前 helper 源码还包含 `FPD_AUTORUN=ipa` 模式，可处理 Documents 中的 IPA；这一方向可实现“签名一次通用 helper，之后按任务推送 IPA”。
- 当前版本只做 ZIP 结构检查和 SHA-256，不会把结果误报为 cryptid 全架构验证通过。
- 私有 GitHub 仓库尚未配置 Apple 签名 Secrets；辅助 App 的真实签名构建仍未验证。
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

## macOS 辅助 App 构建（初版）

`.github/workflows/helper-build.yml` 固定 checkout 原 macOS/iOS 源码 commit，在 macOS runner 下载临时 Release 中的 `input.ipa`，嵌入辅助 App、使用开发证书签名并上传 1 天有效的 Actions artifact。该 workflow 不连接 iPhone。执行前在私有仓库配置以下 Actions secrets：

- `APPLE_TEAM_ID`
- `APPLE_CERTIFICATE_BASE64`：P12 文件的单行 Base64
- `APPLE_CERTIFICATE_PASSWORD`
- `APPLE_PROFILE_BASE64`：development `.mobileprovision` 的单行 Base64；必须包含目标设备且 App ID 匹配 helper Bundle ID

本地手动触发示例（客户端 GitHub API 尚未接入）：

```powershell
$task = [guid]::NewGuid().ToString()
$tag = "task-$task"
gh release create $tag C:\path\to\encrypted.ipa#input.ipa `
  --repo awaxiaoyu/Unfairplayed.Windows --draft --title $tag
$sha = (Get-FileHash C:\path\to\encrypted.ipa -Algorithm SHA256).Hash.ToLower()
gh workflow run helper-build.yml --repo awaxiaoyu/Unfairplayed.Windows `
  -f task_id=$task -f release_tag=$tag -f input_sha256=$sha `
  -f helper_bundle_id=TEAM.ORG.helper
```

完成后从该 run 下载 `helper-<task-id>` artifact。随后可在 Windows 应用「设备操作」面板选择 helper IPA，分步安装、启动导出和拉回 IPA。正式实现还需补 Windows 端的 Release 上传、workflow 状态/产物管理、密钥存储与结果 hash 校验。
