using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class MainWindow : Window
{
    // FeiyuSerial sidebar drag-to-snap-collapse (< 120px) & pull-right-to-reopen state
    private bool _draggingSidebar;
    private double _sidebarDragStartX;
    private double _sidebarStartWidth;

    public MainWindow()
    {
        InitializeComponent();
        PropertyChanged += OnWindowPropertyChanged;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty && DataContext is MainWindowViewModel vm)
        {
            vm.IsWindowMaximized = WindowState is WindowState.Maximized or WindowState.FullScreen;
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Button)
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

    // FeiyuSerial Sidebar Snap-Collapse Resizer (shell.js SIDEBAR_SNAP = 120)
    private void OnSidebarSplitterPointerEntered(object? sender, PointerEventArgs e)
    {
        if (Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            SidebarDragSplitter.Background = b;
        }
    }

    private void OnSidebarSplitterPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_draggingSidebar)
        {
            SidebarDragSplitter.Background = Brushes.Transparent;
        }
    }

    private void OnSidebarSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingSidebar = true;
        _sidebarDragStartX = e.GetPosition(this).X;
        _sidebarStartWidth = vm.ShowSidebar ? vm.SidebarWidth : 0;
        e.Pointer.Capture(SidebarDragSplitter);
        e.Handled = true;
    }

    private void OnSidebarSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingSidebar || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var want = _sidebarStartWidth + (e.GetPosition(this).X - _sidebarDragStartX);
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

    private void OnSidebarSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingSidebar)
        {
            _draggingSidebar = false;
            e.Pointer.Capture(null);
            SidebarDragSplitter.Background = Brushes.Transparent;
        }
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

            // Ctrl+PageUp / Ctrl+PageDown: Cycle tabs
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

    private async void OnBrowseTransferFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.ActiveSession is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择串口传输文件",
            AllowMultiple = false,
        });

        var localPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrEmpty(localPath))
        {
            vm.ActiveSession.TransferFilePath = localPath;
        }
    }
}
