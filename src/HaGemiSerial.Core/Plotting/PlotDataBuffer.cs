using System.Globalization;

namespace HaGemiSerial.Core.Plotting;

public sealed record PlotSeriesSnapshot(string Name, double[] Samples, double LatestValue);

public readonly record struct PlotAxisRange(int Count, long Origin, long End, long WindowStart, int PrimaryChannel);

public readonly record struct PlotChannelStats(
    int ChannelIndex,
    string Name,
    int SampleCount,
    double Latest,
    double Min,
    double Max,
    double Average,
    double PeakToPeak,
    double SampleRateHz);

public sealed class ReusablePlotSeries
{
    public string Name { get; set; } = string.Empty;
    public double[] Buffer { get; private set; } = new double[256];
    public double[] XBuffer { get; private set; } = new double[256];
    public long[] TimestampBuffer { get; private set; } = new long[256];
    public int Count { get; set; }
    public int TotalSampleCount { get; set; }
    public int StartSampleIndex { get; set; }
    public bool IsDecimated { get; set; }
    public double LatestValue { get; set; }

    public void EnsureCapacity(int required)
    {
        if (required <= Buffer.Length)
        {
            return;
        }

        var next = Math.Max(256, Buffer.Length);
        while (next < required)
        {
            next = next < 1_048_576 ? next * 2 : next + 1_048_576;
        }

        Buffer = new double[next];
        XBuffer = new double[next];
        TimestampBuffer = new long[next];
    }
}

/// <summary>
/// Thread-safe multi-channel real-time numeric store for the Skia 120fps Serial Plotter.
/// Dynamically allocates chunked 32 KB blocks according to actual usage and retains ALL received points
/// without overwriting history. Min-Max envelope decimation bounds emitted geometry by plot width;
/// snapshot scanning cost still scales with the number of samples in the visible range.
/// </summary>
public sealed class PlotDataBuffer
{
    public const int MaxChannels = 8;

    /// <summary>
    /// Legacy constant retained for API compatibility; channels now grow dynamically without a 4000-sample cap.
    /// </summary>
    public const int MaxSamplesPerChannel = 4000;

    private const int ChunkShift = 12;
    private const int ChunkSize = 1 << ChunkShift; // 4096 doubles = 32 KB (stays below 85 KB LOH threshold)
    private const int ChunkMask = ChunkSize - 1;
    private const int InitialChunkCapacity = 64;
    private const int SubBlockShift = 6; // 64 samples per level-1 summary block
    private const int SubBlockSize = 1 << SubBlockShift;
    private const int SubBlockMask = SubBlockSize - 1;
    private const int MidBlockShift = 9; // 512 samples per level-2 summary block
    private const int MidBlockSize = 1 << MidBlockShift;
    private const int MidBlockMask = MidBlockSize - 1;

    private struct BlockSummary
    {
        public double MinVal;
        public double MaxVal;
        public int MinIdx;
        public int MaxIdx;
    }

    private sealed class ChannelSeries
    {
        private readonly List<double[]> _chunks = [];
        private readonly List<long[]> _timestampChunks = [];
        private BlockSummary[] _subBlocks = [];
        private BlockSummary[] _midBlocks = [];
        private BlockSummary[] _chunkBlocks = [];
        private int _count;
        private double _min = double.PositiveInfinity;
        private double _max = double.NegativeInfinity;
        private double _sum;

        public ChannelSeries(string name) => Name = name;
        public string Name { get; }
        public int Count => _count;

        public (string Name, int Count, double[][] Values, long[][] Timestamps) SnapshotForExport() =>
            (Name, _count, _chunks.ToArray(), _timestampChunks.ToArray());

        private static void EnsureSummaryCapacity(ref BlockSummary[] array, int index)
        {
            if ((uint)index < (uint)array.Length)
            {
                return;
            }

            var nextLen = array.Length == 0 ? 16 : array.Length * 2;
            while (nextLen <= index)
            {
                nextLen *= 2;
            }

            Array.Resize(ref array, nextLen);
        }

        public void Push(double value, long timestampTicks)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            var idx = _count;
            var chunkIdx = idx >> ChunkShift;
            var offset = idx & ChunkMask;

            if (chunkIdx == 0)
            {
                if (_chunks.Count == 0)
                {
                    _chunks.Add(new double[InitialChunkCapacity]);
                    _timestampChunks.Add(new long[InitialChunkCapacity]);
                }
                else if (offset >= _chunks[0].Length)
                {
                    var nextLen = Math.Min(ChunkSize, _chunks[0].Length * 4);
                    var grown = new double[nextLen];
                    Array.Copy(_chunks[0], grown, _chunks[0].Length);
                    _chunks[0] = grown;

                    var grownTs = new long[nextLen];
                    Array.Copy(_timestampChunks[0], grownTs, _timestampChunks[0].Length);
                    _timestampChunks[0] = grownTs;
                }
            }
            else if (chunkIdx >= _chunks.Count)
            {
                _chunks.Add(new double[ChunkSize]);
                _timestampChunks.Add(new long[ChunkSize]);
            }

            _chunks[chunkIdx][offset] = value;
            _timestampChunks[chunkIdx][offset] = timestampTicks;

            // Maintain 3-level Min-Max summary pyramid (64 / 512 / 4096 samples) in O(1) per sample.
            var sb = idx >> SubBlockShift;
            if ((idx & SubBlockMask) == 0)
            {
                EnsureSummaryCapacity(ref _subBlocks, sb);
                _subBlocks[sb] = new BlockSummary { MinVal = value, MaxVal = value, MinIdx = idx, MaxIdx = idx };
            }
            else
            {
                ref var s = ref _subBlocks[sb];
                if (value < s.MinVal) { s.MinVal = value; s.MinIdx = idx; }
                if (value > s.MaxVal) { s.MaxVal = value; s.MaxIdx = idx; }
            }

            var mb = idx >> MidBlockShift;
            if ((idx & MidBlockMask) == 0)
            {
                EnsureSummaryCapacity(ref _midBlocks, mb);
                _midBlocks[mb] = new BlockSummary { MinVal = value, MaxVal = value, MinIdx = idx, MaxIdx = idx };
            }
            else
            {
                ref var m = ref _midBlocks[mb];
                if (value < m.MinVal) { m.MinVal = value; m.MinIdx = idx; }
                if (value > m.MaxVal) { m.MaxVal = value; m.MaxIdx = idx; }
            }

            if (offset == 0)
            {
                EnsureSummaryCapacity(ref _chunkBlocks, chunkIdx);
                _chunkBlocks[chunkIdx] = new BlockSummary { MinVal = value, MaxVal = value, MinIdx = idx, MaxIdx = idx };
            }
            else
            {
                ref var c = ref _chunkBlocks[chunkIdx];
                if (value < c.MinVal) { c.MinVal = value; c.MinIdx = idx; }
                if (value > c.MaxVal) { c.MaxVal = value; c.MaxIdx = idx; }
            }

            if (value < _min) _min = value;
            if (value > _max) _max = value;
            _sum += value;
            _count++;
        }

        public PlotChannelStats BuildStats(int channelIndex)
        {
            if (_count == 0)
            {
                return new PlotChannelStats(channelIndex, Name, 0, 0, 0, 0, 0, 0, 0);
            }

            var latest = GetAt(_count - 1);
            var min = double.IsFinite(_min) ? _min : latest;
            var max = double.IsFinite(_max) ? _max : latest;
            var avg = double.IsFinite(_sum) ? _sum / _count : latest;
            var vpp = max - min;
            var rateHz = 0.0;
            var rateWindow = Math.Min(_count, 64);
            if (rateWindow >= 2)
            {
                var dtTicks = GetTimestampAt(_count - 1) - GetTimestampAt(_count - rateWindow);
                if (dtTicks > 0)
                {
                    var hz = (rateWindow - 1) * (double)TimeSpan.TicksPerSecond / dtTicks;
                    if (double.IsFinite(hz) && hz >= 0) rateHz = hz;
                }
            }

            return new PlotChannelStats(channelIndex, Name, _count, latest, min, max, avg, vpp, rateHz);
        }

        public double GetAt(int index) => _chunks[index >> ChunkShift][index & ChunkMask];
        public long GetTimestampAt(int index) => _timestampChunks[index >> ChunkShift][index & ChunkMask];

        public int LowerBound(long ticks, bool upper = false)
        {
            var low = 0;
            var high = Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                var timestamp = GetTimestampAt(middle);
                if (timestamp < ticks || (upper && timestamp == ticks)) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        public void CopyLatestInto(ReusablePlotSeries dest, int maxPoints)
        {
            dest.Name = Name;
            dest.TotalSampleCount = _count;
            dest.IsDecimated = false;

            if (_count == 0)
            {
                dest.Count = 0;
                dest.StartSampleIndex = 0;
                dest.LatestValue = 0;
                return;
            }

            var take = maxPoints <= 0 ? _count : Math.Min(_count, maxPoints);
            dest.EnsureCapacity(take);
            var start = _count - take;
            dest.StartSampleIndex = start;
            dest.Count = take;

            for (var i = 0; i < take; i++)
            {
                var idx = start + i;
                dest.XBuffer[i] = idx;
                dest.TimestampBuffer[i] = GetTimestampAt(idx);
                dest.Buffer[i] = GetAt(idx);
            }

            dest.LatestValue = GetAt(_count - 1);
        }

        public void CopyViewportInto(
            ReusablePlotSeries dest,
            double viewStart,
            double viewEnd,
            int maxBuckets,
            ref double globalMin,
            ref double globalMax,
            long? timeStartTicks = null,
            long? timeEndTicks = null)
        {
            dest.Name = Name;
            dest.TotalSampleCount = _count;
            dest.LatestValue = _count > 0 ? GetAt(_count - 1) : 0;

            if (_count == 0 || viewEnd < 0 || viewStart > _count - 1)
            {
                dest.Count = 0;
                dest.StartSampleIndex = 0;
                dest.IsDecimated = false;
                return;
            }

            var maxIdx = _count - 1;
            var firstIdx = Math.Clamp((int)Math.Floor(viewStart) - 1, 0, maxIdx);
            var lastIdx = Math.Clamp((int)Math.Ceiling(viewEnd) + 1, 0, maxIdx);
            if (lastIdx < firstIdx)
            {
                dest.Count = 0;
                dest.StartSampleIndex = 0;
                dest.IsDecimated = false;
                return;
            }

            var visMinStart = Math.Clamp((int)Math.Floor(viewStart), 0, maxIdx);
            var visMinEnd = Math.Clamp((int)Math.Ceiling(viewEnd), 0, maxIdx);
            if (visMinStart > visMinEnd)
            {
                visMinStart = Math.Max(0, visMinStart - 1);
                visMinEnd = Math.Min(maxIdx, visMinEnd + 1);
            }

            var spanCount = lastIdx - firstIdx + 1;
            var bucketBudget = Math.Clamp(maxBuckets, 32, 4096);

            if (spanCount <= bucketBudget * 2)
            {
                dest.EnsureCapacity(spanCount);
                dest.IsDecimated = false;
                dest.StartSampleIndex = firstIdx;
                dest.Count = spanCount;

                for (var i = 0; i < spanCount; i++)
                {
                    var sampleIdx = firstIdx + i;
                    var v = GetAt(sampleIdx);
                    dest.XBuffer[i] = sampleIdx;
                    dest.TimestampBuffer[i] = GetTimestampAt(sampleIdx);
                    dest.Buffer[i] = v;
                    if (sampleIdx >= visMinStart && sampleIdx <= visMinEnd)
                    {
                        if (v < globalMin) globalMin = v;
                        if (v > globalMax) globalMax = v;
                    }
                }

                return;
            }

            if (timeStartTicks is { } startTicks
                && timeEndTicks is { } endTicks
                && endTicks > startTicks)
            {
                CopyTimeViewportInto(
                    dest,
                    firstIdx,
                    lastIdx,
                    visMinStart,
                    visMinEnd,
                    bucketBudget,
                    startTicks,
                    endTicks,
                    ref globalMin,
                    ref globalMax);
                return;
            }

            // Envelope decimation uses the 64/512/4096 Min-Max summary pyramid for O(buckets * log(span)) scanning.
            dest.EnsureCapacity(bucketBudget * 2 + 4);
            dest.IsDecimated = true;
            dest.StartSampleIndex = firstIdx;

            var outIdx = 0;
            var step = spanCount / (double)bucketBudget;
            for (var b = 0; b < bucketBudget; b++)
            {
                var bStart = firstIdx + (int)Math.Floor(b * step);
                var bEnd = b == bucketBudget - 1
                    ? lastIdx
                    : Math.Min(lastIdx, firstIdx + (int)Math.Floor((b + 1) * step) - 1);
                if (bEnd < bStart)
                {
                    bEnd = bStart;
                }

                FindMinMaxInRange(bStart, bEnd, out var minV, out var minI, out var maxV, out var maxI);

                if (bEnd >= visMinStart && bStart <= visMinEnd)
                {
                    if (minV < globalMin) globalMin = minV;
                    if (maxV > globalMax) globalMax = maxV;
                }

                if (minI == maxI)
                {
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt(minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
                else if (minI < maxI)
                {
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt(minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                    dest.XBuffer[outIdx] = maxI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt(maxI);
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                }
                else
                {
                    dest.XBuffer[outIdx] = maxI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt(maxI);
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt(minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
            }

            dest.Count = outIdx;
        }

        private void FindMinMaxInRange(
            int start,
            int end,
            out double minV,
            out int minI,
            out double maxV,
            out int maxI)
        {
            minI = start;
            maxI = start;
            minV = GetAt(start);
            maxV = minV;
            var idx = start + 1;
            if (idx > end)
            {
                return;
            }

            if (end - start < SubBlockSize)
            {
                ScanRawMinMax(idx, end, ref minV, ref minI, ref maxV, ref maxI);
                return;
            }

            // 1. Leading partial 64-sample sub-block
            var leadEnd = ((idx + SubBlockMask) & ~SubBlockMask) - 1;
            if (leadEnd >= idx)
            {
                var rawEnd = Math.Min(leadEnd, end);
                ScanRawMinMax(idx, rawEnd, ref minV, ref minI, ref maxV, ref maxI);
                idx = rawEnd + 1;
            }

            // 2. Aligned pyramid blocks (4096 -> 512 -> 64), preserving strict '<' / '>' earliest-index tie-breaking
            while (end - idx >= SubBlockSize - 1)
            {
                if ((idx & ChunkMask) == 0 && end - idx >= ChunkSize - 1)
                {
                    ref readonly var blk = ref _chunkBlocks[idx >> ChunkShift];
                    if (blk.MinVal < minV) { minV = blk.MinVal; minI = blk.MinIdx; }
                    if (blk.MaxVal > maxV) { maxV = blk.MaxVal; maxI = blk.MaxIdx; }
                    idx += ChunkSize;
                }
                else if ((idx & MidBlockMask) == 0 && end - idx >= MidBlockSize - 1)
                {
                    ref readonly var blk = ref _midBlocks[idx >> MidBlockShift];
                    if (blk.MinVal < minV) { minV = blk.MinVal; minI = blk.MinIdx; }
                    if (blk.MaxVal > maxV) { maxV = blk.MaxVal; maxI = blk.MaxIdx; }
                    idx += MidBlockSize;
                }
                else
                {
                    ref readonly var blk = ref _subBlocks[idx >> SubBlockShift];
                    if (blk.MinVal < minV) { minV = blk.MinVal; minI = blk.MinIdx; }
                    if (blk.MaxVal > maxV) { maxV = blk.MaxVal; maxI = blk.MaxIdx; }
                    idx += SubBlockSize;
                }
            }

            // 3. Trailing partial sub-block
            if (idx <= end)
            {
                ScanRawMinMax(idx, end, ref minV, ref minI, ref maxV, ref maxI);
            }
        }

        private void ScanRawMinMax(int from, int to, ref double minV, ref int minI, ref double maxV, ref int maxI)
        {
            var idx = from;
            while (idx <= to)
            {
                var chunk = _chunks[idx >> ChunkShift];
                var startOff = idx & ChunkMask;
                var endOff = Math.Min(ChunkMask, startOff + (to - idx));
                var baseIdx = idx - startOff;
                for (var off = startOff; off <= endOff; off++)
                {
                    var v = chunk[off];
                    if (v < minV)
                    {
                        minV = v;
                        minI = baseIdx + off;
                    }

                    if (v > maxV)
                    {
                        maxV = v;
                        maxI = baseIdx + off;
                    }
                }

                idx = baseIdx + endOff + 1;
            }
        }

        private void CopyTimeViewportInto(
            ReusablePlotSeries dest,
            int firstIdx,
            int lastIdx,
            int visibleStart,
            int visibleEnd,
            int bucketBudget,
            long viewStartTicks,
            long viewEndTicks,
            ref double globalMin,
            ref double globalMax)
        {
            dest.EnsureCapacity(bucketBudget * 2 + 4);
            dest.IsDecimated = true;
            dest.StartSampleIndex = firstIdx;
            var outputIndex = 0;

            if (firstIdx < visibleStart)
            {
                CopySampleTo(dest, outputIndex++, firstIdx);
            }

            var duration = viewEndTicks - viewStartTicks;
            var index = visibleStart;
            var usePyramid = visibleEnd - visibleStart > bucketBudget * 4;
            while (index <= visibleEnd)
            {
                var sampleTicks = GetTimestampAt(index);
                if (sampleTicks < viewStartTicks)
                {
                    index++;
                    continue;
                }
                if (sampleTicks > viewEndTicks) break;

                var bucket = GetTimeBucket(sampleTicks, viewStartTicks, duration, bucketBudget);
                double minValue;
                double maxValue;
                int minIndex;
                int maxIndex;

                if (usePyramid)
                {
                    // Timestamps are monotonic: gallop + binary-search exact bucket end, then query pyramid in O(log span).
                    var bucketStart = index;
                    var prevIn = bucketStart;
                    var step = 1;
                    var hi = visibleEnd + 1;
                    while (prevIn < visibleEnd)
                    {
                        var probe = step >= visibleEnd - prevIn ? visibleEnd : prevIn + step;
                        var t = GetTimestampAt(probe);
                        if (t > viewEndTicks || GetTimeBucket(t, viewStartTicks, duration, bucketBudget) != bucket)
                        {
                            hi = probe;
                            break;
                        }

                        prevIn = probe;
                        if (probe == visibleEnd)
                        {
                            break;
                        }

                        step = step < (1 << 29) ? step << 1 : step;
                    }

                    var lo = prevIn + 1;
                    while (lo < hi)
                    {
                        var mid = lo + ((hi - lo) >> 1);
                        var t = GetTimestampAt(mid);
                        if (t <= viewEndTicks && GetTimeBucket(t, viewStartTicks, duration, bucketBudget) == bucket)
                        {
                            lo = mid + 1;
                        }
                        else
                        {
                            hi = mid;
                        }
                    }

                    var bucketEnd = lo - 1;
                    FindMinMaxInRange(bucketStart, bucketEnd, out minValue, out minIndex, out maxValue, out maxIndex);
                    index = lo;
                }
                else
                {
                    minIndex = index;
                    maxIndex = index;
                    minValue = GetAt(index);
                    maxValue = minValue;
                    index++;

                    while (index <= visibleEnd)
                    {
                        sampleTicks = GetTimestampAt(index);
                        if (sampleTicks > viewEndTicks) break;
                        var nextBucket = GetTimeBucket(sampleTicks, viewStartTicks, duration, bucketBudget);
                        if (nextBucket != bucket) break;

                        var value = GetAt(index);
                        if (value < minValue)
                        {
                            minValue = value;
                            minIndex = index;
                        }
                        if (value > maxValue)
                        {
                            maxValue = value;
                            maxIndex = index;
                        }
                        index++;
                    }
                }

                if (minValue < globalMin) globalMin = minValue;
                if (maxValue > globalMax) globalMax = maxValue;
                if (minIndex <= maxIndex)
                {
                    CopySampleTo(dest, outputIndex++, minIndex);
                    if (minIndex != maxIndex) CopySampleTo(dest, outputIndex++, maxIndex);
                }
                else
                {
                    CopySampleTo(dest, outputIndex++, maxIndex);
                    CopySampleTo(dest, outputIndex++, minIndex);
                }
            }

            if (visibleEnd < lastIdx)
            {
                CopySampleTo(dest, outputIndex++, lastIdx);
            }

            dest.Count = outputIndex;
        }

        private static int GetTimeBucket(long ticks, long startTicks, long duration, int bucketBudget) =>
            Math.Clamp((int)(((ticks - startTicks) / (double)duration) * bucketBudget), 0, bucketBudget - 1);

        private void CopySampleTo(ReusablePlotSeries dest, int destinationIndex, int sampleIndex)
        {
            dest.XBuffer[destinationIndex] = sampleIndex;
            dest.TimestampBuffer[destinationIndex] = GetTimestampAt(sampleIndex);
            dest.Buffer[destinationIndex] = GetAt(sampleIndex);
        }

        public PlotSeriesSnapshot ToSnapshot()
        {
            var arr = new double[_count];
            var remaining = _count;
            var dstOffset = 0;
            for (var c = 0; c < _chunks.Count && remaining > 0; c++)
            {
                var chunk = _chunks[c];
                var copyLen = Math.Min(remaining, chunk.Length);
                Array.Copy(chunk, 0, arr, dstOffset, copyLen);
                dstOffset += copyLen;
                remaining -= copyLen;
            }

            var latest = _count > 0 ? arr[^1] : 0;
            return new PlotSeriesSnapshot(Name, arr, latest);
        }
    }

    private readonly Lock _sync = new();
    private readonly List<ChannelSeries> _channels = [];
    private readonly Dictionary<string, ChannelSeries> _byName = new(StringComparer.OrdinalIgnoreCase);
    private long _version;
    private long _lastTimestamp;

    public PlotAxisRange GetAxisRange(int maxPoints, bool timeAxis)
    {
        using (_sync.EnterScope())
        {
            var count = 0;
            var primary = 0;
            var origin = long.MaxValue;
            var end = 0L;
            for (var index = 0; index < _channels.Count; index++)
            {
                var channel = _channels[index];
                if (channel.Count > count)
                {
                    primary = index;
                    count = channel.Count;
                }
                if (!timeAxis || channel.Count == 0) continue;
                origin = Math.Min(origin, channel.GetTimestampAt(0));
                end = Math.Max(end, channel.GetTimestampAt(channel.Count - 1));
            }
            if (count == 0) return default;
            var primarySeries = _channels[primary];
            var windowStart = maxPoints > 0 && primarySeries.Count > maxPoints
                ? primarySeries.GetTimestampAt(primarySeries.Count - maxPoints)
                : timeAxis ? origin : 0;
            return timeAxis
                ? new(count, origin, end - origin, Math.Max(0, windowStart - origin), primary)
                : new(count, 0, count - 1, maxPoints > 0 ? Math.Max(0, count - maxPoints) : 0, primary);
        }
    }

    public long Version => Volatile.Read(ref _version);

    public int ChannelCount
    {
        get { using (_sync.EnterScope()) return _channels.Count; }
    }

    public int MaxSampleCount
    {
        get
        {
            using (_sync.EnterScope())
            {
                var max = 0;
                for (var i = 0; i < _channels.Count; i++)
                {
                    if (_channels[i].Count > max) max = _channels[i].Count;
                }

                return max;
            }
        }
    }

    public bool TryGetTimestamp(int channelIndex, int sampleIndex, out DateTimeOffset timestamp)
    {
        using (_sync.EnterScope())
        {
            if (channelIndex >= 0 && channelIndex < _channels.Count && sampleIndex >= 0 && sampleIndex < _channels[channelIndex].Count)
            {
                timestamp = new DateTimeOffset(_channels[channelIndex].GetTimestampAt(sampleIndex), TimeSpan.Zero);
                return true;
            }
        }
        timestamp = default;
        return false;
    }

    public int FindNearestSampleByTimestamp(int channelIndex, long utcTicks)
    {
        using (_sync.EnterScope())
        {
            return FindNearestSampleByTimestampCore(channelIndex, utcTicks);
        }
    }

    public bool TryGetNearestSampleByTimestamp(
        int channelIndex,
        long utcTicks,
        out int sampleIndex,
        out double value,
        out long timestampTicks)
    {
        using (_sync.EnterScope())
        {
            sampleIndex = FindNearestSampleByTimestampCore(channelIndex, utcTicks);
            if (sampleIndex >= 0)
            {
                var channel = _channels[channelIndex];
                value = channel.GetAt(sampleIndex);
                timestampTicks = channel.GetTimestampAt(sampleIndex);
                return true;
            }
        }

        value = 0;
        timestampTicks = 0;
        return false;
    }

    private int FindNearestSampleByTimestampCore(int channelIndex, long utcTicks)
    {
        if (channelIndex < 0 || channelIndex >= _channels.Count || _channels[channelIndex].Count == 0) return -1;
        var channel = _channels[channelIndex];
        var low = channel.LowerBound(utcTicks);
        if (low == channel.Count) return low - 1;
        if (low > 0 && utcTicks - channel.GetTimestampAt(low - 1) <= channel.GetTimestampAt(low) - utcTicks) return low - 1;
        return low;
    }

    public bool TryGetSample(int channelIndex, int sampleIndex, out double value)
    {
        using (_sync.EnterScope())
        {
            if (channelIndex >= 0 && channelIndex < _channels.Count)
            {
                var ch = _channels[channelIndex];
                if (sampleIndex >= 0 && sampleIndex < ch.Count)
                {
                    value = ch.GetAt(sampleIndex);
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    public void Clear()
    {
        using (_sync.EnterScope())
        {
            _channels.Clear();
            _byName.Clear();
            _lastTimestamp = 0;
            Interlocked.Increment(ref _version);
        }
    }

    public void FeedNamedValue(string name, double value)
    {
        if (string.IsNullOrWhiteSpace(name) || double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        using (_sync.EnterScope())
        {
            if (PushInternal(name.Trim(), value, DateTimeOffset.UtcNow.UtcTicks))
            {
                Interlocked.Increment(ref _version);
            }
        }
    }

    public void FeedBatch(IReadOnlyList<(string Name, double Value)> points, DateTimeOffset? timestamp = null)
    {
        if (points.Count == 0)
        {
            return;
        }

        var pushed = false;
        var ticks = (timestamp ?? DateTimeOffset.UtcNow).UtcTicks;
        using (_sync.EnterScope())
        {
            for (var i = 0; i < points.Count; i++)
            {
                var (name, value) = points[i];
                if (string.IsNullOrWhiteSpace(name) || !double.IsFinite(value))
                {
                    continue;
                }

                pushed |= PushInternal(name.Trim(), value, ticks);
            }

            if (pushed)
            {
                Interlocked.Increment(ref _version);
            }
        }
    }

    public int FeedTextLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return 0;
        }

        var parts = line.Split([',', ';', '\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return 0;
        }

        var named = new List<(string Key, double Value)>(8);
        var plainValues = new List<double>(8);

        foreach (var raw in parts)
        {
            var sep = raw.IndexOfAny([':', '=']);
            if (sep > 0 && sep + 1 < raw.Length)
            {
                var key = raw[..sep].Trim();
                var valSpan = raw.AsSpan(sep + 1).Trim();
                if (IsValidChannelKey(key)
                    && double.TryParse(valSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
                    && double.IsFinite(val))
                {
                    named.Add((key, val));
                    continue;
                }
            }

            if (named.Count == 0
                && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var plain)
                && double.IsFinite(plain))
            {
                if (plainValues.Count < MaxChannels)
                {
                    plainValues.Add(plain);
                }
            }
        }

        if (named.Count == 0 && plainValues.Count == 0)
        {
            return 0;
        }

        using (_sync.EnterScope())
        {
            var ticks = DateTimeOffset.UtcNow.UtcTicks;
            if (named.Count > 0)
            {
                var pushed = false;
                foreach (var (key, val) in named)
                {
                    pushed |= PushInternal(key, val, ticks);
                }

                if (pushed) Interlocked.Increment(ref _version);
                return named.Count;
            }

            var hasPushed = false;
            for (var i = 0; i < plainValues.Count; i++)
            {
                hasPushed |= PushInternal($"CH{i + 1}", plainValues[i], ticks);
            }

            if (hasPushed) Interlocked.Increment(ref _version);
            return plainValues.Count;
        }
    }

    /// <summary>
    /// Viewport-aware snapshot for interactive pan &amp; zoom rendering. Uses exact samples when zoomed in
    /// and Min-Max envelope decimation when the visible range exceeds <paramref name="maxBuckets"/> * 2.
    /// Hidden channels (bit <c>1u &lt;&lt; c</c> set in <paramref name="hiddenChannelMask"/>) are excluded
    /// from geometry decimation and auto-Y range calculation so visible channels scale cleanly.
    /// </summary>
    public int SnapshotViewport(
        List<ReusablePlotSeries> pool,
        double viewStart,
        double viewEnd,
        int maxBuckets,
        out int maxTotalSamples,
        out double minVal,
        out double maxVal,
        long? timeOrigin = null,
        uint hiddenChannelMask = 0)
    {
        minVal = double.PositiveInfinity;
        maxVal = double.NegativeInfinity;
        maxTotalSamples = 0;
        int channelCount;

        using (_sync.EnterScope())
        {
            channelCount = _channels.Count;
            for (var c = 0; c < channelCount; c++)
            {
                if (_channels[c].Count > maxTotalSamples)
                {
                    maxTotalSamples = _channels[c].Count;
                }
            }

            while (pool.Count < channelCount)
            {
                pool.Add(new ReusablePlotSeries());
            }

            var resolvedStart = double.IsFinite(viewStart) ? viewStart : 0.0;
            var resolvedEnd = double.IsFinite(viewEnd) && viewEnd >= resolvedStart
                ? viewEnd
                : Math.Max(0, maxTotalSamples - 1);

            for (var c = 0; c < channelCount; c++)
            {
                var channel = _channels[c];
                if (c < 32 && ((hiddenChannelMask >> c) & 1u) != 0)
                {
                    var dst = pool[c];
                    dst.Name = channel.Name;
                    dst.TotalSampleCount = channel.Count;
                    dst.LatestValue = channel.Count > 0 ? channel.GetAt(channel.Count - 1) : 0;
                    dst.Count = 0;
                    dst.StartSampleIndex = 0;
                    dst.IsDecimated = false;
                    continue;
                }

                var start = resolvedStart;
                var end = resolvedEnd;
                long? timeStartTicks = null;
                long? timeEndTicks = null;
                if (timeOrigin is { } origin && channel.Count > 0)
                {
                    timeStartTicks = origin + (long)Math.Round(resolvedStart);
                    timeEndTicks = origin + (long)Math.Round(resolvedEnd);
                    start = channel.LowerBound(origin + (long)Math.Round(start));
                    end = channel.LowerBound(origin + (long)Math.Round(end), upper: true) - 1;
                }
                channel.CopyViewportInto(
                    pool[c],
                    start,
                    end,
                    maxBuckets,
                    ref minVal,
                    ref maxVal,
                    timeStartTicks,
                    timeEndTicks);
            }
        }

        NormalizeMinMax(ref minVal, ref maxVal);
        return channelCount;
    }

    /// <summary>
    /// Captures O(channels) per-channel statistics (latest, min, max, average, peak-to-peak, sample rate)
    /// without scanning historical chunks.
    /// </summary>
    public void SnapshotChannelStats(List<PlotChannelStats> output)
    {
        output.Clear();
        using (_sync.EnterScope())
        {
            for (var i = 0; i < _channels.Count; i++)
            {
                output.Add(_channels[i].BuildStats(i));
            }
        }
    }

    /// <summary>
    /// Exports retained samples (full history or inclusive sample range) to RFC-4180 CSV text
    /// with UTC timestamps and elapsed milliseconds.
    /// </summary>
    public string ExportCsv(int? startSampleIndex = null, int? endSampleIndex = null, uint hiddenChannelMask = 0)
    {
        using (_sync.EnterScope())
        {
            if (_channels.Count == 0)
            {
                return string.Empty;
            }

            var selected = new List<(string Name, int Count, double[][] Values, long[][] Timestamps)>(_channels.Count);
            for (var i = 0; i < _channels.Count; i++)
            {
                if (i >= 32 || ((hiddenChannelMask >> i) & 1u) == 0)
                {
                    selected.Add(_channels[i].SnapshotForExport());
                }
            }

            if (selected.Count == 0)
            {
                for (var i = 0; i < _channels.Count; i++)
                {
                    selected.Add(_channels[i].SnapshotForExport());
                }
            }

            var maxSamples = 0;
            var originTicks = long.MaxValue;
            foreach (var ch in selected)
            {
                if (ch.Count > maxSamples) maxSamples = ch.Count;
                if (ch.Count > 0) originTicks = Math.Min(originTicks, ch.Timestamps[0][0]);
            }

            if (maxSamples == 0)
            {
                return string.Empty;
            }

            // Release _sync BEFORE formatting the CSV string so large exports never stall RX FeedBatch.
            return FormatCsvSnapshot(selected, maxSamples, originTicks, startSampleIndex, endSampleIndex);
        }
    }

    private static string FormatCsvSnapshot(
        List<(string Name, int Count, double[][] Values, long[][] Timestamps)> selected,
        int maxSamples,
        long originTicks,
        int? startSampleIndex,
        int? endSampleIndex)
    {
        var start = Math.Clamp(startSampleIndex ?? 0, 0, maxSamples - 1);
        var end = Math.Clamp(endSampleIndex ?? (maxSamples - 1), start, maxSamples - 1);
        var estimatedBytes = (long)(end - start + 2) * (32L + selected.Count * 12L);
        var initialCapacity = (int)Math.Clamp(estimatedBytes, 256L, 16L * 1024 * 1024);
        var sb = new System.Text.StringBuilder(initialCapacity);
        sb.Append("SampleIndex,TimestampUtc,ElapsedMs");
        foreach (var ch in selected)
        {
            sb.Append(',');
            AppendCsvEscaped(sb, ch.Name);
        }
        sb.AppendLine();

        for (var row = start; row <= end; row++)
        {
            var chunkIdx = row >> ChunkShift;
            var offset = row & ChunkMask;
            long rowTicks = 0;
            var hasTicks = false;
            for (var c = 0; c < selected.Count; c++)
            {
                if (row < selected[c].Count)
                {
                    rowTicks = selected[c].Timestamps[chunkIdx][offset];
                    hasTicks = true;
                    break;
                }
            }

            sb.Append(row.ToString(CultureInfo.InvariantCulture));
            sb.Append(',');
            if (hasTicks)
            {
                var dto = new DateTimeOffset(rowTicks, TimeSpan.Zero);
                sb.Append(dto.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                sb.Append(',');
                var elapsedMs = (rowTicks - originTicks) / (double)TimeSpan.TicksPerMillisecond;
                sb.Append(elapsedMs.ToString("F3", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(',');
            }

            for (var c = 0; c < selected.Count; c++)
            {
                sb.Append(',');
                if (row < selected[c].Count)
                {
                    sb.Append(selected[c].Values[chunkIdx][offset].ToString("G15", CultureInfo.InvariantCulture));
                }
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendCsvEscaped(System.Text.StringBuilder sb, string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        sb.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal));
        sb.Append('"');
    }

    /// <summary>
    /// Snapshot copying all retained samples into caller-reused <see cref="ReusablePlotSeries"/> buffers.
    /// </summary>
    public int SnapshotInto(List<ReusablePlotSeries> pool, out double minVal, out double maxVal) =>
        SnapshotInto(pool, maxPoints: 0, out minVal, out maxVal);

    /// <summary>
    /// Snapshot copying the latest <paramref name="maxPoints"/> samples (or all samples when &lt;= 0)
    /// into caller-reused <see cref="ReusablePlotSeries"/> buffers.
    /// </summary>
    public int SnapshotInto(List<ReusablePlotSeries> pool, int maxPoints, out double minVal, out double maxVal)
    {
        minVal = double.PositiveInfinity;
        maxVal = double.NegativeInfinity;
        int channelCount;

        using (_sync.EnterScope())
        {
            channelCount = _channels.Count;
            while (pool.Count < channelCount)
            {
                pool.Add(new ReusablePlotSeries());
            }

            for (var c = 0; c < channelCount; c++)
            {
                var dst = pool[c];
                _channels[c].CopyLatestInto(dst, maxPoints);
                for (var i = 0; i < dst.Count; i++)
                {
                    var v = dst.Buffer[i];
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }
        }

        NormalizeMinMax(ref minVal, ref maxVal);
        return channelCount;
    }

    public void Snapshot(List<PlotSeriesSnapshot> output, out double minVal, out double maxVal)
    {
        output.Clear();
        minVal = double.PositiveInfinity;
        maxVal = double.NegativeInfinity;

        using (_sync.EnterScope())
        {
            foreach (var ch in _channels)
            {
                var snap = ch.ToSnapshot();
                output.Add(snap);
                foreach (var v in snap.Samples)
                {
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }
        }

        NormalizeMinMax(ref minVal, ref maxVal);
    }

    private static void NormalizeMinMax(ref double minVal, ref double maxVal)
    {
        if (double.IsInfinity(minVal) || double.IsInfinity(maxVal))
        {
            minVal = 0;
            maxVal = 1;
        }
        else if (Math.Abs(maxVal - minVal) < 1e-9)
        {
            minVal -= 1.0;
            maxVal += 1.0;
        }
    }

    private bool PushInternal(string name, double value, long timestampTicks)
    {
        if (!_byName.TryGetValue(name, out var ch))
        {
            if (_channels.Count >= MaxChannels)
            {
                return false;
            }

            ch = new ChannelSeries(name);
            _channels.Add(ch);
            _byName[name] = ch;
        }

        _lastTimestamp = Math.Max(_lastTimestamp, timestampTicks);
        ch.Push(value, _lastTimestamp);
        return true;
    }

    private static bool IsValidChannelKey(string key)
    {
        if (key.Length is 0 or > 24)
        {
            return false;
        }

        var hasLetter = false;
        foreach (var c in key)
        {
            if (char.IsLetter(c)) hasLetter = true;
            else if (!char.IsDigit(c) && c != '_' && c != '-' && c != '.') return false;
        }

        return hasLetter;
    }
}
