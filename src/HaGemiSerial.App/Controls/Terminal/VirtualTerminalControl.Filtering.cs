using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Routing;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
    private const int MaxFilterScanPerPass = 65_536;
    private static readonly long FilterSoftBudgetTicks = Stopwatch.Frequency * 4 / 1000;
    private static readonly long FilterHardBudgetTicks = Stopwatch.Frequency * 8 / 1000;

    private readonly record struct FilterCacheKey(
        long RulesVersion,
        long ChannelRulesVersion,
        int ChannelPaneIndex,
        ChannelRuleRouter? ChannelRouter,
        bool FilterOnlyMatching,
        bool ShowTxInRx,
        bool IsHexMode,
        bool EnableAnsiColors,
        string EncodingName,
        bool IsPaused,
        long FrozenFirstSeq,
        int FrozenLineCount,
        long ClearVersion,
        SlabRingBuffer? RingBuffer);

    private readonly List<long> _filteredSeqs = [];
    private readonly List<long> _filterBackScratch = [];
    private readonly List<AnsiSegment> _filterAnsiScratch = new(16);
    private readonly List<HighlightSpan> _filterEvalScratch = new(8);
    private ChannelRuleRouter? _channelRouter;
    private int _channelPaneIndex = -1;
    private FilterCacheKey _filterKey;
    private bool _filterCacheValid;
    private bool _filterScanComplete;
    private long _filterScannedFirstSeq;
    private long _filterScannedNextSeq;
    private bool _viewportSyncQueued;
    private bool _filterContinuationQueued;

    internal int RenderedRowCount => _renderedRows.Count;
    internal ChannelRuleRouter? ChannelRouter => _channelRouter;
    internal int ChannelPaneIndex => _channelPaneIndex;

    /// <summary>
    /// Attaches an independent multi-window channel router for this terminal pane.
    /// <paramref name="paneIndex"/>: &lt; 0 disables routing, 0 = #1 catch-all (unmatched), &gt;= 1 = #2..#N matched panes.
    /// When attached, HighlightEngine filter rules and FilterOnlyMatching do not affect row visibility.
    /// </summary>
    public void SetChannelRouteFilter(ChannelRuleRouter? router, int paneIndex)
    {
        var normalizedIndex = router is null ? -1 : paneIndex;
        if (ReferenceEquals(_channelRouter, router) && _channelPaneIndex == normalizedIndex)
        {
            return;
        }

        _channelRouter = router;
        _channelPaneIndex = normalizedIndex;
        _displayVersion++;
        ResetFilterCache();
        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);
        _scrollOffsetRow = _autoScroll ? maxOffset : Math.Min(_scrollOffsetRow, maxOffset);
        RaiseViewportChanged(total, visible);
        InvalidateVisual();
    }

    private bool IsRowFilteringActive =>
        !_isInteractiveTerminalMode && (
            _channelRouter is not null ||
            !_showTxInRx ||
            _highlightEngine is { HasActiveFilters: true } ||
            (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 }));

    private void ResetFilterCache()
    {
        _filterKey = default;
        _filterCacheValid = false;
        _filterScanComplete = false;
        _filteredSeqs.Clear();
        _filterBackScratch.Clear();
    }

    private void QueueViewportChanged()
    {
        if (_viewportSyncQueued) return;
        _viewportSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _viewportSyncQueued = false;
            if (IsRowFilteringActive)
            {
                RaiseViewportChanged(_filteredSeqs.Count, GetVisibleLineCount());
            }
            else
            {
                RaiseViewportChanged();
            }
        }, DispatcherPriority.Background);
    }

    private void QueueFilterContinuation()
    {
        if (_filterContinuationQueued || TopLevel.GetTopLevel(this) is null) return;
        _filterContinuationQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _filterContinuationQueued = false;
            if (!IsRowFilteringActive || _ringBuffer is null || _filterScanComplete || TopLevel.GetTopLevel(this) is null)
            {
                return;
            }

            var prevCount = _filteredSeqs.Count;
            SyncFilterIndex(0);
            if (_filteredSeqs.Count != prevCount)
            {
                var visible = GetVisibleLineCount();
                var maxOffset = Math.Max(0, _filteredSeqs.Count - visible);
                if (_autoScroll) _scrollOffsetRow = maxOffset;
                else if (_scrollOffsetRow > maxOffset) _scrollOffsetRow = maxOffset;
                RaiseViewportChanged(_filteredSeqs.Count, visible);
                InvalidateVisual();
            }
        }, DispatcherPriority.Background);
    }

    private (long DisplayFirstSeq, long ValidFirstSeq, long ValidLastSeq) SyncFilterIndex(
        int minVisibleNeeded = 0,
        long ensureDownToSeq = long.MaxValue)
    {
        if (_ringBuffer is null)
        {
            ResetFilterCache();
            return (0, 0, 0);
        }

        var stats = _ringBuffer.GetStats();
        var displayFirstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
        if (stats.Count == 0 || (_isPaused && _frozenLineCount <= 0))
        {
            _filteredSeqs.Clear();
            _filterCacheValid = true;
            _filterScanComplete = true;
            _filterScannedFirstSeq = _filterScannedNextSeq = displayFirstSeq;
            return (displayFirstSeq, stats.FirstSequenceId, stats.LastSequenceId);
        }

        long rangeFirstSeq;
        long rangeLastSeq;
        if (_isPaused)
        {
            rangeFirstSeq = Math.Max(_frozenFirstSeq, stats.FirstSequenceId);
            rangeLastSeq = Math.Min(_frozenFirstSeq + _frozenLineCount - 1, stats.LastSequenceId);
        }
        else
        {
            rangeFirstSeq = stats.FirstSequenceId;
            rangeLastSeq = stats.LastSequenceId;
        }

        if (rangeLastSeq < rangeFirstSeq)
        {
            _filteredSeqs.Clear();
            _filterCacheValid = true;
            _filterScanComplete = true;
            _filterScannedFirstSeq = _filterScannedNextSeq = displayFirstSeq;
            return (displayFirstSeq, stats.FirstSequenceId, stats.LastSequenceId);
        }

        var rulesVersion = _channelRouter is not null ? 0 : (_highlightEngine?.Version ?? 0);
        var channelRulesVersion = _channelRouter?.Version ?? 0;
        var key = new FilterCacheKey(
            rulesVersion,
            channelRulesVersion,
            _channelPaneIndex,
            _channelRouter,
            _channelRouter is null && _filterOnlyMatching,
            _showTxInRx,
            _isHexMode,
            _enableAnsiColors,
            _encodingName,
            _isPaused,
            _frozenFirstSeq,
            _frozenLineCount,
            _ringBuffer.ClearVersion,
            _ringBuffer);

        if (!_filterCacheValid || _filterKey != key)
        {
            _filterKey = key;
            _filterCacheValid = true;
            _filterScanComplete = false;
            _filteredSeqs.Clear();
            _filterScannedFirstSeq = rangeLastSeq + 1;
            _filterScannedNextSeq = rangeLastSeq + 1;
        }

        // If the ring buffer wrapped completely past everything scanned, restart from the newest tail.
        if (_filterScannedNextSeq < rangeFirstSeq)
        {
            _filteredSeqs.Clear();
            _filterScanComplete = false;
            _filterScannedFirstSeq = rangeLastSeq + 1;
            _filterScannedNextSeq = rangeLastSeq + 1;
        }
        else if (_filterScannedFirstSeq < rangeFirstSeq)
        {
            // Evict any cached sequences overwritten by the ring buffer.
            var dropIdx = _filteredSeqs.BinarySearch(rangeFirstSeq);
            var dropCount = dropIdx >= 0 ? dropIdx : ~dropIdx;
            if (dropCount > 0)
            {
                _filteredSeqs.RemoveRange(0, dropCount);
                if (!_autoScroll)
                {
                    _scrollOffsetRow = Math.Max(0, _scrollOffsetRow - dropCount);
                }
            }

            _filterScannedFirstSeq = rangeFirstSeq;
        }

        // Forward incremental scan for newly appended frames.
        // If a massive burst exceeded one pass, restart from the tail so latest matches display immediately.
        var forwardGap = rangeLastSeq - _filterScannedNextSeq + 1;
        if (forwardGap > MaxFilterScanPerPass)
        {
            _filteredSeqs.Clear();
            _filterScanComplete = false;
            _filterScannedFirstSeq = rangeLastSeq + 1;
            _filterScannedNextSeq = rangeLastSeq + 1;
        }
        else if (forwardGap > 0)
        {
            var evalHighlight = _channelRouter is null && (
                _highlightEngine is { HasActiveFilters: true }
                || (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 }));
            for (var seq = _filterScannedNextSeq; seq <= rangeLastSeq; seq++)
            {
                if (MatchesFilterSequence(seq, evalHighlight))
                {
                    _filteredSeqs.Add(seq);
                }
            }

            _filterScannedNextSeq = rangeLastSeq + 1;
        }

        // Backward scan to fill viewport and lazily index older history.
        if (_filterScannedFirstSeq > rangeFirstSeq)
        {
            var evalHighlight = _channelRouter is null && (
                _highlightEngine is { HasActiveFilters: true }
                || (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 }));
            var targetCount = Math.Max(minVisibleNeeded, 64);
            var startTicks = Stopwatch.GetTimestamp();
            var scanned = 0;
            _filterBackScratch.Clear();

            while (_filterScannedFirstSeq > rangeFirstSeq)
            {
                if (scanned >= MaxFilterScanPerPass) break;
                if ((scanned & 63) == 0 && scanned > 0)
                {
                    var elapsed = Stopwatch.GetTimestamp() - startTicks;
                    var needMore = (_filteredSeqs.Count + _filterBackScratch.Count < targetCount)
                        || _filterScannedFirstSeq > ensureDownToSeq;
                    if (elapsed >= FilterHardBudgetTicks || (!needMore && elapsed >= FilterSoftBudgetTicks))
                    {
                        break;
                    }
                }

                var seq = --_filterScannedFirstSeq;
                if (MatchesFilterSequence(seq, evalHighlight))
                {
                    _filterBackScratch.Add(seq);
                }

                scanned++;
            }

            if (_filterBackScratch.Count > 0)
            {
                _filterBackScratch.Reverse();
                var prepended = _filterBackScratch.Count;
                if (_filteredSeqs.Count == 0)
                {
                    _filteredSeqs.AddRange(_filterBackScratch);
                }
                else
                {
                    _filteredSeqs.InsertRange(0, _filterBackScratch);
                }

                if (!_autoScroll)
                {
                    _scrollOffsetRow += prepended;
                }

                _filterBackScratch.Clear();
            }
        }

        _filterScanComplete = _filterScannedFirstSeq <= rangeFirstSeq;
        if (!_filterScanComplete)
        {
            QueueFilterContinuation();
        }
        return (displayFirstSeq, stats.FirstSequenceId, stats.LastSequenceId);
    }

    private bool MatchesFilterSequence(long sequenceId, bool evalHighlight)
    {
        if (_ringBuffer is null) return false;

        if (_channelRouter is { } router)
        {
            var canUseCache = router.RulePaneCount <= 64;
            var clearVer = _ringBuffer.ClearVersion;
            if (canUseCache && router.TryGetCachedRoute(
                _ringBuffer,
                clearVer,
                sequenceId,
                _isHexMode,
                _enableAnsiColors,
                _encodingName,
                out var cachedDir,
                out var cachedMask))
            {
                var dir = (FrameDirection)cachedDir;
                if (dir == FrameDirection.System) return _channelPaneIndex == 0;
                if (dir == FrameDirection.Tx && !_showTxInRx) return false;
                return _channelPaneIndex == 0
                    ? cachedMask == 0
                    : ((cachedMask >> (_channelPaneIndex - 1)) & 1UL) != 0;
            }

            if (!_ringBuffer.TryCopyFrameBySequence(sequenceId, _copyScratch, out var chRecord, out var chCopied))
            {
                return false;
            }

            if (chRecord.Direction == FrameDirection.System)
            {
                if (canUseCache)
                {
                    router.StoreCachedRoute(_ringBuffer, clearVer, sequenceId, _isHexMode, _enableAnsiColors, _encodingName, (byte)FrameDirection.System, 0);
                }
                // System lines (open/close/bookmarks) stay in #1 catch-all pane only.
                return _channelPaneIndex == 0;
            }

            if (chRecord.Direction == FrameDirection.Tx && !_showTxInRx)
            {
                return false;
            }

            var channelBody = DecodeBodyText(_copyScratch.AsSpan(0, chCopied), chRecord.Direction, out _);
            if (_enableAnsiColors && !_isHexMode && AnsiParser.ContainsEscape(channelBody))
            {
                _filterAnsiScratch.Clear();
                _ansiPlainScratch.Clear();
                AnsiParser.ParseLine(channelBody, _filterAnsiScratch, _ansiPlainScratch);
                channelBody = _ansiPlainScratch.ToString();
            }

            if (canUseCache)
            {
                var mask = router.EvaluatePaneMask(channelBody, out var routerVer);
                router.StoreCachedRoute(_ringBuffer, clearVer, sequenceId, _isHexMode, _enableAnsiColors, _encodingName, (byte)chRecord.Direction, mask, routerVer);
                return _channelPaneIndex == 0
                    ? mask == 0
                    : ((mask >> (_channelPaneIndex - 1)) & 1UL) != 0;
            }

            return _channelPaneIndex == 0
                ? router.MatchesCatchAll(channelBody)
                : router.MatchesPane(_channelPaneIndex - 1, channelBody);
        }

        if (!_ringBuffer.TryCopyFrameBySequence(sequenceId, _copyScratch, out var record, out var copied))
        {
            return false;
        }

        if (record.Direction == FrameDirection.System) return true;
        if (record.Direction == FrameDirection.Tx)
        {
            if (!_showTxInRx) return false;
            return !(_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 });
        }

        if (!evalHighlight) return true;

        var body = DecodeBodyText(_copyScratch.AsSpan(0, copied), record.Direction, out _);
        if (_enableAnsiColors && !_isHexMode && AnsiParser.ContainsEscape(body))
        {
            _filterAnsiScratch.Clear();
            _ansiPlainScratch.Clear();
            AnsiParser.ParseLine(body, _filterAnsiScratch, _ansiPlainScratch);
            body = _ansiPlainScratch.ToString();
        }

        _filterEvalScratch.Clear();
        _highlightEngine!.EvaluateLine(body, _filterEvalScratch, out var wholeLine, out var filtered);
        if (filtered) return false;
        if (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 } && wholeLine is null && _filterEvalScratch.Count == 0)
        {
            return false;
        }

        return true;
    }
}
