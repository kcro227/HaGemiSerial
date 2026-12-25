using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.ViewModels.Features;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class WaveformEnhancementsTests
{
    private static void RenderControl(Control control, double width, double height)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)width, (int)height), new Vector(96, 96));
        bitmap.Render(control);
    }

    [Fact]
    public void MultiRuleExtractor_MixedFormats_ExtractIndependently_SurviveOneInvalidRule_AndRoundTripJson()
    {
        using var waveform = new WaveformDocumentViewModel(
            1, new(), static () => { }, static _ => { }, static s => s, "mock-a");
        var ext = waveform.Extractor;

        // Rule #1: Scanf
        ext.RuleName = "PID";
        ext.SelectedModeIndex = (int)PlotExtractMode.Scanf;
        ext.ScanfFormat = "[PID] ERR=%{Err:f} OUT=%{Out:f}";

        // Rule #2: JSON
        ext.AddRule();
        Assert.Equal(2, ext.Rules.Count);
        ext.RuleName = "IMU";
        ext.ApplyPresetJson();

        // Rule #3: Binary HEX
        ext.AddRule();
        Assert.Equal(3, ext.Rules.Count);
        ext.RuleName = "BIN";
        ext.ApplyPresetBinary();

        // Feed 3 completely different frame formats into the same waveform
        waveform.ProcessRxFrame("mock-a", "[PID] ERR=-0.25 OUT=42.5\r\n"u8);
        waveform.ProcessRxFrame("mock-a", "{\"temp\":26.5,\"imu\":{\"pitch\":-3.5}}\r\n"u8);
        waveform.ProcessRxFrame("mock-a", [0xAA, 0x55, 0xEE, 0x09, 0xE5, 0x0C]);

        Assert.Equal(5, waveform.PlotData.ChannelCount);
        var stats = new List<PlotChannelStats>();
        waveform.PlotData.SnapshotChannelStats(stats);
        var byName = stats.ToDictionary(s => s.Name, s => s.Latest, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(-0.25, byName["Err"], 3);
        Assert.Equal(42.5, byName["Out"], 3);
        Assert.Equal(-3.5, byName["Pitch"], 3);
        Assert.Equal(25.42, byName["Temp"], 2);
        Assert.Equal(3.301, byName["Volt"], 3);

        // Disable Rule #2 (JSON): JSON frame ignored while Rule #1 still extracts
        ext.Rules[1].IsEnabled = false;
        waveform.ProcessRxFrame("mock-a", "{\"temp\":99.9,\"imu\":{\"pitch\":88.8}}\r\n"u8);
        waveform.ProcessRxFrame("mock-a", "[PID] ERR=0.50 OUT=10.0\r\n"u8);
        waveform.PlotData.SnapshotChannelStats(stats);
        byName = stats.ToDictionary(s => s.Name, s => s.Latest, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(0.50, byName["Err"], 3);
        Assert.Equal(-3.5, byName["Pitch"], 3);

        // Multi-line mixed preview tests all enabled rules together
        ext.Rules[1].IsEnabled = true;
        ext.TestSampleInput = "[PID] ERR=1.25 OUT=5.0\n{\"temp\":22.0,\"imu\":{\"pitch\":1.5}}\nAA 55 EE 09 E5 0C";
        Assert.Contains("Err=1.25", ext.TestPreviewText);
        Assert.Contains("Pitch=1.5", ext.TestPreviewText);
        Assert.Contains("Volt=3.301", ext.TestPreviewText);

        // Invalid syntax in Rule #2 surfaces an error on Rule #2 without blocking valid Rule #1
        ext.SelectRule(ext.Rules[1]);
        ext.SelectedModeIndex = (int)PlotExtractMode.Regex;
        ext.RegexPattern = "[unclosed";
        Assert.True(ext.HasValidationError);
        Assert.True(ext.Rules[1].HasError);
        Assert.False(ext.Rules[0].HasError);
        waveform.ProcessRxFrame("mock-a", "[PID] ERR=2.0 OUT=9.0\r\n"u8);
        waveform.PlotData.SnapshotChannelStats(stats);
        Assert.Equal(2.0, stats.Single(s => s.Name == "Err").Latest, 3);

        // Fix Rule #2, serialize to JSON, reload into a fresh extractor, and verify full round-trip
        ext.ApplyPresetJson();
        Assert.False(ext.HasValidationError);
        var json = JsonSerializer.Serialize(ext.BuildConfig());
        var reloadedCfg = JsonSerializer.Deserialize<PlotExtractorConfig>(json);
        Assert.NotNull(reloadedCfg);

        using var reloaded = new PlotExtractorViewModel(new PlotExtractorEngine(), static () => { });
        reloaded.LoadFrom(reloadedCfg);
        Assert.Equal(3, reloaded.Rules.Count);
        Assert.Equal("PID", reloaded.Rules[0].Name);
        Assert.Equal("IMU", reloaded.Rules[1].Name);
        Assert.Equal("BIN", reloaded.Rules[2].Name);
        Assert.Equal(PlotExtractMode.Scanf, reloaded.Rules[0].SnapshotRule().Mode);
        Assert.Equal(PlotExtractMode.Json, reloaded.Rules[1].SnapshotRule().Mode);
        Assert.Equal(PlotExtractMode.Binary, reloaded.Rules[2].SnapshotRule().Mode);

        // Removing Rule #2 leaves 2 renumbered rules
        reloaded.RemoveRule(reloaded.Rules[1]);
        Assert.Equal(2, reloaded.Rules.Count);
        Assert.Equal(1, reloaded.Rules[0].Ordinal);
        Assert.Equal(2, reloaded.Rules[1].Ordinal);
    }

    [Fact]
    public void ChannelVisibility_Solo_AutoYRescale_AndStats_WorkTogether()
    {
        HeadlessTest.Run(() =>
        {
            using var waveform = new WaveformDocumentViewModel(
                1, new(), static () => { }, static _ => { }, static s => s, "mock-a");
            var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 10; i++)
            {
                waveform.PlotData.FeedBatch([("VOLT", 3.2 + i * 0.02), ("RPM", 4500 + i * 50)], start.AddMilliseconds(i * 100));
            }

            waveform.RefreshStatsTick();
            Assert.True(waveform.HasChannels);
            Assert.Equal(2, waveform.Channels.Count);
            Assert.Equal("VOLT", waveform.Channels[0].Name);
            Assert.Equal("3.38", waveform.Channels[0].LatestText);
            Assert.Equal("3.2", waveform.Channels[0].MinText);
            Assert.Equal("3.38", waveform.Channels[0].MaxText);
            Assert.Equal("10.0 Hz", waveform.Channels[0].RateText);

            var plotter = new SerialPlotterControl();
            plotter.Attach(waveform.PlotData);
            RenderControl(plotter, 640, 300);
            Assert.True(plotter.ViewYMax > 4500);

            // Hide outlier RPM channel -> Y axis automatically rescales tightly around VOLT (~3.2..3.38)
            waveform.ToggleChannelVisibility("RPM");
            Assert.Equal(0b10u, waveform.HiddenChannelMask);
            Assert.True(waveform.HasAnyHiddenChannel);
            Assert.False(waveform.Channels[1].IsVisible);

            plotter.HiddenChannelMask = waveform.HiddenChannelMask;
            RenderControl(plotter, 640, 300);
            Assert.True(plotter.ViewYMax < 4.0);
            Assert.True(plotter.ViewYMin > 3.0);

            // Solo RPM -> only RPM visible; solo again -> restores all channels
            waveform.SoloChannel("RPM");
            Assert.Equal(0b01u, waveform.HiddenChannelMask);
            Assert.True(waveform.Channels[1].IsSolo);
            Assert.False(waveform.Channels[0].IsVisible);

            waveform.SoloChannel("RPM");
            Assert.Equal(0u, waveform.HiddenChannelMask);
            Assert.False(waveform.HasAnyHiddenChannel);
            Assert.True(waveform.Channels[0].IsVisible);
            Assert.True(waveform.Channels[1].IsVisible);
        });
    }

    [Fact]
    public void DualCursors_MeasureDeltaSamples_DeltaTime_Frequency_AndChannelDeltaY()
    {
        HeadlessTest.Run(() =>
        {
            using var waveform = new WaveformDocumentViewModel(
                1, new(), static () => { }, static _ => { }, static s => s, "mock-a");
            var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 10; i++)
            {
                waveform.PlotData.FeedBatch([("SIG", (i + 1) * 1.0)], start.AddMilliseconds(i * 100));
            }

            var plotter = new SerialPlotterControl();
            PlotCursorReadout? latest = null;
            plotter.CursorReadoutChanged += (_, r) =>
            {
                latest = r;
                waveform.UpdateCursorReadout(r);
            };

            plotter.Attach(waveform.PlotData);
            waveform.ToggleCursors();
            plotter.ShowCursors = waveform.ShowCursors;
            RenderControl(plotter, 640, 300);

            plotter.SetCursorPosition(1, 2);
            plotter.SetCursorPosition(2, 7);
            RenderControl(plotter, 640, 300);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(latest);
            Assert.Equal(2, latest!.SampleIndexA);
            Assert.Equal(7, latest.SampleIndexB);
            Assert.Equal(5, latest.DeltaSamples);
            Assert.NotNull(latest.DeltaSeconds);
            Assert.Equal(0.5, latest.DeltaSeconds!.Value, 3);
            Assert.NotNull(latest.FrequencyHz);
            Assert.Equal(2.0, latest.FrequencyHz!.Value, 3);
            var ch = Assert.Single(latest.Channels);
            Assert.Equal(3.0, ch.ValueA, 3);
            Assert.Equal(8.0, ch.ValueB, 3);

            Assert.True(waveform.ShowCursorReadoutBar);
            Assert.Contains("Δn: +5", waveform.CursorHeaderSummary);
            Assert.Contains("500.00 ms", waveform.CursorHeaderSummary);
            Assert.Contains("2.00 Hz", waveform.CursorHeaderSummary);
            Assert.Contains("ΔY=+5", Assert.Single(waveform.CursorDeltas).SummaryText);

            waveform.ToggleCursors();
            Assert.False(waveform.ShowCursorReadoutBar);
            Assert.Empty(waveform.CursorDeltas);
        });
    }

    [Fact]
    public void ExportCsv_FullAndVisibleRange_RespectsHiddenMaskAndEscapesHeaders()
    {
        var buffer = new PlotDataBuffer();
        var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            buffer.FeedBatch([("V,1", 10 + i), ("CURR", 0.5 + i * 0.1)], start.AddMilliseconds(i * 50));
        }

        var fullCsv = buffer.ExportCsv();
        var fullLines = fullCsv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(6, fullLines.Length);
        Assert.Equal("SampleIndex,TimestampUtc,ElapsedMs,\"V,1\",CURR", fullLines[0]);
        Assert.StartsWith("0,2026-12-25T08:00:00.000Z,0.000,10,0.5", fullLines[1]);
        Assert.StartsWith("4,2026-12-25T08:00:00.200Z,200.000,14,0.9", fullLines[5]);

        // Visible range 1..3 with channel 0 hidden -> only CURR exported
        var visibleCsv = buffer.ExportCsv(startSampleIndex: 1, endSampleIndex: 3, hiddenChannelMask: 0b01u);
        var visibleLines = visibleCsv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, visibleLines.Length);
        Assert.Equal("SampleIndex,TimestampUtc,ElapsedMs,CURR", visibleLines[0]);
        Assert.StartsWith("1,2026-12-25T08:00:00.050Z,50.000,0.6", visibleLines[1]);
        Assert.StartsWith("3,2026-12-25T08:00:00.150Z,150.000,0.8", visibleLines[3]);
    }

    [Fact]
    public async Task WaveformWindow_LightThemeAndAllPresets_RenderCleanly()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var vm = new MainWindowViewModel([port]);
        var wf = vm.AddWaveformToCurrentPane();
        var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 20; i++)
        {
            wf.PlotData.FeedBatch([("TEMP", 24 + Math.Sin(i * 0.3)), ("VOLT", 3.3 + Math.Cos(i * 0.2) * 0.1)], start.AddMilliseconds(i * 25));
        }

        // Verify all 7 presets compile cleanly with zero validation error
        wf.Extractor.ApplyPresetAuto();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetMeter();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetScanf();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetJson();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetRegex();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetDelimiter();
        Assert.False(wf.Extractor.HasValidationError);
        wf.Extractor.ApplyPresetBinary();
        Assert.False(wf.Extractor.HasValidationError);

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                vm.ActiveActivity = SidebarActivity.Waveform;
                vm.IsLeftDrawerOpen = true;
                wf.ToggleCursors();
                wf.RefreshStatsTick();
                window.UpdateLayout();

                Assert.True(wf.IsDarkTheme);
                var darkBrush = wf.Channels[0].ColorBrush;

                // Switch to Light theme -> waveform canvas & channel brushes adapt immediately
                vm.ToggleThemeCommand.Execute(null);
                window.UpdateLayout();
                Assert.False(wf.IsDarkTheme);
                Assert.NotSame(darkBrush, wf.Channels[0].ColorBrush);
                Assert.Same(SerialPlotterControl.GetChannelBrush(0, isDarkTheme: false), wf.Channels[0].ColorBrush);

                // Interactive pointer check: clicking top legend chip toggles channel visibility on PlotterControl
                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var groupView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));
                var plotter = groupView.FindControl<SerialPlotterControl>("PlotterControl")!;
                var plotterOrigin = plotter.TranslatePoint(new Point(0, 0), window)!.Value;

                // First legend chip sits right after PadLeft (58px) near top (y=10px)
                var firstLegendPt = new Point(plotterOrigin.X + 76, plotterOrigin.Y + 10);
                window.MouseDown(firstLegendPt, MouseButton.Left);
                window.MouseUp(firstLegendPt, MouseButton.Left);
                window.UpdateLayout();
                Assert.Equal(0b01u, wf.HiddenChannelMask);
                Assert.False(wf.Channels[0].IsVisible);

                // Click again to restore channel visibility
                window.MouseDown(firstLegendPt, MouseButton.Left);
                window.MouseUp(firstLegendPt, MouseButton.Left);
                window.UpdateLayout();
                Assert.Equal(0u, wf.HiddenChannelMask);
                Assert.True(wf.Channels[0].IsVisible);

                // Drag Cursor A handle horizontally across the canvas -> CursorAX updates cleanly
                plotter.SetCursorPosition(1, 5);
                window.UpdateLayout();
                var initialCursorA = plotter.CursorAX;
                var plotW = plotter.Bounds.Width - 58.0 - 12.0;
                var cursorAScreenX = plotterOrigin.X + 58.0 + (initialCursorA / 19.0) * plotW;
                var dragStart = new Point(cursorAScreenX, plotterOrigin.Y + 34);
                var dragEnd = new Point(cursorAScreenX + plotW * 0.25, plotterOrigin.Y + 34);
                window.MouseDown(dragStart, MouseButton.Left);
                window.MouseMove(dragEnd);
                window.MouseUp(dragEnd, MouseButton.Left);
                window.UpdateLayout();
                Assert.True(plotter.CursorAX > initialCursorA + 1.5);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public void PlotDisplayOptions_NiceTicks_AreaFill_StepLine_AndLegacyConfigRoundTrip()
    {
        // Nice tick step & formatting sanity
        Assert.Equal(10.0, SerialPlotterControl.ComputeNiceStep(52.78, 7));
        Assert.Equal(0.05, SerialPlotterControl.ComputeNiceStep(0.22, 4));
        Assert.Equal(1.0, SerialPlotterControl.ComputeNiceStep(5.0, 5));
        Assert.Equal("20", SerialPlotterControl.FormatNiceAxisValue(20.0, 10.0));
        Assert.Equal("0", SerialPlotterControl.FormatNiceAxisValue(-1e-12, 0.5));
        Assert.Equal("3.25", SerialPlotterControl.FormatNiceAxisValue(3.25, 0.05));
        Assert.Equal("3.2", SerialPlotterControl.FormatNiceAxisValue(3.2, 0.05));

        // Legacy JSON missing ShowAreaFill / IsStepLine / IsStackedLayout / ShowRightEdgeValues defaults gracefully
        var legacyCfg = JsonSerializer.Deserialize<PlotExtractorConfig>("""{"Mode":0,"MaxPoints":400}""");
        Assert.NotNull(legacyCfg);
        Assert.True(legacyCfg!.ShowAreaFill);
        Assert.False(legacyCfg.IsStepLine);
        Assert.False(legacyCfg.IsStackedLayout);
        Assert.True(legacyCfg.ShowRightEdgeValues);

        using var ext = new PlotExtractorViewModel(new PlotExtractorEngine(), static () => { });
        ext.LoadFrom(legacyCfg);
        Assert.True(ext.ShowAreaFill);
        Assert.False(ext.IsStepLine);
        Assert.False(ext.IsStackedLayout);
        Assert.True(ext.ShowRightEdgeValues);
        Assert.True(ext.IsRulesTab);
        Assert.NotEmpty(ext.PreviewChips);

        ext.SelectConfigTab("1");
        Assert.True(ext.IsDisplayTab);
        ext.SetStackedLayout("true");
        ext.SetXAxisMode("RelativeTime");
        ext.SetWindowPoints("200");
        Assert.True(ext.IsStackedLayout);
        Assert.True(ext.IsRelativeTimeAxis);
        Assert.True(ext.IsMaxPoints200);

        ext.SelectConfigTab("2");
        Assert.True(ext.IsTestTab);
        ext.LoadSampleTemplate("json");
        Assert.Contains("imu", ext.TestSampleInput);

        ext.ShowAreaFill = false;
        ext.IsStepLine = true;
        ext.ShowRightEdgeValues = false;
        var roundTripped = JsonSerializer.Deserialize<PlotExtractorConfig>(JsonSerializer.Serialize(ext.BuildConfig()));
        Assert.NotNull(roundTripped);
        Assert.False(roundTripped!.ShowAreaFill);
        Assert.True(roundTripped.IsStepLine);
        Assert.True(roundTripped.IsStackedLayout);
        Assert.False(roundTripped.ShowRightEdgeValues);

        // Rendering with stacked lanes, right-edge tags, area fill, step line, timeline scrubber, and hover HUD
        HeadlessTest.Run(() =>
        {
            var data = new PlotDataBuffer();
            var origin = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 120; i++)
            {
                data.FeedBatch([("volt", 3.3 + Math.Sin(i * 0.2) * 0.1), ("rpm", 4800 + Math.Cos(i * 0.15) * 300)], origin.AddMilliseconds(i * 20));
            }

            var plotter = new SerialPlotterControl
            {
                MaxPoints = 40,
                ShowAreaFill = true,
                IsStepLine = true,
                IsStackedLayout = true,
                ShowRightEdgeValues = true,
                ShowCursors = true,
                XAxisMode = "RelativeTime",
            };
            plotter.Attach(data);
            var window = new Window { Content = plotter, Width = 460, Height = 320 };
            try
            {
                window.Show();
                window.UpdateLayout();
                RenderControl(plotter, 460, 320);
                var builds = plotter.GeometryBuilds;
                var initialStart = plotter.ViewXStart;

                window.MouseMove(new Point(220, 140));
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                RenderControl(plotter, 460, 320);
                Assert.Equal(builds, plotter.GeometryBuilds);

                // Click left portion of the bottom timeline scrubber bar (y = 320 - 38 + 26 = 308) to jump back in history
                window.MouseDown(new Point(110, 308), MouseButton.Left);
                window.MouseUp(new Point(110, 308), MouseButton.Left);
                RenderControl(plotter, 460, 320);
                Assert.True(plotter.ViewXStart < initialStart);

                plotter.ShowAreaFill = false;
                RenderControl(plotter, 460, 320);
                Assert.True(plotter.GeometryBuilds > builds);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task NarrowSplitPane_WaveformHeaderAndChannelCards_DoNotWrapOrClipSoloButton()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var vm = new MainWindowViewModel([port]);
        var wf = vm.AddWaveformSplitRight();
        var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 40; i++)
        {
            wf.PlotData.FeedBatch([("temp", 22 + Math.Sin(i * 0.2) * 4), ("hum", 55 + Math.Cos(i * 0.2) * 5)], start.AddMilliseconds(i * 20));
        }

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                vm.IsLeftDrawerOpen = true;
                wf.RefreshStatsTick();
                window.UpdateLayout();

                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var wfGroup = vm.EditorGroups.Single(g => ReferenceEquals(g.ActiveTab, wf));
                var groupView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(wfGroup));
                var header = groupView.FindControl<Border>("WaveformHeaderBar")!;

                // Split pane (~460px wide) enters compact header mode on a single 32px row
                Assert.Contains("compact-wf", header.Classes);
                Assert.True(header.Bounds.Height <= 34.0);

                // Every channel card and its Solo ("S") button stays strictly inside the pane bounds
                var cards = groupView.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("wf-ch-card")).ToList();
                Assert.Equal(2, cards.Count);
                foreach (var card in cards)
                {
                    var cardRight = card.TranslatePoint(new Point(card.Bounds.Width, 0), groupView)!.Value.X;
                    Assert.True(cardRight <= groupView.Bounds.Width + 1.0, $"Card right {cardRight} clipped beyond pane width {groupView.Bounds.Width}");
                    var soloBtn = card.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Classes.Contains("wf-solo-btn"));
                    Assert.True(soloBtn.Bounds.Width >= 16);
                    var soloRight = soloBtn.TranslatePoint(new Point(soloBtn.Bounds.Width, 0), groupView)!.Value.X;
                    Assert.True(soloRight <= groupView.Bounds.Width + 1.0, $"Solo button right {soloRight} clipped beyond pane width {groupView.Bounds.Width}");
                }
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }
}
