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

    private MainWindowViewModel? MainVm => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    public EditorGroupView()
    {
        InitializeComponent();
        _tabDragController = new TabDragSplitController(
            this,
            () => _groupVm,
            () => MainVm);
        // Tunnel PointerPressed + GotFocus so clicking ANY child (VirtualTerminalControl, ScrollBar,
        // ComboBox, Button, etc.) immediately activates this split pane as the focused RX & TX target!
        AddHandler(PointerPressedEvent, OnPanePointerPressedTunnel, RoutingStrategies.Tunnel);
        GotFocus += OnPaneGotFocus;
        DataContextChanged += OnDataContextChanged;
        TerminalControl.ViewportChanged += OnTerminalViewportChanged;
        TerminalControl.FontSizeZoomed += OnTerminalFontZoomed;
        TerminalControl.TextCopied += OnTerminalTextCopied;
        TerminalControl.TerminalInputBytes += OnTerminalInputBytes;
        TerminalControl.SelectionSummaryChanged += OnTerminalSelectionSummaryChanged;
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
        CancelPlotterDrag(persist: true);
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

        ApplyTerminalTheme();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPlotterDrag(persist: true);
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

    private const double MinTerminalHeight = 120.0;
    private bool _isDraggingPlotterSplitter;
    private SessionDocumentViewModel? _plotterDragSession;
    private IPointer? _plotterDragPointer;
    private double _plotterDragStartScreenY;
    private double _plotterDragStartHeight;
    private double _plotterDragMaxHeight = 560.0;

    private void OnThemeUpdated(object? sender, EventArgs e) => ApplyTerminalTheme();

    private void ApplyTerminalTheme()
    {
        if (MainVm is { } mainVm)
        {
            var s = mainVm.CurrentSettings;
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
            case nameof(SessionDocumentViewModel.TerminalFontSizeOverride):
                ApplyTerminalTheme();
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
        if (_activeSession is not null)
        {
            _activeSession.TerminalFontSizeOverride = newFontSize;
            if (MainVm is { } mainVm)
            {
                var prefix = mainVm.IsSplitActive ? $"{_activeSession.TabDisplayLabel} " : string.Empty;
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

    // Tab Drag-to-Split / Cross-Pane Move delegation
    private void OnTabPointerPressed(object? sender, PointerPressedEventArgs e) => _tabDragController.OnTabPointerPressed(sender, e);
    private void OnTabPointerMoved(object? sender, PointerEventArgs e) => _tabDragController.OnTabPointerMoved(sender, e);
    private void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e) => _tabDragController.OnTabPointerReleased(e);
    private void OnTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _tabDragController.OnTabPointerCaptureLost();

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

    private void OnResetFontSizeClick(object? sender, RoutedEventArgs e) => ResetTerminalFontSize();

    private void CancelPlotterDrag(bool persist)
    {
        if (!_isDraggingPlotterSplitter)
        {
            return;
        }

        _isDraggingPlotterSplitter = false;
        var dragged = _plotterDragSession;
        var pointer = _plotterDragPointer;
        _plotterDragSession = null;
        _plotterDragPointer = null;

        if (pointer is not null && Equals(pointer.Captured, PlotterDragSplitter))
        {
            pointer.Capture(null);
        }

        if (persist && dragged is not null)
        {
            MainVm?.UpdatePlotterHeight(dragged.PlotterHeight);
        }
    }

    private void OnPlotterSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _activeSession is null) return;
        CancelPlotterDrag(persist: true);
        _plotterDragSession = _activeSession;
        _plotterDragPointer = e.Pointer;
        _isDraggingPlotterSplitter = true;
        _plotterDragStartScreenY = e.GetPosition(this).Y;
        _plotterDragStartHeight = _activeSession.PlotterHeight;

        var terminalHeight = TerminalPanel.Bounds.Height;
        var extraRoom = Math.Max(0.0, terminalHeight - MinTerminalHeight);
        _plotterDragMaxHeight = Math.Clamp(_plotterDragStartHeight + extraRoom, 90.0, 560.0);

        e.Pointer.Capture(PlotterDragSplitter);
        e.Handled = true;
    }

    private void OnPlotterSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingPlotterSplitter || _plotterDragSession is null) return;
        var dy = e.GetPosition(this).Y - _plotterDragStartScreenY;
        // The waveform card sits below the sash; moving the pointer down must shrink its fixed-bottom card.
        var next = Math.Clamp(Math.Round(_plotterDragStartHeight - dy), 90.0, _plotterDragMaxHeight);
        _plotterDragSession.PlotterHeight = next;
        e.Handled = true;
    }

    private void OnPlotterSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingPlotterSplitter) return;
        var dragged = _plotterDragSession;
        _isDraggingPlotterSplitter = false;
        _plotterDragSession = null;
        _plotterDragPointer = null;
        if (Equals(e.Pointer.Captured, PlotterDragSplitter)) e.Pointer.Capture(null);
        if (dragged is not null)
        {
            MainVm?.UpdatePlotterHeight(dragged.PlotterHeight);
        }
        e.Handled = true;
    }

    private void OnPlotterSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingPlotterSplitter) return;
        var dragged = _plotterDragSession;
        _isDraggingPlotterSplitter = false;
        _plotterDragSession = null;
        _plotterDragPointer = null;
        if (dragged is not null)
        {
            MainVm?.UpdatePlotterHeight(dragged.PlotterHeight);
        }
    }

    private void OnPlotterSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        CancelPlotterDrag(persist: true);
        if (_activeSession is null) return;
        _activeSession.PlotterHeight = 180.0;
        MainVm?.UpdatePlotterHeight(180.0);
        e.Handled = true;
    }

    private async void OnCopyRxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = TerminalControl.GetSelectedText();
            if (string.IsNullOrEmpty(text))
            {
                text = await TerminalControl.ExportDisplayTextAsync(5000);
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
}
