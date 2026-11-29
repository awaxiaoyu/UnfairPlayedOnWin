# UnfairPlayedOnWin 架构设计

> **2026-11-29 实现更新：当前架构、模块接口、调试会话、任务恢复和验证边界见 [实施架构](docs/IMPLEMENTATION.md)。**
>
> 下文保留为 2026-11-27/28 的历史方案。其 SQLite、云端签名和 macOS 注入步骤已不作为当前实现要求：现在使用 Windows 本地注入、原子 JSON 任务记录和手动签名；macOS Actions 只需在更新 iOS Carrier 模板时使用。

## 历史方案

- **状态**：按实测结果收敛后的实施设计
- **资料核对日期**：2026-11-27
- **产品形态**：独立 Windows 桌面应用；iPhone 通过 USB 直连 Windows；GitHub Actions 的 macOS runner 只承担需要 Apple 工具链的构建、签名和 IPA 后处理。
- **项目关系**：新建 Windows solution 和代码，不把现有 SwiftUI 桌面应用、macOS Python backend 或 Bash 脚本包装成 Windows 运行时依赖。现有仓库作为产品行为与 iOS 辅助 App 实现参考。
- **初始部署假设**：单个开发者/单个私有执行仓库，签名 profile 由该部署维护并覆盖其目标设备。公开分发给多个用户时，每个用户独立配置签名与执行仓库，或另行建设托管服务；V1 不提供共享签名 SaaS。

## 0. 实现状态（2026-11-28）

- Windows 私有仓库已创建；WPF/.NET 10 客户端已支持 IPA 导入、ZIP 结构预检和 SHA-256 计算。
- Device Agent 已锁定 `pymobiledevice3==11.63.0`；健康检查、USB 设备枚举、辅助 App 安装、带环境变量启动和 Documents 文件拉取接口已实现。UI 已提供分步操作。
- 2026-11-28：已连接 iPhone；Windows USB 枚举、lockdown 配对读取、Developer Mode 检查、iOS 27.0 DVT userspace tunnel/device-information 查询通过。尚未安装辅助 App，故未运行设备端导出。
- `.github/workflows/windows-ci.yml` 已在 GitHub Windows runner 上通过测试、x64 publish 和 artifact 上传。
- `.github/workflows/carrier-build.yml` 与 `build/carrier-build.sh` 已实现；macOS validate-only workflow 成功，签名 job 按设计跳过。GitHub 仓库尚无 Apple 签名 Secrets，实际签名构建未验证。
- GitHub Release 上传、workflow 触发/轮询、artifact 下载和 Windows 客户端密钥管理尚未实现；目前可用 `gh` CLI 手动触发辅助 App 构建。
- 2026-11-28：嵌入 Carrier 路线在 iPhone 17,2 / iOS 27.0 上实测成功。BlackmagicCam 主 App 与主要 Framework/Extension 全部出现 `[DECRYPTED]`，输出 `BlackmagicCam-PARTIAL.ipa`；仅 WatchOS 两个 Mach-O 因平台限制失败。
- 外部 Documents IPA 路线实测失败：`mremap` 返回 `ENOMEM`/`EPERM`，`fairplayd` 需要已安装 bundle 内的 `SC_Info`；因此它只保留为实验入口，不再作为主流程。
- 当前收敛的主输出是“未签名 Carrier IPA”：Windows 本地把目标 App 嵌入 Carrier 模板，用户用 AltStore/SideStore 手动签名安装。
- Windows IPA 检查目前只验证 ZIP 结构并算 SHA-256；Mach-O 全架构 `cryptid` 验证仍是待实现项，不能把结构有效等同于已脱壳。

## 1. 架构决策摘要

### 1.1 目标

重写一个 Windows 原生桌面版本，覆盖以下主流程：

1. 导入或下载加密 IPA。
2. 读取 IPA 元数据，加入本地库并验证输入。
3. Windows 将目标 App 嵌入未签名 Carrier 模板，生成新的未签名 Carrier IPA。
4. 用户将未签名 Carrier IPA 交给 AltStore/SideStore 手动签名并安装到 iPhone。
5. 请求设备运行辅助 App，或使用设备工具读取日志和容器。
6. 从辅助 App 的 Documents 容器取回脱壳 IPA 和日志（可选验证步骤）。
7. 在 Windows 上检查每个 Mach-O 架构的加密状态，只有完整验证通过才将任务标为成功。
8. 可选地将脱壳 IPA、用户提供的 dylib 和配置交给第二个 macOS workflow 注入并重签名，再由 Windows 安装。

**关键边界：**

- 砸壳代码仍运行在 iPhone 上；GitHub Actions 只负责生成 Carrier 模板或可选签名，不连接手机，也不负责设备操作。
- Windows 是任务状态的权威记录端；GitHub Actions 是一次性构建执行器，不是产品的常驻后端。
- Actions 不是 Windows App 的运行前置服务。只有使用需要 Xcode、`codesign`、`lipo`、`install_name_tool` 的操作时，才创建相应 macOS workflow。
- 不复用当前 macOS 桌面 UI。保留可核实的业务行为和 iOS 辅助 App，不假设 SwiftUI / AppKit / `fcntl` / `xcrun` 能在 Windows 运行。

**可行性判断：完整链路可以跑通；没有发现必须让 iPhone 连 Mac 的架构阻塞点。**Windows USB 设备栈的上游实现已经覆盖设备发现、App 安装、DVT launch 的环境变量和 App Documents 文件拉取；iOS 辅助 App 也已有 `FPD_AUTORUN` 与 Documents 导出路径。尚未验证的是本项目把这些接口接好后，在目标 Windows 安装环境与具体 iPhone/iOS 组合上的端到端结果，不是这些步骤原则上做不到。[S6][S7]

### 1.2 Windows 技术选型

- UI 与应用主进程：**C#、WPF、`.NET 10 LTS`、`net10.0-windows`、x64**。
- 设备通讯：独立的 **Device Agent** 进程，第一版采用 `pymobiledevice3`，由 C# 通过 JSON Lines 标准输入/输出与其通信。
- IPA 文件处理：C# Core 中的 ZIP/路径校验、plist reader、Mach-O / FAT 解析及 SHA-256 校验；外部命令不得作为 IPA 验证逻辑的唯一来源。
- 本地状态：SQLite 保存任务、设备、路径索引和运行元数据；JSONL 保存可追加、可恢复的任务日志。
- 云端构建：私有 GitHub 执行仓库、`workflow_dispatch`、临时 draft Release 输入资产、Actions artifact 输出。
- 发布：自包含 `win-x64` 应用包和签名安装包。安装器是否使用 MSIX 由代码签名证书和实际发布渠道决定，不把证书签发流程当作产品功能。

选择 `.NET 10 LTS`；微软支持周期列出的支持结束日期为 **2028-11-14**。WPF 是 Windows-only 桌面框架。[S1][S2]

### 1.3 V1 边界

**V1 必须交付：**

- Windows 上的 IPA 导入、库、搜索、基础元数据和结果校验。
- USB 设备发现与用户配对状态。
- GitHub macOS 构建闭环。
- 辅助 App 安装、启动、日志读取、导出文件拉取。
- 任务取消、断线识别、重启恢复和错误定位。
- 可复现的 Windows CI、安装包和设备测试记录。

**不列入 V1 验收：**

- 把 iOS 设备接到 GitHub runner。
- 让 GitHub 托管 runner 充当常驻、可接入桌面客户端的 macOS 服务。
- Windows 上重新实现 Apple 签名服务、Mach-O 签名引擎、LLDB 全功能远程调试器。
- 让 Windows 版后台偷偷上传 IPA；云端构建前必须由用户发起任务并能看到上传、任务和清理状态。
- 多用户 SaaS、中央任务数据库、远程设备池或团队权限系统。

## 2. 总体部署图

```text
┌────────────────────────────── Windows 11 x64 ──────────────────────────┐
│                                                                        │
│  WPF UI / ViewModels                                                   │
│       │                                                                │
│  Application Services ── Task Coordinator ── SQLite + JSONL logs      │
│       ├── Local IPA Library / Metadata / Cryptid Validator              │
│       ├── GitHub Actions Client ── HTTPS ── Private Execution Repo     │
│       └── Device Client ── JSONL IPC ── Device Agent (pymobiledevice3)  │
│                                                  │                     │
└──────────────────────────────────────────────────┼─────────────────────┘
                                                   │ Apple Mobile Device Service
                                                   │ USB / paired lockdown / DVT
                                                   ▼
                                          ┌────────────────────┐
                                          │ iPhone / iPad       │
                                          │ Carrier App          │
                                          │ EmbeddedPayload     │
                                          │ Documents/Decrypted │
                                          └────────────────────┘

┌────────────────────────── GitHub private execution repo ─────────────────┐
│                                                                          │
│ carrier-build workflow (macOS runner)                                     │
│   fetch input IPA → embed → xcodebuild → sign → validate → artifact     │
│                                                                          │
│ ipa-postprocess workflow (macOS runner; optional feature path)           │
│   fetch decrypted IPA + dylibs → inject → sign → validate → artifact   │
│                                                                          │
│ windows-ci workflow (Windows runner)                                     │
│   restore → build → unit tests → publish win-x64                         │
└──────────────────────────────────────────────────────────────────────────┘
```

GitHub 托管 runner 包括 macOS 和 Windows 虚拟机。Runner 的容量和规格由 GitHub 提供的镜像决定；Xcode DerivedData 与 IPA 解包会竞争磁盘空间，因此 workflow 必须在运行时检查可用磁盘并在不足时明确失败。输入与输出需用 Release assets / Actions artifacts 明确传递，不能依赖 runner 的本地文件在另一个 job 或下一次任务中存在。[S3]

## 3. 新代码库结构

Windows 实现放入独立目录/solution；首阶段不要迁移、格式化或重构现有 macOS 源码：

```text
UnfairPlayedOnWin.sln
src/
  UnfairPlayedOnWin.App/              WPF Views、ViewModels、DI、窗口生命周期
  UnfairPlayedOnWin.Application/      用例、命令、任务协调、事件和 DTO
  UnfairPlayedOnWin.Domain/            IPA、Device、SigningProfile、Job、Result 模型
  UnfairPlayedOnWin.Infrastructure/   SQLite、GitHub API、ZIP/plist/Mach-O、本地日志
  UnfairPlayedOnWin.DeviceAgent/       Python sidecar 打包、启动和 JSONL IPC host
  UnfairPlayedOnWin.Cli/               可选：诊断/CI 命令入口，与桌面共用 Application
tests/
  UnfairPlayedOnWin.Domain.Tests/
  UnfairPlayedOnWin.Infrastructure.Tests/
  UnfairPlayedOnWin.Application.Tests/
  UnfairPlayedOnWin.DeviceContract.Tests/
build/
  actions/
    windows-ci.yml
    carrier-build.yml
    ipa-postprocess.yml
  scripts/
docs/
  WINDOWS_ARCHITECTURE.md
```

依赖方向保持单向：

```text
App → Application → Domain
Infrastructure → Application contracts + Domain
DeviceAgent → device protocol only
Tests → 被测项目
```

`Domain` 不依赖 WPF、SQLite、GitHub SDK 或设备库。`Application` 定义 `IDeviceClient`、`IBuildService`、`IIpaRepository` 和 `ISigningJobService` 等接口；平台实现留在 Infrastructure。UI 只呈现任务状态，不直接运行命令或解析 IPA。

## 4. 组件设计

### 4.1 WPF 应用

页面按原版工作流组织，但重新实现控件和状态：

1. **本地 IPA**：导入、拖放、搜索、加密状态、元数据和重新处理。
2. **App Store 搜索/下载**：搜索列表、Apple Account 下载器配置和下载进度。
3. **设备与签名配置**：连接设备、辅助 App Bundle ID、GitHub 构建仓库/凭据状态、安装参数。
4. **任务详情**：阶段进度、当前设备、workflow run 链接、日志、取消/重试、输出路径。
5. **注入与重签名**：选脱壳 IPA、dylib、是否保留扩展和签名档案配置。
6. **调试**：Frida 状态、会话信息、可用的设备调试操作。LLDB 是否纳入 Windows 版发布前，需通过单独的端到端 spike 验证 Windows host 与目标 iOS 版本的组合。

用 MVVM 和 `IProgress<TaskEvent>` / `CancellationToken` 更新界面。耗时步骤在后台运行；UI 不持有设备连接或 GitHub HTTP 请求的状态机。

### 4.2 本地 Application / Task Coordinator

`TaskCoordinator` 是本机唯一的任务调度入口：

- 每个设备最多一个会改变设备状态的任务。
- 每个本地输出路径由一个任务持有，避免同名文件覆盖。
- 单一任务有稳定 `TaskId`，传给 GitHub workflow、日志、artifact 名称和结果清单。
- 中断可恢复任务先读取持久状态与远端 run 状态，再决定从上次已确认阶段继续；已完成的远端构建不得因 UI 重启而重复创建。
- 每个阶段产生结构化事件：`TaskStarted`、`StageChanged`、`Progress`、`LogLine`、`ArtifactReady`、`DeviceDisconnected`、`TaskFailed`、`TaskCompleted`。
- 任务日志追加落盘；窗口仅显示尾部，完整日志不受 UI 缓冲上限影响。

### 4.3 IPA Library / 验证器

实现分为两层：

- `CarrierIpaBuilder`：把未签名 Carrier 模板与目标 IPA 合并成新的未签名 Carrier IPA；解析 `SC_Info/Manifest.plist`，复制 SINF replication paths，跳过 WatchOS 路径；输出为原子写入的 IPA。
- `IpaInspector`：非解压检查 ZIP 结构、主 App、大小和 SHA-256；后续增加 Mach-O / FAT / `cryptid` 验证。

IPA Library 的整体目标仍包括：

- 使用 ZIP central directory 读取包内容；检查绝对路径、`..`、重复路径、符号链接与异常压缩尺寸。
- 解析 `Payload/*.app/Info.plist`（binary plist 和 XML plist），取 Bundle ID、名称、版本、主可执行文件、图标候选。
- 缓存项按绝对路径、文件大小、修改时间及内容哈希策略失效；缓存不改变输入 IPA。
- Mach-O 检查覆盖 thin、FAT32、FAT64、大小端和全部架构切片；读取所有 `LC_ENCRYPTION_INFO(_64)` 的 `cryptid`，无法解析时不得显示为“已脱壳”。
- 输出状态分开表达：`encrypted`、`decrypted`、`partial`、`invalid`、`unknown`；仅 `decrypted` 且全切片校验通过可以直接进入重签名/安装流程。
- 图标解码错误不影响 IPA 任务；UI 用占位图并记录元数据警告。

二进制 plist 处理封装在 `IPropertyListReader`，以 fixture 测试锁定依赖和结果；不要在 UI、下载和构建服务中各自解析 plist。

### 4.4 Windows Device Agent

第一版采用 `pymobiledevice3` 作为独立设备适配器，而非在 C# 里重写 Apple usbmux / lockdown / DVT 通讯。对应能力和本项目映射如下：

| 本项目动作 | 设备适配实现 | 已知前置条件 |
|---|---|---|
| 枚举/配对 | `usbmux list`、lockdown pairing | Windows 安装 iTunes 桌面版以提供 Apple Mobile Device Service；设备解锁并在手机上确认 Trust。 |
| 安装辅助 App | `apps install --udid <UDID> --streaming carrier.ipa` | 辅助 App 签名/profile 有效，profile 包含此设备。 |
| 启动并传入 autorun | `developer dvt launch --udid <UDID> --env FPD_AUTORUN=export --env FPD_EXIT=1 <bundle-id>` | 开启 iOS Developer Mode；iOS 17.4+ Windows 可用内置无管理员 userspace tunnel；iOS 17.0–17.3 Windows 需管理员启动 `tunneld`；iOS <17 的 DVT 需要 DDI。 |
| 拉取导出 IPA | `apps pull --udid <UDID> --documents <bundle-id> Decrypted/<name>-decrypted.ipa <local-path>` | 通过 app container 文件服务读取 Documents；`--documents` 令远程路径以 Documents 为根。现有辅助 App 已启用 `UIFileSharingEnabled`。 |

上述命令/接口在上游文档中已有对应实现。尤其要区分：**DVT launch 与 App 文件拉取是两条不同服务路径**。DVT launch 使用 iOS developer services；Windows 上 iOS 17.4+ 可由工具自动建立无管理员 userspace tunnel，17.0–17.3 则需管理员运行 `tunneld`。文件拉取使用 `apps pull --documents` 的 App 容器文件服务，按 usbmux 传输，不依赖 DVT tunnel。`developer core-device` 的容器文件服务另有 DDI 条件，本设计不把它作为必要依赖。[S6][S7]

Windows 端的未知项因此收敛为一个清晰的集成验收：固定 `pymobiledevice3` 版本，在目标 Windows 上实测“枚举 → 安装 → DVT 带环境变量启动 → AFC 拉取并校验文件”。iOS 17.0–17.3 需要额外管理员环境；它是该系统版本的已知先决条件，不代表整条架构不可行。Device Agent 有版本锁定和启动自检，回传其版本、Python 版本、Apple Mobile Device Service 可见性、可枚举 UDID 与错误码；WPF 只依赖本项目的 JSONL 协议，不解析 CLI 人类可读文本。[S6][S7]

**Sidecar 协议示意：**

```json
{"id":"req-42","method":"device.list","params":{}}
{"id":"req-43","method":"app.install","params":{"udid":"...","ipa":"C:\\...\\carrier.ipa"}}
{"id":"req-44","method":"app.launch","params":{"udid":"...","bundleId":"dev.example.carrier","environment":{"FPD_AUTORUN":"export","FPD_EXIT":"1"}}}
{"id":"req-45","method":"container.pull","params":{"udid":"...","bundleId":"dev.example.carrier","relativePath":"Documents/Decrypted/App-decrypted.ipa","destination":"C:\\...\\App-decrypted.ipa"}}
```

每行一个 JSON 对象；响应含相同 `id`、`ok`、`result` 或稳定的 `error.code` / `error.message`。较大文件由 Agent 直接写入目标文件路径，IPC 只传状态和进度，避免把 IPA 字节写入 stdout。标准输出只承载 JSONL；诊断日志写 stderr，再由 host 转为本地任务日志。调用必须支持取消 token 和超时。

**许可证门槛：**`pymobiledevice3` 声明 GPL-3.0-or-later。Agent 保持独立进程边界便于维护和更新，但进程隔离本身不构成许可证结论；Windows 版的分发方式、源码提供和 NOTICE 必须经过许可证兼容性审查。[S8]

### 4.5 GitHub Actions Client

职责仅限远程构建任务：

- 校验用户配置的 GitHub host、owner/repo 和 workflow 文件名；只允许配置过的私有执行仓库。
- 上传输入资产、触发 `workflow_dispatch`、获取 `run_id`、轮询状态、读取 job 摘要、获取 artifact 元信息与下载 URL、取消 run、清理临时数据。
- 对所有下载验证 HTTP 状态、大小上限和 SHA-256；对所有 API 请求做速率限制退避，并区分认证、权限、限额、workflow 失败和网络超时。
- 不在日志输出 Authorization header、PAT、Apple 凭证、P12 密码或签名文件内容。
- 不把 Github API、Release asset 和 Actions artifact 的状态当成 iPhone 端任务成功；最终成功以手机输出文件存在且本地 Mach-O 全量验证通过为准。

创建 workflow dispatch 使用细粒度 PAT 时，需要对目标仓库授予 Actions write；查询/下载 artifacts 需要 Actions read，删除 artifact 需要 Actions write。创建 Release 和上传资产需要目标仓库 Contents write。Windows 客户端仅从 Windows Credential Manager 取 token，运行期间放内存，设置页显示仓库范围、权限检查和凭据到期/失效状态。[S9][S10][S11]

### 4.6 macOS Build Workflow

workflow 做成可审查、可固定 commit 的小型构建入口，不接受任意 shell、分支脚本或客户端传入的命令：

1. 只接受 `workflow_dispatch`，且 `ref` 固定为受保护的执行仓库主分支/发布 tag。
2. 校验 `task_id`、输入 Release tag/asset 名、输入 SHA-256、固定 Carrier Bundle ID 和预配置的签名 profile 名称。设备 UDID 留在 Windows 本地，不传入 GitHub workflow；profile 必须预先覆盖本次目标设备。
3. 下载并校验输入加密 IPA。
4. 执行现有 `embed_ipa.sh` 所表达的打包语义：将目标 `.app` 放入辅助 App `EmbeddedPayload`，按 Manifest 复制关联 SINF。
5. 运行 `xcodebuild`，不连接设备；使用与输入 UDID 匹配的 development provisioning profile 和开发证书签名。
6. 用临时 Keychain 导入签名证书；workflow 退出时清理 keychain、临时文件、解压目录。
7. 校验 `Unfairplayed.app` 的 Bundle ID、嵌入 profile、签名有效性、产物路径和 SHA-256。
8. 生成 `carrier.ipa`、构建日志和 `manifest.json`，上传到短保留期 Actions artifact。
9. Windows 下载后校验 artifact digest、manifest 内 IPA hash、Bundle ID、task_id、input hash、源码 commit 和 workflow run ID。

**签名方式：**V1 使用手动配置的签名证书 P12、密码和 provisioning profile；构建 profile 必须绑定辅助 App 的 App ID、签名证书和已注册设备。单用户部署由维护者预先确认 profile 包含 Windows 端所选设备；UDID 不传给 Actions。Windows 端只保存普通 GitHub 访问凭据，不保存 Apple 私钥。自动申请设备 profile、个人团队 profile 续期等属于后续运维能力，不作为本地安装主路径。[S14]

**大文件入口：**Windows 为每个任务创建唯一 draft Release（例如 `task-<uuid>`），以原始二进制流上传输入 IPA；workflow 从同一私有仓库读取指定 tag/asset。Windows 端按产品配置执行文件大小上限检查，runner 在下载后、解包前再次检查剩余磁盘空间；超限或空间不足时明确失败，不切换到未配置的其他传输通道。workflow 完成且 Windows 收到结果后，删除临时 Release 资产/Release。GitHub 上传 API 使用 Release 返回的 upload URL；Windows 在任务中记录上传和下载的文件大小及 SHA-256。[S10][S11]

**Artifact 生命周期：**产物 artifact 请求设置为 1 天保留（需符合仓库保留策略），并在 Windows 下载、验证成功后主动删除；任务记录只保留 task id、hash、结果路径、构建 commit 和状态。[S12][S13]

## 5. 端到端任务流程

### 5.0 当前主路径：生成未签名 Carrier IPA

```text
carrier-template-build.yml
  → carrier-template-unsigned.ipa
  → Windows 内置模板 + CarrierIpaBuilder(template, target)
  → <Target>-carrier-unsigned.ipa
  → AltStore/SideStore 手动签名安装
  → iPhone 内嵌 EmbeddedPayload 解密
  → Documents/Decrypted/<Target>-PARTIAL.ipa
  → Windows 可选拉取与日志/cryptid 校验
```

关键实现文件：

- `src/UnfairPlayedOnWin.Core/CarrierIpaBuilder.cs`
- `src/UnfairPlayedOnWin.App/MainWindow.xaml.cs`：主 UI 只暴露导入目标 IPA 和生成按钮；模板从 `assets/carrier-template-unsigned.ipa` 内置加载。
- `assets/carrier-template-unsigned.ipa`：随 Windows 发布包一起分发的 Carrier 模板。
- `tools/build_carrier_ipa.py`：独立 CLI 参考实现，便于和 C# 产物交叉验证。

成功标准：

- 设备日志出现每个目标 Mach-O 的 `[DECRYPTED]`。
- `wrote <App>-PARTIAL.ipa` 或 `wrote <App>-decrypted.ipa`。
- Windows 侧后续 Mach-O 全架构 `cryptid=0` 校验通过。

WatchOS 二进制当前允许失败；输出文件名带 `-PARTIAL` 是正常结果。

### 5.1 脱壳：输入 IPA → iPhone 输出 IPA

```text
User
 │ 选择 IPA + 设备
 ▼
Windows App
 ├─ 读元数据、ZIP 路径预检、hash、检查文件大小
 ├─ 确认 UDID、配对状态、Developer Mode/服务能力
 ├─ 建 SQLite Task(task_id, input_hash, udid, stage=VALIDATED)
 ├─ 建唯一 draft Release、上传输入 IPA
 ├─ workflow_dispatch(task_id, release_tag, input_sha256, profile_slot, bundle_id)
 ├─ 持久化 run_id；展示 GitHub run 状态
 ▼
GitHub macOS runner
 ├─ 下载资产，重新校验 input_sha256
 ├─ 解包 / embed / xcodebuild / 手动签名
 ├─ 校验 carrier.ipa 和 manifest
 └─ 上传 carrier-build-<task_id> artifact
 ▼
Windows App
 ├─ 下载对应 run 的 artifact，不按名称匹配“最新一个”
 ├─ 校验 artifact 元数据、manifest、IPA SHA-256
 ├─ 安装到选定 UDID；确认安装信息里的 Bundle ID 与任务一致
 ├─ 通过 Device Agent 启动 Carrier，传 FPD_AUTORUN=export、FPD_EXIT=1
 ├─ 读取 app log，等待完成/失败，支持中断和断线后重连继续
 ├─ 将 Documents/Decrypted 下的结果拉回本地
 ├─ 验证 ZIP、Payload、每个 Mach-O slice 的 cryptid
 ├─ 完整：写入本地库、任务 COMPLETED
 └─ PARTIAL / invalid：保留文件和日志，任务标为 PARTIAL / FAILED
```

现有 iOS 辅助 App 已在 `iOS/Unfairplayed/Info.plist` 开启 `UIFileSharingEnabled`；`main.m` 的嵌入导出会将 IPA 写到 `Documents/Decrypted/`，运行逻辑读取 `FPD_AUTORUN=export` 和 `FPD_EXIT`。因此 Windows 重写重点是“构建产物交接 + USB 安装/启动 + Documents 拉取”，不是另写一套 iOS 解密内核。

**断点续做规则：**

- 上传完成但尚未 dispatch：用同一个 release asset 和 task id 发起。
- 已有 `run_id`：先查询原 run，不新建重复构建。
- 构建完成但客户端关闭：重启时找到该任务的 artifact，继续下载。
- 已安装但启动/导出失败：保留远端 Carrier IPA 与本地 session 元数据，只重试设备阶段。
- USB 拔出：不把设备替换成列表中另一台；等待原 UDID 恢复，或由用户明确结束任务。
- 下载到的输出 hash 与 manifest 不一致或 cryptid 校验失败：绝不标记完整成功。

### 5.2 可选 IPA 注入与重签名

独立的 `ipa-postprocess.yml` 接收脱壳 IPA hash、dylib 文件 hash、注入选项和预设 profile 名：

```text
Windows 预检未注入的脱壳 IPA
→ 上传脱壳 IPA 与用户选择的 dylib 到任务 Release
→ macOS runner 校验输入 hash
→ Python Mach-O 注入逻辑 + Xcode lipo/install_name_tool
→ 从 Actions Environment 取签名材料，临时 Keychain 重签名
→ codesign 校验、entitlement/profile 检查、生成 output manifest
→ artifact 回传 Windows
→ Windows 再验证 hash 和 IPA 结构
→ Device Agent 安装到指定 iPhone
```

原项目 `desktop/dylib_injection.py` 包含可复用的 Mach-O 解析和加载命令插入思路，但外部工具调用仍依赖 Xcode 工具链；不能因为 Python 部分跨平台就宣称 Windows 能独立完成注入及签名。

## 6. 数据模型与本地存储

### 6.1 Task

```text
Task
  id                 UUID
  type               Decrypt | SignInstall | InjectSign
  createdAt/updatedAt UTC timestamp
  state              Created | Validating | Uploading | Queued | Building |
                     DownloadingArtifact | Installing | Launching | Exporting |
                     Verifying | Completed | Partial | Failed | Cancelled
  inputPath          local absolute path
  inputSha256        hex
  deviceUdid         selected UDID; immutable for this task after install begins
  CarrierBundleId     signed Carrier ID
  githubRepo/runId/releaseId/artifactId
  outputPath/outputSha256
  errorCode/errorText
  sourceCommit/workflowRunUrl
```

### 6.2 Device

```text
Device
  udid               canonical ID
  name/model/osVersion
  usbConnected       current observation, not persisted as truth
  paired/trusted
  developerMode
  dvtAvailable
  lastSeenAt
  agentVersion
```

设备即时状态从 Agent 获取；数据库仅存 last-known 数据用于 UI 展示，不因缓存记录而显示“当前已连接”。

### 6.3 本地目录

```text
%LOCALAPPDATA%\Unfairplayed\
  config.json                 UI 配置；不含 token/P12 密码
  jobs.sqlite                 任务、状态转移、IPA 索引
  logs\<task-id>.jsonl        持续追加、含结构化阶段事件
  cache\icons\                可丢弃图标缓存
  device-agent\               固定版本 Agent 运行文件

%USERPROFILE%\Downloads\UnfairPlayedOnWin-Output\
  downloads\
  decrypted\
  signed\
  debug\
  logs\
```

GitHub Token 存 Windows Credential Manager。Apple 私钥与 profile 只作为 GitHub Environment secrets 存在远程执行仓库；Windows 本地日志、任务库和配置均不得包含证书私钥、P12 密码、session token 或 Apple Account 凭据。

## 7. GitHub 凭据、工作流与供应链

### 7.1 Windows 端 GitHub 凭据

个人使用可配置一个仅授权该私有执行仓库的 fine-grained PAT：

- Actions：workflow dispatch、状态查询所需权限。
- Contents：创建/上传/清理临时 Release asset 所需权限。
- 保存到 Windows Credential Manager；UI 仅提供 `Connect / Validate / Remove`。
- token 不传给 macOS job；runner 侧使用该 job 的 `GITHUB_TOKEN` 读取自己的任务输入和上传 artifact。
- 触发 workflow 的 API 只传 task id、release tag/asset 名、输入 hash、固定 profile slot、固定 Carrier Bundle ID 和 schema version。**不传设备 UDID、IPA 原始路径或用户自由 shell 参数。**GitHub workflow dispatch 支持输入元数据和 fine-grained token。[S9]

### 7.2 Workflow 安全约束

- 签名 workflow 只在私有执行仓库运行，触发者受仓库权限控制。
- 签名 workflow 不由 `pull_request` / `pull_request_target` 触发，不在不可信 PR 内容上使用签名 Secrets。
- 对外部 Actions 固定 commit SHA；workflow 的 `permissions` 按 job 最小化。
- `ref` 固定到审核过的 branch/tag；客户端不能传任意 Git ref、脚本或命令。
- 在下载输入后校验仓库、Release tag、asset 名和 hash，避免跨任务拿错文件。
- workflow 输出 artifact 绑定到唯一 `run_id`；客户端绝不只查“最近一次成功构建”。
- 对 `release_tag` 使用 `task-<UUID>`，限制文件名，不将用户路径直接拼接 shell 命令。
- 输出日志对敏感字段脱敏；构建失败上传脱敏后的错误日志，不上传 Keychain 数据或签名证书副本。
- 任务结束后主动删除输入 Release、输出 artifact；workflow artifact 与日志设置尽可能短的保留期。

## 8. App Store 下载与本地 IPA 库

- App Store 目录搜索可保留当前的 iTunes Search / Lookup 请求适配器，输入输出统一映射为 `StoreItem`。
- 下载端可调用 Windows 版 `ipatool` sidecar。封装成 `IAppStoreDownloader`，固定版本和 SHA-256；实现前检查锁定 release 是否提供 Windows x64 资产并实测登录/下载。Apple 登录交互/双重验证输出送到独立登录窗口，不写入 app 日志。
- 下载结果只进入用户本地 `downloads`，用 IPA Library 完成元数据和 cryptid 检查后再允许启动任务。
- `ipatool` 升级/认证错误与设备、签名、Actions 错误分属不同错误域；不混成一个“处理失败”。

ipatool 的操作系统支持和 release 资产应以实施时锁定的上游版本为准；登录和 Apple 服务行为需做实际下载验收。[S15]

## 9. 调试、签名与功能分期

| 功能 | Windows 实现边界 | 方案 |
|---|---|---|
| 设备/签名身份展示 | Windows | Windows Device Agent 提供设备；签名 profile 能力来自用户预配置的 profile metadata / workflow |
| 辅助 App 构建签名 | GitHub macOS | `carrier-build.yml` 使用预先生成的 P12 和 matching mobileprovision |
| 目标 IPA 重签名 | GitHub macOS | `ipa-postprocess.yml`，按目标 UDID 和 Bundle ID 选择对应 profile |
| dylib 注入 | GitHub macOS | 移植/复用 Python Mach-O 逻辑，Xcode 命令只在 macOS runner 执行 |
| Frida | Windows + Device Agent | 首先验证 Windows frida-tools、USB transport、目标 iOS 版本和应用权限；通过后纳入同一设备服务契约 |
| LLDB | 待设备 spike 通过后纳入 | 证明 Windows host 能连接对应设备端 debugserver、DDI 和目标版本，才进入发布承诺 |
| IPA 检查 | Windows | 纯本地 C# Mach-O/FAT 校验，不占用 Actions job |

UI 中不应显示“签名可用”仅因为存在 P12 文件；必须检查 profile 的 Bundle ID 匹配、证书对应、有效期和设备覆盖。workflow 构建成功也不代表 iOS 会接受安装；安装后的 authoritative check 是设备返回的安装状态和实际 Bundle ID。

## 10. 错误处理与可观测性

统一错误结构：

```json
{
  "code": "DEVICE_NOT_TRUSTED",
  "stage": "Installing",
  "message": "设备尚未信任此 Windows 主机。",
  "retryable": true,
  "taskId": "…",
  "details": {"udid": "…"}
}
```

错误域保持稳定：

- `IPA_INVALID_*`：包结构、plist、Mach-O、cryptid。
- `DEVICE_*`：USB、配对、Developer Mode、服务 tunnel、安装、launch、容器访问。
- `GITHUB_AUTH_*` / `GITHUB_API_*` / `GITHUB_RUN_*`：Token 权限、限额、workflow、artifact。
- `SIGNING_*`：profile、证书、Bundle ID、entitlement。
- `FILESYSTEM_*`：路径权限、磁盘空间、文件占用、哈希。

每次任务日志记录 `task_id`、阶段、UTC 时间、动作、返回码和可安全展示的简要错误；不写 credential header、Apple Account 密码、P12 密码或完整签名数据。UI 显示原始工作流日志链接和本地错误摘要。任务完成条件来自设备/文件校验，不从命令退出码单独推断。

## 11. 测试架构与验收门槛

### 11.1 自动化测试

- **Domain**：状态转移合法性、Bundle ID 校验、manifest 校验。
- **ZIP/plist**：重复路径、路径穿越、符号链接、XML/binary plist、缺失字段、损坏 ZIP。
- **Mach-O**：thin/FAT32/FAT64、大小端、arm64/arm64e、cryptid 0/1、多 slice 部分加密、坏 offset/size。
- **Library**：缓存命中/失效、原 IPA 字节不变、重复添加去重。
- **TaskCoordinator**：取消、重复调用、恢复、任务锁、日志 append 与截断。
- **GitHub client**：HttpMessageHandler mock 覆盖 401/403/404/409/422/429/5xx、超时、artifact 错 run、hash 不匹配、清理失败。
- **Device Agent contract**：进程启动、JSONL 格式、版本协商、stderr 日志不污染 stdout、取消、断线、超大文件进度。
- **UI smoke**：应用冷启动、导入文件、选择设备、开始/取消任务、恢复上次任务。

### 11.2 真机验收（release gate）

1. Windows 干净机器安装 Apple Mobile Device Service 和 Device Agent。
2. 目标 iPhone 初次出现 Trust 对话框后，能配对并稳定枚举同一 UDID。
3. 安装一个已签名的小型测试 App，安装 API 成功后再由设备查询确认。
4. 对辅助 App 验证带 `FPD_AUTORUN=export` 的 launch 请求确实触发导出；确认设备日志与 Documents 输出匹配。
5. 拉取小 IPA 后计算 SHA-256，执行本地 cryptid 全架构检查，结果与 Mac 上 `verify_ipa.sh` 对照。
6. 覆盖手机锁屏、USB 拔插、Windows App 重启、Actions 失败和 PARTIAL 文件。
7. 在目标支持的 iOS 版本矩阵上重跑；只声明实际测试通过的版本。

**首个发布验收项：**在目标 Windows/iOS 组合跑通“配对 → 安装 → 启动环境变量 → 拉取 Documents 文件”。这用于验证工具版本、USB 驱动和设备配置，不是对整体可行性的否定；自动化模拟测试不能替代该实机验收。

## 12. 现有实现到新实现的映射

| 原实现 | 新实现处理 |
|---|---|
| `desktop/Unfairplayed.swift` | 按功能重新做 WPF 页面；数据状态与控件拆开 |
| `desktop/backend.py` | 拆解为 Application 用例 + Windows/GitHub/Device Infrastructure |
| `desktop/ipa_library.py` | 行为迁移到 C# Domain/Infrastructure；复用现有 fixture 思路 |
| `desktop/TaskLogStore.swift` | JSONL 追加日志 + SQLite 任务状态；保留运行中保存、重启恢复语义 |
| `fpdecrypt.sh` | 分拆成 Mac workflow build script 和 Windows TaskCoordinator 流程 |
| `embed_ipa.sh` | 作为 macOS workflow 的受控构建步骤，严格校验 ZIP 和 SINF 路径 |
| `export_ipa.sh` | Windows Device Agent 的 launch / pull / verify 用例 |
| `verify_ipa.sh` | 移植到 C# 全量 Mach-O slice parser，并与原脚本 fixture 交叉验证 |
| `desktop/signing.py` + `SigningCarrier.swift` | 符合 Apple 平台的签名构建在 Mac workflow；Windows 不复刻 macOS Security/Keychain |
| `desktop/dylib_injection.py` | 注入任务在 Mac postprocess workflow；保留 Python解析器前需补齐 workflow 输入/输出与 hash 契约 |
| `desktop/frida_env.py` / `debug_ipa.py` | Windows 调试工具发现及设备操作独立设计；LLDB 单列能力验证 |

原项目的关键输入参考路径：`iOS/Unfairplayed/main.m`、`iOS/Unfairplayed/Info.plist`、`desktop/ipa_library.py`、`desktop/backend.py`、`desktop/signing.py`、`desktop/debug_ipa.py`、`desktop/dylib_injection.py`。

## 13. 建议实施顺序与估算

按一名熟悉 C#、Windows 和 iOS 调试流程的开发者估算；时间不包括 Apple Developer profile 申请等待和设备系统故障。

| 阶段 | 交付 | 估算 |
|---|---|---:|
| 0. 设备 spike | Windows 配对、列设备、安装、启动、拉 Documents 文件；固定 Device Agent 版本与 JSONL 契约 | 3–5 人日 |
| 1. Windows 基础 | solution、WPF shell、SQLite/JSONL、设置、日志、IPA 导入和元数据 | 5–8 人日 |
| 2. Build workflow | 私有 repo、P12/profile secrets、上传临时输入、dispatch、macOS 构建签名、artifact 下载校验 | 5–8 人日 |
| 3. 脱壳闭环 | 设备任务状态机、Carrier 安装启动、结果拉取、完整验证、断点恢复 | 5–8 人日 |
| 4. 打包与回归 | 自包含安装包、Windows CI、真机矩阵、故障注入和清理 | 4–6 人日 |
| 5. 额外功能 | App Store 下载、目标 IPA 重签名、注入、Frida/LLDB、历史与 UI 完整度 | 8–16 人日 |

**脱壳 MVP 约 22–35 人日；主要功能接近原版约 30–51 人日。**最大进度风险是目标 iOS 系统上的 Windows 设备服务兼容性和签名 profile 维护，不是 WPF 页面本身。

## 14. 定稿前需由项目配置固定的值

以下是部署参数，不阻塞架构定稿；进入实现前必须落实：

- 私有 GitHub 执行仓库 `OWNER/REPOSITORY`。
- 固定 Carrier Bundle ID、Team ID 和与目标设备 UDID 匹配的 development profile。
- `carrier-build.yml`、`ipa-postprocess.yml` 的固定受信任 ref。
- GitHub fine-grained token 的权限范围和存储配置。
- 发布渠道是否接受 `pymobiledevice3` GPL-3.0-or-later sidecar。
- 首发支持的 Windows 版本、iPhone 型号和 iOS 版本矩阵。
- LLDB 是否属于 V1 发布承诺；需真机验证后决定。

## 15. 实时资料来源

- [S1] Microsoft .NET lifecycle policy：.NET 10 support dates.
- [S2] Microsoft Learn：WPF overview and Windows desktop target framework.
- [S3] GitHub Docs：GitHub-hosted runners; runner image and job execution environment.
- [S4] GitHub Docs：REST API—Create a workflow dispatch event.
- [S5] GitHub Docs：REST API—Release creation and release asset upload.
- [S6] pymobiledevice3 docs：Windows installation prerequisites, Apple Mobile Device Service, iOS tunnel support matrix.
- [S7] pymobiledevice3 docs/source：App install/pull, `--documents`, DVT launch environment variables, Developer Mode and DDI requirements. Pin and contract-test the exact command/API version.
- [S8] pymobiledevice3 repository license：GPL-3.0-or-later.
- [S9] GitHub Docs：fine-grained personal access token permissions for Actions workflows.
- [S10] GitHub Docs：release asset upload and asset metadata.
- [S11] GitHub Docs：REST API release assets and release management.
- [S12] GitHub Docs：workflow artifact retention settings.
- [S13] GitHub Docs：REST API—Delete an artifact.
- [S14] Apple Developer Help：development provisioning profiles, App IDs, certificates and registered devices.
- [S15] ipatool upstream README and release assets; verify the selected version's Windows build at implementation time.

### 15.1 仓库内一手实现资料

- `iOS/Unfairplayed/main.m`：辅助 App Documents 输入/输出、`FPD_AUTORUN` 和导出任务。
- `iOS/Unfairplayed/Info.plist`：Documents 文件共享配置。
- `fpdecrypt.sh`：当前 Apple 构建步骤及其与设备步骤的耦合点。
- `embed_ipa.sh`：输入 IPA 解包、SINF 复制和 EmbeddedPayload 准备逻辑。
- `export_ipa.sh`：当前辅助 App 启动、日志及导出结果校验流程。
- `desktop/backend.py`、`desktop/ipa_library.py`：当前任务协议、IPA 库行为及需重写的平台依赖。
- `desktop/signing.py`、`desktop/debug_ipa.py`、`desktop/dylib_injection.py`：签名、重签名、调试与注入实现参考。
