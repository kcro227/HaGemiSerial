# 逐像素验收

三张 PNG 均来自 FeiyuSerial **v1.15.14 Windows 发布版**。截图范围是 WebView2 客户区，包含应用自绘标题栏。DWM 外框和阴影在截图范围之外。

| 场景参数 | 参考图 | 操作和初始状态 |
| --- | --- | --- |
| `dark-empty` | [深色空页](feiyu-dark-empty-1280x800.png) | 使用新配置启动，未连接，编辑区没有标签，侧栏仅展开串口详情。 |
| `dark-draft` | [深色草稿](feiyu-dark-draft-1280x800.png) | 点击“打开的连接”栏的 ＋。选中“新建连接”标签，115200、8N1、无流控，DTR 和 RTS 已勾选。 |
| `light-draft` | [浅色草稿](feiyu-light-draft-1280x800.png) | 进入同一草稿后点击标题栏主题按钮。 |

视口固定为 **1280 × 800**，设备像素比为 **1**，语言为 `zh-CN`。参考应用的默认窗口为 1280 × 860；本组比较以指定视口为准。Windows 10 Pro for Workstations build 19045，WebView2 `Edg/158.0.4370.61`。源代码参考提交为 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`。参考 EXE 的 SHA-256 为 `5B4F681D094C30C74DDD809D31F35C3ABF0159669108CC83BFE2281E986A8D2D`。

设备名称会影响标签宽度和文本换行。三张基准均重放同一份端口枚举结果，来源是采集机上的 COM16 USB-SERIAL CH340。原版通过自己的端口列表渲染函数展示这些字段。实机枚举与固定枚举的深色空页、深色草稿分别复抓比较，各 1,024,000 个像素完全一致。C# 候选图应使用相同枚举输入。[固定端口字段](ports.json)

## 重现基准

从项目根目录在 Windows 上运行。采集脚本需要 Node.js 22.4+ 和已安装的 WebView2 Runtime。每次调用均将发布版 EXE 单独复制到临时目录运行，使用独立的配置和 WebView2 缓存，通过回环地址抓取网页客户区。脚本等待端口枚举、快捷指令插件和页面状态就绪，重放端口数据，等待字体加载后按指定视口截图。输出包含运行时版本、设备缩放、当前端口和活动栏列表。

```powershell
$referenceExe = 'C:\DATA\Code\Rust\FeiyuSerial\dist\肥鱼串口-FeiyuSerial-v1.15.14-win64\FeiyuSerial.exe'
foreach ($scene in 'dark-empty', 'dark-draft', 'light-draft') {
    node tools/capture-reference.mjs $referenceExe ".shots/reference-$scene.png" $scene
    if ($LASTEXITCODE -ne 0) { throw "采集失败 $scene" }
}
```

| 基准文件 | PNG 文件 SHA-256 |
| --- | --- |
| `feiyu-dark-empty-1280x800.png` | `0F13EDE93483110D154EA914399919241B7AF00A583F388ED1D417F5569C13D1` |
| `feiyu-dark-draft-1280x800.png` | `3C69EFD5F5A0315788986528EB0B04940B478A5EE53E39693D32908432C21224` |
| `feiyu-light-draft-1280x800.png` | `702AA22AD3A059F4D53BC44CE10E6AF0842E44A8572FF362648FEA77792385BC` |

## 比较候选图

将对应的 C# 客户区以 1280 × 800 物理像素保存到下例中的候选路径。两端使用相同的语言、主题、设备、焦点、折叠状态和 100% 缩放。获取候选图的应用入口见根目录开发说明。桌面窗口的人工截图也可使用 `tools/capture-window.ps1`；需要另行确认遮挡、边框、实际客户区大小和显示器缩放。

运行以下命令需要 Python 3 和 Pillow。可用 `python -m pip install Pillow` 安装图像库。

```powershell
python tools/compare-pixels.py docs/golden/feiyu-dark-draft-1280x800.png .shots/csharp-candidate/csharp-dark-draft-1280x800.png --diff .shots/csharp-candidate/diff-dark-draft-1280x800.png
```

## 当前 C# 候选结果

2026-12-11 01:49 使用 .NET SDK 11.0.101、Avalonia 12.2.1、Windows 10 build 19045、1280 × 800 视口和 1 倍渲染缩放采集。运行完整命令会生成全部候选图、差异图及逐项比较输出：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/capture-candidate.ps1 -AppDll src/HaGemiSerial.App/bin/Debug/net11.0-windows/HaGemiSerial.App.dll
```

当前测量仍有可见差异，三种场景均未达到像素一致。完整日志和差异图保存在 `.shots/csharp-candidate/verification-report.md` 与同目录的 PNG 文件中。后续改动后重新运行脚本，报告会更新为新候选结果。

| 场景 | 不同像素 | 占比 | 最大通道差值 | 差异边界 |
| --- | ---: | ---: | ---: | --- |
| `dark-empty` | 39,828 / 1,024,000 | 3.889453% | 255 | `(0, 1, 1280, 799)` |
| `dark-draft` | 53,593 / 1,024,000 | 5.233691% | 255 | `(0, 1, 1280, 799)` |
| `light-draft` | 61,257 / 1,024,000 | 5.982129% | 255 | `(0, 1, 1280, 799)` |

本轮通过描边图标、硬件详情空白规范化、端口数排除内置 Mock 端口和复现参考端的窗口边缘颜色，dark-draft 比前一轮减少 6,490 个不同像素。当前区域统计中，侧栏矩形 `(56, 38, 350, 774)` 有 31,837 个差异像素，编辑区矩形 `(358, 38, 1272, 774)` 有 30,185 个差异像素；这两个区域是下一轮 A1 的优先定位入口。三种场景均仍有差异，A1 未完成。完整差异图仍计入字体栅格化与所有控件状态，验收继续以全图 RGBA 差异为准。

### 2026-12-11 A1 壳层迭代

本轮将侧栏分组头改为参考结构（左侧 chevron + 段图标 + 标题 + 等宽右对齐 meta，chevon 随展开旋转）、校正“启动时自动打开串口”文案与分帧摘要“关 · 换行”、让侧栏卡片 `box-shadow` 正常渲染（移除卡片的 `ClipToBounds`，深色画布基色与参考端逐点一致）、去掉参考端实际被裁掉的蓝色活动项左条、状态栏计数改为参考端那样的等宽右对齐且不着色、“清屏”改为“清空”。三场景差异较本轮前分别减少约 19k / 22k / 14k 像素。进一步定位到整幅界面比参考端整体下移 1px：外层窗口边框 `WindowFrameBorderThickness` 预留了 1px 布局（参考端的边线是绘制在内容之上的覆盖层），改为不占位后编辑区差异由 32.5k 降到 22.5k；再用侧栏卡片 `Padding="0,1,0,0"` 把侧栏内容单独下移 1px 对齐。随后用逐区域平移搜索确认侧栏/编辑区仍整体左移 1px：把活动栏宽度恢复到参考端的 48（此前为凑边框改成 47 反而把右侧整体挤左 1px）后侧栏对齐、dark-draft 降到 65,066。最终区域分布（dark-draft）：标题栏 4,259、活动栏 6,977、侧栏 26,535、编辑区 23,896、状态栏 3,399。剩余差异以字体栅格化为主，另有活动栏缺少一个参考截图里由插件贡献的图标。A1 仍未达到 0，继续按全图 RGBA 差异验收。

品牌：标题栏使用产品品牌 **HaGemiSerial** + `AppIcon.png`（版本取程序集版本，当前 0.1.0），关于页为“关于 HaGemiSerial”。参考端截图为“肥鱼串口 / FeiyuSerial”品牌，故标题区与参考图有意不同，差异计入上表。

2026-12-12 清理、界面补齐与视觉对齐轮次：`ThemeService` 对齐 `SystemAccentColor`、浅色 `TechBlue` 强调色、`Brush.Hover`/`Brush.HoverStrong`/`Brush.OverlayChip2` 与 `Shadow.Sidebar`；补齐标题栏底边线、状态栏顶边线（`Brush.BorderStrong`）与记录中胶囊、活动栏 6 图标精确 `24×24` 视口（含快捷指令入口与记录红点）及标签栏分段/终端按钮尺寸；三场景像素差异由 `50,174 / 65,453 / 75,096` 降至 `39,828 / 53,593 / 61,257`。同时修复了 `HaGemiSerial.Tests.csproj` 的 `testhost.exe` 启动问题，`.\build\dev.ps1 -Action Build`（0 警告 0 错误）与 `.\build\dev.ps1 -Action Test`（34/34 通过）均可正常执行。

比较器按 RGBA 四通道比较完整图像。退出码 **0** 表示每个像素完全一致，**1** 表示有差异，**2** 表示输入或输出错误（含单色图、全透明图和尺寸不符）。输出给出变化像素数与百分比、单通道最大差值，以及包括左上角、不包括右下角的差异边界。可选对照图左列为原版，中列为候选，右列以红色标记全部变化像素。

开发记录应保留参考图名、候选和差异图路径、两端运行环境、原始比较输出及仍可见的差异。同版本重新采集可先比较 `.shots/reference-*.png` 和本目录已有图。调整复刻样式时只更新候选图。不同渲染器的字体边缘差异同样计入比较结果。
