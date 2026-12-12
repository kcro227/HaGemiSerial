using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView : UserControl
{
    private EditorGroupViewModel? _groupVm;
    private SessionDocumentViewModel? _activeSession;
    private bool _updatingScrollBar;

    // VS Code TX Sash & T-junction dual-axis resize state
    private const double TxJunctionHitWidth = 14.0;
    private static readonly Cursor CursorVertical = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private bool _draggingTx;
    private bool _draggingTxJunction;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartHeight;
    private double _dragStartSidebarWidth;

    // Tab drag-to-split / cross-pane move state (dynamic 4-way: Left / Right / Top / Bottom)
    private SessionDocumentViewModel? _dragTab;
    private Border? _dragTabBorder;
    private Point _tabDragStart;
    private bool _tabDragActive;
    private SplitDropDirection _tabDropDirection;

    // Spring-damper physics state for smooth moving/morphing split drop preview box
    private DispatcherTimer? _dropAnimTimer;
    private DateTime _dropLastTickUtc;
    private bool _dropHasRect;
    private double _dropCurX, _dropCurY, _dropCurW, _dropCurH, _dropCurOpacity, _dropCurScale = 0.92;
    private double _dropVelX, _dropVelY, _dropVelW, _dropVelH, _dropVelOpacity, _dropVelScale;
    private double _dropTargetX, _dropTargetY, _dropTargetW, _dropTargetH, _dropTargetOpacity, _dropTargetScale = 0.92;

    public EditorGroupView()
    {
        InitializeComponent();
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
        ThemeService.ThemeUpdated += OnThemeUpdated;
        BindHistoryList();
        ApplyTerminalTheme();
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            TxBodyGrid.Height = Math.Clamp(mainVm.TxPaneHeight, 64, 480);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopDropPreviewAnimation();
        ThemeService.ThemeUpdated -= OnThemeUpdated;
        base.OnDetachedFromVisualTree(e);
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
            case nameof(SessionDocumentViewModel.IsPaused):
                TerminalControl.IsPaused = _activeSession.IsPaused;
                break;
            case nameof(SessionDocumentViewModel.IsTxCollapsed):
                if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel vm)
                {
                    vm.UpdateTxLayout(TxBodyGrid.Height, _activeSession.IsTxCollapsed);
                }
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
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"终端发送失败: {ex.Message}", ToastKind.Error);
            }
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

    private void OnTerminalSelectionSummaryChanged(object? sender, string? summary)
    {
        if (_activeSession is not null)
        {
            _activeSession.SelectionInspectorText = summary ?? string.Empty;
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

    public bool TryGetTxSashYInWindow(Visual window, out double centerY)
    {
        centerY = 0;
        if (!TxDragSplitter.IsVisible || TxDragSplitter.Bounds.Height <= 0)
        {
            return false;
        }

        var origin = TxDragSplitter.TranslatePoint(new Point(0, TxDragSplitter.Bounds.Height / 2.0), window);
        if (origin is null)
        {
            return false;
        }

        centerY = origin.Value.Y;
        return true;
    }

    public void SetTxSashHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            TxSashLine.Background = b;
        }
        else if (!_draggingTx)
        {
            TxSashLine.Background = Brushes.Transparent;
        }
    }

    public double BeginExternalTxResize() =>
        _activeSession is { IsTxCollapsed: false } ? TxBodyGrid.Height : 0;

    public void ApplyExternalTxResize(double startHeight, double deltaY)
    {
        if (_activeSession is null)
        {
            return;
        }

        var want = startHeight - deltaY;
        if (want < 52)
        {
            _activeSession.IsTxCollapsed = true;
        }
        else
        {
            _activeSession.IsTxCollapsed = false;
            var maxH = Math.Max(100, Bounds.Height - 240);
            TxBodyGrid.Height = Math.Clamp(want, 64, maxH);
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.UpdateTxLayout(TxBodyGrid.Height, isCollapsed: false);
            }
        }
    }

    // Tab Drag-to-Split / Cross-Pane Move (works from anywhere on the tab except TabCloseBtn)
    private void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || sender is not Border { DataContext: SessionDocumentViewModel tab } tabBorder)
        {
            return;
        }

        // Ignore clicks on the close button inside the tab (walk full visual tree so padding/border clicks never start a drag)
        for (var v = e.Source as Visual; v is not null && v != sender; v = v.GetVisualParent())
        {
            if (v is Button { Name: "TabCloseBtn" })
            {
                return;
            }
        }

        // Immediately select and focus the clicked tab (since the inner title Button was removed so any pixel can drag)
        _groupVm?.SelectTab(tab);
        if (_groupVm is not null && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.FocusEditorGroup(_groupVm);
        }

        _dragTab = tab;
        _dragTabBorder = tabBorder;
        _tabDragStart = e.GetPosition(this);
        _tabDragActive = false;
        _tabDropDirection = SplitDropDirection.None;
        e.Handled = true;
    }

    private void OnTabPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTab is null || sender is not Border tabBorder)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetTabDragState();
            return;
        }

        var pos = e.GetPosition(this);
        if (!_tabDragActive)
        {
            if (Math.Abs(pos.X - _tabDragStart.X) < 10 && Math.Abs(pos.Y - _tabDragStart.Y) < 10)
            {
                return;
            }

            _tabDragActive = true;
            tabBorder.Opacity = 0.45;
            DragTabGhostLabel.Text = _dragTab.TabDisplayLabel;
            DragTabGhostDot.Fill = _dragTab.StatusDotBrush;
            DragTabGhost.IsVisible = true;
            e.Pointer.Capture(tabBorder);
        }

        var w = Math.Max(1, Bounds.Width);
        var h = Math.Max(1, Bounds.Height);
        Canvas.SetLeft(DragTabGhost, Math.Clamp(pos.X + 12, 4, Math.Max(4, w - 120)));
        Canvas.SetTop(DragTabGhost, Math.Clamp(pos.Y - 14, 4, Math.Max(4, h - 32)));

        var isSecondary = _groupVm?.IsSecondaryPane == true;
        var mainVm = TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;
        var isSplit = mainVm?.IsSplitActive == true;
        var isVertical = mainVm?.IsVerticalSplit == true;

        var dir = SplitDropDirection.None;
        if (isSecondary)
        {
            // Dragging back toward primary pane or perpendicular edge
            if (!isVertical && pos.X < w * 0.30)
            {
                dir = SplitDropDirection.Left;
            }
            else if (isVertical && pos.Y < h * 0.30)
            {
                dir = SplitDropDirection.Top;
            }
            else if (!isVertical && pos.Y >= h * 0.68)
            {
                dir = SplitDropDirection.Bottom;
            }
            else if (isVertical && pos.X >= w * 0.72)
            {
                dir = SplitDropDirection.Right;
            }
        }
        else if (pos.Y >= 38 || pos.X < 36 || pos.X > w - 36)
        {
            // Dynamic 4-way split zone detection: Left / Right / Top / Bottom
            if (pos.X < w * 0.28)
            {
                dir = SplitDropDirection.Left;
            }
            else if (pos.X > w * 0.72)
            {
                dir = SplitDropDirection.Right;
            }
            else if (pos.Y < h * 0.48)
            {
                dir = SplitDropDirection.Top;
            }
            else
            {
                dir = SplitDropDirection.Bottom;
            }
        }

        _tabDropDirection = dir;
        UpdateSplitDropPreviewTarget(dir, pos, w, h, isSecondary, isSplit);
    }

    internal void ShowSplitDropPreviewForVerification(SplitDropDirection dir, string tabLabel)
    {
        var w = Math.Max(320, Bounds.Width);
        var h = Math.Max(260, Bounds.Height);
        var (tx, ty, tw, th, arrow, hint) = ComputeSplitDropTargetRect(dir, w, h, isSecondary: false, isSplit: false);
        StopDropPreviewAnimation();
        _dropCurX = _dropTargetX = tx;
        _dropCurY = _dropTargetY = ty;
        _dropCurW = _dropTargetW = tw;
        _dropCurH = _dropTargetH = th;
        _dropCurOpacity = _dropTargetOpacity = 1.0;
        _dropCurScale = _dropTargetScale = 1.0;
        _dropHasRect = true;
        SplitDropArrowGlyph.Text = arrow;
        SplitDropHintText.Text = hint;
        ApplySplitDropRectToVisual();
        SplitDropOverlay.IsVisible = true;

        DragTabGhostLabel.Text = tabLabel;
        Canvas.SetLeft(DragTabGhost, Math.Max(16, tx + tw * 0.35));
        Canvas.SetTop(DragTabGhost, Math.Max(48, ty + th * 0.25));
        DragTabGhost.IsVisible = true;
    }

    private static (double X, double Y, double W, double H, string Arrow, string Hint) ComputeSplitDropTargetRect(
        SplitDropDirection dir, double w, double h, bool isSecondary, bool isSplit)
    {
        const double pad = 8.0;
        const double topY = 46.0;
        const double bottomPad = 12.0;
        var usableW = Math.Max(160.0, w - pad * 2.0);
        var usableH = Math.Max(120.0, h - topY - bottomPad);
        var halfW = Math.Max(150.0, usableW * 0.485);
        var halfH = Math.Max(120.0, usableH * 0.485);
        var zh = LocalizationService.IsChinese;

        return dir switch
        {
            SplitDropDirection.Left => (
                pad, topY, halfW, usableH, "←",
                isSecondary ? (zh ? "松开移回左栏" : "Drop to Move Left") : (zh ? "松开向左分栏" : "Drop to Split Left")),
            SplitDropDirection.Right => (
                w - pad - halfW, topY, halfW, usableH, "→",
                isSplit ? (zh ? "松开移入右栏" : "Drop to Move Right") : (zh ? "松开向右分栏" : "Drop to Split Right")),
            SplitDropDirection.Top => (
                pad, topY, usableW, halfH, "↑",
                isSecondary ? (zh ? "松开移回上栏" : "Drop to Move Up") : (zh ? "松开向上分栏" : "Drop to Split Top")),
            SplitDropDirection.Bottom => (
                pad, topY + usableH - halfH, usableW, halfH, "↓",
                isSplit ? (zh ? "松开移入下栏" : "Drop to Move Down") : (zh ? "松开向下分栏" : "Drop to Split Bottom")),
            _ => (pad, topY, halfW, usableH, "", ""),
        };
    }

    private void UpdateSplitDropPreviewTarget(
        SplitDropDirection dir, Point pointerPos, double w, double h, bool isSecondary, bool isSplit)
    {
        if (dir == SplitDropDirection.None)
        {
            if (_dropHasRect)
            {
                _dropTargetOpacity = 0.0;
                _dropTargetScale = 0.92;
                EnsureDropPreviewTimerRunning();
            }
            return;
        }

        var (tx, ty, tw, th, arrow, hint) = ComputeSplitDropTargetRect(dir, w, h, isSecondary, isSplit);
        SplitDropArrowGlyph.Text = arrow;
        SplitDropHintText.Text = hint;

        _dropTargetX = tx;
        _dropTargetY = ty;
        _dropTargetW = tw;
        _dropTargetH = th;
        _dropTargetOpacity = 1.0;
        _dropTargetScale = 1.0;

        if (!_dropHasRect)
        {
            // Bloom smoothly outward from a pointer-biased inset rect on first appearance
            var initW = Math.Max(90.0, tw * 0.62);
            var initH = Math.Max(70.0, th * 0.62);
            var centerX = tx + tw * 0.5;
            var centerY = ty + th * 0.5;
            var startCx = centerX + (pointerPos.X - centerX) * 0.35;
            var startCy = centerY + (pointerPos.Y - centerY) * 0.35;
            _dropCurX = startCx - initW * 0.5;
            _dropCurY = startCy - initH * 0.5;
            _dropCurW = initW;
            _dropCurH = initH;
            _dropCurOpacity = 0.0;
            _dropCurScale = 0.90;
            _dropVelX = _dropVelY = _dropVelW = _dropVelH = _dropVelOpacity = _dropVelScale = 0.0;
            _dropHasRect = true;
            ApplySplitDropRectToVisual();
            SplitDropOverlay.IsVisible = true;
        }

        EnsureDropPreviewTimerRunning();
    }

    private void EnsureDropPreviewTimerRunning()
    {
        if (_dropAnimTimer is not null)
        {
            return;
        }

        _dropLastTickUtc = DateTime.UtcNow;
        _dropAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, OnDropPreviewAnimTick);
        _dropAnimTimer.Start();
    }

    private void OnDropPreviewAnimTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _dropLastTickUtc).TotalSeconds, 0.001, 0.04);
        _dropLastTickUtc = now;

        // Slightly underdamped iOS-like spring (omega = 20 rad/s, zeta = 0.84) for silky glide + organic settle
        const double omega = 20.0;
        const double zeta = 0.84;
        StepSpring(ref _dropCurX, ref _dropVelX, _dropTargetX, omega, zeta, dt);
        StepSpring(ref _dropCurY, ref _dropVelY, _dropTargetY, omega, zeta, dt);
        StepSpring(ref _dropCurW, ref _dropVelW, _dropTargetW, omega, zeta, dt);
        StepSpring(ref _dropCurH, ref _dropVelH, _dropTargetH, omega, zeta, dt);
        StepSpring(ref _dropCurScale, ref _dropVelScale, _dropTargetScale, 22.0, 0.82, dt);
        StepSpring(ref _dropCurOpacity, ref _dropVelOpacity, _dropTargetOpacity, 24.0, 0.95, dt);

        _dropCurOpacity = Math.Clamp(_dropCurOpacity, 0.0, 1.0);
        _dropCurW = Math.Max(40.0, _dropCurW);
        _dropCurH = Math.Max(40.0, _dropCurH);
        _dropCurScale = Math.Clamp(_dropCurScale, 0.82, 1.06);

        ApplySplitDropRectToVisual();

        var settled =
            Math.Abs(_dropCurX - _dropTargetX) < 0.4 && Math.Abs(_dropVelX) < 1.5 &&
            Math.Abs(_dropCurY - _dropTargetY) < 0.4 && Math.Abs(_dropVelY) < 1.5 &&
            Math.Abs(_dropCurW - _dropTargetW) < 0.4 && Math.Abs(_dropVelW) < 1.5 &&
            Math.Abs(_dropCurH - _dropTargetH) < 0.4 && Math.Abs(_dropVelH) < 1.5 &&
            Math.Abs(_dropCurOpacity - _dropTargetOpacity) < 0.01 && Math.Abs(_dropVelOpacity) < 0.05 &&
            Math.Abs(_dropCurScale - _dropTargetScale) < 0.002 && Math.Abs(_dropVelScale) < 0.02;

        if (settled)
        {
            _dropCurX = _dropTargetX;
            _dropCurY = _dropTargetY;
            _dropCurW = _dropTargetW;
            _dropCurH = _dropTargetH;
            _dropCurOpacity = _dropTargetOpacity;
            _dropCurScale = _dropTargetScale;
            ApplySplitDropRectToVisual();

            if (_dropTargetOpacity <= 0.01)
            {
                SplitDropOverlay.IsVisible = false;
                _dropHasRect = false;
            }

            StopDropPreviewAnimation();
        }
    }

    private static void StepSpring(ref double value, ref double velocity, double target, double omega, double zeta, double dt)
    {
        var accel = (omega * omega) * (target - value) - 2.0 * zeta * omega * velocity;
        velocity += accel * dt;
        value += velocity * dt;
    }

    private void ApplySplitDropRectToVisual()
    {
        Canvas.SetLeft(SplitDropOverlay, _dropCurX);
        Canvas.SetTop(SplitDropOverlay, _dropCurY);
        SplitDropOverlay.Width = _dropCurW;
        SplitDropOverlay.Height = _dropCurH;
        SplitDropOverlay.Opacity = _dropCurOpacity;
        SplitDropOverlay.RenderTransform = TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"scale({_dropCurScale:0.###})"));
    }

    private void StopDropPreviewAnimation()
    {
        if (_dropAnimTimer is not null)
        {
            _dropAnimTimer.Stop();
            _dropAnimTimer = null;
        }
    }

    private void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragTab is null)
        {
            return;
        }

        var tab = _dragTab;
        var dropDir = _tabDropDirection;
        var wasDragging = _tabDragActive;

        ResetTabDragState();
        if (wasDragging)
        {
            e.Pointer.Capture(null);
            if (dropDir != SplitDropDirection.None && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.SplitOrMoveTabByDirection(tab, dropDir);
                e.Handled = true;
            }
        }
    }

    private void OnTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ResetTabDragState();
    }

    private void ResetTabDragState()
    {
        if (_dragTabBorder is not null)
        {
            _dragTabBorder.Opacity = 1.0;
            _dragTabBorder = null;
        }

        _dragTab = null;
        _tabDragActive = false;
        _tabDropDirection = SplitDropDirection.None;
        DragTabGhost.IsVisible = false;
        if (_dropHasRect && App.VisualVerification is null)
        {
            _dropTargetOpacity = 0.0;
            _dropTargetScale = 0.92;
            EnsureDropPreviewTimerRunning();
        }
        else
        {
            StopDropPreviewAnimation();
            _dropHasRect = false;
            SplitDropOverlay.Opacity = 0;
            SplitDropOverlay.IsVisible = false;
        }
    }

    private bool IsNearLeftSidebarJunction(Point splitterLocalPoint) =>
        _groupVm is { IsSecondaryPane: false }
        && splitterLocalPoint.X <= TxJunctionHitWidth
        && TopLevel.GetTopLevel(this) is MainWindow;

    // VS Code TX Horizontal Sash & Left T-Junction Dual-Axis Resizer
    private void OnTxSplitterPointerEntered(object? sender, PointerEventArgs e)
    {
        SetTxSashHighlighted(true);
        UpdateTxJunctionHover(e.GetPosition(TxDragSplitter));
    }

    private void OnTxSplitterPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_draggingTx)
        {
            SetTxSashHighlighted(false);
            if (TopLevel.GetTopLevel(this) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            TxDragSplitter.Cursor = CursorVertical;
        }
    }

    private void OnTxSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_activeSession is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTx = true;
        var win = TopLevel.GetTopLevel(this) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(this);
        _dragStartX = winPos.X;
        _dragStartY = winPos.Y;
        _dragStartHeight = BeginExternalTxResize();
        _draggingTxJunction = win is not null && IsNearLeftSidebarJunction(e.GetPosition(TxDragSplitter));
        if (_draggingTxJunction && win is not null)
        {
            _dragStartSidebarWidth = win.BeginExternalSidebarResize();
            win.SetSidebarSashHighlighted(true);
            TxDragSplitter.Cursor = CursorJunction;
        }

        SetTxSashHighlighted(true);
        e.Pointer.Capture(TxDragSplitter);
        e.Handled = true;
    }

    private void OnTxSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingTx)
        {
            UpdateTxJunctionHover(e.GetPosition(TxDragSplitter));
            return;
        }

        var win = TopLevel.GetTopLevel(this) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(this);
        ApplyExternalTxResize(_dragStartHeight, winPos.Y - _dragStartY);
        if (_draggingTxJunction && win is not null)
        {
            win.ApplyExternalSidebarResize(_dragStartSidebarWidth, winPos.X - _dragStartX);
        }
    }

    private void OnTxSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingTx)
        {
            _draggingTx = false;
            _draggingTxJunction = false;
            e.Pointer.Capture(null);
            SetTxSashHighlighted(false);
            if (TopLevel.GetTopLevel(this) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            TxDragSplitter.Cursor = CursorVertical;
        }
    }

    private void OnTxSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingTx)
        {
            _draggingTx = false;
            _draggingTxJunction = false;
            SetTxSashHighlighted(false);
            if (TopLevel.GetTopLevel(this) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            TxDragSplitter.Cursor = CursorVertical;
        }
    }

    private void UpdateTxJunctionHover(Point localPoint)
    {
        var nearJunction = IsNearLeftSidebarJunction(localPoint);
        TxDragSplitter.Cursor = nearJunction ? CursorJunction : CursorVertical;
        if (TopLevel.GetTopLevel(this) is MainWindow mw)
        {
            mw.SetSidebarSashHighlighted(nearJunction);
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
            if (canRecall && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm && mainVm.SendHistory.Count > 0)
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

    private async void OnSaveRxDisplayClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await SaveRxDisplayAsync();
        }
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"保存显示内容失败: {ex.Message}", ToastKind.Error);
            }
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
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnPasteRxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeSession is null || !_activeSession.IsConnected)
            {
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                var text = await clipboard.TryGetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                    await _activeSession.SendRawTerminalBytesAsync(bytes);
                    TerminalControl.Focus();
                }
            }
        }
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"粘贴发送失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnCopyTxClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.IsNullOrEmpty(SendInputBox.SelectedText) ? SendInputBox.Text : SendInputBox.SelectedText;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null && !string.IsNullOrEmpty(text))
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"复制失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnPasteTxClick(object? sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel mainVm)
            {
                mainVm.ShowToast($"粘贴失败: {ex.Message}", ToastKind.Error);
            }
        }
    }
}
