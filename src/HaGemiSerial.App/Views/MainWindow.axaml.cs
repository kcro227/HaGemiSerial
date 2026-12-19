using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;

namespace HaGemiSerial.App.Views;

public partial class MainWindow : Window
{
    private readonly TxSashController _txSashController;
    private readonly SidebarSashController _sidebarSashController;
    private readonly OrthogonalSashHandle _sidebarSashHandle;
    private readonly OrthogonalSashHandle _txSashHandle;
    private MainWindowViewModel? _boundVm;
    private WindowState _lastAnimatedWindowState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        _txSashController = new TxSashController(
            WorkspaceColumnGrid,
            SharedTxDragSplitter,
            SharedTxRestoreEdge,
            SharedTxSashLine,
            SharedTxCard,
            () => _boundVm);
        _sidebarSashController = new SidebarSashController(
            this,
            SidebarDragSplitter,
            SidebarSashLine,
            () => _boundVm);
        _sidebarSashHandle = _sidebarSashController.CreateOrthogonalHandle();
        _txSashHandle = _txSashController.CreateOrthogonalHandle();
        WorkspaceColumnGrid.SizeChanged += OnWorkspaceColumnSizeChanged;
        AddHandler(PointerWheelChangedEvent, OnWindowPointerWheelChangedTunnel, RoutingStrategies.Tunnel);
        PropertyChanged += OnWindowPropertyChanged;
        DataContextChanged += OnMainWindowDataContextChanged;
    }

    private void OnWindowPointerWheelChangedTunnel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)
            || _boundVm is not { CommandPalette.IsOpen: false, ActiveSession.HasTerminal: true } vm)
        {
            return;
        }

        // Only intercept Ctrl+Wheel inside the workspace area so sidebar controls remain unaffected,
        // and let SerialPlotterControl handle its own Ctrl+Wheel 2D waveform zoom.
        if (e.Source is Visual src && (!IsDescendantOf(src, WorkspaceColumnGrid)
            || src.FindAncestorOfType<VirtualTerminalControl>(includeSelf: true) is not null
            || src.FindAncestorOfType<SerialPlotterControl>(includeSelf: true) is not null))
        {
            return;
        }

        var step = e.Delta.Y > 0 ? 1.0 : (e.Delta.Y < 0 ? -1.0 : 0.0);
        if (step != 0)
        {
            vm.AdjustFocusedTerminalFontSize(step);
            e.Handled = true;
        }
    }

    private static bool IsDescendantOf(Visual visual, Visual ancestor)
    {
        for (Visual? cur = visual; cur is not null; cur = cur.GetVisualParent())
        {
            if (ReferenceEquals(cur, ancestor)) return true;
        }

        return false;
    }

    /// <summary>
    /// Finds all orthogonal sashes intersecting <paramref name="windowPos"/> (T-junctions and 4-pane + intersections)
    /// across Sidebar, Shared TX Panel, and all nested multi-pane split dividers inside <see cref="WorkspaceSplitHost"/>.
    /// </summary>
    internal List<OrthogonalSashHandle> FindIntersectingOrthogonalSashes(Point windowPos, bool wantVerticalDrag)
    {
        var results = new List<OrthogonalSashHandle>(2);
        if (wantVerticalDrag)
        {
            if (_txSashHandle.IntersectsWindowPoint(this, windowPos))
            {
                results.Add(_txSashHandle);
            }
        }
        else
        {
            if (_sidebarSashHandle.IntersectsWindowPoint(this, windowPos))
            {
                results.Add(_sidebarSashHandle);
            }
        }

        WorkspaceSplitHost.CollectIntersectingSashes(this, windowPos, wantVerticalDrag, results);
        return results;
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
            SharedHistoryPopoverList.ItemsSource = _boundVm.SendHistory;
        }
        else
        {
            SharedHistoryPopoverList.ItemsSource = null;
        }

        WorkspaceSplitHost.AttachViewModel(_boundVm);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SyncOffScreenMarginPadding();
        UpdateSharedTxMaxHeight();
        _lastAnimatedWindowState = WindowState;
    }

    protected override void OnClosed(EventArgs e)
    {
        WorkspaceColumnGrid.SizeChanged -= OnWorkspaceColumnSizeChanged;
        PropertyChanged -= OnWindowPropertyChanged;
        DataContextChanged -= OnMainWindowDataContextChanged;
        WorkspaceSplitHost.AttachViewModel(null);
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }

        base.OnClosed(e);
    }

    private void OnWorkspaceColumnSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateSharedTxMaxHeight();

    private void UpdateSharedTxMaxHeight()
    {
        if (WorkspaceColumnGrid.Bounds.Height > 180)
        {
            SharedTxCard.MaxHeight = Math.Max(110.0, WorkspaceColumnGrid.Bounds.Height - 130.0);
        }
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
        else if (e.PropertyName == nameof(MainWindowViewModel.IsTxPaneHidden) && _boundVm is { } vm && App.VisualVerification is null)
        {
            if (vm.IsTxPaneHidden)
            {
                var view = WorkspaceSplitHost.FindViewForSession(vm.ActiveSession);
                if (view is not null)
                {
                    Dispatcher.UIThread.Post(() => view.FocusTerminal(), DispatcherPriority.Input);
                }
            }
            else if (!_txSashController.IsDragging && vm.ShowSharedTxPane)
            {
                var targetInput = vm.IsTxPaneCollapsed ? SharedQuickSendBox : SharedSendInputBox;
                Dispatcher.UIThread.Post(() => targetInput.Focus(), DispatcherPriority.Input);
            }
        }
    }

    // Multi-pane split workspace helpers
    public void SetSplitRatio(double ratio, bool animate = false) => WorkspaceSplitHost.SetRootSplitRatio(ratio);
    public void UpdateSplitLayout(double? overrideRatio = null)
    {
        if (overrideRatio.HasValue) WorkspaceSplitHost.SetRootSplitRatio(overrideRatio.Value);
        else WorkspaceSplitHost.RebuildTree();
    }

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

    // Shared workspace TX sash delegation (pointer captured on always-visible WorkspaceColumnGrid)
    private void OnSharedTxSplitterPointerEntered(object? sender, PointerEventArgs e) => _txSashController.OnHandlePointerEntered(sender, e);
    private void OnSharedTxSplitterPointerMoved(object? sender, PointerEventArgs e) => _txSashController.OnHandlePointerMoved(sender, e);
    private void OnSharedTxSplitterPointerExited(object? sender, PointerEventArgs e) => _txSashController.OnHandlePointerExited(sender);
    private void OnSharedTxSplitterPointerPressed(object? sender, PointerPressedEventArgs e) => _txSashController.OnHandlePointerPressed(sender, e);
    private void OnSharedTxSplitterDoubleTapped(object? sender, TappedEventArgs e) => _txSashController.OnHandleDoubleTapped(e);
    private void OnWorkspaceTxPointerMoved(object? sender, PointerEventArgs e) => _txSashController.OnHostPointerMoved(e);
    private void OnWorkspaceTxPointerReleased(object? sender, PointerReleasedEventArgs e) => _txSashController.OnHostPointerReleased(e);
    private void OnWorkspaceTxPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _txSashController.OnHostPointerCaptureLost();

    // Shared TX input & history interactions (always operate on focused ToolbarSession)
    private void OnSharedSendInputKeyDown(object? sender, KeyEventArgs e)
    {
        var active = _boundVm?.ActiveSession;
        if (active is null)
        {
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            active.SendCurrentPayloadCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Up || e.Key == Key.Down)
            && SharedSendInputBox.SelectionStart == SharedSendInputBox.SelectionEnd)
        {
            var text = active.SendText ?? string.Empty;
            var caret = Math.Clamp(SharedSendInputBox.CaretIndex, 0, text.Length);
            var onFirstLine = text.LastIndexOf('\n', Math.Max(0, caret - 1)) < 0 || caret == 0;
            var onLastLine = text.IndexOf('\n', caret) < 0;
            var canRecall = e.Key == Key.Up ? onFirstLine : onLastLine;
            if (canRecall && _boundVm is { } mainVm && mainVm.SendHistory.Count > 0)
            {
                active.RecallHistory(e.Key == Key.Up ? +1 : -1, mainVm.SendHistory);
                SharedSendInputBox.CaretIndex = active.SendText?.Length ?? 0;
                e.Handled = true;
            }
        }
    }

    private void OnSharedQuickSendKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _boundVm?.ActiveSession is { } active)
        {
            active.SendQuickPayloadCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSharedHistoryItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string item } && _boundVm?.ActiveSession is { } active)
        {
            active.SelectHistoryPayloadCommand.Execute(item);
            SharedSendInputBox.Focus();
        }
    }

    private void OnSharedClearHistoryClick(object? sender, RoutedEventArgs e) =>
        _boundVm?.ClearSendHistoryCommand.Execute(null);

    private void OnHistoryBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_boundVm?.ToolbarSession is { IsHistoryPopoverOpen: true } session)
        {
            session.IsHistoryPopoverOpen = false;
        }
    }

    private async void OnSharedCopyTxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.IsNullOrEmpty(SharedSendInputBox.SelectedText)
                ? SharedSendInputBox.Text
                : SharedSendInputBox.SelectedText;
            if (_boundVm is { } mainVm && !string.IsNullOrEmpty(text))
            {
                await mainVm.DialogService.SetClipboardTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            _boundVm?.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
        }
    }

    private async void OnSharedPasteTxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_boundVm is not { ActiveSession: { } active } mainVm) return;
            var text = await mainVm.DialogService.GetClipboardTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                var current = active.SendText ?? string.Empty;
                var start = Math.Clamp(Math.Min(SharedSendInputBox.SelectionStart, SharedSendInputBox.SelectionEnd), 0, current.Length);
                var end = Math.Clamp(Math.Max(SharedSendInputBox.SelectionStart, SharedSendInputBox.SelectionEnd), 0, current.Length);
                active.SendText = string.Concat(current.AsSpan(0, start), text, current.AsSpan(end));
                SharedSendInputBox.CaretIndex = start + text.Length;
                SharedSendInputBox.Focus();
            }
        }
        catch (Exception ex)
        {
            _boundVm?.ShowToast($"粘贴失败: {ex.Message}", ToastKind.Error);
        }
    }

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
            var view = WorkspaceSplitHost.FindViewForSession(vm.ActiveSession);
            if (view is not null)
            {
                await view.SaveRxDisplayAsync();
            }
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
