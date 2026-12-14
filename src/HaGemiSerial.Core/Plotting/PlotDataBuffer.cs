using System.Globalization;

namespace HaGemiSerial.Core.Plotting;

public sealed record PlotSeriesSnapshot(string Name, double[] Samples, double LatestValue);

public sealed class ReusablePlotSeries
{
    public string Name { get; set; } = string.Empty;
    public double[] Buffer { get; } = new double[PlotDataBuffer.MaxSamplesPerChannel];
    public int Count { get; set; }
    public double LatestValue { get; set; }
}

/// <summary>
/// Thread-safe multi-channel real-time numeric ring buffer for the Skia 120fps Serial Plotter.
/// Automatically parses key:value / key=value pairs (e.g. "temp:25.4, hum=60.1") or plain CSV numbers.
/// </summary>
public sealed class PlotDataBuffer
{
    public const int MaxChannels = 8;
    public const int MaxSamplesPerChannel = 4000;

    private sealed class ChannelRing
    {
        private readonly double[] _ring = new double[MaxSamplesPerChannel];
        private int _head;
        private int _count;

        public ChannelRing(string name) => Name = name;
        public string Name { get; }

        public void Push(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            _ring[_head] = value;
            _head = (_head + 1) % MaxSamplesPerChannel;
            if (_count < MaxSamplesPerChannel)
            {
                _count++;
            }
        }

        public void CopyInto(ReusablePlotSeries dest, int maxPoints)
        {
            dest.Name = Name;
            var take = Math.Min(_count, Math.Clamp(maxPoints, 1, MaxSamplesPerChannel));
            dest.Count = take;
            var start = (_head - take + MaxSamplesPerChannel) % MaxSamplesPerChannel;
            for (var i = 0; i < take; i++)
            {
                dest.Buffer[i] = _ring[(start + i) % MaxSamplesPerChannel];
            }

            dest.LatestValue = take > 0 ? dest.Buffer[take - 1] : 0;
        }

        public PlotSeriesSnapshot ToSnapshot()
        {
            var arr = new double[_count];
            var start = (_head - _count + MaxSamplesPerChannel) % MaxSamplesPerChannel;
            for (var i = 0; i < _count; i++)
            {
                arr[i] = _ring[(start + i) % MaxSamplesPerChannel];
            }

            var latest = _count > 0 ? arr[^1] : 0;
            return new PlotSeriesSnapshot(Name, arr, latest);
        }
    }

    private readonly Lock _sync = new();
    private readonly List<ChannelRing> _channels = [];
    private readonly Dictionary<string, ChannelRing> _byName = new(StringComparer.OrdinalIgnoreCase);
    private long _version;

    public long Version => Volatile.Read(ref _version);

    public int ChannelCount
    {
        get { using (_sync.EnterScope()) return _channels.Count; }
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
    /// Zero-allocation snapshot copying samples into caller-reused <see cref="ReusablePlotSeries"/> buffers.
    /// </summary>
    public int SnapshotInto(List<ReusablePlotSeries> pool, out double minVal, out double maxVal) =>
        SnapshotInto(pool, MaxSamplesPerChannel, out minVal, out maxVal);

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
                _channels[c].CopyInto(dst, maxPoints);
                for (var i = 0; i < dst.Count; i++)
                {
                    var v = dst.Buffer[i];
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }
        }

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

            ch = new ChannelRing(name);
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
