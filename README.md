# UnfairPlayedOnWin

Windows 原生 WPF 桌面版。iPhone 连接 Windows；macOS Actions 只需在更新 Carrier 模板时运行。默认产物为未签名 IPA，由用户用 AltStore/SideStore 等工具手动签名安装。

## 已实现

- 内置 Carrier 模板：导入目标 IPA 后直接生成 `carrier-unsigned.ipa`，支持保留 iOS Extensions，排除 Watch 树，处理 XML/binary SINF manifest。
- Windows 本地 dylib 注入：重定位加载路径和依赖，内置 Substrate/libhooker/libblackjack；Modern arm64 / Legacy arm64+arm64e；可保留 Extensions，输出 `injected-unsigned.ipa`。
- Mach-O 全架构校验：Thin/FAT32/FAT64、32/64 位、双字节序，检查主程序、Framework、Extension、dylib 的每个切片，输出 JSON 报告。
- LLDB Attach/Launch、Frida Attach/Spawn，交互命令、启动环境变量、符号/脚本选择、PATH/Conda/自定义工具环境、匹配版本的官方 Gadget 缓存。
- 任务实时日志落盘、重启恢复历史、独立输出目录、取消、重试和带 SHA-256 的阶段恢复。
- 可选设备工具：检测设备、安装另选的已签名 IPA、启动 Carrier 导出、拉取并验证设备结果。

当前实现架构与边界见 [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md)。旧设计保留在 [WINDOWS_ARCHITECTURE.md](WINDOWS_ARCHITECTURE.md)，其中的云端签名和 macOS 注入不是当前主流程。

## 使用

1. 打开 `UnfairPlayedOnWin.App.exe`，导入目标 IPA。
2. 在 Carrier 页生成未签名包，从任务文件夹取得产物，手动签名安装。
3. 在手机运行 Carrier 完成导出；需要时展开设备工具，填写签名后的实际 Bundle ID 和设备输出文件名，拉取 `Documents/Decrypted` 中的 IPA。
4. 在“注入与校验”页检查导出的 IPA。需要注入时添加 dylib、选择兼容库/Extension 选项，生成新的未签名包并手动重签。
5. 在“调试会话”页选择工具环境、设备、实际安装 Bundle ID 和模式，开始会话。底部可以输入 LLDB 命令或 Frida JavaScript；停止时点击取消。

调试目标需 development 签名且允许 `get-task-allow`。普通发行签名或手动改名为“decrypted”的文件不会自动满足要求。`clear` 只表示所有 Mach-O 结构有效且没有声明加密，不能单独证明解密算法正确、签名可安装或运行成功。

任务默认位于 `Documents/UnfairPlayedOnWin/Tasks/<GUID>/`，产物在 `output/`，完整日志为 `task.log`。历史“恢复/重试”重新验证文件 hash 并跳过有效的完成阶段；中断的传输/压缩阶段重做，不是字节级续传。安装、启动和调试不会被历史恢复自动重放。

## 运行依赖

Carrier 生成只需要自包含 EXE 发布包。Mach-O/注入需要 Python 3.12；设备工具和会话桥接还需锁定版 `pymobiledevice3`。调试页可修改 Python 路径，也可设置 `UNFAIRPLAYED_DEVICE_AGENT_PYTHON`。

```powershell
uv venv D:\pymobiledevice3\agent --python 3.12
uv pip install --python D:\pymobiledevice3\agent\Scripts\python.exe -r .\device-agent\requirements.txt

uv venv D:\frida --python D:\pymobiledevice3\agent\Scripts\python.exe
uv pip install --python D:\frida\Scripts\python.exe frida==17.28.1 frida-tools==14.13.2
```

LLDB 必须包含 `remote-ios`。本机验证使用 [CodeLLDB v1.12.3 Windows x64 官方发布](https://github.com/vadimcn/codelldb/releases/tag/v1.12.3) 中的 `extension/lldb/`，展开到 `D:\LLVM`，选择 `D:\LLVM\bin\lldb.exe`。应用会探测实际 capability，不假定每一个 LLVM Windows 包都附带 LLDB。

Frida 会话根据所选版本准备独立 Gadget 缓存，首次从 GitHub 官方 release 下载，之后核对 SHA-256 并复用。手动下载按钮也能将 Gadget 添加到注入库列表。

USB 需要 Apple Mobile Device Service、设备信任配对和 Developer Mode。设备环境准备见 [device-agent/README.md](device-agent/README.md)。Wi-Fi 仅用于 LLDB，需设备已配对并允许网络发现；Frida 当前限定 USB，自动启用 Apple USBMUX 兼容通道，无需配置端口或更换驱动。连接成功仍需目标签名允许调试。

## 开发、测试和发布

```powershell
dotnet test .\UnfairPlayedOnWin.slnx -c Release
D:\pymobiledevice3\agent\Scripts\python.exe -m unittest discover -s tests -p 'test_*.py' -v
dotnet publish .\src\UnfairPlayedOnWin.App\UnfairPlayedOnWin.App.csproj `
  -c Release -r win-x64 --self-contained true -o .\artifacts\UnfairPlayedOnWin
```

Windows 上可用实际加密 IPA 运行进程内 WPF smoke，测试取消/恢复、日志、环境发现并渲染四个页面；输出和设置与用户正常工作区隔离：

```powershell
dotnet run --project .\tests\UnfairPlayedOnWin.App.Smoke -c Release -- `
  C:\path\to\encrypted.ipa .\artifacts\wpf-smoke
```

`.github/workflows/windows-ci.yml` 运行 .NET 和 Python 测试并发布 Windows artifact。Hook runtime 许可证与固定 hash 清单随资源一起发布。

## 验证记录

2026-11-29 本地 .NET/Python 核心测试、真实 Blackmagic IPA 全切片扫描、WPF 生成/取消/恢复/历史测试和 Windows publish 已执行。原始 Blackmagic IPA 检出 12 个 Mach-O、14 个加密切片。LLDB remote-ios capability、Frida 版本和官方 Gadget 下载已实测。

本轮 USB 枚举为空；新增 LLDB/Frida 真机 attach、Wi-Fi 和注入库在目标 iOS 上的执行尚未实测。设备 API 模拟测试和 Windows 工具探测不能代替这些真机结果。
