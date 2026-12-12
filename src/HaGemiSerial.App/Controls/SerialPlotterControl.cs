using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.Controls;

/// <summary>
/// Native Skia GPU real-time multi-channel serial waveform plotter with auto-scaling,
/// gridlines, color legend, and interactive hover crosshair readout.
/// </summary>
public sealed class SerialPlotterControl : Control
{
    private static readonly IBrush[] PaletteBrushes =
    [
        new SolidColorBrush(Color.Parse("#4EC9B0")),
        new SolidColorBrush(Color.Parse("#569CD6")),
        new SolidColorBrush(Color.Parse("#F14C4C")),
        new SolidColorBrush(Color.Parse("#CCA700")),
        new SolidColorBrush(Color.Parse("#C586C0")),
        new SolidColorBrush(Color.Parse("#FF8C42")),
        new SolidColorBrush(Color.Parse("#89D185")),
        new SolidColorBrush(Color.Parse("#75BEFF")),
    ];

    private static readonly Pen[] PalettePens = [.. PaletteBrushes.Select(b => new Pen(b, 1.65))];
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(32, 160, 170, 185)), 1.0);
    private static readonly Pen CrosshairPen = new(new SolidColorBrush(Color.FromArgb(110, 200, 210, 225)), 1.0);
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#9AA2B1"));
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyle.Normal, FontWeight.Normal);

    private PlotDataBuffer? _buffer;
    private readonly List<PlotSeriesSnapshot> _snapshot = [];
    private long _lastVersion = -1;
    private double? _hoverX;

    public SerialPlotterControl()
    {
        ClipToBounds = true;
    }

    public void Attach(PlotDataBuffer? buffer)
    {
        _buffer = buffer;
        _lastVersion = -1;
        InvalidateVisual();
    }

    public void Refresh(bool force = false)
    {
        if (_buffer is null)
        {
            return;
        }

        var ver = _buffer.Version;
        if (!force && ver == _lastVersion)
        {
            return;
        }

        _lastVersion = ver;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _hoverX = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverX = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 40 || bounds.Height <= 30)
        {
            return;
        }

        if (_buffer is null)
        {
            return;
        }

        _buffer.Snapshot(_snapshot, out var minVal, out var maxVal);
        if (_snapshot.Count == 0)
        {
            var hint = new FormattedText(
                "等待波形数值（支持 key:val / key=val / CSV，如 temp:25.4, hum:60.1）",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                11.5,
                LabelBrush);
            context.DrawText(hint, new Point(14, (bounds.Height - hint.Height) * 0.5));
            return;
        }

        const double padLeft = 52;
        const double padRight = 10;
        const double padTop = 24;
        const double padBottom = 10;
        var plotW = Math.Max(10, bounds.Width - padLeft - padRight);
        var plotH = Math.Max(10, bounds.Height - padTop - padBottom);

        // Add 8% vertical breathing room
        var range = maxVal - minVal;
        var yMin = minVal - range * 0.08;
        var yMax = maxVal + range * 0.08;
        var ySpan = Math.Max(1e-9, yMax - yMin);

        // Horizontal gridlines & Y labels
        for (var g = 0; g <= 4; g++)
        {
            var frac = g / 4.0;
            var y = padTop + frac * plotH;
            context.DrawLine(GridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));

            var val = yMax - frac * ySpan;
            var lbl = new FormattedText(
                val.ToString("G5", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                10,
                LabelBrush);
            context.DrawText(lbl, new Point(4, y - lbl.Height * 0.5));
        }

        // Draw series polylines + top legend
        var legendX = padLeft;
        var hoverNorm = _hoverX.HasValue && _hoverX.Value >= padLeft && _hoverX.Value <= padLeft + plotW
            ? (_hoverX.Value - padLeft) / plotW
            : (double?)null;

        for (var s = 0; s < _snapshot.Count; s++)
        {
            var series = _snapshot[s];
            var pen = PalettePens[s % PalettePens.Length];
            var brush = PaletteBrushes[s % PaletteBrushes.Length];
            var samples = series.Samples;

            if (samples.Length >= 2)
            {
                var stepX = plotW / Math.Max(1, samples.Length - 1);
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    var y0 = padTop + (1.0 - (samples[0] - yMin) / ySpan) * plotH;
                    ctx.BeginFigure(new Point(padLeft, Math.Clamp(y0, padTop, padTop + plotH)), false);
                    for (var i = 1; i < samples.Length; i++)
                    {
                        var x = padLeft + i * stepX;
                        var y = padTop + (1.0 - (samples[i] - yMin) / ySpan) * plotH;
                        ctx.LineTo(new Point(x, Math.Clamp(y, padTop, padTop + plotH)));
                    }

                    ctx.EndFigure(false);
                }

                context.DrawGeometry(null, pen, geom);
            }

            var displayVal = hoverNorm.HasValue && samples.Length > 0
                ? samples[Math.Clamp((int)Math.Round(hoverNorm.Value * (samples.Length - 1)), 0, samples.Length - 1)]
                : series.LatestValue;

            var tag = new FormattedText(
                $"{series.Name}: {displayVal:G5}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                10.5,
                brush);
            if (legendX + tag.Width < bounds.Width - 8)
            {
                context.DrawText(tag, new Point(legendX, 4));
                legendX += tag.Width + 14;
            }
        }

        if (_hoverX.HasValue && _hoverX.Value >= padLeft && _hoverX.Value <= padLeft + plotW)
        {
            context.DrawLine(CrosshairPen, new Point(_hoverX.Value, padTop), new Point(_hoverX.Value, padTop + plotH));
        }
    }
}
