using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class FocusModeTitleBarTabsTests
{
    [Fact]
    public async Task FocusMode_MovesSerialTabsToTitleBar_HidesPaneTabBar_AndExpandsReceiveArea()
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

        Assert.Equal(2, vm.PrimaryGroup.Tabs.Count);
        Assert.Same(s2, vm.ActiveSession);

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                window.UpdateLayout();

                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var tabStripHost = window.FindControl<Border>("TitleBarTabStripHost")!;
                var addTabBtn = window.FindControl<Button>("TitleBarAddTabBtn")!;
                var groupView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));
                var terminal = groupView.FindControl<VirtualTerminalControl>("TerminalControl")!;

                // Normal mode: tabs stay inside the pane, title bar keeps full brand text
                Assert.True(vm.PrimaryGroup.ShowTabBar);
                Assert.True(groupView.PaneTabBar.IsVisible);
                Assert.True(groupView.PaneTabBar.Bounds.Height > 20);
                Assert.False(vm.ShowTitleBarTabs);
                Assert.True(vm.ShowTitleBarBrandText);
                Assert.True(vm.ShowTitleBarTxToggle);
                Assert.False(tabStripHost.IsVisible);
                var normalTerminalHeight = terminal.Bounds.Height;
                Assert.True(normalTerminalHeight > 100);

                // Enter Focus Mode: pane tab bar hides and tabs dock into the title bar
                vm.ToggleFocusModeCommand.Execute(null);
                window.UpdateLayout();

                Assert.True(vm.IsFocusMode);
                Assert.False(vm.PrimaryGroup.ShowTabBar);
                Assert.False(groupView.PaneTabBar.IsVisible);
                Assert.True(vm.ShowTitleBarTabs);
                Assert.False(vm.ShowTitleBarBrandText);
                Assert.False(vm.ShowFocusStatusChip);
                Assert.False(vm.ShowTitleBarTxToggle);
                Assert.True(tabStripHost.IsVisible);
                Assert.True(terminal.Bounds.Height > normalTerminalHeight + 30);

                var titleBarTabs = tabStripHost.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => b.Classes.Contains("titlebar-tab"))
                    .ToList();
                Assert.Equal(2, titleBarTabs.Count);

                // Click first tab in title bar -> switches active session without changing WindowState
                var tab1 = titleBarTabs.Single(b => ReferenceEquals(b.DataContext, s1));
                var tab1Center = tab1.TranslatePoint(new Point(tab1.Bounds.Width * 0.35, tab1.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(tab1Center, MouseButton.Left);
                window.MouseUp(tab1Center, MouseButton.Left);
                window.UpdateLayout();
                Assert.Same(s1, vm.ActiveSession);
                Assert.Equal(WindowState.Normal, window.WindowState);

                // Rapid double click on second tab -> selects s2 and NEVER maximizes the window
                var tab2 = titleBarTabs.Single(b => ReferenceEquals(b.DataContext, s2));
                var tab2Center = tab2.TranslatePoint(new Point(tab2.Bounds.Width * 0.35, tab2.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(tab2Center, MouseButton.Left);
                window.MouseUp(tab2Center, MouseButton.Left);
                window.MouseDown(tab2Center, MouseButton.Left);
                window.MouseUp(tab2Center, MouseButton.Left);
                window.UpdateLayout();
                Assert.Same(s2, vm.ActiveSession);
                Assert.Equal(WindowState.Normal, window.WindowState);

                // Add a new tab via title bar '+' while staying in Focus Mode (pane tab bar stays hidden)
                var addCenter = addTabBtn.TranslatePoint(new Point(addTabBtn.Bounds.Width * 0.5, addTabBtn.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(addCenter, MouseButton.Left);
                window.MouseUp(addCenter, MouseButton.Left);
                window.UpdateLayout();
                Assert.Equal(3, vm.PrimaryGroup.Tabs.Count);
                Assert.False(vm.PrimaryGroup.ShowTabBar);
                Assert.False(groupView.PaneTabBar.IsVisible);

                var draft = vm.ActiveSession!;
                Assert.True(draft.IsDraft);

                // Close the newly created draft tab via its title-bar close button
                var draftTab = tabStripHost.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("titlebar-tab") && ReferenceEquals(b.DataContext, draft));
                var closeBtn = draftTab.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TabCloseBtn");
                var closeCenter = closeBtn.TranslatePoint(new Point(closeBtn.Bounds.Width * 0.5, closeBtn.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(closeCenter, MouseButton.Left);
                window.MouseUp(closeCenter, MouseButton.Left);
                window.UpdateLayout();
                Assert.Equal(2, vm.PrimaryGroup.Tabs.Count);
                Assert.DoesNotContain(draft, vm.PrimaryGroup.Tabs);

                // Middle-click s2 tab -> closes s2 cleanly
                tab2 = tabStripHost.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("titlebar-tab") && ReferenceEquals(b.DataContext, s2));
                tab2Center = tab2.TranslatePoint(new Point(tab2.Bounds.Width * 0.35, tab2.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(tab2Center, MouseButton.Middle);
                window.MouseUp(tab2Center, MouseButton.Middle);
                window.UpdateLayout();
                Assert.Single(vm.PrimaryGroup.Tabs);
                Assert.Same(s1, vm.ActiveSession);

                // Double-clicking empty space to the right of '+' in Focus Mode still maximizes/restores the window
                var emptySpacePoint = new Point(
                    tabStripHost.TranslatePoint(new Point(tabStripHost.Bounds.Width - 10, tabStripHost.Bounds.Height * 0.5), window)!.Value.X,
                    tabStripHost.TranslatePoint(new Point(tabStripHost.Bounds.Width - 10, tabStripHost.Bounds.Height * 0.5), window)!.Value.Y);
                window.MouseDown(emptySpacePoint, MouseButton.Left);
                window.MouseUp(emptySpacePoint, MouseButton.Left);
                window.MouseDown(emptySpacePoint, MouseButton.Left);
                window.MouseUp(emptySpacePoint, MouseButton.Left);
                window.UpdateLayout();
                Assert.Equal(WindowState.Maximized, window.WindowState);
                window.WindowState = WindowState.Normal;
                window.UpdateLayout();

                // Exit Focus Mode -> title bar tabs hide, brand title returns
                vm.ToggleFocusModeCommand.Execute(null);
                window.UpdateLayout();
                Assert.False(vm.IsFocusMode);
                Assert.False(vm.ShowTitleBarTabs);
                Assert.True(vm.ShowTitleBarBrandText);
                Assert.False(tabStripHost.IsVisible);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FocusMode_MultiPaneSplit_ShowsGroupedTabs_SwitchesFocus_AndSupportsDragToSplit()
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

        HeadlessTest.Run(() =>
        {
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                vm.ToggleFocusModeCommand.Execute(null);
                window.UpdateLayout();

                var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
                var tabStripHost = window.FindControl<Border>("TitleBarTabStripHost")!;

                // Drag s2 from the title bar down to the right edge of the workspace to split in Focus Mode
                var tab2 = tabStripHost.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("titlebar-tab") && ReferenceEquals(b.DataContext, s2));
                var start = tab2.TranslatePoint(new Point(tab2.Bounds.Width * 0.35, tab2.Bounds.Height * 0.5), window)!.Value;
                var dropRight = splitHost.TranslatePoint(new Point(splitHost.Bounds.Width * 0.88, splitHost.Bounds.Height * 0.5), window)!.Value;

                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(new Point(start.X, dropRight.Y));
                window.MouseMove(dropRight);
                window.MouseUp(dropRight, MouseButton.Left);
                window.UpdateLayout();

                Assert.True(vm.IsSplitActive);
                Assert.Equal(2, vm.PaneCount);
                Assert.False(vm.ShowSplitFocusChip);
                Assert.False(vm.PrimaryGroup.ShowTabBar);
                Assert.False(vm.SecondaryGroup.ShowTabBar);
                Assert.False(vm.PrimaryGroup.ShowTitleBarGroupSeparator);
                Assert.True(vm.SecondaryGroup.ShowTitleBarGroupSeparator);

                var primaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));
                var secondaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.SecondaryGroup));
                Assert.False(primaryView.PaneTabBar.IsVisible);
                Assert.False(secondaryView.PaneTabBar.IsVisible);
                Assert.True(vm.SecondaryGroup.IsFocusedGroup);
                Assert.Same(s2, vm.ActiveSession);

                // Click s1 in the title bar -> focuses PrimaryGroup and activates s1
                var tab1 = tabStripHost.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("titlebar-tab") && ReferenceEquals(b.DataContext, s1));
                var tab1Center = tab1.TranslatePoint(new Point(tab1.Bounds.Width * 0.35, tab1.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(tab1Center, MouseButton.Left);
                window.MouseUp(tab1Center, MouseButton.Left);
                window.UpdateLayout();

                Assert.True(vm.PrimaryGroup.IsFocusedGroup);
                Assert.False(vm.SecondaryGroup.IsFocusedGroup);
                Assert.Same(s1, vm.ActiveSession);

                // Exiting Focus Mode restores pane tab bars and the split focus chip
                vm.ToggleFocusModeCommand.Execute(null);
                window.UpdateLayout();
                Assert.True(vm.ShowSplitFocusChip);
                Assert.True(vm.PrimaryGroup.ShowTabBar);
                Assert.True(vm.SecondaryGroup.ShowTabBar);
                Assert.True(primaryView.PaneTabBar.IsVisible);
                Assert.True(secondaryView.PaneTabBar.IsVisible);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FocusMode_EmptyFallback_AndPersistedStartupState_StayConsistent()
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", IsMock = true };

        await using (var vm = new MainWindowViewModel([port1, port2]))
        {
            // Empty workspace in Focus Mode falls back to status chip + brand text
            vm.ToggleFocusModeCommand.Execute(null);
            Assert.True(vm.IsFocusMode);
            Assert.False(vm.HasWorkspaceTabs);
            Assert.False(vm.ShowTitleBarTabs);
            Assert.True(vm.ShowFocusStatusChip);
            Assert.True(vm.ShowTitleBarBrandText);

            // Adding a tab switches immediately to title-bar tabs
            vm.AddNewSession();
            Assert.True(vm.HasWorkspaceTabs);
            Assert.True(vm.ShowTitleBarTabs);
            Assert.False(vm.ShowFocusStatusChip);
            Assert.False(vm.ShowTitleBarBrandText);
            Assert.False(vm.PrimaryGroup.ShowTabBar);

            // Closing the last tab restores the empty Focus Mode fallback
            vm.CloseWorkspaceTab(vm.ActiveSession);
            Assert.False(vm.HasWorkspaceTabs);
            Assert.False(vm.ShowTitleBarTabs);
            Assert.True(vm.ShowFocusStatusChip);
            Assert.True(vm.ShowTitleBarBrandText);

            // Prepare 2 persisted tabs in Focus Mode for restart check
            vm.AddNewSession();
            vm.ActiveSession!.SelectedPort = port1;
            vm.AddNewSession();
            vm.ActiveSession!.SelectedPort = port2;
            vm.SaveAllSettings();
        }

        // Restart with IsFocusMode=true persisted in settings.json
        await using var restarted = new MainWindowViewModel([port1, port2]);
        Assert.True(restarted.IsFocusMode);
        Assert.Equal(2, restarted.Sessions.Count);
        Assert.True(restarted.ShowTitleBarTabs);
        Assert.False(restarted.PrimaryGroup.ShowTabBar);
    }

    [Fact]
    public async Task FocusMode_ManyTitleBarTabs_ScrollOnWheel_AndKeepAddButtonVisible()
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
            var window = new MainWindow { Width = 1280, Height = 800, DataContext = vm };
            vm.AttachHostWindow(window);
            try
            {
                window.Show();
                vm.ToggleFocusModeCommand.Execute(null);
                window.UpdateLayout();

                var scrollViewer = window.FindControl<ScrollViewer>("TitleBarTabScrollViewer")!;
                var addBtn = window.FindControl<Button>("TitleBarAddTabBtn")!;
                var titleBar = window.FindControl<Border>("TitleBarHost")!;

                Assert.True(scrollViewer.Extent.Width > scrollViewer.Viewport.Width);
                var addOrigin = addBtn.TranslatePoint(new Point(0, 0), titleBar);
                Assert.NotNull(addOrigin);
                Assert.True(addOrigin.Value.X + addBtn.Bounds.Width < titleBar.Bounds.Width);

                // Reset scroll offset to 0, then wheel down to scroll right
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
