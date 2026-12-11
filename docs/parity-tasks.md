# FeiyuSerial 复刻任务

从 **A1（深色中文草稿的壳层）** 开始。每次领取一个卡号和一个控件或状态，例如“B2，草稿切换自定义波特率”。先复现，再改对应视图或状态所有者。阅读顺序为[仓库约定](../AGENTS.md)、[实现架构](architecture.md)、本卡和[截图与差异验证](golden/README.md)。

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

## 任务卡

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

## 其余模块如何继续拆卡

| 专项 | 参考输入与入口 | C# 修改起点与最小验收 |
| --- | --- | --- |
| 记录到文件 | `ui/core/record.js`、`record-rotate.js`、`src-tauri/src/recorder/`。对两个连接独立开始、暂停、停止 | C# `FilesView` 已有按活动会话启停、目录、格式、切片大小和写入字节控件；`SessionDocumentViewModel` 与 `SerialSession` 已支持开始/停止，没有单独的 `RecordingView` 或暂停记录操作。先对照参考端确认侧页归属，再验单会话文件字节、双会话隔离、暂停/恢复差异和轮转。 |
| 接收区 | `ui/core/rx-render.js`、`rx-find.js`、`rx-scroll.js`、`rx-save.js`。同一批输入分别切 ASCII/HEX、查找和导出 | `App/Controls/VirtualTerminalControl.cs`、`App/Views/EditorGroupView.axaml.cs`。先做一个搜索词的命中与下一项，用给定输入核对选区与可见行。 |
| 串口终端 | `ui/core/terminal.js`、`ui/core/send.js`。在 Mock 回环会话发送含 CR/LF、退格、光标移动、清屏、颜色和分屏控制序列的固定字节，另验证按键编码和发送归属 | 编辑组工具栏已有“终端”入口，但调用 `ShowTerminalModeUnavailableCommand` 后只显示未实现提示。当前 `VirtualTerminalControl` 按行绘制记录，`IsLineMode` 只控制行号栏/文本左边距。`Core/Formatting/AnsiParser.cs` 当前没有调用点，整个应用尚无 VT/ANSI 屏幕状态或终端输入路径。实现独立终端状态和 VT/ANSI 解析、键盘字节发送路径，并为控制序列提供测试后再接入入口。 |
| 显示、语言 | `ui/core/display-helpers.js`、`i18n-bridge.js`、`ui/index.html`。以同一数据切换编码、关键词、语言 | C# 尚无单独的 `DisplayView`。ASCII/HEX 切换在编辑组接收工具栏，关键词规则在 `HighlightsView`，颜色和字体设置在 `SettingsView`。对照参考端确认侧页布局后，复用已有状态和绑定，补齐缺少的界面行为；分别验证 UI、接收显示效果和保存后回读。 |
| 插件及其贡献项 | `ui/core/plugin-list.js`、`src-tauri/src/plugin/`、参考工程的内置插件。对一个已安装插件检查名称、版本、启用及贡献的侧页 | `App/Views/Sidebar/PluginsView.axaml`、`Views/Shell/ActivityBarView.axaml`。插件清单、嵌入的命令页、脚本运行时依次独立验收；现有 Protocols 中的编解码功能按真实插件输入另验。 |

## 交付一张卡

1. 写明参考提交、卡号与控件、参考选择器或函数、C# 正常入口、使用的数据和操作顺序。
2. 运行[构建与测试入口](../README.md)，记录命令、退出结果和相关用例。修改范围从该卡给定入口沿真实调用链延伸；若修改状态所有者，说明原绑定和调用者如何继续工作。
3. 视觉卡附同状态的参考图、C# 图、整图差异图和严格差异像素。尺寸一致并且 0 个像素不同才可标为“本场景像素一致”。有差异时交付坐标、改动前后计数和下一处待修控件。裁剪图可帮助定位，整图继续保留。
4. 行为卡给出“输入 → 操作 → 期望 → 实际”。标明 Mock、固定枚举、真实设备中实际采用的证据。构建通过、单场景通过、其他场景待验收分别记录。
