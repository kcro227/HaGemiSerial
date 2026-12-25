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
using HaGemiSerial.App.Views.Interactions;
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
        Assert.Equal(FloatingTabDockPosition.Auto, new AppSettings().FloatingTabDock);
        Assert.True(AppConfigStore.ImportSettingsJson("{}").UseFloatingTabs);
        Assert.Equal(FloatingTabDockPosition.Auto, AppConfigStore.ImportSettingsJson("{}").FloatingTabDock);

        var classicJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with { UseFloatingTabs = false });
        Assert.False(AppConfigStore.ImportSettingsJson(classicJson).UseFloatingTabs);

        var floatingJson = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with
        {
            UseFloatingTabs = true,
            FloatingTabDock = FloatingTabDockPosition.TitleBar,
            Workspace = new SavedPane { FloatingTabDock = FloatingTabDockPosition.BottomLeft },
        });
        var imported = AppConfigStore.ImportSettingsJson(floatingJson);
        Assert.True(imported.UseFloatingTabs);
        Assert.Equal(FloatingTabDockPosition.TitleBar, imported.FloatingTabDock);
        Assert.Equal(FloatingTabDockPosition.BottomLeft, imported.Workspace?.FloatingTabDock);

        var sanitizedInvalid = AppConfigStore.Sanitize(
            AppSettings.CreateDefault() with { FloatingTabDock = (FloatingTabDockPosition)999 },
            fromExternalImport: true);
        Assert.Equal(FloatingTabDockPosition.Auto, sanitizedInvalid.FloatingTabDock);
    }

    [Fact]
    public Task FloatingTabBar_SmartAuto_UsesTopWindowTitleBar_AndAttachesToBuiltInHeaders() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        Assert.True(vm.UseFloatingTabs);
        Assert.Equal(FloatingTabDockPosition.Auto, vm.DefaultFloatingTabDock);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

        var window = new MainWindow { Width = 1440, Height = 820, DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            vm.IsLeftDrawerOpen = false;
            window.UpdateLayout();

            var splitHost = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!;
            var titleBarStrip = window.FindControl<Border>("TitleBarTabStripHost")!;
            var titleBarHandle = window.FindControl<Border>("TitleBarDockHandle")!;
            var primaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.PrimaryGroup));

            // 1. Default Auto on single plain-terminal pane -> hosted in topmost Window Title Bar (0px terminal overlap!)
            Assert.True(vm.ShowTitleBarTabs);
            Assert.True(vm.ShowTitleBarDockHandle);
            Assert.True(titleBarStrip.IsVisible);
            Assert.True(titleBarHandle.IsVisible);
            Assert.False(vm.PrimaryGroup.ShowTabBar);
            Assert.False(primaryView.PaneTabBar.IsVisible);

            // 2. Open Waveform split on the right -> Left terminal stays in Window Title Bar;
            //    Right waveform pane attaches its tabs DIRECTLY INTO WaveformHeaderBar!
            vm.SplitWaveformRight();
            var wf = vm.Waveforms[0];
            for (var i = 0; i < 40; i++) wf.PlotData.FeedNamedValue("CH1", Math.Sin(i * 0.2));
            window.UpdateLayout();
            window.UpdateLayout();

            Assert.True(vm.PrimaryGroup.IsHostedInWindowTitleBar);
            Assert.False(vm.SecondaryGroup.IsHostedInWindowTitleBar);
            Assert.True(vm.SecondaryGroup.ShowTabBar);

            var secondaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.SecondaryGroup));
            var wfHeader = secondaryView.FindControl<Border>("WaveformHeaderBar")!;
            var wfPlotter = secondaryView.FindControl<SerialPlotterControl>("PlotterControl")!;
            var wfTabBar = secondaryView.PaneTabBar;

            Assert.Equal(EditorGroupView.BuiltInHeaderTarget.WaveformHeader, secondaryView.AttachedHeaderTarget);
            Assert.Contains("attached-header", wfTabBar.Classes);
            Assert.Equal(0.0, wfPlotter.TopLeftLegendInset);
            Assert.Equal(0.0, wfPlotter.TopRightLegendInset);

            var wfHeaderTop = wfHeader.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
            var wfHeaderBottom = wfHeaderTop + wfHeader.Bounds.Height;
            var wfTabTop = wfTabBar.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
            var wfTabBottom = wfTabTop + wfTabBar.Bounds.Height;
            Assert.True(wfTabTop >= wfHeaderTop && wfTabBottom <= wfHeaderBottom + 0.5,
                $"Waveform tabs [{wfTabTop}, {wfTabBottom}] should sit cleanly inside WaveformHeaderBar [{wfHeaderTop}, {wfHeaderBottom}]");

            // Opening A/B cursors leaves the header-attached tab bar completely untouched inside WaveformHeaderBar!
            wf.ToggleCursorsCommand.Execute(null);
            wf.UpdateCursorReadout(new PlotCursorReadout(5, 25, "#5", "#25", 0.2, [new PlotCursorChannelDelta(0, "CH1", true, 0.5, true, -0.5)]));
            window.UpdateLayout();
            Assert.Equal(EditorGroupView.BuiltInHeaderTarget.WaveformHeader, secondaryView.AttachedHeaderTarget);
            var wfTabTopWithCursors = wfTabBar.TranslatePoint(new Point(0, 0), secondaryView)!.Value.Y;
            Assert.Equal(wfTabTop, wfTabTopWithCursors, precision: 1);

            // 3. Split-Channels (#1 / #2) stacked vertically on a split terminal pane -> attaches DIRECTLY INTO PrimaryChannelHeader!
            vm.FocusEditorGroup(vm.PrimaryGroup);
            s2.ToggleSplitChannelsCommand.Execute(null);
            s2.ToggleSplitChannelsOrientationCommand.Execute(null);
            window.UpdateLayout();
            window.UpdateLayout();

            Assert.False(vm.PrimaryGroup.IsHostedInWindowTitleBar);
            Assert.True(vm.PrimaryGroup.ShowTabBar);
            Assert.Equal(EditorGroupView.BuiltInHeaderTarget.PrimaryChannelHeader, primaryView.AttachedHeaderTarget);
            Assert.Contains("attached-header", primaryView.PaneTabBar.Classes);
            Assert.Contains("attached-compact", primaryView.PaneTabBar.Classes);

            var chHeader = primaryView.FindControl<Border>("PrimaryChannelHeader")!;
            var chHeaderTop = chHeader.TranslatePoint(new Point(0, 0), primaryView)!.Value.Y;
            var chHeaderBottom = chHeaderTop + chHeader.Bounds.Height;
            var chTabTop = primaryView.PaneTabBar.TranslatePoint(new Point(0, 0), primaryView)!.Value.Y;
            var chTabBottom = chTabTop + primaryView.PaneTabBar.Bounds.Height;
            Assert.True(chTabTop >= chHeaderTop && chTabBottom <= chHeaderBottom + 0.5,
                $"Split-channel tabs [{chTabTop}, {chTabBottom}] should sit inside PrimaryChannelHeader [{chHeaderTop}, {chHeaderBottom}]");

            // Disable Split-Channels -> primary pane glides back to Top Window Title Bar
            s2.DisableSplitChannelsCommand.Execute(null);
            window.UpdateLayout();
            Assert.True(vm.PrimaryGroup.IsHostedInWindowTitleBar);
            Assert.True(vm.ShowTitleBarTabs);

            // 4. Open FindBar on a wide pane with TopRight dock -> attaches DIRECTLY INTO FindBarHost!
            vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopRight);
            s2.OpenFindBarCommand.Execute(null);
            window.UpdateLayout();
            window.UpdateLayout();
            Assert.Equal(EditorGroupView.BuiltInHeaderTarget.FindBar, primaryView.AttachedHeaderTarget);
            var findBar = primaryView.FindControl<Border>("FindBarHost")!;
            var findTop = findBar.TranslatePoint(new Point(0, 0), primaryView)!.Value.Y;
            var findBottom = findTop + findBar.Bounds.Height;
            var findTabTop = primaryView.PaneTabBar.TranslatePoint(new Point(0, 0), primaryView)!.Value.Y;
            var findTabBottom = findTabTop + primaryView.PaneTabBar.Bounds.Height;
            Assert.True(findTabTop >= findTop && findTabBottom <= findBottom + 0.5,
                $"FindBar tabs [{findTabTop}, {findTabBottom}] should sit inside FindBarHost [{findTop}, {findBottom}]");
            s2.CloseFindBarCommand.Execute(null);
            window.UpdateLayout();

            // 5. Drag pane grip handle UP into the Window Title Bar -> illuminates preview & snaps to TitleBar!
            var grip = primaryView.FloatingDockHandle;
            var titleBarPreview = window.FindControl<Border>("TitleBarDockDropPreview")!;
            var gripStart = grip.TranslatePoint(new Point(grip.Bounds.Width * 0.5, grip.Bounds.Height * 0.5), window)!.Value;
            var titleBarTarget = new Point(260, 16);
            window.MouseMove(gripStart);
            window.MouseDown(gripStart, MouseButton.Left);
            window.MouseMove(titleBarTarget, RawInputModifiers.LeftMouseButton);
            window.UpdateLayout();
            Assert.True(titleBarPreview.IsVisible);

            window.MouseUp(titleBarTarget, MouseButton.Left);
            window.UpdateLayout();
            Assert.False(titleBarPreview.IsVisible);
            Assert.Equal(FloatingTabDockPosition.TitleBar, vm.PrimaryGroup.FloatingTabDock);
            Assert.True(vm.ShowTitleBarTabs);
            Assert.False(primaryView.PaneTabBar.IsVisible);

            // 6. Double-click TitleBarDockHandle -> detaches focused group back to TopRight floating pill!
            var handleCenter = titleBarHandle.TranslatePoint(new Point(titleBarHandle.Bounds.Width * 0.5, titleBarHandle.Bounds.Height * 0.5), window)!.Value;
            window.MouseMove(handleCenter);
            window.MouseDown(handleCenter, MouseButton.Left);
            window.MouseUp(handleCenter, MouseButton.Left);
            window.MouseDown(handleCenter, MouseButton.Left);
            window.MouseUp(handleCenter, MouseButton.Left);
            window.UpdateLayout();
            Assert.Equal(FloatingTabDockPosition.TopRight, vm.PrimaryGroup.FloatingTabDock);
            Assert.True(primaryView.PaneTabBar.IsVisible);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public Task FloatingTabBar_PaneLocalMode_ReclaimsVerticalSpace_SupportsHoverExpandSelectionGhostAndDragSplit() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopRight);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

        s2.RingBuffer.Append(Encoding.UTF8.GetBytes("2026-12-25 sample log line across top row\n"), FrameDirection.Rx, 1);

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

            // 1. Floating TopRight mode: Row 1 overlay in top-right, compact resting pill hides pane actions
            Assert.True(vm.PrimaryGroup.IsFloatingTabBar);
            Assert.True(tabBar.IsVisible);
            Assert.Equal(1, Grid.GetRow(tabBar));
            Assert.Equal(HorizontalAlignment.Right, tabBar.HorizontalAlignment);
            Assert.True(tabBar.Bounds.Width < groupView.Bounds.Width * 0.6);
            Assert.False(actionsPanel.IsVisible);
            var floatingTerminalHeight = terminal.Bounds.Height;

            // Compare with classic mode: classic bar moves to Row 0 and reduces terminal height by >= 30px
            vm.UseFloatingTabs = false;
            window.UpdateLayout();
            Assert.False(vm.PrimaryGroup.IsFloatingTabBar);
            Assert.Equal(0, Grid.GetRow(tabBar));
            Assert.Equal(HorizontalAlignment.Stretch, tabBar.HorizontalAlignment);
            Assert.True(actionsPanel.IsVisible);
            var classicTerminalHeight = terminal.Bounds.Height;
            Assert.True(floatingTerminalHeight >= classicTerminalHeight + 30.0,
                $"Expected floating terminal ({floatingTerminalHeight}) to reclaim >= 30px over classic ({classicTerminalHeight})");

            // Switch back to floating TopRight mode
            vm.UseFloatingTabs = true;
            window.UpdateLayout();
            Assert.Equal(1, Grid.GetRow(tabBar));
            Assert.Equal(7.0, tabBar.Margin.Top);
            Assert.Equal(18.0, tabBar.Margin.Right);

            // 2. Hover over floating pill reveals pane action buttons to the LEFT without shifting existing tab positions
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

            // 3. Selection ghosting: pressing left button on terminal row makes floating pill click-through
            terminal.RefreshFromBuffer(force: true);
            window.UpdateLayout();
            var rowPoint = terminal.TranslatePoint(new Point(24, 10), window)!.Value;
            window.MouseMove(rowPoint);
            window.MouseDown(rowPoint, MouseButton.Left);
            window.UpdateLayout();
            Assert.Contains("selecting-ghost", tabBar.Classes);
            Assert.False(tabBar.IsHitTestVisible);

            window.MouseUp(rowPoint + new Vector(60, 0), MouseButton.Left);
            window.UpdateLayout();
            Assert.DoesNotContain("selecting-ghost", tabBar.Classes);
            Assert.True(tabBar.IsHitTestVisible);

            // 4. Drag tab out of floating pill to split right
            var tab2 = tabBar.GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Classes.Contains("feiyu-tab") && ReferenceEquals(b.DataContext, s2));
            var dragStart = tab2.TranslatePoint(new Point(tab2.Bounds.Width * 0.35, tab2.Bounds.Height * 0.5), window)!.Value;
            var dropRight = splitHost.TranslatePoint(new Point(splitHost.Bounds.Width * 0.88, splitHost.Bounds.Height * 0.5), window)!.Value;
            window.MouseMove(dragStart);
            window.MouseDown(dragStart, MouseButton.Left);
            window.MouseMove(new Point(dragStart.X - 40, dropRight.Y), RawInputModifiers.LeftMouseButton);
            window.MouseMove(dropRight, RawInputModifiers.LeftMouseButton);
            window.MouseUp(dropRight, MouseButton.Left);
            window.UpdateLayout();

            Assert.True(vm.IsSplitActive);
            Assert.Equal(2, vm.PaneCount);
            Assert.True(vm.SecondaryGroup.IsFloatingTabBar);
            Assert.Same(s2, vm.ActiveSession);

            // 5. Middle-click on floating waveform tab closes it cleanly
            vm.OpenWaveformInCurrentPane();
            window.UpdateLayout();
            var secondaryView = Assert.IsType<EditorGroupView>(splitHost.FindViewForGroup(vm.SecondaryGroup));
            var wfTab = secondaryView.PaneTabBar.GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Classes.Contains("feiyu-tab") && b.DataContext is WaveformDocumentViewModel);
            var secondaryScroll = secondaryView.FindControl<ScrollViewer>("TabStripScrollViewer")!;
            window.UpdateLayout();
            var pillPt = secondaryView.PaneTabBar.TranslatePoint(
                new Point(secondaryView.PaneTabBar.Bounds.Width * 0.5, secondaryView.PaneTabBar.Bounds.Height * 0.5), window)!.Value;
            window.MouseMove(pillPt);
            window.UpdateLayout();
            secondaryScroll.Offset = new Vector(Math.Max(0, secondaryScroll.Extent.Width - secondaryScroll.Viewport.Width), 0);
            window.UpdateLayout();
            var wfTabCenter = wfTab.TranslatePoint(new Point(wfTab.Bounds.Width * 0.5, wfTab.Bounds.Height * 0.5), window)!.Value;
            window.MouseMove(wfTabCenter);
            window.MouseDown(wfTabCenter, MouseButton.Middle);
            window.MouseUp(wfTabCenter, MouseButton.Middle);
            window.UpdateLayout();
            Assert.Empty(vm.Waveforms);

            // 6. Draft card in split pane clears floating pill cleanly without border overlap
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

    [Fact]
    public Task FloatingTabBar_ManyTabs_RespectsMaxWidthAndScrollsWithMouseWheel() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var ports = Enumerable.Range(1, 8)
            .Select(i => new SerialPortInfo { PortName = $"MOCK-{i}", IsMock = true })
            .ToList();
        await using var vm = new MainWindowViewModel(ports);

        vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopRight);

        foreach (var port in ports)
        {
            vm.AddNewSession();
            vm.ActiveSession!.SelectedPort = port;
            await vm.ActiveSession.ToggleConnectionAsync();
        }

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

    [Fact]
    public Task FloatingTabBar_DragGripSnapsToSixAnchors_PerPaneIndependent_AndInheritsLatestDefault() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopRight);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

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
            window.MouseMove(gripStart);
            window.MouseDown(gripStart, MouseButton.Left);
            window.MouseMove(new Point(gripStart.X - 30, gripStart.Y + 30), RawInputModifiers.LeftMouseButton);
            window.UpdateLayout();
            Assert.True(preview.IsVisible);
            Assert.Contains("dragging-dock", tabBar.Classes);

            window.MouseMove(paneBottomLeft, RawInputModifiers.LeftMouseButton);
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

    [Fact]
    public Task FloatingTabBar_DynamicAvoidance_ClearsTerminalBottomOverlaysAndWaveformExplicitCorners() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback 1", IsMock = true };
        var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Loopback 2", IsMock = true };
        await using var vm = new MainWindowViewModel([port1, port2]);

        vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.BottomRight);

        vm.AddNewSession();
        var s1 = vm.ActiveSession!;
        s1.SelectedPort = port1;
        await s1.ToggleConnectionAsync();

        vm.AddNewSession();
        var s2 = vm.ActiveSession!;
        s2.SelectedPort = port2;
        await s2.ToggleConnectionAsync();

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
            s2.IsAtBottom = true;
            window.UpdateLayout();
            Assert.Equal(10.0, tabBar.Margin.Bottom);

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

            // 3. Waveform explicit TopLeft & TopCenter keep exact corner/center anchor + legend insets;
            //    BottomLeft clears WaveformChannelStatsBar, X-axis/scrubber, and Y-axis PadLeft.
            vm.OpenWaveformInCurrentPane();
            var wf = vm.Waveforms[0];
            for (var i = 0; i < 40; i++) wf.PlotData.FeedNamedValue("CH1", Math.Sin(i * 0.2));
            window.UpdateLayout();

            var plotter = groupView.FindControl<SerialPlotterControl>("PlotterControl")!;
            var statsBar = groupView.FindControl<Border>("WaveformChannelStatsBar")!;

            vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopLeft);
            window.UpdateLayout();
            Assert.False(groupView.IsAttachedToBuiltInHeader);
            Assert.True(plotter.TopLeftLegendInset >= tabBar.Bounds.Width,
                $"TopLeftLegendInset ({plotter.TopLeftLegendInset}) should clear pill width ({tabBar.Bounds.Width})");
            Assert.Equal(0.0, plotter.TopRightLegendInset);

            vm.PrimaryGroup.SetFloatingTabDock(FloatingTabDockPosition.TopCenter);
            window.UpdateLayout();
            Assert.False(groupView.IsAttachedToBuiltInHeader);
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

    [Fact]
    public void SpringPhysics_ConvergesSmoothlyWithin400ms_WithoutDivergence()
    {
        var x = 240.0;
        var v = 0.0;
        const double target = 0.0;
        const double dt = 1.0 / 120.0;

        for (var i = 0; i < 48; i++) // 400ms at 120Hz
        {
            SpringMotion2D.StepSpring(ref x, ref v, target, omega: 22.0, zeta: 0.86, dt);
            Assert.True(double.IsFinite(x) && double.IsFinite(v));
        }

        Assert.True(Math.Abs(x - target) < 1.0, $"Spring should settle within 400ms (residual x={x})");
    }
}
