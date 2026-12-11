using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class SessionDocumentView : UserControl
{
    private SessionDocumentViewModel? _vm;
    private bool _updatingScrollBar;

    public SessionDocumentView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        TerminalControl.ViewportChanged += OnTerminalViewportChanged;
        TerminalControl.FontSizeZoomed += OnTerminalFontZoomed;
        TerminalControl.TextCopied += OnTerminalTextCopied;
        ThemeService.ThemeUpdated += OnThemeUpdated;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.RequestJumpToBottom -= OnVmJumpToBottom;
            _vm.RequestTerminalRefresh -= OnVmTerminalRefresh;
            _vm.RequestFocusFindBox -= OnVmFocusFindBox;
            _vm.RequestSearch -= OnVmSearch;
            _vm.RequestNavigateSearch -= OnVmNavigateSearch;
        }

        _vm = DataContext as SessionDocumentViewModel;
        if (_vm is null)
        {
            return;
        }

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.RequestJumpToBottom += OnVmJumpToBottom;
        _vm.RequestTerminalRefresh += OnVmTerminalRefresh;
        _vm.RequestFocusFindBox += OnVmFocusFindBox;
        _vm.RequestSearch += OnVmSearch;
        _vm.RequestNavigateSearch += OnVmNavigateSearch;

        TerminalControl.Attach(_vm.RingBuffer, _vm.HighlightEngine);
        SyncTerminalFlags();
        ApplyTerminalTheme();
        BindHistoryCombo();
    }

    private void BindHistoryCombo()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            HistoryCombo.ItemsSource = mainVm.SendHistory;
        }
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindHistoryCombo();
        ApplyTerminalTheme();
    }

    private void OnThemeUpdated(object? sender, EventArgs e)
    {
        ApplyTerminalTheme();
    }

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
        if (_vm is null)
        {
            return;
        }

        TerminalControl.IsHexMode = _vm.IsHexDisplay;
        TerminalControl.ShowTimestamp = _vm.ShowTimestamp;
        TerminalControl.IsLineMode = _vm.IsLineMode;
        TerminalControl.IsPaused = _vm.IsPaused;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(SessionDocumentViewModel.IsHexDisplay):
                TerminalControl.IsHexMode = _vm.IsHexDisplay;
                break;
            case nameof(SessionDocumentViewModel.ShowTimestamp):
                TerminalControl.ShowTimestamp = _vm.ShowTimestamp;
                break;
            case nameof(SessionDocumentViewModel.IsLineMode):
                TerminalControl.IsLineMode = _vm.IsLineMode;
                break;
            case nameof(SessionDocumentViewModel.IsPaused):
                TerminalControl.IsPaused = _vm.IsPaused;
                break;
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
        if (_vm is not null)
        {
            _vm.SearchMatchBadge = count > 0 ? $"{current}/{count}" : (string.IsNullOrWhiteSpace(args.Query) ? "—" : "0/0");
        }
    }

    private void OnVmNavigateSearch(object? sender, bool next)
    {
        var (count, current) = TerminalControl.NavigateSearch(next);
        if (_vm is not null)
        {
            _vm.SearchMatchBadge = count > 0 ? $"{current}/{count}" : "—";
        }
    }

    private void OnTerminalFontZoomed(object? sender, double newFontSize)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.TerminalFontSize = newFontSize;
            mainVm.ShowToast($"终端字号: {newFontSize:F0} px");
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
        if (_vm is not null)
        {
            _vm.IsAtBottom = metrics.IsAtBottom;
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
        if (_updatingScrollBar)
        {
            return;
        }

        TerminalControl.SetScrollOffset((int)Math.Round(e.NewValue));
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            _vm.CloseFindBarCommand.Execute(null);
            TerminalControl.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                _vm.SearchPreviousCommand.Execute(null);
            }
            else
            {
                _vm.ExecuteSearchCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnSendInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control) && _vm is not null)
        {
            _vm.SendCurrentPayloadCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnQuickSendKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm is not null)
        {
            _vm.SendQuickPayloadCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (HistoryCombo.SelectedItem is string item && _vm is not null)
        {
            _vm.SendText = item;
            HistoryCombo.SelectedItem = null;
        }
    }
}
