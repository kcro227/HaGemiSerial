using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class FloatingTabBarTests
{
    [Fact]
    public void UseFloatingTabs_DefaultsToTrue_AndRoundTripsLegacyAndExplicitJson()
    {
        Assert.True(new AppSettings().UseFloatingTabs);
        Assert.True(AppConfigStore.ImportSettingsJson("{}").UseFloatingTabs);

        var classicJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with { UseFloatingTabs = false });
        Assert.False(AppConfigStore.ImportSettingsJson(classicJson).UseFloatingTabs);

        var floatingJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with { UseFloatingTabs = true });
        Assert.True(AppConfigStore.ImportSettingsJson(floatingJson).UseFloatingTabs);
    }

    [Fact]
    public async Task FloatingTabBar_ReclaimsVerticalSpace_AvoidsCollisions_AndSupportsHoverExpandAndDragSplit()
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        Assert.True(vm.UseFloatingTabs);
        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

        // Populate a line in s2 so text-selection ghosting can be verified
        s2.RingBuffer.Append(Encoding.UTF8.GetBytes("2026-12-25 sample log line across top row\n"), FrameDirection.Rx, 1);

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                window.UpdateLayout();

                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var groupView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));
                var terminal = groupView.FindControl<VirtualTerminalControl>("TerminalControl")!;
                var tabBar = groupView.PaneTabBar;
                var actionsPanel = groupView.FindControl<StackPanel>("PaneActionsPanel")!;

                // 1. Default floating mode: Row 1 overlay in top-right, compact resting pill hides pane actions
                Assert.True(vm.PrimaryGroup.IsFloatingTabBar);
                Assert.True(tabBar.IsVisible);
                Assert.Equal(1, Grid.GetRow(tabBar));
                Assert.Equal(HorizontalAlignment.Right, tabBar.HorizontalAlignment);
                Assert.True(tabBar.Bounds.Width < groupView.Bounds.Width * 0.6);
                Assert.False(actionsPanel.IsVisible);
                var floatingTerminalHeight = terminal.Bounds.Height;

                // Compare with classic mode: classic bar moves to Row 0 and reduces terminal height by ~35px
                vm.UseFloatingTabs = false;
                window.UpdateLayout();
                Assert.False(vm.PrimaryGroup.IsFloatingTabBar);
                Assert.Equal(0, Grid.GetRow(tabBar));
                Assert.Equal(HorizontalAlignment.Stretch, tabBar.HorizontalAlignment);
                Assert.True(actionsPanel.IsVisible);
                var classicTerminalHeight = terminal.Bounds.Height;
                Assert.True(floatingTerminalHeight >= classicTerminalHeight + 30.0,
                    $"Expected floating terminal ({floatingTerminalHeight}) to reclaim >= 30px over classic ({classicTerminalHeight})");

                // Switch back to floating mode
                vm.UseFloatingTabs = true;
                window.UpdateLayout();
                Assert.Equal(1, Grid.GetRow(tabBar));
                Assert.Equal(8.0, tabBar.Margin.Top);
                Assert.Equal(18.0, tabBar.Margin.Right);

                // 2. Collision avoidance: FindBar shifts floating pill down below SearchBox
                s2.OpenFindBarCommand.Execute(null);
                window.UpdateLayout();
                var searchBox = groupView.FindControl<TextBox>("SearchBox")!;
                var searchBottom = searchBox.TranslatePoint(new Point(0, searchBox.Bounds.Height), groupView)!.Value.Y;
                var tabBarTopWithFind = tabBar.TranslatePoint(new Point(0, 0), groupView)!.Value.Y;
                Assert.True(tabBarTopWithFind >= searchBottom,
                    $"Floating pill top ({tabBarTopWithFind}) should stay below FindBar bottom ({searchBottom})");

                // Both FindBar + SplitChannels shifts further down
                s2.ToggleSplitChannelsCommand.Execute(null);
                window.UpdateLayout();
                Assert.True(tabBar.Margin.Top >= 70.0);

                // Close FindBar -> clears #1 Channel header bar
                s2.CloseFindBarCommand.Execute(null);
                window.UpdateLayout();
                Assert.True(tabBar.Margin.Top >= 34.0);

                // Disable split channels -> returns to compact 8px top offset
                s2.DisableSplitChannelsCommand.Execute(null);
                window.UpdateLayout();
                Assert.Equal(8.0, tabBar.Margin.Top);

                // 3. Hover over floating pill reveals pane action buttons to the LEFT without shifting existing tab positions
                var closeBtnBeforeHover = tabBar.GetVisualDescendants().OfType<Button>().Last(b => b.Name == "TabCloseBtn");
                var closeXBeforeHover = closeBtnBeforeHover.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var pillCenter = tabBar.TranslatePoint(new Point(tabBar.Bounds.Width * 0.5, tabBar.Bounds.Height * 0.5), window)!.Value;
                window.MouseMove(pillCenter);
                window.UpdateLayout();
                Assert.True(actionsPanel.IsVisible);
                var closeXAfterHover = closeBtnBeforeHover.TranslatePoint(new Point(0, 0), window)!.Value.X;
                Assert.Equal(closeXBeforeHover, closeXAfterHover, precision: 1);

                // Move mouse away -> actions collapse again
                window.MouseMove(new Point(40, 40));
                window.UpdateLayout();
                Assert.False(actionsPanel.IsVisible);

                // 4. Selection ghosting: pressing left button on terminal row makes floating pill click-through
                terminal.RefreshFromBuffer(force: true);
                window.UpdateLayout();
                var rowPoint = terminal.TranslatePoint(new Point(24, 10), window)!.Value;
                window.MouseDown(rowPoint, MouseButton.Left);
                window.UpdateLayout();
                Assert.Contains("selecting-ghost", tabBar.Classes);
                Assert.False(tabBar.IsHitTestVisible);

                window.MouseUp(rowPoint + new Vector(60, 0), MouseButton.Left);
                window.UpdateLayout();
                Assert.DoesNotContain("selecting-ghost", tabBar.Classes);
                Assert.True(tabBar.IsHitTestVisible);

                // 5. Drag tab out of floating pill to split right, then verify unfocused pane still allows dragging back
                var tab2 = tabBar.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("feiyu-tab") && ReferenceEquals(b.DataContext, s2));
                var dragStart = tab2.TranslatePoint(new Point(tab2.Bounds.Width * 0.35, tab2.Bounds.Height * 0.5), window)!.Value;
                var dropRight = splitHost.TranslatePoint(new Point(splitHost.Bounds.Width * 0.88, splitHost.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(dragStart, MouseButton.Left);
                window.MouseMove(new Point(dragStart.X - 40, dropRight.Y));
                window.MouseMove(dropRight);
                window.MouseUp(dropRight, MouseButton.Left);
                window.UpdateLayout();

                Assert.True(vm.IsSplitActive);
                Assert.Equal(2, vm.PaneCount);
                Assert.True(vm.SecondaryGroup.IsFloatingTabBar);
                Assert.Same(s2, vm.ActiveSession);

                // 6. Waveform tab collision avoidance: floating pill clears 34px WaveformHeaderBar
                vm.OpenWaveformInCurrentPane();
                window.UpdateLayout();
                var secondaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.SecondaryGroup));
                var wfHeader = secondaryView.FindControl<Border>("WaveformHeaderBar")!;
                var wfHeaderBottom = wfHeader.TranslatePoint(new Point(0, wfHeader.Bounds.Height), secondaryView)!.Value.Y;
                var wfTabBarTop = secondaryView.PaneTabBar.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
                Assert.True(wfTabBarTop >= wfHeaderBottom,
                    $"Waveform floating pill top ({wfTabBarTop}) should stay below WaveformHeaderBar bottom ({wfHeaderBottom})");

                // 7. Middle-click on floating waveform tab closes it cleanly
                var wfTab = secondaryView.PaneTabBar.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("feiyu-tab") && b.DataContext is WaveformDocumentViewModel);
                var wfTabCenter = wfTab.TranslatePoint(new Point(wfTab.Bounds.Width * 0.35, wfTab.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(wfTabCenter, MouseButton.Middle);
                window.MouseUp(wfTabCenter, MouseButton.Middle);
                window.UpdateLayout();
                Assert.Empty(vm.Waveforms);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FloatingTabBar_ManyTabs_RespectsMaxWidthAndScrollsWithMouseWheel()
    {
        using var profile = new IsolatedAppProfile();
        var ports = Enumerable.Range(1, 8)
            .Select(i => new SerialPortInfo { PortName = $"MOCK-{i}", IsMock = true })
            .ToList();
        await using var vm = new MainWindowViewModel(ports);

        foreach (var port in ports)
        {
            vm.AddNewSession();
            vm.ActiveSession!.SelectedPort = port;
            await vm.ActiveSession.ToggleConnectionAsync();
        }

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 960, Height = 640, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                window.UpdateLayout();

                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var groupView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));
                var tabBar = groupView.PaneTabBar;
                var scrollViewer = groupView.FindControl<ScrollViewer>("TabStripScrollViewer")!;

                Assert.True(tabBar.Bounds.Width <= groupView.Bounds.Width - 20.0);
                Assert.True(scrollViewer.Extent.Width > scrollViewer.Viewport.Width);

                scrollViewer.Offset = new Vector(0, 0);
                var wheelPos = scrollViewer.TranslatePoint(new Point(scrollViewer.Bounds.Width * 0.5, scrollViewer.Bounds.Height * 0.5), window)!.Value;
                window.MouseWheel(wheelPos, new Vector(0, -1));
                window.UpdateLayout();

                Assert.True(scrollViewer.Offset.X > 0);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }
}
