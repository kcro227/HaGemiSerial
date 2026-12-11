# HaGemiSerial

使用 C#、.NET 11 和 Avalonia 构建的 Windows 串口调试桌面程序。复刻参考为 FeiyuSerial 1.15.14，参考提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`。

## 开发环境

- Windows 10 或更新版本
- .NET SDK 11
- Python 3 和 Pillow，用于像素比较
- Node.js 22.4 或更新版本，用于重采参考程序截图

`build/dev.ps1` 会在本机 SDK 中查找 .NET 11，并提供统一的 Debug/Release 构建、测试和运行入口。

```powershell
.\build\dev.ps1 -Action Build
.\build\dev.ps1 -Action Test
.\build\dev.ps1 -Action Run
.\build\publish-win-x64.ps1   # 发布 win-x64 自包含单文件与 zip 包至 publish/
```

发布模式运行可使用 `run-hagemi.cmd`。程序默认配置保存在 `%LOCALAPPDATA%\HaGemiSerial\settings.json`。设置 `HAGEMISERIAL_DATA_DIR` 可将配置隔离到指定目录，适合截图、自动化和回归验证。

## 复刻任务入口

新任务从 [逐项复刻卡](docs/parity-tasks.md) 中选择一张。每张卡都限定参考端入口、C# 修改位置、输入步骤和验收输出。AI 开始修改前必须读取根目录 [AGENTS.md](AGENTS.md)、[C# 架构说明](docs/architecture.md) 和被选中的任务卡。

第一张建议任务为 **A1 深色中文草稿**。先构建应用，再运行下方采集脚本。脚本使用 `docs/golden/ports.json` 固定端口输入，生成三种 1280 × 800 候选图、差异图和报告。若候选图尚未达到 0 个差异像素，应记录差异图和下一处控件，不能将该场景标为像素一致。

生成三种标准场景和完整差异报告可运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/capture-candidate.ps1 -AppDll src/HaGemiSerial.App/bin/Debug/net11.0-windows/HaGemiSerial.App.dll
```

候选图、逐像素差异图和报告保存到 `.shots/csharp-candidate/`。本机最新一次测量值记录在[基准说明](docs/golden/README.md)。

## 代码地图

| 路径 | 内容 |
| --- | --- |
| `src/HaGemiSerial.App/Views/MainWindow.axaml` | 桌面壳层的视图装配、窗口交互与全局弹层 |
| `src/HaGemiSerial.App/Views/Shell/` | 标题栏外的活动栏、状态栏视图 |
| `src/HaGemiSerial.App/Views/Sidebar/` | 连接、快捷命令、协议、文件、亮点、插件、扩展、关于和设置侧页 |
| `src/HaGemiSerial.App/Views/EditorGroupView.axaml` | 主副编辑组、标签、接收工具栏与发送区 |
| `src/HaGemiSerial.App/ViewModels/` | 窗口、编辑组和会话状态所有者 |
| `src/HaGemiSerial.Core/` | 会话、分帧、缓存、配置、Mock 传输与记录 |
| `src/HaGemiSerial.Transports.Win32/` | Windows 串口枚举、读写与设备变化通知 |
| `src/HaGemiSerial.Protocols/` | 帧解析、转义、校验、自动应答和文件传输 |
| `docs/golden/`、`tools/` | 固定输入、参考截图和视觉差异工具 |
| `docs/architecture.md`、`docs/parity-tasks.md` | 修改入口、状态所有权、复刻任务和验收规则 |

## 当前状态

应用已有 Avalonia 壳层、独立会话草稿与已打开连接列表、主副编辑组、串口和 Mock 传输、设置持久化、协议处理与像素比较基准。历史遗留的未使用视图（`SessionDocumentView`）与 `Dock.Avalonia` 依赖已清理。记录和显示侧页、FeiyuSerial 插件宿主、兼容所有内置插件的行为、VT/ANSI 终端渲染和全部控件状态还需按任务卡继续实现。三张基准图验证的是原版程序的可重复性，C# 界面达到的实际像素差异必须以候选截图报告为准。

当前测试使用 `Microsoft.NET.Test.Sdk 17.13.0`、xUnit 2.9.3 和 xUnit VS runner 2.8.2，版本集中在 `Directory.Packages.props`；测试工程已通过 `RemoveNativeTestHostExe` 目标改由 `dotnet.exe` 启动 `testhost.dll`，`.\build\dev.ps1 -Action Build` 与 `.\build\dev.ps1 -Action Test` 均可直接运行并通过。
