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

    // Split workspace sash state (proportional Star columns so resize & close never leave empty gaps)
    private MainWindowViewModel? _boundVm;
    private bool _draggingSplit;
    private double _splitDragStartX;
    private double _splitStartPrimaryWidth;
    private double _splitRatio = 0.5;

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
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }

        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsSplitActive))
        {
            UpdateSplitLayout();
        }
    }

    public void SetSplitRatio(double ratio)
    {
        _splitRatio = Math.Clamp(ratio, 0.2, 0.8);
        UpdateSplitLayout();
    }

    public void UpdateSplitLayout()
    {
        var isSplit = _boundVm?.IsSplitActive == true;
        if (isSplit)
        {
            var ratio = Math.Clamp(_splitRatio, 0.2, 0.8);
            WorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
            WorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(8, GridUnitType.Pixel);
            WorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(1.0 - ratio, GridUnitType.Star);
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

        _draggingSplit = true;
        _splitDragStartX = e.GetPosition(WorkspaceSplitGrid).X;
        _splitStartPrimaryWidth = PrimaryGroupView.Bounds.Width;
        SetSplitSashHighlighted(true);
        e.Pointer.Capture(SplitDragSplitter);
        e.Handled = true;
    }

    private void OnSplitSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingSplit)
        {
            return;
        }

        var totalWidth = Math.Max(1.0, WorkspaceSplitGrid.Bounds.Width - 8.0);
        var minPane = Math.Min(220.0, totalWidth * 0.35);
        var deltaX = e.GetPosition(WorkspaceSplitGrid).X - _splitDragStartX;
        var wantPrimary = Math.Clamp(_splitStartPrimaryWidth + deltaX, minPane, Math.Max(minPane, totalWidth - minPane));
        _splitRatio = Math.Clamp(wantPrimary / totalWidth, 0.2, 0.8);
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
            SetSplitRatio(0.5);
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
            if (visual is Button)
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

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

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
                case Key.N:
                    vm.AddNewSessionCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.S:
                    _ = (vm.IsSplitActive && vm.SecondaryGroup.ActiveTab == vm.ActiveSession ? SecondaryGroupView : PrimaryGroupView).SaveRxDisplayAsync();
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
