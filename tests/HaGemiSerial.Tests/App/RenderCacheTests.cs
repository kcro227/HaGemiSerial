using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HaGemiSerial.App.Controls;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Terminal;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class RenderCacheTests
{
    private static void Render(Control control, int width = 600, int height = 260)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
    }

    [Fact]
    public void StableRowsSurviveWidthChangesScrollingAndSearchNavigation() => HeadlessTest.Run(() =>
    {
        var ring = new SlabRingBuffer(512, 65536, 2);
        var rules = new HighlightEngine();
        rules.UpdateRules(HighlightEngine.CreateDefaultRules());
        for (var i = 0; i < 60; i++)
            ring.Append("WARN \u001b[32mOK\u001b[0m\n"u8, FrameDirection.Rx, i + 1);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.Attach(ring, rules);
        terminal.SetScrollOffset(15);
        Render(terminal);
        var decoded = terminal.DecodedRows;
        var built = terminal.TextRunsBuilt;
        Assert.True(decoded > 1 && built > decoded);
        for (var i = 1; i <= 8; i++) Render(terminal, 600 + i);
        Assert.Equal(decoded, terminal.DecodedRows);
        Assert.Equal(built, terminal.TextRunsBuilt);
        terminal.SetScrollOffset(16);
        Render(terminal);
        Assert.Equal(decoded + 1, terminal.DecodedRows);

        terminal.Search("WARN");
        Render(terminal);
        terminal.NavigateSearch(true);
        Render(terminal);
        built = terminal.TextRunsBuilt;
        terminal.NavigateSearch(true);
        Render(terminal);
        Assert.Equal(built, terminal.TextRunsBuilt);
        terminal.Attach(null, null);
    });

    [Fact]
    public void SameCountRuleChangesPauseClearAndReattachInvalidateCachedRows() => HeadlessTest.Run(() =>
    {
        var ring = new SlabRingBuffer(16, 4096, 2);
        ring.Append("first\n"u8, FrameDirection.Rx, 1);
        ring.Append("second\n"u8, FrameDirection.Rx, 2);
        var rules = new HighlightEngine();
        var filter = new HighlightRule { Pattern = "first", Kind = HighlightRuleKind.Filter };
        rules.UpdateRules([filter]);
        var terminal = new VirtualTerminalControl();
        terminal.Attach(ring, rules);
        Render(terminal);
        Assert.Equal(0, terminal.HitTestCell(new Point(15, 5)).Item1);
        rules.UpdateRules([filter with { Pattern = "second" }]);
        Render(terminal);
        Assert.Equal(1, terminal.HitTestCell(new Point(15, 5)).Item1);
        rules.IsEnabled = false;
        Render(terminal);
        Assert.Equal(0, terminal.HitTestCell(new Point(15, 5)).Item1);

        terminal.IsPaused = true;
        Render(terminal);
        var decoded = terminal.DecodedRows;
        ring.Append("later\n"u8, FrameDirection.Rx, 3);
        Render(terminal);
        Assert.Equal(decoded, terminal.DecodedRows);
        terminal.Search("first");
        ring.Clear();
        ring.Append("replacement\n"u8, FrameDirection.Rx, 4);
        terminal.RefreshFromBuffer();
        Render(terminal);
        Assert.Empty(terminal.SearchQuery);
        Assert.Equal(decoded, terminal.DecodedRows);
        terminal.IsPaused = false;
        Render(terminal);
        Assert.Equal(decoded + 1, terminal.DecodedRows);
        var other = new SlabRingBuffer(16, 4096, 2);
        other.Append("other\n"u8, FrameDirection.Rx, 5);
        terminal.Attach(other, rules);
        Render(terminal);
        Assert.Equal(decoded + 2, terminal.DecodedRows);
        terminal.Attach(null, null);
    });

    [Fact]
    public void RowIdentitySurvivesRingEvictionAndLayoutSlotReuse() => HeadlessTest.Run(() =>
    {
        var ring = new SlabRingBuffer(16, 4096, 2);
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        for (var i = 0; i < 16; i++) ring.Append("line\n"u8, FrameDirection.Rx, i + 1);
        terminal.Attach(ring, null);
        Render(terminal, 420, 600);
        Assert.Equal(16, terminal.DecodedRows);
        ring.Append("next\n"u8, FrameDirection.Rx, 17);
        Render(terminal, 420, 600);
        Assert.Equal(17, terminal.DecodedRows);
        for (var i = 0; i < 256; i++) ring.Append("again\n"u8, FrameDirection.Rx, 18 + i);
        Render(terminal, 420, 600);
        Assert.Equal(33, terminal.DecodedRows);
        terminal.Attach(null, null);
    });

    [Fact]
    public void WrapReflowsWithoutRedecodingAndDisplayChangesDiscardOldLayouts() => HeadlessTest.Run(() =>
    {
        var ring = new SlabRingBuffer(16, 4096, 2);
        ring.Append(Encoding.UTF8.GetBytes(new string('a', 320)), FrameDirection.Rx, 1);
        var terminal = new VirtualTerminalControl();
        terminal.Attach(ring, null);
        terminal.ApplyDisplayOptions("utf8", true, false, "none", "", false, false, true, ">", "<", wordWrap: true);
        Render(terminal, 320);
        var built = terminal.TextRunsBuilt;
        Render(terminal, 540);
        Assert.True(terminal.TextRunsBuilt > built);
        Assert.Equal(1, terminal.DecodedRows);
        built = terminal.TextRunsBuilt;
        Render(terminal, 540);
        Assert.Equal(built, terminal.TextRunsBuilt);
        terminal.IsHexMode = true;
        Render(terminal);
        terminal.IsLineMode = false;
        Render(terminal);
        terminal.ShowTimestamp = true;
        Render(terminal);
        terminal.ResetFontSize(18);
        Render(terminal);
        terminal.ApplyStyle("Consolas", 16, "#FFFFFF", "#001122", "#113344", "#112233", false);
        Render(terminal);
        terminal.ApplyDisplayOptions("ascii", false, false, "none", "", true, false, true, "T", "R");
        Render(terminal);
        terminal.ApplyStyle("Consolas", 16, "#FFFFFF", "#001122", "#113344", "#112233", false);
        terminal.ApplyDisplayOptions("ascii", false, false, "none", "", true, false, true, "T", "R");
        Render(terminal);
        Assert.Equal(7, terminal.DecodedRows);
        terminal.Attach(null, null);
    });

    [Fact]
    public void VtReusesUnchangedRowsAndResizesOnlyOnCellBoundaries() => HeadlessTest.Run(() =>
    {
        var vt = new Vt100ScreenBuffer();
        var terminal = new VirtualTerminalControl();
        terminal.Attach(null, null, vt, true);
        vt.FeedText("first\r\nsecond");
        Render(terminal);
        var built = terminal.TextRunsBuilt;
        Assert.True(built >= 2);
        var version = vt.Version;
        Render(terminal);
        Assert.Equal(built, terminal.TextRunsBuilt);
        Assert.Equal(version, vt.Version);
        vt.FeedText("\rSECOND");
        Render(terminal);
        Assert.Equal(built + 1, terminal.TextRunsBuilt);
        var initialCols = vt.Cols;
        Render(terminal, 820);
        Assert.True(vt.Cols > initialCols);
        terminal.IsInteractiveTerminalMode = false;
        version = vt.Version;
        Render(terminal, 420);
        Assert.Equal(version, vt.Version);
        terminal.Attach(null, null);
    });

    [Fact]
    public void HoverReusesGeometryAndKeepsOnlyTheLatestLegendValue() => HeadlessTest.Run(() =>
    {
        var data = new PlotDataBuffer();
        for (var i = 0; i < 100; i++) data.FeedNamedValue("A", i);
        var plot = new SerialPlotterControl();
        plot.Attach(data);
        var window = new Window { Content = plot, Width = 600, Height = 260 };
        try
        {
            window.Show();
            window.UpdateLayout();
            Render(plot);
            var initial = plot.LegendBuilds;
            for (var i = 0; i < 40; i++) window.MouseMove(new Point(100 + i, 100));
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Render(plot);
            Assert.Equal(initial + 1, plot.LegendBuilds);
            Assert.Equal(1, plot.GeometryBuilds);
            Render(plot);
            Assert.Equal(initial + 1, plot.LegendBuilds);
            window.MouseMove(new Point(10, 100));
            Render(plot);
            Assert.Equal(initial + 2, plot.LegendBuilds);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PlotResizesReuseGeometryUntilSettledAndRespectDataAndViewportChanges() => HeadlessTest.RunAsync(async () =>
    {
        var data = new PlotDataBuffer();
        for (var i = 0; i < 200; i++) data.FeedNamedValue("A", i);
        var plot = new SerialPlotterControl { ShowPointMarkers = true };
        plot.Attach(data);
        Render(plot);
        for (var i = 1; i <= 20; i++) Render(plot, 600 + i, 260 + i);
        Assert.Equal(1, plot.GeometryBuilds);
        Assert.Equal(1, plot.LegendBuilds);
        await Task.Delay(240);
        Render(plot, 620, 280);
        Assert.Equal(2, plot.GeometryBuilds);
        Render(plot, 640, 300);
        data.FeedNamedValue("A", 199.0001);
        Render(plot, 650, 320);
        Assert.Equal(3, plot.GeometryBuilds);
        Assert.Equal(1, plot.LegendBuilds);
        plot.FixedRange = new PlotYRange(0, 100);
        Render(plot, 650, 320);
        Assert.Equal(4, plot.GeometryBuilds);
        Assert.Equal(2, plot.LegendBuilds);
        plot.ZoomAt(.5, .5, .6, true, false);
        Render(plot, 640, 300);
        Assert.Equal(5, plot.GeometryBuilds);
        Assert.Equal(2, plot.LegendBuilds);
        plot.Attach(null);
    });
}
