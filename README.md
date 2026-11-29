# UnfairPlayedOnWin

# 该项目不带有任何反调试绕过，不要想着调试有反作弊的游戏了！！

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64)-0F7B5F?logo=windows)](https://github.com)
[![.NET](https://img.shields.io/badge/.NET-10.0%20WPF%20Fluent-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Python](https://img.shields.io/badge/Python-3.12%20Device%20Agent-3776AB?logo=python)](https://www.python.org/)
[![Windows CI](https://img.shields.io/github/actions/workflow/status/OWNER/UnfairPlayedOnWin/windows-ci.yml?label=Windows%20CI)](.github/workflows/windows-ci.yml)

**Windows 原生 iOS IPA 载体构建、Mach-O 全架构校验、Dylib 本地注入与 LLDB / Frida 交互式调试工作台。**

`UnfairPlayedOnWin` 将日常分析与调试工作流完整收敛至 Windows 桌面端：内置 Carrier 模板与 Hook 运行时，不依赖本地 macOS、Xcode、`lipo`、`install_name_tool` 或云端签名服务。所有生成产物默认输出为**未签名 IPA**，交由用户通过 AltStore、SideStore 等工具在本地完成签名与安装。

> **合规与使用范围说明**  
> 本项目仅面向经授权的安全研究、兼容性分析及自有应用的逆向与调试。工具本身不包含任何破解或绕过 DRM 的私有密钥，也不提供签名分发服务；请确保仅在您拥有合法权限的设备与应用上使用。

---

## 核心特性

- **零 macOS 依赖的 Carrier 载体构建**
  - 内置 `carrier-template-unsigned.ipa`，导入目标 IPA（支持文件选择或窗口拖拽）即可一键封装生成 `carrier-unsigned.ipa`。
  - 支持保留 iOS App Extensions（`.appex`），自动剔除 `Watch/` 目录以避免 watchOS 映射异常混入结果。
  - 原生解析 XML 与 Binary Plist（含扩展长度数组/字符串及 UTF-16），自动按 `Manifest.plist` 复制 SINF 描述路径。
- **Windows 原生 Mach-O 全架构校验**
  - 直接在 ZIP 归档流中解析 Mach-O，无需解压至本地临时目录，自动拦截路径穿越、重复条目与非法符号链接。
  - 完整覆盖 Thin 32/64-bit 与 FAT32/FAT64（双字节序），遍历主程序、Frameworks、Extensions 及 dylib 的全部切片，检查 `LC_ENCRYPTION_INFO(_64)` 的 `cryptid` 与切片边界，输出结构化 JSON 报告（`clear` / `encrypted` / `invalid`）。
- **安全可验证的本地 Dylib 注入**
  - 在只读读取源包的基础上创建隔离副本，注入自定义 `.dylib` 并重定位 `LC_ID_DYLIB` 与库间依赖（自动将 `CydiaSubstrate` 重定向至内置 `libsubstrate.dylib`）。
  - 内置经 SHA-256 清单校验的 Hook 运行时（`libsubstrate.dylib`、`libhooker.dylib`、`libblackjack.dylib`），支持 **Modern**（仅保留 `arm64` 切片）与 **Legacy**（保留 `arm64 + arm64e`）两种 ABI 策略。
  - 严格计算 Mach-O 头部可用空间，空间不足时安全中止，绝不破坏代码段或节区布局；注入后自动清除旧签名并执行二次全架构校验，输出 `injected-unsigned.ipa`。
- **LLDB & Frida 交互式调试台**
  - 支持 **LLDB**（`attach` / `launch`，支持 USB 或已配对 Wi-Fi 的 `pymobiledevice3` 用户态 RSD 隧道）与 **Frida**（`attach` / `spawn`，内置本地 Apple USBMUX 兼容通道以规避 Frida 17.x 在 Windows 原生 USB 下的 I/O 异常）。
  - 自动扫描 `PATH`、常见安装目录及 Conda 环境，自动探测 `lldb.exe` 的 `remote-ios` 平台支持，并按版本自动下载、校验和缓存官方 iOS `Frida Gadget`。
- **可选 USB 设备协同与可恢复任务引擎**
  - 集成设备枚举、已安装应用读取（含真实团队后缀 Bundle ID 识别）、IPA 安装、导出启动及 `Documents/Decrypted` 产物拉取。
  - 基于 **Fluent Design**（Windows 11 Mica 材质、深浅色主题切换）构建；所有任务按 GUID 独立落盘，记录输入/输出 SHA-256 检查点，支持中断任务安全阶段恢复与完整日志导出。

---

## 系统架构

```text
┌────────────────────────────────────────────────────────────────────────────┐
│                     UnfairPlayedOnWin.App (.NET 10 WPF)                    │
│  ┌──────────────┐  ┌──────────────────┐  ┌──────────────┐  ┌────────────┐  │
│  │ Carrier 载体 │  │   注入与校验     │  │   调试会话   │  │  任务历史  │  │
│  └──────┬───────┘  └───────┬──────────┘  └──────┬───────┘  └─────┬──────┘  │
│         │                  │                    │                │         │
│         ▼                  ▼                    ▼                ▼         │
│  ┌────────────────────────────────────┐  ┌──────────────────────────────┐  │
│  │     UnfairPlayedOnWin.Core (C#)    │  │  DeviceAgentClient & Runner  │  │
│  │  IpaInspector · CarrierIpaBuilder  │  │  JSONL Stdio · Process Tree  │  │
│  │  PlistReader · TaskStore (SHA-256) │  └──────────────┬───────────────┘  │
│  └────────────────────────────────────┘                 │                  │
└─────────────────────────────────────────────────────────┼──────────────────┘
                                                          │
                       ┌──────────────────────────────────┴──────────────────┐
                       ▼                                                     ▼
      ┌─────────────────────────────────┐                   ┌─────────────────────────────────┐
      │   device-agent (Python 3.12)    │                   │       External Toolchains       │
      │  · macho.py / ipa_tools.py      │                   │  · LLVM LLDB (remote-ios)       │
      │  · agent.py (pymobiledevice3)   │◄─────────────────►│  · Frida CLI & Official Gadget  │
      │  · debug_tools.py               │   Loopback /      │  · AltStore / SideStore (Sign)  │
      │  · debug_session.py (RSD)       │   USBMUX Proxy    └────────────────┬────────────────┘
      │  · frida_usbmux.py              │                                    │
      └────────────────┬────────────────┘                                    │
                       └──────────────────────────┬──────────────────────────┘
                                                  ▼
                                        ┌───────────────────┐
                                        │    iOS Device     │
                                        │  (USB / Wi-Fi)    │
                                        └───────────────────┘
```

### 核心模块说明

| 模块 | 路径 | 职责说明 |
| --- | --- | --- |
| **桌面前端** | `src/UnfairPlayedOnWin.App/` | Fluent UI 四大工作区、主题切换（浅色/深色/跟随系统）、拖拽导入、实时终端与任务调度 |
| **核心引擎** | `src/UnfairPlayedOnWin.Core/` | 纯 C# 实现的 IPA 结构检查、Carrier 模板合成、SINF 路径复制及带 SHA-256 检查点的 `TaskStore` |
| **设备代理** | `device-agent/agent.py` | 基于锁定版 `pymobiledevice3` 的 JSONL 守护进程，负责设备列表、应用管理、安装启动与容器文件传输 |
| **Mach-O / 注入** | `device-agent/macho.py`, `ipa_tools.py` | 仅依赖 Python 3.12 标准库的全架构 Mach-O 解析器与安全加载命令编辑器 |
| **调试与隧道** | `device-agent/debug_tools.py`, `debug_session.py`, `frida_usbmux.py` | 环境探测、官方 Gadget 缓存、用户态 RSD 端口转发与 USBMUX 兼容代理 |
| **内置资产** | `assets/` | 预构建的 `carrier-template-unsigned.ipa` 及带哈希清单与许可证的 `InjectionRuntime` |

更详细的协议与实现边界请参阅 [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md)。

---

## 环境准备

### 1. 基础运行（仅生成 Carrier IPA）
- **操作系统**：Windows 10 (1809+) 或 Windows 11 (x64)
- **运行时**：使用自包含（Self-Contained）发布包时无需额外安装 .NET Runtime 或 Python。

### 2. 完整功能依赖（校验 / 注入 / 设备通信 / 调试）
若需使用 Mach-O 校验、Dylib 注入、USB 设备协同或调试会话，请准备以下组件：

#### Python 3.12 与设备适配环境
建议使用 [`uv`](https://docs.astral.sh/uv/) 创建独立虚拟环境并安装锁定依赖（`pymobiledevice3==11.63.0`）：

```powershell
uv venv C:\Tools\unfairplayed-agent --python 3.12
uv pip install --python C:\Tools\unfairplayed-agent\Scripts\python.exe -r .\device-agent\requirements.txt
```

在应用的 **「调试会话」** 页面选择该 `python.exe`，或设置环境变量 `UNFAIRPLAYED_DEVICE_AGENT_PYTHON`。

#### iOS 设备连接前提（USB / Wi-Fi）
- 安装 **Apple Mobile Device Service**（随 iTunes 或 Apple Devices 安装）。
- iPhone 通过 USB 连接并点击「信任此电脑」，且已在手机「设置 → 隐私与安全性 → 开发者模式」中开启 **Developer Mode**。
- 更多设备桥接细节见 [device-agent/README.md](device-agent/README.md)。

#### 调试器按需配置（LLDB / Frida）
- **LLDB**：必须包含 `remote-ios` platform。推荐使用 [CodeLLDB Windows x64 官方发布](https://github.com/vadimcn/codelldb/releases) 压缩包中的 `extension/lldb/bin/lldb.exe`（应用会在发现或启动时自动校验 `platform list`）。
- **Frida**：可安装在独立 Python 环境中（已验证版本 `frida==17.28.1`、`frida-tools==14.13.2`）：
  ```powershell
  uv venv C:\Tools\frida --python 3.12
  uv pip install --python C:\Tools\frida\Scripts\python.exe frida==17.28.1 frida-tools==14.13.2
  ```
  首次启动 Frida 会话或点击「下载匹配的 Frida Gadget」时，程序会从 GitHub 官方 Release 自动获取对应版本的 `frida-gadget-<version>-ios-universal.dylib.xz` 并核对 SHA-256 后缓存。

---

## 快速上手

1. **导入目标 IPA**  
   启动 `UnfairPlayedOnWin.App.exe`，点击左侧 **「导入 IPA」** 或直接将 `.ipa` 文件拖入窗口。程序会校验归档结构并计算文件指纹。
2. **构建 Carrier 载体**  
   进入 **「Carrier 载体」** 页，按需勾选是否保留 `.appex`，点击 **「生成未签名 Carrier IPA」**。完成后在任务输出目录获取 `carrier-unsigned.ipa`，使用 AltStore / SideStore 等工具手动签名并安装到手机。
3. **运行导出并拉取结果**  
   在 iPhone 上运行已安装的 Carrier 完成导出。展开 Carrier 页底部的 **「设备安装、导出与结果拉取」**，刷新设备与已安装应用以确认签名后的实际 Bundle ID，读取 `Documents/Decrypted` 列表并点击 **「拉取并全架构校验」**。
4. **全架构校验与 Dylib 注入**  
   切换至 **「注入与校验」** 页，检查拉取后 IPA 的切片矩阵确认所有架构 `cryptid == 0`（`clear`）。如需注入插件，添加目标 `.dylib`、选择内置 Hook 运行时与 `Modern` / `Legacy` 策略，点击 **「生成未签名注入 IPA」** 得到 `injected-unsigned.ipa`，随后使用签名工具递归签名安装。
5. **交互式调试（可选）**  
   切换至 **「调试会话」** 页，点击自动发现或指定 `lldb.exe` / `frida.exe` 与 Python 路径，选择设备 UDID、实际安装的 Bundle ID（支持读取手机完整应用列表）及 `Attach` / `Launch` / `Spawn` 模式后启动会话，即可在底部控制台实时发送 LLDB 命令或 Frida JavaScript。

> **重要提示**  
> - **签名权限**：调试目标必须使用带有 `get-task-allow` 权限的 Development 签名安装；普通 App Store 发行签名或仅修改文件名的 IPA 无法被附加调试。  
> - **校验语义**：校验状态为 `clear` 仅代表所有 Mach-O 结构合法且加密标志位已清零，不单独代表代码逻辑解密完整或重签后必然可运行。  
> - **任务恢复**：所有任务默认保存在 `Documents\UnfairPlayedOnWin\Tasks\<GUID>\`。中断的构建、校验、注入与拉取任务可在 **「任务历史」** 中基于 SHA-256 检查点跳过已完成阶段；涉及设备安装、启动和调试的任务不会自动重放，需由用户确认后重新发起。

---

## 环境变量配置

| 环境变量 | 说明 | 默认值 |
| --- | --- | --- |
| `UNFAIRPLAYED_DEVICE_AGENT_PYTHON` | 指定用于 `device-agent` 的 Python 3.12 解释器路径 | UI 调试页配置路径 |
| `UNFAIRPLAYED_STATE_DIRECTORY` | 指定工作区配置文件（`workspace.json`）与 Frida Gadget 缓存目录 | `%LOCALAPPDATA%\UnfairPlayedOnWin` |
| `UNFAIRPLAYED_TASK_ROOT` | 指定任务历史、日志与输出产物的根目录 | `Documents\UnfairPlayedOnWin\Tasks` |
| `UNFAIRPLAYED_SMOKE_DEVICE_UDID` | 运行 WPF 进程内 Smoke 测试时指定实机验证 UDID（可选） | 未设置（使用离线模拟验证） |

---

## 仓库结构

```text
UnfairPlayedOnWin/
├── src/
│   ├── UnfairPlayedOnWin.App/       # .NET 10 WPF 桌面端（Fluent 主题、动效引擎与四工作区）
│   └── UnfairPlayedOnWin.Core/      # .NET 10 核心库（IPA 检查、Carrier 构建、Plist 解析、TaskStore）
├── device-agent/                    # Python 3.12 设备桥接、Mach-O 解析注入与 LLDB/Frida 会话代理
├── assets/
│   ├── carrier-template-unsigned.ipa# 内置未签名 Carrier 载体模板
│   └── InjectionRuntime/            # 内置 Hook 运行时动态库、SHA-256 清单与原始许可证
├── tests/
│   ├── UnfairPlayedOnWin.Core.Tests/# xUnit 核心逻辑单元测试
│   ├── UnfairPlayedOnWin.App.Smoke/ # WPF 进程内端到端 UI 与任务生命周期冒烟测试
│   └── test_*.py                    # Python Mach-O、注入、调试会话与 USBMUX 单元测试
├── docs/
│   └── IMPLEMENTATION.md            # 详细架构设计、协议规范与已知边界说明
├── build/ & tools/                  # Carrier 模板构建脚本（macOS Actions 使用）
└── .github/workflows/               # Windows CI 与 Carrier 模板构建工作流
```

---

## 开发、测试与构建

### 1. 运行单元测试
```powershell
# .NET Core 单元测试
dotnet test .\UnfairPlayedOnWin.slnx -c Release

# Python Mach-O / 注入 / 调试 / USBMUX 单元测试
C:\Tools\unfairplayed-agent\Scripts\python.exe -m unittest discover -s tests -p "test_*.py" -v
```

### 2. 运行 WPF 进程内 Smoke 测试
在独立隔离目录中启动真实 WPF 窗口，验证构建、取消、阶段恢复、环境发现、页面渲染及持久化（不会影响本地正常工作区）：
```powershell
dotnet run --project .\tests\UnfairPlayedOnWin.App.Smoke -c Release -- `
  C:\path\to\sample.ipa .\artifacts\wpf-smoke
```

### 3. 发布 Windows 自包含版本
```powershell
dotnet publish .\src\UnfairPlayedOnWin.App\UnfairPlayedOnWin.App.csproj `
  -c Release -r win-x64 --self-contained true -o .\artifacts\UnfairPlayedOnWin
```

GitHub Actions 工作流 [`.github/workflows/windows-ci.yml`](.github/workflows/windows-ci.yml) 会在每次 Push / PR 时自动执行 Python 与 .NET 测试并打包 `UnfairPlayedOnWin-win-x64` 构建产物；[`.github/workflows/carrier-template-build.yml`](.github/workflows/carrier-template-build.yml) 仅在需要更新内置 Carrier 模板时在 macOS runner 上手动触发。

---

## 第三方组件与许可

- **Hook 运行时 (`assets/InjectionRuntime/`)**：`libsubstrate.dylib`、`libhooker.dylib`、`libblackjack.dylib` 源自 [iPatch](https://github.com/paradiseduo/iPatch)（commit `61e9d82cd4e6af4526a686c7d780d758377a6e4c`），原始许可证文件（`LICENSE.iPatch`、`LICENSE.libhooker`）与固定哈希清单（`manifest.json`）随程序一并分发。
- **设备通信与隧道**：由 [pymobiledevice3](https://github.com/doronz88/pymobiledevice3) 提供用户态 Apple 设备协议支持。
- **动态插桩与调试**：兼容 [Frida](https://frida.re/) 与 [LLVM / CodeLLDB](https://github.com/vadimcn/codelldb)。

---

## 免责声明

本软件按「原样」提供，不附带任何明示或暗示的担保。使用者须自行确保其对目标 iOS 应用与设备的分析、修改及调试行为符合所在司法管辖区的法律法规及软件许可协议。作者及贡献者不对因滥用本工具而产生的任何直接或间接后果承担责任。
