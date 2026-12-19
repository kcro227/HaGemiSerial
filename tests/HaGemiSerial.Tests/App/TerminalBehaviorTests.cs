using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Core.Terminal;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class TerminalBehaviorTests
{
    [Fact]
    public void LocalEcho_LeavesSplitRxIntact_AndDoesNotExecuteKeys()
    {
        var vt = new Vt100ScreenBuffer();
        vt.Feed("中"u8[..1]);
        vt.EchoInput("ab"u8);
        vt.EchoInput("\u001b[D"u8);
        vt.EchoInput("\u001bOP"u8);
        vt.EchoInput("\b"u8);
        Assert.Equal("a", vt.ExportPlainText().TrimEnd());
        vt.Feed("中"u8[1..]);
        vt.Feed("\u001b[3"u8);
        vt.EchoInput("\u0003"u8);
        vt.Feed("1mX"u8);
        vt.EchoInput("\u001b[200~\r\nabc\u007f\u001b[201~"u8);
        Assert.Equal("a中^CX" + Environment.NewLine + "ab", vt.ExportPlainText().TrimEnd());
        List<TerminalCell[]> snapshot = [];
        vt.SnapshotViewport(0, 2, snapshot, out _, out _, out _);
        Assert.Equal("#F14C4C", snapshot[0][4].ForegroundHex);
    }

    [Fact]
    public void AlternateScreen_RestoresPromptStyleAndScrollbackAfterResize()
    {
        var vt = new Vt100ScreenBuffer(40, 6);
        vt.FeedText("history\r\n1\r\n2\r\n3\r\n4\r\n5\r\n\u001b[32m$ ");
        var original = vt.ExportPlainText();
        vt.FeedText("\u001b[?10");
        vt.FeedText("49h\u001b[31meditor");
        Assert.Equal("editor", vt.ExportPlainText().TrimEnd());
        vt.FeedText("\r\nA\r\nB\r\nC\r\nD\r\nE\r\nF\u001b[3J");
        vt.Resize(35, 5);
        vt.FeedText("\u001b[?1049l");
        Assert.Equal(original, vt.ExportPlainText());
        vt.FeedText("X");
        List<TerminalCell[]> rows = [];
        vt.SnapshotViewport(6, 1, rows, out _, out var cursor, out var col);
        Assert.Equal((6, 3), (cursor, col));
        Assert.Equal(new TerminalCell('X', "#89D185"), rows.Single()[2]);
    }

    [Fact]
    public void SaveRestoreCursor_AndShrinkKeepTheActivePrompt()
    {
        var vt = new Vt100ScreenBuffer(40, 7);
        vt.FeedText("1\r\n2\r\n3\r\n4\r\n5\r\n6\r\ncmd>\u001b7\u001b[1;1HT\u001b8a");
        vt.Resize(40, 5);
        vt.FeedText("b\u001b[s\u001b[2;1HZ\u001b[uc");
        Assert.StartsWith("T", vt.ExportPlainText());
        Assert.EndsWith("cmd>abc", vt.ExportPlainText().TrimEnd());
    }

    [Fact]
    public async Task Loopback_ParsesPartialRegionsColorAndAlternateScreenBeforeFraming()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenAsync(workspace, port);
        doc.ToggleTerminalMode();
        var vt = doc.Session.TerminalScreen;
        vt.Resize(40, 5);
        await SendLoopbackAsync(doc, "main>\u001b[?1049h\u001b[2Jheader\r\nA\r\nB\r\nC\r\nfooter"u8.ToArray());
        await SendLoopbackAsync(doc, "\u001b[2;4r\u001b[4;1H\r\nX\b\u001b[3"u8.ToArray());
        await SendLoopbackAsync(doc, "1mD"u8.ToArray());
        Assert.Equal(string.Join(Environment.NewLine, "header", "B", "C", "D", "footer"), vt.GetSelectedText(0, 0, 4, 40));
        List<TerminalCell[]> rows = [];
        vt.SnapshotViewport(0, 5, rows, out _, out _, out _);
        var reused = rows[3];
        Assert.Equal(new TerminalCell('D', "#F14C4C"), reused[0]);
        await SendLoopbackAsync(doc, "\u001b[2;1H\u001bMZ"u8.ToArray());
        vt.SnapshotViewport(0, 5, rows, out _, out _, out _, reuseRows: true);
        Assert.Same(reused, rows[3]);
        Assert.Equal("C", Vt100ScreenBuffer.RowToTrimmedString(rows[3]));
        Assert.Equal("footer", Vt100ScreenBuffer.RowToTrimmedString(rows[4]));
        await SendLoopbackAsync(doc, "\u001b[?1049l"u8.ToArray());
        Assert.Equal("main>", vt.ExportPlainText().TrimEnd());
    }

    [Fact]
    public async Task SwitchingModes_DoesNotReplayConnectionMessagesOrOrdinaryLogData()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenAsync(workspace, port);
        await SendLoopbackAsync(doc, "old log"u8.ToArray());
        doc.ToggleTerminalMode();
        var vt = doc.Session.TerminalScreen;
        Assert.Empty(vt.ExportPlainText().TrimEnd());
        await SendLoopbackAsync(doc, "prompt>\u001b[2"u8.ToArray());
        doc.ToggleTerminalMode();
        await SendLoopbackAsync(doc, "ordinary"u8.ToArray());
        doc.ToggleTerminalMode();
        await SendLoopbackAsync(doc, "J"u8.ToArray());
        Assert.Equal("prompt>J", vt.ExportPlainText().TrimEnd());
    }

    [Fact]
    public async Task Reconnect_DiscardsOldPasteAndDeviceModes()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenAsync(workspace, port);
        doc.ToggleTerminalMode();
        var old = doc.Session.ConnectionGeneration;
        var vt = doc.Session.TerminalScreen;
        await SendLoopbackAsync(doc, "main>\u001b[?1049;1;2004h\u001b[?25l"u8.ToArray());
        Assert.True(vt.ApplicationCursorKeys && vt.BracketedPaste);
        vt.SnapshotViewport(0, 1, [], out _, out var cursor, out _);
        Assert.Equal(-1, cursor);
        await doc.ToggleConnectionCommand.ExecuteAsync(null);
        await doc.ToggleConnectionCommand.ExecuteAsync(null);
        Assert.True(doc.IsConnected, doc.ConnectionErrorText);
        Assert.NotEqual(old, doc.Session.ConnectionGeneration);
        await doc.SendRawTerminalBytesAsync("stale"u8.ToArray(), old);
        Assert.DoesNotContain("stale", TxText(doc));
        Assert.False(vt.ApplicationCursorKeys || vt.BracketedPaste);
        Assert.Equal("main>", vt.ExportPlainText().TrimEnd());
        vt.SnapshotViewport(0, 1, [], out _, out cursor, out _);
        Assert.Equal(0, cursor);
    }

    [Fact]
    public Task Window_SelectCopyInterruptAndPaste_UseFocusedTerminalOnly() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var a = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var b = new SerialPortInfo { PortName = "MOCK-B", IsMock = true };
        await using var workspace = new MainWindowViewModel([a, b]);
        var first = await OpenAsync(workspace, a);
        var second = await OpenAsync(workspace, b);
        var window = new MainWindow { DataContext = workspace };
        workspace.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            second.TogglePause();
            second.ToggleTerminalModeCommand.Execute(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var terminal = window.GetVisualDescendants().OfType<VirtualTerminalControl>().Single(c => c.IsEffectivelyVisible);
            Assert.True(terminal.IsFocused);
            Assert.False(workspace.ShowSharedTxPane);
            var vt = second.Session.TerminalScreen;
            vt.FeedText("ready");
            second.RefreshTerminalFrame();
            window.UpdateLayout();
            var start = terminal.TranslatePoint(new Point(7, 9), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(95, 0));
            window.MouseUp(start + new Vector(95, 0), MouseButton.Left);
            Assert.Equal("ready", terminal.GetSelectedText());
            Press(terminal, Key.C, KeyModifiers.Control);
            Assert.Equal("ready", await window.Clipboard!.TryGetTextAsync());
            Assert.Empty(TxText(second));
            vt.FeedText("\u001b[?1049hother");
            second.RefreshTerminalFrame();
            Assert.Empty(terminal.GetSelectedText());
            vt.FeedText("\u001b[?1049l");
            second.RefreshTerminalFrame();
            Assert.Equal("ready", vt.ExportPlainText().TrimEnd());
            Press(terminal, Key.C, KeyModifiers.Control);
            Press(terminal, Key.M, KeyModifiers.Control);
            Press(terminal, Key.J, KeyModifiers.Control);
            Press(terminal, Key.Up);
            vt.FeedText("\u001b[?1;2004h");
            Press(terminal, Key.Up);
            Press(terminal, Key.Tab, KeyModifiers.Shift);
            Press(terminal, Key.F1);
            terminal.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "中文\r\n" });
            await window.Clipboard!.SetTextAsync("A\r\nB\nC\u001b[201~");
            Press(terminal, Key.V, KeyModifiers.Control);
            const string expected = "\u0003\r\n\u001b[A\u001bOA\u001b[Z\u001bOP中文\u001b[200~A\rB\rC[201~\u001b[201~";
            await WaitForTxAsync(second, expected);
            Assert.Empty(TxText(first));
            workspace.ActivateSession(first);
            workspace.ActivateSession(second);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(terminal.IsFocused);
            second.ToggleTerminalMode();
            Assert.True(second.IsPaused);
            Assert.True(workspace.ShowSharedTxPane);

            workspace.SplitFocusedPaneRight();
            workspace.ActivateSession(first);
            first.ToggleTerminalMode();
            workspace.ActivateSession(second);
            second.ToggleTerminalMode();
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var panes = window.GetVisualDescendants().OfType<VirtualTerminalControl>()
                .Where(c => c.IsEffectivelyVisible).ToArray();
            Assert.Equal(2, panes.Length);
            var left = panes.Single(c => ReferenceEquals(c.DataContext, first));
            var right = panes.Single(c => ReferenceEquals(c.DataContext, second));
            Assert.True(right.IsFocused);
            Press(right, Key.Enter);
            await WaitForTxAsync(second, expected + "\r");
            var click = left.TranslatePoint(new Point(10, 10), window)!.Value;
            window.MouseDown(click, MouseButton.Left);
            window.MouseUp(click, MouseButton.Left);
            Assert.Same(first, workspace.ActiveSession);
            Assert.True(left.IsFocused);
            Press(left, Key.Back);
            await WaitForTxAsync(first, "\b");
            Assert.Equal(expected + "\r", TxText(second));
        }
        finally
        {
            workspace.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    private static void Press(VirtualTerminalControl control, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        var e = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
        control.RaiseEvent(e);
        Assert.True(e.Handled);
    }

    private static async Task WaitForTxAsync(SessionDocumentViewModel doc, string expected)
    {
        var deadline = Environment.TickCount64 + 3000;
        while (TxText(doc).Length < expected.Length && Environment.TickCount64 < deadline) await Task.Delay(10);
        Assert.Equal(expected, TxText(doc));
    }

    private static string TxText(SessionDocumentViewModel doc)
    {
        var result = new StringBuilder();
        var count = doc.RingBuffer.GetStats().Count;
        Span<byte> buffer = stackalloc byte[512];
        for (var i = 0; i < count; i++)
        {
            if (doc.RingBuffer.TryCopyFrame(i, buffer, out var record, out var size) && record.Direction == FrameDirection.Tx)
                result.Append(Encoding.UTF8.GetString(buffer[..size]));
        }
        return result.ToString();
    }

    private static async Task<SessionDocumentViewModel> OpenAsync(MainWindowViewModel workspace, SerialPortInfo port)
    {
        workspace.AddNewSession();
        var doc = workspace.ActiveSession!;
        doc.SelectedPort = port;
        doc.MockPreset = MockThroughputPreset.LoopbackOnly;
        doc.FramingMode = FramingMode.None;
        await doc.ToggleConnectionCommand.ExecuteAsync(null);
        Assert.True(doc.IsConnected, doc.ConnectionErrorText);
        return doc;
    }

    private static async Task SendLoopbackAsync(SessionDocumentViewModel doc, byte[] payload)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnBatch(ReadOnlySpan<byte> data, ReadOnlySpan<FrameSlice> _, FrameDirection direction)
        {
            if (direction == FrameDirection.Rx && data.SequenceEqual(payload)) received.TrySetResult();
        }
        doc.Session.FramesBatchProcessed += OnBatch;
        try
        {
            await doc.Session.SendAsync(payload);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            doc.Session.FramesBatchProcessed -= OnBatch;
        }
    }
}
