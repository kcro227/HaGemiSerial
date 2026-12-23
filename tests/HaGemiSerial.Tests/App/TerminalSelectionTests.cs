using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using HaGemiSerial.App.Controls;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Routing;
using HaGemiSerial.Core.Terminal;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class TerminalSelectionTests
{
    private static void Render(Control control, int width = 600, int height = 260)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
    }

    private static void DragSelect(Window window, Point start, Point end)
    {
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end);
        window.MouseUp(end, MouseButton.Left);
    }

    [Fact]
    public Task DragSelectionAtBottom_PausesAutoScroll_AndKeepsExactSelectedTextOnNewData() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 60; i++)
            ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D3}_PAYLOAD\n"), FrameDirection.Rx, i + 1);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        var window = new Window { Content = terminal, Width = 600, Height = 260 };
        TerminalViewportMetrics? metrics = null;
        terminal.ViewportChanged += (_, m) => metrics = m;
        try
        {
            window.Show();
            window.UpdateLayout();
            terminal.Attach(ring, null);
            Render(terminal);
            Assert.True(metrics!.Value.IsAtBottom);

            // Drag across two visible rows near the middle of the viewport
            window.MouseDown(new Point(12, 80), MouseButton.Left);
            window.MouseMove(new Point(220, 100));
            var topRowMidDrag = terminal.HitTestCell(new Point(20, 8)).Item1;

            // Append 20 frames MID-DRAG (mouse still held down!) - viewport must NOT move!
            for (var i = 60; i < 80; i++)
                ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D3}_PAYLOAD\n"), FrameDirection.Rx, i + 1);
            terminal.RefreshFromBuffer();
            Render(terminal);
            Assert.Equal(topRowMidDrag, terminal.HitTestCell(new Point(20, 8)).Item1);

            window.MouseUp(new Point(220, 100), MouseButton.Left);
            var selectedBefore = terminal.GetSelectedText();
            var topRowBefore = terminal.HitTestCell(new Point(20, 8)).Item1;
            Assert.False(string.IsNullOrWhiteSpace(selectedBefore));
            Assert.False(metrics.Value.IsAtBottom);

            // Append 20 more frames AFTER releasing mouse while selection is active
            for (var i = 80; i < 100; i++)
                ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D3}_PAYLOAD\n"), FrameDirection.Rx, i + 1);

            terminal.RefreshFromBuffer();
            Render(terminal);

            var topRowAfter = terminal.HitTestCell(new Point(20, 8)).Item1;
            Assert.Equal(topRowBefore, topRowAfter);
            Assert.Equal(selectedBefore, terminal.GetSelectedText());
            Assert.False(metrics.Value.IsAtBottom);
        }
        finally
        {
            terminal.Attach(null, null);
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task SingleClickWithoutDrag_KeepsAutoScrollActive() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 40; i++)
            ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D3}\n"), FrameDirection.Rx, i + 1);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        var window = new Window { Content = terminal, Width = 600, Height = 260 };
        TerminalViewportMetrics? metrics = null;
        terminal.ViewportChanged += (_, m) => metrics = m;
        try
        {
            window.Show();
            window.UpdateLayout();
            terminal.Attach(ring, null);
            Render(terminal);

            window.MouseDown(new Point(40, 80), MouseButton.Left);
            window.MouseUp(new Point(40, 80), MouseButton.Left);

            for (var i = 40; i < 60; i++)
                ring.Append(Encoding.UTF8.GetBytes($"LINE_{i:D3}\n"), FrameDirection.Rx, i + 1);

            terminal.RefreshFromBuffer();
            Render(terminal);
            Assert.True(metrics!.Value.IsAtBottom);
        }
        finally
        {
            terminal.Attach(null, null);
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task SelectionSurvivesRingBufferEviction_WithoutDriftingToNewerFrames() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(32, 8192, 2);
        for (var i = 0; i < 32; i++)
            ring.Append(Encoding.UTF8.GetBytes($"ROW_{i:D3}\n"), FrameDirection.Rx, i + 1);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        var window = new Window { Content = terminal, Width = 600, Height = 260 };
        try
        {
            window.Show();
            window.UpdateLayout();
            terminal.Attach(ring, null);
            terminal.SetScrollOffset(10);
            Render(terminal);

            var (row, _) = terminal.HitTestCell(new Point(20, 8));
            DragSelect(window, new Point(12, 8), new Point(160, 8));
            var selectedBefore = terminal.GetSelectedText();
            Assert.Contains($"ROW_{row:D3}", selectedBefore);

            // Push 5 new frames -> evicts 5 oldest frames from the 32-entry ring buffer
            for (var i = 32; i < 37; i++)
                ring.Append(Encoding.UTF8.GetBytes($"ROW_{i:D3}\n"), FrameDirection.Rx, i + 1);

            terminal.RefreshFromBuffer();
            Render(terminal);

            Assert.Equal(selectedBefore, terminal.GetSelectedText());
        }
        finally
        {
            terminal.Attach(null, null);
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task SplitChannelDragSelection_StaysPinnedWhenNewMatchesArrive() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(1024, 65536, 2);
        for (var i = 0; i < 80; i++)
            ring.Append(Encoding.UTF8.GetBytes(i % 2 == 0 ? $"ERR_{i:D3}\n" : $"OK_{i:D3}\n"), FrameDirection.Rx, i + 1);

        var router = new ChannelRuleRouter();
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR" }] }]);

        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        var window = new Window { Content = terminal, Width = 600, Height = 260 };
        try
        {
            window.Show();
            window.UpdateLayout();
            terminal.SetChannelRouteFilter(router, 1);
            terminal.Attach(ring, null);
            Render(terminal);

            DragSelect(window, new Point(12, 80), new Point(180, 100));
            var selectedBefore = terminal.GetSelectedText();
            var topRowBefore = terminal.HitTestCell(new Point(20, 8)).Item1;
            Assert.Contains("ERR_", selectedBefore);

            for (var i = 80; i < 120; i++)
                ring.Append(Encoding.UTF8.GetBytes(i % 2 == 0 ? $"ERR_{i:D3}\n" : $"OK_{i:D3}\n"), FrameDirection.Rx, i + 1);

            terminal.RefreshFromBuffer();
            Render(terminal);

            Assert.Equal(topRowBefore, terminal.HitTestCell(new Point(20, 8)).Item1);
            Assert.Equal(selectedBefore, terminal.GetSelectedText());
        }
        finally
        {
            terminal.SetChannelRouteFilter(null, -1);
            terminal.Attach(null, null);
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Vt100TerminalMode_DragSelection_PausesAutoScroll_AndSurvivesScrollbackEviction() => HeadlessTest.RunAsync(() =>
    {
        var vt = new Vt100ScreenBuffer(80, 12);
        var terminal = new VirtualTerminalControl { ShowTimestamp = false };
        var window = new Window { Content = terminal, Width = 600, Height = 260 };
        TerminalViewportMetrics? metrics = null;
        terminal.ViewportChanged += (_, m) => metrics = m;
        try
        {
            window.Show();
            window.UpdateLayout();
            terminal.Attach(null, null, vt, interactive: true);

            // Feed enough lines to fill scrollback close to capacity
            var sb = new StringBuilder();
            for (var i = 0; i < Vt100ScreenBuffer.MaxScrollbackLines + 20; i++)
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"VT_{i:D5}\r\n");
            vt.FeedText(sb.ToString());
            terminal.RefreshFromBuffer();
            Render(terminal);
            Assert.True(metrics!.Value.IsAtBottom);

            // Mid-drag: select lines and push new VT output (triggers scrollback eviction!)
            window.MouseDown(new Point(12, 40), MouseButton.Left);
            window.MouseMove(new Point(160, 60));
            var topRowMid = terminal.HitTestCell(new Point(20, 8)).Item1;
            var baseBefore = vt.GetHistoryRange().BaseIndex;

            vt.FeedText("VT_NEW_1\r\nVT_NEW_2\r\nVT_NEW_3\r\nVT_NEW_4\r\nVT_NEW_5\r\n");
            terminal.RefreshFromBuffer();
            Render(terminal);

            window.MouseUp(new Point(160, 60), MouseButton.Left);
            var selected = terminal.GetSelectedText();
            var baseAfter1 = vt.GetHistoryRange().BaseIndex;
            Assert.True(baseAfter1 > baseBefore); // confirm eviction actually happened!
            Assert.Equal(topRowMid - (int)(baseAfter1 - baseBefore), terminal.HitTestCell(new Point(20, 8)).Item1);
            Assert.False(metrics.Value.IsAtBottom);
            Assert.False(string.IsNullOrWhiteSpace(selected));

            // Push even more output after release -> selected text must stay identical!
            vt.FeedText("VT_NEW_6\r\nVT_NEW_7\r\nVT_NEW_8\r\n");
            terminal.RefreshFromBuffer();
            Render(terminal);
            Assert.Equal(selected, terminal.GetSelectedText());
        }
        finally
        {
            terminal.Attach(null, null);
            window.Close();
        }

        return Task.CompletedTask;
    });
}
