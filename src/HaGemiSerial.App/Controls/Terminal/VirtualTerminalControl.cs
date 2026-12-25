using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Terminal;

namespace HaGemiSerial.App.Controls;

public readonly record struct TerminalViewportMetrics(
    int TotalLines,
    int VisibleLines,
    int ScrollOffsetRow,
    bool IsAtBottom);

/// <summary>
/// High-throughput Skia GPU custom-drawn virtualized terminal control.
/// Renders ONLY visible rows (~30–60 lines per frame) directly from SlabRingBuffer or Vt100ScreenBuffer.
/// Modularized across Core, Rendering, Input, and Search partial files.
/// </summary>
public sealed partial class VirtualTerminalControl : Control
{
    private static readonly DateTime AnchorUtc = DateTime.UtcNow;
    private static readonly long AnchorTicks = Stopwatch.GetTimestamp();
    private static readonly double TicksPerStopwatchTick = TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency;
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

    // UI-thread reusable scratch buffers (zero per-frame / per-row allocations on hot paths)
    private readonly byte[] _copyScratch = new byte[8192];
    private readonly List<AnsiSegment> _ansiScratch = new(16);
    private readonly StringBuilder _ansiPlainScratch = new(256);
    private readonly StringBuilder _bodySanitizeScratch = new(256);
    private readonly StringBuilder _vtRunScratch = new(128);
    private readonly record struct RenderedRowSpan(int Row, double TopY, double BottomY);

    private readonly List<TerminalCell[]> _vtSnapshot = [];
    private readonly List<RenderedRowSpan> _renderedRows = new(64);
    private readonly Dictionary<string, SolidColorBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);

    private SlabRingBuffer? _ringBuffer;
    private HighlightEngine? _highlightEngine;
    private Vt100ScreenBuffer? _terminalScreen;
    private (int Cols, int Rows) _lastVtSize;
    private long _clearVersion;
    private readonly record struct TerminalStyle(string Font, double Size, string Background, string Rx,
        string Tx, string System, bool Dark, string? Timestamp, string? RxMark, string? TxMark);
    private TerminalStyle? _appliedStyle;
    private int _styleVersion;
    private int _displayVersion;
    private long _lastVtVersion = -1;
    private long _vtScreenGeneration;
    private long _lastRenderedVersion = -1;
    private long _lastHighlightRulesVersion = -1;
    private long _lastChannelRulesVersion = -1;
    private long _lastObservedFirstSeq = -1;
    private long _lastObservedVtBaseIndex = -1;
    private TerminalViewportMetrics? _lastEmittedViewport;
    private int _frozenLineCount;
    private long _frozenFirstSeq;
    private bool _isPaused;
    private bool _autoScroll = true;
    private int _scrollOffsetRow;

    // Appearance & mode flags (all zero-rebuild instant switches)
    private bool _isHexMode;
    private bool _showTimestamp = true;
    private string _timestampFormat = "hmsms";
    private string _timestampCustomTemplate = "%h:%m:%s.%f";
    private string _encodingName = "utf8";
    private Encoding _encoding = Encoding.UTF8;
    private bool _enableAnsiColors = true;
    private bool _showGapMarker = true;
    private bool _showFramingReason = true;
    private bool _showDeltaTime;
    private bool _wordWrap;
    private bool _filterOnlyMatching;
    private bool _showTxInRx = true;
    private string _txMark = "»";
    private string _rxMark = "«";
    private string _txMarkWithSpace = "» ";
    private string _rxMarkWithSpace = "« ";
    private const string SysMarkWithSpace = "• ";
    private bool _isLineMode = true;
    private bool _isInteractiveTerminalMode;
    private FontFamily _terminalFontFamily = new("Cascadia Mono, Consolas, Courier New");
    private double _terminalFontSize = 13.0;
    private double _lineHeight = 20.0;
    private double _charWidth = 7.8;
    private bool _metricsDirty = true;

    private IBrush _bgBrush = new SolidColorBrush(Color.Parse("#1E1E1E"));
    private IBrush _rxBrush = new SolidColorBrush(Color.Parse("#E7E7E7"));
    private IBrush _rxHexBrush = new SolidColorBrush(Color.Parse("#4EC9B0"));
    private IBrush _txBrush = new SolidColorBrush(Color.Parse("#569CD6"));
    private IBrush _txRowTintBrush = new SolidColorBrush(Color.FromArgb(16, 86, 156, 214));
    private IBrush _sysBrush = new SolidColorBrush(Color.Parse("#8F8F8F"));
    private IBrush _gutterBrush = new SolidColorBrush(Color.Parse("#606060"));
    private IBrush _timestampBrush = new SolidColorBrush(Color.Parse("#6A9955"));
    private IBrush _rxMarkBrush = new SolidColorBrush(Color.Parse("#8F8F8F"));
    private IBrush _txMarkBrush = new SolidColorBrush(Color.Parse("#569CD6"));
    private IBrush _selectionBrush = new SolidColorBrush(Color.FromArgb(95, 0, 122, 204));
    private IBrush _searchMatchBrush = new SolidColorBrush(Color.FromArgb(80, 255, 200, 0));
    private IBrush _activeSearchMatchBrush = new SolidColorBrush(Color.FromArgb(145, 255, 140, 0));
    private Pen _cursorOutlinePen = new(new SolidColorBrush(Color.Parse("#569CD6")), 1.2);
    private Typeface _cachedRegularTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
    private Typeface _cachedBoldTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
    private string _emptyStateHint = string.Empty;

    private const double LeftPadding = 7.0;
    private const double TopPadding = 2.0;
    private const double BottomPadding = 2.0;

    public VirtualTerminalControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
    }

    public event EventHandler<TerminalViewportMetrics>? ViewportChanged;
    public event EventHandler<double>? FontSizeZoomed;
    public event EventHandler<int>? TextCopied;
    public event EventHandler<byte[]>? TerminalInputBytes;
    public event EventHandler? TerminalPasteRequested;
    public event EventHandler<string?>? SelectionSummaryChanged;
    public event EventHandler<bool>? SelectionDraggingChanged;

    public bool IsInteractiveTerminalMode
    {
        get => _isInteractiveTerminalMode;
        set
        {
            if (_isInteractiveTerminalMode != value)
            {
                _isInteractiveTerminalMode = value;
                ResetViewport();
            }
        }
    }

    public static readonly StyledProperty<string> EmptyStateHintProperty =
        AvaloniaProperty.Register<VirtualTerminalControl, string>(nameof(EmptyStateHint), string.Empty);

    public string EmptyStateHint
    {
        get => GetValue(EmptyStateHintProperty);
        set => SetValue(EmptyStateHintProperty, value);
    }

    public bool IsHexMode
    {
        get => _isHexMode;
        set { if (_isHexMode != value) { _isHexMode = value; _displayVersion++; InvalidateVisual(); } }
    }

    public bool ShowTimestamp
    {
        get => _showTimestamp;
        set { if (_showTimestamp != value) { _showTimestamp = value; _displayVersion++; InvalidateVisual(); } }
    }

    public bool IsLineMode
    {
        get => _isLineMode;
        set { if (_isLineMode != value) { _isLineMode = value; _displayVersion++; InvalidateVisual(); } }
    }

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (_isPaused == value) return;

            _isPaused = value;
            _displayVersion++;
            if (value && _ringBuffer is not null)
            {
                var st = _ringBuffer.GetStats();
                _frozenLineCount = st.Count;
                _frozenFirstSeq = st.FirstSequenceId;
            }
            else if (!value && _autoScroll)
            {
                JumpToBottom();
            }

            InvalidateVisual();
            RaiseViewportChanged();
        }
    }

    public void ApplyDisplayOptions(
        string encodingName,
        bool enableAnsiColors,
        bool showTimestamp,
        string timestampFormat,
        string timestampCustomTemplate,
        bool showGapMarker,
        bool filterOnlyMatching,
        bool showTxInRx,
        string txMark,
        string rxMark,
        bool showDeltaTime = false,
        bool wordWrap = false,
        bool showFramingReason = true)
    {
        if (_encodingName == encodingName && _enableAnsiColors == enableAnsiColors && _showTimestamp == showTimestamp
            && _timestampFormat == timestampFormat && _timestampCustomTemplate == timestampCustomTemplate
            && _showGapMarker == showGapMarker && _filterOnlyMatching == filterOnlyMatching && _showTxInRx == showTxInRx
            && _txMark == txMark && _rxMark == rxMark && _showDeltaTime == showDeltaTime && _wordWrap == wordWrap
            && _showFramingReason == showFramingReason) return;

        var filteringChanged = _filterOnlyMatching != filterOnlyMatching || _showTxInRx != showTxInRx;
        _displayVersion++;
        _encodingName = encodingName ?? "utf8";
        _encoding = TimestampFormatter.ResolveEncoding(_encodingName);
        _enableAnsiColors = enableAnsiColors;
        _showTimestamp = showTimestamp;
        _timestampFormat = timestampFormat ?? "hmsms";
        _timestampCustomTemplate = timestampCustomTemplate ?? "%h:%m:%s.%f";
        _showGapMarker = showGapMarker;
        _showFramingReason = showFramingReason;
        _showDeltaTime = showDeltaTime;
        _wordWrap = wordWrap;
        _filterOnlyMatching = filterOnlyMatching;
        _showTxInRx = showTxInRx;
        _txMark = txMark ?? string.Empty;
        _rxMark = rxMark ?? string.Empty;
        _txMarkWithSpace = _txMark.Length > 0 ? _txMark + " " : string.Empty;
        _rxMarkWithSpace = _rxMark.Length > 0 ? _rxMark + " " : string.Empty;
        if (filteringChanged)
        {
            ResetFilterCache();
            var total = GetEffectiveTotalLines();
            var visible = GetVisibleLineCount();
            var maxOffset = Math.Max(0, total - visible);
            _scrollOffsetRow = _autoScroll ? maxOffset : Math.Min(_scrollOffsetRow, maxOffset);
            RaiseViewportChanged(total, visible);
        }
        InvalidateVisual();
    }

    public void Attach(SlabRingBuffer? ringBuffer, HighlightEngine? highlightEngine, Vt100ScreenBuffer? terminalScreen = null,
        bool? interactive = null)
    {
        _ringBuffer = ringBuffer;
        _clearVersion = ringBuffer?.ClearVersion ?? 0;
        if (_isPaused)
        {
            var stats = ringBuffer?.GetStats() ?? default;
            _frozenFirstSeq = stats.FirstSequenceId;
            _frozenLineCount = stats.Count;
        }
        _highlightEngine = highlightEngine;
        _terminalScreen = terminalScreen;
        if (interactive.HasValue) _isInteractiveTerminalMode = interactive.Value;
        ResetViewport();
    }

    private void ResetViewport()
    {
        _lastVtSize = default;
        _lastRenderedVersion = -1;
        _lastHighlightRulesVersion = -1;
        _lastChannelRulesVersion = -1;
        _lastObservedFirstSeq = -1;
        _lastObservedVtBaseIndex = -1;
        _lastVtVersion = -1;
        _vtScreenGeneration = _terminalScreen?.ScreenGeneration ?? 0;
        _lastEmittedViewport = null;
        _vtSnapshot.Clear();
        ClearViewportState();
        SyncVtScreenSize();
        RefreshFromBuffer(force: true);
    }

    private void ClearViewportState()
    {
        _displayVersion++;
        ResetFilterCache();
        ReleaseLayouts();
        CancelAndDisposeSearchCts();
        _autoScroll = true;
        _scrollOffsetRow = 0;
        _lastObservedVtBaseIndex = -1;
        _renderedRows.Clear();
        _searchMatches.Clear();
        _searchQuery = string.Empty;
        _currentSearchMatchIdx = -1;
        ClearSelection();
    }

    public void ApplyStyle(
        string fontFamily,
        double fontSize,
        string bgHex,
        string rxHex,
        string txHex,
        string sysHex,
        bool isDark,
        string? timestampHex = null,
        string? rxMarkHex = null,
        string? txMarkHex = null)
    {
        var style = new TerminalStyle(fontFamily, Math.Clamp(fontSize, 8.0, 32.0), bgHex, rxHex, txHex, sysHex,
            isDark, timestampHex, rxMarkHex, txMarkHex);
        if (_appliedStyle == style && Math.Abs(_terminalFontSize - style.Size) < 0.01)
        {
            // Rule changes also arrive through ThemeUpdated. Repaint without replacing unchanged font metrics.
            if (IsRowFilteringActive)
            {
                var total = GetEffectiveTotalLines();
                var visible = GetVisibleLineCount();
                var maxOffset = Math.Max(0, total - visible);
                _scrollOffsetRow = _autoScroll ? maxOffset : Math.Min(_scrollOffsetRow, maxOffset);
                RaiseViewportChanged(total, visible);
            }
            InvalidateVisual();
            return;
        }
        if (_appliedStyle is { } prevStyle
            && prevStyle with { Size = style.Size } == style
            && Math.Abs(_terminalFontSize - style.Size) < 0.01)
        {
            // Ctrl+Wheel / ResetFontSize already updated _terminalFontSize and rebuilt metrics.
            _appliedStyle = style;
            return;
        }
        _appliedStyle = style;
        _terminalFontFamily = Services.ThemeService.ResolveTerminalFontFamily(fontFamily);
        _cachedRegularTypeface = new Typeface(_terminalFontFamily, FontStyle.Normal, FontWeight.Normal);
        _cachedBoldTypeface = new Typeface(_terminalFontFamily, FontStyle.Normal, FontWeight.Bold);
        _terminalFontSize = style.Size;
        _metricsDirty = true;

        _bgBrush = GetCachedBrush(bgHex, isDark ? "#1E1E1E" : "#FFFFFF");
        _rxBrush = GetAdaptiveBrush(rxHex, isDark ? "#E7E7E7" : "#1F2328", isDark, darkDefaultHex: "#E7E7E7");
        _rxHexBrush = GetCachedBrush(isDark ? "#4EC9B0" : "#0B7A75", "#4EC9B0");
        _txBrush = GetAdaptiveBrush(txHex, isDark ? "#569CD6" : "#005A9E", isDark, darkDefaultHex: "#569CD6");
        _txRowTintBrush = isDark
            ? new SolidColorBrush(Color.FromArgb(16, 86, 156, 214))
            : new SolidColorBrush(Color.FromArgb(18, 37, 99, 217));
        _selectionBrush = isDark
            ? new SolidColorBrush(Color.FromArgb(95, 47, 111, 237))
            : new SolidColorBrush(Color.FromArgb(72, 37, 99, 217));
        _searchMatchBrush = isDark
            ? new SolidColorBrush(Color.FromArgb(80, 255, 200, 0))
            : new SolidColorBrush(Color.FromArgb(95, 250, 204, 21));
        _activeSearchMatchBrush = isDark
            ? new SolidColorBrush(Color.FromArgb(150, 255, 140, 0))
            : new SolidColorBrush(Color.FromArgb(155, 245, 158, 11));
        _cursorOutlinePen = new Pen(_txBrush, 1.2);
        _sysBrush = GetAdaptiveBrush(sysHex, isDark ? "#8F8F8F" : "#5C636A", isDark, darkDefaultHex: "#8F8F8F");
        _gutterBrush = GetCachedBrush(isDark ? "#5A5A5A" : "#6E7781", "#606060");
        _timestampBrush = GetAdaptiveBrush(timestampHex, isDark ? "#6A9955" : "#2D7A31", isDark, darkDefaultHex: "#6A9955");
        _rxMarkBrush = GetAdaptiveBrush(rxMarkHex, isDark ? "#8F8F8F" : "#5C636A", isDark, darkDefaultHex: "#8F8F8F");
        _txMarkBrush = GetAdaptiveBrush(txMarkHex, isDark ? "#569CD6" : "#005A9E", isDark, darkDefaultHex: "#569CD6");

        SyncVtScreenSize();
        InvalidateVisual();
    }

    private bool CheckBufferClear()
    {
        if (_ringBuffer is null || _isInteractiveTerminalMode) return false;
        var version = _ringBuffer.ClearVersion;
        if (_clearVersion == version) return false;
        _clearVersion = version;
        _frozenLineCount = 0;
        _lastObservedFirstSeq = -1;
        ClearViewportState();
        return true;
    }

    public void RefreshFromBuffer(bool force = false)
    {
        if (_ringBuffer is null && _terminalScreen is null) return;
        if (CheckBufferClear()) force = true;
        var hlVer = _highlightEngine?.Version ?? 0;
        var chVer = _channelRouter?.Version ?? 0;
        var rulesChanged = hlVer != _lastHighlightRulesVersion || chVer != _lastChannelRulesVersion;
        if (rulesChanged)
        {
            _lastHighlightRulesVersion = hlVer;
            _lastChannelRulesVersion = chVer;
            force = true;
        }
        if (_isPaused && !_isInteractiveTerminalMode && !force) return;

        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            var vtVer = _terminalScreen.Version;
            if (!force && vtVer == _lastVtVersion) return;
            _lastVtVersion = vtVer;
            var generation = _terminalScreen.ScreenGeneration;
            if (_vtScreenGeneration != generation)
            {
                _vtScreenGeneration = generation;
                ClearViewportState();
            }

            var (baseIdx, _) = _terminalScreen.GetHistoryRange();
            if (!_autoScroll && _lastObservedVtBaseIndex >= 0 && baseIdx > _lastObservedVtBaseIndex)
            {
                var evicted = baseIdx - _lastObservedVtBaseIndex;
                _scrollOffsetRow = (int)Math.Max(0, _scrollOffsetRow - evicted);
            }

            _lastObservedVtBaseIndex = baseIdx;
        }
        else if (_ringBuffer is not null)
        {
            var stats = _ringBuffer.GetStats();
            var ver = stats.Version;
            if (!force && ver == _lastRenderedVersion) return;
            _lastRenderedVersion = ver;

            // Keep the viewport pinned to the same frames when the ring buffer evicts old rows while scrolled up or selecting.
            if (!_isPaused && !IsRowFilteringActive && !_autoScroll
                && _lastObservedFirstSeq >= 0 && stats.FirstSequenceId > _lastObservedFirstSeq)
            {
                var evicted = stats.FirstSequenceId - _lastObservedFirstSeq;
                _scrollOffsetRow = (int)Math.Max(0, _scrollOffsetRow - evicted);
            }

            _lastObservedFirstSeq = stats.FirstSequenceId;
        }

        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);

        if (_autoScroll && !_isSelecting) _scrollOffsetRow = maxOffset;
        else if (_scrollOffsetRow > maxOffset) _scrollOffsetRow = maxOffset;

        InvalidateVisual();
        RaiseViewportChanged(total, visible);
    }

    public void SetScrollOffset(int row)
    {
        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);
        var clamped = Math.Clamp(row, 0, maxOffset);

        _scrollOffsetRow = clamped;
        _autoScroll = clamped >= maxOffset;
        InvalidateVisual();
        RaiseViewportChanged(total, visible);
    }

    public void JumpToBottom()
    {
        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        _scrollOffsetRow = Math.Max(0, total - visible);
        _autoScroll = true;
        InvalidateVisual();
        RaiseViewportChanged();
    }

    public void ResetFontSize(double defaultSize = 13.0)
    {
        _terminalFontSize = defaultSize;
        _metricsDirty = true;
        SyncVtScreenSize();
        InvalidateVisual();
        RaiseViewportChanged();
        FontSizeZoomed?.Invoke(this, defaultSize);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelAndDisposeSearchCts();
        ReleaseLayouts();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty && _isInteractiveTerminalMode)
        {
            InvalidateVisual();
        }
        else if (change.Property == EmptyStateHintProperty)
        {
            _emptyText?.Dispose();
            _emptyText = null;
            _emptyStateHint = change.NewValue as string ?? string.Empty;
            InvalidateVisual();
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var screenChanged = SyncVtScreenSize();
        var visible = GetVisibleLineCount();
        if (!screenChanged && _lastEmittedViewport?.VisibleLines == visible) return;

        var total = GetEffectiveTotalLines();
        var maxOffset = Math.Max(0, total - visible);
        _scrollOffsetRow = _autoScroll ? maxOffset : Math.Min(_scrollOffsetRow, maxOffset);
        InvalidateVisual();
        RaiseViewportChanged(total, visible);
    }

    private bool SyncVtScreenSize()
    {
        if (!_isInteractiveTerminalMode || _terminalScreen is null || Bounds.Width <= 40 || Bounds.Height <= 40) return false;

        EnsureFontMetrics();
        var cols = Math.Clamp((int)Math.Floor((Bounds.Width - LeftPadding * 2) / Math.Max(5.0, _charWidth)), 20, 400);
        var rows = Math.Clamp(GetVisibleLineCount(), 5, 200);
        if (_lastVtSize == (cols, rows)) return false;
        _terminalScreen.Resize(cols, rows);
        _lastVtSize = (cols, rows);
        return true;
    }

    private void ScrollToSequenceCentered(long targetSeq)
    {
        var visible = GetVisibleLineCount();
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            var (baseIdx, total) = _terminalScreen.GetHistoryRange();
            if (total <= 0) return;
            var targetRow = (int)Math.Clamp(targetSeq - baseIdx, 0, total - 1);
            SetScrollOffset(Math.Max(0, targetRow - visible / 2));
            return;
        }

        if (_ringBuffer is null) return;
        if (IsRowFilteringActive)
        {
            SyncFilterIndex(visible + 32, targetSeq);
            var idx = _filteredSeqs.BinarySearch(targetSeq);
            if (idx < 0) idx = ~idx;
            SetScrollOffset(Math.Max(0, idx - visible / 2));
            return;
        }

        var stats = _ringBuffer.GetStats();
        var displayFirstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
        var totalLines = _isPaused ? _frozenLineCount : stats.Count;
        if (totalLines <= 0) return;
        var row = (int)Math.Clamp(targetSeq - displayFirstSeq, 0, totalLines - 1);
        SetScrollOffset(Math.Max(0, row - visible / 2));
    }

    private int GetRawTotalLines()
    {
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            return _terminalScreen.GetTotalLineCount();
        }

        if (_ringBuffer is null) return 0;
        return _isPaused ? _frozenLineCount : _ringBuffer.GetStats().Count;
    }

    private int GetEffectiveTotalLines()
    {
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            return _terminalScreen.GetTotalLineCount();
        }

        if (_ringBuffer is null) return 0;
        if (IsRowFilteringActive)
        {
            var visible = Bounds.Height > 1 ? GetVisibleLineCount() : 40;
            SyncFilterIndex(visible + 32);
            return _filteredSeqs.Count;
        }

        return _isPaused ? _frozenLineCount : _ringBuffer.GetStats().Count;
    }

    private (int FirstRow, int LastRow, double StartY) ComputeViewportRows(int totalLines, int visibleLines, double viewportHeight)
    {
        var maxOffset = Math.Max(0, totalLines - visibleLines);
        if (_isInteractiveTerminalMode)
        {
            var first = _autoScroll ? maxOffset : Math.Min(_scrollOffsetRow, maxOffset);
            return (first, Math.Min(totalLines - 1, first + visibleLines - 1), TopPadding);
        }
        if (totalLines > visibleLines && (_autoScroll || (!_isSelecting && !HasNonEmptySelection && _scrollOffsetRow >= maxOffset)))
        {
            var rowsNeeded = (int)Math.Ceiling(Math.Max(_lineHeight, viewportHeight - BottomPadding) / _lineHeight);
            var firstRow = Math.Max(0, totalLines - rowsNeeded);
            var lastRow = totalLines - 1;
            var startY = Math.Floor(viewportHeight - BottomPadding - (lastRow - firstRow + 1) * _lineHeight);
            return (firstRow, lastRow, startY);
        }

        var topRow = Math.Clamp(_scrollOffsetRow, 0, Math.Max(0, totalLines - 1));
        var bottomRow = Math.Min(totalLines - 1, topRow + visibleLines + 1);
        return (topRow, bottomRow, TopPadding);
    }

    private int GetVisibleLineCount()
    {
        EnsureFontMetrics();
        var usable = Math.Max(_lineHeight, Bounds.Height - TopPadding - BottomPadding);
        return Math.Max(1, (int)Math.Floor(usable / _lineHeight));
    }

    private void EnsureFontMetrics()
    {
        if (!_metricsDirty) return;

        // All font paths (including Ctrl+wheel) converge here before the next draw.
        _styleVersion++;
        ReleaseLayouts();
        var probe = new FormattedText(
            "MMMMMMMMMM",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            _cachedRegularTypeface,
            _terminalFontSize,
            Brushes.White);

        _charWidth = Math.Max(5.0, probe.Width / 10.0);
        _lineHeight = Math.Max(15.0, Math.Ceiling(probe.Height + 2.5));
        _metricsDirty = false;
    }

    public static Color ResolveAdaptiveColor(string? hex, string themeFallbackHex, bool isDark, string darkDefaultHex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Color.Parse(themeFallbackHex);
        }

        var trimmed = hex.Trim();
        if (!isDark && string.Equals(trimmed, darkDefaultHex, StringComparison.OrdinalIgnoreCase))
        {
            return Color.Parse(themeFallbackHex);
        }

        return Color.TryParse(trimmed, out var parsed) ? parsed : Color.Parse(themeFallbackHex);
    }

    private SolidColorBrush GetAdaptiveBrush(string? hex, string themeFallbackHex, bool isDark, string darkDefaultHex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return GetCachedBrush(themeFallbackHex, themeFallbackHex);
        }

        var trimmed = hex.Trim();
        if (!isDark && string.Equals(trimmed, darkDefaultHex, StringComparison.OrdinalIgnoreCase))
        {
            return GetCachedBrush(themeFallbackHex, themeFallbackHex);
        }

        return GetCachedBrush(trimmed, themeFallbackHex);
    }

    private SolidColorBrush GetWholeLineTintBrush(string? hex)
    {
        var baseKey = string.IsNullOrWhiteSpace(hex) ? "#F14C4C" : hex.Trim();
        var tintKey = "tint:" + baseKey;
        if (_brushCache.TryGetValue(tintKey, out var cached)) return cached;

        if (_brushCache.Count >= 512) _brushCache.Clear();

        var c = Color.TryParse(baseKey, out var parsed) ? parsed : Color.Parse("#F14C4C");
        var brush = new SolidColorBrush(Color.FromArgb(41, c.R, c.G, c.B));
        _brushCache[tintKey] = brush;
        return brush;
    }

    private SolidColorBrush GetCachedBrush(string? hex, string fallbackHex)
    {
        var key = string.IsNullOrWhiteSpace(hex) ? fallbackHex : hex.Trim();
        if (_brushCache.TryGetValue(key, out var cached)) return cached;

        if (!Color.TryParse(key, out var parsed))
        {
            if (!string.Equals(key, fallbackHex, StringComparison.OrdinalIgnoreCase))
            {
                return GetCachedBrush(fallbackHex, fallbackHex);
            }

            parsed = Color.Parse("#E7E7E7");
        }

        if (_brushCache.Count >= 512) _brushCache.Clear();

        var brush = new SolidColorBrush(parsed);
        _brushCache[key] = brush;
        return brush;
    }

    private void RaiseViewportChanged() =>
        RaiseViewportChanged(GetEffectiveTotalLines(), GetVisibleLineCount());

    private void RaiseViewportChanged(int total, int visible)
    {
        var maxOffset = Math.Max(0, total - visible);
        var metrics = new TerminalViewportMetrics(total, visible, _scrollOffsetRow, _scrollOffsetRow >= maxOffset);
        if (_lastEmittedViewport.HasValue && _lastEmittedViewport.Value == metrics)
        {
            return;
        }

        _lastEmittedViewport = metrics;
        ViewportChanged?.Invoke(this, metrics);
    }
}
