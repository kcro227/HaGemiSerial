using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.ViewModels.Features;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Protocols.Parsing;
using HaGemiSerial.Protocols.FileTransfer;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class SignalWorkspaceTests
{
    private static readonly SerialPortInfo Loopback = new() { PortName = "MOCK-LB", IsMock = true };

    [Fact]
    public Task HomeAndPluginButtons_ReachActualCommands() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            void Click(System.Windows.Input.ICommand command, object? parameter = null, string? name = null)
            {
                window.UpdateLayout();
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
                    (name is null || b.Name == name) && b.Command == command && Equals(b.CommandParameter, parameter));
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }

            Assert.Equal("Signal Dark", vm.Appearance.SelectedThemePreset);
            vm.Appearance.ToggleTheme();
            Assert.Equal("Signal Light", vm.Appearance.SelectedThemePreset);
            Click(vm.PreparePortCommand, Loopback);
            var draft = Assert.Single(vm.Sessions);
            Assert.True(draft.IsDraft);
            Assert.Empty(vm.OpenedSessions);
            Assert.True(vm.ShowTitleBarTabs);
            Assert.False(vm.PrimaryGroup.ShowTabBar);
            Click(vm.PrimaryGroup.CloseTabCommand, draft);
            Assert.Empty(vm.Sessions);
            Click(vm.SelectActivityCommand, "Protocols");
            Assert.True(vm.IsProtocolsTab);
            Click(vm.Protocols.AddAutoReplyRuleCommand);
            Assert.False(vm.Protocols.AutoReplyRules.Last().IsEnabled);
            Click(vm.SelectActivityCommand, "0", "BtnConnections");
            Click(vm.OpenPluginsCommand);
            Assert.True(vm.IsPluginsTab);
            Click(vm.OpenExtensionCommand);
            var panel = vm.Protocols;
            Click(panel.LoadExampleCommand);
            Assert.Contains("3.300 V", panel.Preview);
            Click(panel.InstallExtensionCommand);
            Assert.True(panel.Installed);
            Click(vm.OpenPluginsCommand, name: "BtnPlugins");
            Click(panel.ToggleExtensionCommand, panel.Rules.Last());
            Assert.True(panel.Rules.Last().IsEnabled);
            Click(panel.ToggleExtensionCommand, panel.Rules.Last());
            Click(panel.RequestRemovalCommand, panel.Rules.Last());
            Click(panel.RemoveExtensionCommand);
            Assert.Single(panel.Rules);
            Click(vm.OpenWaveformInCurrentPaneCommand);
            Assert.Single(vm.Waveforms);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public async Task DuplicateDraft_UsesFocusedParametersAndSwitchesBackToOpenPort()
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var first = vm.ActiveSession!;
        vm.AddNewSession();
        var second = vm.ActiveSession!;
        second.SelectedBaudPreset = "57600";
        await vm.SidebarToggleConnectionAsync();
        Assert.Same(second, Assert.Single(vm.OpenedSessions));
        Assert.True(first.IsDraft);
        Assert.Equal(57600, second.BaudRate);
        vm.ActivateSession(first);
        Assert.True(vm.IsSidebarSwitchAction);
        await vm.SidebarToggleConnectionAsync();
        Assert.Same(second, vm.ActiveSession);
        Assert.True(second.IsConnected);
        await vm.SidebarToggleConnectionAsync();
        Assert.False(second.IsConnected);
    }

    [Fact]
    public async Task Extension_InstallReceiveClearPersistDisableAndRejectInvalidInput()
    {
        using var profile = new IsolatedAppProfile();
        await using (var vm = new MainWindowViewModel([Loopback]))
        {
            var p = vm.Protocols;
            p.ExtensionJson = "{";
            p.InstallExtensionCommand.Execute(null);
            Assert.True(p.InvalidExtension);
            p.LoadExampleCommand.Execute(null);
            p.SampleHex = "GG";
            p.TestExtensionCommand.Execute(null);
            Assert.True(p.SampleMismatch);
            Assert.Empty(p.Preview);
            p.InstallExtensionCommand.Execute(null);
            Assert.True(p.Installed);
            Assert.False(p.Rules.Last().IsEnabled);
            p.InstallExtensionCommand.Execute(null);
            Assert.True(p.DuplicateHeader);
            Assert.Equal(2, p.Rules.Count);
            p.ToggleExtensionCommand.Execute(p.Rules.Last());
            vm.AddNewSession();
            var session = vm.ActiveSession!;
            session.FramingMode = FramingMode.None;
            await session.ToggleConnectionAsync();
            Assert.True(session.IsConnected);
            await session.SendCustomPayloadAsync("A5 E4 0C", true, false, "None", "None");
            for (int i = 0; i < 100 && p.ParsedFields.Count == 0; i++)
            {
                await Task.Delay(20);
                p.DrainPendingParsedFields();
            }
            Assert.Equal("3.300 V", Assert.Single(p.ParsedFields).ValueWithUnit);
            Assert.True(vm.Services.ProtocolParser.TryParse([0xA5, 0xE4, 12], out var frame));
            for (int i = 0; i < 500; i++)
                p.OnParsedFrameReceived(frame! with { RuleName = i.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            p.DrainPendingParsedFields();
            Assert.Equal(200, p.ParsedFields.Count);
            Assert.Equal("499", p.ParsedFields[0].RuleName);
            p.OnParsedFrameReceived(frame!);
            p.ClearParsedFields();
            p.DrainPendingParsedFields();
            Assert.Empty(p.ParsedFields);
            vm.SaveAllSettings();
        }
        await using var restored = new MainWindowViewModel([Loopback]);
        var rule = restored.Protocols.Rules.Last();
        Assert.True(rule.IsEnabled);
        Assert.True(restored.Services.ProtocolParser.TryParse([0xA5, 0xE4, 12], out _));
        restored.Protocols.ToggleExtensionCommand.Execute(rule);
        Assert.False(restored.Services.ProtocolParser.TryParse([0xA5, 0xE4, 12], out _));
        Assert.False(ProtocolParserEngine.IsValidExtension(rule with { HeaderHex = "0" }));
        Assert.False(ProtocolParserEngine.IsValidExtension(rule with { Fields = [new() { ByteOffset = int.MaxValue }] }));
    }

    [Fact]
    public async Task AutoReply_RejectsBadHexAndRestoresValidRule()
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.Protocols.AddAutoReplyRule();
        var rule = vm.Protocols.AutoReplyRules.Last();
        rule.UseScript = false;
        rule.ReplyIsHex = true;
        rule.ReplyPayload = "F";
        rule.IsEnabled = true;
        Assert.True(vm.Protocols.HasInvalidReplies);
        Assert.Empty(vm.Services.AutoResponder.EvaluateRxFrame("STATUS"u8));
        rule.ReplyPayload = "41 42";
        Assert.False(vm.Protocols.HasInvalidReplies);
        Assert.Equal("AB"u8.ToArray(), Assert.Single(vm.Services.AutoResponder.EvaluateRxFrame("STATUS"u8)).Payload);
        var queued = Assert.Single(vm.Services.AutoResponder.EvaluateRxFrame("STATUS"u8, deferScriptExecution: true));
        vm.Protocols.DeleteAutoReplyRule(rule);
        Assert.Null(queued.ResolvePayload());
        Assert.Empty(vm.Services.AutoResponder.EvaluateRxFrame("STATUS"u8));
    }

    [Fact]
    public Task Sequence_StopWhileWaitingAndDisconnect_DoNotSendNextStep() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var session = vm.ActiveSession!;
        session.FramingMode = FramingMode.None;
        await session.ToggleConnectionAsync();
        var panel = vm.QuickCommandsPanel;
        panel.LoadFrom([
            new QuickCommandItem { Name = "A", Payload = "A", LineEnding = "None", WaitForKeyword = "NEVER", WaitTimeoutMs = 30000 },
            new QuickCommandItem { Name = "B", Payload = "B", LineEnding = "None" },
        ]);
        vm.SelectActivity("QuickCommands");
        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            var sequence = panel.SendAllFilteredQuickCommandsCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var stop = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Command == panel.CancelQuickCommandSequenceCommand);
            Assert.True(stop.IsEffectivelyVisible && stop.IsEffectivelyEnabled);
            var point = stop.TranslatePoint(new Point(stop.Bounds.Width / 2, stop.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await sequence.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(panel.IsSequenceRunning);
            Assert.Equal(1, session.Session.SampleStats().TotalTxBytes);
            sequence = panel.SendAllFilteredQuickCommandsCommand.ExecuteAsync(null);
            await session.ToggleConnectionAsync();
            await sequence.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(panel.IsSequenceRunning);
            Assert.Equal(2, session.Session.SampleStats().TotalTxBytes);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public Task Transfer_CompletionAndCancellationReleaseSession() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var doc = vm.ActiveSession!;
        await doc.ToggleConnectionAsync();
        var staleDisconnect = false;
        doc.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(doc.IsConnected) && !doc.IsConnected && doc.Session.IsConnected)
                staleDisconnect = true;
        };
        doc.TransferFilePath = Path.Combine(profile.DirectoryPath, "mock.bin");
        await File.WriteAllBytesAsync(doc.TransferFilePath, "TEST"u8.ToArray());
        doc.TransferProtocol = FileTransferProtocol.XModem1K;
        var first = doc.StartFileTransferAsync();
        Assert.True(doc.IsTransferring);
        doc.CancelFileTransfer();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(doc.IsTransferring);
        Assert.True(doc.TransferPercent < 100);
        doc.TransferProtocol = FileTransferProtocol.RawBinary;
        await doc.StartFileTransferAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        Assert.False(staleDisconnect);
        Assert.True(doc.TransferPercent == 100, doc.TransferStatusText);
        Assert.False(doc.IsTransferring);
        await doc.Session.SendAsync("OK"u8.ToArray());
        Assert.Equal(2, doc.Session.SampleStats().TotalTxBytes);
    });

    [Fact]
    public void ThemeDefaults_RespectOldSettingsAndExplicitEmptyRules()
    {
        using var profile = new IsolatedAppProfile();
        var store = new AppConfigStore();
        Assert.Equal("Signal Dark", store.Load().ThemePreset);
        File.WriteAllText(store.SettingsFilePath, """{"language":"en-US"}""");
        Assert.Equal("VS Code Dark+", store.Load().ThemePreset);
        File.WriteAllText(store.SettingsFilePath, """{"themePreset":"VS Code Light+","isDarkTheme":false,"protocolRules":[]}""");
        store.Save(store.Load());
        var settings = store.Load();
        Assert.False(settings.IsDarkTheme);
        Assert.Equal("VS Code Light+", settings.ThemePreset);
        Assert.Empty(settings.ProtocolRules);
    }

    private sealed class ProtocolFilePicker(string path) : IDialogService
    {
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilterOption>? filters = null) => Task.FromResult<string?>(path);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension,
            string? suggestedDirectory = null) => Task.FromResult<string?>(path);
        public void AttachWindow(Window? window) => throw new NotSupportedException();
        public Task<string?> PickFolderAsync(string title) => throw new NotSupportedException();
        public Task<string?> GetClipboardTextAsync() => throw new NotSupportedException();
        public Task SetClipboardTextAsync(string text) => throw new NotSupportedException();
        public void OpenDirectoryInShell(string directoryPath, bool createIfMissing = false) => throw new NotSupportedException();
        public void RevealFileInShell(string filePath) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ProtocolJson_RoundTripsThroughFileAndRejectsOversizeFiles()
    {
        using var profile = new IsolatedAppProfile();
        var path = Path.Combine(profile.DirectoryPath, "plugin.json");
        var panel = new ProtocolsViewModel(new ProtocolParserEngine(), new AutoResponderService(), () => { }, new ProtocolFilePicker(path));
        panel.LoadExampleCommand.Execute(null);
        panel.InstallExtensionCommand.Execute(null);
        var rule = Assert.Single(panel.Rules);
        await panel.ExportExtensionCommand.ExecuteAsync(rule);
        Assert.True(panel.Exported);
        panel.RequestRemovalCommand.Execute(rule);
        panel.RemoveExtensionCommand.Execute(null);
        Assert.Empty(panel.Rules);
        await panel.ImportExtensionCommand.ExecuteAsync(null);
        Assert.False(panel.InvalidExtension);
        panel.InstallExtensionCommand.Execute(null);
        var installed = Assert.Single(panel.Rules);
        Assert.NotEqual(rule.Id, installed.Id);
        Assert.Equal(rule.Fields, installed.Fields);
        await File.WriteAllTextAsync(path, new string('x', 65537));
        await panel.ImportExtensionCommand.ExecuteAsync(null);
        Assert.True(panel.InvalidExtension);
        Assert.Empty(panel.ExtensionJson);
        Assert.Single(panel.Rules);
    }

    [Fact]
    public void TrafficHistory_ScalesEvictsAndReturnsToIdle()
    {
        var rates = new RateHistory();
        var idle = rates.Points;
        rates.Push(128);
        rates.Push(64);
        Assert.Equal(2, rates.Points[^2].Y);
        Assert.Equal(14, rates.Points[^1].Y);
        for (int i = 0; i < 64; i++) rates.Push(0);
        Assert.Same(idle, rates.Points);
        rates.Push(512);
        rates.Clear();
        Assert.Same(idle, rates.Points);
    }
}
