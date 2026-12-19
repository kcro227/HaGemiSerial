using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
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
        long prevRenderedTicks = 0;
        for (var row = firstRow; row <= lastRow; row++)
        {
            if (y > bounds.Height) break;
            if (!TryGetFormattedParts(row, out var tsText, out var markText, out var rawBody, out var record, out var endedWithNewline)) continue;
            if (record.Direction == FrameDirection.Tx && !_showTxInRx && !_isInteractiveTerminalMode) continue;

            // Subtle gap marker when consecutive frames are separated by >= 250ms
            if (_showGapMarker && prevRenderedTicks > 0 && record.TimestampTicks > prevRenderedTicks
                && (record.TimestampTicks - prevRenderedTicks) * 1000.0 / Stopwatch.Frequency >= 250.0)
            {
                context.FillRectangle(_gutterBrush, new Rect(LeftPadding, Math.Round(y), Math.Max(0, bounds.Width - LeftPadding * 2), 0.75));
            }
            prevRenderedTicks = record.TimestampTicks;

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

            HighlightRule? wholeLineRule = null;
            var isFilteredOut = false;
            _highlightScratch.Clear();
            if (record.Direction != FrameDirection.Tx)
            {
                _highlightEngine?.EvaluateLine(plainBody, _highlightScratch, out wholeLineRule, out isFilteredOut);
            }

            if (isFilteredOut && record.Direction != FrameDirection.System) continue;

            if (_filterOnlyMatching && _highlightEngine is not null && _highlightEngine.ActiveRuleCount > 0
                && wholeLineRule is null && _highlightScratch.Count == 0 && record.Direction != FrameDirection.System)
            {
                continue;
            }

            var rowTopY = y;
            var hasSearch = !string.IsNullOrWhiteSpace(_searchQuery);
            string? fullPlainLine = (hasSelection && row >= selStartRow && row <= selEndRow) || hasSearch
                ? string.Concat(tsText, markText, plainBody)
                : null;

            if (record.Direction == FrameDirection.System && plainBody.StartsWith("────", StringComparison.Ordinal))
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y + _lineHeight - 1, bounds.Width, 1));
            }
            else if (record.Direction == FrameDirection.Tx)
            {
                context.FillRectangle(_txRowTintBrush, new Rect(0, y, bounds.Width, _lineHeight));
                context.FillRectangle(_txBrush, new Rect(0, y, 2, _lineHeight));
            }

            if (wholeLineRule is { Scope: HighlightScope.WholeLine })
            {
                var bg = !string.IsNullOrWhiteSpace(wholeLineRule.BackgroundHex)
                    ? GetCachedBrush(wholeLineRule.BackgroundHex, "#28F14C4C")
                    : GetWholeLineTintBrush(wholeLineRule.ForegroundHex);
                context.FillRectangle(bg, new Rect(0, y, bounds.Width, _lineHeight));
                var accentLeft = GetCachedBrush(wholeLineRule.ForegroundHex, "#F14C4C");
                context.FillRectangle(accentLeft, new Rect(0, y, 2, _lineHeight));
            }

            if (hasSelection && row >= selStartRow && row <= selEndRow && fullPlainLine is not null)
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

            if (hasSearch && fullPlainLine is not null)
            {
                var idx = fullPlainLine.IndexOf(_searchQuery, 0, StringComparison.OrdinalIgnoreCase);
                while (idx >= 0)
                {
                    var mx = textOriginX + idx * _charWidth;
                    if (mx > bounds.Width) break;
                    var mw = _searchQuery.Length * _charWidth;
                    var mBrush = row == activeSearchRow ? _activeSearchMatchBrush : _searchMatchBrush;
                    context.FillRectangle(mBrush, new Rect(mx, y + 1, mw, _lineHeight - 2));
                    idx = fullPlainLine.IndexOf(_searchQuery, idx + _searchQuery.Length, StringComparison.OrdinalIgnoreCase);
                }
            }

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
                if (wholeLineRule.IsBold) baseTypeface = boldTypeface;
            }

            var cx = textOriginX;
            var maxX = bounds.Width + 64.0;

            if (tsText.Length > 0)
            {
                var tsFt = new FormattedText(tsText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, regularTypeface, _terminalFontSize, _timestampBrush);
                context.DrawText(tsFt, new Point(Math.Round(cx), Math.Round(y + (_lineHeight - tsFt.Height) * 0.5)));
                cx += tsFt.WidthIncludingTrailingWhitespace;
            }

            if (markText.Length > 0 && cx < maxX)
            {
                var markBrush = record.Direction switch
                {
                    FrameDirection.Tx => _txMarkBrush,
                    FrameDirection.System => _sysBrush,
                    _ => _rxMarkBrush,
                };
                var markFt = new FormattedText(markText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, regularTypeface, _terminalFontSize, markBrush);
                context.DrawText(markFt, new Point(Math.Round(cx), Math.Round(y + (_lineHeight - markFt.Height) * 0.5)));
                cx += markFt.WidthIncludingTrailingWhitespace;
            }

            var maxVisibleChars = Math.Max(60, (int)((bounds.Width - cx) / Math.Max(4.0, _charWidth)) + 16);
            if (wholeLineRule is not null)
            {
                var bodyOut = plainBody.Length > maxVisibleChars ? plainBody[..maxVisibleChars] : plainBody;
                if (bodyOut.Length > 0)
                {
                    var bodyFt = new FormattedText(bodyOut, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, baseTypeface, _terminalFontSize, baseBrush);
                    context.DrawText(bodyFt, new Point(Math.Round(cx), Math.Round(y + (_lineHeight - bodyFt.Height) * 0.5)));
                }
            }
            else if (hasAnsi)
            {
                var bodyOffset = 0;
                for (var a = 0; a < _ansiScratch.Count && cx < maxX && bodyOffset < maxVisibleChars; a++)
                {
                    var seg = _ansiScratch[a];
                    var takeLen = Math.Min(seg.Text.Length, maxVisibleChars - bodyOffset);
                    if (takeLen <= 0) break;

                    var segText = takeLen == seg.Text.Length ? seg.Text : seg.Text[..takeLen];
                    var segFg = !string.IsNullOrEmpty(seg.ForegroundHex) ? GetCachedBrush(seg.ForegroundHex, "#E7E7E7") : baseBrush;
                    var segBg = !string.IsNullOrEmpty(seg.BackgroundHex) ? GetCachedBrush(seg.BackgroundHex, "#264F78") : null;
                    var segTf = seg.IsBold ? boldTypeface : baseTypeface;

                    cx = DrawBodySliceWithHighlights(context, segText, bodyOffset, cx, y, maxX, segFg, segBg, segTf, boldTypeface);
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
                    if (offset < plainBody.Length) y += _lineHeight;
                }
            }
            else
            {
                var bodyOut = plainBody.Length > maxVisibleChars ? plainBody[..maxVisibleChars] : plainBody;
                if (bodyOut.Length > 0)
                {
                    cx = DrawBodySliceWithHighlights(context, bodyOut, 0, cx, y, maxX, baseBrush, null, baseTypeface, boldTypeface);
                }
            }

            if (_showFramingReason && !endedWithNewline && !_isInteractiveTerminalMode && record.Direction == FrameDirection.Rx && cx < bounds.Width - 20)
            {
                const string reasonTag = " ·";
                var reasonFt = new FormattedText(reasonTag, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, regularTypeface, Math.Max(9.0, _terminalFontSize - 2.0), _gutterBrush);
                context.DrawText(reasonFt, new Point(Math.Round(cx + 2), Math.Round(y + (_lineHeight - reasonFt.Height) * 0.5)));
            }

            if (_isInteractiveTerminalMode && row == totalLines - 1)
            {
                DrawTerminalCursor(context, Math.Min(cx, bounds.Width - Math.Max(8, _charWidth) - 4), y);
            }

            y += _lineHeight;
            _renderedRows.Add(new RenderedRowSpan(row, rowTopY, y));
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

        var hasSearch = !string.IsNullOrWhiteSpace(_searchQuery);
        var activeSearchRow = _currentSearchMatchIdx >= 0 && _currentSearchMatchIdx < _searchMatches.Count
            ? _searchMatches[_currentSearchMatchIdx]
            : -1;

        var y = startY;
        for (var idx = 0; idx < _vtSnapshot.Count; idx++)
        {
            if (y > bounds.Height) break;

            var absRow = firstRow + idx;
            var cells = _vtSnapshot[idx];
            if (hasSearch)
            {
                var rowPlain = Vt100ScreenBuffer.RowToTrimmedString(cells);
                var hitIdx = rowPlain.IndexOf(_searchQuery, 0, StringComparison.OrdinalIgnoreCase);
                while (hitIdx >= 0)
                {
                    var mx = LeftPadding + hitIdx * _charWidth;
                    if (mx > bounds.Width) break;
                    var mw = _searchQuery.Length * _charWidth;
                    var mBrush = absRow == activeSearchRow ? _activeSearchMatchBrush : _searchMatchBrush;
                    context.FillRectangle(mBrush, new Rect(mx, y + 1, mw, _lineHeight - 2));
                    hitIdx = rowPlain.IndexOf(_searchQuery, hitIdx + _searchQuery.Length, StringComparison.OrdinalIgnoreCase);
                }
            }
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
                _vtRunScratch.Clear();
                while (col <= lastNonSpace
                       && cells[col].ForegroundHex == fgHex
                       && cells[col].BackgroundHex == bgHex
                       && cells[col].IsBold == bold)
                {
                    _vtRunScratch.Append(cells[col].Glyph);
                    col++;
                }

                var runText = _vtRunScratch.ToString();
                var fgBrush = !string.IsNullOrEmpty(fgHex) ? GetCachedBrush(fgHex, "#E7E7E7") : _rxBrush;
                var bgBrush = !string.IsNullOrEmpty(bgHex) ? GetCachedBrush(bgHex, "#264F78") : null;
                var tf = bold ? _cachedBoldTypeface : _cachedRegularTypeface;
                cx = DrawTextRun(context, runText, cx, y, fgBrush, bgBrush, tf);
            }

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
        if (sliceText.Length == 0 || cx >= maxX) return cx;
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
                cx = DrawTextRun(context, sliceText[pos..], cx, y, defaultFg, defaultBg, defaultTypeface);
                break;
            }

            if (bestStart > curGlobal)
            {
                var plainLen = bestStart - curGlobal;
                cx = DrawTextRun(context, sliceText.Substring(pos, plainLen), cx, y, defaultFg, defaultBg, defaultTypeface);
                pos += plainLen;
                if (cx >= maxX) break;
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
        if (text.Length == 0) return cx;

        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, _terminalFontSize, fg);
        var width = ft.WidthIncludingTrailingWhitespace;
        if (bg is not null)
        {
            context.FillRectangle(bg, new Rect(cx - 1, y + 1, width + 2, _lineHeight - 2), 3f);
        }

        context.DrawText(ft, new Point(Math.Round(cx), Math.Round(y + (_lineHeight - ft.Height) * 0.5)));
        return cx + width;
    }

    private bool TryGetFormattedParts(int logicalIndex, out string tsText, out string markText, out string bodyText, out FrameRecord record) =>
        TryGetFormattedParts(logicalIndex, out tsText, out markText, out bodyText, out record, out _);

    private bool TryGetFormattedParts(int logicalIndex, out string tsText, out string markText, out string bodyText, out FrameRecord record, out bool endedWithNewline)
    {
        tsText = string.Empty;
        markText = string.Empty;
        bodyText = string.Empty;
        record = default;
        endedWithNewline = false;
        if (_ringBuffer is null) return false;

        var ok = _isPaused
            ? _ringBuffer.TryCopyFrameBySequence(_frozenFirstSeq + logicalIndex, _copyScratch, out record, out var copied)
            : _ringBuffer.TryCopyFrame(logicalIndex, _copyScratch, out record, out copied);
        if (!ok) return false;

        if (_showTimestamp && !_isInteractiveTerminalMode && _timestampFormat != "none")
        {
            var deltaSec = (record.TimestampTicks - AnchorTicks) / (double)Stopwatch.Frequency;
            var localDt = AnchorUtc.AddSeconds(deltaSec).ToLocalTime();
            var ts = TimestampFormatter.FormatTimestamp(localDt, _timestampFormat, _timestampCustomTemplate);
            if (!string.IsNullOrEmpty(ts)) tsText = ts + " ";
        }

        if (_showDeltaTime && !_isInteractiveTerminalMode && logicalIndex > 0)
        {
            var prevOk = _isPaused
                ? _ringBuffer.TryCopyFrameBySequence(_frozenFirstSeq + logicalIndex - 1, Span<byte>.Empty, out var prevRec, out _)
                : _ringBuffer.TryCopyFrame(logicalIndex - 1, Span<byte>.Empty, out prevRec, out _);
            if (prevOk && record.TimestampTicks >= prevRec.TimestampTicks)
            {
                var dtMs = (record.TimestampTicks - prevRec.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
                tsText += dtMs >= 1000.0 ? $"+{dtMs / 1000.0:F2}s " : $"+{dtMs:F1}ms ";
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
            if (!string.IsNullOrEmpty(mark)) markText = mark + " ";
        }

        var payload = _copyScratch.AsSpan(0, copied);
        endedWithNewline = payload.Length > 0 && (payload[^1] == '\n' || payload[^1] == '\r');
        if (_isHexMode && !_isInteractiveTerminalMode && record.Direction != FrameDirection.System)
        {
            bodyText = PayloadCodec.ToSpacedHex(payload, 512);
        }
        else
        {
            var trimLen = payload.Length;
            while (trimLen > 0 && (payload[trimLen - 1] == '\n' || payload[trimLen - 1] == '\r'))
            {
                trimLen--;
            }

            if (trimLen > 0)
            {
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

                if (!needsSanitize)
                {
                    bodyText = decoded;
                }
                else
                {
                    _bodySanitizeScratch.Clear();
                    _bodySanitizeScratch.EnsureCapacity(decoded.Length);
                    for (var i = 0; i < decoded.Length; i++)
                    {
                        var ch = decoded[i];
                        if (ch == '\x1B' && _enableAnsiColors) _bodySanitizeScratch.Append(ch);
                        else _bodySanitizeScratch.Append(ch < 0x20 && ch != '\t' ? '·' : ch);
                    }

                    bodyText = _bodySanitizeScratch.ToString();
                }
            }
        }

        return true;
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
