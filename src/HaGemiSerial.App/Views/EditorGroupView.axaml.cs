using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView : UserControl
{
    private EditorGroupViewModel? _groupVm;
    private SessionDocumentViewModel? _activeSession;
    private bool _updatingScrollBar;

    // FeiyuSerial TX drag-to-resize & snap-collapse (< 70px) state
    private bool _draggingTx;
    private double _dragStartY;
    private double _dragStartHeight;

    public EditorGroupView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        TerminalControl.ViewportChanged += OnTerminalViewportChanged;
        TerminalControl.FontSizeZoomed += OnTerminalFontZoomed;
        TerminalControl.TextCopied += OnTerminalTextCopied;
        ThemeService.ThemeUpdated += OnThemeUpdated;
    }

    public void ResetTerminalFontSize() => TerminalControl.ResetFontSize(13.0);

    public async Task SaveRxDisplayAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null || _activeSession is not { HasTerminal: true, SelectedPort: { } port })
        {
            return;
        }

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存接收区显示内容",
            SuggestedFileName = $"{port.PortName}_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            DefaultExtension = "txt",
        });

        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var text = TerminalControl.ExportDisplayText();
        await File.WriteAllTextAsync(path, text);
        if (topLevel.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.ShowToast($"已保存显示内容至 {Path.GetFileName(path)}");
        }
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
            TerminalControl.Attach(_activeSession.RingBuffer, _activeSession.HighlightEngine);
        }
        SyncTerminalFlags();
        ApplyTerminalTheme();
        BindHistoryList();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindHistoryList();
        ApplyTerminalTheme();
    }

    private void BindHistoryList()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            HistoryPopoverList.ItemsSource = mainVm.SendHistory;
        }
    }

    private void OnThemeUpdated(object? sender, EventArgs e) => ApplyTerminalTheme();

    private void ApplyTerminalTheme()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            var s = mainVm.CurrentSettings;
            TerminalControl.ApplyStyle(
                s.TerminalFontFamily,
                s.TerminalFontSize,
                s.IsDarkTheme ? "#1E1E1E" : "#FFFFFF",
                s.RxColorHex,
                s.TxColorHex,
                s.SysColorHex,
                s.IsDarkTheme);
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
                TerminalControl.Attach(_activeSession.RingBuffer, _activeSession.HighlightEngine);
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
            case nameof(SessionDocumentViewModel.IsPaused):
                TerminalControl.IsPaused = _activeSession.IsPaused;
                break;
        }
    }

    private void OnPanePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_groupVm?.ActiveTab is not null && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.FocusEditorGroup(_groupVm);
        }
    }

    private void OnVmJumpToBottom(object? sender, EventArgs e) => TerminalControl.JumpToBottom();
    private void OnVmTerminalRefresh(object? sender, EventArgs e) => TerminalControl.RefreshFromBuffer();

    private void OnVmFocusFindBox(object? sender, EventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnVmSearch(object? sender, (string Query, bool Forward) args)
    {
        var (count, current) = TerminalControl.Search(args.Query, args.Forward);
        if (_activeSession is not null)
        {
            _activeSession.SearchMatchBadge = count > 0 ? $"{current}/{count}" : (string.IsNullOrWhiteSpace(args.Query) ? "—" : "0/0");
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

    private void OnTerminalFontZoomed(object? sender, double newFontSize)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.TerminalFontSize = newFontSize;
            mainVm.ShowToast($"字号 {newFontSize:F0} px（Ctrl+0 复位）");
        }
    }

    private void OnTerminalTextCopied(object? sender, int charCount)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.ShowToast($"已复制 {charCount} 个字符");
        }
    }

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

    // FeiyuSerial TX Splitter Drag-to-Resize & Snap-Collapse (< 70px)
    private void OnTxSplitterPointerEntered(object? sender, PointerEventArgs e)
    {
        if (Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            TxDragSplitter.Background = b;
        }
    }

    private void OnTxSplitterPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_draggingTx)
        {
            TxDragSplitter.Background = Brushes.Transparent;
        }
    }

    private void OnTxSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_activeSession is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTx = true;
        _dragStartY = e.GetPosition(this).Y;
        _dragStartHeight = _activeSession.IsTxCollapsed ? 0 : TxBodyGrid.Height;
        e.Pointer.Capture(TxDragSplitter);
        e.Handled = true;
    }

    private void OnTxSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingTx || _activeSession is null)
        {
            return;
        }

        var dy = e.GetPosition(this).Y - _dragStartY;
        var want = _dragStartHeight - dy;
        if (want < 52)
        {
            _activeSession.IsTxCollapsed = true;
        }
        else
        {
            _activeSession.IsTxCollapsed = false;
            var maxH = Math.Max(100, Bounds.Height - 240);
            TxBodyGrid.Height = Math.Clamp(want, 64, maxH);
        }
    }

    private void OnTxSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingTx)
        {
            _draggingTx = false;
            e.Pointer.Capture(null);
            TxDragSplitter.Background = Brushes.Transparent;
        }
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

        // FeiyuSerial ↑ / ↓ send history recall when single-line text
        if ((e.Key == Key.Up || e.Key == Key.Down) && !(_activeSession.SendText?.Contains('\n') ?? false))
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm && mainVm.SendHistory.Count > 0)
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

    private void OnClearHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.ClearSendHistoryCommand.Execute(null);
        }
    }

    private async void OnSaveRxDisplayClick(object? sender, RoutedEventArgs e) => await SaveRxDisplayAsync();

    private void OnResetFontSizeClick(object? sender, RoutedEventArgs e) => ResetTerminalFontSize();

    private async void OnCopyRxClick(object? sender, RoutedEventArgs e)
    {
        var text = TerminalControl.GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            text = TerminalControl.ExportDisplayText(5000);
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && !string.IsNullOrEmpty(text))
        {
            await clipboard.SetTextAsync(text);
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"已复制 {text.Length} 个字符");
            }
        }
    }

    private async void OnCopyTxClick(object? sender, RoutedEventArgs e)
    {
        var text = string.IsNullOrEmpty(SendInputBox.SelectedText) ? SendInputBox.Text : SendInputBox.SelectedText;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && !string.IsNullOrEmpty(text))
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private async void OnPasteTxClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            var text = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text) && _activeSession is not null)
            {
                _activeSession.SendText = (_activeSession.SendText ?? string.Empty) + text;
            }
        }
    }
}
