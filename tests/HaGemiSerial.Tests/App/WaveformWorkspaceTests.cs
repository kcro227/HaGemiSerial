using System.Text;
using System.Globalization;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Threading;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class WaveformWorkspaceTests
{
    [Fact]
    public void MatchedMeterFrames_PublishOnlyLatestViewportAfterRendering()
    {
        HeadlessTest.Run(() =>
        {
            using var waveform = new WaveformDocumentViewModel(1, new(), static () => { },
                static _ => { }, static source => source, "mock-a");
            waveform.Extractor.ApplyPresetMeter();
            var plotter = new SerialPlotterControl();
            plotter.Attach(waveform.PlotData);
            var events = new List<PlotViewportState>();
            plotter.ViewportChanged += (_, state) => events.Add(state);
            waveform.ProcessRxFrame("mock-a", "VOLT=3.301 CURR=0.125\r\n"u8);
            RenderControl(plotter, 600, 300);
            waveform.ProcessRxFrame("mock-a", "VOLT=3.302 CURR=0.126\r\n"u8);
            RenderControl(plotter, 600, 300);
            Assert.Empty(events);
            Dispatcher.UIThread.RunJobs();
            var viewport = Assert.Single(events);
            Assert.Equal(2, viewport.TotalSamples);
            Assert.Equal(2, viewport.ChannelCount);
            Assert.True(waveform.PlotData.TryGetSample(1, 0, out var current));
            Assert.Equal(0.125, current);
            waveform.UpdateViewportState(viewport with { IsAutoFitX = false });
            waveform.TogglePause();
            Assert.Contains("#0–#1", waveform.ViewportSummary);
            waveform.TogglePause();
            waveform.ProcessRxFrame("mock-a", "VOLT=3.303 CURR=0.127\r\n"u8);
            RenderControl(plotter, 600, 300);
            plotter.Attach(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(events);
        });
    }

    [Fact]
    public void DisplaySettings_PreserveJsonSlotsAndLastValidRange()
    {
        using var waveform = new WaveformDocumentViewModel(1,
            new() { Mode = PlotExtractMode.Json, ChannelNames = "Temp,Volt" },
            static () => { }, static _ => { }, static source => source, "mock-a");
        var editor = waveform.Extractor;
        Assert.Null(editor.FixedRange);
        waveform.ProcessRxFrame("mock-a", "{\"temp\":25,\"volt\":3}"u8);
        editor.ShowPointMarkers = true;
        editor.PointMarkerRadius = 4;
        editor.LockYAxis = true;
        editor.MinimumText = "-1.5";
        editor.MaximumText = "-2";
        Assert.True(editor.HasRangeError);
        Assert.Equal(new PlotYRange(-1.5, 5), editor.BuildConfig().FixedRange);
        waveform.ProcessRxFrame("mock-a", "{\"volt\":4,\"temp\":26}"u8);
        Assert.True(waveform.PlotData.TryGetSample(0, 1, out var temperature));
        Assert.Equal(26, temperature);
        var json = System.Text.Json.JsonSerializer.Serialize(editor.BuildConfig());
        editor.LoadFrom(System.Text.Json.JsonSerializer.Deserialize<PlotExtractorConfig>(json));
        Assert.True(editor.LockYAxis);
        Assert.False(editor.HasRangeError);
        Assert.Equal("-1.5", editor.MinimumText);
        Assert.Equal("5", editor.MaximumText);
    }

    [Fact]
    public void FixedRange_ResistsGesturesUntilUnlocked()
    {
        HeadlessTest.Run(() =>
        {
            var buffer = new PlotDataBuffer();
            buffer.FeedNamedValue("V", 3.3);
            buffer.FeedNamedValue("V", 6.1);
            var plotter = new SerialPlotterControl { FixedRange = new PlotYRange(0, 5) };
            plotter.Attach(buffer);
            RenderControl(plotter, 600, 300);
            plotter.ZoomAt(0.5, 0.5, 0.5, false, true);
            plotter.PanBy(0, 0.5, false, true);
            RenderControl(plotter, 600, 300);
            Assert.Equal(0, plotter.ViewYMin);
            Assert.Equal(5, plotter.ViewYMax);
            plotter.FixedRange = null;
            RenderControl(plotter, 600, 300);
            Assert.True(plotter.ViewYMax > 6.1);
        });
    }

    [Fact]
    public void ProtocolFields_RespectFocusPauseAndFixedSource()
    {
        using var waveform = new WaveformDocumentViewModel(1, new(), static () => { },
            static _ => { }, static source => source, "mock-a");
        waveform.SetActiveSession("mock-a");
        waveform.FeedProtocolValue("mock-a", "TEMP", 12);
        waveform.SourceSessionId = WaveformDataSourceOption.ActiveSessionId;
        Assert.Equal(1, waveform.PlotData.MaxSampleCount);
        waveform.TogglePause();
        waveform.SetActiveSession("mock-b");
        waveform.FeedProtocolValue("mock-b", "TEMP", 13);
        Assert.Equal(0, waveform.PlotData.MaxSampleCount);
        waveform.TogglePause();
        waveform.FeedProtocolValue("mock-a", "TEMP", 14);
        waveform.FeedProtocolValue("mock-b", "TEMP", 15);
        Assert.Equal(1, waveform.PlotData.MaxSampleCount);
        Assert.True(waveform.PlotData.TryGetSample(0, 0, out var current));
        Assert.Equal(15, current);
    }

    [Fact]
    public void PlotDataBuffer_PreservesActualReceiveTimePerChannelSample()
    {
        var buffer = new PlotDataBuffer();
        var first = DateTimeOffset.UtcNow.AddSeconds(-2);
        var second = first.AddMilliseconds(125);
        buffer.FeedBatch([("V", 3.3), ("A", 0.1)], first);
        buffer.FeedBatch([("V", 3.4), ("A", 0.2)], second);
        Assert.True(buffer.TryGetTimestamp(0, 0, out var firstVoltageTime));
        Assert.True(buffer.TryGetTimestamp(1, 1, out var secondCurrentTime));
        Assert.Equal(first, firstVoltageTime);
        Assert.Equal(second, secondCurrentTime);
    }

    [Fact]
    public void TimestampAxis_UsesElapsedTimeInsteadOfUniformSampleSpacing()
    {
        var buffer = new PlotDataBuffer();
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        buffer.FeedBatch([("V", 1.0)], start);
        buffer.FeedBatch([("V", 2.0)], start.AddSeconds(1));
        buffer.FeedBatch([("V", 3.0)], start.AddSeconds(9));

        var series = new List<ReusablePlotSeries>();
        buffer.SnapshotViewport(series, 0, 2, 64, out _, out _, out _);
        Assert.Equal(3, series[0].Count);
        Assert.Equal(start.UtcTicks, series[0].TimestampBuffer[0]);
        Assert.Equal(start.AddSeconds(1).UtcTicks, series[0].TimestampBuffer[1]);
        Assert.Equal(start.AddSeconds(9).UtcTicks, series[0].TimestampBuffer[2]);
        Assert.Equal(2, buffer.FindNearestSampleByTimestamp(0, start.AddSeconds(8).UtcTicks));
        Assert.Equal(1, buffer.FindNearestSampleByTimestamp(0, start.AddSeconds(0.6).UtcTicks));
    }

    [Fact]
    public void TimestampViewportBetweenSparseSamplesRetainsLineAndAutoRangeValues()
    {
        var buffer = new PlotDataBuffer();
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        buffer.FeedBatch([("V", 10)], start);
        buffer.FeedBatch([("V", 20)], start.AddSeconds(10));

        var series = new List<ReusablePlotSeries>();
        var channels = buffer.SnapshotViewport(series,
            TimeSpan.TicksPerSecond * 4,
            TimeSpan.TicksPerSecond * 6,
            64,
            out _, out var min, out var max,
            start.UtcTicks);

        Assert.Equal(1, channels);
        Assert.Equal(2, series[0].Count);
        Assert.Equal(10, min);
        Assert.Equal(20, max);
    }

    [Fact]
    public void TimestampViewportDecimationDistributesBucketsByElapsedTime()
    {
        var buffer = new PlotDataBuffer();
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        for (var index = 0; index < 1000; index++)
        {
            buffer.FeedBatch([("V", Math.Sin(index * 0.1))], start.AddMilliseconds(index));
        }
        for (var index = 0; index < 200; index++)
        {
            buffer.FeedBatch([("V", index)], start.AddMilliseconds(1000 + index * 10_000));
        }

        var axis = buffer.GetAxisRange(0, timeAxis: true);
        var series = new List<ReusablePlotSeries>();
        buffer.SnapshotViewport(series, 0, axis.End, 64, out _, out _, out _, axis.Origin);

        Assert.True(series[0].IsDecimated);
        var clusteredSamples = Enumerable.Range(0, series[0].Count)
            .Count(index => series[0].TimestampBuffer[index] < start.AddSeconds(1).UtcTicks);
        Assert.InRange(clusteredSamples, 1, 2);
    }

    [Fact]
    public void RejectedOverLimitChannelDoesNotInvalidateWaveformSnapshot()
    {
        var buffer = new PlotDataBuffer();
        var points = Enumerable.Range(1, PlotDataBuffer.MaxChannels)
            .Select(index => ($"CH{index}", (double)index))
            .ToArray();
        buffer.FeedBatch(points);
        var version = buffer.Version;

        buffer.FeedNamedValue("CH9", 9);

        Assert.Equal(PlotDataBuffer.MaxChannels, buffer.ChannelCount);
        Assert.Equal(version, buffer.Version);
    }

    [Fact]
    public void TimestampAxisFormatsLocalAbsoluteAndRelativeTicks()
    {
        HeadlessTest.Run(() =>
        {
            var buffer = new PlotDataBuffer();
            var origin = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            buffer.FeedBatch([("V", 3.3)], origin);
            buffer.FeedBatch([("V", 3.4)], origin.AddMilliseconds(1500));

            var plotter = new SerialPlotterControl { XAxisMode = "Timestamp" };
            plotter.Attach(buffer);
            RenderControl(plotter, 600, 300);
            Assert.Equal(origin.ToLocalTime().ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                plotter.FormatTimestampTick(origin.UtcTicks));

            plotter.XAxisMode = "RelativeTime";
            RenderControl(plotter, 600, 300);
            Assert.Equal("1.5s", plotter.FormatTimestampTick(origin.AddMilliseconds(1500).UtcTicks));
        });
    }

    [Fact]
    public void TextLineChannelsShareOneMonotonicTimestamp()
    {
        var buffer = new PlotDataBuffer();
        Assert.Equal(2, buffer.FeedTextLine("VOLT=3.3 CURR=0.25"));
        Assert.True(buffer.TryGetTimestamp(0, 0, out var voltageTime));
        Assert.True(buffer.TryGetTimestamp(1, 0, out var currentTime));
        Assert.Equal(voltageTime, currentTime);

        buffer.FeedBatch([("VOLT", 3.4)], voltageTime.AddSeconds(-1));
        var updatedAxis = buffer.GetAxisRange(600, true);
        Assert.Equal(voltageTime.UtcTicks, updatedAxis.End + updatedAxis.Origin);
    }

    [Fact]
    public void MaxPointsLimitsLiveWindowAndTimeAxisZoomUsesElapsedTicks()
    {
        HeadlessTest.Run(() =>
        {
            var buffer = new PlotDataBuffer();
            var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            buffer.FeedBatch([("V", 1.0)], start);
            buffer.FeedBatch([("V", 2.0)], start.AddSeconds(1));
            buffer.FeedBatch([("V", 3.0)], start.AddSeconds(9));

            var plotter = new SerialPlotterControl { MaxPoints = 2, XAxisMode = "RelativeTime" };
            plotter.Attach(buffer);
            RenderControl(plotter, 600, 300);
            Assert.Equal(TimeSpan.TicksPerSecond, plotter.ViewXStart, 0);
            Assert.Equal(9 * TimeSpan.TicksPerSecond, plotter.ViewXEnd, 0);

            plotter.ZoomAt(0.5, 0.5, 0.5, zoomX: true, zoomY: false);
            RenderControl(plotter, 600, 300);
            var zoomedSpan = plotter.ViewXEnd - plotter.ViewXStart;
            Assert.InRange(zoomedSpan, 4 * TimeSpan.TicksPerSecond - 1, 4 * TimeSpan.TicksPerSecond + 1);

            var beforePan = plotter.ViewXStart;
            plotter.PanBy(0.25, 0, panX: true, panY: false);
            RenderControl(plotter, 600, 300);
            Assert.True(plotter.ViewXStart < beforePan);
        });
    }

    [Fact]
    public void FitAllShowsHistoryAndFollowLatestPreservesZoomSpan()
    {
        HeadlessTest.Run(() =>
        {
            var buffer = new PlotDataBuffer();
            var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            for (var index = 0; index < 120; index++)
                buffer.FeedBatch([("V", index)], start.AddMilliseconds(index * 100));

            var plotter = new SerialPlotterControl { MaxPoints = 20, XAxisMode = "Samples" };
            plotter.Attach(buffer);
            RenderControl(plotter, 600, 300);
            Assert.Equal(100, plotter.ViewXStart, 6);
            Assert.Equal(119, plotter.ViewXEnd, 6);

            plotter.ResetView();
            RenderControl(plotter, 600, 300);
            Assert.Equal(0, plotter.ViewXStart, 6);
            Assert.Equal(119, plotter.ViewXEnd, 6);

            plotter.MaxPoints = 10;
            RenderControl(plotter, 600, 300);
            Assert.Equal(110, plotter.ViewXStart, 6);
            Assert.Equal(119, plotter.ViewXEnd, 6);

            plotter.MaxPoints = 20;
            RenderControl(plotter, 600, 300);

            plotter.ZoomAt(0.5, 0.5, 0.5, zoomX: true, zoomY: false);
            RenderControl(plotter, 600, 300);
            var span = plotter.ViewXEnd - plotter.ViewXStart;
            plotter.FollowLatest();
            buffer.FeedBatch([("V", 120)], start.AddMilliseconds(12_000));
            plotter.Refresh(force: true);
            RenderControl(plotter, 600, 300);
            Assert.Equal(span, plotter.ViewXEnd - plotter.ViewXStart, 6);
            Assert.Equal(120, plotter.ViewXEnd, 6);
        });
    }

    [Fact]
    public void YAxisGestureUsesPendingXViewportBeforeNextRender()
    {
        HeadlessTest.Run(() =>
        {
            var buffer = new PlotDataBuffer();
            var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            for (var index = 0; index < 100; index++)
                buffer.FeedBatch([("V", index < 50 ? 0 : 100)], start.AddMilliseconds(index * 10));

            var plotter = new SerialPlotterControl { MaxPoints = 100, XAxisMode = "Samples" };
            plotter.Attach(buffer);
            RenderControl(plotter, 600, 300);
            plotter.ZoomAt(1, 0.5, 0.25, zoomX: true, zoomY: false);
            plotter.ZoomAt(0.5, 0.5, 0.5, zoomX: false, zoomY: true);
            RenderControl(plotter, 600, 300);
            Assert.InRange(plotter.ViewYMin, 99, 100);
            Assert.InRange(plotter.ViewYMax, 100, 101);
        });
    }

    [Fact]
    public void FixedAspectCropFitsBoundsAndKeepsOppositeCornerAnchored()
    {
        var imageSize = new PixelSize(1920, 1080);
        var centered = CropGeometry.Centered("16:9", imageSize);
        Assert.Equal(1, centered.Height, 6);
        Assert.InRange(centered.X, 0, 1);
        Assert.Equal(0, centered.Y, 6);
        Assert.Equal(16.0 / 9, centered.Width * imageSize.Width / (centered.Height * imageSize.Height), 6);

        var resized = CropGeometry.Resize(new Point(0.8, 0.75), left: true, top: true,
            width: 0.45, height: 0.3, "16:9", imageSize);
        Assert.Equal(0.8, resized.Right, 6);
        Assert.Equal(0.75, resized.Bottom, 6);
        Assert.Equal(16.0 / 9, resized.Width * imageSize.Width / (resized.Height * imageSize.Height), 6);

        var anchoredCases = new[]
        {
            (new Point(0.2, 0.3), false, false, new Rect(0.2, 0.3, 0.35, 0.2)),
            (new Point(0.8, 0.3), true, false, new Rect(0.45, 0.3, 0.35, 0.2)),
            (new Point(0.2, 0.8), false, true, new Rect(0.2, 0.6, 0.35, 0.2)),
            (new Point(0.8, 0.8), true, true, new Rect(0.45, 0.6, 0.35, 0.2)),
        };
        foreach (var (anchor, left, top, expected) in anchoredCases)
        {
            var crop = CropGeometry.Resize(anchor, left, top, expected.Width, expected.Height, "Free", imageSize);
            Assert.Equal(expected.X, crop.X, 6);
            Assert.Equal(expected.Y, crop.Y, 6);
            Assert.Equal(expected.Width, crop.Width, 6);
            Assert.Equal(expected.Height, crop.Height, 6);
        }

        var atEdges = CropGeometry.Resize(new Point(1, 1), left: true, top: true,
            width: 0.5, height: 0.4, "16:9", imageSize);
        Assert.Equal(1, atEdges.Right, 6);
        Assert.Equal(1, atEdges.Bottom, 6);
    }

    [Fact]
    public void CustomThemePreviewBrush_ReflectsConfiguredHexColors()
    {
        var preset = ThemeService.FromCustomTheme(new HaGemiSerial.Core.Configuration.CustomThemeDefinition
        {
            Name = "PreviewTest",
            EditorHex = "#123456",
            SidebarHex = "#234567",
            AccentHex = "#345678",
        });

        Assert.Equal(Color.Parse("#123456"), Assert.IsType<SolidColorBrush>(preset.PreviewBackgroundBrush).Color);
        Assert.Equal(Color.Parse("#234567"), Assert.IsType<SolidColorBrush>(preset.PreviewSidebarBrush).Color);
        Assert.Equal(Color.Parse("#345678"), Assert.IsType<SolidColorBrush>(preset.PreviewAccentBrush).Color);
    }

    [Fact]
    public void XAxisMode_IsPersistedWithExtractorSettings()
    {
        using var waveform = new WaveformDocumentViewModel(1, new() { XAxisMode = "Timestamp" },
            static () => { }, static _ => { }, static source => source, "mock-a");
        Assert.Equal("Timestamp", waveform.Extractor.XAxisMode);
        var serialized = System.Text.Json.JsonSerializer.Serialize(waveform.Extractor.BuildConfig());
        var restored = System.Text.Json.JsonSerializer.Deserialize<PlotExtractorConfig>(serialized);
        Assert.Equal("Timestamp", restored?.XAxisMode);
    }

    [Fact]
    public void ClearPlotter_LateJsonExtractionCannotReserveNewChannelNames()
    {
        using var waveform = new WaveformDocumentViewModel(1,
            new() { Mode = PlotExtractMode.Json, ChannelNames = "First" },
            static () => { }, static _ => { }, static source => source, "mock-a");
        var oldPlan = waveform.ExtractorEngine.Capture();
        waveform.ClearPlotter();
        Assert.Single(oldPlan.ExtractBatch("{\"old\":1}"u8));
        waveform.ProcessRxFrame("mock-a", "{\"new\":2}"u8);
        var series = new List<ReusablePlotSeries>();
        Assert.Equal(1, waveform.PlotData.SnapshotInto(series, out _, out _));
        Assert.Equal("First", series[0].Name);
        Assert.Equal(2, series[0].LatestValue);
    }

    [Fact]
    public void PlotDataBuffer_RetainsAllSamplesDynamically_AndDecimatesPreservingPeaks()
    {
        var buffer = new PlotDataBuffer();
        const int total = 25_000;
        const int spikeIndex = 12_345;
        const double spikeValue = 9999.5;

        for (var i = 0; i < total; i++)
        {
            var v = i == spikeIndex ? spikeValue : Math.Sin(i * 0.01) * 10.0;
            buffer.FeedNamedValue("CH1", v);
        }

        Assert.Equal(total, buffer.MaxSampleCount);
        Assert.True(buffer.TryGetSample(0, 0, out var first));
        Assert.Equal(0.0, first, 6);
        Assert.True(buffer.TryGetSample(0, spikeIndex, out var spike));
        Assert.Equal(spikeValue, spike, 6);
        Assert.True(buffer.TryGetSample(0, total - 1, out var last));
        Assert.Equal(Math.Sin((total - 1) * 0.01) * 10.0, last, 6);

        var pool = new List<ReusablePlotSeries>();

        // 1. Wide view triggers Min-Max envelope decimation while preserving the exact spike peak
        var chCount = buffer.SnapshotViewport(pool, 0, total - 1, maxBuckets: 400, out var maxTotal, out var minVal, out var maxVal);
        Assert.Equal(1, chCount);
        Assert.Equal(total, maxTotal);
        Assert.True(pool[0].IsDecimated);
        Assert.True(pool[0].Count <= 804);
        Assert.Equal(spikeValue, maxVal, 3);
        Assert.Contains(pool[0].Buffer.AsSpan(0, pool[0].Count).ToArray(), v => Math.Abs(v - spikeValue) < 1e-3);
        Assert.True(minVal <= -9.9);

        // 2. Zoomed-in view switches to exact non-decimated samples
        var zoomedCount = buffer.SnapshotViewport(pool, 12_300, 12_400, maxBuckets: 400, out _, out _, out var zoomMax);
        Assert.Equal(1, zoomedCount);
        Assert.False(pool[0].IsDecimated);
        Assert.Equal(spikeValue, zoomMax, 3);
        Assert.Equal(103, pool[0].Count); // 12299..12401 inclusive (1-sample edge padding)
    }

    [Fact]
    public async Task PeerWaveformWorkspace_SupportsMultiSplitIndependentSourcesAndRules()
    {
        using var profile = new IsolatedAppProfile();
        var ports = new[]
        {
            new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock 1", IsMock = true },
            new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Mock 2", IsMock = true },
        };

        await using var vm = new MainWindowViewModel(ports);
        vm.AddNewSession();
        var sessionA = vm.ActiveSession!;
        sessionA.SelectedPort = ports[0];
        await sessionA.ToggleConnectionCommand.ExecuteAsync(null);
        Assert.True(sessionA.HasTerminal);

        vm.AddNewSession();
        var sessionB = vm.ActiveSession!;
        sessionB.SelectedPort = ports[1];
        // MOCK-2M defaults to the 2 MB/s telemetry stream; force loopback-only so no spontaneous mock frames race the assertions below.
        sessionB.MockPreset = MockThroughputPreset.LoopbackOnly;
        await sessionB.ToggleConnectionCommand.ExecuteAsync(null);
        Assert.True(sessionB.HasTerminal);

        // Open two independent peer waveforms in separate split panes
        var wfA = vm.AddWaveformSplitRight(sessionA.Id);
        var wfB = vm.AddWaveformSplitDown(sessionB.Id);

        Assert.Equal(2, vm.Waveforms.Count);
        Assert.Equal(3, vm.EditorGroups.Count);
        Assert.True(vm.IsSplitActive);
        Assert.Same(wfB, vm.ActiveWaveform);
        Assert.Same(wfB.Extractor, vm.ActivePlotExtractor);

        // Focusing a waveform pane must NOT clear ActiveSession (prevents shared TX pane height jitter)
        Assert.Same(sessionB, vm.ActiveSession);

        // Give each waveform its own extraction rule
        wfA.Extractor.KeyFilter = "TEMP";
        wfB.Extractor.KeyFilter = "VOLT";

        var frameA = Encoding.UTF8.GetBytes("TEMP=25.5 VOLT=3.3\n");
        var frameB = Encoding.UTF8.GetBytes("TEMP=99.0 VOLT=5.12\n");

        // Route directly through the session frame processors (same path as live RX thread)
        var ctxA = new SessionFrameContext(sessionA.Id, sessionA.PlotData, false, static (_, _, _) => { });
        var ctxB = new SessionFrameContext(sessionB.Id, sessionB.PlotData, false, static (_, _, _) => { });
        var processors = (IReadOnlyList<ISessionFrameProcessor>)typeof(MainWindowViewModel)
            .GetField("_frameProcessors", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(vm)!;

        foreach (var p in processors)
        {
            p.ProcessRxFrame(frameA, in ctxA);
            p.ProcessRxFrame(frameB, in ctxB);
        }

        Assert.Equal(1, wfA.PlotData.ChannelCount);
        Assert.True(wfA.PlotData.TryGetSample(0, 0, out var valA));
        Assert.Equal(25.5, valA, 3);

        Assert.Equal(1, wfB.PlotData.ChannelCount);
        Assert.True(wfB.PlotData.TryGetSample(0, 0, out var valB));
        Assert.Equal(5.12, valB, 3);

        // Pausing wfA stops ingesting into wfA while wfB keeps receiving
        wfA.TogglePause();
        foreach (var p in processors)
        {
            p.ProcessRxFrame(frameA, in ctxA);
            p.ProcessRxFrame(frameB, in ctxB);
        }

        Assert.Equal(1, wfA.PlotData.MaxSampleCount);
        Assert.Equal(2, wfB.PlotData.MaxSampleCount);

        wfB.SourceSessionId = sessionA.Id;
        Assert.Equal(0, wfB.PlotData.MaxSampleCount);
        Assert.Equal(0, wfB.PlotData.ChannelCount);

        foreach (var processor in processors)
        {
            processor.ProcessRxFrame(frameB, in ctxB);
            processor.ProcessRxFrame(frameA, in ctxA);
        }
        Assert.Equal(1, wfB.PlotData.MaxSampleCount);
        Assert.True(wfB.PlotData.TryGetSample(0, 0, out var switched));
        Assert.Equal(3.3, switched, 3);

        wfB.SourceSessionId = WaveformDataSourceOption.ActiveSessionId;
        Assert.Equal(0, wfB.PlotData.MaxSampleCount);
        foreach (var processor in processors) processor.ProcessRxFrame(frameB, in ctxB);
        Assert.Equal(1, wfB.PlotData.MaxSampleCount);
        vm.ActivateSession(sessionA);
        Assert.Equal(0, wfB.PlotData.MaxSampleCount);
        Assert.Equal(1, wfA.PlotData.MaxSampleCount);
        Assert.True(wfA.IsPaused);

        wfB.Extractor.SelectedModeIndex = (int)PlotExtractMode.Json;
        foreach (var processor in processors)
            processor.ProcessRxFrame("{\"a\":1,\"b\":2,\"c\":3,\"d\":4,\"e\":5,\"f\":6,\"g\":7,\"h\":8}"u8, in ctxA);
        Assert.Equal(8, wfB.PlotData.ChannelCount);
        vm.ActivateSession(sessionB);
        foreach (var processor in processors) processor.ProcessRxFrame("{\"next\":42}"u8, in ctxB);
        Assert.Equal(1, wfB.PlotData.ChannelCount);
        Assert.True(wfB.PlotData.TryGetSample(0, 0, out var next));
        Assert.Equal(42, next);

        // Closing wfB prunes its split pane cleanly
        vm.CloseWaveform(wfB);
        Assert.Single(vm.Waveforms);
        Assert.Equal(2, vm.EditorGroups.Count);
        Assert.Same(wfA, vm.ActiveWaveform);

        // Closing sessionA resets wfA's data source back to Follow Active Session
        sessionA.CloseSession();
        Assert.Equal(WaveformDataSourceOption.ActiveSessionId, wfA.SourceSessionId);
    }

    [Fact]
    public void SerialPlotterControl_ZoomPanFollowAndReset_UpdateViewportAccurately()
    {
        HeadlessTest.Run(() =>
        {
        var buffer = new PlotDataBuffer();
        for (var i = 0; i < 1000; i++)
        {
            buffer.FeedNamedValue("sig", i * 0.5);
        }

        var plotter = new SerialPlotterControl();
        plotter.Attach(buffer);
        Assert.True(plotter.IsAutoFitX);
        Assert.True(plotter.IsAutoFollowX);
        Assert.True(plotter.IsAutoFitY);

        // Zoom in 50% on X centered at middle (normX = 0.5 -> anchor ~499.5)
        plotter.ZoomAt(0.5, 0.5, 0.5, zoomX: true, zoomY: false);
        Assert.False(plotter.IsAutoFitX);
        Assert.True(plotter.IsAutoFitY);

        // Trigger layout/render to realize viewport
        RenderControl(plotter, 600, 300);
        Assert.InRange(plotter.ViewXStart, 240, 260);
        Assert.InRange(plotter.ViewXEnd, 740, 760);

        // Pan right by 20% of visible span -> shifts window earlier (left) by ~100 samples
        var beforeStart = plotter.ViewXStart;
        plotter.PanBy(0.2, 0.0, panX: true, panY: false);
        RenderControl(plotter, 600, 300);
        Assert.True(plotter.ViewXStart < beforeStart - 80);
        Assert.False(plotter.IsAutoFollowX);

        // Zoom Y unlocks auto-Y
        plotter.ZoomAt(0.5, 0.5, 0.5, zoomX: false, zoomY: true);
        RenderControl(plotter, 600, 300);
        Assert.False(plotter.IsAutoFitY);

        // FollowLatest snaps right edge to newest sample while keeping zoomed span
        var spanBeforeFollow = plotter.ViewXEnd - plotter.ViewXStart;
        plotter.FollowLatest();
        RenderControl(plotter, 600, 300);
        Assert.True(plotter.IsAutoFollowX);
        Assert.Equal(999.0, plotter.ViewXEnd, 1);
        Assert.Equal(spanBeforeFollow, plotter.ViewXEnd - plotter.ViewXStart, 2);

        // ResetView restores full history and auto Y
        plotter.ResetView();
        RenderControl(plotter, 600, 300);
        Assert.True(plotter.IsAutoFitX);
        Assert.True(plotter.IsAutoFollowX);
        Assert.True(plotter.IsAutoFitY);
        Assert.Equal(0.0, plotter.ViewXStart, 1);
        Assert.Equal(999.0, plotter.ViewXEnd, 1);
        });
    }

    [Fact]
    public void VirtualTerminalControl_HitTestCell_MatchesRenderedRowsWithSkippedTxAndBottomAnchor()
    {
        HeadlessTest.Run(() =>
        {
        var ring = new SlabRingBuffer(1024, 65536, 2);
        // Push alternating TX and RX lines so hiding TX skips every even row
        for (var i = 0; i < 40; i++)
        {
            var dir = i % 2 == 0 ? FrameDirection.Tx : FrameDirection.Rx;
            ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D2}\n"), dir, i + 1);
        }

        var terminal = new VirtualTerminalControl();
        terminal.ApplyDisplayOptions(
            encodingName: "utf8",
            enableAnsiColors: false,
            showTimestamp: false,
            timestampFormat: "none",
            timestampCustomTemplate: string.Empty,
            showGapMarker: false,
            filterOnlyMatching: false,
            showTxInRx: false,
            txMark: ">",
            rxMark: "<");
        terminal.Attach(ring, new HighlightEngine());

        // Render in a short split-pane height so bottom-anchored scrolling + skipped TX rows are both active
        RenderControl(terminal, 420, 140);

        // Scroll to top where row 0 (TX, skipped) and row 1 (RX, first visible row) sit at y = TopPadding (2px)
        terminal.SetScrollOffset(0);
        RenderControl(terminal, 420, 140);

        var (firstVisualRow, _) = terminal.HitTestCell(new Point(20, 6));
        Assert.Equal(1, firstVisualRow); // Must hit row 1 (first visible RX line), NOT skipped row 0!

        var (secondVisualRow, _) = terminal.HitTestCell(new Point(20, 26));
        Assert.Equal(3, secondVisualRow); // Must hit row 3 (second visible RX line), NOT row 1 or 2!
        });
    }

    private static void RenderControl(Avalonia.Controls.Control control, int width, int height)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var bmp = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bmp.Render(control);
    }
}

/// <summary>
/// Redirects <c>HAGEMISERIAL_DATA_DIR</c> to a temporary profile for the lifetime of a test,
/// then restores the previous environment value and removes the temp directory.
/// </summary>
public sealed class IsolatedAppProfile : IDisposable
{
    private const string ProfileVariable = "HAGEMISERIAL_DATA_DIR";
    private readonly string? _saved;
    private readonly DirectoryInfo _directory;

    public IsolatedAppProfile()
    {
        _saved = Environment.GetEnvironmentVariable(ProfileVariable);
        _directory = Directory.CreateTempSubdirectory("hagemi-waveform-tests-");
        Environment.SetEnvironmentVariable(ProfileVariable, _directory.FullName);
    }

    public string DirectoryPath => _directory.FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ProfileVariable, _saved);
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

