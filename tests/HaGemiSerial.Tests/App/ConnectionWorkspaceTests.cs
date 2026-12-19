using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[CollectionDefinition("Isolated app profile", DisableParallelization = true)]
public sealed class IsolatedAppProfileCollection;

[Collection("Isolated app profile")]
public sealed class ConnectionWorkspaceTests
{
    [Theory]
    [InlineData(SplitDropDirection.Right)]
    [InlineData(SplitDropDirection.Bottom)]
    public async Task DragToOtherTabBar_MergesWithoutRecreatingDocument(SplitDropDirection direction)
    {
        using var profile = new IsolatedAppProfile();
        await using var workspace = new MainWindowViewModel([new SerialPortInfo { PortName = "MOCK-LB", IsMock = true }]);
        workspace.AddNewSession();
        workspace.SplitPaneByDirection(workspace.PrimaryGroup, null, direction);
        var source = workspace.SecondaryGroup;
        var moved = Assert.Single(source.Tabs);
        var target = workspace.PrimaryGroup;
        HeadlessTest.Run(() =>
        {
            var host = new WorkspaceSplitHost();
            var window = new Window { Width = 960, Height = 600, Content = host, DataContext = workspace };
            try
            {
                window.Show();
                window.UpdateLayout();
                var sourceView = Assert.IsType<EditorGroupView>(host.FindViewForGroup(source));
                var targetView = Assert.IsType<EditorGroupView>(host.FindViewForGroup(target));
                var tab = sourceView.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("feiyu-tab"));
                var start = tab.TranslatePoint(new Point(12, 10), window)!.Value;
                var end = targetView.PaneTabBar.TranslatePoint(new Point(12, 10), window)!.Value;
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Vector(0, 60));
                window.MouseMove(end);
                window.MouseUp(end, MouseButton.Left);
                Assert.Same(target, Assert.Single(workspace.EditorGroups));
                Assert.Same(moved, target.ActiveTab);
                Assert.True(target.IsFocusedGroup);
                Assert.False(target.ShowFocusedPaneAccent);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task MissingDevice_DoesNotOpenReplacementAndKeepsItsPaneAcrossRestarts()
    {
        using var profile = new IsolatedAppProfile();
        var saved = new SerialPortInfo { PortName = "MOCK-LB", Vid = "01", Pid = "02", SerialNumber = "A", IsMock = true };
        await using (var original = new MainWindowViewModel([saved]))
        {
            original.AddNewSession();
            original.SidebarSession.AutoOpenOnStartup = true;
            original.SelectedPortFontSize = 23;
        }
        await using (var missing = new MainWindowViewModel([saved with { SerialNumber = "B" }]))
        {
            Assert.Empty(missing.Sessions);
            Assert.Null(missing.ActiveSession);
            Assert.False(missing.SidebarSession.AutoOpenOnStartup);
            Assert.False(await missing.TryAutoOpenStartupPortAsync());
            Assert.Empty(missing.OpenedSessions);
        }
        await using var replugged = new MainWindowViewModel([saved]);
        Assert.Equal(saved, Assert.Single(replugged.Sessions).SelectedPort);
        Assert.Equal(23, replugged.SelectedPortFontSize);
        Assert.True(await replugged.TryAutoOpenStartupPortAsync());
    }

    [Fact]
    public async Task MainWindow_OpenMockPort_DoesNotFreeze()
    {
        using var profile = new IsolatedAppProfile();
        var mock = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true };
        await using var workspace = new MainWindowViewModel([mock]);
        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { DataContext = workspace };
            workspace.AttachHostWindow(window);
            try
            {
                window.Show();
                window.UpdateLayout();
                workspace.SidebarToggleConnectionCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                window.UpdateLayout();
                Assert.True(workspace.ActiveSession?.IsConnected);
            }
            finally
            {
                workspace.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task ImportWhileConnected_PreservesLiveSessionAndUsesImportedSettingsAfterRestart()
    {
        using var profile = new IsolatedAppProfile();
        var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var export = Path.Combine(profile.DirectoryPath, "export.json");
        await using (var original = new MainWindowViewModel([port]))
        {
            original.AddNewSession();
            original.SidebarSession.SelectedBaudPreset = "9600";
            original.SelectedPortFontSize = 20;
            await original.ExportAllSettingsToFileAsync(export);
            original.SidebarSession.SelectedBaudPreset = "57600";
            original.SelectedPortFontSize = 14;
            await original.SidebarSession.ToggleConnectionAsync();
            await original.ImportAllSettingsFromFileAsync(export);
            Assert.True(original.SidebarSession.IsConnected);
            Assert.Equal(57600, original.SidebarSession.BaudRate);
            Assert.Equal(14, original.SelectedPortFontSize);
        }
        await using var restored = new MainWindowViewModel([port]);
        Assert.Equal(9600, Assert.Single(restored.Sessions).BaudRate);
        Assert.Equal(20, restored.SelectedPortFontSize);
        Assert.Empty(restored.OpenedSessions);
    }

    [Fact]
    public async Task FailedSave_DoesNotReportSuccess()
    {
        using var profile = new IsolatedAppProfile();
        await using var workspace = new MainWindowViewModel(Array.Empty<SerialPortInfo>());
        Directory.CreateDirectory(workspace.SettingsFilePath);
        workspace.SaveAllSettings();
        Assert.Contains("保存失败", workspace.Appearance.SettingsStatusMessage);
    }

    [Fact]
    public async Task Restart_RestoresPerDeviceSettingsNestedSplitsAndExplicitAutoOpen()
    {
        using var profile = new IsolatedAppProfile();
        var first = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var second = new SerialPortInfo { PortName = "MOCK-2M", IsMock = true };
        await using (var original = new MainWindowViewModel([first, second]))
        {
            original.AddNewSession();
            var left = original.ActiveSession!;
            left.SelectedPort = first;
            left.SelectedBaudPreset = "9600";
            left.AutoOpenOnStartup = true;
            left.FramingMode = FramingMode.FixedLength;
            left.FramingFixedLength = 42;
            original.SelectedPortFontSize = 17;
            original.SplitFocusedPaneRight();
            var right = original.ActiveSession!;
            right.SelectedPort = second;
            right.CustomBaudText = "234567";
            right.IsHexDisplay = true;
            original.SelectedPortFontSize = 21;
            original.AddWaveformSplitDown(left.Id);
            var root = Assert.IsType<WorkspaceSplitGroupNode>(original.RootSplitNode);
            root.Weights[0] = 0.37;
            root.Weights[1] = 0.63;
            original.ActivateSession(right);
        }

        await using var restored = new MainWindowViewModel([second, first]);
        Assert.Equal(3, restored.EditorGroups.Count);
        var split = Assert.IsType<WorkspaceSplitGroupNode>(restored.RootSplitNode);
        Assert.False(split.IsVertical);
        Assert.Equal(0.37, split.Weights[0], 5);
        Assert.True(Assert.IsType<WorkspaceSplitGroupNode>(split.Children[1]).IsVertical);
        var restoredLeft = restored.PrimaryGroup.ActiveSessionTab!;
        Assert.Equal(9600, restoredLeft.BaudRate);
        Assert.Equal(17, restoredLeft.TerminalFontSizeOverride);
        Assert.Equal(FramingMode.FixedLength, restoredLeft.FramingMode);
        Assert.Equal(42, restoredLeft.FramingFixedLength);
        Assert.Equal(restoredLeft.Id, Assert.Single(restored.Waveforms).SourceSessionId);
        Assert.Equal(second, restored.ActiveSession!.SelectedPort);
        Assert.Equal(234567, restored.ActiveSession.BaudRate);
        Assert.True(restored.ActiveSession.IsHexDisplay);
        Assert.Equal(21, restored.SelectedPortFontSize);
        Assert.Empty(restored.OpenedSessions);
        Assert.True(await restored.TryAutoOpenStartupPortAsync());
        Assert.Same(restoredLeft, Assert.Single(restored.OpenedSessions));
        Assert.False(restored.ActiveSession.IsConnected);
        restored.UseDefaultPortFontCommand.Execute(null);
        Assert.Equal(restored.TerminalFontSize, restored.SelectedPortFontSize);
        Assert.Equal(17, restoredLeft.TerminalFontSizeOverride);
    }

    [Fact]
    public async Task DisabledWorkspace_RemembersProfilesAfterClosingTabsAndChangingPortNames()
    {
        using var profile = new IsolatedAppProfile();
        var first = new SerialPortInfo { PortName = "MOCK-A", IsMock = true, Vid = "01", Pid = "02", SerialNumber = "sensor" };
        var second = new SerialPortInfo { PortName = "MOCK-B", IsMock = true };
        await using (var original = new MainWindowViewModel([first, second]))
        {
            original.RestoreWorkspace = false;
            original.AddNewSession();
            original.SidebarSession.SelectedPort = first;
            original.SidebarSession.SelectedBaudPreset = "57600";
            original.SelectedPortFontSize = 19;
            original.SidebarSession.SelectedPort = second;
            original.SidebarSession.SelectedBaudPreset = "19200";
            original.SelectedPortFontSize = 12;
            original.ActiveSession!.CloseSession();
        }
        var renamed = first with { PortName = "MOCK-C" };
        await using var restored = new MainWindowViewModel([second, renamed]);
        Assert.Empty(restored.Sessions);
        restored.SidebarSelectedPort = renamed;
        Assert.Equal(57600, restored.SidebarSession.BaudRate);
        Assert.Equal("57600", restored.SidebarSession.SelectedBaudPreset);
        Assert.Equal(19, restored.SelectedPortFontSize);
        restored.SidebarSelectedPort = second;
        Assert.Equal(19200, restored.SidebarSession.BaudRate);
        Assert.Equal(12, restored.SelectedPortFontSize);
    }

    [Fact]
    public async Task EmptyWorkspace_DraftsAndSidebarOpen_PreserveTheSessionLifecycle()
    {
        const string profileVariable = "HAGEMISERIAL_DATA_DIR";
        var savedProfile = Environment.GetEnvironmentVariable(profileVariable);
        var profile = Directory.CreateTempSubdirectory("hagemi-connection-tests-");
        Environment.SetEnvironmentVariable(profileVariable, profile.FullName);
        try
        {
            await using (var workspace = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]))
            {
                Assert.Equal(Path.Combine(profile.FullName, "settings.json"), workspace.SettingsFilePath);
                Assert.Null(workspace.ActiveSession);
                Assert.Empty(workspace.PrimaryGroup.Tabs);
                Assert.False(workspace.HasOpenedSessions);
                var setup = workspace.SidebarSession;
                setup.SelectedPort = null;
                Assert.False(setup.ToggleConnectionCommand.CanExecute(null));
                Assert.Equal("—", setup.DurationText);
                Assert.Equal("0 B", setup.StatusRxBytesText);
                Assert.Equal("8", setup.DraftDataBits);
                Assert.Equal("1", setup.DraftStopBits);
                setup.DraftDataBits = "7";
                setup.DraftStopBits = "2";
                Assert.Equal(7, setup.DataBits);
                Assert.Equal(SerialStopBits.Two, setup.StopBits);
                setup.DraftDataBits = "8";
                setup.DraftStopBits = "1";

                setup.SelectedBaudPreset = "9600";
                workspace.AddNewSession();
                var first = Assert.Single(workspace.Sessions);
                Assert.Same(setup, first);
                Assert.Same(first, workspace.SidebarSession);
                Assert.True(first.IsDraft);
                workspace.AddNewSession();
                var second = workspace.ActiveSession!;
                Assert.NotSame(first, second);
                Assert.Equal(9600, second.BaudRate);
                second.SelectedBaudPreset = "19200";
                Assert.Equal(9600, first.BaudRate);
                second.CloseSession();
                Assert.Same(first, workspace.ActiveSession);

                first.SelectedPort = new SerialPortInfo { PortName = "HaGemiSerial-Test-Missing-" + Guid.NewGuid().ToString("N") };
                await first.ToggleConnectionAsync();
                Assert.True(first.IsDraft);
                Assert.False(first.HasTerminal);
                Assert.NotEmpty(first.ConnectionErrorText);
                Assert.False(workspace.HasOpenedSessions);

                var loopback = Assert.Single(workspace.AvailablePorts, port => port.PortName == "MOCK-LB");
                first.SelectedPort = loopback;
                await first.ToggleConnectionAsync();
                Assert.True(first.HasTerminal);
                Assert.True(first.IsConnected, first.ConnectionErrorText);
                Assert.Empty(first.ConnectionErrorText);
                Assert.Same(first, Assert.Single(workspace.OpenedSessions));
                Assert.Same(first, Assert.Single(workspace.PrimaryGroup.Tabs));
                await first.ToggleConnectionAsync();
                Assert.False(first.IsConnected);
                Assert.True(first.HasTerminal);
                first.CloseSession();
                Assert.Empty(workspace.Sessions);
                Assert.Null(workspace.ActiveSession);
                Assert.False(workspace.HasOpenedSessions);

                var sidebar = workspace.SidebarSession;
                sidebar.SelectedPort = loopback;
                await sidebar.ToggleConnectionAsync();
                Assert.Same(sidebar, workspace.ActiveSession);
                Assert.Same(sidebar, Assert.Single(workspace.PrimaryGroup.Tabs));
                Assert.Same(sidebar, Assert.Single(workspace.OpenedSessions));
            }
            var saved = new AppConfigStore();
            Assert.True(File.Exists(saved.SettingsFilePath));
            Assert.Equal("MOCK-LB", saved.Load().DefaultPortSettings.PortName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(profileVariable, savedProfile);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DefaultWorkspace_DoesNotExposeBuiltInMockPorts()
    {
        const string profileVariable = "HAGEMISERIAL_DATA_DIR";
        var savedProfile = Environment.GetEnvironmentVariable(profileVariable);
        var profile = Directory.CreateTempSubdirectory("hagemi-nomock-tests-");
        Environment.SetEnvironmentVariable(profileVariable, profile.FullName);
        try
        {
            await using var workspace = new MainWindowViewModel();
            Assert.DoesNotContain(workspace.AvailablePorts, p => p.IsMock);
        }
        finally
        {
            Environment.SetEnvironmentVariable(profileVariable, savedProfile);
            profile.Delete(recursive: true);
        }
    }
}
