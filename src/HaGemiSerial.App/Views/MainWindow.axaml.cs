using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;

namespace HaGemiSerial.App.Views;

public partial class MainWindow : Window
{
    private readonly WorkspaceSplitController _splitController;
    private readonly SidebarSashController _sidebarSashController;
    private MainWindowViewModel? _boundVm;
    private WindowState _lastAnimatedWindowState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        _splitController = new WorkspaceSplitController(
            WorkspaceSplitGrid,
            PrimaryGroupView,
            SplitDragSplitter,
            SplitSashLine,
            SecondaryGroupHost,
            () => _boundVm);
        _sidebarSashController = new SidebarSashController(
            this,
            SidebarDragSplitter,
            SidebarSashLine,
            PrimaryGroupView,
            () => _boundVm);
        PropertyChanged += OnWindowPropertyChanged;
        DataContextChanged += OnMainWindowDataContextChanged;
    }

    private void OnMainWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundVm = DataContext as MainWindowViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }

        _splitController.UpdateLayout();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SyncOffScreenMarginPadding();
        _lastAnimatedWindowState = WindowState;
    }

    protected override void OnClosed(EventArgs e)
    {
        PropertyChanged -= OnWindowPropertyChanged;
        DataContextChanged -= OnMainWindowDataContextChanged;
        _splitController.StopAnimation();
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }

        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.ShowSidebar) && _boundVm?.ShowSidebar == true && App.VisualVerification is null)
        {
            SidebarCard.Opacity = 0.0;
            SidebarCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(-14px)");
            Dispatcher.UIThread.Post(() =>
            {
                SidebarCard.Opacity = 1.0;
                SidebarCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(0px)");
            }, DispatcherPriority.Render);
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ActiveActivity) or nameof(MainWindowViewModel.ActiveActivityIndex) && _boundVm?.ShowSidebar == true && App.VisualVerification is null)
        {
            SidebarContentHost.Opacity = 0.35;
            SidebarContentHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(10px)");
            Dispatcher.UIThread.Post(() =>
            {
                SidebarContentHost.Opacity = 1.0;
                SidebarContentHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(0px)");
            }, DispatcherPriority.Render);
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsSplitActive) or nameof(MainWindowViewModel.IsVerticalSplit))
        {
            _splitController.OnSplitStateChanged();
        }
    }

    // Split workspace sash delegation
    public void SetSplitRatio(double ratio, bool animate = false) => _splitController.SetSplitRatio(ratio, animate);
    public void UpdateSplitLayout(double? overrideRatio = null) => _splitController.UpdateLayout(overrideRatio);
    private void OnSplitSplitterPointerEntered(object? sender, PointerEventArgs e) => _splitController.SetHighlighted(true);
    private void OnSplitSplitterPointerExited(object? sender, PointerEventArgs e) => _splitController.SetHighlighted(false);
    private void OnSplitSplitterPointerPressed(object? sender, PointerPressedEventArgs e) => _splitController.OnPointerPressed(this, e);
    private void OnSplitSplitterPointerMoved(object? sender, PointerEventArgs e) => _splitController.OnPointerMoved(e);
    private void OnSplitSplitterPointerReleased(object? sender, PointerReleasedEventArgs e) => _splitController.OnPointerReleased(e);
    private void OnSplitSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _splitController.OnPointerCaptureLost();
    private void OnSplitSplitterDoubleTapped(object? sender, TappedEventArgs e) => _splitController.OnDoubleTapped(e);

    // Sidebar sash & T-junction delegation
    public void SetSidebarSashHighlighted(bool highlighted) => _sidebarSashController.SetHighlighted(highlighted);
    public double BeginExternalSidebarResize() => _sidebarSashController.BeginExternalResize();
    public void ApplyExternalSidebarResize(double startWidth, double deltaX) => _sidebarSashController.ApplyExternalResize(startWidth, deltaX);
    private void OnSidebarSplitterPointerEntered(object? sender, PointerEventArgs e) => _sidebarSashController.OnPointerEntered(e);
    private void OnSidebarSplitterPointerExited(object? sender, PointerEventArgs e) => _sidebarSashController.OnPointerExited();
    private void OnSidebarSplitterPointerPressed(object? sender, PointerPressedEventArgs e) => _sidebarSashController.OnPointerPressed(e);
    private void OnSidebarSplitterPointerMoved(object? sender, PointerEventArgs e) => _sidebarSashController.OnPointerMoved(e);
    private void OnSidebarSplitterPointerReleased(object? sender, PointerReleasedEventArgs e) => _sidebarSashController.OnPointerReleased(e);
    private void OnSidebarSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _sidebarSashController.OnPointerCaptureLost();

    // Window chrome interactions
    private void SyncOffScreenMarginPadding()
    {
        RootFrameBorder.Padding = WindowState == WindowState.Maximized
            ? OffScreenMargin
            : default;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == OffScreenMarginProperty)
        {
            SyncOffScreenMarginPadding();
            return;
        }

        if (e.Property == WindowStateProperty)
        {
            SyncOffScreenMarginPadding();
            if (_boundVm is not null)
            {
                _boundVm.IsWindowMaximized = WindowState is WindowState.Maximized or WindowState.FullScreen;
            }

            if (App.VisualVerification is null && IsLoaded && WindowState != _lastAnimatedWindowState
                && WindowState is WindowState.Maximized or WindowState.Normal
                && _lastAnimatedWindowState is WindowState.Maximized or WindowState.Normal)
            {
                var maximizing = WindowState == WindowState.Maximized;
                WindowContentHost.Opacity = maximizing ? 0.86 : 0.88;
                WindowContentHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(
                    maximizing ? "scale(0.968)" : "scale(1.028)");
                Dispatcher.UIThread.Post(() =>
                {
                    WindowContentHost.Opacity = 1.0;
                    WindowContentHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
                }, DispatcherPriority.Render);
            }

            _lastAnimatedWindowState = WindowState;
        }
    }

    private void OnResizeGripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || sender is not Control { Tag: string edgeName })
        {
            return;
        }

        if (Enum.TryParse<WindowEdge>(edgeName, out var edge))
        {
            BeginResizeDrag(edge, e);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button or TextBox or ComboBox or CheckBox) return true;
        }

        return false;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsInsideButton(e.Source))
        {
            return;
        }

        // Handle double-click directly before BeginMoveDrag so Win32 drag loop never swallows it
        if (e.ClickCount >= 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    // Global keyboard shortcut & command palette delegation
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null) return;
        if (GlobalShortcutRouter.HandleWindowKeyDown(
                _boundVm,
                e,
                () => Dispatcher.UIThread.Post(() => CommandPaletteInput.Focus(), DispatcherPriority.Input),
                () => _ = SaveActiveRxSafeAsync(_boundVm)))
        {
            e.Handled = true;
        }
    }

    private async Task SaveActiveRxSafeAsync(MainWindowViewModel vm)
    {
        try
        {
            var view = vm.IsSplitActive && vm.SecondaryGroup.ActiveTab == vm.ActiveSession ? SecondaryGroupView : PrimaryGroupView;
            await view.SaveRxDisplayAsync();
        }
        catch (Exception ex)
        {
            vm.ShowToast($"保存失败: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnPaletteBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender && _boundVm is not null)
        {
            _boundVm.CloseCommandPaletteCommand.Execute(null);
        }
    }

    private void OnPaletteInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is not null && GlobalShortcutRouter.HandlePaletteInputKeyDown(_boundVm, e))
        {
            e.Handled = true;
        }
    }
}
