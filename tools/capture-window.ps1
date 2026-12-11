<#
.SYNOPSIS
  把指定进程的主窗口摆到固定位置/尺寸后截图（物理像素）。
  用于和参考程序 FeiyuSerial 做像素比对。

.EXAMPLE
  # 截参考程序（先自己启动 feiyu-serial.exe）
  pwsh tools/capture-window.ps1 -ProcessName feiyu-serial -Out docs/golden/dark-default.png

  # 截本程序
  pwsh tools/capture-window.ps1 -ProcessName HaGemiSerial.App -Out .shots/cs-dark-default.png

.NOTES
  - 宽高是“逻辑像素”（DIP），脚本按窗口所在显示器的 DPI 换算成物理像素。
    两个程序必须在同一台显示器、同一缩放比例下截图，否则比对没有意义。
  - 截图前会把窗口置前并等待 -SettleMs 毫秒，让过渡动画结束。
  - 鼠标会被移到屏幕左上角，避免 hover 态污染截图。
#>
param(
    [Parameter(Mandatory)] [string] $ProcessName,
    [Parameter(Mandatory)] [string] $Out,
    [int] $Width = 1280,
    [int] $Height = 800,
    [int] $X = 40,
    [int] $Y = 40,
    [int] $SettleMs = 900,
    [switch] $NoResize
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class HgWin {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
}
"@

# 物理像素坐标系
[void][HgWin]::SetProcessDpiAwarenessContext([IntPtr]::new(-4))

$proc = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
    Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero } |
    Select-Object -First 1
if (-not $proc) { throw "找不到带主窗口的进程：$ProcessName" }
$h = $proc.MainWindowHandle

[void][HgWin]::ShowWindow($h, 9)   # SW_RESTORE
$dpi = [HgWin]::GetDpiForWindow($h)
if ($dpi -eq 0) { $dpi = 96 }
$scale = $dpi / 96.0

if (-not $NoResize) {
    $pw = [int][Math]::Round($Width * $scale)
    $ph = [int][Math]::Round($Height * $scale)
    $px = [int][Math]::Round($X * $scale)
    $py = [int][Math]::Round($Y * $scale)
    [void][HgWin]::SetWindowPos($h, [IntPtr]::Zero, $px, $py, $pw, $ph, 0x0040) # SWP_SHOWWINDOW
}
[void][HgWin]::SetForegroundWindow($h)
[void][HgWin]::SetCursorPos(0, 0)
Start-Sleep -Milliseconds $SettleMs

# DWMWA_EXTENDED_FRAME_BOUNDS = 9：去掉不可见的阴影边框
$r = New-Object HgWin+RECT
if ([HgWin]::DwmGetWindowAttribute($h, 9, [ref]$r, 16) -ne 0) {
    [void][HgWin]::GetWindowRect($h, [ref]$r)
}
$w = $r.Right - $r.Left
$hh = $r.Bottom - $r.Top

$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$mode = 'screen'
try {
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $hh))
} catch {
    # 非交互桌面（CI / 沙箱）没有屏幕 DC：退回 PrintWindow(PW_RENDERFULLCONTENT)
    $mode = 'printwindow'
    $wr = New-Object HgWin+RECT
    [void][HgWin]::GetWindowRect($h, [ref]$wr)
    $g.Dispose(); $bmp.Dispose()
    $fw = $wr.Right - $wr.Left; $fh = $wr.Bottom - $wr.Top
    $full = New-Object System.Drawing.Bitmap $fw, $fh
    $g2 = [System.Drawing.Graphics]::FromImage($full)
    $hdc = $g2.GetHdc()
    [void][HgWin]::PrintWindow($h, $hdc, 2)
    $g2.ReleaseHdc($hdc); $g2.Dispose()
    # 裁掉不可见阴影边框，只留 DWM 扩展边界
    $ox = $r.Left - $wr.Left; $oy = $r.Top - $wr.Top
    if ($ox -lt 0 -or $oy -lt 0 -or $w -le 0) { $ox = 0; $oy = 0; $w = $fw; $hh = $fh }
    $bmp = $full.Clone((New-Object System.Drawing.Rectangle $ox, $oy, $w, $hh), $full.PixelFormat)
    $full.Dispose()
    $g = $null
}
if ($g) { $g.Dispose() }

# A disconnected desktop can report success while returning a black bitmap.
# The application always has multiple visible colors within the client area.
$firstVisible = $null
$hasContent = $false
for ($yy = 0; $yy -lt $hh -and -not $hasContent; $yy += 8) {
    for ($xx = 0; $xx -lt $w; $xx += 8) {
        $pixel = $bmp.GetPixel($xx, $yy)
        if ($pixel.A -eq 0) { continue }
        if ($null -eq $firstVisible) { $firstVisible = $pixel.ToArgb() }
        elseif ($pixel.ToArgb() -ne $firstVisible) { $hasContent = $true; break }
    }
}
if (-not $hasContent) {
    $bmp.Dispose()
    throw "Blank window capture ($mode, $w x $hh). Use an interactive desktop or an in-process screenshot."
}

$dir = Split-Path -Parent ([IO.Path]::GetFullPath($Out))
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
$bmp.Save([IO.Path]::GetFullPath($Out), [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

Write-Output ("saved {0}  {1}x{2}px  dpi={3} scale={4} mode={5}" -f $Out, $w, $hh, $dpi, $scale, $mode)
