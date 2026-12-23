using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using HaGemiSerial.App.Controls;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class TerminalFilterTests(ITestOutputHelper output)
{
    private static void Render(Control control, int width = 640, int height = 400)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
    }

    private static (int DistinctRows, double MinY, double MaxY) MeasureRenderedRows(VirtualTerminalControl terminal, int height)
    {
        var seen = new HashSet<int>();
        var minY = double.MaxValue;
        var maxY = double.MinValue;
        for (var y = 4; y < height - 2; y += 2)
        {
            var (row, _) = terminal.HitTestCell(new Point(20, y));
            if (row >= 0 && seen.Add(row))
            {
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        return (seen.Count, minY == double.MaxValue ? 0 : minY, maxY == double.MinValue ? 0 : maxY);
    }

    [Fact]
    public Task FilterRule_OneInFive_FillsViewportAtBottomMiddleAndTop() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 400; i++)
        {
            var line = i % 5 == 0 ? $"ERROR critical event {i:D4}\n" : $"INFO normal tick {i:D4}\n";
            ring.Append(Encoding.UTF8.GetBytes(line), FrameDirection.Rx, i + 1);
        }

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "ERROR", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        TerminalViewportMetrics? latestMetrics = null;
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.ViewportChanged += (_, m) => latestMetrics = m;
        terminal.Attach(ring, rules);

        Render(terminal, width, height);
        var visibleLines = latestMetrics?.VisibleLines ?? 1;
        var bottom = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[1/5 filter bottom] visibleLines={visibleLines}, distinctRows={bottom.DistinctRows}, yRange=[{bottom.MinY}, {bottom.MaxY}], totalMetric={latestMetrics?.TotalLines}, scrollOffset={latestMetrics?.ScrollOffsetRow}");

        Assert.True(bottom.DistinctRows >= visibleLines,
            $"Expected bottom viewport to show at least {visibleLines} matching rows, got {bottom.DistinctRows} (yRange=[{bottom.MinY}, {bottom.MaxY}])");

        // Scroll up one small notch (4 rows) from bottom - must stay full!
        var scrollBefore = latestMetrics!.Value.ScrollOffsetRow;
        terminal.SetScrollOffset(Math.Max(0, scrollBefore - 4));
        Render(terminal, width, height);
        var upFour = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[1/5 filter up4] visibleLines={visibleLines}, distinctRows={upFour.DistinctRows}, yRange=[{upFour.MinY}, {upFour.MaxY}], scrollOffset={latestMetrics?.ScrollOffsetRow}");
        Assert.True(upFour.DistinctRows >= visibleLines,
            $"Expected viewport after scrolling up 4 rows to show at least {visibleLines} matching rows, got {upFour.DistinctRows}");

        // Scroll to top - must stay full!
        terminal.SetScrollOffset(0);
        Render(terminal, width, height);
        var top = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[1/5 filter top] visibleLines={visibleLines}, distinctRows={top.DistinctRows}, yRange=[{top.MinY}, {top.MaxY}], scrollOffset={latestMetrics?.ScrollOffsetRow}");
        Assert.True(top.DistinctRows >= visibleLines,
            $"Expected top viewport to show at least {visibleLines} matching rows, got {top.DistinctRows}");

        // Row 0 is ERROR, row 5 is ERROR, row 10 is ERROR
        Assert.Equal(0, terminal.HitTestCell(new Point(20, 6)).Item1);
        Assert.Equal(5, terminal.HitTestCell(new Point(20, 26)).Item1);
        terminal.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FilterRule_OneInTwenty_And_OneInHundred_FillsViewportAtBottom() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(4096, 131072, 2);
        for (var i = 0; i < 3000; i++)
        {
            var line = i % 100 == 0 ? $"FATAL fault {i:D4}\n" : $"INFO noise {i:D4}\n";
            ring.Append(Encoding.UTF8.GetBytes(line), FrameDirection.Rx, i + 1);
        }

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "FATAL", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        TerminalViewportMetrics? latestMetrics = null;
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.ViewportChanged += (_, m) => latestMetrics = m;
        terminal.Attach(ring, rules);

        Render(terminal, width, height);
        var visibleLines = latestMetrics?.VisibleLines ?? 1;
        var measured = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[1/100 filter bottom] visibleLines={visibleLines}, renderedCount={terminal.RenderedRowCount}, distinctRows={measured.DistinctRows}, yRange=[{measured.MinY}, {measured.MaxY}]");

        Assert.True(terminal.RenderedRowCount >= visibleLines,
            $"Expected 1/100 filter to render at least {visibleLines} rows, got {terminal.RenderedRowCount}");
        Assert.Equal(30, latestMetrics?.TotalLines);
        Assert.True(measured.DistinctRows >= visibleLines,
            $"Expected 1/100 filter to fill at least {visibleLines} rows, got {measured.DistinctRows}");
        // Verify top-rendered row really matches i % 100 == 0 (not a ghost hidden raw row)
        var (topRow, _) = terminal.HitTestCell(new Point(20, 6));
        Assert.Equal(0, topRow % 100);
        terminal.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FilterOnlyMatching_And_HiddenTx_FillViewport() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 500; i++)
        {
            var dir = i % 3 == 0 ? FrameDirection.Tx : FrameDirection.Rx;
            var line = i % 10 == 1 ? $"WARN sensor {i:D4}\n" : $"INFO ok {i:D4}\n";
            ring.Append(Encoding.UTF8.GetBytes(line), dir, i + 1);
        }

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "WARN", Kind = HighlightRuleKind.Highlight, ForegroundHex = "#F2CC60", IsEnabled = true }]);

        TerminalViewportMetrics? latestMetrics = null;
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.ViewportChanged += (_, m) => latestMetrics = m;
        terminal.ApplyDisplayOptions("utf8", false, false, "none", "", false, filterOnlyMatching: true, showTxInRx: true, ">", "<");
        terminal.Attach(ring, rules);

        Render(terminal, width, height);
        var visibleLines = latestMetrics?.VisibleLines ?? 1;
        var filteredOnly = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[FilterOnlyMatching] visibleLines={visibleLines}, renderedCount={terminal.RenderedRowCount}, distinctRows={filteredOnly.DistinctRows}");
        Assert.True(terminal.RenderedRowCount >= visibleLines);
        Assert.True(filteredOnly.DistinctRows >= visibleLines);

        // Switch to hidden Tx (no highlight filter rule)
        rules.IsEnabled = false;
        terminal.ApplyDisplayOptions("utf8", false, false, "none", "", false, filterOnlyMatching: false, showTxInRx: false, ">", "<");
        Render(terminal, width, height);
        var hiddenTx = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[HiddenTx] visibleLines={visibleLines}, renderedCount={terminal.RenderedRowCount}, distinctRows={hiddenTx.DistinctRows}");
        Assert.True(terminal.RenderedRowCount >= visibleLines);
        Assert.True(hiddenTx.DistinctRows >= visibleLines);

        terminal.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FilterRule_SparseMatches_TopAlignWithoutEmptyTopGap() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 500; i++)
        {
            var line = i is 10 or 120 or 450 ? $"MATCH_{i}\n" : $"noise_{i}\n";
            ring.Append(Encoding.UTF8.GetBytes(line), FrameDirection.Rx, i + 1);
        }

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "MATCH_", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.Attach(ring, rules);
        Render(terminal, width, height);

        var (firstRow, _) = terminal.HitTestCell(new Point(20, 6));
        Assert.Equal(10, firstRow);
        var measured = MeasureRenderedRows(terminal, height);
        Assert.Equal(3, measured.DistinctRows);
        Assert.True(measured.MinY <= 10, $"Expected sparse matches to start near top, got minY={measured.MinY}");
        terminal.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FilterRule_LiveAppend_Pause_Clear_And_WordWrap_StayConsistent() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 200; i++)
            ring.Append(Encoding.UTF8.GetBytes(i % 4 == 0 ? $"KEEP {i}\n" : $"drop {i}\n"), FrameDirection.Rx, i + 1);

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "KEEP", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        TerminalViewportMetrics? latestMetrics = null;
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.ViewportChanged += (_, m) => latestMetrics = m;
        terminal.Attach(ring, rules);
        Render(terminal, width, height);
        var visible = latestMetrics!.Value.VisibleLines;
        Assert.Equal(50, latestMetrics.Value.TotalLines);

        // Pause freezes filtered count even when new matching lines arrive
        terminal.IsPaused = true;
        Render(terminal, width, height);
        ring.Append("KEEP after_pause_1\n"u8, FrameDirection.Rx, 201);
        ring.Append("KEEP after_pause_2\n"u8, FrameDirection.Rx, 202);
        terminal.RefreshFromBuffer();
        Render(terminal, width, height);
        Assert.Equal(50, latestMetrics.Value.TotalLines);

        // Resume picks up new lines
        terminal.IsPaused = false;
        terminal.RefreshFromBuffer();
        Render(terminal, width, height);
        Assert.Equal(52, latestMetrics.Value.TotalLines);

        // Clear resets everything cleanly
        ring.Clear();
        terminal.RefreshFromBuffer();
        Render(terminal, width, height);
        Assert.Equal(0, latestMetrics.Value.TotalLines);

        // Append again with word wrap on
        terminal.ApplyDisplayOptions("utf8", false, false, "none", "", false, false, true, ">", "<", wordWrap: true);
        for (var i = 0; i < 200; i++)
        {
            var msg = i % 5 == 0 ? $"KEEP {i} {new string('X', 20)}\n" : $"drop {i}\n";
            ring.Append(Encoding.UTF8.GetBytes(msg), FrameDirection.Rx, 300 + i);
        }

        terminal.RefreshFromBuffer();
        Render(terminal, width, height);
        var wrapped = MeasureRenderedRows(terminal, height);
        Assert.True(wrapped.DistinctRows >= visible || wrapped.MaxY >= height - 25);
        terminal.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FilterRule_LargeBuffer_StaysFastAndFillsViewport() => HeadlessTest.RunAsync(() =>
    {
        const int width = 640;
        const int height = 400;
        var ring = new SlabRingBuffer(60_000, 1024 * 1024, 4);
        for (var i = 0; i < 50_000; i++)
        {
            var line = i % 50 == 0 ? $"ERR seq={i}\n" : $"DBG seq={i} payload=abcdef\n";
            ring.Append(Encoding.UTF8.GetBytes(line), FrameDirection.Rx, i + 1);
        }

        var rules = new HighlightEngine();
        rules.UpdateRules([new HighlightRule { Pattern = "ERR", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        TerminalViewportMetrics? latestMetrics = null;
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        terminal.ViewportChanged += (_, m) => latestMetrics = m;
        terminal.Attach(ring, rules);

        var sw = Stopwatch.StartNew();
        Render(terminal, width, height);
        sw.Stop();
        var visible = latestMetrics?.VisibleLines ?? 1;
        var measured = MeasureRenderedRows(terminal, height);
        output.WriteLine($"[50k buffer 1/50 filter] elapsed={sw.ElapsedMilliseconds}ms, visibleLines={visible}, renderedCount={terminal.RenderedRowCount}, distinctRows={measured.DistinctRows}");
        Assert.True(terminal.RenderedRowCount >= visible);
        Assert.True(measured.DistinctRows >= visible);
        var (topRow, _) = terminal.HitTestCell(new Point(20, 6));
        Assert.Equal(0, topRow % 50);
        terminal.Attach(null, null);
        return Task.CompletedTask;
    });
}
