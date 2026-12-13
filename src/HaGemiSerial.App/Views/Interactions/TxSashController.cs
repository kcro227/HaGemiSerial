using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates the single workspace-level VS Code bottom-panel horizontal sash controller.
/// Captures the pointer on the always-visible workspace host (<c>WorkspaceColumnGrid</c>) so dragging
/// smoothly across hide/collapse/expand thresholds never loses pointer capture when the splitter or
/// bottom restore edge toggles visibility, while keeping 0px dead gap when TX is hidden.
/// </summary>
internal sealed class TxSashController
{
    private const double JunctionHitWidth = 14.0;
    private const double HeaderHeight = SessionDocumentViewModel.TxHeaderHeight;
    private const double HideSnapThreshold = 26.0;
    private const double CollapseSnapThreshold = 76.0;
    private const double MinExpandedBodyHeight = 52.0;

    private static readonly Cursor CursorVertical = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private readonly Control _captureHost;
    private readonly Border _splitter;
    private readonly Border _restoreEdge;
    private readonly Border _sashLine;
    private readonly Border _txCard;
    private readonly Func<MainWindowViewModel?> _getMainVm;

    private bool _draggingTx;
    private bool _draggingJunction;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartTotalHeight;
    private double _dragStartSidebarWidth;

    public bool IsDragging => _draggingTx;

    public TxSashController(
        Control captureHost,
        Border splitter,
        Border restoreEdge,
        Border sashLine,
        Border txCard,
        Func<MainWindowViewModel?> getMainVm)
    {
        _captureHost = captureHost;
        _splitter = splitter;
        _restoreEdge = restoreEdge;
        _sashLine = sashLine;
        _txCard = txCard;
        _getMainVm = getMainVm;
    }

    private SessionDocumentViewModel? GetActiveSession() => _getMainVm()?.ActiveSession;

    public bool TryGetSashYInWindow(Visual window, out double centerY)
    {
        centerY = 0;
        var activeHandle = _splitter.IsEffectivelyVisible
            ? _splitter
            : (_restoreEdge.IsEffectivelyVisible ? _restoreEdge : null);
        if (activeHandle is null || activeHandle.Bounds.Height <= 0) return false;

        var origin = activeHandle.TranslatePoint(new Point(0, activeHandle.Bounds.Height / 2.0), window);
        if (origin is null) return false;

        centerY = origin.Value.Y;
        return true;
    }

    public void SetHighlighted(bool highlighted)
    {
        // Distraction-free sash: keep divider bar transparent (OS resize cursor indicates active hit area)
        _sashLine.Background = Brushes.Transparent;
    }

    public double BeginExternalResize()
    {
        var session = GetActiveSession();
        if (session is null || session.IsTxHidden) return 0.0;
        if (_txCard.IsEffectivelyVisible && _txCard.Bounds.Height > 0)
        {
            return _txCard.Bounds.Height;
        }

        return session.IsTxCollapsed ? HeaderHeight : HeaderHeight + session.TxBodyHeight;
    }

    public void ApplyExternalResize(double startTotalHeight, double deltaY)
    {
        var session = GetActiveSession();
        if (session is null || !session.HasTerminal || session.IsTerminalMode) return;

        // Dragging UP produces negative deltaY -> increases TX total height; dragging DOWN decreases it.
        var wantTotal = startTotalHeight - deltaY;
        var maxTotal = Math.Max(HeaderHeight + 80.0, _captureHost.Bounds.Height - 130.0);

        if (wantTotal < HideSnapThreshold)
        {
            // Snap completely hidden (0px gap), keeping pointer capture on _captureHost so dragging back UP re-opens!
            session.IsTxHidden = true;
        }
        else if (wantTotal < CollapseSnapThreshold)
        {
            session.IsTxHidden = false;
            session.IsTxCollapsed = true;
        }
        else
        {
            session.IsTxHidden = false;
            session.IsTxCollapsed = false;
            var clampedTotal = Math.Clamp(wantTotal, HeaderHeight + MinExpandedBodyHeight, maxTotal);
            session.TxBodyHeight = Math.Round(clampedTotal - HeaderHeight);
        }
    }

    public void OnHandlePointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Border handle) return;
        SetHighlighted(true);
        UpdateJunctionHover(handle, e.GetPosition(handle));
    }

    public void OnHandlePointerExited(object? sender)
    {
        if (!_draggingTx)
        {
            SetHighlighted(false);
            if (TopLevel.GetTopLevel(_captureHost) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            if (sender is Border handle)
            {
                handle.Cursor = CursorVertical;
            }
        }
    }

    public void OnHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border handle
            || GetActiveSession() is not { HasTerminal: true, IsTerminalMode: false }
            || !e.GetCurrentPoint(_captureHost).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTx = true;
        var win = TopLevel.GetTopLevel(_captureHost) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(_captureHost);
        _dragStartX = winPos.X;
        _dragStartY = winPos.Y;
        _dragStartTotalHeight = BeginExternalResize();
        _draggingJunction = win is not null && IsNearLeftSidebarJunction(e.GetPosition(handle));
        if (_draggingJunction && win is not null)
        {
            _dragStartSidebarWidth = win.BeginExternalSidebarResize();
            win.SetSidebarSashHighlighted(true);
            _captureHost.Cursor = CursorJunction;
        }
        else
        {
            _captureHost.Cursor = CursorVertical;
        }

        SetHighlighted(true);
        // Capture on the always-visible WorkspaceColumnGrid so toggling splitter/restore-edge visibility never cancels drag!
        e.Pointer.Capture(_captureHost);
        e.Handled = true;
    }

    public void OnHostPointerMoved(PointerEventArgs e)
    {
        if (!_draggingTx) return;

        var win = TopLevel.GetTopLevel(_captureHost) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(_captureHost);
        ApplyExternalResize(_dragStartTotalHeight, winPos.Y - _dragStartY);
        if (_draggingJunction && win is not null)
        {
            win.ApplyExternalSidebarResize(_dragStartSidebarWidth, winPos.X - _dragStartX);
        }
    }

    public void OnHostPointerReleased(PointerReleasedEventArgs e)
    {
        if (!_draggingTx) return;

        _draggingTx = false;
        _draggingJunction = false;
        e.Pointer.Capture(null);
        _captureHost.Cursor = Cursor.Default;
        _splitter.Cursor = CursorVertical;
        _restoreEdge.Cursor = CursorVertical;
        SetHighlighted(false);
        if (TopLevel.GetTopLevel(_captureHost) is MainWindow mw)
        {
            mw.SetSidebarSashHighlighted(false);
        }

        if (GetActiveSession() is { } session)
        {
            if (session.IsTxHidden)
            {
                session.IsTxCollapsed = false;
            }

            _getMainVm()?.UpdateTxLayout(session.TxBodyHeight, session.IsTxCollapsed, session.IsTxHidden);
        }

        e.Handled = true;
    }

    public void OnHostPointerCaptureLost()
    {
        if (!_draggingTx) return;

        _draggingTx = false;
        _draggingJunction = false;
        _captureHost.Cursor = Cursor.Default;
        _splitter.Cursor = CursorVertical;
        _restoreEdge.Cursor = CursorVertical;
        SetHighlighted(false);
        if (TopLevel.GetTopLevel(_captureHost) is MainWindow mw)
        {
            mw.SetSidebarSashHighlighted(false);
        }
    }

    public void OnHandleDoubleTapped(TappedEventArgs e)
    {
        var session = GetActiveSession();
        if (session is null || session.IsDraft || session.IsTerminalMode) return;

        if (session.IsTxHidden || session.IsTxCollapsed)
        {
            session.IsTxHidden = false;
            session.IsTxCollapsed = false;
        }
        else
        {
            session.IsTxHidden = true;
        }

        e.Handled = true;
    }

    private bool IsNearLeftSidebarJunction(Point handleLocalPoint) =>
        handleLocalPoint.X <= JunctionHitWidth
        && TopLevel.GetTopLevel(_captureHost) is MainWindow;

    private void UpdateJunctionHover(Border handle, Point localPoint)
    {
        var nearJunction = IsNearLeftSidebarJunction(localPoint);
        handle.Cursor = nearJunction ? CursorJunction : CursorVertical;
        if (TopLevel.GetTopLevel(_captureHost) is MainWindow mw)
        {
            mw.SetSidebarSashHighlighted(nearJunction);
        }
    }
}
