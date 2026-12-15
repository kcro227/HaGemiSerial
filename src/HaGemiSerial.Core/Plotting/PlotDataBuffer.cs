using System.Globalization;

namespace HaGemiSerial.Core.Plotting;

public sealed record PlotSeriesSnapshot(string Name, double[] Samples, double LatestValue);

public sealed class ReusablePlotSeries
{
    public string Name { get; set; } = string.Empty;
    public double[] Buffer { get; private set; } = new double[256];
    public double[] XBuffer { get; private set; } = new double[256];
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
    }
}

/// <summary>
/// Thread-safe multi-channel real-time numeric store for the Skia 120fps Serial Plotter.
/// Dynamically allocates chunked 32 KB blocks according to actual usage and retains ALL received points
/// without overwriting history. Supports O(plotWidth) Min-Max envelope viewport snapshots for smooth
/// pan and zoom even with millions of retained samples.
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
        private int _count;

        public ChannelSeries(string name) => Name = name;
        public string Name { get; }
        public int Count => _count;

        public void Push(double value)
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
            _count++;
        }

        public double GetAt(int index) => _chunks[index >> ChunkShift][index & ChunkMask];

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
            ref double globalMax)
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
                    dest.Buffer[i] = v;
                    if (sampleIdx >= visMinStart && sampleIdx <= visMinEnd)
                    {
                        if (v < globalMin) globalMin = v;
                        if (v > globalMax) globalMax = v;
                    }
                }

                return;
            }

            // Min-Max envelope decimation: O(bucketBudget) points while preserving 100% of peaks and valleys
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
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
                else if (minI < maxI)
                {
                    dest.XBuffer[outIdx] = minI;
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                    dest.XBuffer[outIdx] = maxI;
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                }
                else
                {
                    dest.XBuffer[outIdx] = maxI;
                    dest.Buffer[outIdx] = maxV;
                    outIdx++;
                    dest.XBuffer[outIdx] = minI;
                    dest.Buffer[outIdx] = minV;
                    outIdx++;
                }
            }

            dest.Count = outIdx;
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
            PushInternal(name.Trim(), value);
            Interlocked.Increment(ref _version);
        }
    }

    public void FeedBatch(IReadOnlyList<(string Name, double Value)> points)
    {
        if (points.Count == 0)
        {
            return;
        }

        var pushed = false;
        using (_sync.EnterScope())
        {
            for (var i = 0; i < points.Count; i++)
            {
                var (name, value) = points[i];
                if (string.IsNullOrWhiteSpace(name) || !double.IsFinite(value))
                {
                    continue;
                }

                PushInternal(name.Trim(), value);
                pushed = true;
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
            if (named.Count > 0)
            {
                foreach (var (key, val) in named)
                {
                    PushInternal(key, val);
                }

                Interlocked.Increment(ref _version);
                return named.Count;
            }

            for (var i = 0; i < plainValues.Count; i++)
            {
                PushInternal($"CH{i + 1}", plainValues[i]);
            }

            Interlocked.Increment(ref _version);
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
        out double maxVal)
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
                _channels[c].CopyViewportInto(
                    pool[c],
                    resolvedStart,
                    resolvedEnd,
                    maxBuckets,
                    ref minVal,
                    ref maxVal);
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

    private void PushInternal(string name, double value)
    {
        if (!_byName.TryGetValue(name, out var ch))
        {
            if (_channels.Count >= MaxChannels)
            {
                return;
            }

            ch = new ChannelSeries(name);
            _channels.Add(ch);
            _byName[name] = ch;
        }

        ch.Push(value);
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
