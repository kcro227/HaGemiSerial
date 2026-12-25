using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;
using HaGemiSerial.App.Views.Sidebar;
using HaGemiSerial.Core.Configuration;

namespace HaGemiSerial.App.Views;

public partial class MainWindow : Window
{
    private readonly TxSashController _txSashController;
    private readonly SidebarSashController _sidebarSashController;
    private readonly TabDragSplitController _titleBarTabDragController;
    private readonly OrthogonalSashHandle _sidebarSashHandle;
    private readonly OrthogonalSashHandle _txSashHandle;
    private readonly Dictionary<SidebarActivity, Control> _sidebarPages = [];
    private MainWindowViewModel? _boundVm;
    private int _lastActivityIndex = -1;
    private bool _titleBarDockDragPressed;
    private bool _titleBarDockDragActive;
    private Point _titleBarDockDragStart;
    private EditorGroupView? _titleBarDockPreviewView;
    private FloatingTabDockPosition? _titleBarDockTargetAnchor;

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
        _titleBarTabDragController = new TabDragSplitController(
            this,
            tab => _boundVm?.FindGroupForTab(tab),
            () => _boundVm,
            () => WorkspaceSplitHost,
            requireWorkspaceBounds: true);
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
        CancelTitleBarDockDrag();
        _titleBarTabDragController.StopAnimation();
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
        SyncSidebarPageDataContexts();
        SyncActiveSidebarPage();
        SyncTitleBarTabColumnWidth();
    }

    internal SettingsView? FindSettingsView()
    {
        if (_boundVm?.ActiveActivity == SidebarActivity.Settings)
        {
            SyncActiveSidebarPage();
        }

        return _sidebarPages.TryGetValue(SidebarActivity.Settings, out var page) ? page as SettingsView : null;
    }

    private void SyncSidebarPageDataContexts()
    {
        if (_sidebarPages.TryGetValue(SidebarActivity.QuickCommands, out var qc))
        {
            qc.DataContext = _boundVm?.QuickCommandsPanel;
        }

        if (_sidebarPages.TryGetValue(SidebarActivity.Protocols, out var proto))
        {
            proto.DataContext = _boundVm?.Protocols;
        }
    }

    private void SyncActiveSidebarPage()
    {
        if (_boundVm is not { ShowSidebar: true } vm)
        {
            return;
        }

        var activity = vm.ActiveActivity;
        if (!_sidebarPages.TryGetValue(activity, out var activePage))
        {
            activePage = CreateSidebarPage(activity, vm);
            _sidebarPages[activity] = activePage;
            SidebarPageHost.Children.Add(activePage);
        }

        foreach (var (key, page) in _sidebarPages)
        {
            var visible = key == activity;
            if (page.IsVisible != visible)
            {
                page.IsVisible = visible;
            }
        }
    }

    private static Control CreateSidebarPage(SidebarActivity activity, MainWindowViewModel vm) => activity switch
    {
        SidebarActivity.Connections => new ConnectionsView(),
        SidebarActivity.QuickCommands => new QuickCommandsView { DataContext = vm.QuickCommandsPanel },
        SidebarActivity.Protocols => new ProtocolsView { DataContext = vm.Protocols },
        SidebarActivity.Files => new FilesView(),
        SidebarActivity.Highlights => new HighlightsView(),
        SidebarActivity.Waveform => new WaveformView(),
        SidebarActivity.Settings => CreateSettingsSidebarPage(vm),
        SidebarActivity.Plugins => new PluginsView(),
        SidebarActivity.Extensions => new ExtensionView(),
        SidebarActivity.About => new AboutView(),
        _ => new ConnectionsView(),
    };

    private static SettingsView CreateSettingsSidebarPage(MainWindowViewModel vm)
    {
        vm.Appearance.EnsureSystemFontsLoaded();
        return new SettingsView { Name = "SettingsSidebarView" };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SyncOffScreenMarginPadding();
        UpdateSharedTxMaxHeight();
        SyncTitleBarTabColumnWidth();
        if (_boundVm?.ShowTitleBarTabs == true)
        {
            ScheduleScrollActiveTitleBarTabIntoView();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelTitleBarDockDrag();
        _titleBarTabDragController.StopAnimation();
        RemoveHandler(PointerWheelChangedEvent, OnWindowPointerWheelChangedTunnel);
        WorkspaceColumnGrid.SizeChanged -= OnWorkspaceColumnSizeChanged;
        PropertyChanged -= OnWindowPropertyChanged;
        DataContextChanged -= OnMainWindowDataContextChanged;
        WorkspaceSplitHost.AttachViewModel(null);
        _sidebarPages.Clear();
        SidebarPageHost.Children.Clear();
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
        if (e.PropertyName is nameof(MainWindowViewModel.ShowSidebar) or nameof(MainWindowViewModel.ActiveActivity))
        {
            SyncActiveSidebarPage();
        }

        if (e.PropertyName is nameof(MainWindowViewModel.ShowSidebar) && _boundVm?.ShowSidebar == true && App.VisualVerification is null)
        {
            SidebarCard.Opacity = 0.0;
            SidebarCard.RenderTransform = TransformOperations.Parse("translateX(-16px) scale(0.985)");
            Dispatcher.UIThread.Post(() =>
            {
                SidebarCard.Opacity = 1.0;
                SidebarCard.RenderTransform = TransformOperations.Parse("translateX(0px) scale(1)");
            }, DispatcherPriority.Render);
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ActiveActivity) or nameof(MainWindowViewModel.ActiveActivityIndex) && _boundVm?.ShowSidebar == true && App.VisualVerification is null)
        {
            var nextIdx = _boundVm.ActiveActivityIndex;
            var offsetY = _lastActivityIndex >= 0 && nextIdx < _lastActivityIndex ? -10 : 10;
            _lastActivityIndex = nextIdx;
            SidebarContentHost.Opacity = 0.32;
            SidebarContentHost.RenderTransform = TransformOperations.Parse($"translateY({offsetY}px)");
            Dispatcher.UIThread.Post(() =>
            {
                SidebarContentHost.Opacity = 1.0;
                SidebarContentHost.RenderTransform = TransformOperations.Parse("translateY(0px)");
            }, DispatcherPriority.Render);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.ShowSharedTxPane) && _boundVm?.ShowSharedTxPane == true && !_txSashController.IsDragging && App.VisualVerification is null)
        {
            SharedTxCard.Opacity = 0.0;
            SharedTxCard.RenderTransform = TransformOperations.Parse("translateY(14px)");
            Dispatcher.UIThread.Post(() =>
            {
                SharedTxCard.Opacity = 1.0;
                SharedTxCard.RenderTransform = TransformOperations.Parse("translateY(0px)");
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
        else if (e.PropertyName == nameof(MainWindowViewModel.ShowTitleBarTabs))
        {
            SyncTitleBarTabColumnWidth();
            if (_boundVm?.ShowTitleBarTabs == true)
            {
                ScheduleScrollActiveTitleBarTabIntoView();
            }
            else
            {
                _titleBarTabDragController.StopAnimation();
            }
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.FocusedActiveTab) && _boundVm?.ShowTitleBarTabs == true)
        {
            ScheduleScrollActiveTitleBarTabIntoView();
        }
    }

    private void SyncTitleBarTabColumnWidth()
    {
        if (TitleBarWorkspaceGrid.ColumnDefinitions.Count > 0)
        {
            TitleBarWorkspaceGrid.ColumnDefinitions[0].MinWidth = _boundVm?.ShowTitleBarTabs == true ? 120.0 : 0.0;
        }
    }

    private void ScheduleScrollActiveTitleBarTabIntoView()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_boundVm is not { ShowTitleBarTabs: true, FocusedActiveTab: { } activeTab })
            {
                return;
            }

            if (TitleBarTabScrollViewer.Extent.Width <= TitleBarTabScrollViewer.Viewport.Width + 0.5)
            {
                return;
            }

            foreach (var border in TitleBarTabGroups.GetVisualDescendants().OfType<Border>())
            {
                if (border.Classes.Contains("titlebar-tab") && ReferenceEquals(border.DataContext, activeTab))
                {
                    border.BringIntoView();
                    break;
                }
            }
        }, DispatcherPriority.Loaded);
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
                _boundVm.SetWindowMinimized(WindowState == WindowState.Minimized);
            }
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

    private static bool IsInsideInteractiveTitleBarControl(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button or TextBox or ComboBox or CheckBox) return true;
            if (visual is Border border && (border.Classes.Contains("titlebar-tab") || border.Classes.Contains("titlebar-dock-handle"))) return true;
        }

        return false;
    }

    internal bool IsWindowPointInTitleBarDockZone(Point pointInWindow)
    {
        if (_boundVm is not { UseFloatingTabs: true, IsFocusMode: false })
        {
            return false;
        }

        var barH = TitleBarHost.Bounds.Height > 0 ? TitleBarHost.Bounds.Height : 38.0;
        return pointInWindow.Y <= barH + 18.0;
    }

    internal void SetTitleBarDockPreview(bool visible)
    {
        if (visible)
        {
            TitleBarDockDropPreview.IsVisible = true;
            TitleBarDockDropPreview.Opacity = 1.0;
            TitleBarDockDropPreview.RenderTransform = TransformOperations.Parse("scale(1)");
        }
        else
        {
            TitleBarDockDropPreview.Opacity = 0.0;
            TitleBarDockDropPreview.RenderTransform = TransformOperations.Parse("scale(0.95)");
            TitleBarDockDropPreview.IsVisible = false;
        }
    }

    private void OnTitleBarDockHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_boundVm is not { UseFloatingTabs: true, IsFocusMode: false } vm
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            CancelTitleBarDockDrag();
            var target = FindFocusedTitleBarHostedGroup(vm);
            target?.SetFloatingTabDock(FloatingTabDockPosition.TopRight);
            e.Handled = true;
            return;
        }

        _titleBarDockDragPressed = true;
        _titleBarDockDragActive = false;
        _titleBarDockDragStart = e.GetPosition(this);
        _titleBarDockTargetAnchor = null;
        e.Pointer.Capture(TitleBarDockHandle);
        e.Handled = true;
    }

    private void OnTitleBarDockHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_titleBarDockDragPressed || _boundVm is not { UseFloatingTabs: true, IsFocusMode: false } vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Pointer.Capture(null);
            CancelTitleBarDockDrag();
            return;
        }

        var pos = e.GetPosition(this);
        if (!_titleBarDockDragActive)
        {
            if (Math.Abs(pos.X - _titleBarDockDragStart.X) < 6.0 && Math.Abs(pos.Y - _titleBarDockDragStart.Y) < 6.0)
            {
                return;
            }

            _titleBarDockDragActive = true;
        }

        if (IsWindowPointInTitleBarDockZone(pos))
        {
            ClearTitleBarDockPanePreview();
            SetTitleBarDockPreview(true);
            _titleBarDockTargetAnchor = FloatingTabDockPosition.TitleBar;
            e.Handled = true;
            return;
        }

        SetTitleBarDockPreview(false);
        var hostGroup = FindFocusedTitleBarHostedGroup(vm);
        var targetView = WorkspaceSplitHost.FindViewAtWindowPoint(this, pos)
            ?? WorkspaceSplitHost.FindViewForGroup(hostGroup);
        if (!ReferenceEquals(_titleBarDockPreviewView, targetView))
        {
            _titleBarDockPreviewView?.ClearExternalDockPreview();
            _titleBarDockPreviewView = targetView;
        }

        _titleBarDockTargetAnchor = targetView?.ShowExternalDockPreview(this, pos);
        e.Handled = true;
    }

    private void OnTitleBarDockHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_titleBarDockDragPressed)
        {
            return;
        }

        var wasDragging = _titleBarDockDragActive;
        var anchor = _titleBarDockTargetAnchor;
        var previewGroup = _titleBarDockPreviewView?.DataContext as EditorGroupViewModel;
        _titleBarDockDragPressed = false;
        e.Pointer.Capture(null);
        CancelTitleBarDockDrag();

        if (wasDragging && anchor is { } dock && _boundVm is { UseFloatingTabs: true, IsFocusMode: false } vm)
        {
            var group = previewGroup is { IsHostedInWindowTitleBar: true } ? previewGroup : FindFocusedTitleBarHostedGroup(vm);
            group?.SetFloatingTabDock(dock);
            e.Handled = true;
        }
    }

    private void OnTitleBarDockHandlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        CancelTitleBarDockDrag();

    private void CancelTitleBarDockDrag()
    {
        _titleBarDockDragPressed = false;
        _titleBarDockDragActive = false;
        _titleBarDockTargetAnchor = null;
        SetTitleBarDockPreview(false);
        ClearTitleBarDockPanePreview();
    }

    private void ClearTitleBarDockPanePreview()
    {
        _titleBarDockPreviewView?.ClearExternalDockPreview();
        _titleBarDockPreviewView = null;
    }

    private static EditorGroupViewModel? FindFocusedTitleBarHostedGroup(MainWindowViewModel vm) =>
        vm.FocusedGroup.IsVisibleInTitleBarTabs
            ? vm.FocusedGroup
            : vm.EditorGroups.FirstOrDefault(g => g.IsVisibleInTitleBarTabs);

    private void OnTitleBarTabSetDockClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag, DataContext: WorkspaceDocumentViewModel tab }
            && Enum.TryParse<FloatingTabDockPosition>(tag, out var dock))
        {
            _boundVm?.SetWorkspaceTabDock(tab, dock);
        }
    }

    private void OnTitleBarHostSetDockClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag }
            && Enum.TryParse<FloatingTabDockPosition>(tag, out var dock)
            && _boundVm is { } vm)
        {
            var group = FindFocusedTitleBarHostedGroup(vm) ?? vm.FocusedGroup;
            group.SetFloatingTabDock(dock);
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsInsideInteractiveTitleBarControl(e.Source))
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

    // Focus-mode title-bar tab interactions (select, middle-click close, drag-to-split, horizontal wheel scroll)
    private void OnTitleBarTabScrollWheel(object? sender, PointerWheelEventArgs e)
    {
        if (TitleBarTabScrollViewer.Extent.Width <= TitleBarTabScrollViewer.Viewport.Width + 0.5)
        {
            return;
        }

        var delta = Math.Abs(e.Delta.X) > 0.01 ? -e.Delta.X : -e.Delta.Y;
        if (Math.Abs(delta) > 0.001)
        {
            var maxOffset = Math.Max(0.0, TitleBarTabScrollViewer.Extent.Width - TitleBarTabScrollViewer.Viewport.Width);
            var nextX = Math.Clamp(TitleBarTabScrollViewer.Offset.X + delta * 48.0, 0.0, maxOffset);
            TitleBarTabScrollViewer.Offset = new Vector(nextX, TitleBarTabScrollViewer.Offset.Y);
            e.Handled = true;
        }
    }

    private void OnTitleBarTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed
            && sender is Border { DataContext: WorkspaceDocumentViewModel middleTab })
        {
            _boundVm?.CloseWorkspaceTab(middleTab);
            e.Handled = true;
            return;
        }

        _titleBarTabDragController.OnTabPointerPressed(sender, e);
    }

    private void OnTitleBarTabPointerMoved(object? sender, PointerEventArgs e) =>
        _titleBarTabDragController.OnTabPointerMoved(sender, e);

    private void OnTitleBarTabPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        _titleBarTabDragController.OnTabPointerReleased(e);

    private void OnTitleBarTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _titleBarTabDragController.OnTabPointerCaptureLost();

    private void OnTitleBarTabCloseClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkspaceDocumentViewModel tab })
        {
            e.Handled = true;
            _boundVm?.CloseWorkspaceTab(tab);
        }
    }

    private async void OnTitleBarTabToggleConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: SessionDocumentViewModel session })
        {
            try
            {
                await session.ToggleConnectionCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                _boundVm?.ShowToast($"串口操作失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private void OnTitleBarTabSplitRightClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: WorkspaceDocumentViewModel tab })
        {
            _boundVm?.SplitWorkspaceTab(tab, SplitDropDirection.Right);
        }
    }

    private void OnTitleBarTabSplitDownClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: WorkspaceDocumentViewModel tab })
        {
            _boundVm?.SplitWorkspaceTab(tab, SplitDropDirection.Bottom);
        }
    }

    private void OnTitleBarTabMergePaneClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: WorkspaceDocumentViewModel tab })
        {
            _boundVm?.MergeWorkspaceTabPaneAway(tab);
        }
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
