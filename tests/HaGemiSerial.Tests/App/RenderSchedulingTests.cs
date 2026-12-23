using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.App.Views.Interactions;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class RenderSchedulingTests
{
    private static readonly SerialPortInfo Loopback = new() { PortName = "MOCK-LB", IsMock = true };

    private static void Frame()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void FrameUsesLastPointAndReleaseDoesNotReplayOnNextDrag() => HeadlessTest.Run(() =>
    {
        var window = new Window();
        window.Show();
        try
        {
            var positions = new List<Point>();
            var drag = new SashDragFrame(window, positions.Add);
            for (var i = 0; i < 100; i++) drag.Move(new Point(i, -i));
            Assert.Empty(positions);
            Frame();
            Assert.Equal(new Point(99, -99), Assert.Single(positions));
            drag.Move(new Point(111, 222));
            drag.Flush();
            Assert.Equal(2, positions.Count);
            var next = new SashDragFrame(window, positions.Add);
            next.Move(new Point(5, 7));
            Frame();
            Assert.Equal([new Point(99, -99), new Point(111, 222), new Point(5, 7)], positions);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task JunctionPreviewsOnlyActiveCardAndCommitsBothAxesOnce() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var inactive = vm.ActiveSession!;
        vm.SplitFocusedPaneRight();
        var active = vm.ActiveSession!;
        Assert.NotSame(inactive, active);
        active.SelectedPort = Loopback;
        await active.ToggleConnectionAsync();
        Assert.True(active.IsConnected);
        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            var side = window.FindControl<Border>("SidebarDragSplitter")!;
            var tx = window.FindControl<Border>("SharedTxDragSplitter")!;
            var junction = new Point(side.TranslatePoint(side.Bounds.Center - side.Bounds.Position, window)!.Value.X,
                tx.TranslatePoint(tx.Bounds.Center - tx.Bounds.Position, window)!.Value.Y);
            var width = vm.SidebarWidth;
            var height = inactive.TxBodyHeight;
            var settings = vm.CurrentSettings;
            var visibilityEvents = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.ShowSharedTxPane)) visibilityEvents++;
            };
            window.MouseMove(junction);
            window.MouseDown(junction, MouseButton.Left);
            window.MouseMove(junction + new Vector(24, -20));
            Frame();
            Assert.Equal(width + 24, vm.SidebarWidth);
            Assert.Same(settings, vm.CurrentSettings);
            Assert.True(active.TxBodyHeight > height);
            Assert.Equal(height, inactive.TxBodyHeight);
            var last = junction + new Vector(41, -38);
            window.MouseMove(last);
            window.MouseUp(last, MouseButton.Left);
            Assert.Equal(width + 41, vm.SidebarWidth);
            Assert.Equal(vm.SidebarWidth, vm.CurrentSettings.LeftDrawerWidth);
            Assert.True(vm.CurrentSettings.SidebarWidthUser);
            Assert.Equal(active.TxBodyHeight, inactive.TxBodyHeight);
            Assert.Equal(0, visibilityEvents);
            Frame();
            Assert.Equal(width + 41, vm.SidebarWidth);
            vm.SidebarWidth = 274.5;
            Assert.Equal(274.5, vm.CurrentSettings.LeftDrawerWidth);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public Task GroupReleaseAndTxCaptureLossCommitTheLastMove() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.AddNewSession();
        var inactive = vm.ActiveSession!;
        vm.SplitFocusedPaneRight();
        var active = vm.ActiveSession!;
        active.SelectedPort = Loopback;
        await active.ToggleConnectionAsync();
        var window = new MainWindow { DataContext = vm };
        vm.AttachHostWindow(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            var split = Assert.IsType<WorkspaceSplitGroupNode>(vm.RootSplitNode);
            var divider = window.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")!
                .GetVisualDescendants().OfType<Border>().Single(b => b.Width == 6 && b.Bounds.Height > 100);
            var start = divider.TranslatePoint(new Point(3, 75), window)!.Value;
            var initial = split.Weights[0];
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            var end = start + new Vector(45, 0);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(split.Weights[0] > initial);
            var committed = split.Weights[0];
            Frame();
            Assert.Equal(committed, split.Weights[0]);

            var tx = window.FindControl<Border>("SharedTxDragSplitter")!;
            IPointer? pointer = null;
            tx.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, handledEventsToo: true);
            start = tx.TranslatePoint(new Point(100, 2), window)!.Value;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            Assert.NotNull(pointer);
            var height = active.TxBodyHeight;
            end = start + new Vector(0, -34);
            window.MouseMove(end);
            pointer.Capture(null);
            Assert.True(active.TxBodyHeight > height);
            Assert.Equal(active.TxBodyHeight, inactive.TxBodyHeight);
            height = active.TxBodyHeight;
            window.MouseMove(start);
            window.MouseUp(start, MouseButton.Left);
            Frame();
            Assert.Equal(height, active.TxBodyHeight);
            vm.UpdateTxLayout(height, false, true);
            Assert.False(vm.ShowSharedTxPane);
            Assert.True(vm.ShowSharedTxRestoreEdge);
            Assert.False(tx.IsVisible);
        }
        finally
        {
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    [Fact]
    public Task GlassChangesShareOneFrameAndIdlePlotsDoNotKeepLoopAwake() => HeadlessTest.RunAsync(async () =>
    {
        using var profile = new IsolatedAppProfile();
        await using var vm = new MainWindowViewModel([Loopback]);
        vm.RefreshCap = "跟随刷新率";
        vm.AddNewSession();
        var session = vm.ActiveSession!;
        session.SelectedPort = Loopback;
        await session.ToggleConnectionAsync();
        Assert.True(session.IsConnected);
        vm.OpenWaveformInCurrentPane();
        vm.OpenWaveformInCurrentPane();
        var first = vm.Waveforms[0];
        var second = vm.Waveforms[1];
        first.PlotData.FeedNamedValue("A", 1);
        second.PlotData.FeedNamedValue("B", 2);
        var window = new Window();
        vm.AttachHostWindow(window);
        var applies = 0;
        void Count(object? sender, EventArgs e) => applies++;
        try
        {
            window.Show();
            ThemeService.ThemeUpdated += Count;
            vm.Appearance.PanelGlassOpacity = .31;
            vm.Appearance.PanelGlassOpacity = .44;
            vm.Appearance.PanelGlassOpacity = .52;
            Assert.Equal(0, applies);
            Frame();
            Assert.Equal(1, applies);
            Assert.Equal(.52, vm.CurrentSettings.PanelGlassOpacity);
            Assert.False(first.HasPendingRenderData);
            Assert.False(second.HasPendingRenderData);
            Assert.False(session.HasPendingRenderData(), session.MockPreset.ToString());
            for (var i = 0; i < 2; i++)
            {
                var reached = false;
                window.RequestAnimationFrame(_ => reached = true);
                for (var tick = 0; tick < 10 && !reached; tick++) Frame();
                Assert.True(reached);
            }
            Assert.False(vm.IsRenderLoopRunning);
            var notifications = 0;
            session.RequestTerminalRefresh += (_, _) => notifications++;
            session.SendText = "wake";
            await session.SendCurrentPayloadAsync();
            for (var i = 0; i < 100 && notifications == 0; i++)
            {
                await Task.Delay(10);
                Frame();
            }
            Assert.True(notifications > 0);
            await Task.Delay(100);
            for (var i = 0; i < 5; i++) Frame();
            Assert.False(vm.IsRenderLoopRunning);
            var previous = notifications;
            await Task.Delay(200);
            Assert.Equal(previous, notifications);
            first.PlotData.FeedNamedValue("A", 3);
            Assert.True(first.HasPendingRenderData);
            Assert.False(second.HasPendingRenderData);
        }
        finally
        {
            ThemeService.ThemeUpdated -= Count;
            vm.ShutdownUiOnMainThread();
            window.Close();
        }
    });

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Fact]
    public async Task CroppedBlurDebouncesAndClearInvalidatesInFlightWork()
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(RenderSchedulingTests));
        await ui.Dispatch<bool>(async () =>
        {
            using var profile = new IsolatedAppProfile();
            var path = Path.Combine(profile.DirectoryPath, "background.png");
            using (var image = new RenderTargetBitmap(new PixelSize(160, 80))) image.Save(path, PngBitmapEncoderOptions.Default);
            await using var vm = new MainWindowViewModel([]);
            var appearance = vm.Appearance;
            appearance.BackgroundImagePath = path;
            var src = Assert.IsAssignableFrom<Bitmap>(appearance.BackgroundImageSourceBitmap);
            Assert.Same(src, appearance.BackgroundImageBitmap);
            appearance.BackgroundImageBlurRadius = 8;
            appearance.BackgroundCrop = new Rect(.25, 0, .5, 1);
            appearance.BackgroundImageBlurRadius = .1;
            Assert.Same(src, appearance.BackgroundImageBitmap);
            for (var i = 0; i < 100 && appearance.BackgroundImageBitmap == src; i++) await Task.Delay(10);
            var baked = Assert.IsType<Bitmap>(appearance.BackgroundImageBitmap);
            Assert.NotSame(src, baked);
            Assert.Equal(baked.PixelSize.Width, baked.PixelSize.Height);
            Assert.Equal(.1, vm.CurrentSettings.BackgroundImageBlurRadius);
            appearance.BackgroundImageBlurRadius = 0;
            await Task.Delay(300);
            Assert.IsType<CroppedBitmap>(appearance.BackgroundImageBitmap);
            appearance.BackgroundImageBlurRadius = 12;
            appearance.ReloadBackgroundImage();
            appearance.ClearBackgroundImage();
            await Task.Delay(300);
            Assert.Null(appearance.BackgroundImageBitmap);
            Assert.Null(appearance.BackgroundImageSourceBitmap);
            return true;
        }, CancellationToken.None);
    }
}
