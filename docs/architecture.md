# C# 实现与修改入口

解决方案面向 Windows，桌面界面使用 Avalonia 12.2.1，目标框架为 .NET 11。参考端为 FeiyuSerial 1.15.14，Git 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`。本文讲 C# 程序如何运行。逐项复刻的目标值、已知差异和任务卡见[复刻任务](parity-tasks.md)。

## 从可见控件找到代码

1. `src/HaGemiSerial.App/App.axaml.cs` 在桌面生命周期中创建 `MainWindowViewModel` 和 `MainWindow`，设置 `DataContext`，窗口关闭时释放资源。
2. `Views/MainWindow.axaml` 组合标题栏、活动栏、侧栏、编辑组、状态栏和弹层。定位主窗口控件时，从这里跟随实际实例化的子视图。下文的 `Views/`、`ViewModels/`、`Services/`、`Assets/`、`Themes/`、`Controls/` 和 `Localization/` 均位于 `src/HaGemiSerial.App/`。
3. `Views/Shell/ActivityBarView.axaml`、`Views/Shell/StatusBarView.axaml` 分别承载活动栏、状态栏。`Views/Sidebar/` 按侧页拆分。当前已有 `ConnectionsView`、`QuickCommandsView`、`ProtocolsView`、`FilesView`、`HighlightsView`、`SettingsView`、`PluginsView`、`ExtensionView` 和 `AboutView`。记录和显示功能已有部分控件分布在 `FilesView`、`HighlightsView`、设置页及接收工具栏，尚未按参考端组织成相应侧页。对照参考端拆分任务时，应先复用并核对这些现有控件和状态，再补齐缺少的界面与行为。
4. `Views/EditorGroupView.axaml` 由主窗口为主、副两个组分别装配。组级控件绑定 `EditorGroupViewModel`。主组新建草稿从连接页标题的「＋」进入，由 `MainWindowViewModel.AddNewSessionCommand` 路由到焦点组；副组标签栏保留组内「＋」。草稿表单位于 `Views/DraftConnectionView.axaml`，绑定本组活动标签的 `SessionDocumentViewModel`。接收工具栏、专注模式浮动工具条和发送区显隐都从编辑组定位。
5. `App.axaml` 声明全局资源，`Themes/AppStyles.axaml` 定义控件样式，`Assets/Icons.axaml` 定义图标几何。运行时 `Services/ThemeService.cs` 会按设置覆写画刷和字体。颜色初次启动正确、切换主题后出错时，同时检查资源的初值和运行时赋值。
6. `Localization/zh-CN.axaml`、`Localization/en-US.axaml` 存放界面文案，`Services/LocalizationService.cs` 装载语言字典。新文本用相同资源键提供双语值，以 `DynamicResource` 绑定，切换语言后检查按钮、禁用提示、浮层和工具提示。

## 项目依赖与状态所有权

| 项目 | 拥有的数据或操作 | 修改入口 |
| --- | --- | --- |
| HaGemiSerial.App | 桌面窗口、键盘与指针输入、数据绑定、可视状态 | 壳层命令在 `ViewModels/MainWindowViewModel.cs`。鼠标捕获、窗口拖动、选择文本和焦点操作在对应的 `.axaml.cs`。 |
| HaGemiSerial.Core | 串口参数模型、连接生命周期、帧、缓存、配置和磁盘记录 | `Abstractions/ISerialTransport.cs` 定义传输、枚举和热插拔接口。`Sessions/SerialSession.cs` 承担单会话收发与连接状态转换。 |
| HaGemiSerial.Transports.Win32 | Windows 设备枚举、实际串口读写、引脚与热插拔 | `Win32DeviceEnumerator.cs`、`Win32SerialTransport.cs`、`Win32HotPlugMonitor.cs`。系统调用放在该工程的 `Interop/`。 |
| HaGemiSerial.Protocols | 依据字节和规则运行的编解码、校验、解析、自动应答和文件传输 | `Escaping/PayloadCodec.cs`、`Checksums/ChecksumCalculator.cs`、`Parsing/ProtocolParserEngine.cs`、`Automation/AutoResponderService.cs`、`FileTransfer/SerialFileTransferEngine.cs`。 |

App 引用其余三个项目。Protocols 和 Transports.Win32 分别引用 Core，Core 无需加载桌面或 Win32 组件。各工程路径为 `src/<项目名>/`。

| 层级 | C# 所有者 | 修改时怎样保持一致 |
| --- | --- | --- |
| 窗口 | `MainWindowViewModel` | 持有可用端口、会话集合、主副编辑组、焦点组、活动会话、主题与设置。全局菜单和快捷键先解析焦点组。切换标签后，侧栏和状态栏应引用该组的活动对象。 |
| 编辑组 | `EditorGroupViewModel` | 持有本组 `Tabs`、`ActiveTab`。同一个会话从一组移到另一组时移动原对象，保留缓存、连接及输入。组的选择/关闭操作通过回调交给窗口协调。 |
| 标签与连接表单 | `SessionDocumentViewModel` | 持有选中端口、波特率、分帧选项、输入、搜索和连接状态。草稿与侧栏使用同一个编辑对象。端口枚举结果、全部标签、已成功打开的连接是三种不同集合，各视图应选择其实际数据源。 |
| 传输 | `SerialSession` 与其 `ISerialTransport` | 打开成功后才发布已连接状态。打开失败、设备移除、重连、关闭分别有自己的后续操作。换标签只换视图，关闭标签通过会话的释放路径取消计时器、传输及记录。 |
| 持久配置 | `Core/Configuration/AppSettings.cs` 中的 `AppSettings`、`AppConfigStore` | 用有默认值的字段承载新增选项，核对旧配置缺字段、显式设置的值和重新加载三种输入。保存沿用现有 JSON 源生成与临时文件替换流程。 |

例如“草稿从 115200 切到 57600”应只更新当前表单。左侧参数和摘要随同一属性变化。“打开串口”才将此参数生成传输设置，调用该标签已有的连接命令；成功后更新标签、已打开列表和状态栏，失败时保留输入和错误信息。具体的控件取值与失败文案查参考端 `ui/core/tab-ui.js`、`ui/core/serial.js`。

## 接收、发送与线程

```text
ISerialTransport.ReadAsync
  → SerialSession 的读取循环和 StreamFramer
  → 有界 Channel<PooledFrameBatch>
  → 消费者批量写入 SlabRingBuffer，并交给已启用的记录器或解析钩子
  → 会话视图模型刷新快照，VirtualTerminalControl 绘制可见行
```

窗口通过 `DispatcherTimer` 批量调用各会话的 `RefreshUiTick`。当前实现间隔 33 ms。参考端还提供可选刷新节拍，见 `ui/lib/render-scheduler.js`。处理布局差异时，直接检查控件使用的缓存快照；逐帧向 UI 集合追加对象会改变高吞吐路径。

`Controls/VirtualTerminalControl.cs` 按行绘制串口收发记录。`IsLineMode` 控制行号栏和文本左边距，但不提供终端仿真。编辑组工具栏的“终端”按钮当前调用 `MainWindowViewModel.ShowTerminalModeUnavailableCommand`，显示未实现提示。C# 还没有供接收控件使用的 VT 屏幕状态或终端键盘输入管线；`Core/Formatting/AnsiParser.cs` 目前也没有调用点。实现卡见[复刻任务中的串口终端专项](parity-tasks.md#其余模块如何继续拆卡)。

发送从当前会话命令进入，对照协议层已有的 `PayloadCodec` 等生成字节，然后调用 `SerialSession` 写入对应传输。记录与收发计数按会话读取。验证分栏时给两个会话发送不同标志串，查收发目标、记录文件和状态栏的归属。真实串口测试需要实际设备；本地回环可复用 `Core/Mock/MockSerialTransport.cs`，在验收记录中注明输入来源。

## 复用与验证

- **纯外观变更**定位实际子视图、控件模板和主题资源。保留 `x:DataType`；在嵌套 `DataTemplate`、切换 `DataContext` 或引用父级命令时核对实际类型。运行程序通过原窗口入口操作一次，确认按钮响应。
- **交互变更**先把参考端行为拆成输入和可观察结果。会话状态写在对应 VM，模板展示状态，窗口代码负责确需控件实例的焦点、剪贴板和拖动。视觉任务涉及新状态时，查找已有属性和命令，再决定是否扩充。
- **数据变更**以 `tests/HaGemiSerial.Tests/` 的 `App/`、`Framing/`、`Buffers/`、`Logging/`、`Protocols/`、`Win32/` 为测试入口。真实 UI 应用、回环和物理设备提供不同的证据，分别写清已执行的验证。构建、运行和测试命令见[仓库说明](../README.md)。
- **重构**移动一个可独立验证的模块后，沿主窗口入口复测现有行为。例如拆侧栏前后用同一组端口和参数，分别确认“新建标签”“打开”“关闭”和焦点回到发送框。若只在第二栏失效，优先检查绑定到了窗口 `ActiveSession` 还是本组 `ActiveTab`。

## 常见缺陷与 AI 修改护栏

以下条目来自本仓库前期低级 AI 开发中已查实并修复的问题，后续修改必须遵守：

1. **主题色与悬停态必须双主题联动**：禁止在 `AppStyles.axaml` 中硬编码仅适用深色的半透明白色（如 `#1AFFFFFF`、`#10FFFFFF`）或硬编码亮色背景；所有悬停、叠加和强调色统一走 `Brush.Hover`、`Brush.HoverStrong`、`Brush.OverlayChip`、`Brush.Accent` 等资源，并同时核对 `App.axaml` 初值与 `ThemeService.cs` 深/浅两套分支。
2. **禁止局部 1px 凑数补丁**：发现整体偏移时，先对照参考端 `ui/styles.css` 检查边框是否占位、标题栏/状态栏高度与活动栏宽度（48 px）是否一致，不要靠修改无关控件宽度或塞入魔数 `Padding` 掩盖问题。
3. **事件订阅必须成对释放**：`UserControl` 中订阅静态事件（如 `ThemeService.ThemeUpdated`）必须在 `OnAttachedToVisualTree` / `OnDetachedFromVisualTree` 成对增删；窗口级 `SizeChanged` 在 `DisposeAsync` 中取消订阅。
4. **配置兼容必须区分“字段缺失”与“旧默认值”**：在 `AppConfigStore.Load` 中迁移旧字段时，必须先用 `JsonDocument` 确认属性是否存在，不能仅靠与旧默认数值比较，否则最小配置（如 `{"language":"en-US"}`）会被误判为用户自定义值。
5. **切换语言与状态栏同步**：修改语言或活动会话时，确认 `MainWindowViewModel.NotifyStatusBarProperties()` 被调用，避免无活动会话时的状态栏文案残留旧语言。
6. **不保留平行死视图与未引用依赖**：编辑区只维护 `EditorGroupView` + `DraftConnectionView`，不要复制平行视图或引入未使用的第三方布局包。
7. **无白边标题栏与背景图片框架**：`MainWindow.axaml` 使用 `WindowDecorations="BorderOnly"` + `ExtendClientAreaToDecorationsHint="True"` + `ExtendClientAreaTitleBarHeightHint="0"` 去除 Windows 顶部白边（Avalonia 12 无 `ExtendClientAreaChromeHints` 属性）；自定义背景图片位于根 `<Panel>` 最底层，启用图片时 `ThemeService` 自动按 `PanelGlassOpacity` 给各面板画刷叠加透明度（未设置图片时保持 100% 不透明以保证默认像素基准不受影响）。
8. **VS Code 风格分隔条与 T 型连接处**：侧栏分隔条 `SidebarDragSplitter`（8px 热区 + 居中 2px `SidebarSashLine`）与主编辑组水平分隔条 `TxDragSplitter`（`TxSashLine` 向左延伸 4px 形成零断缝 T 型衔接）共同实现交汇处双向拖拽，修改外边距或 `ClipToBounds` 时需同步验证连接处对齐。
