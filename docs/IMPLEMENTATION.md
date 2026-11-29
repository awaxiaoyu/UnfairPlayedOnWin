# UnfairPlayedOnWin 实施架构

更新：2026-11-29。本文描述当前代码；旧方案保留在根目录的 `WINDOWS_ARCHITECTURE.md`。

## 产品流程

Windows 应用有四个工作页，共享左侧 IPA 列表、底部实时日志和任务取消按钮。

1. **Carrier**：选择加密 IPA，使用发布包内置模板生成 `carrier-unsigned.ipa`。用户自行用 AltStore/SideStore 签名安装。Windows 可按需安装已签名文件、启动设备导出，再从 `Documents/Decrypted` 拉取产物并校验。
2. **注入与校验**：对导出的 IPA 做全架构检查；向未加密主程序注入选定 dylib，可附带 Hook 兼容库、保留或删除 App Extensions。输出 `injected-unsigned.ipa`，继续交给用户的签名工具处理。
3. **调试会话**：选择设备、实际安装 Bundle ID、LLDB/Frida 环境和模式，打开可交互会话。“获取手机 App”读取当前调试 UDID 的全部已安装应用（含系统 App），列表同时显示应用名称与 Bundle ID；选择后填入实际 ID，仍可手动输入。列表包含某个 App 不代表它的签名允许调试。输入命令、输出与会话元数据保存到当前任务。恢复历史会话只恢复参数，用户点击开始后建立新的连接并重新解析 PID。
4. **任务历史**：查看状态、错误、输出目录、完整日志，恢复文件处理任务。退出程序后再打开仍可查看历史和 IPA 库。

macOS 只负责构建 iOS Carrier 模板；日常生成、注入、校验、设备通信和调试均在 Windows 运行。默认路径没有 Apple ID、P12、GitHub Secrets 或 per-target Actions 构建。

Carrier 的“读取已安装 App”通过 USB 获取真实 Bundle ID；唯一的 Carrier 可自动填入，多个版本需手动选择。签名工具添加后缀后，不应继续使用模板的默认 ID。启动前会检查该 ID 是否确实已安装。错误状态栏固定为单行高度，完整堆栈仍保存在日志中。

“读取导出文件”列出实际 `Documents/Decrypted` 内容，拉取前也会刷新。只有一个 IPA 时自动选择，多个时由用户选择；已移走的文件不会继续留在选择框。文件名来自手机，不再默认使用 `App-decrypted.ipa`。`-PARTIAL.ipa` 会提示部分导出，仍须通过拉取后的全架构校验。错误 260 会明确提示文件或目录不存在。

## 组件与依赖

| 层 | 文件 | 职责 |
| --- | --- | --- |
| Windows UI | `src/UnfairPlayedOnWin.App/MainWindow.xaml(.cs)` | 四个工作页、任务调度、配置恢复、取消和交互控制台 |
| Core | `CarrierIpaBuilder.cs`, `IpaInspector.cs`, `PlistReader.cs` | IPA 结构、SHA-256、模板嵌入、XML/binary plist SINF 路径处理 |
| 任务存储 | `TaskStore.cs` | 状态、流式日志、输入/输出 SHA-256、阶段检查点、重启恢复 |
| 本地工具进程 | `ToolRunner.cs` | Python 标准流、UTF-8、进程树取消和调试器 stdin |
| Device Agent | `DeviceAgentClient.cs`, `device-agent/agent.py` | JSONL 请求/响应、实时日志事件，锁定版 pymobiledevice3 |
| Mach-O 与注入 | `device-agent/macho.py`, `ipa_tools.py` | 全架构解析、加密状态、加载命令编辑、依赖重定位、IPA 输出 |
| 调试环境 | `debug_tools.py` | PATH/Conda/自定义 exe、能力探测、官方 Gadget 缓存 |
| 调试桥接 | `debug_session.py` | 持续 RSD tunnel、设备 PID、debugserver 转发、LLDB/Frida 会话 |
| 内置资源 | `assets/carrier-template-unsigned.ipa`, `assets/InjectionRuntime/` | Carrier 模板、Hook runtime、hash 清单、许可证 |

WPF/.NET 10 自包含发布。Carrier 生成只依赖 .NET；新增 Mach-O/注入工具使用 Python 3.12 标准库，不依赖 `lipo`、`install_name_tool`、Xcode 或 Apple 签名服务。设备和调试桥接使用 `pymobiledevice3==11.63.0`。Frida、LLDB 可独立选择安装环境，避免将调试器环境和设备 Python 环境绑定。

`UNFAIRPLAYED_DEVICE_AGENT_PYTHON` 或调试页 Python 路径指定设备适配环境。当前开发机为 `D:\pymobiledevice3\agent\Scripts\python.exe`。安装路径不会被当作其他机器已具备该环境的证据；找不到时明确报路径错误。

## Mach-O 全架构校验

`ipa_tools.validate()` 在归档中读取文件，不解压到用户路径。先拒绝重复路径、路径穿越、反斜杠和符号链接，再读取 App、Extension、Framework 的 `CFBundleExecutable`，要求相应主程序存在且确实是 Mach-O。

解析器支持：

- Thin 32-bit / 64-bit，两种字节序。
- FAT32 / FAT64，两种字节序，每个 slice 都检查；包含 arm64、arm64e、arm64_32 等。
- FAT 表与内部架构一致性、切片对齐和重叠、加载命令计数与范围。
- `LC_ENCRYPTION_INFO` / `LC_ENCRYPTION_INFO_64` 的 `cryptoff`、`cryptsize`、`cryptid`。
- 主程序及归档中所有 Framework、Extension、dylib，包括 Watch 切片；校验器不静默忽略 Watch。

报告保存在 `output/*validation.json`，包含源 SHA-256、每个文件和切片、错误和总状态。状态 `encrypted` 表示至少一个切片的 `cryptid != 0`；`invalid` 表示结构不完整或损坏；`clear` 表示全部切片结构有效且没有声明加密。没有 Mach-O、缺失主程序或者损坏子程序都不能得到 `clear`。

`clear` 不能单独证明代码确实经过正确解密，也不能证明签名可安装或程序可运行。实现不会修改 `cryptid` 来使检查通过；设备导出日志与实际运行结果仍是独立证据。UI 列出实际架构和加密状态，报告保留全部错误。

## Windows 本地 dylib 注入

注入需要所有保留的输入 Mach-O 通过未加密检查。当前注入目标是主 App 的 executable；保留 Extension 不意味着自动向 Extension 注入同样的库，与原实现一致。

1. 校验源 IPA、用户 dylib 的 iOS 真机平台、文件类型、arm64/arm64e 架构及加密状态。
2. 对源 archive 只读，在新任务目录创建 `.partial` 输出。
3. 将自定义库写入 `UnfairplayedDylibs/`；内置 Hook runtime 先核对固定 SHA-256。
4. Modern 模式只抽取内置库的 arm64 切片；Legacy 保留原 arm64 + arm64e。用户库不裁架构。
5. 重写 `LC_ID_DYLIB` 和已提供库之间的依赖；将 CydiaSubstrate 依赖重定向到内置 `libsubstrate.dylib`。
6. 为主程序的每个 slice 添加 `LC_LOAD_DYLIB`，清除被修改文件的签名加载命令；不移动 section、linkedit 或代码载荷。
7. 从段、节、符号表、dyld info、entrypoint 和 linkedit 命令计算可用头部空间。空间不足时失败，不覆盖正文，也不回退到破坏性字节插入。
8. 按选项保留 `.appex`；移除 archive 中旧 `_CodeSignature`、provisioning 文件；生成后重新校验全部切片，再原子发布最终 IPA。

缺失 Hook 依赖、文件名冲突、重复注入、加密输入、架构冲突和头部空间不足会中止任务。未修改的嵌套代码仍需由用户的签名工具递归重签；保留 Extension 的安装能力取决于该工具和 profile 的支持。

Hook runtime 来源与原项目一致：iPatch commit `61e9d82cd4e6af4526a686c7d780d758377a6e4c`。许可证和原始 SHA-256 在 `assets/InjectionRuntime`，随 Windows 发布目录一起复制。应用没有假定某一 iOS 版本必定支持 Legacy ABI。

## Carrier 构建中的相关修正

Carrier 继续内置，无需模板选择器。构建保留 iOS Extension 的选项独立于注入页；Watch 树始终排除，避免将已确认的 watchOS 映射失败混入 iOS 导出。

SINF reader 支持真正的 binary plist trailer、扩展长度数组/字符串和 UTF-16。复制时只添加尚不存在的目标路径，不覆盖已有专属 SINF，也不创建重复 ZIP entry。SINF 路径必须留在目标 bundle 内。输出不能覆盖模板或输入，生成过的 Carrier 不允许再次作为嵌入目标；模板中旧的 EmbeddedPayload 被清除。

## LLDB / Frida 会话

### 环境与前置条件

环境发现扫描 PATH、常见安装目录、Conda 注册表文件、`CONDA_PREFIX` 和可用的 `conda env list --json`。每项报告实际版本和可用性；自定义 exe 也会在启动时探测。LLDB 必须提供 `remote-ios` platform，缺少该插件时报告明确错误。

目标必须已安装、设备已配对并开启 Developer Mode。调试签名需允许 `get-task-allow`。如果设备明确报告该 entitlement 为 false，会在启动进程前拒绝；设备不返回 entitlement 时不会伪造“允许”，由 debugserver/Frida 返回实际权限结果。Bundle ID 必须是签名后真实安装的 ID。

### 会话模式

| 工具与模式 | 行为 | 连接 |
| --- | --- | --- |
| LLDB Attach | 查目标 Bundle ID 的 PID；存在则保留；不存在则启动 suspended，随后 attach | USB / 已配对 Wi-Fi |
| LLDB Launch | 重启目标并 suspended，再 attach；用户可在控制台设置断点、`continue` | USB / 已配对 Wi-Fi |
| Frida Attach | 复用目标 PID；不存在则通过 DVT 启动，再 PID attach | USB |
| Frida Spawn | 原生 Frida `-f <bundle>`；不会额外执行一次 DVT launch | USB |

`debug_session.py` 注册一个 pymobiledevice3 developer 子命令，复用其设备选择和 no-root userspace tunnel。它在同一个进程和事件循环内保持 tunnel 与 debugproxy forwarding，使用 loopback 临时端口交给外部 LLDB，不要求外部程序访问进程内 tunnel 的 IPv6 地址。没有使用 upstream 依赖 POSIX PTY 的 LLDB 启动器。

Windows Frida 自动使用 `frida_usbmux.py` 提供的 Apple USBMUX 兼容通道，不复用上述 pymobiledevice3 tunnel。Frida 17.28.1 会优先尝试原生 USB；该路径报 `failed to open USB device: Input/Output Error` 时，可能直接中断而不尝试可用的 Apple USBMUX。

兼容通道只监听本机临时端口，给选中设备的 USBMUX 发现条目追加一个 `-` 别名，再以 `-D <内部别名>` 启动 Frida，防止它与原生 USB 条目合并。Windows Frida 查询设备名称时会移除 `-`，仍能识别同一台手机。配对记录请求中的别名映射回真实 UDID；Connect 成功后双向原样转发数据。只有调试子进程接收 `USBMUXD_SOCKET_ADDRESS`，不修改全局设置、驱动、真实设备身份或签名。会话退出和取消会关闭活跃连接及监听端口，已有 TCP USBMUX 地址作为上游保留。

兼容通道解决 USB 传输问题，不授予目标调试权限。错误摘要保留实际 debugger 报错；未返回 entitlement 时明确记录“尚未验证”。

Windows 端用管道启动实际 debugger，持续转发 stdout/stderr 和 stdin。可选本地 Mach-O 提供 LLDB 符号；可选 JavaScript 文件交给 Frida `-l`。启动环境变量只在真正创建进程时应用，Attach 到现有 PID 不改变该进程的环境。

Frida 根据所选 CLI 的实际版本下载官方 iOS Gadget。每个版本使用独立缓存，将 `XDG_CACHE_HOME` 传给 Frida 进程，避免 Windows 默认 InternetCache 目录差异和多环境混用。首次需要网络，后续核对本地 SHA-256 后复用。GitHub API 限流时使用同版本官方 release URL；报告区分“release digest 已验证”和“仅记录下载 SHA-256”。用户也可以通过下载按钮把 Gadget 加入 dylib 列表用于手动嵌入。

点击取消时先请求 LLDB detach/quit 或 Frida quit，短暂等待后结束本任务的进程树。程序退出也会取消当前任务。程序被外部强制终止时，重启只恢复历史为 Interrupted，不自动重放设备操作。

会话进程能启动或以 exit code 0 退出，不等于 attach 成功。UI 明确要求查看 debugger 输出；会话目录保存 `session.json`、`session.lldb` 和完整日志。

## 任务记录、取消与恢复

默认任务目录是 `Documents/UnfairPlayedOnWin/Tasks/<GUID>/`：

```text
task.json                 参数、状态、输入指纹、检查点、产物
task.log                  追加写入的完整日志
*.request.json            发给本地工具的请求
session.json              调试会话元数据（如有）
session.lldb              当前会话脚本（如有）
output/                   当前任务所有产物和报告
```

任务状态为 Pending / Running / Completed / Failed / Cancelled / Interrupted。`task.json` 通过临时文件和原子替换保存。日志每收到一段就追加写盘；界面只保留有限尾部以控制内存，“导出完整日志”复制完整文件。

输入文件和处理引擎文件保存 SHA-256。阶段成功后，检查点记录该阶段所有输出的 SHA-256。恢复会重新验证输入和输出；输入变化清除旧检查点，输出丢失或变更则重做该阶段及后续阶段。未完成的 `.partial` 删除，已完成的有效产物保留。

这是**阶段恢复**，不是网络字节级断点续传。中断的压缩、注入或拉取阶段会重做；已验证完成的下载/构建阶段可以跳过。失败的校验不会被当作已完成检查点。

安装、启动、实验推送和调试有设备副作用，不允许从历史按钮直接重放；用户从相应页面发起新任务。拉取是可重复读取，允许恢复。调试恢复按钮只填回参数，不复用过期 PID 或 loopback 端口。

配置和 IPA 列表保存在 `%LOCALAPPDATA%/UnfairPlayedOnWin/workspace.json`。`UNFAIRPLAYED_STATE_DIRECTORY`、`UNFAIRPLAYED_TASK_ROOT` 可改路径，测试使用隔离目录。工具执行时禁用冲突操作，但保持取消和调试输入可用。

## Device Agent 协议

请求为 JSONL `{id, method, params}`；最终响应为 `{id, ok, result/error}`。长操作额外发送 `{event:"log", message}`，C# 流式记录后继续等待匹配的最终响应。响应摘要可截断，完整日志事件不会截断。

支持 health、device.list、app.list、app.install、app.launch、container.list、container.push、container.pull。文件列表使用完整 stdout JSON，与 stderr 日志及有长度限制的日志尾部独立。取消会结束 agent 及子进程并清空连接，下一请求使用新 agent，避免读取上一次被取消的响应。拉取先写 `.partial`，完成后替换目标文件。UI 使用 `Documents/Decrypted/<filename>`，安装按钮另选已签名文件，不默认安装刚生成的未签名产物。

## 验证及已知边界

- C# 测试覆盖 Carrier 构建、binary/XML plist、SINF 去重、Watch/Extension 选择、输入覆盖保护，以及日志/检查点/取消/输入变化恢复。
- Python 测试覆盖 Thin/FAT32/FAT64 双字节序、加密 Extension、第二架构加密、损坏范围、注入载荷保留、内置库 hash/架构裁剪/依赖重定位、缺失依赖失败等。
- 调试测试模拟设备 API，核对 Attach/Launch/Spawn 和 PID 语义，并在 Windows 运行真实管道子进程。USBMUX 回归通过真实 loopback socket 验证发现与配对映射、其他设备不受影响、失败 Connect 后继续使用协议、成功后的双向二进制转发，以及活跃连接取消清理。它们不冒充真机 attach 测试。
- WPF smoke 在进程内驱动实际窗口事件，跑生成、取消、重试、加密检测、环境发现和重启历史恢复，渲染四个页面用于检查布局。
- 实际 Blackmagic Camera 3.5.30 原 IPA 检出 12 个 Mach-O、14 个加密 slice；包括两个 Watch 文件各自的两个架构。
- 2026-11-29 已从真实 iPhone 的 Carrier 容器读出 `BlackmagicCam-decrypted.ipa` 并拉取到 Windows，大小 60,832,921 字节；产物校验为 `clear`，10 个 slice、0 个加密 slice、无结构错误。Carrier 导出排除 Watch，因此与原包的切片数量不同；此校验不代表重签安装和实际运行已验证。
- 当前开发机已探测 Frida 17.28.1 和 LLDB 22.1.8-codelldb 的 remote-ios 能力，并实际下载匹配的 Gadget。
- 2026-11-29 已在同一台 iPhone 复现 Frida 17.28.1 独立 CLI 的原生 USB 打开错误；启用兼容通道后成功列出手机 App。对 Telegram 的 Attach 随后返回 `unable to attach to the specified process`，属于后续目标附加失败，不能报告为调试成功。LLDB/Frida 成功 Attach、Wi-Fi 和注入库在目标 iOS 上的执行仍待验收。

Windows CI 已加入 Python 测试与原有 .NET 测试/publish；本轮尚未推送或运行远端 CI。
