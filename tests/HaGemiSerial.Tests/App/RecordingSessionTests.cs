using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.App.Views.Sidebar;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class RecordingSessionTests
{
    [Fact]
    public Task FilesSidebar_RecordingCardControlsTheSameSessionAsThePathEditor() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenLoopbackAsync(workspace, port);
        doc.LogFilePath = Path.Combine(profile.DirectoryPath, "ui.log");
        workspace.SelectActivity("Files");
        var window = new MainWindow { DataContext = workspace };
        workspace.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            var files = window.GetVisualDescendants().OfType<FilesView>().Single();
            var path = files.GetVisualDescendants().OfType<TextBox>().Single(box => box.Text == doc.LogFilePath);
            var buttons = files.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Command == doc.ToggleDiskLoggingCommand).ToList();
            Assert.Equal(2, buttons.Count);
            Assert.False(path.IsReadOnly);
            var card = buttons.Single(b => !b.Classes.Contains("accent"));
            var point = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.NotNull(doc.ToggleDiskLoggingCommand.ExecutionTask);
            await doc.ToggleDiskLoggingCommand.ExecutionTask;
            Assert.True(doc.IsLoggingToDisk, doc.LogErrorText);
            Assert.True(path.IsReadOnly);
            await EchoAsync(doc, "UI"u8.ToArray());
            buttons.Single(b => b.Classes.Contains("accent")).Command!.Execute(null);
            await doc.ToggleDiskLoggingCommand.ExecutionTask;
            Assert.False(path.IsReadOnly);
            Assert.Equal("UIUI", await File.ReadAllTextAsync(doc.LogFilePath));
        }
        finally
        {
            workspace.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public async Task SamePath_TwoLoopbacksKeepSeparateFilesAcrossPauseAndStop()
    {
        using var profile = new IsolatedAppProfile();
        var a = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var b = new SerialPortInfo { PortName = "MOCK-B", IsMock = true };
        await using var workspace = new MainWindowViewModel([a, b]);
        var first = await OpenLoopbackAsync(workspace, a);
        var second = await OpenLoopbackAsync(workspace, b);
        var path = Path.Combine(profile.DirectoryPath, "shared.log");
        first.LogFilePath = second.LogFilePath = path;
        first.LogWriteDisplay = second.LogWriteDisplay = true;

        await first.ToggleDiskLoggingCommand.ExecuteAsync(null);
        await EchoAsync(first, "A1"u8.ToArray());
        await second.ToggleDiskLoggingCommand.ExecuteAsync(null);
        Assert.True(first.IsLoggingToDisk, first.LogErrorText);
        Assert.True(second.IsLoggingToDisk, second.LogErrorText);
        Assert.Equal(path, first.LogTextPathDisplay);
        var secondText = Path.Combine(profile.DirectoryPath, "shared-MOCK-B.log");
        Assert.Equal(secondText, second.LogTextPathDisplay);
        Assert.Equal(secondText, second.Session.CurrentLogTextPath);
        var secondRaw = second.LogRawPathDisplay;
        var secondDisplay = second.LogDisplayPathDisplay;
        Assert.NotEqual(first.LogRawPathDisplay, secondRaw);
        Assert.NotEqual(first.LogDisplayPathDisplay, secondDisplay);

        first.TogglePauseLoggingCommand.Execute(null);
        await EchoAsync(first, "SKIP"u8.ToArray());
        await EchoAsync(second, "B1"u8.ToArray());
        Assert.Equal(8, first.Session.LoggedSkippedBytes);
        Assert.Equal(0, second.Session.LoggedSkippedBytes);
        first.TogglePauseLoggingCommand.Execute(null);
        await EchoAsync(first, "A2"u8.ToArray());
        await first.ToggleDiskLoggingCommand.ExecuteAsync(null);
        Assert.False(first.IsLoggingToDisk);
        Assert.True(second.Session.SampleStats().IsLoggingToDisk);
        await EchoAsync(second, "B2"u8.ToArray());
        await second.ToggleDiskLoggingCommand.ExecuteAsync(null);

        Assert.Equal(secondText, second.LogTextPathDisplay);
        Assert.Equal(path, second.BuildRecordingOptions().LastPath);
        Assert.Equal("A1A1A2A2", await File.ReadAllTextAsync(path));
        Assert.Equal("A1A1A2A2", await File.ReadAllTextAsync(Path.ChangeExtension(path, "raw")));
        Assert.Equal("B1B1B2B2", await File.ReadAllTextAsync(secondText));
        Assert.Equal("B1B1B2B2", await File.ReadAllTextAsync(secondRaw));
        Assert.Equal(4, (await File.ReadAllLinesAsync(secondDisplay)).Length);
        Assert.DoesNotContain("SKIP", await File.ReadAllTextAsync(Path.ChangeExtension(path, "display.txt")));
    }

    [Fact]
    public async Task FailedSecondOutput_PreservesExistingRawAndOpensFallbackBeforeReportingSuccess()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenLoopbackAsync(workspace, port);
        doc.LogFilePath = Path.Combine(profile.DirectoryPath, "blocked.log");
        Directory.CreateDirectory(doc.LogFilePath);
        var originalRaw = doc.LogRawPathDisplay;
        await File.WriteAllTextAsync(originalRaw, "KEEP");

        await doc.ToggleDiskLoggingCommand.ExecuteAsync(null);
        Assert.True(doc.IsLoggingToDisk, doc.LogErrorText);
        Assert.Equal(Path.Combine(profile.DirectoryPath, "record"), Path.GetDirectoryName(doc.ActiveLogFilePath));
        Assert.Contains(doc.ActiveLogFilePath, doc.LogErrorText);
        Assert.True(File.Exists(doc.LogRawPathDisplay));
        Assert.True(File.Exists(doc.LogTextPathDisplay));
        Assert.Equal("KEEP", await File.ReadAllTextAsync(originalRaw));
        await EchoAsync(doc, "ok"u8.ToArray());
        var fallback = doc.LogTextPathDisplay;
        await doc.ToggleDiskLoggingCommand.ExecuteAsync(null);
        Assert.Equal("okok", await File.ReadAllTextAsync(fallback));
    }

    [Fact]
    public async Task BothLocationsFail_NoRecordingIsPublishedAndOriginalPathCanBeRetried()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        await using var workspace = new MainWindowViewModel([port]);
        var doc = await OpenLoopbackAsync(workspace, port);
        var blocked = Path.Combine(profile.DirectoryPath, "blocked.log");
        Directory.CreateDirectory(blocked);
        await File.WriteAllTextAsync(Path.Combine(profile.DirectoryPath, "record"), "not a directory");
        doc.LogFilePath = blocked;
        var raw = doc.LogRawPathDisplay;
        var reportedActive = false;
        doc.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(doc.IsLoggingToDisk)) reportedActive |= doc.IsLoggingToDisk;
        };
        await doc.ToggleDiskLoggingCommand.ExecuteAsync(null);
        doc.RefreshStatsTick();
        Assert.False(reportedActive);
        Assert.False(doc.IsLogConfigurationLocked);
        Assert.False(doc.Session.SampleStats().IsLoggingToDisk);
        Assert.Empty(doc.ActiveLogFilePath);
        Assert.NotEmpty(doc.LogErrorText);
        Assert.Equal(blocked, doc.LogFilePath);
        using (File.Open(raw, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        doc.LogWriteText = false;
        doc.LogFilePath = raw;
        await doc.ToggleDiskLoggingCommand.ExecuteAsync(null);
        Assert.True(doc.IsLoggingToDisk, doc.LogErrorText);
        Assert.Equal(raw, doc.Session.CurrentLogRawPath);
        await doc.ToggleDiskLoggingCommand.ExecuteAsync(null);
    }

    private static async Task<SessionDocumentViewModel> OpenLoopbackAsync(
        MainWindowViewModel workspace, SerialPortInfo port)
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

    private static async Task EchoAsync(SessionDocumentViewModel doc, byte[] payload)
    {
        // RX is logged just before FramesBatchProcessed. Wait for that boundary before pausing/stopping.
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnBatch(ReadOnlySpan<byte> data, ReadOnlySpan<FrameSlice> _, FrameDirection direction)
        {
            if (direction == FrameDirection.Rx && data.SequenceEqual(payload)) received.TrySetResult();
        }

        doc.Session.FramesBatchProcessed += OnBatch;
        try
        {
            await doc.Session.SendAsync(payload);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            doc.Session.FramesBatchProcessed -= OnBatch;
        }
    }
}
