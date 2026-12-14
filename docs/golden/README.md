# 逐像素验收

三张参考 PNG 均取自 FeiyuSerial v1.15.14 Windows 发布版。截图范围是 WebView2 客户区，包含应用自绘标题栏；DWM 外框和阴影在截图范围之外。

| 场景参数 | 参考图 | 操作和初始状态 |
| --- | --- | --- |
| `dark-empty` | [深色空页](feiyu-dark-empty-1280x800.png) | 使用新配置启动，未连接，编辑区没有标签，侧栏仅展开串口详情。 |
| `dark-draft` | [深色草稿](feiyu-dark-draft-1280x800.png) | 点击“打开的连接”栏的 ＋。选中“新建连接”标签，115200、8N1、无流控，DTR 和 RTS 已勾选。 |
| `light-draft` | [浅色草稿](feiyu-light-draft-1280x800.png) | 进入同一草稿后点击标题栏主题按钮。 |

视口固定为 **1280 × 800**，设备像素比为 **1**，语言为 `zh-CN`。参考应用的默认窗口为 1280 × 860；本组比较以指定视口为准。Windows 10 Pro for Workstations build 19045，WebView2 `Edg/158.0.4370.61`。兼容性基线为 FeiyuSerial 1.15.14（Git 提交 `000f7f4d8c784bbcd6968aa0b461c8a9821718be`），参考 EXE 的 SHA-256 为 `5B4F681D094C30C74DDD809D31F35C3ABF0159669108CC83BFE2281E986A8D2D`。

设备名称会影响标签宽度和文本换行。三张基准均重放同一份端口枚举结果，来源是采集机上的 COM16 USB-SERIAL CH340。实机枚举与固定枚举的深色空页、深色草稿分别复抓比较，各 1,024,000 个像素完全一致。C# 候选图应使用相同枚举输入。[固定端口字段](ports.json)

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

将对应的 C# 客户区以 1280 × 800 物理像素保存到候选路径。两端使用相同的语言、主题、设备、焦点、折叠状态和 100% 缩放。桌面窗口的人工截图可使用 `tools/capture-window.ps1`；需要另行确认遮挡、边框、实际客户区大小和显示器缩放。

运行以下命令需要 Python 3 和 Pillow。可用 `python -m pip install Pillow` 安装图像库。

```powershell
python tools/compare-pixels.py docs/golden/feiyu-dark-draft-1280x800.png .shots/csharp-candidate/csharp-dark-draft-1280x800.png --diff .shots/csharp-candidate/diff-dark-draft-1280x800.png
```

## 当前 C# 候选结果

2026-12-11 01:49 使用 .NET SDK 11.0.101、Avalonia 12.2.1、Windows 10 build 19045、1280 × 800 视口和 1 倍渲染缩放采集。运行以下命令可生成候选图、差异图及逐项比较输出：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/capture-candidate.ps1 -AppDll src/HaGemiSerial.App/bin/Debug/net11.0-windows/HaGemiSerial.App.dll
```

当前测量仍有可见差异，三种场景均未达到像素一致。完整日志和差异图保存在 `.shots/csharp-candidate/verification-report.md` 与同目录的 PNG 文件中。重新运行脚本会更新候选结果。

| 场景 | 不同像素 | 占比 | 最大通道差值 | 差异边界 |
| --- | ---: | ---: | ---: | --- |
| `dark-empty` | 37,863 / 1,024,000 | 3.697559% | 255 | `(0, 1, 1280, 799)` |
| `dark-draft` | 51,628 / 1,024,000 | 5.041797% | 255 | `(0, 1, 1280, 799)` |
| `light-draft` | 59,184 / 1,024,000 | 5.779688% | 255 | `(0, 1, 1280, 799)` |

### 已知差异

- 字体栅格化与抗锯齿造成字符像素差异。
- 部分控件状态、图标与插件贡献项仍存在差异。
- 标题栏品牌为 HaGemiSerial，参考截图为 FeiyuSerial，属于有意差异。
- 比较使用整图 RGBA 差异，后续修改后应在同一场景重新测量。

比较器按 RGBA 四通道比较完整图像。退出码 **0** 表示每个像素完全一致，**1** 表示有差异，**2** 表示输入或输出错误（含单色图、全透明图和尺寸不符）。输出给出变化像素数与百分比、单通道最大差值，以及包括左上角、不包括右下角的差异边界。可选对照图左列为参考图，中列为候选，右列以红色标记全部变化像素。

调整界面后重新生成候选图，并保留参考图名、候选与差异图路径、两端运行环境、原始比较输出及仍可见的差异。不同渲染器的字体边缘差异同样计入比较结果。
