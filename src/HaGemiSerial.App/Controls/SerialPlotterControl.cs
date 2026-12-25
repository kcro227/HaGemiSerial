using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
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

public readonly record struct PlotCursorChannelDelta(
    int ChannelIndex,
    string Name,
    bool HasA,
    double ValueA,
    bool HasB,
    double ValueB);

public sealed record PlotCursorReadout(
    int SampleIndexA,
    int SampleIndexB,
    string PositionLabelA,
    string PositionLabelB,
    double? DeltaSeconds,
    IReadOnlyList<PlotCursorChannelDelta> Channels)
{
    public int DeltaSamples => SampleIndexB - SampleIndexA;
    public double? FrequencyHz => DeltaSeconds is { } dt && Math.Abs(dt) > 1e-9 ? 1.0 / Math.Abs(dt) : null;
}

/// <summary>
/// Native Skia GPU real-time multi-channel serial waveform plotter with retain-all dynamic history,
/// Min-Max envelope decimation for smooth 120fps rendering at any sample count, interactive mouse-wheel
/// zoom (X / Y / 2D anchored at cursor), click-drag panning, double-click reset, clickable channel legend,
/// A/B dual measurement cursors, light/dark theme adaptation, and exact hover crosshair readout.
/// </summary>
public sealed class SerialPlotterControl : Control
{
    private static readonly Color[] DarkPaletteColors =
    [
        Color.Parse("#4EC9B0"),
        Color.Parse("#569CD6"),
        Color.Parse("#F14C4C"),
        Color.Parse("#E2B93B"),
        Color.Parse("#C586C0"),
        Color.Parse("#FF8C42"),
        Color.Parse("#89D185"),
        Color.Parse("#75BEFF"),
    ];

    private static readonly Color[] LightPaletteColors =
    [
        Color.Parse("#0D8A72"),
        Color.Parse("#1D6FD8"),
        Color.Parse("#D63333"),
        Color.Parse("#B58300"),
        Color.Parse("#8E44AD"),
        Color.Parse("#D95F02"),
        Color.Parse("#2E8540"),
        Color.Parse("#0077B6"),
    ];

    private static readonly IImmutableBrush[] DarkPaletteBrushes = [.. DarkPaletteColors.Select(c => new SolidColorBrush(c).ToImmutable())];
    private static readonly IImmutableBrush[] LightPaletteBrushes = [.. LightPaletteColors.Select(c => new SolidColorBrush(c).ToImmutable())];

    private static readonly IBrush[] DarkAreaFillBrushes = [.. DarkPaletteColors.Select(c => CreateAreaGradient(c, 42, 12))];
    private static readonly IBrush[] LightAreaFillBrushes = [.. LightPaletteColors.Select(c => CreateAreaGradient(c, 34, 9))];
    private static readonly IBrush[] DarkAreaFillSubtleBrushes = [.. DarkPaletteColors.Select(c => CreateAreaGradient(c, 22, 5))];
    private static readonly IBrush[] LightAreaFillSubtleBrushes = [.. LightPaletteColors.Select(c => CreateAreaGradient(c, 18, 4))];
    private static readonly IBrush[] DarkEndpointHaloBrushes = [.. DarkPaletteColors.Select(c => new SolidColorBrush(Color.FromArgb(62, c.R, c.G, c.B)).ToImmutable())];
    private static readonly IBrush[] LightEndpointHaloBrushes = [.. LightPaletteColors.Select(c => new SolidColorBrush(Color.FromArgb(52, c.R, c.G, c.B)).ToImmutable())];

    private static IBrush CreateAreaGradient(Color c, byte topAlpha, byte midAlpha) =>
        new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(topAlpha, c.R, c.G, c.B), 0.0),
                new GradientStop(Color.FromArgb(midAlpha, c.R, c.G, c.B), 0.65),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0),
            ],
        }.ToImmutable();

    private static readonly IPen[] DarkPalettePens = [.. DarkPaletteBrushes.Select(b => (IPen)new ImmutablePen(b, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round))];
    private static readonly IPen[] LightPalettePens = [.. LightPaletteBrushes.Select(b => (IPen)new ImmutablePen(b, 1.85, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round))];
    private static readonly IPen[] DarkDensePalettePens = [.. DarkPaletteBrushes.Select(b => (IPen)new ImmutablePen(b, 1.8, lineCap: PenLineCap.Flat, lineJoin: PenLineJoin.Bevel))];
    private static readonly IPen[] LightDensePalettePens = [.. LightPaletteBrushes.Select(b => (IPen)new ImmutablePen(b, 1.85, lineCap: PenLineCap.Flat, lineJoin: PenLineJoin.Bevel))];

    private static readonly IBrush DarkPlotSurfaceBg = new SolidColorBrush(Color.FromArgb(72, 9, 12, 17)).ToImmutable();
    private static readonly IBrush LightPlotSurfaceBg = new SolidColorBrush(Color.FromArgb(145, 248, 250, 252)).ToImmutable();
    private static readonly IPen DarkDotOutlinePen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(210, 18, 20, 25)).ToImmutable(), 1.1);
    private static readonly IPen LightDotOutlinePen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)).ToImmutable(), 1.1);
    private static readonly IPen DarkHoverRingPen = new ImmutablePen(Brushes.White, 1.5);
    private static readonly IPen LightHoverRingPen = new ImmutablePen(new SolidColorBrush(Color.Parse("#1F2937")).ToImmutable(), 1.5);
    private static readonly IPen DarkGridPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(34, 152, 166, 188)).ToImmutable(), 1.0, new ImmutableDashStyle([2, 4], 0));
    private static readonly IPen LightGridPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(46, 100, 116, 139)).ToImmutable(), 1.0, new ImmutableDashStyle([2, 4], 0));
    private static readonly IPen DarkZeroAxisPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(95, 170, 186, 208)).ToImmutable(), 1.0);
    private static readonly IPen LightZeroAxisPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(115, 71, 85, 105)).ToImmutable(), 1.0);
    private static readonly IPen DarkAxisBorderPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(72, 155, 168, 188)).ToImmutable(), 1.0);
    private static readonly IPen LightAxisBorderPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(96, 71, 85, 105)).ToImmutable(), 1.0);
    private static readonly IPen DarkCrosshairPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(140, 204, 218, 236)).ToImmutable(), 1.0, new ImmutableDashStyle([3, 3], 0));
    private static readonly IPen LightCrosshairPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(150, 51, 65, 85)).ToImmutable(), 1.0, new ImmutableDashStyle([3, 3], 0));
    private static readonly IPen DarkCrosshairHPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(82, 185, 200, 222)).ToImmutable(), 1.0, new ImmutableDashStyle([2, 4], 0));
    private static readonly IPen LightCrosshairHPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(90, 71, 85, 105)).ToImmutable(), 1.0, new ImmutableDashStyle([2, 4], 0));
    private static readonly IBrush DarkLabelBrush = new SolidColorBrush(Color.Parse("#94A0B4")).ToImmutable();
    private static readonly IBrush LightLabelBrush = new SolidColorBrush(Color.Parse("#4B5563")).ToImmutable();
    private static readonly IBrush DarkHoverBadgeBg = new SolidColorBrush(Color.FromArgb(232, 26, 31, 40)).ToImmutable();
    private static readonly IBrush LightHoverBadgeBg = new SolidColorBrush(Color.FromArgb(242, 241, 245, 249)).ToImmutable();
    private static readonly IPen DarkHoverBadgeBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(110, 125, 140, 165)).ToImmutable(), 1.0);
    private static readonly IPen LightHoverBadgeBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(110, 100, 116, 139)).ToImmutable(), 1.0);
    private static readonly IBrush DarkHoverBadgeText = new SolidColorBrush(Color.Parse("#E2E8F0")).ToImmutable();
    private static readonly IBrush LightHoverBadgeText = new SolidColorBrush(Color.Parse("#0F172A")).ToImmutable();
    private static readonly IImmutableBrush DarkLegendHiddenBrush = new SolidColorBrush(Color.FromArgb(115, 154, 162, 177)).ToImmutable();
    private static readonly IImmutableBrush LightLegendHiddenBrush = new SolidColorBrush(Color.FromArgb(125, 75, 85, 99)).ToImmutable();
    private static readonly IPen DarkLegendStrikePen = new ImmutablePen(DarkLegendHiddenBrush, 1.0);
    private static readonly IPen LightLegendStrikePen = new ImmutablePen(LightLegendHiddenBrush, 1.0);
    private static readonly IPen DarkLegendHiddenDotPen = new ImmutablePen(DarkLegendHiddenBrush, 1.1);
    private static readonly IPen LightLegendHiddenDotPen = new ImmutablePen(LightLegendHiddenBrush, 1.1);
    private static readonly IBrush DarkLegendPillBg = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)).ToImmutable();
    private static readonly IBrush LightLegendPillBg = new SolidColorBrush(Color.FromArgb(14, 15, 23, 42)).ToImmutable();
    private static readonly IPen DarkLegendPillBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)).ToImmutable(), 1.0);
    private static readonly IPen LightLegendPillBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(34, 15, 23, 42)).ToImmutable(), 1.0);
    private static readonly IBrush DarkLegendHoverBg = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)).ToImmutable();
    private static readonly IBrush LightLegendHoverBg = new SolidColorBrush(Color.FromArgb(30, 15, 23, 42)).ToImmutable();
    private static readonly IPen DarkLegendHoverBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(105, 255, 255, 255)).ToImmutable(), 1.0);
    private static readonly IPen LightLegendHoverBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(85, 15, 23, 42)).ToImmutable(), 1.0);
    private static readonly IBrush DarkTooltipShadowBg = new SolidColorBrush(Color.FromArgb(95, 0, 0, 0)).ToImmutable();
    private static readonly IBrush LightTooltipShadowBg = new SolidColorBrush(Color.FromArgb(34, 15, 23, 42)).ToImmutable();
    private static readonly IBrush DarkTooltipBg = new SolidColorBrush(Color.FromArgb(238, 19, 23, 30)).ToImmutable();
    private static readonly IBrush LightTooltipBg = new SolidColorBrush(Color.FromArgb(246, 255, 255, 255)).ToImmutable();
    private static readonly IPen DarkTooltipBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(135, 108, 122, 146)).ToImmutable(), 1.0);
    private static readonly IPen LightTooltipBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(135, 100, 116, 139)).ToImmutable(), 1.0);
    private static readonly IPen DarkTooltipSepPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(52, 155, 168, 188)).ToImmutable(), 1.0);
    private static readonly IPen LightTooltipSepPen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(52, 100, 116, 139)).ToImmutable(), 1.0);
    private static readonly IBrush DarkRightTagBg = new SolidColorBrush(Color.FromArgb(228, 17, 21, 28)).ToImmutable();
    private static readonly IBrush LightRightTagBg = new SolidColorBrush(Color.FromArgb(242, 255, 255, 255)).ToImmutable();
    private static readonly IPen[] DarkTagBorderPens = [.. DarkPaletteColors.Select(c => (IPen)new ImmutablePen(new SolidColorBrush(Color.FromArgb(175, c.R, c.G, c.B)).ToImmutable(), 1.0))];
    private static readonly IPen[] LightTagBorderPens = [.. LightPaletteColors.Select(c => (IPen)new ImmutablePen(new SolidColorBrush(Color.FromArgb(185, c.R, c.G, c.B)).ToImmutable(), 1.0))];
    private static readonly IBrush DarkScrubberTrackBg = new SolidColorBrush(Color.FromArgb(46, 148, 163, 184)).ToImmutable();
    private static readonly IBrush LightScrubberTrackBg = new SolidColorBrush(Color.FromArgb(34, 15, 23, 42)).ToImmutable();
    private static readonly IBrush DarkScrubberThumbBg = new SolidColorBrush(Color.FromArgb(135, 96, 165, 250)).ToImmutable();
    private static readonly IBrush LightScrubberThumbBg = new SolidColorBrush(Color.FromArgb(150, 37, 99, 235)).ToImmutable();
    private static readonly IBrush DarkScrubberThumbHoverBg = new SolidColorBrush(Color.FromArgb(190, 96, 165, 250)).ToImmutable();
    private static readonly IBrush LightScrubberThumbHoverBg = new SolidColorBrush(Color.FromArgb(205, 37, 99, 235)).ToImmutable();
    private static readonly IPen DarkScrubberTrackBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(42, 148, 163, 184)).ToImmutable(), 1.0);
    private static readonly IPen LightScrubberTrackBorder = new ImmutablePen(new SolidColorBrush(Color.FromArgb(46, 100, 116, 139)).ToImmutable(), 1.0);
    private static readonly IPen DarkLaneFramePen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(48, 152, 166, 188)).ToImmutable(), 1.0);
    private static readonly IPen LightLaneFramePen = new ImmutablePen(new SolidColorBrush(Color.FromArgb(65, 100, 116, 139)).ToImmutable(), 1.0);

    private static readonly IImmutableBrush DarkCursorABrush = new SolidColorBrush(Color.Parse("#F0B429")).ToImmutable();
    private static readonly IImmutableBrush LightCursorABrush = new SolidColorBrush(Color.Parse("#C97A00")).ToImmutable();
    private static readonly IImmutableBrush DarkCursorBBrush = new SolidColorBrush(Color.Parse("#38BDF8")).ToImmutable();
    private static readonly IImmutableBrush LightCursorBBrush = new SolidColorBrush(Color.Parse("#0284C7")).ToImmutable();
    private static readonly IPen DarkCursorAPen = new ImmutablePen(DarkCursorABrush, 1.3, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen LightCursorAPen = new ImmutablePen(LightCursorABrush, 1.4, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen DarkCursorBPen = new ImmutablePen(DarkCursorBBrush, 1.3, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen LightCursorBPen = new ImmutablePen(LightCursorBBrush, 1.4, new ImmutableDashStyle([4, 3], 0));
    private static readonly IBrush DarkCursorBandBrush = new SolidColorBrush(Color.FromArgb(24, 56, 189, 248)).ToImmutable();
    private static readonly IBrush LightCursorBandBrush = new SolidColorBrush(Color.FromArgb(26, 2, 132, 199)).ToImmutable();
    private static readonly IBrush CursorPillTextDark = new SolidColorBrush(Color.Parse("#111827")).ToImmutable();
    private static readonly IBrush CursorPillTextLight = Brushes.White;

    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface MonoBoldTypeface = new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyle.Normal, FontWeight.SemiBold);

    private static Cursor? _cursorPlot;
    private static Cursor? _cursorGrab;
    private static Cursor? _cursorYAxis;
    private static Cursor? _cursorMeasure;
    private static Cursor CursorPlot => _cursorPlot ??= new(StandardCursorType.Cross);
    private static Cursor CursorGrab => _cursorGrab ??= new(StandardCursorType.Hand);
    private static Cursor CursorYAxis => _cursorYAxis ??= new(StandardCursorType.SizeNorthSouth);
    private static Cursor CursorMeasure => _cursorMeasure ??= new(StandardCursorType.SizeWestEast);

    public static IBrush GetChannelBrush(int channelIndex, bool isDarkTheme)
    {
        var palette = isDarkTheme ? DarkPaletteBrushes : LightPaletteBrushes;
        return palette[Math.Abs(channelIndex) % palette.Length];
    }

    private const double PadLeft = 58.0;
    private const double PadRight = 12.0;
    private const double PadTop = 26.0;
    private const double PadBottomCompact = 22.0;
    private const double PadBottomWithScrubber = 38.0;
    private const double StackedLaneGap = 6.0;

    private static double GetPadBottom(double height) => height >= 150.0 ? PadBottomWithScrubber : PadBottomCompact;

    /// <summary>
    /// Current bottom margin reserved for the X-axis tick labels and optional timeline scrubber.
    /// </summary>
    internal double BottomReservedHeight => GetPadBottom(Bounds.Height);

    public static readonly StyledProperty<int> MaxPointsProperty =
        AvaloniaProperty.Register<SerialPlotterControl, int>(nameof(MaxPoints), 600);

    public static readonly StyledProperty<bool> ShowPointMarkersProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowPointMarkers));

    public static readonly StyledProperty<double> PointMarkerRadiusProperty =
        AvaloniaProperty.Register<SerialPlotterControl, double>(nameof(PointMarkerRadius), 2.5);

    public static readonly StyledProperty<bool> ShowAreaFillProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowAreaFill), true);

    public static readonly StyledProperty<bool> IsStepLineProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(IsStepLine));

    public static readonly StyledProperty<bool> IsStackedLayoutProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(IsStackedLayout));

    public static readonly StyledProperty<bool> ShowRightEdgeValuesProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowRightEdgeValues), true);

    public static readonly StyledProperty<string> EmptyHintProperty =
        AvaloniaProperty.Register<SerialPlotterControl, string>(nameof(EmptyHint), string.Empty);
    public static readonly StyledProperty<string> XAxisModeProperty =
        AvaloniaProperty.Register<SerialPlotterControl, string>(nameof(XAxisMode), "Samples");
    public static readonly StyledProperty<uint> HiddenChannelMaskProperty =
        AvaloniaProperty.Register<SerialPlotterControl, uint>(nameof(HiddenChannelMask));
    public static readonly StyledProperty<bool> ShowCursorsProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(ShowCursors));
    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<SerialPlotterControl, bool>(nameof(IsDarkTheme), true);
    public static readonly StyledProperty<double> TopLeftLegendInsetProperty =
        AvaloniaProperty.Register<SerialPlotterControl, double>(nameof(TopLeftLegendInset));
    public static readonly StyledProperty<double> TopRightLegendInsetProperty =
        AvaloniaProperty.Register<SerialPlotterControl, double>(nameof(TopRightLegendInset));

    private const int MaxAxisTicks = 12;

    private PlotDataBuffer? _buffer;
    private readonly List<ReusablePlotSeries> _seriesPool = [];
    private readonly StreamGeometry?[] _cachedGeometries = new StreamGeometry?[PlotDataBuffer.MaxChannels];
    private readonly StreamGeometry?[] _cachedFillGeometries = new StreamGeometry?[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _cachedYLabels = new PlotLabel[MaxAxisTicks];
    private readonly double[] _yTickValues = new double[MaxAxisTicks];
    private int _yTickCount;
    private readonly PlotLabel[] _cachedXLabels = new PlotLabel[MaxAxisTicks];
    private readonly double[] _xTickValues = new double[MaxAxisTicks];
    private readonly long[] _xTickTicks = new long[MaxAxisTicks];
    private int _xTickCount;
    private readonly LegendEntry[] _legends = new LegendEntry[PlotDataBuffer.MaxChannels];
    private readonly Rect[] _legendHitRects = new Rect[PlotDataBuffer.MaxChannels];
    private int _hoveredLegendIndex = -1;
    private PlotLabel _legendOverflowLabel;
    private PlotLabel _hoverYAxisLabel;
    private PlotLabel _hoverTooltipHeader;
    private readonly PlotLabel[] _hoverTooltipNames = new PlotLabel[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _hoverTooltipValues = new PlotLabel[PlotDataBuffer.MaxChannels];
    private PlotLabel _emptyHintLayout;
    private double _emptyHintLayoutWidth;
    private readonly PlotLabel[] _rightEdgeLabels = new PlotLabel[PlotDataBuffer.MaxChannels];
    private readonly int[] _visibleChannels = new int[PlotDataBuffer.MaxChannels];
    private readonly int[] _channelToLane = new int[PlotDataBuffer.MaxChannels];
    private int _visibleLaneCount;
    private readonly double[] _laneYMin = new double[PlotDataBuffer.MaxChannels];
    private readonly double[] _laneYSpan = new double[PlotDataBuffer.MaxChannels];
    private readonly Rect[] _laneRects = new Rect[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _laneHeaderLabels = new PlotLabel[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _laneTopLabels = new PlotLabel[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _laneMidLabels = new PlotLabel[PlotDataBuffer.MaxChannels];
    private readonly PlotLabel[] _laneBotLabels = new PlotLabel[PlotDataBuffer.MaxChannels];
    private double _cachedAxisMaxX;
    private Rect _scrubberTrackRect;
    private Rect _scrubberThumbRect;
    private bool _isDraggingScrubber;
    private bool _isScrubberHovered;
    private double _scrubberDragOffsetFrac;
    private struct LegendEntry
    {
        public string? Name, Value, Overflow;
        public double RawValue;
        public bool Hidden, Dark, WasHover;
        public TextLayout? Layout;
    }
    private struct PlotLabel
    {
        private string? _text;
        private IBrush? _brush;
        private Typeface _typeface;
        private double _maxWidth;
        private TextAlignment _alignment;
        public IBrush? Brush => _brush;
        public TextLayout? Layout { get; private set; }

        public TextLayout Update(
            string text,
            double size,
            IBrush brush,
            Typeface? typeface = null,
            double maxWidth = double.PositiveInfinity,
            TextAlignment alignment = TextAlignment.Left)
        {
            var resolvedFace = typeface ?? MonoTypeface;
            if (Layout is not null
                && _text == text
                && ReferenceEquals(_brush, brush)
                && _typeface == resolvedFace
                && Math.Abs(_maxWidth - maxWidth) < 0.5
                && _alignment == alignment)
            {
                return Layout;
            }

            Layout?.Dispose();
            _text = text;
            _brush = brush;
            _typeface = resolvedFace;
            _maxWidth = maxWidth;
            _alignment = alignment;
            return Layout = new TextLayout(text, resolvedFace, size, brush, alignment, TextWrapping.Wrap, maxWidth: maxWidth);
        }
    }
    private PlotLabel _hoverBadge;
    private (int Sample, long Ticks, long Origin, string Mode, bool Dark) _badgeKey;
    private PlotLabel _cursorALabel;
    private PlotLabel _cursorBLabel;
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _liveTextCatchupTimer = new() { Interval = TimeSpan.FromMilliseconds(110) };
    private static readonly long LiveTextMinIntervalTicks = Stopwatch.Frequency / 10; // ~100 ms (10 Hz)
    private long _lastLiveTextRebuildTicks;
    private bool _forceLiveTextCatchup;
    private readonly double[] _rightEdgeLastValues = new double[PlotDataBuffer.MaxChannels];
    private readonly bool[] _rightEdgeHasValue = new bool[PlotDataBuffer.MaxChannels];
    private Size? _pendingSize;
    private readonly Action<TimeSpan> _hoverFrame;
    private bool _hoverPending;
    internal int GeometryBuilds { get; private set; }
    internal int LegendBuilds { get; private set; }
    private int _cachedChannelCount;
    private int _cachedTotalSamples;
    private long _lastVersion = -1;
    private long _cachedGeometryVersion = -1;
    private uint _cachedHiddenMask;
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

    // A/B measurement cursor state (data X coordinates: sample index or elapsed ticks from _timestampOrigin)
    private bool _cursorsInitialized;
    private double _cursorAX;
    private double _cursorBX;
    private int _draggingCursor; // 0 = none, 1 = A, 2 = B
    private Rect _cursorAHandleRect;
    private Rect _cursorBHandleRect;
    private PlotCursorReadout? _lastEmittedCursor;
    private PlotCursorReadout? _pendingCursor;
    private bool _cursorPosted;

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

    public uint HiddenChannelMask
    {
        get => GetValue(HiddenChannelMaskProperty);
        set => SetValue(HiddenChannelMaskProperty, value);
    }

    public bool ShowCursors
    {
        get => GetValue(ShowCursorsProperty);
        set => SetValue(ShowCursorsProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    /// <summary>
    /// Left-edge horizontal clearance reserved inside the top legend strip (e.g. for a top-left floating tab pill).
    /// </summary>
    public double TopLeftLegendInset
    {
        get => GetValue(TopLeftLegendInsetProperty);
        set => SetValue(TopLeftLegendInsetProperty, value);
    }

    /// <summary>
    /// Right-edge horizontal clearance reserved inside the top legend strip (e.g. for a top-right/center floating tab pill).
    /// </summary>
    public double TopRightLegendInset
    {
        get => GetValue(TopRightLegendInsetProperty);
        set => SetValue(TopRightLegendInsetProperty, value);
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
        _liveTextCatchupTimer.Tick += (_, _) =>
        {
            _liveTextCatchupTimer.Stop();
            _forceLiveTextCatchup = true;
            if (_buffer is not null) InvalidateVisual();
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
        _liveTextCatchupTimer.Stop();
        _lastLiveTextRebuildTicks = 0;
        _forceLiveTextCatchup = false;
        Array.Clear(_rightEdgeHasValue);
        _hoverPending = false;
        _hoverBadge.Layout?.Dispose();
        _hoverBadge = default;
        _hoverYAxisLabel.Layout?.Dispose();
        _hoverYAxisLabel = default;
        _hoverTooltipHeader.Layout?.Dispose();
        _hoverTooltipHeader = default;
        _legendOverflowLabel.Layout?.Dispose();
        _legendOverflowLabel = default;
        _emptyHintLayout.Layout?.Dispose();
        _emptyHintLayout = default;
        _emptyHintLayoutWidth = 0;
        _cursorALabel.Layout?.Dispose();
        _cursorALabel = default;
        _cursorBLabel.Layout?.Dispose();
        _cursorBLabel = default;
        foreach (var entry in _legends) entry.Layout?.Dispose();
        foreach (var label in _cachedXLabels) label.Layout?.Dispose();
        foreach (var label in _cachedYLabels) label.Layout?.Dispose();
        foreach (var label in _hoverTooltipNames) label.Layout?.Dispose();
        foreach (var label in _hoverTooltipValues) label.Layout?.Dispose();
        foreach (var label in _rightEdgeLabels) label.Layout?.Dispose();
        foreach (var label in _laneHeaderLabels) label.Layout?.Dispose();
        foreach (var label in _laneTopLabels) label.Layout?.Dispose();
        foreach (var label in _laneMidLabels) label.Layout?.Dispose();
        foreach (var label in _laneBotLabels) label.Layout?.Dispose();
        Array.Clear(_legends);
        Array.Clear(_legendHitRects);
        Array.Clear(_cachedXLabels);
        Array.Clear(_cachedYLabels);
        Array.Clear(_hoverTooltipNames);
        Array.Clear(_hoverTooltipValues);
        Array.Clear(_rightEdgeLabels);
        Array.Clear(_laneHeaderLabels);
        Array.Clear(_laneTopLabels);
        Array.Clear(_laneMidLabels);
        Array.Clear(_laneBotLabels);
        Array.Clear(_cachedGeometries);
        Array.Clear(_cachedFillGeometries);
        _yTickCount = 0;
        _xTickCount = 0;
        _visibleLaneCount = 0;
        _viewportDirty = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleasePlotCache();
        _hoverX = _hoverY = null;
        _hoveredLegendIndex = -1;
        _draggingCursor = 0;
        base.OnDetachedFromVisualTree(e);
    }

    public event EventHandler<PlotViewportState>? ViewportChanged;
    public event EventHandler<(int ChannelIndex, bool Solo)>? ChannelLegendClicked;
    public event EventHandler<PlotCursorReadout?>? CursorReadoutChanged;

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

    public bool ShowAreaFill
    {
        get => GetValue(ShowAreaFillProperty);
        set => SetValue(ShowAreaFillProperty, value);
    }

    public bool IsStepLine
    {
        get => GetValue(IsStepLineProperty);
        set => SetValue(IsStepLineProperty, value);
    }

    public bool IsStackedLayout
    {
        get => GetValue(IsStackedLayoutProperty);
        set => SetValue(IsStackedLayoutProperty, value);
    }

    public bool ShowRightEdgeValues
    {
        get => GetValue(ShowRightEdgeValuesProperty);
        set => SetValue(ShowRightEdgeValuesProperty, value);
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
            if (change.Property == XAxisModeProperty)
            {
                _cursorsInitialized = false;
            }
            _viewportDirty = true;
            InvalidateVisual();
        }
        else if (change.Property == HiddenChannelMaskProperty
            || change.Property == ShowAreaFillProperty
            || change.Property == IsStepLineProperty
            || change.Property == IsStackedLayoutProperty)
        {
            if (change.Property == HiddenChannelMaskProperty) _lastLiveTextRebuildTicks = 0;
            _viewportDirty = true;
            InvalidateVisual();
        }
        else if (change.Property == ShowRightEdgeValuesProperty
            || change.Property == TopLeftLegendInsetProperty
            || change.Property == TopRightLegendInsetProperty)
        {
            if (change.Property == ShowRightEdgeValuesProperty) _lastLiveTextRebuildTicks = 0;
            InvalidateVisual();
        }
        else if (change.Property == ShowCursorsProperty)
        {
            _draggingCursor = 0;
            if (ShowCursors)
            {
                _cursorsInitialized = false;
            }
            else
            {
                EmitCursorReadout(null);
            }
            InvalidateVisual();
        }
        else if (change.Property == IsDarkThemeProperty)
        {
            ReleasePlotCache();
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
            _emptyHintLayout.Layout?.Dispose();
            _emptyHintLayout = default;
            _emptyHintLayoutWidth = 0;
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
        _lastEmittedCursor = null;
        _pendingCursor = null;
        _cursorsInitialized = false;
        _draggingCursor = 0;
        _hoveredLegendIndex = -1;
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

    /// <summary>
    /// Places A/B measurement cursors at 30% and 70% of the currently visible X range.
    /// </summary>
    public void ResetCursors()
    {
        _cursorsInitialized = false;
        _draggingCursor = 0;
        if (ShowCursors && _cachedTotalSamples > 0)
        {
            var span = Math.Max(0.0, _renderedXEnd - _renderedXStart);
            _cursorAX = _renderedXStart + span * 0.30;
            _cursorBX = _renderedXStart + span * 0.70;
            _cursorsInitialized = true;
        }
        InvalidateVisual();
    }

    public double CursorAX => _cursorAX;
    public double CursorBX => _cursorBX;

    /// <summary>
    /// Moves Cursor A (index 1) or Cursor B (index 2) to a data coordinate along the active X axis.
    /// </summary>
    public void SetCursorPosition(int cursorId, double dataX)
    {
        if (_buffer is null || !double.IsFinite(dataX)) return;
        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        if (axis.Count == 0) return;
        var clamped = Math.Clamp(dataX, 0.0, Math.Max(0.0, (double)axis.End));
        if (!_cursorsInitialized)
        {
            var span = Math.Max(0.0, _renderedXEnd - _renderedXStart);
            _cursorAX = _renderedXStart + span * 0.30;
            _cursorBX = _renderedXStart + span * 0.70;
            _cursorsInitialized = true;
        }

        if (cursorId == 1) _cursorAX = clamped;
        else if (cursorId == 2) _cursorBX = clamped;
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

        if (zoomY && FixedRange is null && !IsStackedLayout)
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

        if (panY && FixedRange is null && !IsStackedLayout)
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
        _buffer.SnapshotViewport(_seriesPool, start, end, 256, out _, out var minVal, out var maxVal, IsTimeAxis ? axis.Origin : null, HiddenChannelMask);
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
        var plotH = Math.Max(10.0, bounds.Height - PadTop - GetPadBottom(bounds.Height));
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

    private int HitTestLegend(Point pos)
    {
        for (var i = 0; i < _cachedChannelCount && i < _legendHitRects.Length; i++)
        {
            if (_legendHitRects[i].Width > 0 && _legendHitRects[i].Contains(pos))
            {
                return i;
            }
        }

        return -1;
    }

    private int HitTestCursor(Point pos)
    {
        if (!ShowCursors || !_cursorsInitialized || _cachedTotalSamples == 0)
        {
            return 0;
        }

        if (_cursorAHandleRect.Width > 0 && _cursorAHandleRect.Contains(pos)) return 1;
        if (_cursorBHandleRect.Width > 0 && _cursorBHandleRect.Contains(pos)) return 2;

        var bounds = Bounds;
        var plotW = Math.Max(10.0, bounds.Width - PadLeft - PadRight);
        var plotH = Math.Max(10.0, bounds.Height - PadTop - GetPadBottom(bounds.Height));
        if (pos.Y < PadTop - 6 || pos.Y > PadTop + plotH + 4 || pos.X < PadLeft - 8 || pos.X > PadLeft + plotW + 8)
        {
            return 0;
        }

        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);
        var ax = CursorDataXToScreen(_cursorAX, plotW, xSpan);
        var bx = CursorDataXToScreen(_cursorBX, plotW, xSpan);
        var distA = Math.Abs(pos.X - ax);
        var distB = Math.Abs(pos.X - bx);
        const double hitTolerance = 7.0;
        if (distA <= hitTolerance && distB <= hitTolerance)
        {
            return distA <= distB ? 1 : 2;
        }

        if (distA <= hitTolerance) return 1;
        if (distB <= hitTolerance) return 2;
        return 0;
    }

    private double ScreenXToCursorDataX(double screenX, double plotW)
    {
        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);
        var frac = Math.Clamp((screenX - PadLeft) / plotW, 0.0, 1.0);
        return _renderedXStart + frac * xSpan;
    }

    private double CursorDataXToScreen(double cursorDataX, double plotW, double xSpan)
    {
        if (IsTimeAxis)
        {
            var ticks = _timestampOrigin + (long)Math.Round(cursorDataX);
            return DataXToScreen(0, ticks, plotW, xSpan);
        }

        return DataXToScreen(cursorDataX, 0, plotW, xSpan);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var legendHit = HitTestLegend(pos);
        if (legendHit >= 0)
        {
            ChannelLegendClicked?.Invoke(this, (legendHit, e.KeyModifiers.HasFlag(KeyModifiers.Control)));
            e.Handled = true;
            return;
        }

        var cursorHit = HitTestCursor(pos);
        if (cursorHit > 0 && _buffer is not null && _cachedTotalSamples > 0)
        {
            _draggingCursor = cursorHit;
            _hoverX = null;
            _hoverY = null;
            Cursor = CursorMeasure;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_scrubberTrackRect.Width > 0 && _scrubberTrackRect.Inflate(3).Contains(pos) && _buffer is not null && _cachedAxisMaxX > 0)
        {
            var span = Math.Max(1.0, _renderedXEnd - _renderedXStart);
            if (_scrubberThumbRect.Width > 0 && _scrubberThumbRect.Inflate(3).Contains(pos))
            {
                _scrubberDragOffsetFrac = (pos.X - _scrubberThumbRect.X) / _scrubberTrackRect.Width;
            }
            else
            {
                var thumbFrac = Math.Clamp(span / _cachedAxisMaxX, 0.0, 1.0);
                _scrubberDragOffsetFrac = thumbFrac * 0.5;
                ApplyScrubberDrag(pos.X);
            }

            _isDraggingScrubber = true;
            _hoverX = null;
            _hoverY = null;
            Cursor = CursorGrab;
            e.Pointer.Capture(this);
            e.Handled = true;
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
        var plotH = Math.Max(10.0, bounds.Height - PadTop - GetPadBottom(bounds.Height));

        if (_isDraggingScrubber && _buffer is not null)
        {
            ApplyScrubberDrag(pos.X);
            e.Handled = true;
            return;
        }

        if (_draggingCursor > 0 && _buffer is not null)
        {
            var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
            if (axis.Count > 0)
            {
                var nextX = Math.Clamp(ScreenXToCursorDataX(pos.X, plotW), 0.0, Math.Max(0.0, (double)axis.End));
                if (!IsTimeAxis) nextX = Math.Round(nextX);
                if (_draggingCursor == 1) _cursorAX = nextX;
                else _cursorBX = nextX;
                InvalidateVisual();
            }

            e.Handled = true;
            return;
        }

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

            if (_dragPanYUnlocked && FixedRange is null && !IsStackedLayout)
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

        var legendHit = HitTestLegend(pos);
        if (legendHit != _hoveredLegendIndex)
        {
            _hoveredLegendIndex = legendHit;
            InvalidateVisual();
        }

        var scrubberHover = _scrubberTrackRect.Width > 0 && _scrubberTrackRect.Inflate(3).Contains(pos);
        if (scrubberHover != _isScrubberHovered)
        {
            _isScrubberHovered = scrubberHover;
            InvalidateVisual();
        }

        if (legendHit >= 0 || scrubberHover)
        {
            Cursor = CursorGrab;
        }
        else if (HitTestCursor(pos) > 0)
        {
            Cursor = CursorMeasure;
        }
        else
        {
            Cursor = pos.X < PadLeft ? CursorYAxis : CursorPlot;
        }

        var inPlot = pos.X >= PadLeft && pos.X <= PadLeft + plotW && pos.Y >= PadTop && pos.Y <= PadTop + plotH;
        if (!inPlot)
        {
            if (_hoverX is not null || _hoverY is not null)
            {
                _hoverX = null;
                _hoverY = null;
                InvalidateVisual();
            }
            return;
        }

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
        if (_isDraggingScrubber)
        {
            _isDraggingScrubber = false;
            if (Equals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }

            Cursor = CursorPlot;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_draggingCursor > 0)
        {
            _draggingCursor = 0;
            if (Equals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }

            var pos = e.GetPosition(this);
            Cursor = HitTestCursor(pos) > 0 ? CursorMeasure : (pos.X < PadLeft ? CursorYAxis : CursorPlot);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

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
        if (_isDraggingScrubber)
        {
            _isDraggingScrubber = false;
            Cursor = CursorPlot;
            InvalidateVisual();
        }

        if (_draggingCursor > 0)
        {
            _draggingCursor = 0;
            Cursor = CursorPlot;
            InvalidateVisual();
        }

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
        var changed = false;
        if (_hoveredLegendIndex >= 0)
        {
            _hoveredLegendIndex = -1;
            changed = true;
        }

        if (_isScrubberHovered)
        {
            _isScrubberHovered = false;
            changed = true;
        }

        if (!_isDragging && _draggingCursor == 0 && !_isDraggingScrubber && (_hoverX is not null || _hoverY is not null))
        {
            _hoverX = null;
            _hoverY = null;
            changed = true;
        }

        if (changed) InvalidateVisual();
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

        var padBottom = GetPadBottom(bounds.Height);
        var plotW = Math.Max(10.0, bounds.Width - PadLeft - PadRight);
        var plotH = Math.Max(10.0, bounds.Height - PadTop - padBottom);
        var plotRect = new Rect(PadLeft, PadTop, plotW, plotH);

        var ver = _buffer.Version;
        var hiddenMask = HiddenChannelMask;
        var dark = IsDarkTheme;
        var rebuiltGeometry = false;
        if (_viewportDirty || ver != _cachedGeometryVersion || hiddenMask != _cachedHiddenMask)
        {
            if (_pendingSize.HasValue) CancelResize();
            RebuildGeometryCache(ver, hiddenMask, dark, bounds.Size, plotW, plotH);
            rebuiltGeometry = true;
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
            Array.Clear(_legendHitRects);
            _cursorAHandleRect = default;
            _cursorBHandleRect = default;
            _scrubberTrackRect = default;
            _scrubberThumbRect = default;
            DrawEmptyHint(context, bounds);
            EmitViewportState();
            if (ShowCursors) EmitCursorReadout(null);
            return;
        }

        var gridPen = dark ? DarkGridPen : LightGridPen;
        var zeroAxisPen = dark ? DarkZeroAxisPen : LightZeroAxisPen;
        var axisBorderPen = dark ? DarkAxisBorderPen : LightAxisBorderPen;
        var laneFramePen = dark ? DarkLaneFramePen : LightLaneFramePen;
        var crosshairPen = dark ? DarkCrosshairPen : LightCrosshairPen;
        var crosshairHPen = dark ? DarkCrosshairHPen : LightCrosshairHPen;
        var paletteBrushes = dark ? DarkPaletteBrushes : LightPaletteBrushes;
        var palettePens = dark ? DarkPalettePens : LightPalettePens;
        var densePalettePens = dark ? DarkDensePalettePens : LightDensePalettePens;
        var dotOutlinePen = dark ? DarkDotOutlinePen : LightDotOutlinePen;
        var hoverRingPen = dark ? DarkHoverRingPen : LightHoverRingPen;
        var hoverBadgeBg = dark ? DarkHoverBadgeBg : LightHoverBadgeBg;
        var hoverBadgeBorder = dark ? DarkHoverBadgeBorder : LightHoverBadgeBorder;
        var hoverBadgeText = dark ? DarkHoverBadgeText : LightHoverBadgeText;
        var labelBrush = dark ? DarkLabelBrush : LightLabelBrush;
        var hiddenLegendBrush = dark ? DarkLegendHiddenBrush : LightLegendHiddenBrush;
        var hiddenStrikePen = dark ? DarkLegendStrikePen : LightLegendStrikePen;
        var legendPillBg = dark ? DarkLegendPillBg : LightLegendPillBg;
        var legendPillBorder = dark ? DarkLegendPillBorder : LightLegendPillBorder;
        var legendHoverBg = dark ? DarkLegendHoverBg : LightLegendHoverBg;
        var legendHoverBorder = dark ? DarkLegendHoverBorder : LightLegendHoverBorder;
        var endpointHaloBrushes = dark ? DarkEndpointHaloBrushes : LightEndpointHaloBrushes;
        var stacked = IsStackedLayout && _visibleLaneCount > 0;

        var visibleChannelCount = 0;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if (s >= 32 || ((hiddenMask >> s) & 1u) == 0) visibleChannelCount++;
        }
        var areaFillBrushes = !stacked && visibleChannelCount >= 4
            ? (dark ? DarkAreaFillSubtleBrushes : LightAreaFillSubtleBrushes)
            : (dark ? DarkAreaFillBrushes : LightAreaFillBrushes);

        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);

        if (stacked)
        {
            // Clip vertically to plotRect so many stacked lanes never overflow onto X-axis ticks or scrubber
            using (context.PushClip(new Rect(0, plotRect.Top - 1, bounds.Width, plotRect.Height + 2)))
            {
                // Stacked multi-track oscilloscope lanes (each channel gets its own independent Y-axis scale)
                for (var lane = 0; lane < _visibleLaneCount; lane++)
                {
                    var s = _visibleChannels[lane];
                    var lr = _laneRects[lane];
                    if (lr.Top >= plotRect.Bottom) break;
                    context.FillRectangle(dark ? DarkPlotSurfaceBg : LightPlotSurfaceBg, lr, 4f);
                    context.DrawRectangle(null, laneFramePen, lr, 4.0, 4.0);

                    var midY = lr.Top + lr.Height * 0.5;
                    context.DrawLine(gridPen, new Point(lr.Left, midY), new Point(lr.Right, midY));
                    context.DrawLine(axisBorderPen, new Point(lr.Left - 3, lr.Top + 5), new Point(lr.Left, lr.Top + 5));
                    context.DrawLine(axisBorderPen, new Point(lr.Left - 3, lr.Bottom - 5), new Point(lr.Left, lr.Bottom - 5));

                    if (_laneYMin[s] < 0 && _laneYMin[s] + _laneYSpan[s] > 0)
                    {
                        var yZero = LaneYToScreen(s, 0.0, lr);
                        if (yZero > lr.Top + 2 && yZero < lr.Bottom - 2)
                        {
                            context.DrawLine(zeroAxisPen, new Point(lr.Left, yZero), new Point(lr.Right, yZero));
                        }
                    }

                    if (_laneTopLabels[s].Layout is { } topLbl)
                    {
                        topLbl.Draw(context, new Point(Math.Max(2, PadLeft - topLbl.Width - 6), lr.Top + 1));
                    }
                    if (lr.Height >= 64 && _laneMidLabels[s].Layout is { } midLbl)
                    {
                        midLbl.Draw(context, new Point(Math.Max(2, PadLeft - midLbl.Width - 6), midY - midLbl.Height * 0.5));
                    }
                    if (lr.Height >= 34 && _laneBotLabels[s].Layout is { } botLbl)
                    {
                        botLbl.Draw(context, new Point(Math.Max(2, PadLeft - botLbl.Width - 6), lr.Bottom - botLbl.Height - 1));
                    }

                    // Vertical gridlines inside each lane
                    for (var g = 0; g < _xTickCount; g++)
                    {
                        var vx = DataXToScreen(_xTickValues[g], _xTickTicks[g], plotW, xSpan);
                        if (vx > lr.Left + 1 && vx < lr.Right - 1)
                        {
                            context.DrawLine(gridPen, new Point(vx, lr.Top), new Point(vx, lr.Bottom));
                        }
                    }
                }
            }
        }
        else
        {
            // Overlay mode: recessed oscilloscope screen well + framed border
            context.FillRectangle(dark ? DarkPlotSurfaceBg : LightPlotSurfaceBg, plotRect, 4f);
            context.DrawRectangle(null, laneFramePen, plotRect, 4.0, 4.0);

            // Horizontal nice-tick gridlines, minor mid-ticks & Y labels
            var drawnZeroLine = false;
            var lastYLabelBottom = double.NegativeInfinity;
            var prevTickY = double.NaN;
            for (var g = 0; g < _yTickCount; g++)
            {
                var tickVal = _yTickValues[g];
                var y = DataYToScreen(tickVal, plotH);
                if (y < PadTop - 1 || y > PadTop + plotH + 1) continue;

                if (!double.IsNaN(prevTickY) && Math.Abs(y - prevTickY) >= 26)
                {
                    var minorY = (prevTickY + y) * 0.5;
                    context.DrawLine(laneFramePen, new Point(PadLeft - 2, minorY), new Point(PadLeft, minorY));
                }
                prevTickY = y;

                var isZero = Math.Abs(tickVal) <= _renderedYSpan * 1e-6;
                if (isZero) drawnZeroLine = true;
                context.DrawLine(isZero ? zeroAxisPen : gridPen, new Point(PadLeft, y), new Point(PadLeft + plotW, y));
                context.DrawLine(axisBorderPen, new Point(PadLeft - 3.5, y), new Point(PadLeft, y));

                if (_cachedYLabels[g].Layout is { } lbl)
                {
                    var top = y - lbl.Height * 0.5;
                    if (top >= lastYLabelBottom + 2)
                    {
                        lbl.Draw(context, new Point(Math.Max(2, PadLeft - lbl.Width - 6), top));
                        lastYLabelBottom = top + lbl.Height;
                    }
                }
            }

            // Highlight zero reference line when 0 is inside view even if not on a major tick
            if (!drawnZeroLine && _renderedYMin < 0 && _renderedYMin + _renderedYSpan > 0)
            {
                var yZero = DataYToScreen(0.0, plotH);
                if (yZero > PadTop + 1 && yZero < PadTop + plotH - 1)
                {
                    context.DrawLine(zeroAxisPen, new Point(PadLeft, yZero), new Point(PadLeft + plotW, yZero));
                }
            }

            // Vertical nice-tick gridlines inside overlay well
            for (var g = 0; g < _xTickCount; g++)
            {
                var x = DataXToScreen(_xTickValues[g], _xTickTicks[g], plotW, xSpan);
                if (x >= PadLeft - 1 && x <= PadLeft + plotW + 1)
                {
                    context.DrawLine(gridPen, new Point(x, PadTop), new Point(x, PadTop + plotH));
                }
            }

            // Crisp axis borders
            context.DrawLine(axisBorderPen, new Point(PadLeft, PadTop), new Point(PadLeft, PadTop + plotH));
            context.DrawLine(axisBorderPen, new Point(PadLeft, PadTop + plotH), new Point(PadLeft + plotW, PadTop + plotH));
        }

        // Shared X-axis tick notches, minor marks & labels (both Overlay & Stacked)
        var nextLabelLeft = PadLeft - 4;
        var prevTickX = double.NaN;
        for (var g = 0; g < _xTickCount; g++)
        {
            var x = DataXToScreen(_xTickValues[g], _xTickTicks[g], plotW, xSpan);
            if (x < PadLeft - 1 || x > PadLeft + plotW + 1) continue;
            if (!double.IsNaN(prevTickX) && Math.Abs(x - prevTickX) >= 32)
            {
                var minorX = (prevTickX + x) * 0.5;
                context.DrawLine(laneFramePen, new Point(minorX, PadTop + plotH), new Point(minorX, PadTop + plotH + 2));
            }
            prevTickX = x;
            context.DrawLine(axisBorderPen, new Point(x, PadTop + plotH), new Point(x, PadTop + plotH + 3.5));

            if (_cachedXLabels[g].Layout is { } xLbl)
            {
                var tx = Math.Clamp(x - xLbl.Width * 0.5, PadLeft, Math.Max(PadLeft, bounds.Width - xLbl.Width - 4));
                if (tx < nextLabelLeft) continue;
                nextLabelLeft = tx + xLbl.Width + 10;
                xLbl.Draw(context, new Point(tx, PadTop + plotH + 4));
            }
        }

        var hoverInPlot = !_isDragging
            && _draggingCursor == 0
            && !_isDraggingScrubber
            && _hoverX.HasValue
            && _hoverY.HasValue
            && _hoverY.Value >= PadTop
            && _hoverY.Value <= PadTop + plotH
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

        // Only cached geometries use the old coordinate system during resize debounce.
        var cachedPadBottom = GetPadBottom(_cachedBoundsSize.Height);
        var sx = plotW / Math.Max(10.0, _cachedBoundsSize.Width - PadLeft - PadRight);
        var sy = plotH / Math.Max(10.0, _cachedBoundsSize.Height - PadTop - cachedPadBottom);
        var resize = new Matrix(sx, 0, 0, sy, PadLeft * (1 - sx), PadTop * (1 - sy));
        var showAreaFill = ShowAreaFill;
        var crosshairX = 0.0;

        // Draw series clipped strictly inside plotRect
        using (context.PushClip(plotRect))
        {
            // Pass 1: Translucent gradient area fills beneath curves
            if (showAreaFill)
            {
                for (var s = 0; s < _cachedChannelCount; s++)
                {
                    if (s < 32 && ((hiddenMask >> s) & 1u) != 0) continue;
                    if (_cachedFillGeometries[s] is not { } fillGeom) continue;
                    var fillBrush = areaFillBrushes[s % areaFillBrushes.Length];
                    if (sx == 1 && sy == 1) context.DrawGeometry(fillBrush, null, fillGeom);
                    else
                    {
                        using (context.PushTransform(resize)) context.DrawGeometry(fillBrush, null, fillGeom);
                    }
                }
            }

            // Pass 2: Crisp curve strokes, markers & hover sample rings
            for (var s = 0; s < _cachedChannelCount; s++)
            {
                _hoverValid[s] = false;
                var isHidden = s < 32 && ((hiddenMask >> s) & 1u) != 0;
                if (isHidden) continue;

                var series = _seriesPool[s];
                var pen = (series.IsDecimated || series.Count > 240 ? densePalettePens : palettePens)[s % palettePens.Length];
                var brush = paletteBrushes[s % paletteBrushes.Length];
                var haloBrush = endpointHaloBrushes[s % endpointHaloBrushes.Length];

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
                        var py = ChannelYToScreen(s, series.Buffer[i], plotH, stacked);
                        context.DrawEllipse(brush, dotOutlinePen, new Point(px, py), r, r);
                    }

                    if (series.Count > 1 && (series.Count - 1) % stride != 0)
                    {
                        var last = series.Count - 1;
                        var px = DataXToScreen(series.XBuffer[last], series.TimestampBuffer[last], plotW, xSpan);
                        var py = ChannelYToScreen(s, series.Buffer[last], plotH, stacked);
                        context.DrawEllipse(brush, dotOutlinePen, new Point(px, py), r, r);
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
                            var hy = ChannelYToScreen(s, sampleVal, plotH, stacked);
                            if (hx >= PadLeft - 4 && hx <= PadLeft + plotW + 4 && hy >= PadTop - 4 && hy <= PadTop + plotH + 4)
                            {
                                var hr = Math.Max(3.4, _pointMarkerRadius + 1.0);
                                context.DrawEllipse(haloBrush, null, new Point(hx, hy), hr + 2.5, hr + 2.5);
                                context.DrawEllipse(brush, hoverRingPen, new Point(hx, hy), hr, hr);
                            }
                        }
                    }
                }
            }

            // Stacked per-lane top-left channel header pills
            if (stacked)
            {
                for (var lane = 0; lane < _visibleLaneCount; lane++)
                {
                    var s = _visibleChannels[lane];
                    var lr = _laneRects[lane];
                    if (lr.Height < 28 || _laneHeaderLabels[s].Layout is not { } hdrLbl) continue;
                    var pillW = hdrLbl.Width + 16;
                    var pillH = Math.Max(16, hdrLbl.Height + 4);
                    // Offset lane 0 header below A/B cursor grab handles when cursors are enabled
                    var headerTop = lane == 0 && ShowCursors && lr.Height >= 42 ? lr.Top + 19 : lr.Top + 4;
                    var pillRect = new Rect(lr.Left + 6, headerTop, pillW, pillH);
                    context.FillRectangle(dark ? DarkRightTagBg : LightRightTagBg, pillRect, 4f);
                    context.DrawRectangle(null, legendPillBorder, pillRect, 4.0, 4.0);
                    context.DrawEllipse(paletteBrushes[s % paletteBrushes.Length], null, new Point(pillRect.X + 7, pillRect.Y + pillH * 0.5), 2.8, 2.8);
                    hdrLbl.Draw(context, new Point(pillRect.X + 13, pillRect.Y + (pillH - hdrLbl.Height) * 0.5));
                }
            }

            if (hoverInPlot)
            {
                crosshairX = _cachedTotalSamples > 1
                    ? XAxisMode == "Samples"
                        ? DataXToScreen(hoverSampleIdx, 0, plotW, xSpan)
                        : _hoverX!.Value
                    : _hoverX!.Value;
                var crosshairY = Math.Clamp(_hoverY!.Value, PadTop, PadTop + plotH);
                context.DrawLine(crosshairHPen, new Point(PadLeft, crosshairY), new Point(PadLeft + plotW, crosshairY));
                context.DrawLine(crosshairPen, new Point(crosshairX, PadTop), new Point(crosshairX, PadTop + plotH));
            }

            // A/B measurement cursors inside plotRect (synchronized across all lanes in stacked mode)
            if (ShowCursors)
            {
                RenderMeasurementCursors(context, plotRect, plotW, plotH, xSpan, hiddenMask, dark, stacked, paletteBrushes, hoverRingPen);
            }
            else
            {
                _cursorAHandleRect = default;
                _cursorBHandleRect = default;
            }
        }

        // Live leading-edge endpoint dots drawn right above plotRect clip so right-edge points are never half-clipped
        using (context.PushClip(plotRect.Inflate(6.0)))
        {
            for (var s = 0; s < _cachedChannelCount; s++)
            {
                if (s < 32 && ((hiddenMask >> s) & 1u) != 0) continue;
                var series = _seriesPool[s];
                if (series.Count <= 0) continue;
                var last = series.Count - 1;
                var lx = DataXToScreen(series.XBuffer[last], series.TimestampBuffer[last], plotW, xSpan);
                var ly = ChannelYToScreen(s, series.Buffer[last], plotH, stacked);
                if (lx >= PadLeft - 1 && lx <= PadLeft + plotW + 1 && ly >= PadTop - 1 && ly <= PadTop + plotH + 1)
                {
                    var brush = paletteBrushes[s % paletteBrushes.Length];
                    var haloBrush = endpointHaloBrushes[s % endpointHaloBrushes.Length];
                    var dotR = _showPointMarkers ? Math.Max(2.8, _pointMarkerRadius) : 2.7;
                    context.DrawEllipse(haloBrush, null, new Point(lx, ly), dotR + 2.6, dotR + 2.6);
                    context.DrawEllipse(brush, dotOutlinePen, new Point(lx, ly), dotR, dotR);
                }
            }
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var allowLiveTextRebuild = _forceLiveTextCatchup
            || App.VisualVerification is not null
            || _lastLiveTextRebuildTicks == 0
            || (nowTicks - _lastLiveTextRebuildTicks) >= LiveTextMinIntervalTicks;
        _forceLiveTextCatchup = false;
        var liveTextUpdated = false;
        var liveTextSkipped = false;

        // Right-edge live value callout badges anchored neatly beside each trace tip
        if (ShowRightEdgeValues && plotW >= 180)
        {
            DrawRightEdgeValueTags(
                context,
                plotRect,
                plotW,
                plotH,
                xSpan,
                hiddenMask,
                dark,
                stacked,
                hoverInPlot,
                crosshairX,
                paletteBrushes,
                allowLiveTextRebuild,
                ref liveTextUpdated,
                ref liveTextSkipped);
        }

        // Floating near-cursor inspection HUD card stays strictly topmost inside plotRect
        if (hoverInPlot && hoverSampleIdx >= 0)
        {
            using (context.PushClip(plotRect))
            {
                DrawHoverTooltipCard(context, plotRect, crosshairX, _hoverY!.Value, hoverSampleIdx, hoverTicks, hiddenMask, dark, paletteBrushes);
            }
        }

        // Left Y-axis crosshair value pill (resolves exact lane Y coordinate in stacked mode)
        if (hoverInPlot)
        {
            var crosshairY = Math.Clamp(_hoverY!.Value, PadTop, PadTop + plotH);
            if (TryScreenYToDataY(crosshairY, plotH, stacked, out var cursorDataY))
            {
                var yPillLabel = _hoverYAxisLabel.Update(FormatCompactHudNumber(cursorDataY), 9.5, hoverBadgeText, MonoBoldTypeface);
                var pillW = Math.Min(PadLeft - 4, yPillLabel.Width + 8);
                var pillH = yPillLabel.Height + 4;
                var pillRect = new Rect(Math.Max(2, PadLeft - pillW - 3), Math.Clamp(crosshairY - pillH * 0.5, PadTop, PadTop + plotH - pillH), pillW, pillH);
                context.FillRectangle(hoverBadgeBg, pillRect, 3f);
                context.DrawRectangle(null, hoverBadgeBorder, pillRect, 3.0, 3.0);
                yPillLabel.Draw(context, new Point(pillRect.X + (pillRect.Width - yPillLabel.Width) * 0.5, pillRect.Y + 2));
            }
        }

        // Interactive Timeline Overview Scrubber Bar right beneath X-axis
        if (padBottom >= PadBottomWithScrubber && _cachedAxisMaxX > 0)
        {
            DrawTimelineScrubber(context, plotW, plotH, dark);
        }
        else
        {
            _scrubberTrackRect = default;
            _scrubberThumbRect = default;
        }

        // Draw A/B cursor grab handle pills just inside top of plotRect (outside clip so never cut off)
        if (ShowCursors && _cursorsInitialized)
        {
            DrawCursorHandlePills(context, plotW, xSpan, dark);
        }

        // Top interactive pill legend bar (click to toggle channel visibility, Ctrl+click to solo)
        Array.Clear(_legendHitRects);
        var legendStartX = Math.Max(PadLeft, Math.Max(0.0, TopLeftLegendInset));
        var legendRightLimit = Math.Max(legendStartX + 32.0, bounds.Width - Math.Max(0.0, TopRightLegendInset));
        var legendX = legendStartX;
        if (hoverSampleIdx >= 0)
        {
            var key = (hoverSampleIdx, hoverTicks, _timestampOrigin, XAxisMode, dark);
            if (_hoverBadge.Layout is null || key != _badgeKey)
            {
                _hoverBadge.Update(IsTimeAxis ? FormatTimestampTick(hoverTicks) : $"#{hoverSampleIdx:N0}", 10, hoverBadgeText, MonoBoldTypeface);
                _badgeKey = key;
            }
            var idxFt = _hoverBadge.Layout!;
            var badgeRect = new Rect(legendX - 2, 3, idxFt.Width + 10, Math.Max(18, idxFt.Height + 4));
            context.FillRectangle(hoverBadgeBg, badgeRect, 4f);
            context.DrawRectangle(null, hoverBadgeBorder, badgeRect, 4.0, 4.0);
            idxFt.Draw(context, new Point(badgeRect.X + 5, badgeRect.Y + (badgeRect.Height - idxFt.Height) * 0.5));
            legendX += badgeRect.Width + 8;
        }

        var overflowChannels = 0;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            var isHidden = s < 32 && ((hiddenMask >> s) & 1u) != 0;
            var channelBrush = paletteBrushes[s % paletteBrushes.Length];
            var textBrush = isHidden ? hiddenLegendBrush : channelBrush;
            var isHoverValue = _hoverValid[s];
            var displayVal = isHoverValue ? _hoverValues[s] : series.LatestValue;

            var overflow = isHidden || FixedRange is not { } limits ? string.Empty
                : displayVal > limits.Maximum ? " ↑" : displayVal < limits.Minimum ? " ↓" : string.Empty;
            var tag = GetLegend(
                s,
                series.Name,
                displayVal,
                overflow,
                textBrush,
                isHidden,
                dark,
                isHoverValue,
                allowLiveTextRebuild,
                ref liveTextUpdated,
                ref liveTextSkipped);
            var chipWidth = tag.Width + 20;
            var reserveOverflow = s < _cachedChannelCount - 1 ? 30.0 : 6.0;
            if (legendX + chipWidth < legendRightLimit - reserveOverflow)
            {
                var chipRect = new Rect(legendX - 2, 3, chipWidth, Math.Max(18, tag.Height + 4));
                _legendHitRects[s] = chipRect;
                var isHovered = _hoveredLegendIndex == s;
                if (isHovered)
                {
                    context.FillRectangle(legendHoverBg, chipRect, 4f);
                    context.DrawRectangle(null, legendHoverBorder, chipRect, 4.0, 4.0);
                }
                else
                {
                    if (!isHidden) context.FillRectangle(legendPillBg, chipRect, 4f);
                    context.DrawRectangle(null, legendPillBorder, chipRect, 4.0, 4.0);
                }

                var dotCenter = new Point(chipRect.X + 7.5, chipRect.Y + chipRect.Height * 0.5);
                if (isHidden)
                {
                    context.DrawEllipse(null, dark ? DarkLegendHiddenDotPen : LightLegendHiddenDotPen, dotCenter, 3.0, 3.0);
                }
                else
                {
                    context.DrawEllipse(channelBrush, null, dotCenter, 3.2, 3.2);
                }

                var textOrigin = new Point(chipRect.X + 14, chipRect.Y + (chipRect.Height - tag.Height) * 0.5);
                tag.Draw(context, textOrigin);
                if (isHidden)
                {
                    var strikeY = textOrigin.Y + tag.Height * 0.52;
                    context.DrawLine(hiddenStrikePen, new Point(textOrigin.X, strikeY), new Point(textOrigin.X + tag.Width, strikeY));
                }

                legendX += chipWidth + 6;
            }
            else
            {
                overflowChannels++;
            }
        }

        if (overflowChannels > 0 && legendX + 24 < legendRightLimit - 2)
        {
            var moreLbl = _legendOverflowLabel.Update($"+{overflowChannels}", 9.5, labelBrush, MonoBoldTypeface);
            var moreRect = new Rect(legendX - 2, 3, moreLbl.Width + 10, 18);
            context.FillRectangle(legendPillBg, moreRect, 4f);
            context.DrawRectangle(null, legendPillBorder, moreRect, 4.0, 4.0);
            moreLbl.Draw(context, new Point(moreRect.X + 5, moreRect.Y + (moreRect.Height - moreLbl.Height) * 0.5));
        }

        if (liveTextUpdated)
        {
            _lastLiveTextRebuildTicks = nowTicks;
            _liveTextCatchupTimer.Stop();
        }
        else if (liveTextSkipped && !_liveTextCatchupTimer.IsEnabled)
        {
            _liveTextCatchupTimer.Start();
        }

        if (rebuiltGeometry || !_lastEmittedViewport.HasValue)
        {
            EmitViewportState();
        }
    }

    private void DrawHoverTooltipCard(
        DrawingContext context,
        Rect plotRect,
        double crosshairX,
        double hoverY,
        int hoverSampleIdx,
        long hoverTicks,
        uint hiddenMask,
        bool dark,
        IBrush[] paletteBrushes)
    {
        var visibleCount = 0;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if ((s < 32 && ((hiddenMask >> s) & 1u) != 0) || !_hoverValid[s]) continue;
            visibleCount++;
        }

        if (visibleCount == 0 || plotRect.Width < 120 || plotRect.Height < 64) return;

        var titleBrush = dark ? DarkHoverBadgeText : LightHoverBadgeText;
        var labelBrush = dark ? DarkLabelBrush : LightLabelBrush;
        var headerText = IsTimeAxis ? FormatTimestampTick(hoverTicks) : $"#{hoverSampleIdx:N0}";
        var headerLayout = _hoverTooltipHeader.Update(headerText, 10, titleBrush, MonoBoldTypeface);

        double maxNameW = 0;
        double maxValW = 0;
        var rowCount = 0;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if ((s < 32 && ((hiddenMask >> s) & 1u) != 0) || !_hoverValid[s]) continue;
            var nameLbl = _hoverTooltipNames[s].Update(_seriesPool[s].Name, 10, labelBrush);
            var valLbl = _hoverTooltipValues[s].Update(FormatCompactHudNumber(_hoverValues[s]), 10, paletteBrushes[s % paletteBrushes.Length], MonoBoldTypeface);
            if (nameLbl.Width > maxNameW) maxNameW = nameLbl.Width;
            if (valLbl.Width > maxValW) maxValW = valLbl.Width;
            rowCount++;
        }

        const double padX = 8.0;
        const double padY = 6.0;
        const double rowH = 16.0;
        var contentW = Math.Max(headerLayout.Width, 10 + maxNameW + 14 + maxValW);
        var cardW = Math.Min(plotRect.Width - 12, contentW + padX * 2);
        var cardH = padY + headerLayout.Height + 6 + rowCount * rowH + padY - 2;
        if (cardH > plotRect.Height - 8) return;

        var tx = crosshairX + 12;
        if (tx + cardW > plotRect.Right - 6) tx = crosshairX - 12 - cardW;
        tx = Math.Clamp(tx, plotRect.Left + 6, Math.Max(plotRect.Left + 6, plotRect.Right - cardW - 6));
        var ty = Math.Clamp(hoverY - cardH * 0.5, plotRect.Top + 6, Math.Max(plotRect.Top + 6, plotRect.Bottom - cardH - 6));

        var shadowRect = new Rect(tx, ty + 2, cardW, cardH);
        var cardRect = new Rect(tx, ty, cardW, cardH);
        context.FillRectangle(dark ? DarkTooltipShadowBg : LightTooltipShadowBg, shadowRect, 6f);
        context.FillRectangle(dark ? DarkTooltipBg : LightTooltipBg, cardRect, 6f);
        context.DrawRectangle(null, dark ? DarkTooltipBorder : LightTooltipBorder, cardRect, 6.0, 6.0);

        headerLayout.Draw(context, new Point(tx + padX, ty + padY));
        var sepY = ty + padY + headerLayout.Height + 3;
        context.DrawLine(dark ? DarkTooltipSepPen : LightTooltipSepPen, new Point(tx + padX, sepY), new Point(tx + cardW - padX, sepY));

        var rowY = sepY + 4;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if ((s < 32 && ((hiddenMask >> s) & 1u) != 0) || !_hoverValid[s]) continue;
            var nameLbl = _hoverTooltipNames[s].Layout!;
            var valLbl = _hoverTooltipValues[s].Layout!;
            var centerY = rowY + rowH * 0.5;
            context.DrawEllipse(paletteBrushes[s % paletteBrushes.Length], null, new Point(tx + padX + 3, centerY), 2.8, 2.8);
            nameLbl.Draw(context, new Point(tx + padX + 10, centerY - nameLbl.Height * 0.5));
            valLbl.Draw(context, new Point(Math.Max(tx + padX + 14 + nameLbl.Width, tx + cardW - padX - valLbl.Width), centerY - valLbl.Height * 0.5));
            rowY += rowH;
        }
    }

    private void RenderMeasurementCursors(
        DrawingContext context,
        Rect plotRect,
        double plotW,
        double plotH,
        double xSpan,
        uint hiddenMask,
        bool dark,
        bool stacked,
        IBrush[] paletteBrushes,
        IPen hoverRingPen)
    {
        var axis = _buffer!.GetAxisRange(MaxPoints, IsTimeAxis);
        var maxX = Math.Max(0.0, (double)axis.End);
        if (!_cursorsInitialized)
        {
            var span = Math.Max(0.0, _renderedXEnd - _renderedXStart);
            _cursorAX = Math.Clamp(_renderedXStart + span * 0.30, 0.0, maxX);
            _cursorBX = Math.Clamp(_renderedXStart + span * 0.70, 0.0, maxX);
            if (!IsTimeAxis)
            {
                _cursorAX = Math.Round(_cursorAX);
                _cursorBX = Math.Round(_cursorBX);
            }
            _cursorsInitialized = true;
        }
        else
        {
            _cursorAX = Math.Clamp(_cursorAX, 0.0, maxX);
            _cursorBX = Math.Clamp(_cursorBX, 0.0, maxX);
        }

        var ax = CursorDataXToScreen(_cursorAX, plotW, xSpan);
        var bx = CursorDataXToScreen(_cursorBX, plotW, xSpan);

        var leftX = Math.Clamp(Math.Min(ax, bx), plotRect.Left, plotRect.Right);
        var rightX = Math.Clamp(Math.Max(ax, bx), plotRect.Left, plotRect.Right);
        if (rightX - leftX > 0.5)
        {
            context.FillRectangle(dark ? DarkCursorBandBrush : LightCursorBandBrush,
                new Rect(leftX, plotRect.Top, rightX - leftX, plotRect.Height));
        }

        var penA = dark ? DarkCursorAPen : LightCursorAPen;
        var penB = dark ? DarkCursorBPen : LightCursorBPen;
        if (ax >= plotRect.Left - 1 && ax <= plotRect.Right + 1)
        {
            context.DrawLine(penA, new Point(ax, plotRect.Top), new Point(ax, plotRect.Bottom));
        }
        if (bx >= plotRect.Left - 1 && bx <= plotRect.Right + 1)
        {
            context.DrawLine(penB, new Point(bx, plotRect.Top), new Point(bx, plotRect.Bottom));
        }

        var ticksA = IsTimeAxis ? _timestampOrigin + (long)Math.Round(_cursorAX) : 0L;
        var ticksB = IsTimeAxis ? _timestampOrigin + (long)Math.Round(_cursorBX) : 0L;
        var idxA = IsTimeAxis
            ? _buffer.FindNearestSampleByTimestamp(_timeAxisChannelIndex, ticksA)
            : Math.Clamp((int)Math.Round(_cursorAX), 0, Math.Max(0, _cachedTotalSamples - 1));
        var idxB = IsTimeAxis
            ? _buffer.FindNearestSampleByTimestamp(_timeAxisChannelIndex, ticksB)
            : Math.Clamp((int)Math.Round(_cursorBX), 0, Math.Max(0, _cachedTotalSamples - 1));

        long? resolvedTicksA = null;
        long? resolvedTicksB = null;
        if (IsTimeAxis)
        {
            resolvedTicksA = ticksA;
            resolvedTicksB = ticksB;
        }
        else
        {
            if (_buffer.TryGetTimestamp(_timeAxisChannelIndex, idxA, out var tsA)) resolvedTicksA = tsA.UtcTicks;
            if (_buffer.TryGetTimestamp(_timeAxisChannelIndex, idxB, out var tsB)) resolvedTicksB = tsB.UtcTicks;
        }

        var deltas = new List<PlotCursorChannelDelta>(_cachedChannelCount);
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if (s < 32 && ((hiddenMask >> s) & 1u) != 0) continue;
            var series = _seriesPool[s];
            if (series.TotalSampleCount == 0) continue;

            var brush = paletteBrushes[s % paletteBrushes.Length];
            var hasA = TrySampleAtCursor(s, idxA, ticksA, out var sampleIdxA, out var valA, out var chTicksA);
            var hasB = TrySampleAtCursor(s, idxB, ticksB, out var sampleIdxB, out var valB, out var chTicksB);
            deltas.Add(new PlotCursorChannelDelta(s, series.Name, hasA, valA, hasB, valB));

            if (hasA)
            {
                var px = DataXToScreen(sampleIdxA, chTicksA, plotW, xSpan);
                var py = ChannelYToScreen(s, valA, plotH, stacked);
                if (px >= plotRect.Left - 4 && px <= plotRect.Right + 4 && py >= plotRect.Top - 4 && py <= plotRect.Bottom + 4)
                {
                    context.DrawEllipse(brush, hoverRingPen, new Point(px, py), 3.6, 3.6);
                }
            }

            if (hasB)
            {
                var px = DataXToScreen(sampleIdxB, chTicksB, plotW, xSpan);
                var py = ChannelYToScreen(s, valB, plotH, stacked);
                if (px >= plotRect.Left - 4 && px <= plotRect.Right + 4 && py >= plotRect.Top - 4 && py <= plotRect.Bottom + 4)
                {
                    context.DrawEllipse(brush, hoverRingPen, new Point(px, py), 3.6, 3.6);
                }
            }
        }

        double? deltaSec = resolvedTicksA.HasValue && resolvedTicksB.HasValue
            ? (resolvedTicksB.Value - resolvedTicksA.Value) / (double)TimeSpan.TicksPerSecond
            : null;
        var posLabelA = IsTimeAxis ? FormatTimestampTick(ticksA) : $"#{Math.Max(0, idxA):N0}";
        var posLabelB = IsTimeAxis ? FormatTimestampTick(ticksB) : $"#{Math.Max(0, idxB):N0}";
        EmitCursorReadout(new PlotCursorReadout(Math.Max(0, idxA), Math.Max(0, idxB), posLabelA, posLabelB, deltaSec, deltas));
    }

    private bool TrySampleAtCursor(int channelIndex, int sampleIdx, long ticks, out int resolvedIdx, out double value, out long resolvedTicks)
    {
        if (IsTimeAxis)
        {
            return _buffer!.TryGetNearestSampleByTimestamp(channelIndex, ticks, out resolvedIdx, out value, out resolvedTicks);
        }

        resolvedTicks = 0;
        var total = _seriesPool[channelIndex].TotalSampleCount;
        if (total == 0 || sampleIdx < 0)
        {
            resolvedIdx = 0;
            value = 0;
            return false;
        }

        resolvedIdx = Math.Min(sampleIdx, total - 1);
        return _buffer!.TryGetSample(channelIndex, resolvedIdx, out value);
    }

    private void DrawCursorHandlePills(DrawingContext context, double plotW, double xSpan, bool dark)
    {
        var pillFg = dark ? CursorPillTextDark : CursorPillTextLight;
        var labelA = _cursorALabel.Update("A", 9.5, pillFg, MonoBoldTypeface);
        var labelB = _cursorBLabel.Update("B", 9.5, pillFg, MonoBoldTypeface);

        var ax = CursorDataXToScreen(_cursorAX, plotW, xSpan);
        var bx = CursorDataXToScreen(_cursorBX, plotW, xSpan);
        const double pillW = 16.0;
        const double pillH = 14.0;
        var pillY = PadTop + 2;

        if (ax >= PadLeft - 8 && ax <= PadLeft + plotW + 8)
        {
            var rx = Math.Clamp(ax - pillW * 0.5, PadLeft, PadLeft + plotW - pillW);
            _cursorAHandleRect = new Rect(rx, pillY, pillW, pillH);
            context.FillRectangle(dark ? DarkCursorABrush : LightCursorABrush, _cursorAHandleRect, 3f);
            labelA.Draw(context, new Point(rx + (pillW - labelA.Width) * 0.5, pillY + (pillH - labelA.Height) * 0.5));
        }
        else
        {
            _cursorAHandleRect = default;
        }

        if (bx >= PadLeft - 8 && bx <= PadLeft + plotW + 8)
        {
            var rx = Math.Clamp(bx - pillW * 0.5, PadLeft, PadLeft + plotW - pillW);
            _cursorBHandleRect = new Rect(rx, pillY, pillW, pillH);
            context.FillRectangle(dark ? DarkCursorBBrush : LightCursorBBrush, _cursorBHandleRect, 3f);
            labelB.Draw(context, new Point(rx + (pillW - labelB.Width) * 0.5, pillY + (pillH - labelB.Height) * 0.5));
        }
        else
        {
            _cursorBHandleRect = default;
        }
    }

    private TextLayout GetLegend(
        int channel,
        string name,
        double value,
        string overflow,
        IBrush brush,
        bool hidden,
        bool dark,
        bool isHoverValue,
        bool allowLiveTextRebuild,
        ref bool liveTextUpdated,
        ref bool liveTextSkipped)
    {
        ref var entry = ref _legends[channel];
        var metaUnchanged = entry.Layout is not null
            && entry.Name == name
            && entry.Overflow == overflow
            && entry.Hidden == hidden
            && entry.Dark == dark
            && entry.WasHover == isHoverValue;

        if (metaUnchanged && !isHoverValue && !allowLiveTextRebuild)
        {
            if (entry.RawValue != value)
            {
                liveTextSkipped = true;
            }
            return entry.Layout!;
        }

        Span<char> chars = stackalloc char[48];
        var formatted = value.TryFormat(chars, out var count, "G5", CultureInfo.CurrentCulture)
            ? chars[..count] : value.ToString("G5", CultureInfo.CurrentCulture).AsSpan();
        if (metaUnchanged && formatted.SequenceEqual(entry.Value))
        {
            entry.RawValue = value;
            return entry.Layout!;
        }

        entry.Layout?.Dispose();
        entry.Name = name;
        entry.Value = formatted.ToString();
        entry.RawValue = value;
        entry.Overflow = overflow;
        entry.Hidden = hidden;
        entry.Dark = dark;
        entry.WasHover = isHoverValue;
        entry.Layout = new TextLayout($"{name}: {entry.Value}{overflow}", MonoTypeface, 10.5, brush);
        LegendBuilds++;
        if (!isHoverValue)
        {
            liveTextUpdated = true;
        }
        return entry.Layout;
    }

    private void DrawEmptyHint(DrawingContext context, Rect bounds)
    {
        if (string.IsNullOrWhiteSpace(EmptyHint))
        {
            return;
        }

        var maxWidth = Math.Max(120.0, bounds.Width - 48.0);
        if (_emptyHintLayout.Layout is null || Math.Abs(_emptyHintLayoutWidth - maxWidth) > 2.0)
        {
            _emptyHintLayoutWidth = maxWidth;
            _emptyHintLayout.Update(
                EmptyHint,
                11.5,
                IsDarkTheme ? DarkLabelBrush : LightLabelBrush,
                MonoTypeface,
                maxWidth,
                TextAlignment.Center);
        }

        var layout = _emptyHintLayout.Layout!;
        var x = Math.Max(16.0, (bounds.Width - layout.Width) * 0.5);
        var y = Math.Max(16.0, (bounds.Height - layout.Height) * 0.5);
        layout.Draw(context, new Point(x, y));
    }

    private void RebuildGeometryCache(long version, uint hiddenMask, bool dark, Size size, double plotW, double plotH)
    {
        GeometryBuilds++;
        _cachedGeometryVersion = version;
        _cachedHiddenMask = hiddenMask;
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
        _cachedAxisMaxX = maxX;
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

        // Each Min-Max bucket emits up to 2 points; plotW * 0.5 buckets already yields ~1 vertex per horizontal pixel.
        var bucketBudget = Math.Clamp((int)Math.Ceiling(plotW * 0.5), 64, 1200);
        _cachedChannelCount = _buffer.SnapshotViewport(
            _seriesPool,
            reqStart,
            reqEnd,
            bucketBudget,
            out var latestTotal,
            out var minVal,
            out var maxVal,
            IsTimeAxis ? axis.Origin : null,
            hiddenMask);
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

        var labelBrush = dark ? DarkLabelBrush : LightLabelBrush;
        RebuildNiceYTicks(yMin, yMax, ySpan, plotH, labelBrush);

        var xSpan = Math.Max(1e-9, _renderedXEnd - _renderedXStart);
        RebuildNiceXTicks(latestTotal, xSpan, plotW, labelBrush);

        var showAreaFill = ShowAreaFill;
        var stepLine = IsStepLine;
        var stacked = IsStackedLayout;

        Array.Fill(_channelToLane, -1);
        _visibleLaneCount = 0;
        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if (s < 32 && ((hiddenMask >> s) & 1u) != 0) continue;
            _channelToLane[s] = _visibleLaneCount;
            _visibleChannels[_visibleLaneCount] = s;
            _visibleLaneCount++;
        }

        if (stacked && _visibleLaneCount > 0)
        {
            var laneH = Math.Max(22.0, (plotH - StackedLaneGap * (_visibleLaneCount - 1)) / _visibleLaneCount);
            var headerBrush = dark ? DarkHoverBadgeText : LightHoverBadgeText;
            for (var lane = 0; lane < _visibleLaneCount; lane++)
            {
                var s = _visibleChannels[lane];
                var series = _seriesPool[s];
                var lr = new Rect(PadLeft, PadTop + lane * (laneH + StackedLaneGap), plotW, laneH);
                _laneRects[lane] = lr;

                double chYMin;
                double chYMax;
                if (FixedRange is { IsValid: true } fixedLim)
                {
                    chYMin = fixedLim.Minimum;
                    chYMax = fixedLim.Maximum;
                }
                else if (series.Count > 0)
                {
                    var lo = double.PositiveInfinity;
                    var hi = double.NegativeInfinity;
                    for (var i = 0; i < series.Count; i++)
                    {
                        var v = series.Buffer[i];
                        if (v < lo) lo = v;
                        if (v > hi) hi = v;
                    }
                    if (!double.IsFinite(lo) || !double.IsFinite(hi)) { lo = 0; hi = 1; }
                    var span = hi - lo;
                    var pad = span > 1e-9 ? span * 0.14 : Math.Max(0.5, Math.Abs(hi) * 0.1 + 0.5);
                    chYMin = lo - pad;
                    chYMax = hi + pad;
                }
                else
                {
                    chYMin = 0;
                    chYMax = 1;
                }

                var chYSpan = Math.Max(1e-9, chYMax - chYMin);
                _laneYMin[s] = chYMin;
                _laneYSpan[s] = chYSpan;

                var step = ComputeNiceStep(chYSpan, 2);
                _laneTopLabels[s].Update(FormatNiceAxisValue(chYMax, step), 9.0, labelBrush);
                _laneMidLabels[s].Update(FormatNiceAxisValue(chYMin + chYSpan * 0.5, step), 9.0, labelBrush);
                _laneBotLabels[s].Update(FormatNiceAxisValue(chYMin, step), 9.0, labelBrush);
                _laneHeaderLabels[s].Update(series.Name, 9.5, headerBrush, MonoBoldTypeface);
            }
        }

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            var series = _seriesPool[s];
            if ((s < 32 && ((hiddenMask >> s) & 1u) != 0) || series.Count < 2)
            {
                _cachedGeometries[s] = null;
                _cachedFillGeometries[s] = null;
                continue;
            }

            double yBaseline;
            if (stacked && _channelToLane[s] >= 0)
            {
                var lr = _laneRects[_channelToLane[s]];
                yBaseline = (_laneYMin[s] < 0 && _laneYMin[s] + _laneYSpan[s] > 0)
                    ? LaneYToScreen(s, 0.0, lr)
                    : lr.Bottom;
            }
            else
            {
                yBaseline = (yMin < 0 && yMax > 0)
                    ? DataYToScreen(0.0, plotH)
                    : PadTop + plotH;
            }

            var geom = new StreamGeometry();
            StreamGeometry? fillGeom = showAreaFill ? new StreamGeometry() : null;
            var isStackedMode = stacked && _visibleLaneCount > 0;
            using (var ctx = geom.Open())
            using (var fctx = fillGeom?.Open())
            {
                var x0 = DataXToScreen(series.XBuffer[0], series.TimestampBuffer[0], plotW, xSpan);
                var y0 = ChannelYToScreen(s, series.Buffer[0], plotH, isStackedMode);
                ctx.BeginFigure(new Point(x0, y0), false);
                if (fctx is not null)
                {
                    fctx.BeginFigure(new Point(x0, yBaseline), true);
                    fctx.LineTo(new Point(x0, y0));
                }

                var lastX = x0;
                var prevY = y0;
                for (var i = 1; i < series.Count; i++)
                {
                    var x = DataXToScreen(series.XBuffer[i], series.TimestampBuffer[i], plotW, xSpan);
                    var y = ChannelYToScreen(s, series.Buffer[i], plotH, isStackedMode);
                    if (stepLine)
                    {
                        var corner = new Point(x, prevY);
                        ctx.LineTo(corner);
                        fctx?.LineTo(corner);
                    }

                    var pt = new Point(x, y);
                    ctx.LineTo(pt);
                    fctx?.LineTo(pt);
                    lastX = x;
                    prevY = y;
                }

                ctx.EndFigure(false);
                if (fctx is not null)
                {
                    fctx.LineTo(new Point(lastX, yBaseline));
                    fctx.EndFigure(true);
                }
            }

            _cachedGeometries[s] = geom;
            _cachedFillGeometries[s] = fillGeom;
        }
    }

    private double ChannelYToScreen(int channelIndex, double dataY, double plotH, bool stacked)
    {
        if (stacked && channelIndex >= 0 && channelIndex < _channelToLane.Length)
        {
            var lane = _channelToLane[channelIndex];
            if (lane >= 0 && lane < _visibleLaneCount)
            {
                return LaneYToScreen(channelIndex, dataY, _laneRects[lane]);
            }
        }

        return DataYToScreen(dataY, plotH);
    }

    private double LaneYToScreen(int channelIndex, double dataY, Rect laneRect)
    {
        var normalized = (dataY - _laneYMin[channelIndex]) / Math.Max(1e-9, _laneYSpan[channelIndex]);
        if (double.IsNaN(normalized)) normalized = dataY < 0 ? -1 : 2;
        return laneRect.Top + (1.0 - Math.Clamp(normalized, -1024, 1024)) * laneRect.Height;
    }

    private bool TryScreenYToDataY(double screenY, double plotH, bool stacked, out double dataY)
    {
        if (stacked)
        {
            for (var lane = 0; lane < _visibleLaneCount; lane++)
            {
                var lr = _laneRects[lane];
                if (screenY >= lr.Top && screenY <= lr.Bottom)
                {
                    var s = _visibleChannels[lane];
                    dataY = _laneYMin[s] + (1.0 - (screenY - lr.Top) / Math.Max(1.0, lr.Height)) * _laneYSpan[s];
                    return true;
                }
            }

            dataY = 0;
            return false;
        }

        dataY = _renderedYMin + (1.0 - (screenY - PadTop) / Math.Max(1.0, plotH)) * _renderedYSpan;
        return true;
    }

    private void DrawRightEdgeValueTags(
        DrawingContext context,
        Rect plotRect,
        double plotW,
        double plotH,
        double xSpan,
        uint hiddenMask,
        bool dark,
        bool stacked,
        bool hoverInPlot,
        double crosshairX,
        IBrush[] paletteBrushes,
        bool allowLiveTextRebuild,
        ref bool liveTextUpdated,
        ref bool liveTextSkipped)
    {
        var tagBg = dark ? DarkRightTagBg : LightRightTagBg;
        var tagBorders = dark ? DarkTagBorderPens : LightTagBorderPens;
        Span<int> tagChannels = stackalloc int[PlotDataBuffer.MaxChannels];
        Span<double> tagY = stackalloc double[PlotDataBuffer.MaxChannels];
        Span<double> tagW = stackalloc double[PlotDataBuffer.MaxChannels];
        Span<double> tagH = stackalloc double[PlotDataBuffer.MaxChannels];
        var tagCount = 0;

        for (var s = 0; s < _cachedChannelCount; s++)
        {
            if (s < 32 && ((hiddenMask >> s) & 1u) != 0) continue;
            var series = _seriesPool[s];
            if (series.Count <= 0) continue;
            var last = series.Count - 1;
            var lx = DataXToScreen(series.XBuffer[last], series.TimestampBuffer[last], plotW, xSpan);
            if (lx < PadLeft || lx > PadLeft + plotW + 2) continue;

            var brush = paletteBrushes[s % paletteBrushes.Length];
            var lastVal = series.Buffer[last];
            TextLayout lbl;
            if (!allowLiveTextRebuild
                && _rightEdgeHasValue[s]
                && _rightEdgeLabels[s].Layout is { } cachedLbl
                && ReferenceEquals(_rightEdgeLabels[s].Brush, brush))
            {
                if (_rightEdgeLastValues[s] != lastVal)
                {
                    liveTextSkipped = true;
                }
                lbl = cachedLbl;
            }
            else
            {
                var changed = !_rightEdgeHasValue[s] || _rightEdgeLastValues[s] != lastVal;
                lbl = _rightEdgeLabels[s].Update(FormatCompactHudNumber(lastVal), 9.5, brush, MonoBoldTypeface);
                _rightEdgeLastValues[s] = lastVal;
                _rightEdgeHasValue[s] = true;
                if (changed)
                {
                    liveTextUpdated = true;
                }
            }
            var w = lbl.Width + 10;
            var h = Math.Max(15.0, lbl.Height + 3.0);
            if (hoverInPlot && crosshairX > plotRect.Right - w - 34) continue;

            var y = ChannelYToScreen(s, series.Buffer[last], plotH, stacked);
            if (stacked && _channelToLane[s] >= 0)
            {
                var lr = _laneRects[_channelToLane[s]];
                y = Math.Clamp(y, lr.Top + h * 0.5 + 2, Math.Max(lr.Top + h * 0.5 + 2, lr.Bottom - h * 0.5 - 2));
            }
            else
            {
                y = Math.Clamp(y, plotRect.Top + h * 0.5 + 2, Math.Max(plotRect.Top + h * 0.5 + 2, plotRect.Bottom - h * 0.5 - 2));
            }

            tagChannels[tagCount] = s;
            tagY[tagCount] = y;
            tagW[tagCount] = w;
            tagH[tagCount] = h;
            tagCount++;
        }

        if (tagCount == 0) return;

        // Vertical collision-avoidance nudging in Overlay mode
        if (!stacked && tagCount > 1)
        {
            // Insertion sort by target Y (top to bottom)
            for (var i = 1; i < tagCount; i++)
            {
                var kc = tagChannels[i];
                var ky = tagY[i];
                var kw = tagW[i];
                var kh = tagH[i];
                var j = i - 1;
                while (j >= 0 && tagY[j] > ky)
                {
                    tagChannels[j + 1] = tagChannels[j];
                    tagY[j + 1] = tagY[j];
                    tagW[j + 1] = tagW[j];
                    tagH[j + 1] = tagH[j];
                    j--;
                }
                tagChannels[j + 1] = kc;
                tagY[j + 1] = ky;
                tagW[j + 1] = kw;
                tagH[j + 1] = kh;
            }

            const double minGap = 18.0;
            for (var i = 1; i < tagCount; i++)
            {
                if (tagY[i] - tagY[i - 1] < minGap) tagY[i] = tagY[i - 1] + minGap;
            }
            var maxCenter = plotRect.Bottom - 10.0;
            if (tagY[tagCount - 1] > maxCenter)
            {
                tagY[tagCount - 1] = maxCenter;
                for (var i = tagCount - 2; i >= 0; i--)
                {
                    if (tagY[i + 1] - tagY[i] < minGap) tagY[i] = tagY[i + 1] - minGap;
                }
            }
        }

        for (var i = 0; i < tagCount; i++)
        {
            var s = tagChannels[i];
            var lbl = _rightEdgeLabels[s].Layout!;
            var w = tagW[i];
            var h = tagH[i];
            var rect = new Rect(plotRect.Right - w - 8, tagY[i] - h * 0.5, w, h);
            context.FillRectangle(tagBg, rect, 4f);
            context.DrawRectangle(null, tagBorders[s % tagBorders.Length], rect, 4.0, 4.0);
            lbl.Draw(context, new Point(rect.X + 5, rect.Y + (h - lbl.Height) * 0.5));
        }
    }

    private void DrawTimelineScrubber(DrawingContext context, double plotW, double plotH, bool dark)
    {
        var trackY = PadTop + plotH + 22.0;
        const double trackH = 8.0;
        _scrubberTrackRect = new Rect(PadLeft, trackY, plotW, trackH);

        var maxX = Math.Max(1e-9, _cachedAxisMaxX);
        var startFrac = Math.Clamp(_renderedXStart / maxX, 0.0, 1.0);
        var endFrac = Math.Clamp(_renderedXEnd / maxX, startFrac, 1.0);
        var thumbW = Math.Clamp((endFrac - startFrac) * plotW, 20.0, plotW);
        var thumbX = PadLeft + Math.Clamp(startFrac * plotW, 0.0, Math.Max(0.0, plotW - thumbW));
        _scrubberThumbRect = new Rect(thumbX, trackY + 1, thumbW, trackH - 2);

        context.FillRectangle(dark ? DarkScrubberTrackBg : LightScrubberTrackBg, _scrubberTrackRect, 4f);
        context.DrawRectangle(null, dark ? DarkScrubberTrackBorder : LightScrubberTrackBorder, _scrubberTrackRect, 4.0, 4.0);
        var thumbBrush = (_isDraggingScrubber || _isScrubberHovered)
            ? (dark ? DarkScrubberThumbHoverBg : LightScrubberThumbHoverBg)
            : (dark ? DarkScrubberThumbBg : LightScrubberThumbBg);
        context.FillRectangle(thumbBrush, _scrubberThumbRect, 3f);
    }

    private void ApplyScrubberDrag(double pointerX)
    {
        if (_buffer is null || _scrubberTrackRect.Width <= 0) return;
        var axis = _buffer.GetAxisRange(MaxPoints, IsTimeAxis);
        var maxX = (double)axis.End;
        if (maxX <= 0) return;

        var curStart = _autoFitX ? GetAutoFitStart(axis) : _viewXStart;
        var curEnd = _autoFitX ? maxX : _viewXEnd;
        var span = Math.Clamp(curEnd - curStart, 1.0, maxX);
        if (span >= maxX - 1e-4) return;

        var rawFrac = (pointerX - _scrubberTrackRect.X) / _scrubberTrackRect.Width - _scrubberDragOffsetFrac;
        var maxStartFrac = Math.Max(0.0, 1.0 - span / maxX);
        var clampedFrac = Math.Clamp(rawFrac, 0.0, maxStartFrac);
        var nextStart = clampedFrac * maxX;
        var nextEnd = nextStart + span;
        ClampXRange(ref nextStart, ref nextEnd, maxX);

        _autoFitX = false;
        _showAllHistory = false;
        _autoFollowX = nextEnd >= maxX - Math.Max(0.5, span * 0.015);
        _viewXStart = nextStart;
        _viewXEnd = nextEnd;
        _viewportDirty = true;
        InvalidateVisual();
    }

    private static readonly double[] CanonicalTimeStepSeconds =
    [
        0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.25, 0.5,
        1.0, 2.0, 5.0, 10.0, 15.0, 30.0, 60.0, 120.0, 300.0, 600.0, 900.0, 1800.0, 3600.0,
    ];

    internal static double ComputeNiceStep(double span, int targetTicks)
    {
        if (!double.IsFinite(span) || span <= 0) return 1.0;
        var rawStep = span / Math.Max(1, targetTicks);
        var exp = Math.Floor(Math.Log10(rawStep));
        var mag = Math.Pow(10.0, exp);
        if (!double.IsFinite(mag) || mag <= 0) return rawStep;
        var norm = rawStep / mag;
        var nice = norm switch
        {
            <= 1.2 => 1.0,
            <= 2.2 => 2.0,
            <= 3.0 => 2.5,
            <= 6.5 => 5.0,
            _ => 10.0,
        };
        return nice * mag;
    }

    private static readonly string[] AxisDecimalFormats = ["0", "0.#", "0.##", "0.###", "0.####", "0.#####", "0.######"];
    private static readonly long LocalOffsetRefreshIntervalTicks = Stopwatch.Frequency * 60;
    private static long _cachedLocalOffsetTicks;
    private static long _cachedLocalOffsetAtStopwatchTicks;

    private static long GetLocalOffsetTicks()
    {
        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _cachedLocalOffsetAtStopwatchTicks);
        if (last != 0 && Math.Abs(now - last) < LocalOffsetRefreshIntervalTicks)
        {
            return Volatile.Read(ref _cachedLocalOffsetTicks);
        }

        var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).Ticks;
        Volatile.Write(ref _cachedLocalOffsetTicks, offset);
        Volatile.Write(ref _cachedLocalOffsetAtStopwatchTicks, now);
        return offset;
    }

    internal static string FormatNiceAxisValue(double value, double step)
    {
        if (Math.Abs(value) < step * 1e-6) value = 0.0;
        var abs = Math.Abs(value);
        if (abs > 0 && (abs >= 1e6 || abs < 1e-4))
        {
            return value.ToString("G4", CultureInfo.InvariantCulture);
        }

        var decimals = step >= 1.0 ? 0 : Math.Clamp((int)Math.Ceiling(-Math.Log10(step) - 1e-9), 0, 6);
        return value.ToString(AxisDecimalFormats[decimals], CultureInfo.InvariantCulture);
    }

    private static string FormatCompactHudNumber(double value) =>
        double.IsFinite(value) ? value.ToString("G5", CultureInfo.InvariantCulture) : "—";

    private void RebuildNiceYTicks(double yMin, double yMax, double ySpan, double plotH, IBrush labelBrush)
    {
        var targetTicks = Math.Clamp((int)(plotH / 62.0), 3, 7);
        var step = ComputeNiceStep(ySpan, targetTicks);
        var count = 0;
        if (double.IsFinite(step) && step > 0)
        {
            var last = Math.Floor(yMax / step + 1e-9) * step;
            for (var v = last; v >= yMin - step * 1e-6 && count < MaxAxisTicks; v -= step)
            {
                var clean = Math.Abs(v) < step * 1e-6 ? 0.0 : v;
                _yTickValues[count] = clean;
                _cachedYLabels[count].Update(FormatNiceAxisValue(clean, step), 9.5, labelBrush);
                count++;
            }
        }

        if (count < 2)
        {
            count = 0;
            for (var g = 0; g <= 4; g++)
            {
                var val = yMax - (g / 4.0) * ySpan;
                _yTickValues[count] = val;
                _cachedYLabels[count].Update(val.ToString("G5", CultureInfo.InvariantCulture), 9.5, labelBrush);
                count++;
            }
        }

        _yTickCount = count;
    }

    private static long CeilToMultiple(long value, long step)
    {
        if (step <= 1) return value;
        var rem = value % step;
        if (rem == 0) return value;
        return value > 0 ? value + (step - rem) : value - rem;
    }

    private void RebuildNiceXTicks(int latestTotal, double xSpan, double plotW, IBrush labelBrush)
    {
        var targetTicks = Math.Clamp((int)(plotW / 86.0), 3, 8);
        var count = 0;

        if (latestTotal <= 1)
        {
            _xTickValues[0] = 0.0;
            _xTickTicks[0] = _renderedTimestampStartTicks;
            _cachedXLabels[0].Update(
                XAxisMode == "Samples" ? "#0" : FormatCompactAxisTimestamp(_renderedTimestampStartTicks, TimeSpan.TicksPerSecond),
                9.5,
                labelBrush);
            _xTickCount = 1;
            return;
        }

        if (XAxisMode == "Samples")
        {
            var step = Math.Max(1.0, Math.Round(ComputeNiceStep(xSpan, targetTicks)));
            var first = Math.Ceiling(_renderedXStart / step - 1e-9) * step;
            for (var v = first; v <= _renderedXEnd + 1e-6 && count < MaxAxisTicks; v += step)
            {
                _xTickValues[count] = v;
                _xTickTicks[count] = 0;
                _cachedXLabels[count].Update(FormatSampleTick(v), 9.5, labelBrush);
                count++;
            }
        }
        else
        {
            var spanTicks = Math.Max(1L, _renderedTimestampEndTicks - _renderedTimestampStartTicks);
            var spanSec = spanTicks / (double)TimeSpan.TicksPerSecond;
            var rawSec = spanSec / Math.Max(1, targetTicks);
            var stepSec = ComputeNiceStep(spanSec, targetTicks);
            for (var i = 0; i < CanonicalTimeStepSeconds.Length; i++)
            {
                if (CanonicalTimeStepSeconds[i] >= rawSec * 0.8)
                {
                    stepSec = CanonicalTimeStepSeconds[i];
                    break;
                }
            }

            var stepTicks = Math.Max(1L, (long)Math.Round(stepSec * TimeSpan.TicksPerSecond));
            if (XAxisMode == "RelativeTime")
            {
                var relStart = _renderedTimestampStartTicks - _timestampOrigin;
                var relEnd = _renderedTimestampEndTicks - _timestampOrigin;
                var firstRel = CeilToMultiple(relStart, stepTicks);
                for (var rel = firstRel; rel <= relEnd + stepTicks / 1000 && count < MaxAxisTicks; rel += stepTicks)
                {
                    var utc = _timestampOrigin + rel;
                    _xTickValues[count] = rel;
                    _xTickTicks[count] = utc;
                    _cachedXLabels[count].Update(FormatCompactAxisTimestamp(utc, stepTicks), 9.5, labelBrush);
                    count++;
                }
            }
            else
            {
                var offsetTicks = GetLocalOffsetTicks();
                var localStart = _renderedTimestampStartTicks + offsetTicks;
                var localEnd = _renderedTimestampEndTicks + offsetTicks;
                var firstLocal = CeilToMultiple(localStart, stepTicks);
                for (var loc = firstLocal; loc <= localEnd + stepTicks / 1000 && count < MaxAxisTicks; loc += stepTicks)
                {
                    var utc = loc - offsetTicks;
                    _xTickValues[count] = utc - _timestampOrigin;
                    _xTickTicks[count] = utc;
                    _cachedXLabels[count].Update(FormatCompactAxisTimestamp(utc, stepTicks), 9.5, labelBrush);
                    count++;
                }
            }
        }

        if (count < 2)
        {
            count = 0;
            for (var g = 0; g <= 4; g++)
            {
                var sampleVal = _renderedXStart + (g / 4.0) * xSpan;
                var utc = _renderedTimestampStartTicks + (long)((_renderedTimestampEndTicks - _renderedTimestampStartTicks) * (g / 4.0));
                _xTickValues[count] = sampleVal;
                _xTickTicks[count] = utc;
                _cachedXLabels[count].Update(
                    XAxisMode == "Samples" ? FormatSampleTick(sampleVal) : FormatCompactAxisTimestamp(utc, TimeSpan.TicksPerMillisecond),
                    9.5,
                    labelBrush);
                count++;
            }
        }

        _xTickCount = count;
    }

    private string FormatCompactAxisTimestamp(long utcTicks, long stepTicks)
    {
        if (XAxisMode == "RelativeTime")
        {
            var elapsed = TimeSpan.FromTicks(Math.Max(0, utcTicks - _timestampOrigin));
            if (elapsed.TotalMinutes >= 1)
            {
                return stepTicks >= TimeSpan.TicksPerSecond
                    ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                    : $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}";
            }

            if (stepTicks < TimeSpan.TicksPerSecond / 10 && elapsed.TotalSeconds < 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalMilliseconds:0.##}ms");
            }

            var secStep = stepTicks / (double)TimeSpan.TicksPerSecond;
            return $"{FormatNiceAxisValue(elapsed.TotalSeconds, secStep)}s";
        }

        var local = new DateTimeOffset(utcTicks, TimeSpan.Zero).ToLocalTime();
        return stepTicks >= TimeSpan.TicksPerSecond
            ? local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : local.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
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

    private void EmitCursorReadout(PlotCursorReadout? readout)
    {
        if (AreCursorReadoutsEqual(readout, _lastEmittedCursor))
        {
            _pendingCursor = null;
            return;
        }

        _pendingCursor = readout;
        if (_cursorPosted)
        {
            return;
        }

        _cursorPosted = true;
        Dispatcher.UIThread.Post(PublishCursorReadout);
    }

    private void PublishCursorReadout()
    {
        _cursorPosted = false;
        var next = _pendingCursor;
        _pendingCursor = null;
        if (AreCursorReadoutsEqual(next, _lastEmittedCursor)) return;
        _lastEmittedCursor = next;
        CursorReadoutChanged?.Invoke(this, next);
    }

    private static bool AreCursorReadoutsEqual(PlotCursorReadout? a, PlotCursorReadout? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.SampleIndexA != b.SampleIndexA
            || a.SampleIndexB != b.SampleIndexB
            || a.PositionLabelA != b.PositionLabelA
            || a.PositionLabelB != b.PositionLabelB
            || a.DeltaSeconds != b.DeltaSeconds
            || a.Channels.Count != b.Channels.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Channels.Count; i++)
        {
            if (a.Channels[i] != b.Channels[i]) return false;
        }

        return true;
    }
}
