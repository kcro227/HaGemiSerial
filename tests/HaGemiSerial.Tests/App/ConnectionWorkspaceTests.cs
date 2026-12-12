using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[CollectionDefinition("Isolated app profile", DisableParallelization = true)]
public sealed class IsolatedAppProfileCollection;

[Collection("Isolated app profile")]
public sealed class ConnectionWorkspaceTests
{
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
