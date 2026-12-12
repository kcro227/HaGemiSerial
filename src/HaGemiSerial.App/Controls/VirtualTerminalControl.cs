using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public readonly record struct TerminalViewportMetrics(
    int TotalLines,
    int VisibleLines,
    int ScrollOffsetRow,
    bool IsAtBottom);

/// <summary>
/// High-throughput Skia GPU custom-drawn virtualized terminal control.
/// Renders ONLY visible rows (~30–60 lines per frame) directly from SlabRingBuffer.
/// Supports instant ASCII/HEX switching, timestamps, line/terminal mode, keyword highlights,
/// search match highlighting, pause freeze, mouse text selection, and Ctrl+C copy.
/// </summary>
public sealed class VirtualTerminalControl : Control
{
    private static readonly DateTime AnchorUtc = DateTime.UtcNow;
    private static readonly long AnchorTicks = Stopwatch.GetTimestamp();

    private readonly byte[] _copyScratch = new byte[8192];
    private readonly List<HighlightSpan> _highlightScratch = new(32);
    private readonly List<AnsiSegment> _ansiScratch = new(16);
    private readonly StringBuilder _ansiPlainScratch = new(256);
    private readonly Dictionary<string, SolidColorBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);

    private SlabRingBuffer? _ringBuffer;
    private HighlightEngine? _highlightEngine;
    private Vt100ScreenBuffer? _terminalScreen;
    private readonly List<TerminalCell[]> _vtSnapshot = [];
    private long _lastVtVersion = -1;
    private CancellationTokenSource? _searchCts;

    private long _lastRenderedVersion = -1;
    private int _frozenLineCount;
    private long _frozenFirstSeq;
    private bool _isPaused;
    private bool _autoScroll = true;
    private int _scrollOffsetRow;

    // Appearance & mode flags (all zero-rebuild instant switches!)
    private bool _isHexMode;
    private bool _showTimestamp = true;
    private string _timestampFormat = "hmsms";
    private string _timestampCustomTemplate = "%h:%m:%s.%f";
    private string _encodingName = "utf8";
    private Encoding _encoding = Encoding.UTF8;
    private bool _enableAnsiColors = true;
    private bool _showGapMarker = true;
    private bool _showDeltaTime;
    private bool _wordWrap;
    private bool _filterOnlyMatching;
    private bool _showTxInRx = true;
    private string _txMark = "»";
    private string _rxMark = "«";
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
    private string _emptyStateHint = "在左侧选择串口并点击「打开串口」，或点击 Mock 体验 2~10 MB/s 实时压测（Ctrl+F 查找 · Ctrl+滚轮缩放字号）";

    // Selection state
    private bool _isSelecting;
    private (int Row, int Col) _selAnchor = (-1, -1);
    private (int Row, int Col) _selActive = (-1, -1);

    // Search state
    private string _searchQuery = string.Empty;
    private readonly List<int> _searchMatches = [];
    private int _currentSearchMatchIdx = -1;

    private const double LeftPadding = 10.0;
    private const double TopPadding = 4.0;
    private const double BottomPadding = 3.0;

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
    public event EventHandler<string?>? SelectionSummaryChanged;

    public bool IsInteractiveTerminalMode
    {
        get => _isInteractiveTerminalMode;
        set
        {
            if (_isInteractiveTerminalMode != value)
            {
                _isInteractiveTerminalMode = value;
                _isSelecting = false;
                _selAnchor = (-1, -1);
                _selActive = (-1, -1);
                SyncVtScreenSize();
                RefreshFromBuffer(force: true);
            }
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
        bool wordWrap = false)
    {
        _encodingName = encodingName ?? "utf8";
        _encoding = TimestampFormatter.ResolveEncoding(_encodingName);
        _enableAnsiColors = enableAnsiColors;
        _showTimestamp = showTimestamp;
        _timestampFormat = timestampFormat ?? "hmsms";
        _timestampCustomTemplate = timestampCustomTemplate ?? "%h:%m:%s.%f";
        _showGapMarker = showGapMarker;
        _showDeltaTime = showDeltaTime;
        _wordWrap = wordWrap;
        _filterOnlyMatching = filterOnlyMatching;
        _showTxInRx = showTxInRx;
        _txMark = txMark ?? string.Empty;
        _rxMark = rxMark ?? string.Empty;
        InvalidateVisual();
    }

    public void SelectAll()
    {
        var total = GetEffectiveTotalLines();
        if (total <= 0)
        {
            return;
        }

        _selAnchor = (0, 0);
        var lastRow = total - 1;
        var lastLen = TryGetFormattedLine(lastRow, out var lastText, out _) ? lastText.Length : 0;
        _selActive = (lastRow, lastLen);
        InvalidateVisual();
    }

    public string EmptyStateHint
    {
        get => _emptyStateHint;
        set { _emptyStateHint = value; InvalidateVisual(); }
    }

    public bool IsHexMode
    {
        get => _isHexMode;
        set { if (_isHexMode != value) { _isHexMode = value; InvalidateVisual(); } }
    }

    public bool ShowTimestamp
    {
        get => _showTimestamp;
        set { if (_showTimestamp != value) { _showTimestamp = value; InvalidateVisual(); } }
    }

    public bool IsLineMode
    {
        get => _isLineMode;
        set { if (_isLineMode != value) { _isLineMode = value; InvalidateVisual(); } }
    }

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (_isPaused == value)
            {
                return;
            }

            _isPaused = value;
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

    public string SearchQuery => _searchQuery;
    public int SearchMatchCount => _searchMatches.Count;
    public int CurrentSearchMatchNumber => _currentSearchMatchIdx >= 0 ? _currentSearchMatchIdx + 1 : 0;

    public void Attach(SlabRingBuffer? ringBuffer, HighlightEngine? highlightEngine, Vt100ScreenBuffer? terminalScreen = null)
    {
        _ringBuffer = ringBuffer;
        _highlightEngine = highlightEngine;
        _terminalScreen = terminalScreen;
        _lastRenderedVersion = -1;
        _lastVtVersion = -1;
        _autoScroll = true;
        _scrollOffsetRow = 0;
        _searchCts?.Cancel();
        _searchMatches.Clear();
        _searchQuery = string.Empty;
        _currentSearchMatchIdx = -1;
        ClearSelection();
        SyncVtScreenSize();
        RefreshFromBuffer(force: true);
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
        _terminalFontFamily = string.IsNullOrWhiteSpace(fontFamily)
            ? new FontFamily("Cascadia Mono, Consolas, Courier New")
            : new FontFamily(fontFamily);
        _cachedRegularTypeface = new Typeface(_terminalFontFamily, FontStyle.Normal, FontWeight.Normal);
        _cachedBoldTypeface = new Typeface(_terminalFontFamily, FontStyle.Normal, FontWeight.Bold);
        _terminalFontSize = Math.Clamp(fontSize, 9.0, 28.0);
        _metricsDirty = true;

        _bgBrush = GetCachedBrush(bgHex, isDark ? "#1E1E1E" : "#FFFFFF");
        _rxBrush = GetAdaptiveBrush(rxHex, isDark ? "#E7E7E7" : "#1F2328", isDark, darkDefaultHex: "#E7E7E7");
        _rxHexBrush = GetCachedBrush(isDark ? "#4EC9B0" : "#0B7A75", "#4EC9B0");
        _txBrush = GetAdaptiveBrush(txHex, isDark ? "#569CD6" : "#005A9E", isDark, darkDefaultHex: "#569CD6");
        _cursorOutlinePen = new Pen(_txBrush, 1.2);
        _sysBrush = GetAdaptiveBrush(sysHex, isDark ? "#8F8F8F" : "#5C636A", isDark, darkDefaultHex: "#8F8F8F");
        _gutterBrush = GetCachedBrush(isDark ? "#5A5A5A" : "#6E7781", "#606060");
        _timestampBrush = GetAdaptiveBrush(timestampHex, isDark ? "#6A9955" : "#2D7A31", isDark, darkDefaultHex: "#6A9955");
        _rxMarkBrush = GetAdaptiveBrush(rxMarkHex, isDark ? "#8F8F8F" : "#5C636A", isDark, darkDefaultHex: "#8F8F8F");
        _txMarkBrush = GetAdaptiveBrush(txMarkHex, isDark ? "#569CD6" : "#005A9E", isDark, darkDefaultHex: "#569CD6");

        InvalidateVisual();
    }

    private SolidColorBrush GetAdaptiveBrush(string? hex, string themeFallbackHex, bool isDark, string darkDefaultHex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return GetCachedBrush(themeFallbackHex, themeFallbackHex);
        }

        var trimmed = hex.Trim();
        // When switching to light theme, dark-theme default or ultra-bright colors become unreadable on white;
        // automatically map them to high-contrast light-mode equivalents.
        if (!isDark)
        {
            if (string.Equals(trimmed, darkDefaultHex, StringComparison.OrdinalIgnoreCase))
            {
                return GetCachedBrush(themeFallbackHex, themeFallbackHex);
            }

            if (Color.TryParse(trimmed, out var parsed))
            {
                var luma = (0.299 * parsed.R + 0.587 * parsed.G + 0.114 * parsed.B) / 255.0;
                if (luma > 0.78)
                {
                    return GetCachedBrush(themeFallbackHex, themeFallbackHex);
                }
            }
        }

        return GetCachedBrush(trimmed, themeFallbackHex);
    }

    /// <summary>
    /// Called at 30–60 Hz by UI batch timer. No-ops cleanly if buffer version has not changed.
    /// </summary>
    public void RefreshFromBuffer(bool force = false)
    {
        if (_ringBuffer is null && _terminalScreen is null)
        {
            return;
        }

        if (_isPaused && !force)
        {
            return;
        }

        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            var vtVer = _terminalScreen.Version;
            if (!force && vtVer == _lastVtVersion)
            {
                return;
            }

            _lastVtVersion = vtVer;
        }
        else if (_ringBuffer is not null)
        {
            var ver = _ringBuffer.Version;
            if (!force && ver == _lastRenderedVersion)
            {
                return;
            }

            _lastRenderedVersion = ver;
        }

        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);

        if (_autoScroll)
        {
            _scrollOffsetRow = maxOffset;
        }
        else if (_scrollOffsetRow > maxOffset)
        {
            _scrollOffsetRow = maxOffset;
        }

        InvalidateVisual();
        RaiseViewportChanged();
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
        RaiseViewportChanged();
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

    public (int MatchCount, int CurrentNumber) Search(string query, bool forward = true)
    {
        _searchQuery = query ?? string.Empty;
        _searchMatches.Clear();
        _currentSearchMatchIdx = -1;

        if (string.IsNullOrWhiteSpace(_searchQuery) || _ringBuffer is null)
        {
            InvalidateVisual();
            return (0, 0);
        }

        var total = GetEffectiveTotalLines();
        // Scan up to the newest 100,000 rows cleanly
        var scanStart = Math.Max(0, total - 100_000);
        for (var i = scanStart; i < total; i++)
        {
            if (TryGetFormattedLine(i, out var text, out _))
            {
                if (text.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
                {
                    _searchMatches.Add(i);
                }
            }
        }

        if (_searchMatches.Count == 0)
        {
            InvalidateVisual();
            return (0, 0);
        }

        _currentSearchMatchIdx = forward ? _searchMatches.Count - 1 : 0;
        ScrollToRowCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1);
    }

    public async Task<(int MatchCount, int CurrentNumber, bool Cancelled)> SearchAsync(string query, bool forward = true)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;

        _searchQuery = query ?? string.Empty;
        _searchMatches.Clear();
        _currentSearchMatchIdx = -1;

        if (string.IsNullOrWhiteSpace(_searchQuery) || _ringBuffer is null)
        {
            InvalidateVisual();
            return (0, 0, false);
        }

        var rb = _ringBuffer;
        var needle = _searchQuery;
        var isHex = _isHexMode;
        var enc = _encoding;
        var total = GetEffectiveTotalLines();
        var scanStart = Math.Max(0, total - 250_000);

        List<int> hits;
        try
        {
            hits = await Task.Run(() =>
            {
                var found = new List<int>();
                var localScratch = new byte[8192];
                for (var i = scanStart; i < total; i++)
                {
                    if ((i & 0x3FF) == 0 && ct.IsCancellationRequested)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    if (!rb.TryCopyFrame(i, localScratch, out _, out var copied))
                    {
                        continue;
                    }

                    var text = isHex
                        ? FormatHexInline(localScratch.AsSpan(0, copied))
                        : enc.GetString(localScratch, 0, copied);
                    if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(i);
                    }
                }

                return found;
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return (0, 0, true);
        }

        if (ct.IsCancellationRequested)
        {
            return (0, 0, true);
        }

        _searchMatches.Clear();
        _searchMatches.AddRange(hits);
        if (_searchMatches.Count == 0)
        {
            InvalidateVisual();
            return (0, 0, false);
        }

        _currentSearchMatchIdx = forward ? _searchMatches.Count - 1 : 0;
        ScrollToRowCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1, false);
    }

    private static string FormatHexInline(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;
        var hex = Convert.ToHexString(data);
        var sb = new StringBuilder(data.Length * 3);
        for (var i = 0; i < hex.Length; i += 2)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(hex[i]).Append(hex[i + 1]);
        }

        return sb.ToString();
    }

    public (int MatchCount, int CurrentNumber) NavigateSearch(bool next)
    {
        if (_searchMatches.Count == 0)
        {
            return (0, 0);
        }

        if (next)
        {
            _currentSearchMatchIdx = (_currentSearchMatchIdx + 1) % _searchMatches.Count;
        }
        else
        {
            _currentSearchMatchIdx = (_currentSearchMatchIdx - 1 + _searchMatches.Count) % _searchMatches.Count;
        }

        ScrollToRowCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1);
    }

    public void ClearSelection()
    {
        _selAnchor = (-1, -1);
        _selActive = (-1, -1);
        _isSelecting = false;
        SelectionSummaryChanged?.Invoke(this, null);
        InvalidateVisual();
    }

    public void ResetFontSize(double defaultSize = 13.0)
    {
        _terminalFontSize = defaultSize;
        _metricsDirty = true;
        InvalidateVisual();
        RaiseViewportChanged();
        FontSizeZoomed?.Invoke(this, defaultSize);
    }

    public string ExportDisplayText(int maxLines = 100_000)
    {
        var total = GetEffectiveTotalLines();
        if (total == 0)
        {
            return string.Empty;
        }

        var start = Math.Max(0, total - maxLines);
        var sb = new StringBuilder();
        for (var i = start; i < total; i++)
        {
            if (TryGetFormattedLine(i, out var line, out _))
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }

    public string GetSelectedText()
    {
        if (_selAnchor.Row < 0 || _selActive.Row < 0)
        {
            return string.Empty;
        }

        var (startRow, startCol, endRow, endCol) = NormalizeSelection();
        if (startRow == endRow && startCol == endCol)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var maxLines = Math.Min(endRow - startRow + 1, 5000);
        for (var i = 0; i < maxLines; i++)
        {
            var row = startRow + i;
            if (!TryGetFormattedLine(row, out var text, out _))
            {
                continue;
            }

            var s = row == startRow ? Math.Clamp(startCol, 0, text.Length) : 0;
            var e = row == endRow ? Math.Clamp(endCol, 0, text.Length) : text.Length;
            if (e > s)
            {
                sb.Append(text, s, e - s);
            }

            if (i < maxLines - 1)
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        if (bounds.Width <= 1 || bounds.Height <= 1)
        {
            return;
        }

        EnsureFontMetrics();

        // Fill terminal recess background
        context.FillRectangle(_bgBrush, new Rect(0, 0, bounds.Width, bounds.Height));

        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            RenderVt100Screen(context, bounds);
            return;
        }

        if (_ringBuffer is null)
        {
            return;
        }

        var totalLines = GetEffectiveTotalLines();
        if (totalLines == 0)
        {
            if (_isInteractiveTerminalMode)
            {
                DrawTerminalCursor(context, LeftPadding, TopPadding);
            }
            else if (!string.IsNullOrEmpty(_emptyStateHint))
            {
                var emptyFt = new FormattedText(
                    _emptyStateHint,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal),
                    12.5,
                    _gutterBrush);
                context.DrawText(emptyFt, new Point(14, 12));
            }

            return;
        }

        var visibleLines = GetVisibleLineCount();
        var (firstRow, lastRow, startY) = ComputeViewportRows(totalLines, visibleLines, bounds.Height);

        var regularTypeface = _cachedRegularTypeface;
        var boldTypeface = _cachedBoldTypeface;
        var textOriginX = LeftPadding;

        var hasSelection = _selAnchor.Row >= 0 && _selActive.Row >= 0 && _selAnchor != _selActive;
        var (selStartRow, selStartCol, selEndRow, selEndCol) = hasSelection ? NormalizeSelection() : (-1, -1, -1, -1);
        var activeSearchRow = _currentSearchMatchIdx >= 0 && _currentSearchMatchIdx < _searchMatches.Count
            ? _searchMatches[_currentSearchMatchIdx]
            : -1;

        var y = startY;
        for (var row = firstRow; row <= lastRow; row++)
        {
            if (y > bounds.Height)
            {
                break;
            }

            if (!TryGetFormattedParts(row, out var tsText, out var markText, out var rawBody, out var record))
            {
                continue;
            }

            if (record.Direction == FrameDirection.Tx && !_showTxInRx && !_isInteractiveTerminalMode)
            {
                continue;
            }

            // Parse ANSI SGR segments first so keyword matching & highlighting run on clean plain body text
            var hasAnsi = _enableAnsiColors && !_isHexMode && AnsiParser.ContainsEscape(rawBody);
            string plainBody;
            if (hasAnsi)
            {
                _ansiScratch.Clear();
                _ansiPlainScratch.Clear();
                AnsiParser.ParseLine(rawBody, _ansiScratch, _ansiPlainScratch);
                plainBody = _ansiPlainScratch.ToString();
            }
            else
            {
                plainBody = rawBody;
            }

            // Evaluate highlight & filter rules ONLY for visible rows (on clean plain body text)
            HighlightRule? wholeLineRule = null;
            var isFilteredOut = false;
            _highlightScratch.Clear();
            if (record.Direction != FrameDirection.Tx)
            {
                _highlightEngine?.EvaluateLine(plainBody, _highlightScratch, out wholeLineRule, out isFilteredOut);
            }

            if (isFilteredOut && record.Direction != FrameDirection.System)
            {
                continue;
            }

            if (_filterOnlyMatching && _highlightEngine is not null && _highlightEngine.ActiveRuleCount > 0
                && wholeLineRule is null && _highlightScratch.Count == 0 && record.Direction != FrameDirection.System)
            {
                continue;
            }

            // Full visible line text (used for selection and search hit-testing)
            var fullPlainLine = string.Concat(tsText, markText, plainBody);

            // Bookmark visual separator highlight (Ctrl+M)
            if (record.Direction == FrameDirection.System && plainBody.StartsWith("────", StringComparison.Ordinal))
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y + _lineHeight - 1, bounds.Width, 1));
            }
            // FeiyuSerial TX row left 2px vertical accent bar + subtle tint
            else if (record.Direction == FrameDirection.Tx)
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y, 2, _lineHeight));
            }

            // Whole-line background highlight (FeiyuSerial: rgba(fg, 0.16) + 2px left accent bar)
            if (wholeLineRule is { Scope: HighlightScope.WholeLine })
            {
                var bg = !string.IsNullOrWhiteSpace(wholeLineRule.BackgroundHex)
                    ? GetCachedBrush(wholeLineRule.BackgroundHex, "#28F14C4C")
                    : GetWholeLineTintBrush(wholeLineRule.ForegroundHex);
                context.FillRectangle(bg, new Rect(0, y, bounds.Width, _lineHeight));
                var accentLeft = GetCachedBrush(wholeLineRule.ForegroundHex, "#F14C4C");
                context.FillRectangle(accentLeft, new Rect(0, y, 2, _lineHeight));
            }

            // Selection background highlight
            if (hasSelection && row >= selStartRow && row <= selEndRow)
            {
                var c0 = row == selStartRow ? Math.Clamp(selStartCol, 0, fullPlainLine.Length) : 0;
                var c1 = row == selEndRow ? Math.Clamp(selEndCol, 0, fullPlainLine.Length) : fullPlainLine.Length;
                if (c1 > c0)
                {
                    var sx = textOriginX + c0 * _charWidth;
                    var sw = (c1 - c0) * _charWidth;
                    context.FillRectangle(_selectionBrush, new Rect(sx, y, sw, _lineHeight));
                }
            }

            // Search match highlights
            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                var idx = fullPlainLine.IndexOf(_searchQuery, 0, StringComparison.OrdinalIgnoreCase);
                while (idx >= 0)
                {
                    var mx = textOriginX + idx * _charWidth;
                    var mw = _searchQuery.Length * _charWidth;
                    var mBrush = row == activeSearchRow ? _activeSearchMatchBrush : _searchMatchBrush;
                    context.FillRectangle(mBrush, new Rect(mx, y + 1, mw, _lineHeight - 2));
                    idx = fullPlainLine.IndexOf(_searchQuery, idx + _searchQuery.Length, StringComparison.OrdinalIgnoreCase);
                }
            }

            // Base foreground brush (RX ASCII / RX HEX teal / TX blue / SYS dim, or whole-line override)
            var baseBrush = record.Direction switch
            {
                FrameDirection.Tx => _txBrush,
                FrameDirection.System => _sysBrush,
                _ => _isHexMode ? _rxHexBrush : _rxBrush,
            };
            var baseTypeface = regularTypeface;
            if (wholeLineRule is not null)
            {
                baseBrush = GetCachedBrush(wholeLineRule.ForegroundHex, "#F14C4C");
                if (wholeLineRule.IsBold)
                {
                    baseTypeface = boldTypeface;
                }
            }

            var cx = textOriginX;
            var maxX = bounds.Width + 64.0;

            // 1) Draw timestamp prefix (green, exact configured template, NO forced brackets)
            if (tsText.Length > 0)
            {
                var tsFt = new FormattedText(
                    tsText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    regularTypeface,
                    _terminalFontSize,
                    _timestampBrush);
                context.DrawText(tsFt, new Point(cx, y + (_lineHeight - tsFt.Height) * 0.5));
                cx += tsFt.WidthIncludingTrailingWhitespace;
            }

            // 2) Draw direction mark prefix (« / » / •)
            if (markText.Length > 0 && cx < maxX)
            {
                var markBrush = record.Direction switch
                {
                    FrameDirection.Tx => _txMarkBrush,
                    FrameDirection.System => _sysBrush,
                    _ => _rxMarkBrush,
                };
                var markFt = new FormattedText(
                    markText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    regularTypeface,
                    _terminalFontSize,
                    markBrush);
                context.DrawText(markFt, new Point(cx, y + (_lineHeight - markFt.Height) * 0.5));
                cx += markFt.WidthIncludingTrailingWhitespace;
            }

            // 3) Draw body segments cleanly (ANSI + Keyword spans split sequentially without overdraw)
            var maxVisibleChars = Math.Max(60, (int)((bounds.Width - cx) / Math.Max(4.0, _charWidth)) + 16);
            if (wholeLineRule is not null)
            {
                var bodyOut = plainBody.Length > maxVisibleChars ? plainBody[..maxVisibleChars] : plainBody;
                if (bodyOut.Length > 0)
                {
                    var bodyFt = new FormattedText(
                        bodyOut,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        baseTypeface,
                        _terminalFontSize,
                        baseBrush);
                    context.DrawText(bodyFt, new Point(cx, y + (_lineHeight - bodyFt.Height) * 0.5));
                }
            }
            else if (hasAnsi)
            {
                var bodyOffset = 0;
                for (var a = 0; a < _ansiScratch.Count && cx < maxX && bodyOffset < maxVisibleChars; a++)
                {
                    var seg = _ansiScratch[a];
                    var takeLen = Math.Min(seg.Text.Length, maxVisibleChars - bodyOffset);
                    if (takeLen <= 0)
                    {
                        break;
                    }

                    var segText = takeLen == seg.Text.Length ? seg.Text : seg.Text[..takeLen];
                    var segFg = !string.IsNullOrEmpty(seg.ForegroundHex)
                        ? GetCachedBrush(seg.ForegroundHex, "#E7E7E7")
                        : baseBrush;
                    var segBg = !string.IsNullOrEmpty(seg.BackgroundHex)
                        ? GetCachedBrush(seg.BackgroundHex, "#264F78")
                        : null;
                    var segTf = seg.IsBold ? boldTypeface : baseTypeface;

                    cx = DrawBodySliceWithHighlights(
                        context, segText, bodyOffset, cx, y, maxX,
                        segFg, segBg, segTf, boldTypeface);
                    bodyOffset += segText.Length;
                }
            }
            else if (_wordWrap && plainBody.Length > 0 && maxVisibleChars > 16)
            {
                var bodyCols = Math.Max(16, (int)Math.Floor((bounds.Width - cx - 8) / Math.Max(5.0, _charWidth)));
                var fullCols = Math.Max(16, (int)Math.Floor((bounds.Width - textOriginX - 8) / Math.Max(5.0, _charWidth)));
                var offset = 0;
                var lineNum = 0;
                while (offset < plainBody.Length && y <= bounds.Height)
                {
                    var take = Math.Min(plainBody.Length - offset, lineNum == 0 ? bodyCols : fullCols);
                    var slice = plainBody.Substring(offset, take);
                    var startX = lineNum == 0 ? cx : textOriginX + 12;
                    cx = DrawBodySliceWithHighlights(context, slice, offset, startX, y, maxX, baseBrush, null, baseTypeface, boldTypeface);
                    offset += take;
                    lineNum++;
                    if (offset < plainBody.Length)
                    {
                        y += _lineHeight;
                    }
                }
            }
            else
            {
                var bodyOut = plainBody.Length > maxVisibleChars ? plainBody[..maxVisibleChars] : plainBody;
                if (bodyOut.Length > 0)
                {
                    cx = DrawBodySliceWithHighlights(
                        context, bodyOut, 0, cx, y, maxX,
                        baseBrush, null, baseTypeface, boldTypeface);
                }
            }

            if (_isInteractiveTerminalMode && row == totalLines - 1)
            {
                DrawTerminalCursor(context, Math.Min(cx, bounds.Width - Math.Max(8, _charWidth) - 4), y);
            }

            y += _lineHeight;
        }
    }

    private void DrawTerminalCursor(DrawingContext context, double x, double y)
    {
        var cursorW = Math.Max(7.0, _charWidth);
        var rect = new Rect(x, y + 1, cursorW, Math.Max(10, _lineHeight - 2));
        if (IsFocused)
        {
            context.FillRectangle(_txBrush, rect);
        }
        else
        {
            context.DrawRectangle(null, _cursorOutlinePen, rect);
        }
    }

    private void RenderVt100Screen(DrawingContext context, Rect bounds)
    {
        if (_terminalScreen is null)
        {
            return;
        }

        var visibleLines = GetVisibleLineCount();
        var total = _terminalScreen.GetTotalLineCount();
        var (firstRow, lastRow, startY) = ComputeViewportRows(total, visibleLines, bounds.Height);
        var rowCount = Math.Max(1, lastRow - firstRow + 1);
        _terminalScreen.SnapshotViewport(firstRow, rowCount, _vtSnapshot, out _, out var cursorAbsRow, out var cursorCol);

        var y = startY;
        var runSb = new StringBuilder(128);
        for (var idx = 0; idx < _vtSnapshot.Count; idx++)
        {
            if (y > bounds.Height)
            {
                break;
            }

            var absRow = firstRow + idx;
            var cells = _vtSnapshot[idx];
            var lastNonSpace = cells.Length - 1;
            while (lastNonSpace >= 0 && cells[lastNonSpace].Glyph == ' ' && cells[lastNonSpace].BackgroundHex is null)
            {
                lastNonSpace--;
            }

            var cx = LeftPadding;
            var col = 0;
            while (col <= lastNonSpace && cx < bounds.Width + 64)
            {
                var fgHex = cells[col].ForegroundHex;
                var bgHex = cells[col].BackgroundHex;
                var bold = cells[col].IsBold;
                runSb.Clear();
                while (col <= lastNonSpace
                       && cells[col].ForegroundHex == fgHex
                       && cells[col].BackgroundHex == bgHex
                       && cells[col].IsBold == bold)
                {
                    runSb.Append(cells[col].Glyph);
                    col++;
                }

                var runText = runSb.ToString();
                var fgBrush = !string.IsNullOrEmpty(fgHex) ? GetCachedBrush(fgHex, "#E7E7E7") : _rxBrush;
                var bgBrush = !string.IsNullOrEmpty(bgHex) ? GetCachedBrush(bgHex, "#264F78") : null;
                var tf = bold ? _cachedBoldTypeface : _cachedRegularTypeface;
                cx = DrawTextRun(context, runText, cx, y, fgBrush, bgBrush, tf);
            }

            if (absRow == cursorAbsRow)
            {
                var cursorX = LeftPadding + cursorCol * _charWidth;
                DrawTerminalCursor(context, Math.Min(cursorX, bounds.Width - Math.Max(8, _charWidth) - 4), y);
            }

            y += _lineHeight;
        }
    }

    private void SyncVtScreenSize()
    {
        if (_terminalScreen is null || Bounds.Width <= 40 || Bounds.Height <= 40)
        {
            return;
        }

        EnsureFontMetrics();
        var cols = Math.Max(20, (int)Math.Floor((Bounds.Width - LeftPadding * 2) / Math.Max(5.0, _charWidth)));
        var rows = Math.Max(5, GetVisibleLineCount());
        _terminalScreen.Resize(cols, rows);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty && _isInteractiveTerminalMode)
        {
            InvalidateVisual();
        }
    }

    private double DrawBodySliceWithHighlights(
        DrawingContext context,
        string sliceText,
        int sliceGlobalOffset,
        double cx,
        double y,
        double maxX,
        IBrush defaultFg,
        IBrush? defaultBg,
        Typeface defaultTypeface,
        Typeface boldTypeface)
    {
        if (sliceText.Length == 0 || cx >= maxX)
        {
            return cx;
        }

        if (_highlightScratch.Count == 0)
        {
            return DrawTextRun(context, sliceText, cx, y, defaultFg, defaultBg, defaultTypeface);
        }

        var pos = 0;
        var sliceEnd = sliceGlobalOffset + sliceText.Length;

        while (pos < sliceText.Length && cx < maxX)
        {
            var curGlobal = sliceGlobalOffset + pos;
            var bestIdx = -1;
            var bestStart = int.MaxValue;

            for (var s = 0; s < _highlightScratch.Count; s++)
            {
                var sp = _highlightScratch[s];
                var spEnd = sp.Start + sp.Length;
                if (spEnd <= curGlobal || sp.Start >= sliceEnd)
                {
                    continue;
                }

                var clampedStart = Math.Max(sp.Start, curGlobal);
                if (clampedStart < bestStart)
                {
                    bestStart = clampedStart;
                    bestIdx = s;
                    if (bestStart == curGlobal)
                    {
                        break;
                    }
                }
            }

            if (bestIdx < 0)
            {
                cx = DrawTextRun(context, sliceText[pos..], cx, y, defaultFg, defaultBg, defaultTypeface);
                break;
            }

            if (bestStart > curGlobal)
            {
                var plainLen = bestStart - curGlobal;
                cx = DrawTextRun(context, sliceText.Substring(pos, plainLen), cx, y, defaultFg, defaultBg, defaultTypeface);
                pos += plainLen;
                if (cx >= maxX)
                {
                    break;
                }
            }

            var hit = _highlightScratch[bestIdx];
            var hitEnd = Math.Min(hit.Start + hit.Length, sliceEnd);
            var hitLen = Math.Max(0, hitEnd - (sliceGlobalOffset + pos));
            if (hitLen <= 0)
            {
                pos++;
                continue;
            }

            var hitText = sliceText.Substring(pos, hitLen);
            var hitFg = GetCachedBrush(hit.ForegroundHex, "#F14C4C");
            var hitBg = !string.IsNullOrWhiteSpace(hit.BackgroundHex)
                ? GetCachedBrush(hit.BackgroundHex, "#2858A6FF")
                : defaultBg;
            var hitTf = hit.IsBold ? boldTypeface : defaultTypeface;

            cx = DrawTextRun(context, hitText, cx, y, hitFg, hitBg, hitTf);
            pos += hitLen;
        }

        return cx;
    }

    private double DrawTextRun(
        DrawingContext context,
        string text,
        double cx,
        double y,
        IBrush fg,
        IBrush? bg,
        Typeface typeface)
    {
        if (text.Length == 0)
        {
            return cx;
        }

        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            _terminalFontSize,
            fg);
        var width = ft.WidthIncludingTrailingWhitespace;
        if (bg is not null)
        {
            context.FillRectangle(bg, new Rect(cx - 1, y + 1, width + 2, _lineHeight - 2), 3f);
        }

        context.DrawText(ft, new Point(cx, y + (_lineHeight - ft.Height) * 0.5));
        return cx + width;
    }

    private SolidColorBrush GetWholeLineTintBrush(string? hex)
    {
        var baseKey = string.IsNullOrWhiteSpace(hex) ? "#F14C4C" : hex.Trim();
        var tintKey = "tint:" + baseKey;
        if (_brushCache.TryGetValue(tintKey, out var cached))
        {
            return cached;
        }

        if (_brushCache.Count >= 512)
        {
            _brushCache.Clear();
        }

        var c = Color.TryParse(baseKey, out var parsed) ? parsed : Color.Parse("#F14C4C");
        var brush = new SolidColorBrush(Color.FromArgb(41, c.R, c.G, c.B)); // ~16% alpha, matching FeiyuSerial
        _brushCache[tintKey] = brush;
        return brush;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        SyncVtScreenSize();
        if (_autoScroll)
        {
            JumpToBottom();
        }
        else
        {
            RaiseViewportChanged();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var step = e.Delta.Y > 0 ? 1.0 : -1.0;
            var nextSize = Math.Clamp(Math.Round(_terminalFontSize + step), 8.0, 32.0);
            if (Math.Abs(nextSize - _terminalFontSize) > 0.1)
            {
                _terminalFontSize = nextSize;
                _metricsDirty = true;
                InvalidateVisual();
                RaiseViewportChanged();
                FontSizeZoomed?.Invoke(this, nextSize);
            }

            e.Handled = true;
            return;
        }

        var deltaRows = (int)Math.Round(-e.Delta.Y * 4.0);
        if (deltaRows != 0)
        {
            SetScrollOffset(_scrollOffsetRow + deltaRows);
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        // In VT100 interactive terminal mode, do not create invisible ring-buffer selections that intercept Ctrl+C (0x03)
        if (_isInteractiveTerminalMode)
        {
            _selAnchor = (-1, -1);
            _selActive = (-1, -1);
            _isSelecting = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var pos = HitTestCell(e.GetPosition(this));
        if (e.ClickCount >= 2)
        {
            // Double-click selects whole line
            _selAnchor = (pos.Row, 0);
            _selActive = (pos.Row, 10000);
            _isSelecting = false;
        }
        else
        {
            _selAnchor = pos;
            _selActive = pos;
            _isSelecting = true;
            e.Pointer.Capture(this);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isSelecting)
        {
            return;
        }

        _selActive = HitTestCell(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isSelecting)
        {
            _isSelecting = false;
            e.Pointer.Capture(null);
            SelectionSummaryChanged?.Invoke(this, SelectionInspector.Inspect(GetSelectedText(), _isHexMode, _encoding));
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isSelecting)
        {
            _isSelecting = false;
            InvalidateVisual();
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C)
        {
            var selected = _isInteractiveTerminalMode ? string.Empty : GetSelectedText();
            if (!string.IsNullOrEmpty(selected))
            {
                // Set e.Handled BEFORE await so routed event does not bubble unhandled
                e.Handled = true;
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null)
                    {
                        await clipboard.SetTextAsync(selected);
                        TextCopied?.Invoke(this, selected.Length);
                    }
                }
                catch
                {
                    // Ignore transient Win32 clipboard lock faults
                }

                return;
            }
            else if (_isInteractiveTerminalMode)
            {
                TerminalInputBytes?.Invoke(this, [0x03]);
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A)
        {
            if (!_isInteractiveTerminalMode)
            {
                SelectAll();
                e.Handled = true;
                return;
            }
        }
        else if (e.Key == Key.End && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            JumpToBottom();
            e.Handled = true;
            return;
        }

        if (_isInteractiveTerminalMode)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.V)
            {
                // Set e.Handled BEFORE await so routed event does not bubble unhandled
                e.Handled = true;
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null)
                    {
                        var text = await clipboard.TryGetTextAsync();
                        if (!string.IsNullOrEmpty(text))
                        {
                            var bytes = _encoding.GetBytes(text);
                            if (bytes.Length > 0)
                            {
                                TerminalInputBytes?.Invoke(this, bytes);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore transient Win32 clipboard lock faults
                }

                return;
            }

            byte[]? seq = null;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                seq = e.Key switch
                {
                    Key.D => [0x04],
                    Key.L => [0x0C],
                    Key.Z => [0x1A],
                    _ => null,
                };
            }
            else
            {
                seq = e.Key switch
                {
                    Key.Enter => [(byte)'\r', (byte)'\n'],
                    Key.Back => [0x08],
                    Key.Tab => [0x09],
                    Key.Escape => [0x1B],
                    Key.Up => [0x1B, (byte)'[', (byte)'A'],
                    Key.Down => [0x1B, (byte)'[', (byte)'B'],
                    Key.Right => [0x1B, (byte)'[', (byte)'C'],
                    Key.Left => [0x1B, (byte)'[', (byte)'D'],
                    Key.Home => [0x1B, (byte)'[', (byte)'H'],
                    Key.End => [0x1B, (byte)'[', (byte)'F'],
                    Key.Delete => [0x1B, (byte)'[', (byte)'3', (byte)'~'],
                    Key.PageUp => [0x1B, (byte)'[', (byte)'5', (byte)'~'],
                    Key.PageDown => [0x1B, (byte)'[', (byte)'6', (byte)'~'],
                    _ => null,
                };
            }

            if (seq is not null)
            {
                TerminalInputBytes?.Invoke(this, seq);
                e.Handled = true;
            }
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_isInteractiveTerminalMode && !string.IsNullOrEmpty(e.Text))
        {
            var bytes = _encoding.GetBytes(e.Text);
            if (bytes.Length > 0)
            {
                TerminalInputBytes?.Invoke(this, bytes);
                e.Handled = true;
            }
        }
    }

    private (int Row, int Col) HitTestCell(Point point)
    {
        EnsureFontMetrics();
        var total = GetEffectiveTotalLines();
        if (total == 0)
        {
            return (-1, -1);
        }

        var textOriginX = LeftPadding;
        var (firstRow, _, startY) = ComputeViewportRows(total, GetVisibleLineCount(), Bounds.Height);
        var relRow = (int)Math.Floor((point.Y - startY) / _lineHeight);
        var row = Math.Clamp(firstRow + relRow, 0, total - 1);
        var col = Math.Max(0, (int)Math.Round((point.X - textOriginX) / Math.Max(4.0, _charWidth)));
        return (row, col);
    }

    private (int StartRow, int StartCol, int EndRow, int EndCol) NormalizeSelection()
    {
        if (_selAnchor.Row < _selActive.Row || (_selAnchor.Row == _selActive.Row && _selAnchor.Col <= _selActive.Col))
        {
            return (_selAnchor.Row, _selAnchor.Col, _selActive.Row, _selActive.Col);
        }

        return (_selActive.Row, _selActive.Col, _selAnchor.Row, _selAnchor.Col);
    }

    private bool TryGetFormattedParts(int logicalIndex, out string tsText, out string markText, out string bodyText, out FrameRecord record)
    {
        tsText = string.Empty;
        markText = string.Empty;
        bodyText = string.Empty;
        record = default;
        if (_ringBuffer is null)
        {
            return false;
        }

        bool ok;
        int copied;
        if (_isPaused)
        {
            ok = _ringBuffer.TryCopyFrameBySequence(_frozenFirstSeq + logicalIndex, _copyScratch, out record, out copied);
        }
        else
        {
            ok = _ringBuffer.TryCopyFrame(logicalIndex, _copyScratch, out record, out copied);
        }

        if (!ok)
        {
            return false;
        }

        if (_showTimestamp && !_isInteractiveTerminalMode && _timestampFormat != "none")
        {
            var deltaSec = (record.TimestampTicks - AnchorTicks) / (double)Stopwatch.Frequency;
            var localDt = AnchorUtc.AddSeconds(deltaSec).ToLocalTime();
            var ts = TimestampFormatter.FormatTimestamp(localDt, _timestampFormat, _timestampCustomTemplate);
            if (!string.IsNullOrEmpty(ts))
            {
                tsText = ts + " ";
            }
        }

        if (_showDeltaTime && !_isInteractiveTerminalMode && logicalIndex > 0)
        {
            var prevOk = _isPaused
                ? _ringBuffer.TryCopyFrameBySequence(_frozenFirstSeq + logicalIndex - 1, Span<byte>.Empty, out var prevRec, out _)
                : _ringBuffer.TryCopyFrame(logicalIndex - 1, Span<byte>.Empty, out prevRec, out _);
            if (prevOk && record.TimestampTicks >= prevRec.TimestampTicks)
            {
                var dtMs = (record.TimestampTicks - prevRec.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
                var dtStr = dtMs >= 1000.0
                    ? $"+{dtMs / 1000.0:F2}s "
                    : $"+{dtMs:F1}ms ";
                tsText += dtStr;
            }
        }

        if (_isLineMode && !_isInteractiveTerminalMode)
        {
            var mark = record.Direction switch
            {
                FrameDirection.Tx => _txMark,
                FrameDirection.System => "•",
                _ => _rxMark,
            };
            if (!string.IsNullOrEmpty(mark))
            {
                markText = mark + " ";
            }
        }

        var payload = _copyScratch.AsSpan(0, copied);
        if (_isHexMode && !_isInteractiveTerminalMode && record.Direction != FrameDirection.System)
        {
            bodyText = PayloadCodec.ToSpacedHex(payload, 512);
        }
        else
        {
            // Trim trailing CR/LF cleanly for single-row rendering
            var trimLen = payload.Length;
            while (trimLen > 0 && (payload[trimLen - 1] == '\n' || payload[trimLen - 1] == '\r'))
            {
                trimLen--;
            }

            if (trimLen > 0)
            {
                var decoded = _encoding.GetString(payload[..trimLen]);
                var sb = new StringBuilder(decoded.Length);
                // Keep ESC (0x1B) when ANSI color parsing is enabled; replace other inline control chars
                for (var i = 0; i < decoded.Length; i++)
                {
                    var ch = decoded[i];
                    if (ch == '\x1B' && _enableAnsiColors)
                    {
                        sb.Append(ch);
                    }
                    else
                    {
                        sb.Append(ch < 0x20 && ch != '\t' ? '·' : ch);
                    }
                }

                bodyText = sb.ToString();
            }
        }

        return true;
    }

    private bool TryGetFormattedLine(int logicalIndex, out string formattedText, out FrameRecord record)
    {
        if (!TryGetFormattedParts(logicalIndex, out var tsText, out var markText, out var bodyText, out record))
        {
            formattedText = string.Empty;
            return false;
        }

        if (_enableAnsiColors && !_isHexMode && AnsiParser.ContainsEscape(bodyText))
        {
            _ansiScratch.Clear();
            _ansiPlainScratch.Clear();
            AnsiParser.ParseLine(bodyText, _ansiScratch, _ansiPlainScratch);
            bodyText = _ansiPlainScratch.ToString();
        }

        formattedText = string.Concat(tsText, markText, bodyText);
        return true;
    }

    private void ScrollToRowCentered(int targetRow)
    {
        var visible = GetVisibleLineCount();
        SetScrollOffset(Math.Max(0, targetRow - visible / 2));
    }

    private int GetEffectiveTotalLines()
    {
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            return _terminalScreen.GetTotalLineCount();
        }

        if (_ringBuffer is null)
        {
            return 0;
        }

        return _isPaused ? _frozenLineCount : _ringBuffer.GetStats().Count;
    }

    private (int FirstRow, int LastRow, double StartY) ComputeViewportRows(int totalLines, int visibleLines, double viewportHeight)
    {
        var maxOffset = Math.Max(0, totalLines - visibleLines);
        if (totalLines > visibleLines && (_autoScroll || _scrollOffsetRow >= maxOffset))
        {
            var rowsNeeded = (int)Math.Ceiling(Math.Max(_lineHeight, viewportHeight - BottomPadding) / _lineHeight);
            var firstRow = Math.Max(0, totalLines - rowsNeeded);
            var lastRow = totalLines - 1;
            var startY = viewportHeight - BottomPadding - (lastRow - firstRow + 1) * _lineHeight;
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
        if (!_metricsDirty)
        {
            return;
        }

        var tf = new Typeface(_terminalFontFamily, FontStyle.Normal, FontWeight.Normal);
        var probe = new FormattedText(
            "MMMMMMMMMM",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            tf,
            _terminalFontSize,
            Brushes.White);

        _charWidth = Math.Max(5.0, probe.Width / 10.0);
        _lineHeight = Math.Max(15.0, Math.Ceiling(probe.Height + 2.5));
        _metricsDirty = false;
    }

    private SolidColorBrush GetCachedBrush(string? hex, string fallbackHex)
    {
        var key = string.IsNullOrWhiteSpace(hex) ? fallbackHex : hex.Trim();
        if (_brushCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_brushCache.Count >= 512)
        {
            _brushCache.Clear();
        }

        var color = Color.TryParse(key, out var parsed) ? parsed : Color.Parse(fallbackHex);
        var brush = new SolidColorBrush(color);
        _brushCache[key] = brush;
        return brush;
    }

    private void RaiseViewportChanged()
    {
        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);
        ViewportChanged?.Invoke(this, new TerminalViewportMetrics(total, visible, _scrollOffsetRow, _scrollOffsetRow >= maxOffset));
    }
}
