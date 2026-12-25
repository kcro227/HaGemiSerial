using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.App.Views.Sidebar;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Protocols.Automation;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class StartupAndIdleOptimizationTests
{
    private static readonly SerialPortInfo Loopback = new() { PortName = "MOCK-LB", IsMock = true };

    [Fact]
    public Task SidebarViews_AreLazilyInstantiatedOnFirstVisit() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.PrepareApplicationResources();
        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();

            // Startup only instantiates the active ConnectionsView, not the 9 hidden sidebar views.
            var initialConnections = Assert.Single(window.GetVisualDescendants().OfType<ConnectionsView>());
            Assert.Empty(window.GetVisualDescendants().OfType<SettingsView>());
            Assert.Empty(window.GetVisualDescendants().OfType<WaveformView>());
            Assert.Empty(window.GetVisualDescendants().OfType<FilesView>());
            Assert.Empty(window.GetVisualDescendants().OfType<HighlightsView>());
            Assert.Empty(window.GetVisualDescendants().OfType<QuickCommandsView>());
            Assert.Empty(window.GetVisualDescendants().OfType<ProtocolsView>());
            Assert.Null(window.FindSettingsView());

            // Switching to Settings lazily creates SettingsView and preserves ConnectionsView hidden.
            vm.SelectActivity(nameof(SidebarActivity.Settings));
            window.UpdateLayout();
            var settingsView = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
            Assert.Same(settingsView, window.FindSettingsView());
            Assert.True(settingsView.IsVisible);
            Assert.False(initialConnections.IsVisible);

            // Switching back reuses the cached ConnectionsView without recreating it.
            vm.SelectActivity(nameof(SidebarActivity.Connections));
            window.UpdateLayout();
            Assert.Same(initialConnections, Assert.Single(window.GetVisualDescendants().OfType<ConnectionsView>()));
            Assert.True(initialConnections.IsVisible);
            Assert.False(settingsView.IsVisible);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public Task IdleWorkspace_StopsUiRefreshTimer_AndMinimizedWindowPausesRendering() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);

        // Fresh idle workspace with 0 open connections and 0 waveforms does not tick in background.
        Assert.False(vm.IsUiRefreshTimerRunning);

        vm.AddNewSession();
        var session = vm.ActiveSession!;
        session.SelectedPort = Loopback;
        Assert.False(vm.IsUiRefreshTimerRunning);

        await session.ToggleConnectionAsync();
        Assert.True(session.IsConnected);
        Assert.True(vm.IsUiRefreshTimerRunning);

        vm.SetWindowMinimized(true);
        Assert.False(vm.IsUiRefreshTimerRunning);
        Assert.False(vm.IsRenderLoopRunning);
        Assert.True(session.IsUiRenderingPaused);

        vm.SetWindowMinimized(false);
        Assert.True(vm.IsUiRefreshTimerRunning);
        Assert.False(session.IsUiRenderingPaused);

        await session.ToggleConnectionAsync();
        Assert.False(session.IsConnected);
        Assert.False(vm.IsUiRefreshTimerRunning);
    });

    [Fact]
    public void WaveformStatsTick_SkipsStringRebuildsWhenPlotVersionUnchanged()
    {
        using var waveform = new WaveformDocumentViewModel(
            1,
            new PlotExtractorConfig(),
            () => { },
            _ => { },
            _ => "Follow");

        waveform.PlotData.FeedNamedValue("CH1", 3.3);
        waveform.RefreshStatsTick();
        Assert.Single(waveform.Channels);

        var propertyChanges = 0;
        waveform.Channels[0].PropertyChanged += (_, _) => propertyChanges++;

        waveform.RefreshStatsTick();
        waveform.RefreshStatsTick();
        Assert.Equal(0, propertyChanges);

        waveform.PlotData.FeedNamedValue("CH1", 4.5);
        waveform.RefreshStatsTick();
        Assert.True(propertyChanges > 0);
    }

    [Fact]
    public void AutoResponder_IsolatedJint_SupportsBothPlainAndScriptRules()
    {
        var svc = new AutoResponderService();
        svc.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "Plain",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "PING",
                UseScript = false,
                ReplyPayload = "PONG",
            },
        ]);

        var plainActions = svc.EvaluateRxFrame("PING"u8);
        Assert.Single(plainActions);
        Assert.Equal("PONG", Encoding.UTF8.GetString(plainActions[0].Payload));

        svc.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "Script",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "HELLO",
                UseScript = true,
                ScriptCode = "return 'ACK:' + text;",
            },
        ]);

        var scriptActions = svc.EvaluateRxFrame("HELLO"u8);
        Assert.Single(scriptActions);
        Assert.Equal("ACK:HELLO", Encoding.UTF8.GetString(scriptActions[0].Payload));
    }
}
