using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private bool _updatingScrollBar;
    internal bool IsReparenting { get; set; }

    private readonly TabDragSplitController _tabDragController;
    private readonly TxSashController _txSashController;

    private MainWindowViewModel? MainVm => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    public EditorGroupView()
    {
        InitializeComponent();
        _tabDragController = new TabDragSplitController(
            this,
            () => _groupVm,
            () => MainVm);
        _txSashController = new TxSashController(
            this,
            TxDragSplitter,
            TxSashLine,
            TxCard,
            () => _groupVm,
            () => _activeSession,
            () => MainVm);
        SizeChanged += OnEditorGroupSizeChanged;
        // Tunnel PointerPressed + GotFocus so clicking ANY child (VirtualTerminalControl, ScrollBar, SendInputBox,
        // ComboBox, Button, etc.) immediately activates this split pane as the focused RX target!
        AddHandler(PointerPressedEvent, OnPanePointerPressedTunnel, RoutingStrategies.Tunnel);
        GotFocus += OnPaneGotFocus;
        DataContextChanged += OnDataContextChanged;
        TerminalControl.ViewportChanged += OnTerminalViewportChanged;
        TerminalControl.FontSizeZoomed += OnTerminalFontZoomed;
        TerminalControl.TextCopied += OnTerminalTextCopied;
        TerminalControl.TerminalInputBytes += OnTerminalInputBytes;
        TerminalControl.SelectionSummaryChanged += OnTerminalSelectionSummaryChanged;
    }

    public void ResetTerminalFontSize() => TerminalControl.ResetFontSize(13.0);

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

        var text = TerminalControl.ExportDisplayText();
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
        AttachActiveSession(_groupVm?.ActiveTab);
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorGroupViewModel.ActiveTab) && _groupVm is not null)
        {
            AttachActiveSession(_groupVm.ActiveTab);
        }
    }

    private void AttachActiveSession(SessionDocumentViewModel? session)
    {
        if (_activeSession is not null)
        {
            _activeSession.PropertyChanged -= OnSessionPropertyChanged;
            _activeSession.RequestJumpToBottom -= OnVmJumpToBottom;
            _activeSession.RequestTerminalRefresh -= OnVmTerminalRefresh;
            _activeSession.RequestFocusFindBox -= OnVmFocusFindBox;
            _activeSession.RequestSearch -= OnVmSearch;
            _activeSession.RequestNavigateSearch -= OnVmNavigateSearch;
        }

        _activeSession = session;
        TerminalControl.Attach(null, null);
        PlotterControl.Attach(null);
        if (_activeSession is null)
        {
            return;
        }

        _activeSession.PropertyChanged += OnSessionPropertyChanged;
        _activeSession.RequestJumpToBottom += OnVmJumpToBottom;
        _activeSession.RequestTerminalRefresh += OnVmTerminalRefresh;
        _activeSession.RequestFocusFindBox += OnVmFocusFindBox;
        _activeSession.RequestSearch += OnVmSearch;
        _activeSession.RequestNavigateSearch += OnVmNavigateSearch;

        if (_activeSession.HasTerminal)
        {
            TerminalControl.Attach(_activeSession.RingBuffer, _activeSession.HighlightEngine, _activeSession.Session.TerminalScreen);
            PlotterControl.Attach(_activeSession.PlotData);
        }
        SyncTerminalFlags();
        ApplyTerminalTheme();
        BindHistoryList();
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
            AttachActiveSession(_groupVm.ActiveTab);
        }

        BindHistoryList();
        ApplyTerminalTheme();
        UpdateTxMaxHeight();
    }

    private void OnEditorGroupSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateTxMaxHeight();

    private void UpdateTxMaxHeight()
    {
        if (Bounds.Height > 180)
        {
            TxCard.MaxHeight = Math.Max(110.0, Bounds.Height - 130.0);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (IsReparenting)
        {
            base.OnDetachedFromVisualTree(e);
            return;
        }

        _tabDragController.StopAnimation();
        ThemeService.ThemeUpdated -= OnThemeUpdated;
        if (_groupVm is not null)
        {
            _groupVm.PropertyChanged -= OnGroupPropertyChanged;
            _groupVm = null;
        }

        AttachActiveSession(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void BindHistoryList()
    {
        if (MainVm is { } mainVm)
        {
            HistoryPopoverList.ItemsSource = mainVm.SendHistory;
        }
    }

    private void OnThemeUpdated(object? sender, EventArgs e) => ApplyTerminalTheme();

    private void ApplyTerminalTheme()
    {
        if (MainVm is { } mainVm)
        {
            var s = mainVm.CurrentSettings;
            TerminalControl.ApplyStyle(
                s.TerminalFontFamily,
                s.TerminalFontSize,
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
                s.WordWrap);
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
                TerminalControl.Attach(_activeSession.RingBuffer, _activeSession.HighlightEngine, _activeSession.Session.TerminalScreen);
                PlotterControl.Attach(_activeSession.PlotData);
                break;
            case nameof(SessionDocumentViewModel.IsHexDisplay):
                TerminalControl.IsHexMode = _activeSession.IsHexDisplay;
                break;
            case nameof(SessionDocumentViewModel.ShowTimestamp):
                TerminalControl.ShowTimestamp = _activeSession.ShowTimestamp;
                break;
            case nameof(SessionDocumentViewModel.IsLineMode):
                TerminalControl.IsLineMode = _activeSession.IsLineMode;
                break;
            case nameof(SessionDocumentViewModel.IsTerminalMode):
                TerminalControl.IsInteractiveTerminalMode = _activeSession.IsTerminalMode;
                if (_activeSession.IsTerminalMode)
                {
                    Dispatcher.UIThread.Post(() => TerminalControl.Focus(), DispatcherPriority.Input);
                }
                break;
            case nameof(SessionDocumentViewModel.TerminalLocalEcho):
                if (_activeSession.IsTerminalMode)
                {
                    Dispatcher.UIThread.Post(() => TerminalControl.Focus(), DispatcherPriority.Input);
                }
                break;
            case nameof(SessionDocumentViewModel.IsPaused):
                TerminalControl.IsPaused = _activeSession.IsPaused;
                break;
            case nameof(SessionDocumentViewModel.TxBodyHeight):
                MainVm?.UpdateTxLayout(_activeSession.TxBodyHeight, _activeSession.IsTxCollapsed, _activeSession.IsTxHidden);
                break;
            case nameof(SessionDocumentViewModel.IsTxCollapsed):
                MainVm?.UpdateTxLayout(_activeSession.TxBodyHeight, _activeSession.IsTxCollapsed, _activeSession.IsTxHidden);
                break;
            case nameof(SessionDocumentViewModel.IsTxHidden):
                MainVm?.UpdateTxLayout(_activeSession.TxBodyHeight, _activeSession.IsTxCollapsed, _activeSession.IsTxHidden);
                if (App.VisualVerification is null)
                {
                    if (_activeSession.IsTxHidden)
                    {
                        Dispatcher.UIThread.Post(() => TerminalControl.Focus(), DispatcherPriority.Input);
                    }
                    else if (!_txSashController.IsDragging)
                    {
                        var targetInput = _activeSession.IsTxCollapsed ? QuickSendBox : SendInputBox;
                        Dispatcher.UIThread.Post(() => targetInput.Focus(), DispatcherPriority.Input);
                    }
                }
                break;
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
        if (_activeSession?.IsPlotterOpen == true)
        {
            PlotterControl.Refresh();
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
            if (_activeSession is not null)
            {
                await _activeSession.SendRawTerminalBytesAsync(bytes);
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"终端发送失败: {ex.Message}", ToastKind.Error);
        }
    }

    private void OnTerminalFontZoomed(object? sender, double newFontSize)
    {
        if (MainVm is { } mainVm)
        {
            mainVm.TerminalFontSize = newFontSize;
            mainVm.ShowToast($"字号 {newFontSize:F0} px（Ctrl+0 复位）");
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
        }

        _updatingScrollBar = true;
        try
        {
            var max = Math.Max(0, metrics.TotalLines - metrics.VisibleLines);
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

    // TX Sash & T-Junction delegation
    public bool TryGetTxSashYInWindow(Visual window, out double centerY) => _txSashController.TryGetSashYInWindow(window, out centerY);
    public void SetTxSashHighlighted(bool highlighted) => _txSashController.SetHighlighted(highlighted);
    public double BeginExternalTxResize() => _txSashController.BeginExternalResize();
    public void ApplyExternalTxResize(double startHeight, double deltaY) => _txSashController.ApplyExternalResize(startHeight, deltaY);

    // Tab Drag-to-Split / Cross-Pane Move delegation
    private void OnTabPointerPressed(object? sender, PointerPressedEventArgs e) => _tabDragController.OnTabPointerPressed(sender, e);
    private void OnTabPointerMoved(object? sender, PointerEventArgs e) => _tabDragController.OnTabPointerMoved(sender, e);
    private void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e) => _tabDragController.OnTabPointerReleased(e);
    private void OnTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _tabDragController.OnTabPointerCaptureLost();

    private void OnTxSplitterPointerEntered(object? sender, PointerEventArgs e) => _txSashController.OnPointerEntered(e);
    private void OnTxSplitterPointerExited(object? sender, PointerEventArgs e) => _txSashController.OnPointerExited();
    private void OnTxSplitterPointerPressed(object? sender, PointerPressedEventArgs e) => _txSashController.OnPointerPressed(e);
    private void OnTxSplitterPointerMoved(object? sender, PointerEventArgs e) => _txSashController.OnPointerMoved(e);
    private void OnTxSplitterPointerReleased(object? sender, PointerReleasedEventArgs e) => _txSashController.OnPointerReleased(e);
    private void OnTxSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _txSashController.OnPointerCaptureLost();
    private void OnTxSplitterDoubleTapped(object? sender, TappedEventArgs e) => _txSashController.OnDoubleTapped(e);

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
            else
            {
                _activeSession.ExecuteSearchCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnSendInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_activeSession is null)
        {
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _activeSession.SendCurrentPayloadCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // FeiyuSerial ↑ / ↓ send history recall:
        // Only intercept when there is no selection and caret is on the first line (Up) or last line (Down).
        if ((e.Key == Key.Up || e.Key == Key.Down)
            && SendInputBox.SelectionStart == SendInputBox.SelectionEnd)
        {
            var text = _activeSession.SendText ?? string.Empty;
            var caret = Math.Clamp(SendInputBox.CaretIndex, 0, text.Length);
            var onFirstLine = text.LastIndexOf('\n', Math.Max(0, caret - 1)) < 0 || caret == 0;
            var onLastLine = text.IndexOf('\n', caret) < 0;
            var canRecall = e.Key == Key.Up ? onFirstLine : onLastLine;
            if (canRecall && MainVm is { } mainVm && mainVm.SendHistory.Count > 0)
            {
                _activeSession.RecallHistory(e.Key == Key.Up ? +1 : -1, mainVm.SendHistory);
                SendInputBox.CaretIndex = _activeSession.SendText?.Length ?? 0;
                e.Handled = true;
            }
        }
    }

    private void OnQuickSendKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _activeSession is not null)
        {
            _activeSession.SendQuickPayloadCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnHistoryItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string item } && _activeSession is not null)
        {
            _activeSession.SelectHistoryPayloadCommand.Execute(item);
            SendInputBox.Focus();
        }
    }

    private void OnClearHistoryClick(object? sender, RoutedEventArgs e) => MainVm?.ClearSendHistoryCommand.Execute(null);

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

    private void OnResetFontSizeClick(object? sender, RoutedEventArgs e) => ResetTerminalFontSize();

    private async void OnCopyRxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = TerminalControl.GetSelectedText();
            if (string.IsNullOrEmpty(text))
            {
                text = TerminalControl.ExportDisplayText(5000);
            }

            if (MainVm is { } mainVm && !string.IsNullOrEmpty(text))
            {
                await mainVm.DialogService.SetClipboardTextAsync(text);
                mainVm.ShowToast($"已复制 {text.Length} 个字符");
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
        }
    }

    private async void OnPasteRxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeSession is null || !_activeSession.IsConnected || MainVm is not { } mainVm)
            {
                return;
            }

            var text = await mainVm.DialogService.GetClipboardTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                await _activeSession.SendRawTerminalBytesAsync(bytes);
                TerminalControl.Focus();
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"粘贴发送失败: {ex.Message}", ToastKind.Error);
        }
    }

    private async void OnCopyTxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.IsNullOrEmpty(SendInputBox.SelectedText) ? SendInputBox.Text : SendInputBox.SelectedText;
            if (MainVm is { } mainVm && !string.IsNullOrEmpty(text))
            {
                await mainVm.DialogService.SetClipboardTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
        }
    }

    private async void OnPasteTxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (MainVm is not { } mainVm || _activeSession is null) return;
            var text = await mainVm.DialogService.GetClipboardTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                _activeSession.SendText = (_activeSession.SendText ?? string.Empty) + text;
            }
        }
        catch (Exception ex)
        {
            MainVm?.ShowToast($"粘贴失败: {ex.Message}", ToastKind.Error);
        }
    }
}
