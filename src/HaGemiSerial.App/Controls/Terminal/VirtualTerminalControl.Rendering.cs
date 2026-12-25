using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
    private readonly record struct RowKey(long Sequence, int Style, int Display, long Rules, long ChannelRules, int ChannelPane, bool HasPrevious);
    private readonly record struct TextRun(TextLayout Text, IBrush? Background, double X, int Line, int Length, bool IsShared = false);

    // Each slot owns its text and highlight spans. No references to reusable ring slabs or VT snapshots.
    private sealed class CachedRow
    {
        public RowKey Key;
        public FrameRecord Record;
        public string Timestamp = "", Mark = "", Body = "";
        public bool Filtered, EndedWithNewline;
        public HighlightRule? WholeLine;
        public IBrush? Tint;
        public readonly List<HighlightSpan> Highlights = [];
        public List<AnsiSegment>? Ansi;
        public readonly List<TextRun> Runs = new(4);
        public int FirstCols, WrapCols, LastLine;
        public double BodyX, EndX;
        public int PreparedLength, AnsiIndex;
        public TerminalCell[]? Cells;
        public int LastNonSpace;
        public string? SearchQuery;
        public List<int>? Matches;
        public int PrefixCount;
        public int ClipRun = -1, ClipLength;
        public double ClipWidth;

        public void ReleaseRuns(int keep = 0)
        {
            for (var i = keep; i < Runs.Count; i++)
            {
                if (!Runs[i].IsShared) Runs[i].Text.Dispose();
            }
            Runs.RemoveRange(keep, Runs.Count - keep);
            ClipRun = -1;
        }
    }

    private struct SharedMarkSlot
    {
        public TextLayout? Layout { get; private set; }
        public string? Text;
        public IBrush? Brush;

        public TextLayout GetOrCreate(string mark, Typeface typeface, double fontSize, IBrush brush, out bool created)
        {
            if (Layout is not null && Text == mark && ReferenceEquals(Brush, brush))
            {
                created = false;
                return Layout;
            }

            Layout?.Dispose();
            Layout = new TextLayout(mark, typeface, fontSize, brush);
            Text = mark;
            Brush = brush;
            created = true;
            return Layout;
        }

        public void Release()
        {
            Layout?.Dispose();
            Layout = null;
            Text = null;
            Brush = null;
        }
    }

    private readonly CachedRow?[] _rowCache = new CachedRow[256];
    private TextLayout? _emptyText, _reasonText;
    private SharedMarkSlot _rxMarkSlot, _txMarkSlot, _sysMarkSlot;

    private void ReleaseLayouts()
    {
        foreach (var line in _rowCache) line?.ReleaseRuns();
        Array.Clear(_rowCache);
        _emptyText?.Dispose();
        _emptyText = null;
        _reasonText?.Dispose();
        _reasonText = null;
        _rxMarkSlot.Release();
        _txMarkSlot.Release();
        _sysMarkSlot.Release();
    }

    internal long DecodedRows { get; private set; }
    internal long TextRunsBuilt { get; private set; }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        EnsureFontMetrics();
        _renderedRows.Clear();
        context.FillRectangle(_bgBrush, new Rect(0, 0, bounds.Width, bounds.Height));

        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            RenderVt100Screen(context, bounds);
            return;
        }

        if (_ringBuffer is null) return;
        var filtering = IsRowFilteringActive;
        var visibleLines = GetVisibleLineCount();
        long firstSeq;
        long validFirstSeq;
        long validLastSeq;
        int totalLines;
        if (filtering)
        {
            var rowsNeeded = (int)Math.Ceiling(Math.Max(_lineHeight, bounds.Height - BottomPadding) / _lineHeight);
            var minNeeded = Math.Max(visibleLines + 32, rowsNeeded + 16);
            (firstSeq, validFirstSeq, validLastSeq) = SyncFilterIndex(
                minNeeded,
                !_autoScroll && _scrollOffsetRow < visibleLines && _filteredSeqs.Count > 0 ? _filteredSeqs[0] - 1 : long.MaxValue);
            totalLines = _filteredSeqs.Count;
            var maxFilteredOffset = Math.Max(0, totalLines - visibleLines);
            if (_autoScroll) _scrollOffsetRow = maxFilteredOffset;
            else if (_scrollOffsetRow > maxFilteredOffset) _scrollOffsetRow = maxFilteredOffset;

            if (_lastEmittedViewport is null || _lastEmittedViewport.Value.TotalLines != totalLines || _lastEmittedViewport.Value.VisibleLines != visibleLines)
            {
                QueueViewportChanged();
            }

            if (totalLines == 0)
            {
                if (!string.IsNullOrEmpty(_emptyStateHint))
                {
                    _emptyText ??= new TextLayout(_emptyStateHint, new Typeface(FontFamily.Default), 12.5, _gutterBrush);
                    _emptyText.Draw(context, new Point(14, 12));
                }
                return;
            }
        }
        else
        {
            var stats = _ringBuffer.GetStats();
            totalLines = _isPaused ? _frozenLineCount : stats.Count;
            if (totalLines == 0 || stats.Count == 0)
            {
                if (_isInteractiveTerminalMode)
                    DrawTerminalCursor(context, LeftPadding, TopPadding);
                else if (!string.IsNullOrEmpty(_emptyStateHint))
                {
                    _emptyText ??= new TextLayout(_emptyStateHint, new Typeface(FontFamily.Default), 12.5, _gutterBrush);
                    _emptyText.Draw(context, new Point(14, 12));
                }
                return;
            }

            firstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
            validFirstSeq = stats.FirstSequenceId;
            validLastSeq = stats.LastSequenceId;
        }

        var (firstIdx, lastIdx, y) = ComputeViewportRows(totalLines, visibleLines, bounds.Height);
        var rules = _highlightEngine?.Version ?? 0;
        var channelRules = _channelRouter?.Version ?? 0;
        var channelPane = _channelPaneIndex;
        var (selStartRow, selStartCol, selEndRow, selEndCol) = NormalizeSelection();
        var activeSearchRow = ActiveSearchRow;
        long prevRenderedTicks = 0;
        for (var idx = firstIdx; idx <= lastIdx && y <= bounds.Height; idx++)
        {
            var seq = filtering ? _filteredSeqs[idx] : firstSeq + idx;
            if (seq < validFirstSeq || seq > validLastSeq) continue;
            var row = filtering ? (int)(seq - firstSeq) : idx;
            var key = new RowKey(seq, _styleVersion, _displayVersion, rules, channelRules, channelPane, _showDeltaTime && row > 0 && seq > validFirstSeq);
            var line = GetFrameRow(key, row);
            if (line is null) continue;
            var record = line.Record;
            if (record.Direction == FrameDirection.Tx && !_showTxInRx && !_isInteractiveTerminalMode) continue;
            if (line.Filtered) continue;

            if (_showGapMarker && prevRenderedTicks > 0 && record.TimestampTicks > prevRenderedTicks
                && (record.TimestampTicks - prevRenderedTicks) * 1000.0 / Stopwatch.Frequency >= 250.0)
            {
                context.FillRectangle(_gutterBrush, new Rect(LeftPadding, Math.Round(y), Math.Max(0, bounds.Width - LeftPadding * 2), 0.75));
            }
            prevRenderedTicks = record.TimestampTicks;
            var rowTopY = y;
            if (record.Direction == FrameDirection.System && line.Body.StartsWith("────", StringComparison.Ordinal))
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y + _lineHeight - 1, bounds.Width, 1));
            }
            else if (record.Direction == FrameDirection.Tx)
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y, 2, _lineHeight));
            }

            if (line.Tint is not null)
            {
                context.FillRectangle(line.Tint, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(GetCachedBrush(line.WholeLine!.ForegroundHex, "#F14C4C"), new Rect(0, y, 2, _lineHeight));
            }

            if (row >= selStartRow && row <= selEndRow)
            {
                var length = line.Timestamp.Length + line.Mark.Length + line.Body.Length;
                var c0 = row == selStartRow ? Math.Clamp(selStartCol, 0, length) : 0;
                var c1 = row == selEndRow ? Math.Clamp(selEndCol, 0, length) : length;
                if (c1 > c0)
                    context.FillRectangle(_selectionBrush, new Rect(LeftPadding + c0 * _charWidth, y, (c1 - c0) * _charWidth, _lineHeight));
            }

            DrawMatches(context, line, row == activeSearchRow, y);
            PrepareBody(line, bounds.Width, bounds.Height - y);
            var cx = DrawRuns(context, line, y);
            // Whole-line highlighting anchors the framing marker at the original body origin.
            if (line.WholeLine is not null) cx = line.BodyX;
            y += line.LastLine * _lineHeight;
            if (_showFramingReason && !line.EndedWithNewline && !_isInteractiveTerminalMode && record.Direction == FrameDirection.Rx && cx < bounds.Width - 20)
            {
                _reasonText ??= new TextLayout(" ·", _cachedRegularTypeface, Math.Max(9.0, _terminalFontSize - 2.0), _gutterBrush);
                _reasonText.Draw(context, new Point(Math.Round(cx + 2), Math.Round(y + (_lineHeight - _reasonText.Height) * 0.5)));
            }

            if (_isInteractiveTerminalMode && row == totalLines - 1)
                DrawTerminalCursor(context, Math.Min(cx, bounds.Width - Math.Max(8, _charWidth) - 4), y);

            y += _lineHeight;
            _renderedRows.Add(new RenderedRowSpan(row, rowTopY, y));
        }
    }

    private int ActiveSearchRow => _currentSearchMatchIdx >= 0 && _currentSearchMatchIdx < _searchMatches.Count
        ? _searchMatches[_currentSearchMatchIdx] : -1;

    private CachedRow? GetFrameRow(RowKey key, int row)
    {
        var slot = (int)(key.Sequence % _rowCache.Length);
        var line = _rowCache[slot] ??= new CachedRow();
        if (line.Key == key) return line;

        if (!TryGetFormattedParts(row, out var timestamp, out var mark, out var body, out var record,
                out var newline, key.Sequence)) return null;

        DecodedRows++;
        line.Key = key;
        line.Record = record;
        line.Timestamp = timestamp;
        line.Mark = mark;
        line.EndedWithNewline = newline;
        line.SearchQuery = null;
        line.Ansi?.Clear();
        if (record.Direction == FrameDirection.Tx && !_showTxInRx && !_isInteractiveTerminalMode)
        {
            line.ReleaseRuns();
            line.Body = string.Empty;
            return line;
        }
        if (_enableAnsiColors && !_isHexMode && AnsiParser.ContainsEscape(body))
        {
            line.Ansi ??= [];
            _ansiPlainScratch.Clear();
            AnsiParser.ParseLine(body, line.Ansi, _ansiPlainScratch);
            body = _ansiPlainScratch.ToString();
        }
        line.Body = body;
        line.Highlights.Clear();
        line.WholeLine = null;
        var filtered = false;
        if (record.Direction != FrameDirection.Tx)
            _highlightEngine?.EvaluateLine(body, line.Highlights, out line.WholeLine, out filtered);
        if (_channelRouter is { } router)
        {
            var channelVisible = record.Direction == FrameDirection.System
                ? _channelPaneIndex == 0
                : _channelPaneIndex == 0
                    ? router.MatchesCatchAll(body)
                    : router.MatchesPane(_channelPaneIndex - 1, body);
            line.Filtered = !channelVisible || (record.Direction == FrameDirection.Tx && !_showTxInRx);
        }
        else
        {
            line.Filtered = record.Direction != FrameDirection.System && (filtered ||
                (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 } && line.WholeLine is null && line.Highlights.Count == 0));
        }
        line.ReleaseRuns();
        if (line.Filtered) return line;
        line.Tint = line.WholeLine is { Scope: HighlightScope.WholeLine } rule
            ? !string.IsNullOrWhiteSpace(rule.BackgroundHex)
                ? GetCachedBrush(rule.BackgroundHex, "#28F14C4C")
                : GetWholeLineTintBrush(rule.ForegroundHex)
            : null;
        line.LastLine = line.PreparedLength = line.FirstCols = line.WrapCols = line.AnsiIndex = 0;
        var x = AddRun(line, timestamp, LeftPadding, _timestampBrush, null, _cachedRegularTypeface);
        var markBrush = record.Direction switch
        {
            FrameDirection.Tx => _txMarkBrush,
            FrameDirection.System => _sysBrush,
            _ => _rxMarkBrush,
        };
        line.EndX = line.BodyX = AddSharedMarkRun(line, record.Direction, mark, x, markBrush);
        line.PrefixCount = line.Runs.Count;
        return line;
    }

    private void PrepareBody(CachedRow line, double width, double remainingHeight)
    {
        var ansi = line.Ansi is { Count: > 0 };
        var wrap = _wordWrap && line.WholeLine is null && !ansi;
        var length = line.Body.Length;
        if (wrap)
        {
            var first = Math.Max(16, (int)Math.Floor((width - line.BodyX - 8) / _charWidth));
            var full = Math.Max(16, (int)Math.Floor((width - LeftPadding - 8) / _charWidth));
            if (first != line.FirstCols || full != line.WrapCols)
            {
                // Prefix metrics, decoding and regex results survive reflow.
                line.ReleaseRuns(line.PrefixCount);
                line.FirstCols = first;
                line.WrapCols = full;
                line.PreparedLength = line.LastLine = 0;
                line.EndX = line.BodyX;
            }
        }
        if (line.PreparedLength >= length || (!wrap && line.EndX >= width + 64)) return;

        var fg = line.Record.Direction switch
        {
            FrameDirection.Tx => _txBrush,
            FrameDirection.System => _sysBrush,
            _ => _isHexMode ? _rxHexBrush : _rxBrush,
        };
        if (line.WholeLine is { } rule) fg = GetCachedBrush(rule.ForegroundHex, "#F14C4C");
        var tf = line.WholeLine?.IsBold == true ? _cachedBoldTypeface : _cachedRegularTypeface;
        if (ansi && line.WholeLine is null)
        {
            while (line.AnsiIndex < line.Ansi!.Count && line.EndX < width + 64)
            {
                var seg = line.Ansi[line.AnsiIndex++];
                var segFg = !string.IsNullOrEmpty(seg.ForegroundHex) ? GetCachedBrush(seg.ForegroundHex, "#E7E7E7") : fg;
                var segBg = !string.IsNullOrEmpty(seg.BackgroundHex) ? GetCachedBrush(seg.BackgroundHex, "#264F78") : null;
                line.EndX = AddSlice(line, seg.Text, line.PreparedLength, line.EndX, segFg, segBg,
                    seg.IsBold ? _cachedBoldTypeface : tf);
                line.PreparedLength += seg.Text.Length;
            }
            return;
        }

        // Lay out long payloads incrementally, retaining already measured chunks when the window grows.
        while (line.PreparedLength < length)
        {
            var pos = line.PreparedLength;
            var columns = 512;
            if (wrap)
            {
                var next = pos == 0 ? 0 : line.LastLine + 1;
                if (next * _lineHeight > remainingHeight) break;
                line.LastLine = next;
                columns = next == 0 ? line.FirstCols : line.WrapCols;
                line.EndX = next == 0 ? line.BodyX : LeftPadding + 12;
            }
            else if (line.EndX >= width + 64) break;

            var count = Math.Min(columns, length - pos);
            if (!wrap && pos + count < length && char.IsSurrogatePair(line.Body, pos + count - 1)) count++;
            var slice = line.Body.Substring(pos, count);
            line.EndX = line.WholeLine is null
                ? AddSlice(line, slice, pos, line.EndX, fg, null, tf)
                : AddRun(line, slice, line.EndX, fg, null, tf);
            line.PreparedLength += count;
        }
    }

    private void DrawMatches(DrawingContext context, CachedRow line, bool active, double y)
    {
        if (string.IsNullOrWhiteSpace(_searchQuery)) return;
        // Overlay key is independent of layout: moving to another hit only changes the brush.
        if (line.SearchQuery != _searchQuery)
        {
            line.SearchQuery = _searchQuery;
            line.Matches?.Clear();
            var text = line.Cells is not null ? Vt100ScreenBuffer.RowToTrimmedString(line.Cells)
                : string.Concat(line.Timestamp, line.Mark, line.Body);
            for (var i = text.IndexOf(_searchQuery, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = text.IndexOf(_searchQuery, i + _searchQuery.Length, StringComparison.OrdinalIgnoreCase))
                (line.Matches ??= []).Add(i);
        }

        if (line.Matches is null) return;
        var brush = active ? _activeSearchMatchBrush : _searchMatchBrush;
        foreach (var i in line.Matches)
        {
            var x = LeftPadding + i * _charWidth;
            if (x > Bounds.Width) break;
            context.FillRectangle(brush, new Rect(x, y + 1, _searchQuery.Length * _charWidth, _lineHeight - 2));
        }
    }

    private void DrawTerminalCursor(DrawingContext context, double x, double y)
    {
        var sx = Math.Round(x);
        var sy = Math.Round(y) + 1;
        var sh = Math.Max(10, _lineHeight - 2);
        if (IsFocused)
        {
            var barRect = new Rect(sx, sy, 2, sh);
            context.FillRectangle(_txBrush, barRect);
        }
        else
        {
            var rect = new Rect(sx, sy, Math.Max(7.0, Math.Round(_charWidth)), sh);
            context.DrawRectangle(null, _cursorOutlinePen, rect);
        }
    }

    private void RenderVt100Screen(DrawingContext context, Rect bounds)
    {
        if (_terminalScreen is null) return;

        var visibleLines = GetVisibleLineCount();
        var total = _terminalScreen.GetTotalLineCount();
        var (firstRow, lastRow, startY) = ComputeViewportRows(total, visibleLines, bounds.Height);
        var rowCount = Math.Max(1, lastRow - firstRow + 1);
        _terminalScreen.SnapshotViewport(firstRow, rowCount, _vtSnapshot, out _, out var cursorAbsRow, out var cursorCol,
            reuseRows: true);
        var (startRow, startCol, endRow, endCol) = NormalizeSelection();

        var activeSearchRow = ActiveSearchRow;
        var y = startY;
        for (var idx = 0; idx < _vtSnapshot.Count; idx++)
        {
            if (y > bounds.Height) break;

            var absRow = firstRow + idx;
            var cells = _vtSnapshot[idx];
            var line = _rowCache[absRow % _rowCache.Length] ??= new CachedRow();
            var key = new RowKey(absRow, _styleVersion, _displayVersion, 0, 0, -1, false);
            if (line.Key != key || !cells.AsSpan().SequenceEqual(line.Cells))
            {
                line.Key = key;
                if (line.Cells?.Length != cells.Length) line.Cells = new TerminalCell[cells.Length];
                cells.CopyTo(line.Cells, 0);
                line.SearchQuery = null;
                line.ReleaseRuns();
                line.LastNonSpace = BuildVtRuns(line, cells);
            }

            DrawMatches(context, line, absRow == activeSearchRow, y);
            DrawRuns(context, line, y);
            var lastNonSpace = line.LastNonSpace;

            if (absRow >= startRow && absRow <= endRow)
            {
                var left = absRow == startRow ? startCol : 0;
                var right = absRow == endRow ? Math.Min(endCol, lastNonSpace + 1) : cells.Length;
                if (right > left)
                {
                    context.FillRectangle(_selectionBrush,
                        new Rect(LeftPadding + left * _charWidth, y, (right - left) * _charWidth, _lineHeight));
                }
            }

            if (absRow == cursorAbsRow)
            {
                var cursorX = LeftPadding + cursorCol * _charWidth;
                DrawTerminalCursor(context, Math.Min(cursorX, bounds.Width - Math.Max(8, _charWidth) - 4), y);
            }

            var vtRowTop = y;
            y += _lineHeight;
            _renderedRows.Add(new RenderedRowSpan(absRow, vtRowTop, y));
        }
    }

    private int BuildVtRuns(CachedRow line, TerminalCell[] cells)
    {
        var last = cells.Length - 1;
        while (last >= 0 && cells[last].Glyph == ' ' && cells[last].BackgroundHex is null) last--;
        var x = LeftPadding;
        for (var col = 0; col <= last;)
        {
            var first = cells[col];
            _vtRunScratch.Clear();
            while (col <= last && cells[col].ForegroundHex == first.ForegroundHex
                && cells[col].BackgroundHex == first.BackgroundHex && cells[col].IsBold == first.IsBold)
            {
                _vtRunScratch.Append(cells[col++].Glyph);
            }

            var fg = !string.IsNullOrEmpty(first.ForegroundHex) ? GetCachedBrush(first.ForegroundHex, "#E7E7E7") : _rxBrush;
            var bg = !string.IsNullOrEmpty(first.BackgroundHex) ? GetCachedBrush(first.BackgroundHex, "#264F78") : null;
            x = AddRun(line, _vtRunScratch.ToString(), x, fg, bg, first.IsBold ? _cachedBoldTypeface : _cachedRegularTypeface);
        }
        return last;
    }

    private double AddSlice(
        CachedRow line,
        string sliceText,
        int sliceGlobalOffset,
        double cx,
        IBrush defaultFg,
        IBrush? defaultBg,
        Typeface defaultTypeface)
    {
        if (sliceText.Length == 0) return cx;
        if (line.Highlights.Count == 0)
        {
            return AddRun(line, sliceText, cx, defaultFg, defaultBg, defaultTypeface);
        }

        var pos = 0;
        var sliceEnd = sliceGlobalOffset + sliceText.Length;

        while (pos < sliceText.Length)
        {
            var curGlobal = sliceGlobalOffset + pos;
            var bestIdx = -1;
            var bestStart = int.MaxValue;

            for (var s = 0; s < line.Highlights.Count; s++)
            {
                var sp = line.Highlights[s];
                var spEnd = sp.Start + sp.Length;
                if (spEnd <= curGlobal || sp.Start >= sliceEnd) continue;

                var clampedStart = Math.Max(sp.Start, curGlobal);
                if (clampedStart < bestStart)
                {
                    bestStart = clampedStart;
                    bestIdx = s;
                    if (bestStart == curGlobal) break;
                }
            }

            if (bestIdx < 0)
            {
                cx = AddRun(line, sliceText[pos..], cx, defaultFg, defaultBg, defaultTypeface);
                break;
            }

            if (bestStart > curGlobal)
            {
                var plainLen = bestStart - curGlobal;
                cx = AddRun(line, sliceText.Substring(pos, plainLen), cx, defaultFg, defaultBg, defaultTypeface);
                pos += plainLen;
            }

            var hit = line.Highlights[bestIdx];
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
            var hitTf = hit.IsBold ? _cachedBoldTypeface : defaultTypeface;

            cx = AddRun(line, hitText, cx, hitFg, hitBg, hitTf);
            pos += hitLen;
        }

        return cx;
    }

    private double AddSharedMarkRun(CachedRow line, FrameDirection direction, string mark, double x, IBrush markBrush)
    {
        if (mark.Length == 0) return x;
        ref var slot = ref _rxMarkSlot;
        if (direction == FrameDirection.Tx) slot = ref _txMarkSlot;
        else if (direction == FrameDirection.System) slot = ref _sysMarkSlot;

        var layout = slot.GetOrCreate(mark, _cachedRegularTypeface, _terminalFontSize, markBrush, out var created);
        if (created) TextRunsBuilt++;

        line.Runs.Add(new TextRun(layout, null, x, line.LastLine, mark.Length, IsShared: true));
        return x + layout.WidthIncludingTrailingWhitespace;
    }

    private double AddRun(CachedRow line, string text, double x, IBrush fg, IBrush? bg, Typeface typeface)
    {
        if (text.Length == 0) return x;
        var ft = new TextLayout(text, typeface, _terminalFontSize, fg);
        line.Runs.Add(new TextRun(ft, bg, x, line.LastLine, text.Length));
        TextRunsBuilt++;
        return x + ft.WidthIncludingTrailingWhitespace;
    }

    private double DrawRuns(DrawingContext context, CachedRow line, double top)
    {
        // Keep the original unwrapped character limit without making pixel width part of the key.
        var remaining = line.Cells is not null || line.WrapCols != 0 ? int.MaxValue :
            Math.Max(60, (int)((Bounds.Width - line.BodyX) / _charWidth) + 16);
        for (var i = 0; i < line.Runs.Count; i++)
        {
            var run = line.Runs[i];
            var y = top + run.Line * _lineHeight;
            if (y > Bounds.Height) break;
            if (run.X >= Bounds.Width + 64) continue;
            var layout = run.Text;
            var origin = new Point(Math.Round(run.X), Math.Round(y + (_lineHeight - layout.Height) * 0.5));
            var cut = i >= line.PrefixCount && remaining < run.Length;
            if (cut && (line.ClipRun != i || line.ClipLength != remaining))
            {
                line.ClipRun = i;
                line.ClipLength = remaining;
                line.ClipWidth = layout.HitTestTextPosition(remaining).X;
            }
            var width = cut ? line.ClipWidth : layout.WidthIncludingTrailingWhitespace;
            if (run.Background is not null)
                context.FillRectangle(run.Background, new Rect(run.X - 1, y + 1, width + 2, _lineHeight - 2), 3f);
            if (cut)
            {
                using (context.PushClip(new Rect(0, 0, origin.X + Math.Round(width), Bounds.Height)))
                    layout.Draw(context, origin);
                return run.X + width;
            }
            layout.Draw(context, origin);
            if (i >= line.PrefixCount) remaining -= run.Length;
            if (remaining == 0) return run.X + width;
        }
        return line.EndX;
    }

    private bool TryGetFormattedParts(int logicalIndex, out string tsText, out string markText, out string bodyText, out FrameRecord record) =>
        TryGetFormattedParts(logicalIndex, out tsText, out markText, out bodyText, out record, out _);

    private bool TryGetFormattedParts(int logicalIndex, out string tsText, out string markText, out string bodyText, out FrameRecord record, out bool endedWithNewline, long? sequence = null)
    {
        tsText = string.Empty;
        markText = string.Empty;
        bodyText = string.Empty;
        record = default;
        endedWithNewline = false;
        if (_ringBuffer is null) return false;

        if (_isPaused) sequence ??= _frozenFirstSeq + logicalIndex;
        var ok = sequence.HasValue
            ? _ringBuffer.TryCopyFrameBySequence(sequence.Value, _copyScratch, out record, out var copied)
            : _ringBuffer.TryCopyFrame(logicalIndex, _copyScratch, out record, out copied);
        if (!ok) return false;

        if (_showTimestamp && !_isInteractiveTerminalMode && _timestampFormat != "none")
        {
            var utcTicks = AnchorUtc.Ticks + (long)((record.TimestampTicks - AnchorTicks) * TicksPerStopwatchTick);
            var localTicks = Math.Clamp(utcTicks + GetLocalOffsetTicks(), DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
            var localDt = new DateTime(localTicks, DateTimeKind.Local);
            tsText = TimestampFormatter.FormatTimestamp(localDt, _timestampFormat, _timestampCustomTemplate, appendTrailingSpace: true);
        }

        if (_showDeltaTime && !_isInteractiveTerminalMode && logicalIndex > 0)
        {
            var prevOk = _ringBuffer.TryCopyFrameBySequence(record.SequenceId - 1, Span<byte>.Empty, out var prevRec, out _);
            if (prevOk && record.TimestampTicks >= prevRec.TimestampTicks)
            {
                var dtMs = (record.TimestampTicks - prevRec.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
                tsText += dtMs >= 1000.0 ? $"+{dtMs / 1000.0:F2}s " : $"+{dtMs:F1}ms ";
            }
        }

        if (_isLineMode && !_isInteractiveTerminalMode)
        {
            markText = record.Direction switch
            {
                FrameDirection.Tx => _txMarkWithSpace,
                FrameDirection.System => SysMarkWithSpace,
                _ => _rxMarkWithSpace,
            };
        }

        var payload = _copyScratch.AsSpan(0, copied);
        bodyText = DecodeBodyText(payload, record.Direction, out endedWithNewline);

        return true;
    }

    private string DecodeBodyText(ReadOnlySpan<byte> payload, FrameDirection direction, out bool endedWithNewline)
    {
        endedWithNewline = payload.Length > 0 && (payload[^1] == '\n' || payload[^1] == '\r');
        if (_isHexMode && !_isInteractiveTerminalMode && direction != FrameDirection.System)
        {
            return PayloadCodec.ToSpacedHex(payload, 512);
        }

        var trimLen = payload.Length;
        while (trimLen > 0 && (payload[trimLen - 1] == '\n' || payload[trimLen - 1] == '\r'))
        {
            trimLen--;
        }

        if (trimLen <= 0) return string.Empty;

        var decoded = _encoding.GetString(payload[..trimLen]);
        var needsSanitize = false;
        for (var i = 0; i < decoded.Length; i++)
        {
            var ch = decoded[i];
            if (ch < 0x20 && ch != '\t' && !(ch == '\x1B' && _enableAnsiColors))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize) return decoded;

        _bodySanitizeScratch.Clear();
        _bodySanitizeScratch.EnsureCapacity(decoded.Length);
        for (var i = 0; i < decoded.Length; i++)
        {
            var ch = decoded[i];
            if (ch == '\x1B' && _enableAnsiColors) _bodySanitizeScratch.Append(ch);
            else _bodySanitizeScratch.Append(ch < 0x20 && ch != '\t' ? '·' : ch);
        }

        return _bodySanitizeScratch.ToString();
    }

    private bool TryGetFormattedLine(int logicalIndex, out string formattedText, out FrameRecord record)
    {
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            record = default;
            var vtRows = new List<TerminalCell[]>(1);
            _terminalScreen.SnapshotViewport(logicalIndex, 1, vtRows, out _, out _, out _);
            if (vtRows.Count == 0)
            {
                formattedText = string.Empty;
                return false;
            }

            formattedText = Vt100ScreenBuffer.RowToTrimmedString(vtRows[0]);
            return true;
        }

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
}
