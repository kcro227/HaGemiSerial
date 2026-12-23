using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.Controls;

public readonly record struct PlotViewportState(
    int TotalSamples,
    int ChannelCount,
    int VisibleStart,
    int VisibleEnd,
    bool IsAutoFitX,
    bool IsAutoFollowX,
    bool IsAutoFitY);

/// <summary>
/// Native Skia GPU real-time multi-channel serial waveform plotter with retain-all dynamic history,
/// Min-Max envelope decimation for smooth 120fps rendering at any sample count, interactive mouse-wheel
/// zoom (X / Y / 2D anchored at cursor), click-drag panning, double-click reset, and exact hover crosshair readout.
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
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(30, 160, 170, 185)), 1.0);
    private static readonly Pen AxisBorderPen = new(new SolidColorBrush(Color.FromArgb(55, 160, 170, 185)), 1.0);
    private static readonly Pen CrosshairPen = new(new SolidColorBrush(Color.FromArgb(120, 200, 210, 225)), 1.0);
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#9AA2B1"));
    private static readonly IBrush HoverBadgeBg = new SolidColorBrush(Color.FromArgb(200, 30, 34, 42));
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyle.Normal, FontWeight.Normal);

    private static readonly Cursor CursorPlot = new(StandardCursorType.Cross);
    private static readonly Cursor CursorGrab = new(StandardCursorType.Hand);
    private static readonly Cursor CursorYAxis = new(StandardCursorType.SizeNorthSouth);

    private const double PadLeft = 58.0;
    private const double PadRight = 12.0;
    private const double PadTop = 24.0;
    private const double PadBottom = 22.0;

    public static readonly StyledProperty<int> MaxPointsProperty =
        AvaloniaProperty.Register<SerialPlotterControl, int>(nameof(MaxPoints), 600);

    public static readonly StyledProperty<bool> ShowPointMarkersProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowPointMarkers));

    public static readonly StyledProperty<double> PointMarkerRadiusProperty =
        AvaloniaProperty.Register<SerialPlotterControl, double>(nameof(PointMarkerRadius), 2.5);

    public static readonly StyledProperty<string> EmptyHintProperty =
        AvaloniaProperty.Register<SerialPlotterControl, string>(nameof(EmptyHint), string.Empty);
    public static readonly StyledProperty<string> XAxisModeProperty =
        AvaloniaProperty.Register<SerialPlotterControl, string>(nameof(XAxisMode), "Samples");

    private PlotDataBuffer? _buffer;
    private readonly List<ReusablePlotSeries> _seriesPool = [];
    private readonly StreamGeometry?[] _cachedGeometries = new StreamGeometry?[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _cachedYLabels = new PlotLabel[5];
    private readonly PlotLabel[] _cachedXLabels = new PlotLabel[6];
    private readonly LegendEntry[] _legends = new LegendEntry[PlotDataBuffer.MaxChannels];
    private struct LegendEntry
    {
        public string? Name, Value, Overflow;
        public TextLayout? Layout;
    }
    private struct PlotLabel
    {
        private string? _text;
        public TextLayout? Layout { get; private set; }

        public TextLayout Update(string text, double size)
        {
            if (Layout is not null && _text == text) return Layout;
            Layout?.Dispose();
            _text = text;
            return Layout = new TextLayout(text, MonoTypeface, size, LabelBrush);
        }
    }
    private PlotLabel _hoverBadge;
    private (int Sample, long Ticks, long Origin, string Mode) _badgeKey;
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private Size? _pendingSize;
    private readonly Action<TimeSpan> _hoverFrame;
    private bool _hoverPending;
    internal int GeometryBuilds { get; private set; }
    internal int LegendBuilds { get; private set; }
    private int _cachedChannelCount;
    private int _cachedTotalSamples;
    private long _lastVersion = -1;
    private long _cachedGeometryVersion = -1;
    private Size _cachedBoundsSize;
    private bool _viewportDirty = true;

    // Viewport state (data coordinates)
    private bool _autoFitX = true;
    private bool _showAllHistory;
    private bool _autoFollowX = true;
    private bool _autoFitY = true;
    private double _viewXStart;
    private double _viewXEnd = 1.0;
    private double _viewYMin;
    private double _viewYMax = 1.0;
    private double _renderedXStart;
    private double _renderedXEnd = 1.0;
    private long _renderedTimestampStartTicks;
    private long _renderedTimestampEndTicks;
    private int _timeAxisChannelIndex;
    private double _renderedYMin;
    private double _renderedYSpan = 1.0;

    // Interactive drag state
    private bool _isDragging;
    private bool _dragStartedOnYAxis;
    private bool _dragPanYUnlocked;
    private Point _dragStartPoint;
    private double _dragStartXStart;
    private double _dragStartXEnd;
    private double _dragStartYMin;
    private double _dragStartYMax;

    // Hover state
    private double? _hoverX;
    private double? _hoverY;
    private double[] _hoverValues = [];
    private bool[] _hoverValid = [];

    // Styling / cached text
    private bool _showPointMarkers;
    private double _pointMarkerRadius = 2.5;
    private FormattedText? _emptyHintText;
    private PlotViewportState? _lastEmittedViewport;
    private PlotViewportState? _pendingViewport;
    private bool _viewportPosted;
    private long _timestampOrigin;
    private bool IsTimeAxis => XAxisMode is "RelativeTime" or "Timestamp";

    public string XAxisMode
    {
        get => GetValue(XAxisModeProperty);
        set => SetValue(XAxisModeProperty, value);
    }


    public static readonly StyledProperty<PlotYRange?> FixedRangeProperty =
        AvaloniaProperty.Register<SerialPlotterControl, PlotYRange?>(nameof(FixedRange));

    public PlotYRange? FixedRange
    {
        get => GetValue(FixedRangeProperty);
        set => SetValue(FixedRangeProperty, value);
    }

    public SerialPlotterControl()
    {
        ClipToBounds = true;
        Cursor = CursorPlot;
        _resizeTimer.Tick += (_, _) =>
        {
            CancelResize();
            if (_buffer is null || Bounds.Size == _cachedBoundsSize) return;
            _viewportDirty = true;
            InvalidateVisual();
        };
        _hoverFrame = _ =>
        {
            if (!_hoverPending) return;
            _hoverPending = false;
            if (!_isDragging && _hoverX.HasValue) InvalidateVisual();
        };
    }

    private void CancelResize()
    {
        _resizeTimer.Stop();
        _pendingSize = null;
    }

    private void ReleasePlotCache()
    {
        CancelResize();
        _hoverPending = false;
        _hoverBadge.Layout?.Dispose();
        _hoverBadge = default;
        foreach (var entry in _legends) entry.Layout?.Dispose();
        foreach (var label in _cachedXLabels) label.Layout?.Dispose();
        foreach (var label in _cachedYLabels) label.Layout?.Dispose();
        Array.Clear(_legends);
        Array.Clear(_cachedXLabels);
        Array.Clear(_cachedYLabels);
        Array.Clear(_cachedGeometries);
        _viewportDirty = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleasePlotCache();
        _hoverX = _hoverY = null;
        base.OnDetachedFromVisualTree(e);
    }

    public event EventHandler<PlotViewportState>? ViewportChanged;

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

    public bool IsAutoFitX => _autoFitX;
    public bool IsAutoFollowX => _autoFollowX;
    public bool IsAutoFitY => _autoFitY && FixedRange is null;
    public double ViewXStart => _renderedXStart;
    public double ViewXEnd => _renderedXEnd;
    public double ViewYMin => _renderedYMin;
    public double ViewYMax => _renderedYMin + _renderedYSpan;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == FixedRangeProperty)
        {
            _autoFitY = true;
            _viewportDirty = true;
            InvalidateVisual();
        }

        if (change.Property == XAxisModeProperty || change.Property == MaxPointsProperty)
        {
            _showAllHistory = false;
            _autoFitX = true;
            _autoFollowX = true;
            _isDragging = false;
            _viewportDirty = true;
            InvalidateVisual();
        }

        if (change.Property == ShowPointMarkersProperty && change.NewValue is bool showMarkers)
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
        ReleasePlotCache();
        _buffer = buffer;
        _timestampOrigin = 0;
        _lastVersion = -1;
        _cachedGeometryVersion = -1;
        _cachedChannelCount = 0;
        _cachedTotalSamples = 0;
        _lastEmittedViewport = null;
        _pendingViewport = null;
        _isDragging = false;
        _hoverX = null;
        _hoverY = null;
        _autoFitX = true;
        _showAllHistory = false;
        _autoFollowX = true;
        _autoFitY = true;
        _viewportDirty = true;
        InvalidateVisual();
    }

    public void Refresh(bool force = false)
    {
        if (_buffer is null)
        {
            return;
        }

        var ver = _buffer.Version;
        if (!force && ver == _lastVersion && !_viewportDirty)
        {
            return;
        }

        _lastVersion = ver;
        InvalidateVisual();
    }

    /// <summary>
    /// Resets zoom and live follow while respecting the configured Y range.
    /// </summary>
    public void ResetView()
    {
        _pendingViewport = null;
        _lastEmittedViewport = null;
        _autoFitX = true;
        _showAllHistory = true;
        _autoFollowX = true;
        _autoFitY = true;
        _viewportDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Enables following the latest incoming samples while preserving current X zoom span if zoomed in.
    /// </summary>
    public void FollowLatest()
    {
        if (_buffer is null)
        {
            ResetView();
            return;
        }

        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        var maxX = Math.Max(0.0, axis.End);
        var windowSpan = Math.Max(1.0, axis.End - axis.WindowStart);
        var span = _autoFitX ? windowSpan : Math.Max(1.0, _viewXEnd - _viewXStart);
        _showAllHistory = false;
        _autoFitX = false;
        _viewXEnd = maxX;
        _viewXStart = Math.Max(0.0, maxX - span);
        _autoFollowX = true;
        _viewportDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Zooms the viewport around normalized plot coordinates <paramref name="normX"/> (0=left, 1=right)
    /// and <paramref name="normY"/> (0=top, 1=bottom). <paramref name="factor"/> &lt; 1 zooms in, &gt; 1 zooms out.
    /// </summary>
    public void ZoomAt(double normX, double normY, double factor, bool zoomX, bool zoomY)
    {
        if (_buffer is null || !double.IsFinite(factor) || factor <= 0)
        {
            return;
        }

        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        if (axis.Count == 0)
        {
            return;
        }

        normX = Math.Clamp(normX, 0.0, 1.0);
        normY = Math.Clamp(normY, 0.0, 1.0);

        if (zoomX && axis.End > 0)
        {
            var maxX = (double)axis.End;
            var curStart = _autoFitX ? GetAutoFitStart(axis) : _viewXStart;
            var curEnd = _autoFitX ? maxX : _viewXEnd;
            var curSpan = Math.Max(1.0, curEnd - curStart);
            var minSpan = Math.Min(IsTimeAxis ? TimeSpan.TicksPerMillisecond : 4.0, maxX);
            var newSpan = Math.Clamp(curSpan * factor, minSpan, maxX);

            if (newSpan >= maxX - 1e-4)
            {
                _autoFitX = axis.WindowStart == 0;
                _showAllHistory = _autoFitX;
                _autoFollowX = true;
                _viewXStart = 0.0;
                _viewXEnd = maxX;
            }
            else
            {
                var anchor = curStart + normX * curSpan;
                var nextStart = anchor - normX * newSpan;
                var nextEnd = nextStart + newSpan;
                ClampXRange(ref nextStart, ref nextEnd, maxX);

                _autoFitX = false;
                _autoFollowX = nextEnd >= maxX - 0.5 && factor > 1.0 && _autoFollowX;
                _viewXStart = nextStart;
                _viewXEnd = nextEnd;
            }
        }

        if (zoomY && FixedRange is null)
        {
            EnsureAutoYBounds();
            var curYMin = _renderedYMin;
            var curYSpan = Math.Max(1e-9, _renderedYSpan);
            var curYMax = curYMin + curYSpan;
            var anchorY = curYMax - normY * curYSpan;
            var newYSpan = Math.Clamp(curYSpan * factor, 1e-6, 1e12);
            var nextYMax = anchorY + normY * newYSpan;
            var nextYMin = nextYMax - newYSpan;

            _autoFitY = false;
            _viewYMin = nextYMin;
            _viewYMax = nextYMax;
        }

        _viewportDirty = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Pans the viewport by normalized plot deltas (+deltaNormX = mouse dragged right, +deltaNormY = mouse dragged down).
    /// </summary>
    public void PanBy(double deltaNormX, double deltaNormY, bool panX, bool panY)
    {
        if (_buffer is null)
        {
            return;
        }

        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        if (axis.Count == 0)
        {
            return;
        }

        if (panX && axis.End > 0)
        {
            var maxX = (double)axis.End;
            var curStart = _autoFitX ? GetAutoFitStart(axis) : _viewXStart;
            var curEnd = _autoFitX ? maxX : _viewXEnd;
            var span = Math.Max(1.0, curEnd - curStart);
            if (span < maxX - 1e-4)
            {
                var nextStart = curStart - deltaNormX * span;
                var nextEnd = nextStart + span;
                ClampXRange(ref nextStart, ref nextEnd, maxX);
                _autoFitX = false;
                _showAllHistory = false;
                _autoFollowX = false;
                _viewXStart = nextStart;
                _viewXEnd = nextEnd;
            }
        }

        if (panY && FixedRange is null)
        {
            EnsureAutoYBounds();
            var curYMin = _renderedYMin;
            var curYSpan = Math.Max(1e-9, _renderedYSpan);
            var shift = deltaNormY * curYSpan;
            _autoFitY = false;
            _viewYMin = curYMin + shift;
            _viewYMax = curYMin + curYSpan + shift;
        }

        _viewportDirty = true;
        InvalidateVisual();
    }

    private void EnsureAutoYBounds()
    {
        if (!_autoFitY || _buffer is null)
        {
            return;
        }

        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        if (axis.Count == 0)
        {
            return;
        }

        var end = _autoFitX || _autoFollowX ? axis.End : _viewXEnd;
        var start = _autoFitX
            ? GetAutoFitStart(axis)
            : _autoFollowX
                ? Math.Max(0, end - Math.Max(1, _viewXEnd - _viewXStart))
                : _viewXStart;
        _buffer.SnapshotViewport(_seriesPool, start, end, 256, out _, out var minVal, out var maxVal, IsTimeAxis ? axis.Origin : null);
        var range = maxVal - minVal;
        _renderedYMin = minVal - range * 0.08;
        _renderedYSpan = Math.Max(1e-9, (maxVal + range * 0.08) - _renderedYMin);
    }

    private double GetAutoFitStart(PlotAxisRange axis) => _showAllHistory ? 0 : axis.WindowStart;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_buffer is null || _buffer.MaxSampleCount == 0)
        {
            return;
        }

        var bounds = Bounds;
        var plotW = Math.Max(10.0, bounds.Width - PadLeft - PadRight);
        var plotH = Math.Max(10.0, bounds.Height - PadTop - PadBottom);
        var pos = e.GetPosition(this);
        var normX = Math.Clamp((pos.X - PadLeft) / plotW, 0.0, 1.0);
        var normY = Math.Clamp((pos.Y - PadTop) / plotH, 0.0, 1.0);

        var delta = e.Delta.Y;
        if (Math.Abs(delta) < 1e-6)
        {
            return;
        }

        var factor = Math.Pow(0.82, delta);
        var onYAxis = pos.X < PadLeft;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        var zoomY = onYAxis || shift || ctrl;
        var zoomX = !onYAxis && !shift;

        ZoomAt(normX, normY, factor, zoomX, zoomY);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        if (_buffer is null || _buffer.MaxSampleCount == 0)
        {
            return;
        }

        var pos = e.GetPosition(this);
        _isDragging = true;
        _dragStartPoint = pos;
        _dragStartedOnYAxis = pos.X < PadLeft;
        _dragPanYUnlocked = !_autoFitY || _dragStartedOnYAxis || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _dragStartXStart = _renderedXStart;
        _dragStartXEnd = _renderedXEnd;
        _dragStartYMin = _renderedYMin;
        _dragStartYMax = _renderedYMin + _renderedYSpan;
        _hoverX = null;
        _hoverY = null;

        Cursor = _dragStartedOnYAxis ? CursorYAxis : CursorGrab;
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var bounds = Bounds;
        var plotW = Math.Max(10.0, bounds.Width - PadLeft - PadRight);
        var plotH = Math.Max(10.0, bounds.Height - PadTop - PadBottom);

        if (_isDragging && _buffer is not null)
        {
            var dx = pos.X - _dragStartPoint.X;
            var dy = pos.Y - _dragStartPoint.Y;
            var maxX = (double)_buffer.GetAxisRange(MaxPoints, IsTimeAxis).End;

            if (!_dragPanYUnlocked && Math.Abs(dy) > 12.0 && Math.Abs(dy) > Math.Abs(dx) * 1.25)
            {
                _dragPanYUnlocked = true;
            }

            if (!_dragStartedOnYAxis && maxX > 0)
            {
                var spanX = Math.Max(1.0, _dragStartXEnd - _dragStartXStart);
                if (spanX < maxX - 1e-4)
                {
                    var nextStart = _dragStartXStart - (dx / plotW) * spanX;
                    var nextEnd = nextStart + spanX;
                    ClampXRange(ref nextStart, ref nextEnd, maxX);
                    _autoFitX = false;
                    _autoFollowX = false;
                    _viewXStart = nextStart;
                    _viewXEnd = nextEnd;
                }
            }

            if (_dragPanYUnlocked && FixedRange is null)
            {
                var spanY = Math.Max(1e-9, _dragStartYMax - _dragStartYMin);
                var shiftY = (dy / plotH) * spanY;
                _autoFitY = false;
                _viewYMin = _dragStartYMin + shiftY;
                _viewYMax = _dragStartYMax + shiftY;
            }

            _viewportDirty = true;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        Cursor = pos.X < PadLeft ? CursorYAxis : CursorPlot;
        if (_hoverX is null || _hoverY is null
            || Math.Abs(pos.X - _hoverX.Value) >= 1.0
            || Math.Abs(pos.Y - _hoverY.Value) >= 1.0)
        {
            _hoverX = pos.X;
            _hoverY = pos.Y;
            if (!_hoverPending && TopLevel.GetTopLevel(this) is { } host)
            {
                _hoverPending = true;
                host.RequestAnimationFrame(_hoverFrame);
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDragging)
        {
            _isDragging = false;
            if (Equals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }

            var pos = e.GetPosition(this);
            Cursor = pos.X < PadLeft ? CursorYAxis : CursorPlot;
            _hoverX = pos.X;
            _hoverY = pos.Y;
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isDragging)
        {
            _isDragging = false;
            Cursor = CursorPlot;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_isDragging && (_hoverX is not null || _hoverY is not null))
        {
            _hoverX = null;
            _hoverY = null;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 40 || bounds.Height <= 30)
        {
            return;
        }

        // Paint transparent hit-test surface across full control bounds so pan/zoom works everywhere
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, bounds.Width, bounds.Height));

        if (_buffer is null)
        {
            DrawEmptyHint(context, bounds);
            return;
        }

        var plotW = Math.Max(10.0, bounds.Width - PadLeft - PadRight);
        var plotH = Math.Max(10.0, bounds.Height - PadTop - PadBottom);
        var plotRect = new Rect(PadLeft, PadTop, plotW, plotH);

        var ver = _buffer.Version;
        if (_viewportDirty || ver != _cachedGeometryVersion)
        {
            if (_pendingSize.HasValue) CancelResize();
            RebuildGeometryCache(ver, bounds.Size, plotW, plotH);
        }
        else if (bounds.Size == _cachedBoundsSize)
        {
            if (_pendingSize.HasValue) CancelResize();
        }
        else if (_pendingSize != bounds.Size && _cachedChannelCount > 0)
        {
            _pendingSize = bounds.Size;
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }

        if (_cachedChannelCount == 0 || _cachedTotalSamples == 0)
        {
            DrawEmptyHint(context, bounds);
            EmitViewportState();
            return;
        }

        // Horizontal gridlines & cached Y labels
        for (var g = 0; g <= 4; g++)
        {
            var y = PadTop + (g / 4.0) * plotH;
            context.DrawLine(GridPen, new Point(PadLeft, y), new Point(PadLeft + plotW, y));
            if (_cachedYLabels[g].Layout is { } lbl)
            {
                lbl.Draw(context, new Point(Math.Max(2, PadLeft - lbl.Width - 6), y - lbl.Height * 0.5));
            }
        }

        // Vertical gridlines & cached X sample-index labels
        var nextLabelLeft = PadLeft;
        for (var g = 0; g <= 5; g++)
        {
            var x = PadLeft + (g / 5.0) * plotW;
            context.DrawLine(GridPen, new Point(x, PadTop), new Point(x, PadTop + plotH));
            if (_cachedXLabels[g].Layout is { } xLbl)
            {
                var tx = Math.Clamp(x - xLbl.Width * 0.5, PadLeft, Math.Max(PadLeft, bounds.Width - xLbl.Width - 4));
                if (tx < nextLabelLeft) continue;
                nextLabelLeft = tx + xLbl.Width + 8;
                xLbl.Draw(context, new Point(tx, PadTop + plotH + 4));
            }
        }

        // Subtle axis frame
        context.DrawLine(AxisBorderPen, new Point(PadLeft, PadTop), new Point(PadLeft, PadTop + plotH));
        context.DrawLine(AxisBorderPen, new Point(PadLeft, PadTop + plotH), new Point(PadLeft + plotW, PadTop + plotH));

        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);
        var hoverInPlot = !_isDragging
            && _hoverX.HasValue
            && _hoverX.Value >= PadLeft
            && _hoverX.Value <= PadLeft + plotW;
        var hoverSampleIdx = -1;
        var hoverTicks = 0L;
        if (hoverInPlot)
        {
            if (XAxisMode == "Samples")
            {
                var hoverDataX = _renderedXStart + ((_hoverX!.Value - PadLeft) / plotW) * xSpan;
                hoverSampleIdx = Math.Clamp((int)Math.Round(hoverDataX), 0, Math.Max(0, _cachedTotalSamples - 1));
            }
            else
            {
                var fraction = Math.Clamp((_hoverX!.Value - PadLeft) / plotW, 0, 1);
                hoverTicks = _renderedTimestampStartTicks + (long)((_renderedTimestampEndTicks - _renderedTimestampStartTicks) * fraction);
                hoverSampleIdx = _buffer.FindNearestSampleByTimestamp(_timeAxisChannelIndex, hoverTicks);
            }
        }

        if (_hoverValues.Length < _cachedChannelCount)
        {
            _hoverValues = new double[_cachedChannelCount];
            _hoverValid = new bool[_cachedChannelCount];
        }

        // Only the polyline uses the old coordinate system. Keep the plot origin fixed,
        // and position markers, axes, labels and hover readouts in the new viewport.
        var sx = plotW / Math.Max(10.0, _cachedBoundsSize.Width - PadLeft - PadRight);
        var sy = plotH / Math.Max(10.0, _cachedBoundsSize.Height - PadTop - PadBottom);
        var resize = new Matrix(sx, 0, 0, sy, PadLeft * (1 - sx), PadTop * (1 - sy));

        // Draw series clipped strictly inside plotRect
        using (context.PushClip(plotRect))
        {
            for (var s = 0; s < _cachedChannelCount; s++)
            {
                _hoverValid[s] = false;
                var series = _seriesPool[s];
                var pen = PalettePens[s % PalettePens.Length];
                var brush = PaletteBrushes[s % PaletteBrushes.Length];

                if (_cachedGeometries[s] is { } geom)
                {
                    if (sx == 1 && sy == 1) context.DrawGeometry(null, pen, geom);
                    else
                    {
                        using (context.PushTransform(resize)) context.DrawGeometry(null, pen, geom);
                    }
                }

                if ((_showPointMarkers || series.Count == 1) && series.Count > 0 && !series.IsDecimated)
                {
                    var r = _pointMarkerRadius;
                    var pxPerSample = IsTimeAxis ? plotW / series.Count : plotW / xSpan;
                    var stride = pxPerSample > 0.01 ? Math.Max(1, (int)Math.Ceiling((r * 2.2) / pxPerSample)) : 1;
                    for (var i = 0; i < series.Count; i += stride)
                    {
                        var px = DataXToScreen(series.XBuffer[i], series.TimestampBuffer[i], plotW, xSpan);
                        var py = DataYToScreen(series.Buffer[i], plotH);
                        context.DrawEllipse(brush, DotOutlinePen, new Point(px, py), r, r);
                    }

                    if (series.Count > 1 && (series.Count - 1) % stride != 0)
                    {
                        var last = series.Count - 1;
                        var px = DataXToScreen(series.XBuffer[last], series.TimestampBuffer[last], plotW, xSpan);
                        var py = DataYToScreen(series.Buffer[last], plotH);
                        context.DrawEllipse(brush, DotOutlinePen, new Point(px, py), r, r);
                    }
                }

                if (hoverSampleIdx >= 0 && series.TotalSampleCount > 0)
                {
                    var hasHoverSample = false;
                    var channelHoverIndex = 0;
                    var sampleVal = 0.0;
                    var channelHoverTicks = 0L;
                    if (IsTimeAxis)
                    {
                        hasHoverSample = _buffer!.TryGetNearestSampleByTimestamp(
                            s,
                            hoverTicks,
                            out channelHoverIndex,
                            out sampleVal,
                            out channelHoverTicks);
                    }
                    else
                    {
                        channelHoverIndex = Math.Min(hoverSampleIdx, series.TotalSampleCount - 1);
                        hasHoverSample = _buffer!.TryGetSample(s, channelHoverIndex, out sampleVal);
                    }

                    if (hasHoverSample)
                    {
                        _hoverValues[s] = sampleVal;
                        _hoverValid[s] = true;
                        if (IsTimeAxis || hoverSampleIdx < series.TotalSampleCount)
                        {
                            var hx = DataXToScreen(channelHoverIndex, channelHoverTicks, plotW, xSpan);
                            var hy = DataYToScreen(sampleVal, plotH);
                            if (hx >= PadLeft - 4 && hx <= PadLeft + plotW + 4 && hy >= PadTop - 4 && hy <= PadTop + plotH + 4)
                            {
                                var hr = Math.Max(3.2, _pointMarkerRadius + 1.0);
                                context.DrawEllipse(brush, HoverRingPen, new Point(hx, hy), hr, hr);
                            }
                        }
                    }
                }
            }

            if (hoverInPlot)
            {
                var cx = _cachedTotalSamples > 1
                    ? XAxisMode == "Samples"
                        ? DataXToScreen(hoverSampleIdx, 0, plotW, xSpan)
                        : _hoverX!.Value
                    : _hoverX!.Value;
                context.DrawLine(CrosshairPen, new Point(cx, PadTop), new Point(cx, PadTop + plotH));
            }
        }

        // Top legend readout
        var legendX = PadLeft;
        if (hoverSampleIdx >= 0)
        {
            var key = (hoverSampleIdx, hoverTicks, _timestampOrigin, XAxisMode);
            if (_hoverBadge.Layout is null || key != _badgeKey)
            {
                _hoverBadge.Update(IsTimeAxis ? FormatTimestampTick(hoverTicks) : $"#{hoverSampleIdx:N0}", 10.5);
                _badgeKey = key;
            }
            var idxFt = _hoverBadge.Layout!;
            var badgeRect = new Rect(legendX - 2, 2, idxFt.Width + 8, idxFt.Height + 3);
            context.FillRectangle(HoverBadgeBg, badgeRect, 3f);
            idxFt.Draw(context, new Point(legendX + 2, 3.5));
            legendX += idxFt.Width + 14;
        }

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            var brush = PaletteBrushes[s % PaletteBrushes.Length];
            var displayVal = _hoverValid[s] ? _hoverValues[s] : series.LatestValue;

            var overflow = FixedRange is not { } limits ? string.Empty
                : displayVal > limits.Maximum ? " ↑" : displayVal < limits.Minimum ? " ↓" : string.Empty;
            var tag = GetLegend(s, series.Name, displayVal, overflow, brush);
            if (legendX + tag.Width < bounds.Width - 8)
            {
                tag.Draw(context, new Point(legendX, 4));
                legendX += tag.Width + 14;
            }
        }

        EmitViewportState();
    }

    private TextLayout GetLegend(int channel, string name, double value, string overflow, IBrush brush)
    {
        ref var entry = ref _legends[channel];
        Span<char> chars = stackalloc char[48];
        var formatted = value.TryFormat(chars, out var count, "G5", CultureInfo.CurrentCulture)
            ? chars[..count] : value.ToString("G5", CultureInfo.CurrentCulture).AsSpan();
        if (entry.Layout is not null && entry.Name == name && entry.Overflow == overflow &&
            formatted.SequenceEqual(entry.Value)) return entry.Layout;

        entry.Layout?.Dispose();
        entry.Name = name;
        entry.Value = formatted.ToString();
        entry.Overflow = overflow;
        entry.Layout = new TextLayout($"{name}: {entry.Value}{overflow}", MonoTypeface, 10.5, brush);
        LegendBuilds++;
        return entry.Layout;
    }

    private void DrawEmptyHint(DrawingContext context, Rect bounds)
    {
        var hintText = GetEmptyHintText();
        context.DrawText(hintText, new Point(14, (bounds.Height - hintText.Height) * 0.5));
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

    private void RebuildGeometryCache(long version, Size size, double plotW, double plotH)
    {
        GeometryBuilds++;
        _cachedGeometryVersion = version;
        _cachedBoundsSize = size;
        _viewportDirty = false;

        var axis = _buffer!.GetAxisRange(MaxPoints, IsTimeAxis);
        var totalSamples = axis.Count;
        _cachedTotalSamples = totalSamples;
        if (totalSamples == 0)
        {
            _cachedChannelCount = 0;
            return;
        }

        var maxX = (double)axis.End;
        double reqStart;
        double reqEnd;
        if (_autoFitX || maxX == 0)
        {
            reqStart = GetAutoFitStart(axis);
            reqEnd = maxX;
        }
        else if (_autoFollowX)
        {
            var span = Math.Clamp(_viewXEnd - _viewXStart, 1.0, Math.Max(1.0, maxX));
            reqEnd = maxX;
            reqStart = Math.Max(0.0, maxX - span);
            _viewXStart = reqStart;
            _viewXEnd = reqEnd;
        }
        else
        {
            reqStart = _viewXStart;
            reqEnd = _viewXEnd;
            if (reqEnd - reqStart >= maxX)
            {
                reqStart = _showAllHistory ? 0.0 : axis.WindowStart;
                reqEnd = maxX;
            }
            else
            {
                ClampXRange(ref reqStart, ref reqEnd, maxX);
                _viewXStart = reqStart;
                _viewXEnd = reqEnd;
            }
        }

        var bucketBudget = Math.Clamp((int)Math.Ceiling(plotW), 64, 2400);
        _cachedChannelCount = _buffer.SnapshotViewport(
            _seriesPool,
            reqStart,
            reqEnd,
            bucketBudget,
            out var latestTotal,
            out var minVal,
            out var maxVal,
            IsTimeAxis ? axis.Origin : null);
        _cachedTotalSamples = latestTotal;

        if (_cachedChannelCount == 0 || latestTotal == 0)
        {
            return;
        }

        _renderedXStart = reqStart;
        _renderedXEnd = Math.Max(reqStart + 1, reqEnd);
        _timeAxisChannelIndex = axis.PrimaryChannel;
        _timestampOrigin = axis.Origin;
        _renderedTimestampStartTicks = axis.Origin + (long)Math.Round(reqStart);
        _renderedTimestampEndTicks = axis.Origin + (long)Math.Round(reqEnd);

        double yMin;
        double yMax;
        if (FixedRange is { IsValid: true } rangeLimit)
        {
            yMin = rangeLimit.Minimum;
            yMax = rangeLimit.Maximum;
        }
        else if (_autoFitY)
        {
            var range = maxVal - minVal;
            yMin = minVal - range * 0.08;
            yMax = maxVal + range * 0.08;
        }
        else
        {
            yMin = _viewYMin;
            yMax = _viewYMax;
        }

        var ySpan = Math.Max(1e-9, yMax - yMin);
        _renderedYMin = yMin;
        _renderedYSpan = ySpan;

        for (var g = 0; g <= 4; g++)
        {
            var val = yMax - (g / 4.0) * ySpan;
            _cachedYLabels[g].Update(val.ToString("G5", CultureInfo.InvariantCulture), 10);
        }

        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);
        for (var g = 0; g <= 5; g++)
        {
            var sampleVal = latestTotal > 1
                ? _renderedXStart + (g / 5.0) * xSpan
                : 0.0;
            _cachedXLabels[g].Update(
                XAxisMode == "Samples"
                    ? FormatSampleTick(sampleVal)
                    : FormatTimestampTick(_renderedTimestampStartTicks + (long)((_renderedTimestampEndTicks - _renderedTimestampStartTicks) * (g / 5.0))),
                9.5);
        }

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            if (series.Count < 2)
            {
                _cachedGeometries[s] = null;
                continue;
            }

            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                var x0 = DataXToScreen(series.XBuffer[0], series.TimestampBuffer[0], plotW, xSpan);
                var y0 = DataYToScreen(series.Buffer[0], plotH);
                ctx.BeginFigure(new Point(x0, y0), false);
                for (var i = 1; i < series.Count; i++)
                {
                    var x = DataXToScreen(series.XBuffer[i], series.TimestampBuffer[i], plotW, xSpan);
                    var y = DataYToScreen(series.Buffer[i], plotH);
                    ctx.LineTo(new Point(x, y));
                }

                ctx.EndFigure(false);
            }

            _cachedGeometries[s] = geom;
        }
    }

    private double DataXToScreen(double dataX, long timestampTicks, double plotW, double xSpan)
    {
        if (IsTimeAxis ? _renderedTimestampEndTicks == _renderedTimestampStartTicks : _cachedTotalSamples <= 1) return PadLeft + plotW * 0.5;
        var fraction = XAxisMode == "Samples"
            ? (dataX - _renderedXStart) / xSpan
            : (timestampTicks - _renderedTimestampStartTicks) / Math.Max(1.0, _renderedTimestampEndTicks - _renderedTimestampStartTicks);
        return PadLeft + fraction * plotW;
    }

    private double DataYToScreen(double dataY, double plotH)
    {
        var normalized = (dataY - _renderedYMin) / _renderedYSpan;
        if (double.IsNaN(normalized)) normalized = dataY < 0 ? -1 : 2;
        return PadTop + (1.0 - Math.Clamp(normalized, -1024, 1024)) * plotH;
    }

    private static void ClampXRange(ref double start, ref double end, double maxX)
    {
        var span = Math.Max(1e-6, end - start);
        if (span >= maxX)
        {
            start = 0.0;
            end = maxX;
            return;
        }

        if (start < 0.0)
        {
            start = 0.0;
            end = span;
        }
        else if (end > maxX)
        {
            end = maxX;
            start = Math.Max(0.0, maxX - span);
        }
    }

    private static string FormatSampleTick(double sampleIdx)
    {
        var rounded = Math.Max(0, (long)Math.Round(sampleIdx));
        if (rounded >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"#{rounded / 1_000_000.0:0.#}M");
        }

        if (rounded >= 10_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"#{rounded / 1_000.0:0.#}k");
        }

        return string.Create(CultureInfo.InvariantCulture, $"#{rounded}");
    }

    internal string FormatTimestampTick(long utcTicks)
    {
        var timestamp = new DateTimeOffset(utcTicks, TimeSpan.Zero);
        if (XAxisMode == "RelativeTime")
        {
            var elapsed = TimeSpan.FromTicks(Math.Max(0, utcTicks - _timestampOrigin));
            return elapsed.TotalMinutes >= 1
                ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}"
                : $"{elapsed.TotalSeconds:0.######}s";
        }

        return timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    private void EmitViewportState()
    {
        var visStart = _cachedTotalSamples > 0 ? Math.Clamp((int)Math.Floor(_renderedXStart), 0, _cachedTotalSamples - 1) : 0;
        var visEnd = _cachedTotalSamples > 0 ? Math.Clamp((int)Math.Ceiling(_renderedXEnd), 0, _cachedTotalSamples - 1) : 0;
        if (IsTimeAxis && _buffer != null && _cachedTotalSamples > 0)
        {
            visStart = _buffer.FindNearestSampleByTimestamp(_timeAxisChannelIndex, _renderedTimestampStartTicks);
            visEnd = _buffer.FindNearestSampleByTimestamp(_timeAxisChannelIndex, _renderedTimestampEndTicks);
        }
        var state = new PlotViewportState(
            _cachedTotalSamples,
            _cachedChannelCount,
            visStart,
            visEnd,
            _autoFitX,
            _autoFollowX,
            IsAutoFitY);

        _pendingViewport = state == _lastEmittedViewport ? null : state;
        if (_viewportPosted || _pendingViewport is null)
        {
            return;
        }

        _viewportPosted = true;
        Dispatcher.UIThread.Post(PublishViewport);
    }

    private void PublishViewport()
    {
        _viewportPosted = false;
        if (_pendingViewport is not { } state) return;
        _pendingViewport = null;
        _lastEmittedViewport = state;
        ViewportChanged?.Invoke(this, state);
    }
}
