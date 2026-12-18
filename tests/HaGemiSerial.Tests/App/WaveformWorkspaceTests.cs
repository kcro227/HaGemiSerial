using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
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

