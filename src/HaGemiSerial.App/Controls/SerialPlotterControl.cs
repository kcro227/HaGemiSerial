using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.Controls;

/// <summary>
/// Native Skia GPU real-time multi-channel serial waveform plotter with zero-allocation buffer snapshots,
/// cached geometries & Y-axis labels (so 1000Hz mouse hover crosshair moves rebuild zero geometries),
/// auto-scaling, gridlines, color legend, and interactive hover crosshair readout.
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
    private static readonly Pen DotOutlinePen = new(new SolidColorBrush(Color.FromArgb(190, 20, 22, 26)), 1.0);
    private static readonly Pen HoverRingPen = new(Brushes.White, 1.4);
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(32, 160, 170, 185)), 1.0);
    private static readonly Pen CrosshairPen = new(new SolidColorBrush(Color.FromArgb(110, 200, 210, 225)), 1.0);
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#9AA2B1"));
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyle.Normal, FontWeight.Normal);

    public static readonly StyledProperty<int> MaxPointsProperty =
        AvaloniaProperty.Register<SerialPlotterControl, int>(nameof(MaxPoints), 600);

    public static readonly StyledProperty<bool> ShowPointMarkersProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowPointMarkers));

    public static readonly StyledProperty<double> PointMarkerRadiusProperty =
        AvaloniaProperty.Register<SerialPlotterControl, double>(nameof(PointMarkerRadius), 2.5);

    public static readonly StyledProperty<string> EmptyHintProperty =
        AvaloniaProperty.Register<SerialPlotterControl, string>(nameof(EmptyHint), string.Empty);

    private PlotDataBuffer? _buffer;
    private readonly List<ReusablePlotSeries> _seriesPool = [];
    private readonly StreamGeometry?[] _cachedGeometries = new StreamGeometry?[PlotDataBuffer.MaxChannels];
    private readonly FormattedText?[] _cachedYLabels = new FormattedText?[5];
    private int _cachedChannelCount;
    private long _lastVersion = -1;
    private long _cachedGeometryVersion = -1;
    private Size _cachedBoundsSize;
    private double _cachedYMin;
    private double _cachedYSpan = 1.0;
    private int _maxPoints = 600;
    private bool _showPointMarkers;
    private double _pointMarkerRadius = 2.5;
    private FormattedText? _emptyHintText;
    private double? _hoverX;

    public SerialPlotterControl()
    {
        ClipToBounds = true;
    }

    public int MaxPoints
    {
        get => GetValue(MaxPointsProperty);
        set => SetValue(MaxPointsProperty, value);
    }

    public bool ShowPointMarkers
    {
        get => GetValue(ShowPointMarkersProperty);
        set => SetValue(ShowPointMarkersProperty, value);
    }

    public double PointMarkerRadius
    {
        get => GetValue(PointMarkerRadiusProperty);
        set => SetValue(PointMarkerRadiusProperty, value);
    }

    public string EmptyHint
    {
        get => GetValue(EmptyHintProperty);
        set => SetValue(EmptyHintProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == MaxPointsProperty && change.NewValue is int requestedMaxPoints)
        {
            var clamped = Math.Clamp(requestedMaxPoints, 20, PlotDataBuffer.MaxSamplesPerChannel);
            if (_maxPoints != clamped)
            {
                _maxPoints = clamped;
                _cachedGeometryVersion = -1;
                InvalidateVisual();
            }
        }
        else if (change.Property == ShowPointMarkersProperty && change.NewValue is bool showMarkers)
        {
            if (_showPointMarkers != showMarkers)
            {
                _showPointMarkers = showMarkers;
                InvalidateVisual();
            }
        }
        else if (change.Property == PointMarkerRadiusProperty && change.NewValue is double rawRadius)
        {
            var radius = double.IsFinite(rawRadius) ? Math.Clamp(rawRadius, 1.5, 6.5) : 2.5;
            if (Math.Abs(_pointMarkerRadius - radius) >= 0.05)
            {
                _pointMarkerRadius = radius;
                InvalidateVisual();
            }
        }
        else if (change.Property == EmptyHintProperty)
        {
            _emptyHintText = null;
            InvalidateVisual();
        }
    }

    public void Attach(PlotDataBuffer? buffer)
    {
        _buffer = buffer;
        _lastVersion = -1;
        _cachedGeometryVersion = -1;
        _cachedChannelCount = 0;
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
        var x = e.GetPosition(this).X;
        if (_hoverX is null || Math.Abs(x - _hoverX.Value) >= 1.0)
        {
            _hoverX = x;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverX is not null)
        {
            _hoverX = null;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 40 || bounds.Height <= 30 || _buffer is null)
        {
            return;
        }

        const double padLeft = 52;
        const double padRight = 10;
        const double padTop = 24;
        const double padBottom = 10;
        var plotW = Math.Max(10, bounds.Width - padLeft - padRight);
        var plotH = Math.Max(10, bounds.Height - padTop - padBottom);

        var ver = _buffer.Version;
        if (ver != _cachedGeometryVersion || bounds.Size != _cachedBoundsSize)
        {
            RebuildGeometryCache(ver, bounds.Size, padLeft, padTop, plotW, plotH);
        }

        if (_cachedChannelCount == 0)
        {
            var hintText = GetEmptyHintText();
            context.DrawText(hintText, new Point(14, (bounds.Height - hintText.Height) * 0.5));
            return;
        }

        // Horizontal gridlines & cached Y labels
        for (var g = 0; g <= 4; g++)
        {
            var y = padTop + (g / 4.0) * plotH;
            context.DrawLine(GridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));
            if (_cachedYLabels[g] is { } lbl)
            {
                context.DrawText(lbl, new Point(4, y - lbl.Height * 0.5));
            }
        }

        // Draw cached series polylines + top legend
        var legendX = padLeft;
        var hoverNorm = _hoverX.HasValue && _hoverX.Value >= padLeft && _hoverX.Value <= padLeft + plotW
            ? (_hoverX.Value - padLeft) / plotW
            : (double?)null;

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            var pen = PalettePens[s % PalettePens.Length];
            var brush = PaletteBrushes[s % PaletteBrushes.Length];

            if (_cachedGeometries[s] is { } geom)
            {
                context.DrawGeometry(null, pen, geom);
            }

            if ((_showPointMarkers || series.Count == 1) && series.Count > 0)
            {
                var r = _pointMarkerRadius;
                var stepX = series.Count > 1 ? plotW / (series.Count - 1) : 0;
                var stride = stepX > 0.01 ? Math.Max(1, (int)Math.Ceiling((r * 2.2) / stepX)) : 1;
                for (var i = 0; i < series.Count; i += stride)
                {
                    var px = series.Count > 1 ? padLeft + i * stepX : padLeft + plotW * 0.5;
                    var py = Math.Clamp(padTop + (1.0 - (series.Buffer[i] - _cachedYMin) / _cachedYSpan) * plotH, padTop, padTop + plotH);
                    context.DrawEllipse(brush, DotOutlinePen, new Point(px, py), r, r);
                }

                // Always draw the latest sample dot
                if (series.Count > 1 && (series.Count - 1) % stride != 0)
                {
                    var lastIdx = series.Count - 1;
                    var px = padLeft + lastIdx * stepX;
                    var py = Math.Clamp(padTop + (1.0 - (series.Buffer[lastIdx] - _cachedYMin) / _cachedYSpan) * plotH, padTop, padTop + plotH);
                    context.DrawEllipse(brush, DotOutlinePen, new Point(px, py), r, r);
                }
            }

            var sampleIdx = hoverNorm.HasValue && series.Count > 0
                ? Math.Clamp((int)Math.Round(hoverNorm.Value * (series.Count - 1)), 0, series.Count - 1)
                : -1;
            var displayVal = sampleIdx >= 0 ? series.Buffer[sampleIdx] : series.LatestValue;

            if (sampleIdx >= 0 && series.Count > 0)
            {
                var stepX = series.Count > 1 ? plotW / (series.Count - 1) : 0;
                var hx = series.Count > 1 ? padLeft + sampleIdx * stepX : padLeft + plotW * 0.5;
                var hy = Math.Clamp(padTop + (1.0 - (displayVal - _cachedYMin) / _cachedYSpan) * plotH, padTop, padTop + plotH);
                var hr = Math.Max(3.2, _pointMarkerRadius + 1.0);
                context.DrawEllipse(brush, HoverRingPen, new Point(hx, hy), hr, hr);
            }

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

    private FormattedText GetEmptyHintText()
    {
        if (_emptyHintText is null)
        {
            var text = string.IsNullOrWhiteSpace(EmptyHint) ? "No waveform data" : EmptyHint;
            _emptyHintText = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                11.5,
                LabelBrush);
        }

        return _emptyHintText;
    }

    private void RebuildGeometryCache(long version, Size size, double padLeft, double padTop, double plotW, double plotH)
    {
        _cachedGeometryVersion = version;
        _cachedBoundsSize = size;
        _cachedChannelCount = _buffer!.SnapshotInto(_seriesPool, _maxPoints, out var minVal, out var maxVal);
        if (_cachedChannelCount == 0)
        {
            return;
        }

        var range = maxVal - minVal;
        var yMin = minVal - range * 0.08;
        var yMax = maxVal + range * 0.08;
        var ySpan = Math.Max(1e-9, yMax - yMin);
        _cachedYMin = yMin;
        _cachedYSpan = ySpan;

        for (var g = 0; g <= 4; g++)
        {
            var val = yMax - (g / 4.0) * ySpan;
            _cachedYLabels[g] = new FormattedText(
                val.ToString("G5", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                10,
                LabelBrush);
        }

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            if (series.Count < 2)
            {
                _cachedGeometries[s] = null;
                continue;
            }

            var stepX = plotW / Math.Max(1, series.Count - 1);
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                var y0 = padTop + (1.0 - (series.Buffer[0] - yMin) / ySpan) * plotH;
                ctx.BeginFigure(new Point(padLeft, Math.Clamp(y0, padTop, padTop + plotH)), false);
                for (var i = 1; i < series.Count; i++)
                {
                    var x = padLeft + i * stepX;
                    var y = padTop + (1.0 - (series.Buffer[i] - yMin) / ySpan) * plotH;
                    ctx.LineTo(new Point(x, Math.Clamp(y, padTop, padTop + plotH)));
                }

                ctx.EndFigure(false);
            }

            _cachedGeometries[s] = geom;
        }
    }
}
