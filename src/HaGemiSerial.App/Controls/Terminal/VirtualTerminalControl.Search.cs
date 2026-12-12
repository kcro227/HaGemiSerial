using System.Text;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
    private CancellationTokenSource? _searchCts;
    private string _searchQuery = string.Empty;
    private readonly List<int> _searchMatches = [];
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

        var total = GetEffectiveTotalLines();
        var scanStart = Math.Max(0, total - 100_000);
        for (var i = scanStart; i < total; i++)
        {
            if (TryGetFormattedLine(i, out var text, out _)
                && text.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
            {
                _searchMatches.Add(i);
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
        CancelAndDisposeSearchCts();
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
        var stripAnsi = _enableAnsiColors && !isHex;
        var enc = _encoding;
        var isPaused = _isPaused;
        var frozenFirstSeq = _frozenFirstSeq;
        var total = GetEffectiveTotalLines();

        List<int> hits;
        try
        {
            hits = await Task.Run(() => TerminalSearchEngine.SearchRingBuffer(
                rb,
                needle,
                isHex,
                stripAnsi,
                enc,
                isPaused,
                frozenFirstSeq,
                total,
                maxScanRows: 250_000,
                span => PayloadCodec.ToSpacedHex(span),
                ct), ct);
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
        ScrollToRowCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1, false);
    }

    public (int MatchCount, int CurrentNumber) NavigateSearch(bool next)
    {
        if (_searchMatches.Count == 0) return (0, 0);

        _currentSearchMatchIdx = next
            ? (_currentSearchMatchIdx + 1) % _searchMatches.Count
            : (_currentSearchMatchIdx - 1 + _searchMatches.Count) % _searchMatches.Count;

        ScrollToRowCentered(_searchMatches[_currentSearchMatchIdx]);
        return (_searchMatches.Count, _currentSearchMatchIdx + 1);
    }

    public string ExportDisplayText(int maxLines = 100_000)
    {
        var total = GetEffectiveTotalLines();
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
