using System.Buffers;
using System.Diagnostics;
using System.Text;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
    private CancellationTokenSource? _searchCts;
    private string _searchQuery = string.Empty;
    private readonly List<long> _searchMatches = [];
    private int _currentSearchMatchIdx = -1;

    public string SearchQuery => _searchQuery;
    public int SearchMatchCount => _searchMatches.Count;
    public int CurrentSearchMatchNumber => _currentSearchMatchIdx >= 0 ? _currentSearchMatchIdx + 1 : 0;

    private void CancelAndDisposeSearchCts()
    {
        var old = Interlocked.Exchange(ref _searchCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            old.Dispose();
        }
    }

    private Func<FrameRecord, string, bool>? BuildSearchRowFilter()
    {
        if (!IsRowFilteringActive) return null;
        var showTxInRx = _showTxInRx;
        var channelRouter = _channelRouter;
        var channelPaneIndex = _channelPaneIndex;
        var highlightEngine = _highlightEngine;
        var filterOnlyMatching = _filterOnlyMatching;
        var evalHighlight = channelRouter is null && (
            highlightEngine is { HasActiveFilters: true }
            || (filterOnlyMatching && highlightEngine is { ActiveRuleCount: > 0 }));
        var localHighlights = evalHighlight ? new List<HighlightSpan>(4) : null;

        return (record, bodyText) =>
        {
            if (channelRouter is not null)
            {
                if (record.Direction == FrameDirection.System) return channelPaneIndex == 0;
                if (record.Direction == FrameDirection.Tx && !showTxInRx) return false;
                return channelPaneIndex == 0
                    ? channelRouter.MatchesCatchAll(bodyText)
                    : channelRouter.MatchesPane(channelPaneIndex - 1, bodyText);
            }

            if (record.Direction == FrameDirection.System) return true;
            if (record.Direction == FrameDirection.Tx)
            {
                if (!showTxInRx) return false;
                return !(filterOnlyMatching && highlightEngine is { ActiveRuleCount: > 0 });
            }

            if (!evalHighlight || highlightEngine is null) return true;
            localHighlights!.Clear();
            highlightEngine.EvaluateLine(bodyText, localHighlights, out var wholeRule, out var filteredOut);
            if (filteredOut) return false;
            if (filterOnlyMatching && highlightEngine.ActiveRuleCount > 0 && wholeRule is null && localHighlights.Count == 0)
            {
                return false;
            }

            return true;
        };
    }

    public (int MatchCount, int CurrentNumber) Search(string query, bool forward = true)
    {
        CancelAndDisposeSearchCts();
        _searchQuery = query ?? string.Empty;
        _searchMatches.Clear();
        _currentSearchMatchIdx = -1;

        if (string.IsNullOrWhiteSpace(_searchQuery) || (_ringBuffer is null && _terminalScreen is null))
        {
            InvalidateVisual();
            return (0, 0);
        }

        if (_isInteractiveTerminalMode && _terminalScreen is { } vt)
        {
            var (baseIdx, vtTotal) = vt.GetHistoryRange();
            var rows = new List<TerminalCell[]>(vtTotal);
            vt.SnapshotViewport(0, vtTotal, rows, out _, out _, out _);
            for (var i = 0; i < rows.Count; i++)
            {
                if (Vt100ScreenBuffer.RowToTrimmedString(rows[i]).Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
                {
                    _searchMatches.Add(baseIdx + i);
                }
            }
        }
        else if (_ringBuffer is { } rb)
        {
            var stats = rb.GetStats();
            var firstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
            var total = _isPaused ? _frozenLineCount : stats.Count;
            var hits = TerminalSearchEngine.SearchRingBufferSequences(
                rb,
                _searchQuery,
                _isHexMode,
                _enableAnsiColors && !_isHexMode,
                _encoding,
                firstSeq,
                total,
                maxScanRows: 100_000,
                span => PayloadCodec.ToSpacedHex(span),
                BuildSearchRowFilter());
            _searchMatches.AddRange(hits);
        }

        if (_searchMatches.Count == 0)
        {
            InvalidateVisual();
            return (0, 0);
        }

        _currentSearchMatchIdx = forward ? _searchMatches.Count - 1 : 0;
        ScrollToSequenceCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1);
    }

    public async Task<(int MatchCount, int CurrentNumber, bool Cancelled)> SearchAsync(string query, bool forward = true)
    {
        CancelAndDisposeSearchCts();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;

        _searchQuery = query ?? string.Empty;
        _searchMatches.Clear();
        _currentSearchMatchIdx = -1;

        if (string.IsNullOrWhiteSpace(_searchQuery) || (_ringBuffer is null && _terminalScreen is null))
        {
            InvalidateVisual();
            return (0, 0, false);
        }

        var needle = _searchQuery;
        List<long> hits;
        try
        {
            if (_isInteractiveTerminalMode && _terminalScreen is { } vt)
            {
                hits = await Task.Run(() =>
                {
                    var (baseIdx, vtTotal) = vt.GetHistoryRange();
                    var rows = new List<TerminalCell[]>(vtTotal);
                    vt.SnapshotViewport(0, vtTotal, rows, out _, out _, out _);
                    var found = new List<long>();
                    for (var i = 0; i < rows.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Vt100ScreenBuffer.RowToTrimmedString(rows[i]).Contains(needle, StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(baseIdx + i);
                        }
                    }

                    return found;
                }, ct);
            }
            else if (_ringBuffer is { } rb)
            {
                var isHex = _isHexMode;
                var stripAnsi = _enableAnsiColors && !isHex;
                var enc = _encoding;
                var stats = rb.GetStats();
                var firstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
                var total = _isPaused ? _frozenLineCount : stats.Count;
                var rowFilter = BuildSearchRowFilter();

                hits = await Task.Run(() => TerminalSearchEngine.SearchRingBufferSequences(
                    rb,
                    needle,
                    isHex,
                    stripAnsi,
                    enc,
                    firstSeq,
                    total,
                    maxScanRows: 250_000,
                    span => PayloadCodec.ToSpacedHex(span),
                    rowFilter,
                    ct), ct);
            }
            else
            {
                hits = [];
            }
        }
        catch (OperationCanceledException)
        {
            return (0, 0, true);
        }

        if (ct.IsCancellationRequested || !ReferenceEquals(_searchCts, cts))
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
        ScrollToSequenceCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1, false);
    }

    public (int MatchCount, int CurrentNumber) NavigateSearch(bool next)
    {
        if (_searchMatches.Count == 0) return (0, 0);

        _currentSearchMatchIdx = next
            ? (_currentSearchMatchIdx + 1) % _searchMatches.Count
            : (_currentSearchMatchIdx - 1 + _searchMatches.Count) % _searchMatches.Count;

        ScrollToSequenceCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1);
    }

    public Task<string> ExportDisplayTextAsync(int maxLines = 100_000)
    {
        if (_isInteractiveTerminalMode && _terminalScreen is { } vt)
        {
            return Task.Run(() => TerminalSearchEngine.ExportVt100ScreenText(vt, maxLines));
        }

        var buffer = _ringBuffer;
        if (buffer is null) return Task.FromResult(string.Empty);

        var encoding = _encoding;
        var isHex = _isHexMode;
        var enableAnsiColors = _enableAnsiColors;
        var showTs = _showTimestamp;
        var showDelta = _showDeltaTime;
        var tsFmt = _timestampFormat;
        var tsTpl = _timestampCustomTemplate;
        var showTxInRx = _showTxInRx;
        var rxMark = _rxMark;
        var txMark = _txMark;
        var isPaused = _isPaused;
        var frozenFirstSeq = _frozenFirstSeq;
        var frozenCount = _frozenLineCount;
        var filterOnlyMatching = _filterOnlyMatching;
        var highlightEngine = _highlightEngine;
        var channelRouter = _channelRouter;
        var channelPaneIndex = _channelPaneIndex;

        return Task.Run(() =>
        {
            var stats = buffer.GetStats();
            var baseSeq = isPaused ? frozenFirstSeq : stats.FirstSequenceId;
            var total = isPaused ? frozenCount : stats.Count;
            if (total == 0) return string.Empty;

            var start = Math.Max(0, total - maxLines);
            var sb = new StringBuilder(Math.Min(total - start, 8192) * 64);
            var localBuf = ArrayPool<byte>.Shared.Rent(8192);
            var localAnsiRuns = new List<AnsiSegment>(8);
            var localAnsiPlain = new StringBuilder(256);
            var localHighlights = new List<HighlightSpan>(4);
            long prevTicks = 0;

            try
            {
                for (var i = start; i < total; i++)
                {
                    var seq = baseSeq + i;
                    if (!buffer.TryCopyFrameBySequence(seq, localBuf, out var rec, out var copied)) continue;
                    if (rec.Length > copied && rec.Length <= 1024 * 1024)
                    {
                        ArrayPool<byte>.Shared.Return(localBuf);
                        localBuf = ArrayPool<byte>.Shared.Rent(rec.Length);
                        if (!buffer.TryCopyFrameBySequence(seq, localBuf, out rec, out copied)) continue;
                    }
                    if (!showTxInRx && rec.Direction == FrameDirection.Tx) continue;

                    var payload = localBuf.AsSpan(0, copied);
                    string bodyLine;
                    if (isHex && rec.Direction != FrameDirection.System)
                    {
                        bodyLine = PayloadCodec.ToSpacedHex(payload, 512);
                    }
                    else
                    {
                        var trimLen = payload.Length;
                        while (trimLen > 0 && (payload[trimLen - 1] == '\n' || payload[trimLen - 1] == '\r')) trimLen--;
                        if (trimLen > 0)
                        {
                            var decoded = encoding.GetString(payload[..trimLen]);
                            if (enableAnsiColors && AnsiParser.ContainsEscape(decoded))
                            {
                                localAnsiRuns.Clear();
                                localAnsiPlain.Clear();
                                AnsiParser.ParseLine(decoded, localAnsiRuns, localAnsiPlain);
                                bodyLine = localAnsiPlain.ToString();
                            }
                            else
                            {
                                bodyLine = decoded;
                            }
                        }
                        else
                        {
                            bodyLine = string.Empty;
                        }
                    }

                    if (channelRouter is not null)
                    {
                        if (rec.Direction == FrameDirection.System)
                        {
                            if (channelPaneIndex != 0) continue;
                        }
                        else
                        {
                            var visibleByChannel = channelPaneIndex == 0
                                ? channelRouter.MatchesCatchAll(bodyLine)
                                : channelRouter.MatchesPane(channelPaneIndex - 1, bodyLine);
                            if (!visibleByChannel) continue;
                        }
                    }
                    else if (highlightEngine is not null && rec.Direction != FrameDirection.Tx && rec.Direction != FrameDirection.System)
                    {
                        localHighlights.Clear();
                        highlightEngine.EvaluateLine(bodyLine, localHighlights, out var wholeRule, out var filteredOut);
                        if (filteredOut) continue;
                        if (filterOnlyMatching && highlightEngine.ActiveRuleCount > 0 && wholeRule is null && localHighlights.Count == 0)
                        {
                            continue;
                        }
                    }

                    if (showTs && tsFmt != "none")
                    {
                        var deltaSec = (rec.TimestampTicks - AnchorTicks) / (double)Stopwatch.Frequency;
                        var localDt = AnchorUtc.AddSeconds(deltaSec).ToLocalTime();
                        var ts = TimestampFormatter.FormatTimestamp(localDt, tsFmt, tsTpl);
                        if (!string.IsNullOrEmpty(ts)) sb.Append(ts).Append(' ');
                    }

                    if (showDelta && prevTicks > 0 && rec.TimestampTicks >= prevTicks)
                    {
                        var dtMs = (rec.TimestampTicks - prevTicks) * 1000.0 / Stopwatch.Frequency;
                        sb.Append(dtMs >= 1000.0 ? $"+{dtMs / 1000.0:F2}s " : $"+{dtMs:F1}ms ");
                    }
                    prevTicks = rec.TimestampTicks;

                    if (rec.Direction == FrameDirection.Rx && !string.IsNullOrEmpty(rxMark))
                    {
                        sb.Append(rxMark).Append(' ');
                    }
                    else if (rec.Direction == FrameDirection.Tx && !string.IsNullOrEmpty(txMark))
                    {
                        sb.Append(txMark).Append(' ');
                    }

                    sb.AppendLine(bodyLine);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(localBuf);
            }

            return sb.ToString();
        });
    }

    public string ExportDisplayText(int maxLines = 100_000)
    {
        var total = GetRawTotalLines();
        if (total == 0) return string.Empty;

        var start = Math.Max(0, total - maxLines);
        var sb = new StringBuilder();

        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            return TerminalSearchEngine.ExportVt100ScreenText(_terminalScreen, maxLines);
        }

        for (var i = start; i < total; i++)
        {
            if (TryGetFormattedLine(i, out var line, out _))
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }
}
