using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class MainWindow : Window
{
    // VS Code Sash state (sidebar vertical resize + orthogonal T-junction dual-axis resize with TX sash)
    private const double JunctionHitRadius = 12.0;
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private bool _draggingSidebar;
    private bool _draggingJunction;
    private double _sidebarDragStartX;
    private double _sidebarDragStartY;
    private double _sidebarStartWidth;
    private double _junctionStartTxHeight;

    // Split workspace sash state (proportional Star columns/rows + smooth iOS spring animations)
    private static readonly Cursor CursorVerticalSplit = new(StandardCursorType.SizeNorthSouth);
    private MainWindowViewModel? _boundVm;
    private bool _draggingSplit;
    private double _splitDragStartPos;
    private double _splitStartPrimarySize;
    private double _splitRatio = 0.5;
    private DispatcherTimer? _splitAnimTimer;
    private double _splitAnimStartRatio;
    private double _splitAnimTargetRatio;
    private DateTime _splitAnimStartUtc;
    private double _splitAnimDurationMs = 220.0;
    private bool _wasSplitActive;

    public MainWindow()
    {
        InitializeComponent();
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

        UpdateSplitLayout();
    }

    protected override void OnClosed(EventArgs e)
    {
        StopSplitAnimation();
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
        else if (e.PropertyName is nameof(MainWindowViewModel.ActiveActivityIndex) && _boundVm?.ShowSidebar == true && App.VisualVerification is null)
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
            var isSplit = _boundVm?.IsSplitActive == true;
            var justOpened = isSplit && !_wasSplitActive;
            _wasSplitActive = isSplit;
            if (justOpened && App.VisualVerification is null)
            {
                SecondaryGroupHost.Opacity = 0.0;
                SecondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.96)");
                UpdateSplitLayout(overrideRatio: 0.92);
                StartSplitAnimation(0.92, _splitRatio, durationMs: 240.0);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_boundVm?.IsSplitActive == true)
                    {
                        SecondaryGroupHost.Opacity = 1.0;
                        SecondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
                    }
                }, DispatcherPriority.Render);
            }
            else
            {
                StopSplitAnimation();
                SecondaryGroupHost.Opacity = 1.0;
                SecondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
                UpdateSplitLayout();
            }
        }
    }

    public void SetSplitRatio(double ratio, bool animate = false)
    {
        var clamped = Math.Clamp(ratio, 0.2, 0.8);
        if (animate && App.VisualVerification is null && _boundVm?.IsSplitActive == true)
        {
            var from = _splitRatio;
            _splitRatio = clamped;
            StartSplitAnimation(from, clamped, durationMs: 200.0);
        }
        else
        {
            StopSplitAnimation();
            _splitRatio = clamped;
            UpdateSplitLayout();
        }
    }

    private void StartSplitAnimation(double fromRatio, double toRatio, double durationMs)
    {
        StopSplitAnimation();
        _splitAnimStartRatio = fromRatio;
        _splitAnimTargetRatio = toRatio;
        _splitAnimDurationMs = Math.Max(16.0, durationMs);
        _splitAnimStartUtc = DateTime.UtcNow;

        _splitAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            if (_boundVm?.IsSplitActive != true)
            {
                StopSplitAnimation();
                return;
            }

            var elapsed = (DateTime.UtcNow - _splitAnimStartUtc).TotalMilliseconds;
            var t = Math.Clamp(elapsed / _splitAnimDurationMs, 0.0, 1.0);
            // iOS fluid ease-out cubic
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            var current = _splitAnimStartRatio + (_splitAnimTargetRatio - _splitAnimStartRatio) * eased;
            UpdateSplitLayout(overrideRatio: current);
            if (t >= 1.0)
            {
                StopSplitAnimation();
                UpdateSplitLayout();
            }
        });
        _splitAnimTimer.Start();
    }

    private void StopSplitAnimation()
    {
        if (_splitAnimTimer is not null)
        {
            _splitAnimTimer.Stop();
            _splitAnimTimer = null;
        }
    }

    public void UpdateSplitLayout(double? overrideRatio = null)
    {
        var isSplit = _boundVm?.IsSplitActive == true;
        var isVertical = _boundVm?.IsVerticalSplit == true;
        if (isSplit)
        {
            var ratio = Math.Clamp(overrideRatio ?? _splitRatio, 0.08, 0.94);
            if (isVertical)
            {
                WorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                WorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
                WorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Pixel);
                WorkspaceSplitGrid.RowDefinitions[0].Height = new GridLength(ratio, GridUnitType.Star);
                WorkspaceSplitGrid.RowDefinitions[1].Height = new GridLength(8, GridUnitType.Pixel);
                WorkspaceSplitGrid.RowDefinitions[2].Height = new GridLength(1.0 - ratio, GridUnitType.Star);

                Grid.SetColumn(SplitDragSplitter, 0);
                Grid.SetRow(SplitDragSplitter, 1);
                SplitDragSplitter.Width = double.NaN;
                SplitDragSplitter.Height = 8;
                SplitDragSplitter.Margin = new Thickness(8, 0);
                SplitDragSplitter.Cursor = CursorVerticalSplit;

                SplitSashLine.Width = double.NaN;
                SplitSashLine.Height = 2;
                SplitSashLine.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                SplitSashLine.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

                Grid.SetColumn(SecondaryGroupHost, 0);
                Grid.SetRow(SecondaryGroupHost, 2);
            }
            else
            {
                WorkspaceSplitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                WorkspaceSplitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
                WorkspaceSplitGrid.RowDefinitions[2].Height = new GridLength(0, GridUnitType.Pixel);
                WorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
                WorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(8, GridUnitType.Pixel);
                WorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(1.0 - ratio, GridUnitType.Star);

                Grid.SetColumn(SplitDragSplitter, 1);
                Grid.SetRow(SplitDragSplitter, 0);
                SplitDragSplitter.Width = 8;
                SplitDragSplitter.Height = double.NaN;
                SplitDragSplitter.Margin = new Thickness(0, 8);
                SplitDragSplitter.Cursor = CursorHorizontal;

                SplitSashLine.Width = 2;
                SplitSashLine.Height = double.NaN;
                SplitSashLine.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
                SplitSashLine.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;

                Grid.SetColumn(SecondaryGroupHost, 2);
                Grid.SetRow(SecondaryGroupHost, 0);
            }

            SplitDragSplitter.IsVisible = true;
            SecondaryGroupHost.IsVisible = true;
        }
        else
        {
            _draggingSplit = false;
            SplitSashLine.Background = Brushes.Transparent;
            SplitDragSplitter.IsVisible = false;
            SecondaryGroupHost.IsVisible = false;
            WorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            WorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
            WorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Pixel);
            WorkspaceSplitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            WorkspaceSplitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
            WorkspaceSplitGrid.RowDefinitions[2].Height = new GridLength(0, GridUnitType.Pixel);
        }

        WorkspaceSplitGrid.InvalidateMeasure();
    }

    private void SetSplitSashHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            SplitSashLine.Background = b;
        }
        else if (!_draggingSplit)
        {
            SplitSashLine.Background = Brushes.Transparent;
        }
    }

    private void OnSplitSplitterPointerEntered(object? sender, PointerEventArgs e) => SetSplitSashHighlighted(true);

    private void OnSplitSplitterPointerExited(object? sender, PointerEventArgs e) => SetSplitSashHighlighted(false);

    private void OnSplitSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_boundVm?.IsSplitActive != true || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        StopSplitAnimation();
        _draggingSplit = true;
        var pos = e.GetPosition(WorkspaceSplitGrid);
        var isVertical = _boundVm.IsVerticalSplit;
        _splitDragStartPos = isVertical ? pos.Y : pos.X;
        _splitStartPrimarySize = isVertical ? PrimaryGroupView.Bounds.Height : PrimaryGroupView.Bounds.Width;
        SetSplitSashHighlighted(true);
        e.Pointer.Capture(SplitDragSplitter);
        e.Handled = true;
    }

    private void OnSplitSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingSplit || _boundVm is null)
        {
            return;
        }

        var isVertical = _boundVm.IsVerticalSplit;
        var pos = e.GetPosition(WorkspaceSplitGrid);
        var totalSize = Math.Max(1.0, (isVertical ? WorkspaceSplitGrid.Bounds.Height : WorkspaceSplitGrid.Bounds.Width) - 8.0);
        var minPane = Math.Min(isVertical ? 160.0 : 220.0, totalSize * 0.35);
        var delta = (isVertical ? pos.Y : pos.X) - _splitDragStartPos;
        var wantPrimary = Math.Clamp(_splitStartPrimarySize + delta, minPane, Math.Max(minPane, totalSize - minPane));
        _splitRatio = Math.Clamp(wantPrimary / totalSize, 0.2, 0.8);
        UpdateSplitLayout();
    }

    private void OnSplitSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingSplit)
        {
            _draggingSplit = false;
            e.Pointer.Capture(null);
            SetSplitSashHighlighted(false);
            e.Handled = true;
        }
    }

    private void OnSplitSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggingSplit = false;
        SetSplitSashHighlighted(false);
    }

    private void OnSplitSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_boundVm?.IsSplitActive == true)
        {
            SetSplitRatio(0.5, animate: true);
            e.Handled = true;
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty && DataContext is MainWindowViewModel vm)
        {
            vm.IsWindowMaximized = WindowState is WindowState.Maximized or WindowState.FullScreen;
        }
    }

    private static bool IsInsideButton(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button or TextBox or ComboBox or CheckBox)
            {
                return true;
            }
        }

        return false;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !IsInsideButton(e.Source))
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsInsideButton(e.Source))
        {
            return;
        }

        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    public void SetSidebarSashHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            SidebarSashLine.Background = b;
        }
        else if (!_draggingSidebar)
        {
            SidebarSashLine.Background = Brushes.Transparent;
        }
    }

    public double BeginExternalSidebarResize() =>
        DataContext is MainWindowViewModel vm && vm.ShowSidebar ? vm.SidebarWidth : 0;

    public void ApplyExternalSidebarResize(double startWidth, double deltaX)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var want = startWidth + deltaX;
        if (want < 120)
        {
            vm.IsLeftDrawerOpen = false;
        }
        else
        {
            vm.IsLeftDrawerOpen = true;
            vm.SidebarWidth = Math.Clamp(want, 200, 620);
        }
    }

    private bool IsNearTxJunction(Point windowPoint) =>
        PrimaryGroupView.TryGetTxSashYInWindow(this, out var txSashY)
        && Math.Abs(windowPoint.Y - txSashY) <= JunctionHitRadius;

    // VS Code Sidebar Sash & Orthogonal T-Junction Resizer (SIDEBAR_SNAP = 120)
    private void OnSidebarSplitterPointerEntered(object? sender, PointerEventArgs e)
    {
        SetSidebarSashHighlighted(true);
        UpdateSidebarJunctionHover(e.GetPosition(this));
    }

    private void OnSidebarSplitterPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_draggingSidebar)
        {
            SetSidebarSashHighlighted(false);
            PrimaryGroupView.SetTxSashHighlighted(false);
            SidebarDragSplitter.Cursor = CursorHorizontal;
        }
    }

    private void OnSidebarSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = e.GetPosition(this);
        _draggingSidebar = true;
        _sidebarDragStartX = pos.X;
        _sidebarDragStartY = pos.Y;
        _sidebarStartWidth = vm.ShowSidebar ? vm.SidebarWidth : 0;
        _draggingJunction = IsNearTxJunction(pos);
        if (_draggingJunction)
        {
            _junctionStartTxHeight = PrimaryGroupView.BeginExternalTxResize();
            PrimaryGroupView.SetTxSashHighlighted(true);
            SidebarDragSplitter.Cursor = CursorJunction;
        }

        SetSidebarSashHighlighted(true);
        e.Pointer.Capture(SidebarDragSplitter);
        e.Handled = true;
    }

    private void OnSidebarSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (!_draggingSidebar)
        {
            UpdateSidebarJunctionHover(pos);
            return;
        }

        ApplyExternalSidebarResize(_sidebarStartWidth, pos.X - _sidebarDragStartX);
        if (_draggingJunction)
        {
            PrimaryGroupView.ApplyExternalTxResize(_junctionStartTxHeight, pos.Y - _sidebarDragStartY);
        }
    }

    private void OnSidebarSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingSidebar)
        {
            _draggingSidebar = false;
            _draggingJunction = false;
            e.Pointer.Capture(null);
            SetSidebarSashHighlighted(false);
            PrimaryGroupView.SetTxSashHighlighted(false);
            SidebarDragSplitter.Cursor = CursorHorizontal;
        }
    }

    private void OnSidebarSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingSidebar)
        {
            _draggingSidebar = false;
            _draggingJunction = false;
            SetSidebarSashHighlighted(false);
            PrimaryGroupView.SetTxSashHighlighted(false);
            SidebarDragSplitter.Cursor = CursorHorizontal;
        }
    }

    private void UpdateSidebarJunctionHover(Point windowPoint)
    {
        var nearJunction = IsNearTxJunction(windowPoint);
        SidebarDragSplitter.Cursor = nearJunction ? CursorJunction : CursorHorizontal;
        PrimaryGroupView.SetTxSashHighlighted(nearJunction);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        // VS Code & FeiyuSerial global keyboard shortcuts
        if (e.Key == Key.F11)
        {
            vm.ToggleFocusModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.IsCommandPaletteOpen)
            {
                vm.CloseCommandPaletteCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (vm.IsFocusMode)
            {
                vm.ToggleFocusModeCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.P)
            {
                if (vm.IsCommandPaletteOpen)
                {
                    vm.CloseCommandPaletteCommand.Execute(null);
                }
                else
                {
                    vm.OpenCommandPaletteCommand.Execute(null);
                    Dispatcher.UIThread.Post(() => CommandPaletteInput.Focus(), DispatcherPriority.Input);
                }

                e.Handled = true;
                return;
            }

            // Ctrl+0: Reset terminal font size to 13px (FeiyuSerial rx-font.js)
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                vm.ResetTerminalFontSize();
                e.Handled = true;
                return;
            }

            // Ctrl+1..9: Switch to N-th connection tab (FeiyuSerial shortcuts.js). Only plain
            // Ctrl (no Alt/Shift) counts; if there is no such tab the event keeps propagating.
            if ((e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0
                && e.Key >= Key.D1 && e.Key <= Key.D9)
            {
                if (vm.SelectTabByIndex(e.Key - Key.D1))
                {
                    e.Handled = true;
                }

                return;
            }

            // Ctrl+Tab / Ctrl+Shift+Tab & Ctrl+PageUp / Ctrl+PageDown: Cycle tabs
            if (e.Key == Key.Tab)
            {
                vm.CycleActiveTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.PageUp)
            {
                vm.CycleActiveTab(-1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.PageDown)
            {
                vm.CycleActiveTab(+1);
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.B:
                    vm.ToggleSidebarCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F:
                    vm.ActiveSession?.OpenFindBarCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.M:
                    vm.ActiveSession?.InsertBookmarkCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.N:
                    vm.AddNewSessionCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.S:
                    _ = SaveActiveRxSafeAsync(vm);
                    e.Handled = true;
                    return;
                case Key.W:
                    vm.ActiveSession?.CloseSessionCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key == Key.O)
        {
            vm.ActiveSession?.ToggleConnectionCommand.Execute(null);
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
        if (e.Source == sender && DataContext is MainWindowViewModel vm)
        {
            vm.CloseCommandPaletteCommand.Execute(null);
        }
    }

    private void OnPaletteInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            vm.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            vm.MovePaletteSelection(+1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            vm.MovePaletteSelection(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            vm.ExecuteFirstPaletteCommandCommand.Execute(null);
            e.Handled = true;
        }
    }
}
