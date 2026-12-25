using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class ChannelRulePaneView : UserControl
{
    private ChannelPaneViewModel? _paneVm;
    private SessionDocumentViewModel? _session;
    private bool _updatingScrollBar;

    private MainWindowViewModel? MainVm => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    public ChannelRulePaneView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnPanePointerPressedTunnel, RoutingStrategies.Tunnel);
        GotFocus += OnPaneGotFocus;
        PaneTerminal.ViewportChanged += OnViewportChanged;
        PaneTerminal.TextCopied += OnTextCopied;
        PaneTerminal.FontSizeZoomed += OnFontSizeZoomed;
    }

    public void Bind(SessionDocumentViewModel session, ChannelPaneViewModel paneVm, int channelPaneIndex)
    {
        Unbind();
        _session = session;
        _paneVm = paneVm;
        DataContext = paneVm;
        paneVm.RequestJumpToBottom += OnVmJumpToBottom;
        paneVm.FontSizeChanged += OnPaneFontSizeChanged;

        PaneTerminal.SetChannelRouteFilter(session.ChannelRouter, channelPaneIndex);
        PaneTerminal.Attach(session.RingBuffer, session.HighlightEngine, session.Session.TerminalScreen, interactive: false);
    }

    public void Unbind()
    {
        if (_session is not null && ReferenceEquals(_session.FocusedChannelPane, _paneVm))
        {
            _session.FocusedChannelPane = null;
        }

        if (_paneVm is not null)
        {
            _paneVm.RequestJumpToBottom -= OnVmJumpToBottom;
            _paneVm.FontSizeChanged -= OnPaneFontSizeChanged;
            _paneVm = null;
        }

        _session = null;
        DataContext = null;
        PaneTerminal.SetChannelRouteFilter(null, -1);
        PaneTerminal.Attach(null, null, null, interactive: false);
    }

    private void OnPanePointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (_session is not null) _session.FocusedChannelPane = _paneVm;
    }

    private void OnPaneGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_session is not null) _session.FocusedChannelPane = _paneVm;
    }

    private void OnPaneFontSizeChanged(object? sender, EventArgs e) => ApplyCurrentStyle();

    private void OnFontSizeZoomed(object? sender, double newFontSize)
    {
        if (_paneVm is null) return;
        if (_session is not null) _session.FocusedChannelPane = _paneVm;
        _paneVm.FontSizeOverride = newFontSize;
        MainVm?.ShowToast($"{_paneVm.BadgeText} 字号 {newFontSize:F0} px（Ctrl+0 复位）");
    }

    public void ApplyCurrentStyle(MainWindowViewModel? mainVmOverride = null)
    {
        var mainVm = mainVmOverride ?? MainVm;
        if (mainVm is null || _paneVm is null) return;
        var s = mainVm.CurrentSettings;
        var fontSize = _paneVm.ResolveFontSize(s.TerminalFontSize);
        _paneVm.UpdateFontSizeBadge(s.TerminalFontSize);
        PaneTerminal.ApplyStyle(
            s.TerminalFontFamily,
            fontSize,
            ThemeService.ResolveEditorBackgroundHex(s),
            s.RxColorHex,
            s.TxColorHex,
            s.SysColorHex,
            s.IsDarkTheme,
            s.TimestampColorHex,
            s.RxMarkColorHex,
            s.TxMarkColorHex);
        PaneTerminal.ApplyDisplayOptions(
            s.EncodingName,
            s.EnableAnsiColors,
            _session?.ShowTimestamp ?? s.ShowTimestamp,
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

    private void OnFontSmallerClick(object? sender, RoutedEventArgs e) => AdjustFont(-1);
    private void OnFontLargerClick(object? sender, RoutedEventArgs e) => AdjustFont(+1);

    private void AdjustFont(double step)
    {
        if (_paneVm is null) return;
        var defaultSize = MainVm?.Appearance.TerminalFontSize ?? 13.0;
        var next = _paneVm.AdjustFontSize(step, defaultSize);
        MainVm?.ShowToast($"{_paneVm.BadgeText} 字号 {next:F0} px（Ctrl+0 复位）");
    }

    private void OnResetFontClick(object? sender, RoutedEventArgs e)
    {
        if (_paneVm is null) return;
        var defaultSize = MainVm?.Appearance.TerminalFontSize ?? 13.0;
        _paneVm.ResetFontSize(defaultSize);
        MainVm?.ShowToast($"{_paneVm.BadgeText} 字号已重置为 {defaultSize:F0} px");
    }

    private void OnVmJumpToBottom(object? sender, EventArgs e) => PaneTerminal.JumpToBottom();

    private void OnTextCopied(object? sender, int charCount) =>
        MainVm?.ShowToast($"已复制 {charCount} 个字符");

    private void OnViewportChanged(object? sender, TerminalViewportMetrics metrics)
    {
        if (_paneVm is not null)
        {
            _paneVm.IsAtBottom = metrics.IsAtBottom;
            _paneVm.MatchCountText = metrics.TotalLines.ToString("N0", CultureInfo.CurrentCulture);
        }

        _updatingScrollBar = true;
        try
        {
            var max = Math.Max(0, metrics.TotalLines - metrics.VisibleLines);
            PaneScrollBar.IsVisible = max > 0;
            PaneScrollBar.Maximum = max;
            PaneScrollBar.ViewportSize = Math.Max(1, metrics.VisibleLines);
            PaneScrollBar.LargeChange = Math.Max(1, metrics.VisibleLines);
            PaneScrollBar.Value = Math.Clamp(metrics.ScrollOffsetRow, 0, max);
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
            PaneTerminal.SetScrollOffset((int)Math.Round(e.NewValue));
        }
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var text = PaneTerminal.GetSelectedText();
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
                MainVm?.ShowToast($"已复制 {text.Length} 个字符");
            }
        }
        catch
        {
            // Ignore transient Win32 clipboard lock faults
        }
    }

    private async void OnSaveDisplayClick(object? sender, RoutedEventArgs e)
    {
        if (MainVm is not { } mainVm || _session is not { SelectedPort: { } port } || _paneVm is null)
        {
            return;
        }

        var tag = _paneVm.BadgeText.TrimStart('#');
        var path = await mainVm.DialogService.PickSaveFileAsync(
            $"保存分窗 {_paneVm.BadgeText} 显示内容",
            $"{port.PortName}_ch{tag}_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            "txt");
        if (string.IsNullOrEmpty(path)) return;

        var text = await PaneTerminal.ExportDisplayTextAsync();
        await File.WriteAllTextAsync(path, text);
        mainVm.ShowToast($"已保存 {_paneVm.BadgeText} 至 {Path.GetFileName(path)}");
    }
}
