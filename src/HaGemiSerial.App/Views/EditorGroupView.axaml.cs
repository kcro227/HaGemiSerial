using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView : UserControl
{
    private EditorGroupViewModel? _groupVm;
    private SessionDocumentViewModel? _activeSession;
    private WaveformDocumentViewModel? _activeWaveform;
    private bool _updatingScrollBar;
    internal bool IsReparenting { get; set; }

    private readonly TabDragSplitController _tabDragController;

    private MainWindowViewModel? MainVm => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    public EditorGroupView()
    {
        InitializeComponent();
        _tabDragController = new TabDragSplitController(
            this,
            () => _groupVm,
            () => MainVm);
        // Tunnel PointerPressed + GotFocus so clicking ANY child (VirtualTerminalControl, SerialPlotterControl,
        // ScrollBar, ComboBox, Button, etc.) immediately activates this split pane as the focused target!
        AddHandler(PointerPressedEvent, OnPanePointerPressedTunnel, RoutingStrategies.Tunnel);
        GotFocus += OnPaneGotFocus;
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnPaneSizeChanged;
        PaneTabBar.SizeChanged += OnFloatingDependencySizeChanged;
        FindBarHost.SizeChanged += OnFloatingDependencySizeChanged;
        PrimaryChannelHeader.SizeChanged += OnFloatingDependencySizeChanged;
        WaveformCursorBar.SizeChanged += OnFloatingDependencySizeChanged;
        TerminalControl.ViewportChanged += OnTerminalViewportChanged;
        TerminalControl.FontSizeZoomed += OnTerminalFontZoomed;
        TerminalControl.TextCopied += OnTerminalTextCopied;
        TerminalControl.TerminalInputBytes += OnTerminalInputBytes;
        TerminalControl.TerminalPasteRequested += OnPasteRequested;
        TerminalControl.SelectionSummaryChanged += OnTerminalSelectionSummaryChanged;
        TerminalControl.SelectionDraggingChanged += OnTerminalSelectionDraggingChanged;
        TerminalControl.GotFocus += OnPrimaryTerminalFocused;
        TerminalControl.AddHandler(PointerPressedEvent, OnPrimaryTerminalPointerPressed, RoutingStrategies.Tunnel);
        PlotterControl.ViewportChanged += OnPlotterViewportChanged;
        PlotterControl.ChannelLegendClicked += OnPlotterChannelLegendClicked;
        PlotterControl.CursorReadoutChanged += OnPlotterCursorReadoutChanged;
    }

    public void FocusTerminal() => TerminalControl.Focus();

    public void ResetTerminalFontSize()
    {
        if (MainVm is { } mainVm)
        {
            mainVm.ResetTerminalFontSize();
        }
        else if (_activeSession is not null)
        {
            _activeSession.TerminalFontSizeOverride = null;
            ApplyTerminalTheme();
        }
        else
        {
            TerminalControl.ResetFontSize(13.0);
        }
    }

    public async Task SaveRxDisplayAsync()
    {
        if (MainVm is not { } mainVm || _activeSession is not { HasTerminal: true, SelectedPort: { } port })
        {
            return;
        }

        var path = await mainVm.DialogService.PickSaveFileAsync(
            "保存接收区显示内容",
            $"{port.PortName}_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            "txt");
        if (string.IsNullOrEmpty(path)) return;

        var text = await TerminalControl.ExportDisplayTextAsync();
        await File.WriteAllTextAsync(path, text);
        mainVm.ShowToast($"已保存显示内容至 {Path.GetFileName(path)}");
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_groupVm is not null)
        {
            _groupVm.PropertyChanged -= OnGroupPropertyChanged;
        }

        _groupVm = DataContext as EditorGroupViewModel;
        if (_groupVm is not null)
        {
            _groupVm.PropertyChanged += OnGroupPropertyChanged;
        }

        AttachActiveDocument(_groupVm?.ActiveTab);
        UpdateFloatingTabBarLayout();
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorGroupViewModel.ActiveTab) && _groupVm is not null)
        {
            AttachActiveDocument(_groupVm.ActiveTab);
        }
        else if (e.PropertyName is nameof(EditorGroupViewModel.IsFloatingTabBar)
                 or nameof(EditorGroupViewModel.ShowTabBar)
                 or nameof(EditorGroupViewModel.IsActiveTabWaveform)
                 or nameof(EditorGroupViewModel.IsActiveTabDraft)
                 or nameof(EditorGroupViewModel.IsActiveTabTerminal))
        {
            UpdateFloatingTabBarLayout();
        }
    }

    private void OnPaneSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateFloatingTabBarLayout();
    private void OnFloatingDependencySizeChanged(object? sender, SizeChangedEventArgs e) => UpdateFloatingTabBarLayout();

    private void UpdateFloatingTabBarLayout()
    {
        if (_groupVm?.IsFloatingTabBar != true)
        {
            PaneTabBar.ClearValue(MarginProperty);
            if (!double.IsPositiveInfinity(PaneTabBar.MaxWidth))
            {
                PaneTabBar.MaxWidth = double.PositiveInfinity;
            }
            if (PlotterControl.TopRightLegendInset != 0)
            {
                PlotterControl.TopRightLegendInset = 0;
            }
            return;
        }

        var isWaveform = _groupVm.IsActiveTabWaveform;
        if (Bounds.Width > 0)
        {
            var nextMaxW = isWaveform
                ? Math.Max(110.0, Math.Min(Bounds.Width - 28.0, Bounds.Width * 0.65))
                : Math.Max(140.0, Math.Min(Bounds.Width - 36.0, Bounds.Width * 0.76));
            if (double.IsInfinity(PaneTabBar.MaxWidth) || Math.Abs(PaneTabBar.MaxWidth - nextMaxW) >= 0.5)
            {
                PaneTabBar.MaxWidth = nextMaxW;
            }
        }

        double top;
        double right;
        if (isWaveform)
        {
            // Place the 24px floating pill squarely inside SerialPlotterControl's 26px PadTop legend strip,
            // dynamically below BOTH WaveformHeaderBar and multi-line WaveformCursorBar (zero button overlap).
            var headerH = WaveformHeaderBar.Bounds.Height > 0 ? WaveformHeaderBar.Bounds.Height : 34.0;
            var showCursorBar = _activeWaveform?.ShowCursorReadoutBar == true;
            var cursorH = showCursorBar
                ? (WaveformCursorBar.Bounds.Height > 0 ? WaveformCursorBar.Bounds.Height : 36.0)
                : 0.0;
            top = 1.0 + headerH + cursorH + 1.0;
            right = 10.0;

            var nextInset = _groupVm.ShowTabBar
                ? (PaneTabBar.Bounds.Width > 0 ? PaneTabBar.Bounds.Width + 16.0 : 120.0)
                : 0.0;
            if (Math.Abs(PlotterControl.TopRightLegendInset - nextInset) >= 0.5)
            {
                PlotterControl.TopRightLegendInset = nextInset;
            }
        }
        else if (_groupVm.IsActiveTabDraft)
        {
            top = 8.0;
            right = 12.0;
            if (PlotterControl.TopRightLegendInset != 0)
            {
                PlotterControl.TopRightLegendInset = 0;
            }
        }
        else
        {
            // Dynamically clear FindBar and #1/#2 SplitChannel headers at any UI font size or DPI scaling.
            var findH = _activeSession?.IsFindBarOpen == true
                ? (FindBarHost.Bounds.Height > 0 ? FindBarHost.Bounds.Height : 40.0)
                : 0.0;
            var channelH = _activeSession?.ShowSplitChannels == true
                ? (PrimaryChannelHeader.Bounds.Height > 0 ? PrimaryChannelHeader.Bounds.Height : 28.0)
                : 0.0;
            top = 1.0 + findH + channelH + 6.0;
            right = 18.0;
            if (PlotterControl.TopRightLegendInset != 0)
            {
                PlotterControl.TopRightLegendInset = 0;
            }
        }

        if (Bounds.Height > 0)
        {
            top = Math.Min(top, Math.Max(6.0, Bounds.Height - 28.0));
        }

        var nextMargin = new Thickness(0, Math.Round(top), right, 0);
        if (!PaneTabBar.Margin.Equals(nextMargin))
        {
            PaneTabBar.Margin = nextMargin;
        }
    }

    private void OnTerminalSelectionDraggingChanged(object? sender, bool isDragging) =>
        PaneTabBar.Classes.Set("selecting-ghost", isDragging);

    private void AttachActiveDocument(WorkspaceDocumentViewModel? doc)
    {
        PaneTabBar.Classes.Set("selecting-ghost", false);
        AttachActiveSession(doc as SessionDocumentViewModel);
        AttachActiveWaveform(doc as WaveformDocumentViewModel);
        UpdateFloatingTabBarLayout();
    }

    private void AttachActiveSession(SessionDocumentViewModel? session)
    {
        if (ReferenceEquals(_activeSession, session))
        {
            return;
        }

        if (_activeSession is not null)
        {
            _activeSession.PropertyChanged -= OnSessionPropertyChanged;
            _activeSession.RequestJumpToBottom -= OnVmJumpToBottom;
            _activeSession.RequestTerminalRefresh -= OnVmTerminalRefresh;
            _activeSession.RequestFocusFindBox -= OnVmFocusFindBox;
            _activeSession.RequestSearch -= OnVmSearch;
            _activeSession.RequestNavigateSearch -= OnVmNavigateSearch;
            _activeSession.ChannelLayoutChanged -= OnVmChannelLayoutChanged;
        }

        _activeSession = session;
        if (_activeSession is null)
        {
            ClearExtraChannelPanes();
            TerminalControl.SetChannelRouteFilter(null, -1);
            TerminalControl.Attach(null, null, interactive: false);
            return;
        }

        _activeSession.PropertyChanged += OnSessionPropertyChanged;
        _activeSession.RequestJumpToBottom += OnVmJumpToBottom;
        _activeSession.RequestTerminalRefresh += OnVmTerminalRefresh;
        _activeSession.RequestFocusFindBox += OnVmFocusFindBox;
        _activeSession.RequestSearch += OnVmSearch;
        _activeSession.RequestNavigateSearch += OnVmNavigateSearch;
        _activeSession.ChannelLayoutChanged += OnVmChannelLayoutChanged;

        if (_activeSession.HasTerminal)
        {
            AttachTerminal(_activeSession);
        }
        else
        {
            TerminalControl.SetChannelRouteFilter(null, -1);
            TerminalControl.Attach(null, null, interactive: false);
        }

        SyncTerminalFlags();
        ApplyTerminalTheme();
        RebuildChannelSplitLayout();
        RequestTerminalFocus();
    }

    private void AttachTerminal(SessionDocumentViewModel session) =>
        TerminalControl.Attach(session.RingBuffer, session.HighlightEngine, session.Session.TerminalScreen, session.IsTerminalMode);

    private void RequestTerminalFocus()
    {
        if (_activeSession is not { IsTerminalMode: true } target) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_activeSession, target) && target.IsTerminalMode && !target.IsFindBarOpen
                && _groupVm?.IsFocusedGroup == true && MainVm is { IsCommandPaletteOpen: false } vm
                && ReferenceEquals(vm.ActiveSession, target) && TerminalControl.IsEffectivelyVisible)
            {
                TerminalControl.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void AttachActiveWaveform(WaveformDocumentViewModel? waveform)
    {
        if (ReferenceEquals(_activeWaveform, waveform))
        {
            return;
        }

        if (_activeWaveform is not null)
        {
            _activeWaveform.PropertyChanged -= OnWaveformPropertyChanged;
            _activeWaveform.RequestPlotRefresh -= OnWaveformPlotRefresh;
            _activeWaveform.RequestResetView -= OnWaveformResetView;
            _activeWaveform.RequestFollowLatest -= OnWaveformFollowLatest;
            _activeWaveform.RequestResetCursors -= OnWaveformResetCursors;
            _activeWaveform.RequestZoomX -= OnWaveformZoomX;
        }

        _activeWaveform = waveform;
        if (_activeWaveform is null)
        {
            PlotterControl.Attach(null);
            return;
        }

        _activeWaveform.PropertyChanged += OnWaveformPropertyChanged;
        _activeWaveform.RequestPlotRefresh += OnWaveformPlotRefresh;
        _activeWaveform.RequestResetView += OnWaveformResetView;
        _activeWaveform.RequestFollowLatest += OnWaveformFollowLatest;
        _activeWaveform.RequestResetCursors += OnWaveformResetCursors;
        _activeWaveform.RequestZoomX += OnWaveformZoomX;
        if (MainVm is { } mainVm)
        {
            _activeWaveform.UpdateTheme(mainVm.CurrentSettings.IsDarkTheme);
        }
        _activeWaveform.RefreshStatsTick();
        PlotterControl.Attach(_activeWaveform.PlotData);
        PlotterControl.Refresh(force: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeService.ThemeUpdated -= OnThemeUpdated;
        ThemeService.ThemeUpdated += OnThemeUpdated;
        if (_groupVm is null && DataContext is EditorGroupViewModel group)
        {
            _groupVm = group;
            _groupVm.PropertyChanged += OnGroupPropertyChanged;
            AttachActiveDocument(_groupVm.ActiveTab);
        }

        ApplyTerminalTheme();
        UpdateFloatingTabBarLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (IsReparenting)
        {
            base.OnDetachedFromVisualTree(e);
            return;
        }

        PaneTabBar.Classes.Set("selecting-ghost", false);
        _tabDragController.StopAnimation();
        ThemeService.ThemeUpdated -= OnThemeUpdated;
        if (_groupVm is not null)
        {
            _groupVm.PropertyChanged -= OnGroupPropertyChanged;
            _groupVm = null;
        }

        AttachActiveDocument(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeUpdated(object? sender, EventArgs e) => ApplyTerminalTheme();

    private void ApplyTerminalTheme()
    {
        if (MainVm is { } mainVm)
        {
            var s = mainVm.CurrentSettings;
            _activeSession?.UpdatePrimaryChannelFontSizeBadge(s.TerminalFontSize);
            TerminalControl.ApplyStyle(
                s.TerminalFontFamily,
                _activeSession?.ResolveTerminalFontSize(s.TerminalFontSize) ?? s.TerminalFontSize,
                ThemeService.ResolveEditorBackgroundHex(s),
                s.RxColorHex,
                s.TxColorHex,
                s.SysColorHex,
                s.IsDarkTheme,
                s.TimestampColorHex,
                s.RxMarkColorHex,
                s.TxMarkColorHex);
            TerminalControl.ApplyDisplayOptions(
                s.EncodingName,
                s.EnableAnsiColors,
                _activeSession?.ShowTimestamp ?? s.ShowTimestamp,
                s.TimestampFormat,
                s.TimestampCustomTemplate,
                s.ShowGapMarker,
                s.FilterOnlyMatching,
                s.ShowTxInRx,
                s.TxMark,
                s.RxMark,
                s.ShowDeltaTime,
                s.WordWrap,
                s.ShowFramingReason);
            ApplyExtraChannelTheme();
            _activeWaveform?.UpdateTheme(s.IsDarkTheme);
        }
    }

    private void SyncTerminalFlags()
    {
        if (_activeSession is null)
        {
            return;
        }

        TerminalControl.IsHexMode = _activeSession.IsHexDisplay;
        TerminalControl.ShowTimestamp = _activeSession.ShowTimestamp;
        TerminalControl.IsLineMode = _activeSession.IsLineMode;
        TerminalControl.IsInteractiveTerminalMode = _activeSession.IsTerminalMode;
        TerminalControl.IsPaused = _activeSession.IsPaused;
        SyncExtraChannelFlags();
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_activeSession is null)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(SessionDocumentViewModel.HasTerminal) when _activeSession.HasTerminal:
                AttachTerminal(_activeSession);
                RebuildChannelSplitLayout();
                break;
            case nameof(SessionDocumentViewModel.IsHexDisplay):
                TerminalControl.IsHexMode = _activeSession.IsHexDisplay;
                SyncExtraChannelFlags();
                break;
            case nameof(SessionDocumentViewModel.ShowTimestamp):
                TerminalControl.ShowTimestamp = _activeSession.ShowTimestamp;
                SyncExtraChannelFlags();
                break;
            case nameof(SessionDocumentViewModel.IsLineMode):
                TerminalControl.IsLineMode = _activeSession.IsLineMode;
                SyncExtraChannelFlags();
                break;
            case nameof(SessionDocumentViewModel.IsTerminalMode):
                TerminalControl.IsInteractiveTerminalMode = _activeSession.IsTerminalMode;
                RebuildChannelSplitLayout();
                RequestTerminalFocus();
                break;
            case nameof(SessionDocumentViewModel.TerminalLocalEcho):
                RequestTerminalFocus();
                break;
            case nameof(SessionDocumentViewModel.IsPaused):
                TerminalControl.IsPaused = _activeSession.IsPaused;
                SyncExtraChannelFlags();
                break;
            case nameof(SessionDocumentViewModel.TerminalFontSizeOverride):
                ApplyTerminalTheme();
                break;
            case nameof(SessionDocumentViewModel.IsFindBarOpen):
            case nameof(SessionDocumentViewModel.ShowSplitChannels):
                UpdateFloatingTabBarLayout();
                break;
        }
    }

    private void OnWaveformPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WaveformDocumentViewModel.ShowCursorReadoutBar)
            or nameof(WaveformDocumentViewModel.ShowCursors))
        {
            UpdateFloatingTabBarLayout();
        }
    }

    private void OnPanePointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (_groupVm is not null && MainVm is { } mainVm)
        {
            mainVm.FocusEditorGroup(_groupVm);
        }
    }

    private void OnPaneGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_groupVm is not null && MainVm is { } mainVm)
        {
            mainVm.FocusEditorGroup(_groupVm);
        }
    }

    private void OnVmJumpToBottom(object? sender, EventArgs e) => TerminalControl.JumpToBottom();
    private void OnVmTerminalRefresh(object? sender, EventArgs e)
    {
        TerminalControl.RefreshFromBuffer();
        RefreshExtraChannelPanes();
    }
    private void OnWaveformPlotRefresh(object? sender, EventArgs e) => PlotterControl.Refresh();
    private void OnWaveformResetView(object? sender, EventArgs e) => PlotterControl.ResetView();
    private void OnWaveformFollowLatest(object? sender, EventArgs e) => PlotterControl.FollowLatest();
    private void OnWaveformResetCursors(object? sender, EventArgs e) => PlotterControl.ResetCursors();
    private void OnWaveformZoomX(object? sender, double factor) => PlotterControl.ZoomAt(0.5, 0.5, factor, zoomX: true, zoomY: false);

    private void OnPlotterViewportChanged(object? sender, PlotViewportState state) =>
        _activeWaveform?.UpdateViewportState(state);

    private void OnPlotterChannelLegendClicked(object? sender, (int ChannelIndex, bool Solo) args)
    {
        if (_activeWaveform is null) return;
        if (args.Solo) _activeWaveform.SoloChannelByIndex(args.ChannelIndex);
        else _activeWaveform.ToggleChannelByIndex(args.ChannelIndex);
    }

    private void OnPlotterCursorReadoutChanged(object? sender, PlotCursorReadout? readout) =>
        _activeWaveform?.UpdateCursorReadout(readout);

    private void OnWaveformChannelToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WaveformChannelStatItem ch })
        {
            _activeWaveform?.ToggleChannelVisibility(ch.Name);
        }
    }

    private void OnWaveformChannelSoloClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WaveformChannelStatItem ch })
        {
            _activeWaveform?.SoloChannel(ch.Name);
        }
    }

    private void OnWaveformHeaderSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Border header)
        {
            header.Classes.Set("compact-wf", e.NewSize.Width < 700.0);
        }

        UpdateFloatingTabBarLayout();
    }

    private void OnWaveformExportAllCsvClick(object? sender, RoutedEventArgs e) =>
        _ = ExportWaveformCsvAsync(visibleRangeOnly: false);

    private void OnWaveformExportVisibleCsvClick(object? sender, RoutedEventArgs e) =>
        _ = ExportWaveformCsvAsync(visibleRangeOnly: true);

    private async Task ExportWaveformCsvAsync(bool visibleRangeOnly)
    {
        if (_activeWaveform is not { } wf || MainVm is not { } mainVm)
        {
            return;
        }

        if (wf.PlotData.MaxSampleCount == 0)
        {
            mainVm.ShowToast(LocalizationService.IsChinese ? "暂无可导出的波形数据" : "No waveform data to export", ToastKind.Warn);
            return;
        }

        try
        {
            var suffix = visibleRangeOnly ? "visible" : "all";
            var path = await mainVm.DialogService.PickSaveFileAsync(
                LocalizationService.IsChinese ? "导出波形数据 (CSV)" : "Export Waveform Data (CSV)",
                $"waveform_{wf.InstanceNumber}_{suffix}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                "csv");
            if (string.IsNullOrEmpty(path)) return;

            var (start, end, hiddenMask) = wf.CaptureExportRange(visibleRangeOnly);
            var csv = await Task.Run(() => wf.PlotData.ExportCsv(start, end, hiddenMask));
            if (string.IsNullOrEmpty(csv))
            {
                mainVm.ShowToast(LocalizationService.IsChinese ? "暂无可导出的波形数据" : "No waveform data to export", ToastKind.Warn);
                return;
            }

            await File.WriteAllTextAsync(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            mainVm.ShowToast(LocalizationService.IsChinese
                ? $"已导出波形 CSV：{Path.GetFileName(path)}"
                : $"Exported waveform CSV: {Path.GetFileName(path)}", ToastKind.Success);
        }
        catch (Exception ex)
        {
            mainVm.ShowToast(LocalizationService.IsChinese
                ? $"导出 CSV 失败: {ex.Message}"
                : $"CSV export failed: {ex.Message}", ToastKind.Error);
        }
    }

    private async void OnWaveformExportPngClick(object? sender, RoutedEventArgs e)
    {
        if (_activeWaveform is not { } wf || MainVm is not { } mainVm)
        {
            return;
        }

        try
        {
            var bounds = PlotterCanvasHost.Bounds;
            if (bounds.Width < 20 || bounds.Height < 20)
            {
                mainVm.ShowToast(LocalizationService.IsChinese ? "波形画布尺寸无效，无法导出截图" : "Waveform canvas is too small to export", ToastKind.Warn);
                return;
            }

            var path = await mainVm.DialogService.PickSaveFileAsync(
                LocalizationService.IsChinese ? "导出波形截图 (PNG)" : "Export Waveform Snapshot (PNG)",
                $"waveform_{wf.InstanceNumber}_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                "png");
            if (string.IsNullOrEmpty(path)) return;

            var scale = Math.Clamp(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0, 1.5, 2.0);
            var pixelWidth = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            var pixelHeight = Math.Max(1, (int)Math.Round(bounds.Height * scale));
            using var bitmap = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight), new Vector(96.0 * scale, 96.0 * scale));
            bitmap.Render(PlotterCanvasHost);
            bitmap.Save(path, PngBitmapEncoderOptions.Default);

            mainVm.ShowToast(LocalizationService.IsChinese
                ? $"已导出波形截图：{Path.GetFileName(path)}"
                : $"Exported waveform PNG: {Path.GetFileName(path)}", ToastKind.Success);
        }
        catch (Exception ex)
        {
            mainVm.ShowToast(LocalizationService.IsChinese
                ? $"导出 PNG 失败: {ex.Message}"
                : $"PNG export failed: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnWaveformConfigureClick(object? sender, RoutedEventArgs e)
    {
        if (MainVm is not { } mainVm)
        {
            return;
        }

        if (_activeWaveform is not null)
        {
            mainVm.ActivateWaveform(_activeWaveform);
        }

        mainVm.ActiveActivity = SidebarActivity.Waveform;
        mainVm.IsLeftDrawerOpen = true;
    }

    private async void OnTabToggleConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: SessionDocumentViewModel session })
        {
            try
            {
                await session.ToggleConnectionCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                MainVm?.ShowToast($"串口操作失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private void OnVmFocusFindBox(object? sender, EventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private async void OnVmSearch(object? sender, (string Query, bool Forward) args)
    {
        var targetSession = _activeSession;
        if (targetSession is null)
        {
            return;
        }

        try
        {
            var (count, current, cancelled) = await TerminalControl.SearchAsync(args.Query, args.Forward);
            if (!cancelled && ReferenceEquals(targetSession, _activeSession))
            {
                targetSession.SearchMatchBadge = count > 0 ? $"{current}/{count}" : (string.IsNullOrWhiteSpace(args.Query) ? "—" : "0/0");
            }
        }
        catch
        {
            // Ignore superseded/canceled search
        }
    }

    private void OnVmNavigateSearch(object? sender, bool next)
    {
        var (count, current) = TerminalControl.NavigateSearch(next);
        if (_activeSession is not null)
        {
            _activeSession.SearchMatchBadge = count > 0 ? $"{current}/{count}" : "—";
        }
    }

    private async void OnTerminalInputBytes(object? sender, byte[] bytes)
    {
        try
        {
            if (_activeSession is { IsTerminalMode: true } target && ReferenceEquals(MainVm?.ActiveSession, target))
            {
                await target.SendRawTerminalBytesAsync(bytes);
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"终端发送失败: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnPrimaryTerminalFocused(object? sender, FocusChangedEventArgs e)
    {
        if (_activeSession is not null) _activeSession.FocusedChannelPane = null;
    }

    private void OnPrimaryTerminalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_activeSession is not null) _activeSession.FocusedChannelPane = null;
    }

    private void OnPrimaryFontSmallerClick(object? sender, RoutedEventArgs e)
    {
        if (_activeSession is not null) _activeSession.FocusedChannelPane = null;
        AdjustPrimaryFont(-1);
    }

    private void OnPrimaryFontLargerClick(object? sender, RoutedEventArgs e)
    {
        if (_activeSession is not null) _activeSession.FocusedChannelPane = null;
        AdjustPrimaryFont(+1);
    }

    private void AdjustPrimaryFont(double step)
    {
        if (_activeSession is null) return;
        var defaultSize = MainVm?.Appearance.TerminalFontSize ?? 13.0;
        var current = _activeSession.ResolveTerminalFontSize(defaultSize);
        var next = Math.Clamp(Math.Round(current + step), 8.0, 32.0);
        if (Math.Abs(next - current) > 0.1)
        {
            _activeSession.TerminalFontSizeOverride = next;
            _activeSession.UpdatePrimaryChannelFontSizeBadge(defaultSize);
            var prefix = _activeSession.ShowSplitChannels ? "#1 " : string.Empty;
            MainVm?.ShowToast($"{prefix}字号 {next:F0} px（Ctrl+0 复位）");
        }
    }

    private void OnTerminalFontZoomed(object? sender, double newFontSize)
    {
        if (_activeSession is not null)
        {
            _activeSession.FocusedChannelPane = null;
            _activeSession.TerminalFontSizeOverride = newFontSize;
            _activeSession.UpdatePrimaryChannelFontSizeBadge(MainVm?.Appearance.TerminalFontSize ?? 13.0);
            if (MainVm is { } mainVm)
            {
                var prefix = _activeSession.ShowSplitChannels ? "#1 " : (mainVm.IsSplitActive ? $"{_activeSession.TabDisplayLabel} " : string.Empty);
                mainVm.ShowToast($"{prefix}字号 {newFontSize:F0} px（Ctrl+0 复位）");
            }
        }
    }

    private void OnTerminalSelectionSummaryChanged(object? sender, string? summary)
    {
        if (_activeSession is not null)
        {
            _activeSession.SelectionInspectorText = summary ?? string.Empty;
        }
    }

    private void OnTerminalTextCopied(object? sender, int charCount) =>
        MainVm?.ShowToast($"已复制 {charCount} 个字符");

    private void OnTerminalViewportChanged(object? sender, TerminalViewportMetrics metrics)
    {
        if (_activeSession is not null)
        {
            _activeSession.IsAtBottom = metrics.IsAtBottom;
            _activeSession.PrimaryChannelMatchCountText = metrics.TotalLines.ToString("N0", CultureInfo.CurrentCulture);
        }

        _updatingScrollBar = true;
        try
        {
            var max = Math.Max(0, metrics.TotalLines - metrics.VisibleLines);
            TerminalScrollBar.IsVisible = max > 0;
            TerminalScrollBar.Maximum = max;
            TerminalScrollBar.ViewportSize = Math.Max(1, metrics.VisibleLines);
            TerminalScrollBar.LargeChange = Math.Max(1, metrics.VisibleLines);
            TerminalScrollBar.Value = Math.Clamp(metrics.ScrollOffsetRow, 0, max);
        }
        finally
        {
            _updatingScrollBar = false;
        }
    }

    private void OnScrollBarValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_updatingScrollBar)
        {
            TerminalControl.SetScrollOffset((int)Math.Round(e.NewValue));
        }
    }

    // Tab Drag-to-Split / Cross-Pane Move delegation + Middle-Click Close + Horizontal Wheel Scroll
    private void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed
            && sender is Border { DataContext: WorkspaceDocumentViewModel tab })
        {
            _groupVm?.CloseTab(tab);
            e.Handled = true;
            return;
        }

        _tabDragController.OnTabPointerPressed(sender, e);
    }

    private void OnTabPointerMoved(object? sender, PointerEventArgs e) => _tabDragController.OnTabPointerMoved(sender, e);
    private void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e) => _tabDragController.OnTabPointerReleased(e);
    private void OnTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _tabDragController.OnTabPointerCaptureLost();

    private void OnTabStripPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.Extent.Width <= sv.Viewport.Width + 1.0)
        {
            return;
        }

        var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        if (Math.Abs(delta) < 1e-6) return;

        var maxX = Math.Max(0.0, sv.Extent.Width - sv.Viewport.Width);
        var nextX = Math.Clamp(sv.Offset.X - delta * 36.0, 0.0, maxX);
        sv.Offset = new Vector(nextX, sv.Offset.Y);
        e.Handled = true;
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_activeSession is null)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            _activeSession.CloseFindBarCommand.Execute(null);
            TerminalControl.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                _activeSession.SearchPreviousCommand.Execute(null);
            }
            else if (string.Equals(TerminalControl.SearchQuery, _activeSession.SearchQuery, StringComparison.Ordinal)
                     && TerminalControl.SearchMatchCount > 0)
            {
                _activeSession.SearchNextCommand.Execute(null);
            }
            else
            {
                _activeSession.ExecuteSearchCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private async void OnSaveRxDisplayClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await SaveRxDisplayAsync();
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"保存显示内容失败: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnPrimaryResetFontClick(object? sender, RoutedEventArgs e)
    {
        if (_activeSession is not null) _activeSession.FocusedChannelPane = null;
        ResetTerminalFontSize();
    }

    private void OnResetFontSizeClick(object? sender, RoutedEventArgs e) => ResetTerminalFontSize();

    private async void OnCopyRxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = TerminalControl.GetSelectedText();
            if (string.IsNullOrEmpty(text))
            {
                text = await TerminalControl.ExportDisplayTextAsync(5000);
            }

            if (MainVm is { } mainVm)
            {
                if (!string.IsNullOrEmpty(text))
                {
                    await mainVm.DialogService.SetClipboardTextAsync(text);
                    mainVm.ShowToast($"已复制 {text.Length} 个字符");
                }
                else
                {
                    mainVm.ShowToast("接收区暂无可复制内容");
                }
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnPasteRxClick(object? sender, RoutedEventArgs e) => OnPasteRequested(sender, e);

    private async void OnPasteRequested(object? sender, EventArgs e)
    {
        try
        {
            if (_activeSession is not { } target || MainVm is not { } mainVm)
            {
                return;
            }

            if (!target.IsConnected)
            {
                mainVm.ShowToast("串口未打开，无法粘贴发送", ToastKind.Warn);
                return;
            }

            var connection = target.Session.ConnectionGeneration;
            var interactive = target.IsTerminalMode;
            var text = await mainVm.DialogService.GetClipboardTextAsync();
            if (string.IsNullOrEmpty(text) || !ReferenceEquals(_activeSession, target)
                || !ReferenceEquals(MainVm?.ActiveSession, target) || target.IsTerminalMode != interactive
                || !target.IsConnected || target.Session.ConnectionGeneration != connection)
            {
                return;
            }
            // A slow serial write must not steal focus back from a search box or another pane.
            if (!target.IsFindBarOpen && !mainVm.IsCommandPaletteOpen) TerminalControl.Focus();
            await target.SendRawTerminalBytesAsync(TerminalControl.PreparePaste(text), connection);
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"粘贴发送失败: {ex.Message}", ToastKind.Error);
        }
    }
}
