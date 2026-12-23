# FeiyuSerial 行为对照与验收清单

从 **A1（深色中文草稿的壳层）** 开始逐项对照验证，例如“B2，草稿切换自定义波特率”。先复现，再改对应视图或状态所有者。阅读顺序为[仓库约定](../AGENTS.md)、[实现架构](architecture.md)、本清单和[截图与差异验证](golden/README.md)。

## 基准和量尺

参考工程在 `C:\DATA\Code\Rust\FeiyuSerial`，版本 **1.15.14**，提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`。下文 `ui/`、`src-tauri/` 均指参考工程。读取特定版本文件时可用以下命令。

```powershell
git -C C:\DATA\Code\Rust\FeiyuSerial show 000f7f4d8c784bbcd6968aa0b461c8a9821718be:ui/styles.css
```

| 检查项 | 值与出处 |
| --- | --- |
| 深色默认色 | `ui/styles.css` 的 `:root`。编辑区 `#1e1e1e`、侧栏 `#252526`、活动栏 `#333333`、标题栏与输入 `#3c3c3c`、卡片 `#2d2d30`、状态栏与底色 `#181818`、边框 `#2d2d2d`、强调 `#0e639c`、焦点 `#007acc`。叠加遮罩和控件状态按实际选择器计算。 |
| 几何 | 标题栏高 38，标签栏高 35，状态栏高 26，活动栏宽 48，活动项 40 × 40，图标 23 × 23，普通控件高 26；圆角 3、5、7、10。单位是参考端 CSS px。 |
| 字体 | 根字号 13 px。界面字体先选 Segoe UI、Microsoft YaHei UI；等宽字体按 Cascadia Mono、Consolas、Microsoft YaHei Mono、Courier New 回退。单控件字号仍以最终 CSS 为准。 |
| 默认与取景 | `src-tauri/src/config.rs` 默认窗口 1280 × 860。仓库草稿截图使用 1280 × 800 客户区、缩放 100%。`ui/core/layout.js` 在用户未拖动时，侧栏宽取 `round(clamp(200, 宽×0.23, 320))`，发送区展开时高取 `round(clamp(120, 高×0.24, 260))`，该取景下分别为 294、192；配置里的 300/190 还要结合 `sidebarUser` / `txUser` 读取。 |
| 固定设备输入 | [ports.json](golden/ports.json) 的列表项为 `COM16 · USB-SERIAL CH340`。中点两侧各一个空格；产品详情、VID/PID 和序列号取同一条记录。这个文件用于重放枚举，收发测试使用独立 Mock。 |

## 验收清单

缩写路径 `App/` 指 `src/HaGemiSerial.App/`，`Core/` 指 `src/HaGemiSerial.Core/`。参考端行为样例可从 `tools/ui-selftest/suite.js`、`tools/ui-lib.test.mjs` 搜索。表中的行为是验收目标，实施状态以同场景截图或可重放的测试结果为准。

### A · 壳层和静态图像

**A1 深色中文草稿。** 使用固定端口、单组、1280 × 800、鼠标移出控件；在侧栏连接页标题的「＋」创建草稿。主组标签条本身不显示「＋」。参考控件取 `ui/index.html` 的标题栏、活动栏、侧栏、`#draft-pane` 及 `ui/styles.css`。Windows、WebView2 与字体环境按[截图说明](golden/README.md)记录。C# 从 `App/Views/MainWindow.axaml` 找到 `Views/Shell/`、`Views/Sidebar/ConnectionsView.axaml`、`Views/EditorGroupView.axaml` 和 `Views/DraftConnectionView.axaml`。一次修一个矩形边界或一个控件模板。先比标题、活动栏和侧栏右边缘，再比标签、表单、状态栏的边框、文字、图标。草稿区域隐藏接收终端与发送卡；活动栏项目、图标轮廓和选中指示以固定参考截图为准。交付本次控件的坐标、整图差异像素数及前后变化。

**A2 空编辑区。** 新配置、关闭自动打开、无上次活动连接。独立验证默认 1280 × 860 的启动尺寸、无标签的编辑区、侧栏参数和「已打开」提示。依次点连接页标题的「＋」、关闭唯一草稿，编辑区应回到空态。参考 `ui/core/tabs.js`、`ui/core/tab-ui.js` 的 `setEditorMode`。截图和对照保持同样的窗口尺寸与设备列表，每个状态单独成对。

### B · 草稿和连接状态

参考 `ui/core/ports.js`、`tab-ui.js`、`serial.js` 和 `conn-list.js`。C# 表单位于 `App/Views/DraftConnectionView.axaml` 与 `App/Views/Sidebar/ConnectionsView.axaml`，绑定 `SessionDocumentViewModel`。窗口的 `SidebarSession` 在空编辑区提供待编辑对象。已有 `IsDraft`、`HasTerminal`、`FirstOpened`、`ConnectionErrorText` 和 `OpenedSessions`，从这些状态检查数据如何到达真实控件。

| 卡号 | 输入和操作 | 可观察结果 |
| --- | --- | --- |
| B1 | 重放空枚举 `[]`，新建草稿；再单独重放固定 COM16 输入 | 空状态摘要为“未检测到串口，插入设备后自动刷新”，草稿打开按钮禁用；固定枚举时列表项使用上述完整标签，摘要含 `COM16 115200 · 8N1`，已打开列表仍为空。 |
| B2 | 在草稿里选 57600、7 数据位、2 停止位、Even 校验，然后在侧栏改波特率；再试自定义波特率、流控、DTR/RTS | 两处表单、参数摘要及打开时的传输设置都反映同一次编辑。草稿设置与其他已打开连接分别检查。 |
| B3 | 对 Mock 回环打开一次；另在一个新的草稿通过可重复故障输入模拟打开失败 | 成功后原标签切换到接收会话视图、接收工具栏启用、已打开列表出现一项；失败时保留草稿、设置和用户可读的错误。这里的 `HasTerminal` 是现有接收区视图分支标志，不表示 VT/ANSI 终端仿真已启动。记录 `IsDraft`、标签数、已打开数。如果通过假传输测试，记录触发异常的条件。 |
| B4 | 对已打开的测试连接模拟掉线重连，再关闭该连接 | 核对参考等待重连行、状态和关闭后的列表；参考 `my_connections` 只返回本窗口的连接。能枚举到的设备数量与已打开的数量分别验收。 |

### C · 分栏、发送与焦点

**C1 发送区放置与拖动。** 参考 `ui/core/tx-pane.js`、`shell.js`、`layout.js`。C# 从 `App/Views/EditorGroupView.axaml.cs` 的拖动事件及 `MainWindowViewModel` 的组操作追踪。打开两个可区分的 Mock 会话并左右分栏。上下拖动发送区，目标高度小于 70 px 时折成工具条；重新展开后沿水平方向拖入另一组。两栏间只有一张发送卡，折叠状态及发送框随卡一起移动。收掉目标组后检查卡落到存留组；将鼠标移出窗口后释放，确认拖动终止。

**C2 收发归属。** 主、副组分别激活不同的 Mock 连接，依次在发送时确认参考端的当前连接，回环输入分别使用 `LEFT-101`、`RIGHT-202`。记录发送目标、每栏收到的字节、状态栏和标签身份；再移动一个标签并重复。参考 `ui/core/send.js`、`rx-routing.js`、`tab-ui.js`。C# 查 `EditorGroupView.axaml`、`SessionDocumentViewModel`、`Core/Sessions/SerialSession.cs`；保留原会话的缓存和连接。

### D · 快捷键和历史

**D1 Ctrl+1…9。** 参考 `ui/core/shortcuts.js`、`tabs.js`。C# 查 `App/Views/MainWindow.axaml.cs`、`EditorGroupViewModel`。焦点组按“草稿、连接 A、等待重连的连接 B”排列，按 Ctrl+2 应激活 B。参考按 `kind === 'conn'` 计数。聚焦只有一个连接的另一组，Ctrl+1 应切到该组连接，Ctrl+9 保留活动项且事件继续传递。单独检查按住键的重复事件及附加 Alt/Shift 的组合。交付输入的组顺序、原焦点、激活结果及是否处理按键。

**D2 发送历史。** 参考 `ui/core/send.js`、`ui/lib/tx-history.js`；C# 查 `App/Views/EditorGroupView.axaml.cs` 的发送框键盘事件、窗口历史集合及会话输入。Mock 发送 A、B、A，列表应为 A、B。输入尚未发送的 C，移动光标到首字符前按 ↑，应调出 A；移至末尾按 ↓，应恢复 C。选区非空或光标在多行文本中间时保留常规编辑。历史上限默认 50，另用自定义上限 2 验证去重与截断。

### E · 主题、专注模式和窄窗

**E1 控件状态。** 每次选一个控件，按深色/亮色对照其正常、悬停、键盘焦点、选中、禁用中适用的状态。记录参考 CSS 选择器、主题和截图时的鼠标位置。C# 优先定位 `App/Themes/AppStyles.axaml`、`App/Services/ThemeService.cs` 和该控件实际使用的模板；切主题后再切回，核对热更新。字体边缘和图标轮廓纳入整图严格差异。

**E2 专注和缩放。** 在单栏和双栏有连接的状态分别按 F11、Esc。参考 `ui/styles.css` 的 `body.focus-mode`、`ui/core/layout.js`、`shell.js`。专注时标题高 30，活动栏、侧栏、发送区、状态栏隐藏；标签条中 `.tabs-scroll`、`.tab-new`、分段选择和关闭组控件隐藏，工具区 `.tab-tools` 保留。普通模式拖侧栏至宽度小于 120 px 应吸附隐藏。改窗口宽度触发窄栏布局，再做一次；DPI 变化时分别记录逻辑尺寸与物理尺寸，在两端同样缩放下比图。

### F · 配置兼容

旧版 C# 配置从 `Core/Configuration/AppSettings.cs` 的 `AppConfigStore` 进入。用 `new AppConfigStore(tempDirectory)` 指向临时目录的 `settings.json`。先写 `{"language":"en-US"}` 验证缺失字段的默认值，再写含 `isDarkTheme: false`、自定义侧栏宽度、发送历史的既有设置。经 Load → 修改另一字段 → Save → 新建 store → Load 后，断言原来的有效值和新值。涉及真实窗口恢复时，在相同的隔离配置下退出、重新启动后再验。固定 Rust 配置可用于核对行为默认值，C# 兼容性输入取现有 C# JSON 格式。

## 其余模块验收项

| 专项 | 参考输入与入口 | C# 修改起点与最小验收 |
| --- | --- | --- |
| 记录到文件 | `ui/core/record.js`、`record-rotate.js`、`src-tauri/src/recorder/`。对两个连接独立开始、暂停、停止 | `FilesView` 顶部卡片绑定 `OpenedSessions` 中的各会话，配置区绑定 `SidebarSession`。启停、暂停、恢复、路径冲突及分卷见[记录到文件专项验证](#记录到文件专项验证)。 |
| 接收区 | `ui/core/rx-render.js`、`rx-find.js`、`rx-scroll.js`、`rx-save.js`。同一批输入分别切 ASCII/HEX、查找和导出 | `App/Controls/VirtualTerminalControl.cs`、`App/Views/EditorGroupView.axaml.cs`。先做一个搜索词的命中与下一项，用给定输入核对选区与可见行。 |
| 串口终端 | `ui/core/terminal.js`、`ui/core/send.js`。Mock 回环验证 CR/LF、退格、光标、清屏、颜色、分屏、按键及发送归属 | 工具栏 `ToggleTerminalModeCommand` 已接入会话独立屏幕和键盘输入。覆盖范围及待验项见[串口终端专项验证](#串口终端专项验证)。 |
| 显示、语言 | `ui/core/display-helpers.js`、`i18n-bridge.js`、`ui/index.html`。以同一数据切换编码、关键词、语言 | C# 尚无单独的 `DisplayView`。ASCII/HEX 切换在编辑组接收工具栏，关键词规则在 `HighlightsView`，颜色和字体设置在 `SettingsView`。对照参考端确认侧页布局后，复用已有状态和绑定，补齐缺少的界面行为；分别验证 UI、接收显示效果和保存后回读。 |
| 插件及其贡献项 | `ui/core/plugin-list.js`、`src-tauri/src/plugin/`、参考工程的内置插件。对一个已安装插件检查名称、版本、启用及贡献的侧页 | `App/Views/Sidebar/PluginsView.axaml`、`Views/Shell/ActivityBarView.axaml`。插件清单、嵌入的命令页、脚本运行时依次独立验收；现有 Protocols 中的编解码功能按真实插件输入另验。 |

### 串口终端专项验证

本专项在任务表中无独立编号。参考 FeiyuSerial 1.15.14 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be` 的 `setTerminalMode`、`writeTerminalFrames`、`sendTerminalInput`、`localEchoText` 和 `sendTerminalBytes`。从 `MainWindow` 工具栏点击“终端”或“本地回显”，由 `SessionDocumentViewModel` 管理模式。键盘输入沿 `VirtualTerminalControl` → `EditorGroupView` → `SendRawTerminalBytesAsync` → `SerialSession` 发送。

新增 [TerminalBehaviorTests.cs](../tests/HaGemiSerial.Tests/App/TerminalBehaviorTests.cs)。设备输入使用 `MOCK-LB` 和 `MOCK-B` 的纯回环，分帧模式为 `None`。指针和键盘走 Avalonia 无头窗口，解析器测试采用固定字节或字符串。

| 输入 | 操作 | 期望 | 实际 |
| --- | --- | --- | --- |
| 普通日志 `old log`，终端 `prompt>` 和未完的 `ESC[2` | 退出终端，收普通数据，再进入并接收 `J` | 首次进入空屏，重入保留提示符，断开的序列不拼接 | 得到 `prompt>J`，无连接提示或历史 TX |
| 拆包的中文与 `ESC[31m`，本地输入方向键、退格、Ctrl+C 和多行文本 | 在两次 RX 之间执行回显 | 本地退格擦字、方向键不移动光标、控制键可见，RX 保持完整 | 首行 `a中^CX`，X 为红色，第二行 `ab` |
| `main>`、`?1049h`、清屏、页眉页脚、`2;4r`、CR/LF、退格和 ANSI 色 | 在第 2 至 4 行向上及反向滚动，然后 `?1049l` | 滚动局限于指定行，退出后恢复主屏 | 中间三行依次为 B、C、红色 D，反向滚动后页脚仍在，退出恢复 `main>` |
| 7 行文本及两组光标保存和恢复序列，另在备用屏缩窗 | 缩至 5 行并继续输入 | 保留历史及底部命令行，主屏光标和颜色可恢复 | 末行 `cmd>abc`，备用屏退出后绿色 X 位于主屏第 7 行第 3 列 |
| 暂停普通接收显示后进入终端，拖选 `ready` | Ctrl+C，切换到备用屏再返回，无选区再按 Ctrl+C | 复制时不写串口，换屏后清除选区，空选区发送中断 | 剪贴板为 `ready`，随后仅发 `03`。退出后恢复发送区及普通暂停状态 |
| 上箭头、Ctrl+M/J、Shift+Tab、F1、中文及含 CRLF/LF 的粘贴 | 启用 `?1h`、`?2004h` 并比较 TX 字节 | 光标键随设备模式切换，粘贴统一回车且内容不能提前结束粘贴 | 上箭头分别为 `ESC[A`、`ESCOA`，中文 UTF-8，粘贴只有一对有效起止标记 |
| 两个 Mock 标签和分栏，旧连接的粘贴请求 | 切回终端，分栏后右栏回车、左栏退格，另断开重连再提交旧请求 | 焦点对应接收目标，旧连接数据丢弃 | 右栏仅增加 `0D`，左栏仅增加 `08`。重连保留主屏，恢复可见光标和普通按键模式，未发送旧请求 |

调试期间首次编译测试报 `CS0246`，补入 `FrameSlice` 所在的 `HaGemiSerial.Core.Sessions` 命名空间后复现三条失败用例。接入粘贴时 `EditorGroupView.axaml(207,55)` 报 `AVLN3000`，已恢复菜单的 `RoutedEventArgs` 入口。最终运行 `.\build\dev.ps1 -Action Build` 得到 0 警告、0 错误，`.\build\dev.ps1 -Action Test` 通过 142 项，失败 0 项，跳过 0 项。

本卡为行为验证，未采集候选图和像素差异。未使用实体串口，未验收完整 xterm 指令集、宽字符列宽和缩窄时的长行重排。

### 记录到文件专项验证

2026-12-19 对照 FeiyuSerial 1.15.14 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be` 的 `ui/core/record.js` 中的 `recStart`、`recStop`、`recordFallbackPath`，以及 `src-tauri/src/recorder/mod.rs` 中的 `Recorder::start`、`unique_record_path`、`set_paused` 和 `writer.rs` 中的 `derive_paths`、`writer_loop`。C# 入口为 `MainWindow` → `FilesView` → `ToggleDiskLoggingCommand` / `TogglePauseLoggingCommand` → `SerialSession` → `AsyncLogWriter`。全部使用隔离目录和 Mock，未连接实体设备。

| 输入和操作 | 期望 | 实际 |
| --- | --- | --- |
| Avalonia 无头主窗口打开 MOCK-LB，点击记录卡片开始，回环发送 `UI`，用配置区的命令停止 | 同一会话启停，记录中锁定路径，停止解锁 | 路径编辑框依次可编辑、只读、可编辑，文本文件为 `UIUI`（TX 和 RX）。 |
| MOCK-LB 与 MOCK-B 共用 `shared.log` 并勾选三种输出，分别发送 A1、B1，A 暂停时回环 SKIP，恢复后发 A2，停 A 后 B 发 B2 | 三种输出都隔离，暂停只跳过 A 的字节 | 修改前第二个会话仍指向原文件。修改后文本文件分别为 `shared.log` 和 `shared-MOCK-B.log`，文本与原始流分别为 `A1A1A2A2`、`B1B1B2B2`。A 跳过 8 字节，B 跳过 0 字节。 |
| 保存已有原始流 `KEEP`，将同名文本目标设为目录，再用普通文件占用备用目录位置复试 | 全部目标打开后才报告成功，保留已有原始流，失败时可重试 | 修改前未触发备用路径。修改后第一次在当前数据目录的 `record` 子目录写入 `okok`，原文件仍为 `KEEP`。两处都失败时从未发布记录中状态，原始文件可独占打开并可重试。 |
| 并发打开大小写及相对段不同的同名路径，预先保存同名候选文件。另设每卷 2 字节，让其他会话占用第二卷，连续发送 AB、CD 后立即停止 | 已使用的名称和自动派生时遇到的既有文件均受保护，停止后能定位末卷 | 同名候选仍为 `KEEP`，新文件增加 `-2`。首卷为 AB，末卷 `run.002-MOCK-LB.raw` 为 CD，其他会话未被停止。 |
| Mock 驱动在关闭请求后延迟返回完整的 `LAST\n` | 已收到的末帧写入日志，关闭期间不触发自动应答 | 修改前收到 5 字节但文件为空，修改后文件包含全部 5 字节，订阅回调次数为 0。 |

回归入口为 [RecordingSessionTests](../tests/HaGemiSerial.Tests/App/RecordingSessionTests.cs)、[AsyncLogWriterTests](../tests/HaGemiSerial.Tests/Logging/AsyncLogWriterTests.cs) 和 [HighThroughputStressTests](../tests/HaGemiSerial.Tests/Benchmarks/HighThroughputStressTests.cs)。`build/dev.ps1 -Action Build` 通过，0 警告、0 错误。`build/dev.ps1 -Action Test` 最终连续两次 135/135 通过。此前一次未开写盘的 10 MB/s 视口测试丢 15 批、20 帧，单独复测及最终两轮全量未再出现。写盘专项复测 1.99 MB/s，接收 3,161,576 字节，落盘 3,161,555 字节，接收丢帧、日志丢块均为 0。差额 21 字节在换行模式的一条未成帧末行范围内。

边界包括同进程按规范化路径防冲突，跨进程或经硬链接访问同一文件时仍应选用独立路径。换行模式只记录已成帧数据，需要保留任意结尾字节时使用原始流分帧。实体 USB-CDC 设备、屏幕显示内容逐行对照和 HEX 排版仍待单独验证。本轮为行为验证，无候选图或像素差异判定。

### G · 波形提取和外观设置

| 卡号 | 入口、输入和操作 | 期望与实际 |
| --- | --- | --- |
| G1 | 参考提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`；参考数字模板 `ui/lib/template.js` 的 `applyTemplate`，主题/表单 CSS 选择器 `:root`、`.field`、`select`（`ui/styles.css`）。C# 正常入口 `PlotExtractorViewModel` → `PlotExtractorEngine` → `PlotDataBuffer` → `SerialPlotterControl`；外观从 `AppearanceSettingsViewModel` 绑定设置页。输入为 `V=3.30 I=0.10; V=3.31 I=0.11; V=3.32 I=0.12`、不等间隔时间戳、1920×1080 裁剪几何测试、主题色 `#FFB347`。 | 命名/编号正则及无捕获组对一行内全部匹配逐项提取；样本序号/相对时间/本地绝对时间轴刻度、缩放和平移一致，时间轴抽稀按时间桶保留峰谷；自动跟随窗口限制最近点且不丢历史，“显示全部”覆盖完整历史，“跟随最新”维持当前窗口跨度，修改窗口点数会切回对应的最近点视图；同一输入行跨通道时间一致；稀疏时间窗仍将相邻折线纳入自动 Y 量程，拒绝第 9 个通道不触发无效重绘；固定比例裁剪锚点和边界正确；切换 X 视窗后立即操作 Y 轴采用当前 X 视窗量程；主题 HEX 色块与输入值一致。实现于 `PlotExtractorRegressionTests`、`WaveformWorkspaceTests`；构建及测试状态见 `.shots/continued-verification/optimization-report.md`。候选图 `.shots/continued-verification/settings-custom-colors.png`、`.shots/continued-verification/waveform-time-axis.png`。设置色块截图重复采集为 1280×800、1,024,000 像素 `IDENTICAL`；波形重复采集图 1280×800，比较为 `DIFFERENT` 677/1,024,000 像素（0.066113%），最大通道差值 124，边界 `(413, 77, 608, 107)`，差异位于活动 Mock 连接的动态时间显示。波形图使用 `MOCK-LB`，完整对照 FeiyuSerial 波形区域和真实设备行为仍待单独验收。 |
| G2 | 设置侧栏“窗口材质”；沿 `AppearanceSettingsViewModel.SelectedBackdropMode` → `AppSettings.BackdropMode` → `ThemeService.ApplyTheme/ApplyBackdrop`。参考端无 LiquidGlass 等效控件；输入为隔离配置、固定端口枚举，设置深色主题并选择 `LiquidGlass`。 | Acrylic 系统背景回退上增加液态玻璃专属渐变反光、边缘高光和层次阴影；键盘切换材质循环包含 LiquidGlass，Mica/Acrylic/Solid 数值及旧配置语义保持不变。截图 `.shots/continued-verification/liquid-final.png`，1280×800、1 倍缩放；前后对照 `.shots/continued-verification/liquid-compare.txt`：981,720/1,024,000 像素不同，边界 `(1, 1, 1279, 799)`，作为设计效果不做参考端逐像素判定。构建 0 警告/错误；测试 125/125 通过。边界：Win32/Avalonia 无可用系统亚克力时按已有 backdrop 回退，仍渲染应用内渐变表面。 |

### G2 液态玻璃效果优化

参考 FeiyuSerial 1.15.14 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`，表单与主题参考 `ui/styles.css` 的 `:root`、`.field` 和 `select`。参考端没有同类液态玻璃材质。本次按用户要求设计，使用同一 C# 应用改动前后的整窗 RGBA 对照。仅普通深色对照场景要求像素一致。

普通入口为设置 → 外观与材质 → 主题方案中的 `iOS Liquid Glass Dark` 或 `iOS Liquid Glass Light`，也可在窗口材质中选择 `LiquidGlass`。启用深色模式时选择浅色预设仍按既有规则转到深色。调用链为 `SettingsView` → `AppearanceSettingsViewModel` → `ThemeService.ApplyTheme` / `ApplyBackdrop` → `MainWindow` 及其子视图。改动涉及 `App.axaml` 和后台、`AppStyles.axaml`、上述视图模型与主题服务、`MainWindow.axaml`、`ActivityBarView.axaml`、`DraftConnectionView.axaml`、`EditorGroupView.axaml`、`LiquidGlassArtwork.cs`、`LiquidGlassLens.cs`、`VisualVerificationOptions.cs` 和 [LiquidGlassTests.cs](../tests/HaGemiSerial.Tests/App/LiquidGlassTests.cs)。

使用独立配置、`docs/golden/ports.json`、简体中文、1280×800、缩放 1。截图参数为 `--capture-scene` 加下表场景名、`--capture-ports docs/golden/ports.json`、`--capture-output` 加候选图路径。原图、候选图、整图差异和比较器原始输出在 `.shots/g2-liquid-glass/`，文件名前缀分别为 `before-`、`after-`、`diff-` 和 `compare-`。

| 输入及操作 | 期望 | 实际与整图比较输出 |
| --- | --- | --- |
| `liquid-dark-draft` 选择深色玻璃并打开草稿 | 玻璃面板透出冷色背景，控件边缘完整 | 深蓝和紫色曲面，背景在卡内柔化，两个短下拉框圆角完整。`DIFFERENT 1,017,718/1,024,000 pixels (99.386523%); max channel delta=247; bounds=(1, 1, 1279, 799)` |
| `liquid-light-draft` 关闭深色模式，选浅色玻璃并打开草稿 | 浅色底、深色字，卡片边缘有层次 | 青蓝与淡紫背景，边缘高光和阴影可见。`DIFFERENT 1,017,968/1,024,000 pixels (99.410938%); max channel delta=255; bounds=(1, 1, 1279, 799)` |
| `liquid-terminal` 深色玻璃连接 `MOCK-LB`，进入终端并回环发送带颜色的状态行 | 字符清晰，终端内高光限于边缘 | 绿色 OK、串口参数和提示符正常。`DIFFERENT 1,009,366/1,024,000 pixels (98.570898%); max channel delta=212; bounds=(1, 1, 1279, 799)` |
| `liquid-glass-settings` 在普通深色预设下单独切换窗口材质 | 无需更换预设即可使用玻璃 | 材质生效，预设仍为 VS Code Dark+，玻璃预览色块已更新。`DIFFERENT 988,861/1,024,000 pixels (96.568457%); max channel delta=203; bounds=(1, 1, 1279, 799)` |
| `dark-draft` 保留普通深色并打开草稿 | 普通主题外观保持原样 | 修复内边距样式优先级引起的 70 个差异像素后，`IDENTICAL 1280x800; 1,024,000 pixels compared` |

首次 Debug 构建因已有进程锁定应用文件报 `MSB3027`，临时用独立输出目录验证。开发中 `CS1061` 指出 `Point` 无 `Length`，已改为比较两轴位移。最终仓库根目录 `.\build\dev.ps1 -Action Build` 0 警告、0 错误，`.\build\dev.ps1 -Action Test` 144 项全部通过。无头窗口实际点击草稿按钮连接 Mock，并验证切换材质及深浅主题、复用背景、恢复普通样式和配置读写。

风险复查覆盖 Avalonia 12 的命中测试、指针路由、窗口尺寸事件及位图生命周期。装饰层不接收点击，移出视觉树时解除订阅。每套主题首次生成内置背景与低分辨率模糊缓存，窗口退出释放。自定义图片沿用原有裁剪、缩放和模糊，只有内置背景使用折射采样。未改变串口传输、USB-CDC、记录队列或日志写盘。尚未在实体设备、多种 DPI 与不同 GPU 上实测帧耗时。

#### G2 补验 · 液态玻璃沿用普通主题圆角

参考 FeiyuSerial 1.15.14 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be` 的 `ui/styles.css` 中的 `:root`、`.draft-inner`、`.field` 和 `select`。参考端没有液态玻璃，圆角以 C# 普通主题的同一控件为准。设置 → 外观与材质 → 主题方案或窗口材质，经 `AppearanceSettingsViewModel` → `MainWindowViewModel.ApplyAndNotifyTheme` → `ThemeService.ApplyTheme` 更新主窗口。面板与草稿卡沿用 `App.axaml` 中的 8、10，活动按钮、普通按钮及表单、图标按钮沿用 `AppStyles.axaml` 中的 7、6、5。玻璃层向内缩进 1 个逻辑像素，反光与外框同心。玻璃草稿中数据位和停止位保留 64 的宽度，避免裁掉两端圆角。

Windows 10 build 19045、Avalonia 12.2.1、中文、缩放 1、1280×800，沿用上节截图命令和固定枚举。用 `tools/compare-pixels.py` 比较整窗 RGBA。`.shots/g2-glass-corners/` 下按场景名保留 `reference-` 原图、`after-` 候选图、`diff-reference-` 差异图和 `compare-reference-` 原始输出。首次采集的普通深色图有“信号线”悬停背景，结果为 `DIFFERENT 8,865/1,024,000 pixels (0.865723%); max channel delta=31; bounds=(46, 368, 338, 399)`。首轮 `before-`、`diff-` 和 `compare-` 文件均保留。下表统一对照无悬停状态，普通浅色使用本轮修改前截图，其余使用上节 G2 留存的 `after-` 原图。

| 输入与操作 | 期望 | 实际与整图比较输出 |
| --- | --- | --- |
| `liquid-dark-draft` 选深色玻璃并新建连接 | 面板和表单使用普通圆角 | 侧栏、草稿、按钮及下拉框圆角与普通主题一致，保留玻璃边缘和阴影。`DIFFERENT 18,263/1,024,000 pixels (1.783496%); max channel delta=244; bounds=(3, 4, 1064, 799)` |
| `liquid-light-draft` 关闭深色后选浅色玻璃并新建连接 | 深浅切换不改变圆角 | 两个短下拉框边角完整，草稿高光沿外框内缘绘制。`DIFFERENT 16,978/1,024,000 pixels (1.658008%); max channel delta=236; bounds=(3, 4, 1062, 799)` |
| `liquid-glass-settings` 仅把窗口材质切到 LiquidGlass | 保持原预设的圆角 | 预设仍为 VS Code Dark+，设置页表单使用普通圆角。`DIFFERENT 6,827/1,024,000 pixels (0.666699%); max channel delta=244; bounds=(3, 4, 985, 799)` |
| `liquid-terminal` 连接 MOCK-LB 并回环发送彩色状态行 | 终端边框与侧栏同弧度，字符完整 | 终端外框圆角为 8，绿色 OK、115200 8N1 和提示符正常。`DIFFERENT 7,172/1,024,000 pixels (0.700391%); max channel delta=244; bounds=(3, 4, 1277, 799)` |
| `dark-draft`、`light-draft` 用普通深色、浅色打开草稿 | 各自与原图一致 | 两组均为 `IDENTICAL 1280x800; 1,024,000 pixels compared` |

`LiquidGlassTests` 修改前复现 5 个面板圆角被覆盖，修改后验证深色 → 浅色 → 深色的实际控件圆角、装饰层命中测试与点击“打开串口”连接 Mock。`.\build\dev.ps1 -Action Build` 0 警告、0 错误，`.\build\dev.ps1 -Action Test` 通过 144 项，失败 0 项，跳过 0 项。未使用实体设备，未实测其他 DPI。

### G3 · Signal 工作台、协议入口与收发闭环（v0.2.50）

本卡为用户指定的工作区改版。视觉参考 [Ray-lea/Argus](https://github.com/Ray-lea/Argus/tree/96e4fb65a419dd0ecd2be22035bba2c7ff62efea) 的导航和实时指标曲线。C# 修改前提交 `8b684840045e1052b4c6a64206c7c91cc3da9fd4`。兼容性基线为 FeiyuSerial 1.15.14 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`，核对了 `ui/styles.css` 中的 `:root`、`.draft-inner`、`.field`、`select` 和 `ui/core/` 下的 `setEditorMode`、`refreshConns`、`initPluginPanel`。本次未标记 A1、A2 或其余逐像素卡通过。

| 输入 | 操作及入口 | 期望 | 实际 |
| --- | --- | --- | --- |
| 新配置、固定枚举、Mock | MainWindow → EditorGroupView → WorkspaceHomeView，点击设备、关闭唯一草稿、新建波形 | 不擅自打开设备，关闭可返回工作台 | 无头窗口点击后只有一份草稿，已打开列表为空。关闭后可创建独立波形。 |
| 两个 MOCK-LB 草稿 | 第二份改为 57600，从 ConnectionsView 打开，切回第一份再点侧栏按钮 | 优先使用当前草稿参数，已连接时切换到已开会话 | 仅第二份连接，切换保持连接，再点断开。 |
| 新、旧和最小配置 | AppearanceSettingsViewModel → ThemeService，切换明暗并保存重读 | 新用户使用 Signal，旧配置保留 | 新建为 Signal Dark，切到 Signal Light。旧 VS Code Light+ 和显式空规则保留，缺主题字段仍取经典默认值。 |
| A5 E4 0C | PluginsView → ExtensionView → ProtocolsViewModel → ProtocolParserEngine，试解析、安装、启用、回环、重启、停用和删除 | 试解析离线，启用后真实 RX 产生字段 | 试算和 MOCK-LB 收到的电压均为 3.300 V。重启保留启用状态，停用后不再命中。重复帧头、无效 HEX、越界字段与超限文件均被拒绝。替身文件选择器配合真实临时 JSON 验证导出、移除、重新导入。 |
| STATUS 与 HEX F、41 42 | 代码图标 → ProtocolsView → AutoResponderService，启用、修正、删除 | 无效规则有反馈，删除后丢弃待发回复 | 无效 HEX 不产生动作，修正后回复 AB，删除后待解析动作失效。500 帧合成输入仅显示最近 200 行，清空不回填。 |
| 两条指令 A、B | QuickCommandsView → QuickCommandsViewModel，发送 A 并等待 NEVER，点停止或断开 | 不发送 B | 两轮 MOCK-LB 累积 TX 分别为 1 和 2 字节。 |
| Mock 文件 TEST | FilesView → StartFileTransferAsync → RunExclusiveTransportAsync，取消 XModem 后以 Raw 重试 | 无串写，结束可继续发送 | 取消后释放独占，Raw 进度 100%，普通发送 OK 成功。独占期普通写入被拒绝，独占读取仅收到 43。 |
| MOCK-LB 回环 | 连接页查看 RX、TX，波形视图读取 VOLT、CURR | 速率按会话更新，关闭清空，波形不串通道 | 28 行收发各 812 B，另测 2 通道各 24 点。趋势窗口 64 点并验证峰值缩放、淘汰和重置。 |

回归见 [SignalWorkspaceTests.cs](../tests/HaGemiSerial.Tests/App/SignalWorkspaceTests.cs) 和 [RiskFixesRegressionTests.cs](../tests/HaGemiSerial.Tests/RiskFixesRegressionTests.cs)。初次 Debug 构建因正在运行的程序占用 DLL 报 MSB3027，保留原进程，设置 `$env:BaseOutputPath='bin\argus50\'` 后在根目录执行 `.\build\dev.ps1 -Action Build` 和 `.\build\dev.ps1 -Action Test`。构建 0 警告、0 错误，全量 184 项通过，0 失败，0 跳过。测试器提示 VSTEST_ARTIFACTS_DIRECTORY 未设置，已使用临时目录。首轮点击测试因两个入口共用命令而匹配不唯一，已按活动栏按钮定位。传输取消后重试一度进度为 0，补了完成态、过期回调和连接事件检查。

Windows 10 build 19045，Avalonia 12.2.1，zh-CN，1280×800，缩放 1。使用 `tools/capture-candidate.ps1` 和 `docs/golden/ports.json`。本机 `.shots/argus50/` 的 `before` 与 `after` 目录包含整窗候选、与黄金图的差异图及 `verification-report.md`。同目录另有 `tools/compare-pixels.py` 生成的改版前后整窗 RGBA 比较 `compare-<场景>.txt` 与 `diff-<场景>.png`，以及 `traffic.png`、`meter-loopback.png`、`protocols.png`、`plugins.png`、`extension.png`。额外场景使用同名不带后缀的 `--capture-scene`。差异涉及全窗背景、导航、表单、标题和状态栏，均非零。

| 场景 | 相对黄金图的差异像素，改版前 → 后 | 改版后与黄金图比较器输出 |
| --- | --- | --- |
| dark-empty | 143,355 → 1,024,000 | `DIFFERENT 1,024,000/1,024,000 pixels (100.000000%); max channel delta=255; bounds=(0, 0, 1280, 800)` |
| dark-draft | 201,967 → 1,024,000 | `DIFFERENT 1,024,000/1,024,000 pixels (100.000000%); max channel delta=255; bounds=(0, 0, 1280, 800)` |
| light-draft | 195,955 → 1,002,959 | `DIFFERENT 1,002,959/1,024,000 pixels (97.945215%); max channel delta=255; bounds=(0, 0, 1280, 800)` |

风险复查覆盖 Win32/USB-CDC、Avalonia 路由、配置和写盘。串口独占不等待在途写入，繁忙时返回失败，可在当前写入完成后重试。批量发送退订连接与帧事件，重连代次隔离旧指令和应答。图表复用 UI 节拍，不创建定时器。协议显示限制队列和行数，仍沿用每批前 8 帧的采样策略，不能保证高负载下逐帧触发应答。日志仍走原队列，压力测试使用模拟传输。未测试实体设备、不同 DPI、完整外部脚本宿主或各驱动与硬件的文件协议互通。文件传输仍整文件读入内存，超大文件需预留空间。

## 交付记录

1. 写明参考提交、卡号与控件、参考选择器或函数、C# 正常入口、使用的数据和操作顺序。
2. 运行[构建与测试入口](../README.md)，记录命令、退出结果和相关用例。修改范围从该卡给定入口沿真实调用链延伸；若修改状态所有者，说明原绑定和调用者如何继续工作。
3. 视觉卡附同状态的参考图、C# 图、整图差异图和严格差异像素。尺寸一致并且 0 个像素不同才可标为“本场景像素一致”。有差异时交付坐标、改动前后计数和下一处待修控件。裁剪图可帮助定位，整图继续保留。
4. 行为卡给出“输入 → 操作 → 期望 → 实际”。标明 Mock、固定枚举、真实设备中实际采用的证据。构建通过、单场景通过、其他场景待验收分别记录。
