# HaGemiSerial

HaGemiSerial 是一款面向 Windows 的串口调试与数据分析桌面程序，提供多会话调试、收发显示、协议解析、自动应答、日志记录、文件传输与实时波形提取等能力。

## 功能特性

- 多串口并行调试：草稿配置、已打开连接列表、主副编辑组与分屏。
- 收发显示：文本/HEX 显示、时间戳、分帧标记、关键词高亮、查找与滚动。
- 协议与自动化：结构化协议解析、自动应答脚本、快捷指令。
- 记录与文件：原始流/文本/显示内容记录、分卷写入、串口文件传输。
- 波形分析：从串口文本中提取数值并实时绘制多通道波形，支持自动识别、正则、分隔符、二进制、C scanf 与 JSON 模式。
- 其他：主题外观、模拟会话（含高速压测档位）、配置导入导出。

## v0.2.50 工作台

新配置使用 Signal Dark。已有配置保留原主题，可在设置的主题方案中选择 Signal Dark，切换深浅色时自动配对 Signal Light。工作台点设备行只打开配置草稿，确认参数后再点“打开串口”。连接页的 RX、TX 曲线分别按当前串口最近 64 次采样的峰值缩放，速率以数字为准。

活动栏的代码图标可打开协议解析和自动应答。拼图图标管理声明式 JSON 协议插件。点“添加协议插件” → “载入示例”，用 `A5 E4 0C` 试解析可得到 `Voltage 3.300 V`。试解析不会发送数据。安装后回到列表启用，规则作用于所有串口。接收端需要设置合适的分帧方式，示例连续二进制数据可选固定长度 3。规则只解析已形成的帧，长度字段不参与切帧。停用后可删除。

支持导入和导出单个 `ProtocolRuleConfig`，格式见内置示例。单文件上限 64 KiB，要求非空、互不重叠的帧头，最多 64 个字段，字段总长度不超过 4096 字节。新规则默认停用。自动应答规则也需明确勾选，编辑已启用的规则会实时生效。

## 运行环境

- Windows 10 或更新版本
- .NET SDK 11（仅构建时）
- Python 3 和 Pillow（用于像素差异工具）
- Node.js 22.4+（仅重新采集参考截图时使用）

## 构建与运行

`build/dev.ps1` 会在本机 SDK 中查找 .NET 11，并提供统一的构建、测试和运行入口。

```powershell
.\build\dev.ps1 -Action Build
.\build\dev.ps1 -Action Test
.\build\dev.ps1 -Action Run
.\build\publish-win-x64.ps1   # 发布 win-x64 自包含单文件与 zip 包至 publish/
```

发布模式运行可使用 `run-hagemi.cmd`。

## 配置目录

在设置页分别调整默认终端字号和当前串口字号。接收区的 `Ctrl + 滚轮` 只调整鼠标所在串口；“跟随默认”取消该串口的字号覆盖。程序按设备记住波特率、数据位、停止位、校验、流控、DTR/RTS、分帧、HEX 和行模式等设置。有 VID、PID 和序列号时按三者识别设备，否则按端口名识别。

“启动时恢复标签和分栏”默认开启，恢复标签、分栏方向与比例、焦点和波形提取规则，不恢复收发数据。恢复标签不会自动连接设备，只有单独启用“启动时自动打开串口”的设备才会尝试连接。关闭布局恢复后仍保留各串口参数。已有标签时导入完整配置，串口和布局在下次启动时生效，以免中断当前通信。

程序默认配置保存在 `%LOCALAPPDATA%\HaGemiSerial\settings.json`。设置 `HAGEMISERIAL_DATA_DIR` 可将配置隔离到指定目录，便于自动化与回归验证。配置可在应用内导入或导出；发布包位于 `publish/HaGemiSerial-v<版本>-win-x64.zip`。

## 开发文档

- [架构说明](docs/architecture.md)：工程结构、状态所有权与扩展入口。
- [视觉基准说明](docs/golden/README.md)：固定输入、参考截图与像素比较方法。
- [行为对照与验收清单](docs/parity-tasks.md)：功能对照项与验收记录入口。

## 代码地图

| 路径 | 内容 |
| --- | --- |
| `src/HaGemiSerial.App/Views/MainWindow.axaml` | 桌面壳层的视图装配、窗口交互与全局弹层 |
| `src/HaGemiSerial.App/Views/Shell/` | 活动栏与状态栏 |
| `src/HaGemiSerial.App/Views/Sidebar/` | 连接、快捷命令、协议、文件、高亮、插件与设置侧页 |
| `src/HaGemiSerial.App/Views/EditorGroupView.axaml` | 编辑组、标签、接收区、波形与发送区 |
| `src/HaGemiSerial.App/ViewModels/` | 窗口、编辑组与会话状态 |
| `src/HaGemiSerial.Core/` | 会话、分帧、缓冲区、配置、模拟传输与日志 |
| `src/HaGemiSerial.Transports.Win32/` | Windows 串口枚举与读写 |
| `src/HaGemiSerial.Protocols/` | 帧解析、转义、校验、自动应答与文件传输 |
| `docs/`、`tools/` | 架构、视觉基准、验收清单与辅助工具 |
