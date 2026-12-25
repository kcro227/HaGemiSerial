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
        Assert.Equal(FloatingTabDockPosition.TopRight, new AppSettings().FloatingTabDock);
        Assert.True(AppConfigStore.ImportSettingsJson("{}").UseFloatingTabs);
        Assert.Equal(FloatingTabDockPosition.TopRight, AppConfigStore.ImportSettingsJson("{}").FloatingTabDock);

        var classicJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with { UseFloatingTabs = false });
        Assert.False(AppConfigStore.ImportSettingsJson(classicJson).UseFloatingTabs);

        var floatingJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with
        {
            UseFloatingTabs = true,
            FloatingTabDock = FloatingTabDockPosition.BottomLeft,
            Workspace = new SavedPane { FloatingTabDock = FloatingTabDockPosition.TopLeft },
        });
        var imported = AppConfigStore.ImportSettingsJson(floatingJson);
        Assert.True(imported.UseFloatingTabs);
        Assert.Equal(FloatingTabDockPosition.BottomLeft, imported.FloatingTabDock);
        Assert.Equal(FloatingTabDockPosition.TopLeft, imported.Workspace?.FloatingTabDock);

        var sanitizedInvalid = AppConfigStore.Sanitize(
            AppSettings.CreateDefault() with { FloatingTabDock = (FloatingTabDockPosition)999 },
            fromExternalImport: true);
        Assert.Equal(FloatingTabDockPosition.TopRight, sanitizedInvalid.FloatingTabDock);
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
                Assert.Equal(7.0, tabBar.Margin.Top);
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

                // Disable split channels -> returns to compact 7px top offset
                s2.DisableSplitChannelsCommand.Execute(null);
                window.UpdateLayout();
                Assert.Equal(7.0, tabBar.Margin.Top);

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

                // 6. Waveform tab collision avoidance: floating pill sits cleanly inside PlotterControl's 26px PadTop strip,
                // reserves TopRightLegendInset so legend chips never collide, and drops below WaveformCursorBar when A/B cursors open.
                vm.OpenWaveformInCurrentPane();
                var wf = vm.Waveforms[0];
                for (var i = 0; i < 40; i++) wf.PlotData.FeedNamedValue("CH1", Math.Sin(i * 0.2));
                window.UpdateLayout();
                var secondaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.SecondaryGroup));
                var wfHeader = secondaryView.FindControl<Border>("WaveformHeaderBar")!;
                var wfPlotter = secondaryView.FindControl<SerialPlotterControl>("PlotterControl")!;
                var wfHeaderBottom = wfHeader.TranslatePoint(new Point(0, wfHeader.Bounds.Height), secondaryView)!.Value.Y;
                var wfPlotterTop = wfPlotter.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
                var wfTabBarTop = secondaryView.PaneTabBar.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
                var wfTabBarBottom = wfTabBarTop + secondaryView.PaneTabBar.Bounds.Height;
                Assert.True(wfTabBarTop >= wfHeaderBottom,
                    $"Waveform floating pill top ({wfTabBarTop}) should stay below WaveformHeaderBar bottom ({wfHeaderBottom})");
                Assert.True(wfTabBarBottom <= wfPlotterTop + 26.5,
                    $"Waveform floating pill bottom ({wfTabBarBottom}) should fit inside Plotter PadTop ({wfPlotterTop + 26.0})");
                Assert.True(wfPlotter.TopRightLegendInset >= secondaryView.PaneTabBar.Bounds.Width,
                    $"Plotter TopRightLegendInset ({wfPlotter.TopRightLegendInset}) should clear floating pill width ({secondaryView.PaneTabBar.Bounds.Width})");

                // Open A/B measurement cursors -> WaveformCursorBar appears with ResetCursors button on the right;
                // floating pill MUST shift dynamically below WaveformCursorBar without overlapping the button.
                wf.ToggleCursorsCommand.Execute(null);
                wf.UpdateCursorReadout(new PlotCursorReadout(5, 25, "#5", "#25", 0.2, [new PlotCursorChannelDelta(0, "CH1", true, 0.5, true, -0.5)]));
                window.UpdateLayout();
                var wfCursorBar = secondaryView.FindControl<Border>("WaveformCursorBar")!;
                Assert.True(wfCursorBar.IsVisible);
                var wfCursorBarBottom = wfCursorBar.TranslatePoint(new Point(0, wfCursorBar.Bounds.Height), secondaryView)!.Value.Y;
                var wfTabBarTopWithCursors = secondaryView.PaneTabBar.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
                Assert.True(wfTabBarTopWithCursors >= wfCursorBarBottom,
                    $"Waveform floating pill top ({wfTabBarTopWithCursors}) should stay below WaveformCursorBar bottom ({wfCursorBarBottom})");

                // 7. Middle-click on floating waveform tab closes it cleanly
                var wfTab = secondaryView.PaneTabBar.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Classes.Contains("feiyu-tab") && b.DataContext is WaveformDocumentViewModel);
                var wfTabCenter = wfTab.TranslatePoint(new Point(wfTab.Bounds.Width * 0.35, wfTab.Bounds.Height * 0.5), window)!.Value;
                window.MouseDown(wfTabCenter, MouseButton.Middle);
                window.MouseUp(wfTabCenter, MouseButton.Middle);
                window.UpdateLayout();
                Assert.Empty(vm.Waveforms);

                // 8. Draft card in split pane clears floating pill cleanly without border overlap
                vm.AddNewSession();
                window.UpdateLayout();
                var draftView = secondaryView.GetVisualDescendants().OfType<DraftConnectionView>().Single(d => d.IsEffectivelyVisible);
                var draftInset = draftView.FindControl<Border>("ViewportInset")!;
                var draftCard = Assert.IsType<Border>(draftInset.Child);
                var draftCardTop = draftCard.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
                var draftTabBarBottom = secondaryView.PaneTabBar.TranslatePoint(new Point(0, secondaryView.PaneTabBar.Bounds.Height), secondaryView)!.Value.Y;
                Assert.True(draftCardTop >= draftTabBarBottom + 4.0,
                    $"Draft card top ({draftCardTop}) should clear floating pill bottom ({draftTabBarBottom})");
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

    [Fact]
    public async Task FloatingTabBar_DragGripSnapsToSixAnchors_PerPaneIndependent_AndInheritsLatestDefault()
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
                var tabBar = groupView.PaneTabBar;
                var grip = groupView.FloatingDockHandle;
                var preview = groupView.FloatingDockPreviewLayer;

                Assert.True(grip.IsVisible);
                Assert.False(preview.IsVisible);
                Assert.Equal(FloatingTabDockPosition.TopRight, vm.PrimaryGroup.FloatingTabDock);

                // Drag grip from TopRight to BottomLeft -> preview shows during drag, snaps on release
                var gripStart = grip.TranslatePoint(new Point(grip.Bounds.Width * 0.5, grip.Bounds.Height * 0.5), window)!.Value;
                var paneBottomLeft = groupView.TranslatePoint(new Point(groupView.Bounds.Width * 0.12, groupView.Bounds.Height * 0.85), window)!.Value;
                window.MouseDown(gripStart, MouseButton.Left);
                window.MouseMove(new Point(gripStart.X - 30, gripStart.Y + 30));
                window.UpdateLayout();
                Assert.True(preview.IsVisible);
                Assert.Contains("dragging-dock", tabBar.Classes);

                window.MouseMove(paneBottomLeft);
                window.MouseUp(paneBottomLeft, MouseButton.Left);
                window.UpdateLayout();

                Assert.False(preview.IsVisible);
                Assert.DoesNotContain("dragging-dock", tabBar.Classes);
                Assert.Equal(FloatingTabDockPosition.BottomLeft, vm.PrimaryGroup.FloatingTabDock);
                Assert.Equal(FloatingTabDockPosition.BottomLeft, vm.DefaultFloatingTabDock);
                Assert.Equal(HorizontalAlignment.Left, tabBar.HorizontalAlignment);
                Assert.Equal(VerticalAlignment.Bottom, tabBar.VerticalAlignment);

                // Hovering a left-docked floating pill expands PaneActions to the RIGHT without shifting tab close buttons
                window.MouseMove(new Point(40, 40));
                window.UpdateLayout();
                var closeBtn = tabBar.GetVisualDescendants().OfType<Button>().First(b => b.Name == "TabCloseBtn");
                var closeXBefore = closeBtn.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var pillCenter = tabBar.TranslatePoint(new Point(tabBar.Bounds.Width * 0.5, tabBar.Bounds.Height * 0.5), window)!.Value;
                window.MouseMove(pillCenter);
                window.UpdateLayout();
                var closeXAfter = closeBtn.TranslatePoint(new Point(0, 0), window)!.Value.X;
                Assert.Equal(closeXBefore, closeXAfter, precision: 1);

                // Split out a second pane -> new pane inherits latest default dock (BottomLeft)
                vm.SplitFocusedPaneRight();
                window.UpdateLayout();
                Assert.Equal(2, vm.PaneCount);
                Assert.Equal(FloatingTabDockPosition.BottomLeft, vm.SecondaryGroup.FloatingTabDock);

                // Move secondary pane independently to TopLeft -> primary pane stays BottomLeft, default becomes TopLeft
                vm.SecondaryGroup.SetFloatingTabDockCommand.Execute(FloatingTabDockPosition.TopLeft);
                window.UpdateLayout();
                Assert.Equal(FloatingTabDockPosition.TopLeft, vm.SecondaryGroup.FloatingTabDock);
                Assert.Equal(FloatingTabDockPosition.BottomLeft, vm.PrimaryGroup.FloatingTabDock);
                Assert.Equal(FloatingTabDockPosition.TopLeft, vm.DefaultFloatingTabDock);

                // Switching to classic mode hides grip and restores full-width stretch
                vm.UseFloatingTabs = false;
                window.UpdateLayout();
                Assert.False(grip.IsVisible);
                Assert.Equal(HorizontalAlignment.Stretch, tabBar.HorizontalAlignment);
                Assert.Equal(VerticalAlignment.Top, tabBar.VerticalAlignment);

                // Switching back restores each pane's independent dock position
                vm.UseFloatingTabs = true;
                window.UpdateLayout();
                Assert.True(grip.IsVisible);
                Assert.Equal(HorizontalAlignment.Left, tabBar.HorizontalAlignment);
                Assert.Equal(VerticalAlignment.Bottom, tabBar.VerticalAlignment);
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FloatingTabBar_DynamicAvoidance_ClearsTerminalBottomOverlaysAndWaveformAllAnchors()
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
                var tabBar = groupView.PaneTabBar;

                // 1. Terminal BottomRight clears JumpToBottomButton when scrolled up
                vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.BottomRight);
                s2.IsAtBottom = true;
                window.UpdateLayout();
                var restingBottom = tabBar.Margin.Bottom;
                Assert.Equal(10.0, restingBottom);

                s2.IsAtBottom = false;
                window.UpdateLayout();
                var jumpBtn = groupView.FindControl<Button>("JumpToBottomButton")!;
                Assert.True(jumpBtn.IsVisible);
                var jumpTop = jumpBtn.TranslatePoint(new Point(0, 0), groupView)!.Value.Y;
                var tabBottom = tabBar.TranslatePoint(new Point(0, tabBar.Bounds.Height), groupView)!.Value.Y;
                Assert.True(tabBottom <= jumpTop - 4.0,
                    $"BottomRight floating pill bottom ({tabBottom}) should stay above JumpToBottomButton top ({jumpTop})");

                // 2. Terminal BottomLeft clears SelectionInspectorPill when text is selected
                vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.BottomLeft);
                s2.SelectionInspectorText = "4 B | 41 42 43 44";
                window.UpdateLayout();
                var inspector = groupView.FindControl<Border>("SelectionInspectorPill")!;
                Assert.True(inspector.IsVisible);
                var inspectorTop = inspector.TranslatePoint(new Point(0, 0), groupView)!.Value.Y;
                var tabBottomLeft = tabBar.TranslatePoint(new Point(0, tabBar.Bounds.Height), groupView)!.Value.Y;
                Assert.True(tabBottomLeft <= inspectorTop - 4.0,
                    $"BottomLeft floating pill bottom ({tabBottomLeft}) should stay above SelectionInspectorPill top ({inspectorTop})");

                // 3. Waveform TopLeft reserves TopLeftLegendInset; TopCenter reserves TopRightLegendInset;
                // BottomLeft & BottomRight clear WaveformChannelStatsBar, X-axis/scrubber, and Y-axis PadLeft.
                vm.OpenWaveformInCurrentPane();
                var wf = vm.Waveforms[0];
                for (var i = 0; i < 40; i++) wf.PlotData.FeedNamedValue("CH1", Math.Sin(i * 0.2));
                window.UpdateLayout();

                var plotter = groupView.FindControl<SerialPlotterControl>("PlotterControl")!;
                var statsBar = groupView.FindControl<Border>("WaveformChannelStatsBar")!;

                vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopLeft);
                window.UpdateLayout();
                Assert.True(plotter.TopLeftLegendInset >= tabBar.Bounds.Width,
                    $"TopLeftLegendInset ({plotter.TopLeftLegendInset}) should clear pill width ({tabBar.Bounds.Width})");
                Assert.Equal(0.0, plotter.TopRightLegendInset);

                vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopCenter);
                window.UpdateLayout();
                Assert.Equal(0.0, plotter.TopLeftLegendInset);
                Assert.True(plotter.TopRightLegendInset > groupView.Bounds.Width * 0.5,
                    $"TopCenter should constrain legend right limit (inset={plotter.TopRightLegendInset})");

                vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.BottomLeft);
                window.UpdateLayout();
                Assert.Equal(0.0, plotter.TopLeftLegendInset);
                Assert.Equal(0.0, plotter.TopRightLegendInset);
                Assert.True(tabBar.Margin.Left >= 60.0,
                    $"Waveform BottomLeft margin ({tabBar.Margin.Left}) should clear Y-axis PadLeft (58px)");
                if (statsBar.IsVisible)
                {
                    var statsTop = statsBar.TranslatePoint(new Point(0, 0), groupView)!.Value.Y;
                    var wfBottomTabBottom = tabBar.TranslatePoint(new Point(0, tabBar.Bounds.Height), groupView)!.Value.Y;
                    Assert.True(wfBottomTabBottom <= statsTop - 20.0,
                        $"Waveform BottomLeft pill bottom ({wfBottomTabBottom}) should stay above statsBar ({statsTop}) and X-axis/scrubber");
                }
            }
            finally
            {
                vm.ShutdownUiOnMainThread();
                window.Close();
            }
        });
    }
}
