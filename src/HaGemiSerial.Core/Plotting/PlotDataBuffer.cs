using System.Globalization;

namespace HaGemiSerial.Core.Plotting;

public sealed record PlotSeriesSnapshot(string Name, double[] Samples, double LatestValue);

public readonly record struct PlotAxisRange(int Count, long Origin, long End, long WindowStart, int PrimaryChannel);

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

    private sealed class ChannelSeries
    {
        private readonly List<double[]> _chunks = [];
        private readonly List<long[]> _timestampChunks = [];
        private int _count;

        public ChannelSeries(string name) => Name = name;
        public string Name { get; }
        public int Count => _count;

        public void Push(double value, long timestampTicks)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            var chunkIdx = _count >> ChunkShift;
            var offset = _count & ChunkMask;

            if (chunkIdx == 0)
            {
                if (_chunks.Count == 0)
                {
                    _chunks.Add(new double[InitialChunkCapacity]);
                }
                else if (offset >= _chunks[0].Length)
                {
                    var nextLen = Math.Min(ChunkSize, _chunks[0].Length * 4);
                    var grown = new double[nextLen];
                    Array.Copy(_chunks[0], grown, _chunks[0].Length);
                    _chunks[0] = grown;
                }
            }
            else if (chunkIdx >= _chunks.Count)
            {
                _chunks.Add(new double[ChunkSize]);
            }

            _chunks[chunkIdx][offset] = value;
            if (chunkIdx >= _timestampChunks.Count) _timestampChunks.Add(new long[ChunkSize]);
            _timestampChunks[chunkIdx][offset] = timestampTicks;
            _count++;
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

            // Envelope decimation bounds emitted geometry, while scanning remains proportional to visible samples.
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

                var minI = bStart;
                var maxI = bStart;
                var minV = GetAt(bStart);
                var maxV = minV;

                for (var idx = bStart + 1; idx <= bEnd; idx++)
                {
                    var v = GetAt(idx);
                    if (v < minV)
                    {
                        minV = v;
                        minI = idx;
                    }

                    if (v > maxV)
                    {
                        maxV = v;
                        maxI = idx;
                    }
                }

                if (bEnd >= visMinStart && bStart <= visMinEnd)
                {
                    if (minV < globalMin) globalMin = minV;
                    if (maxV > globalMax) globalMax = maxV;
                }

                if (minI == maxI)
                {
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt((int)minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
                else if (minI < maxI)
                {
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt((int)minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                    dest.XBuffer[outIdx] = maxI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt((int)maxI);
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                }
                else
                {
                    dest.XBuffer[outIdx] = maxI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt((int)maxI);
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                    dest.XBuffer[outIdx] = minI;
                    dest.TimestampBuffer[outIdx] = GetTimestampAt((int)minI);
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
            }

            dest.Count = outIdx;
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
                var minIndex = index;
                var maxIndex = index;
                var minValue = GetAt(index);
                var maxValue = minValue;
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
    /// Viewport-aware snapshot for interactive pan & zoom rendering. Uses exact samples when zoomed in
    /// and Min-Max envelope decimation when the visible range exceeds <paramref name="maxBuckets"/> * 2.
    /// </summary>
    public int SnapshotViewport(
        List<ReusablePlotSeries> pool,
        double viewStart,
        double viewEnd,
        int maxBuckets,
        out int maxTotalSamples,
        out double minVal,
        out double maxVal,
        long? timeOrigin = null)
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
