using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Routing;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class HotPathOptimizationTests
{
    private static readonly SerialPortInfo Loopback = new() { PortName = "MOCK-LB", IsMock = true };

    private static void Render(Control control, int width = 600, int height = 260)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
    }

    [Fact]
    public void PlotDataBuffer_PyramidDecimation_MatchesLinearEnvelopeExactly_SampleAndTimeAxes()
    {
        const int sampleCount = 18_500;
        var buffer = new PlotDataBuffer();
        var rawValues = new double[sampleCount];
        var rawTicks = new long[sampleCount];
        var origin = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        var currentTime = origin;
        for (var i = 0; i < sampleCount; i++)
        {
            // Non-uniform spacing + ties + spikes crossing 64 / 512 / 4096 boundaries
            currentTime = currentTime.AddMilliseconds((i % 7) == 0 ? 5 : 1);
            double v = Math.Sin(i * 0.037) * 10.0;
            if (i is 63 or 64 or 511 or 512 or 4095 or 4096 or 8192 or 12_345) v = 99.5;
            if (i is 65 or 513 or 4097 or 9000) v = -88.25;
            if (i is >= 1000 and <= 1080) v = -88.25; // Flat tie region: earliest index must win
            if (i is >= 5000 and <= 5200) v = 99.5;   // Flat max tie across chunk/mid boundaries
            rawValues[i] = v;
            rawTicks[i] = currentTime.UtcTicks;
            buffer.FeedBatch([("SIG", v)], currentTime);
        }

        // 1. Sample axis: full range & partial misaligned sub-ranges
        var pool = new List<ReusablePlotSeries>();
        foreach (var (viewStart, viewEnd, buckets) in new[]
        {
            (0.0, (double)(sampleCount - 1), 120),
            (37.0, 14_321.0, 180),
            (4090.0, 9010.0, 64),
            (950.0, 5250.0, 96),
        })
        {
            var chCount = buffer.SnapshotViewport(pool, viewStart, viewEnd, buckets, out _, out var minVal, out var maxVal);
            Assert.Equal(1, chCount);
            var series = pool[0];
            Assert.True(series.IsDecimated);

            // Compute exact brute-force reference matching PlotDataBuffer bucket geometry
            var firstIdx = Math.Clamp((int)Math.Floor(viewStart) - 1, 0, sampleCount - 1);
            var lastIdx = Math.Clamp((int)Math.Ceiling(viewEnd) + 1, 0, sampleCount - 1);
            var visStart = Math.Clamp((int)Math.Floor(viewStart), 0, sampleCount - 1);
            var visEnd = Math.Clamp((int)Math.Ceiling(viewEnd), 0, sampleCount - 1);
            var spanCount = lastIdx - firstIdx + 1;
            var step = spanCount / (double)buckets;
            var expectedX = new List<double>();
            var expectedY = new List<double>();
            var refMin = double.PositiveInfinity;
            var refMax = double.NegativeInfinity;

            for (var b = 0; b < buckets; b++)
            {
                var bStart = firstIdx + (int)Math.Floor(b * step);
                var bEnd = b == buckets - 1 ? lastIdx : Math.Min(lastIdx, firstIdx + (int)Math.Floor((b + 1) * step) - 1);
                if (bEnd < bStart) bEnd = bStart;
                var minI = bStart;
                var maxI = bStart;
                var minV = rawValues[bStart];
                var maxV = minV;
                for (var idx = bStart + 1; idx <= bEnd; idx++)
                {
                    if (rawValues[idx] < minV) { minV = rawValues[idx]; minI = idx; }
                    if (rawValues[idx] > maxV) { maxV = rawValues[idx]; maxI = idx; }
                }

                if (bEnd >= visStart && bStart <= visEnd)
                {
                    if (minV < refMin) refMin = minV;
                    if (maxV > refMax) refMax = maxV;
                }

                if (minI == maxI)
                {
                    expectedX.Add(minI);
                    expectedY.Add(minV);
                }
                else if (minI < maxI)
                {
                    expectedX.Add(minI); expectedY.Add(minV);
                    expectedX.Add(maxI); expectedY.Add(maxV);
                }
                else
                {
                    expectedX.Add(maxI); expectedY.Add(maxV);
                    expectedX.Add(minI); expectedY.Add(minV);
                }
            }

            Assert.Equal(expectedX.Count, series.Count);
            Assert.Equal(refMin, minVal);
            Assert.Equal(refMax, maxVal);
            for (var i = 0; i < expectedX.Count; i++)
            {
                Assert.Equal(expectedX[i], series.XBuffer[i]);
                Assert.Equal(expectedY[i], series.Buffer[i]);
            }
        }

        // 2. Time axis: verify galloping + pyramid matches brute-force time bucket envelope
        var axis = buffer.GetAxisRange(maxPoints: 0, timeAxis: true);
        var timeCh = buffer.SnapshotViewport(pool, 0, axis.End, 150, out _, out var tMin, out var tMax, timeOrigin: axis.Origin);
        Assert.Equal(1, timeCh);
        var timeSeries = pool[0];
        Assert.True(timeSeries.IsDecimated);
        Assert.Equal(-88.25, tMin);
        Assert.Equal(99.5, tMax);
        // Must contain both extreme peaks and preserve monotonic sample ordering
        var hasPeakHigh = false;
        var hasPeakLow = false;
        for (var i = 0; i < timeSeries.Count; i++)
        {
            if (timeSeries.Buffer[i] == 99.5) hasPeakHigh = true;
            if (timeSeries.Buffer[i] == -88.25) hasPeakLow = true;
            if (i > 0) Assert.True(timeSeries.XBuffer[i] > timeSeries.XBuffer[i - 1]);
        }
        Assert.True(hasPeakHigh);
        Assert.True(hasPeakLow);
    }

    [Fact]
    public void TimestampFormatter_FastPathsAndCustomTemplates_MatchExactOutput()
    {
        var dt = new DateTime(2026, 4, 7, 9, 5, 3, 42, DateTimeKind.Local);

        Assert.Equal(string.Empty, TimestampFormatter.FormatTimestamp(dt, "none", null));
        Assert.Equal(string.Empty, TimestampFormatter.FormatTimestamp(dt, "NONE", null, appendTrailingSpace: true));
        Assert.Equal("09:05:03.042", TimestampFormatter.FormatTimestamp(dt, "hmsms", null));
        Assert.Equal("09:05:03.042 ", TimestampFormatter.FormatTimestamp(dt, "hmsms", null, appendTrailingSpace: true));
        Assert.Equal("09:05:03", TimestampFormatter.FormatTimestamp(dt, "hms", null));
        Assert.Equal("09:05:03 ", TimestampFormatter.FormatTimestamp(dt, "hms", null, appendTrailingSpace: true));
        Assert.Equal("2026-04-07 09:05:03.042", TimestampFormatter.FormatTimestamp(dt, "full", null));
        Assert.Equal("2026-04-07 09:05:03.042 ", TimestampFormatter.FormatTimestamp(dt, "full", null, appendTrailingSpace: true));
        Assert.Equal("09:05:03.042", TimestampFormatter.FormatTimestamp(dt, "custom", "   "));
        Assert.Equal("[2026/04/07 % 09:05:03.042 %q]", TimestampFormatter.FormatTimestamp(dt, "custom", "[%Y/%M/%D %% %h:%m:%s.%f %q]"));
        Assert.Equal("[09:05] ", TimestampFormatter.FormatTimestamp(dt, "custom", "[%h:%m]", appendTrailingSpace: true));

        // Overflow (>128 chars) custom template fallback path
        var longPrefix = new string('X', 140);
        Assert.Equal($"{longPrefix}09:05:03 ", TimestampFormatter.FormatTimestamp(dt, "custom", $"{longPrefix}%h:%m:%s", appendTrailingSpace: true));
    }

    [Fact]
    public void ChannelRuleRouter_BitmaskAndRouteCache_MatchDirectEvaluationAcrossSplitPanes()
    {
        var router = new ChannelRuleRouter();
        router.UpdatePanes(
        [
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR", CaseSensitive = false }] },
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "Warn", CaseSensitive = true }] },
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = @"TEMP=\d+", MatchMode = ChannelRuleMatchMode.Regex }] },
        ]);

        var samples = new[] { "normal log", "error occurred", "Warn: low", "warn: lower", "ERR TEMP=42" };
        foreach (var line in samples)
        {
            var mask = router.EvaluatePaneMask(line);
            Assert.Equal(router.MatchesCatchAll(line), mask == 0);
            for (var p = 0; p < 3; p++)
            {
                Assert.Equal(router.MatchesPane(p, line), ((mask >> p) & 1UL) != 0);
            }
        }

        // Verify cache hit + version/flag invalidation
        var token = new object();
        router.StoreCachedRoute(token, clearVersion: 1, sequenceId: 42, isHexMode: false, enableAnsiColors: true, encodingName: "utf8", direction: 0, paneMask: 0b101);
        Assert.True(router.TryGetCachedRoute(token, 1, 42, false, true, "utf8", out var dir, out var maskHit));
        Assert.Equal(0, dir);
        Assert.Equal(0b101UL, maskHit);
        Assert.False(router.TryGetCachedRoute(token, 2, 42, false, true, "utf8", out _, out _)); // clearVersion changed
        Assert.False(router.TryGetCachedRoute(token, 1, 42, true, true, "utf8", out _, out _));  // hex flag changed
        Assert.False(router.TryGetCachedRoute(token, 1, 42, false, true, "gbk", out _, out _));  // encoding changed

        // Router rule update invalidates cached routes automatically via RouterVersion
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "INFO" }] }]);
        Assert.False(router.TryGetCachedRoute(token, 1, 42, false, true, "utf8", out _, out _));
    }

    [Fact]
    public void PlotExtractor_SpanFastPath_MatchesAllModesAndSkipsEmptyFrames()
    {
        var engine = new PlotExtractorEngine();

        // Auto mode: named with units, quoted keys, plain CSV, mixed plain+named, and non-matching text
        engine.UpdateConfig(new PlotExtractorConfig { Mode = PlotExtractMode.Auto });
        var snap = engine.Capture();

        var named = snap.ExtractBatch("TEMP=25.5C, \"volt\":3.30V"u8);
        Assert.Equal(2, named.Count);
        Assert.Equal(("TEMP", 25.5), named[0]);
        Assert.Equal(("volt", 3.30), named[1]);

        var plain = snap.ExtractBatch("1.25, -2.5, 3.75"u8);
        Assert.Equal(3, plain.Count);
        Assert.Equal(("CH1", 1.25), plain[0]);
        Assert.Equal(("CH2", -2.5), plain[1]);
        Assert.Equal(("CH3", 3.75), plain[2]);

        var mixed = snap.ExtractBatch("99.9 speed=120.5"u8);
        Assert.Single(mixed);
        Assert.Equal(("speed", 120.5), mixed[0]);

        var empty = snap.ExtractBatch("plain log without numbers"u8);
        Assert.Empty(empty);

        // Auto whitelist
        engine.UpdateConfig(new PlotExtractorConfig { Mode = PlotExtractMode.Auto, KeyFilter = "volt" });
        var filtered = engine.Capture().ExtractBatch("TEMP=25.5C volt=3.30V"u8);
        Assert.Single(filtered);
        Assert.Equal(("volt", 3.30), filtered[0]);

        // Delimiter mode: custom column order, named cell & default COL name
        engine.UpdateConfig(new PlotExtractorConfig { Mode = PlotExtractMode.Delimiter, Delimiter = ",", ColumnIndices = "2, 0" });
        var delim = engine.Capture().ExtractBatch("10.5,skip,rpm=3600"u8);
        Assert.Equal(2, delim.Count);
        Assert.Equal(("rpm", 3600.0), delim[0]);
        Assert.Equal(("COL0", 10.5), delim[1]);

        // Space/tab delimiter
        engine.UpdateConfig(new PlotExtractorConfig { Mode = PlotExtractMode.Delimiter, Delimiter = " ", ColumnIndices = "1, 0", ChannelNames = "B, A" });
        var wsDelim = engine.Capture().ExtractBatch("  1.0\t\t2.5  3.0"u8);
        Assert.Equal(2, wsDelim.Count);
        Assert.Equal(("B", 2.5), wsDelim[0]);
        Assert.Equal(("A", 1.0), wsDelim[1]);
    }

    [Fact]
    public void PlotterLiveLegendThrottlesStreaming_AndTerminalReusesSharedMarkLayout() => HeadlessTest.Run(() =>
    {
        // 1. Plotter live legend throttle: rapid streaming within <100ms does not rebuild TextLayout every frame,
        // while FixedRange change rebuilds immediately.
        var data = new PlotDataBuffer();
        data.FeedNamedValue("A", 1.0);
        var plot = new SerialPlotterControl();
        plot.Attach(data);
        Render(plot);
        Assert.Equal(1, plot.LegendBuilds);

        for (var i = 2; i <= 15; i++)
        {
            data.FeedNamedValue("A", i * 1.1);
            Render(plot);
        }
        Assert.Equal(1, plot.LegendBuilds);

        plot.FixedRange = new PlotYRange(0, 5);
        Render(plot);
        Assert.Equal(2, plot.LegendBuilds);
        plot.Attach(null);

        // 2. VirtualTerminalControl shares mark TextLayout across rows instead of rebuilding per row.
        var ring = new SlabRingBuffer(64, 16384, 2);
        for (var i = 0; i < 20; i++)
        {
            ring.Append(Encoding.UTF8.GetBytes($"row-{i}\n"), FrameDirection.Rx, i + 1);
        }

        var terminal = new VirtualTerminalControl { ShowTimestamp = false, IsLineMode = true };
        terminal.Attach(ring, null);
        Render(terminal, 500, 600);
        Assert.Equal(20, terminal.DecodedRows);
        // 20 body runs + 1 shared RX mark layout = 21 (previously 40).
        Assert.Equal(21, terminal.TextRunsBuilt);
        terminal.Attach(null, null);
    });

    [Fact]
    public Task HostFramePacing_DeduplicatesImmediateDispatchOnlyWhenWindowIsOpen() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var session = vm.ActiveSession!;

        // Default is unlimited refresh cap: ImmediateRenderEnabled stays true, host pacing inactive without open window.
        Assert.True(session.ImmediateRenderEnabled);
        Assert.False(session.UseHostFramePacing);

        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.True(session.ImmediateRenderEnabled);
            Assert.True(session.UseHostFramePacing);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });
}
