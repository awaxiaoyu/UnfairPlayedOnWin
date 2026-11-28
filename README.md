# UnfairPlayedOnWin

独立的 Windows 桌面版工程。当前主流程是把目标 IPA 嵌入未签名 Carrier 模板，输出一个新的未签名 Carrier IPA，再交给 AltStore/SideStore 手动签名安装。

## 当前状态

- WPF / .NET 10 solution 已初始化。
- 本地 IPA 导入、ZIP 结构检查和 SHA-256 指纹已经实现。
- 已实现“未签名 Carrier 模板 + 目标 IPA → 未签名 Carrier IPA”的本地生成，自动复制 SINF replication paths。
- Device Agent 已接入 `pymobiledevice3` 11.63.0；健康检查与 Windows usbmux 设备枚举接口已经工作。
- UI 主流程只有“导入目标 IPA”和“生成未签名 Carrier IPA”；Carrier 模板内置在发布目录，设备验证相关控件收在“设备验证（可选）”折叠区。
- 2026-11-28 实测：iPhone 17,2 / iOS 27.0 可通过 USB 枚举、配对并建立 no-root userspace tunnel；Developer Mode 已启用，`developer dvt launch` 可启动 App，CoreDevice 可列出开发签名 App 的 `appDataContainer/Documents`。
- 已实测嵌入链路：BlackmagicCam 导出得到 `BlackmagicCam-PARTIAL.ipa`，主 App 和主要 Framework/Extension 均出现 `[DECRYPTED]`；仅有 WatchOS 两个二进制失败，属于预期。
- `carrier-template-build.yml` 在 macOS runner 构建未签名 Carrier 模板；Windows 端把目标 IPA 嵌入该模板。
- 外部 Documents IPA 模式仅保留为实验路径；实测 `mremap` 返回 `ENOMEM`/`EPERM`，不能作为可靠解密流程。
- Carrier 源码增加了 `FPD_INPUT` 单文件选择和明文 `cryptid=0` 处理；重新构建并重新签名 Carrier 后即可使用，避免把 Carrier 自身和目标 IPA 一起扫描。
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
dotnet restore .\UnfairPlayedOnWin.slnx
dotnet build .\UnfairPlayedOnWin.slnx -c Release
dotnet run --project .\src\UnfairPlayedOnWin.App
```

## 使用流程

1. 启动 Windows 应用，点击“导入 IPA”选择目标 IPA。
2. 在列表里点选目标 IPA，点击“生成未签名 Carrier IPA”，保存产物。
3. 将产物交给 AltStore/SideStore 手动签名并安装到 iPhone。
4. 启动 App 触发设备端导出；需要时用“设备验证（可选）”中的工具从 `Documents/Decrypted` 拉回结果。

成功标准不是“App 启动了”或“IPA 文件存在”，而是设备日志出现 `[DECRYPTED]`、`wrote ...-decrypted.ipa`，并且 Windows 端后续 Mach-O 校验全部 `cryptid=0`。WatchOS 二进制当前允许失败，输出文件名通常带 `-PARTIAL`。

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
dotnet test .\UnfairPlayedOnWin.slnx -c Release
dotnet publish .\src\UnfairPlayedOnWin.App\UnfairPlayedOnWin.App.csproj `
  -c Release -r win-x64 --self-contained true -o .\artifacts\UnfairPlayedOnWin
```

`.github/workflows/windows-ci.yml` 会在 Windows runner 上构建、测试并上传应用 artifact。

## macOS 辅助 App 构建（初版）

`.github/workflows/carrier-build.yml` 固定 checkout 原 macOS/iOS 源码 commit，在 macOS runner 下载临时 Release 中的 `input.ipa`，嵌入辅助 App、使用开发证书签名并上传 1 天有效的 Actions artifact。该 workflow 不连接 iPhone。执行前在私有仓库配置以下 Actions secrets：

- `APPLE_TEAM_ID`
- `APPLE_CERTIFICATE_BASE64`：P12 文件的单行 Base64
- `APPLE_CERTIFICATE_PASSWORD`
- `APPLE_PROFILE_BASE64`：development `.mobileprovision` 的单行 Base64；必须包含目标设备且 App ID 匹配 Carrier Bundle ID

本地手动触发示例（客户端 GitHub API 尚未接入）：

```powershell
$task = [guid]::NewGuid().ToString()
$tag = "task-$task"
gh release create $tag C:\path\to\encrypted.ipa#input.ipa `
  --repo awaxiaoyu/UnfairPlayedOnWin --draft --title $tag
$sha = (Get-FileHash C:\path\to\encrypted.ipa -Algorithm SHA256).Hash.ToLower()
gh workflow run carrier-build.yml --repo awaxiaoyu/UnfairPlayedOnWin `
  -f task_id=$task -f release_tag=$tag -f input_sha256=$sha `
  -f carrier_bundle_id=TEAM.ORG.Carrier
```

完成后从该 run 下载 `carrier-<task-id>` artifact。随后可在 Windows 应用「设备操作」面板选择 Carrier IPA，分步安装、启动导出和拉回 IPA。正式实现还需补 Windows 端的 Release 上传、workflow 状态/产物管理、密钥存储与结果 hash 校验。
