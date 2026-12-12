using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates VS Code bottom-panel horizontal sash resizing (mirroring <see cref="SidebarSashController"/>):
/// the sash stays docked along the bottom edge when TX is hidden so users can drag it back up smoothly,
/// tracks the pointer 1:1 without losing capture across hide/collapse/expand thresholds, and supports
/// left T-junction dual-axis resizing with <see cref="MainWindow"/>'s sidebar sash.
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

    private readonly Control _hostView;
    private readonly Border _splitter;
    private readonly Border _sashLine;
    private readonly Border _txCard;
    private readonly Func<EditorGroupViewModel?> _getGroupVm;
    private readonly Func<SessionDocumentViewModel?> _getActiveSession;
    private readonly Func<MainWindowViewModel?> _getMainVm;

    private bool _draggingTx;
    private bool _draggingJunction;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartTotalHeight;
    private double _dragStartSidebarWidth;

    public bool IsDragging => _draggingTx;

    public TxSashController(
        Control hostView,
        Border splitter,
        Border sashLine,
        Border txCard,
        Func<EditorGroupViewModel?> getGroupVm,
        Func<SessionDocumentViewModel?> getActiveSession,
        Func<MainWindowViewModel?> getMainVm)
    {
        _hostView = hostView;
        _splitter = splitter;
        _sashLine = sashLine;
        _txCard = txCard;
        _getGroupVm = getGroupVm;
        _getActiveSession = getActiveSession;
        _getMainVm = getMainVm;
    }

    public bool TryGetSashYInWindow(Visual window, out double centerY)
    {
        centerY = 0;
        if (!_splitter.IsEffectivelyVisible || _splitter.Bounds.Height <= 0) return false;

        var origin = _splitter.TranslatePoint(new Point(0, _splitter.Bounds.Height / 2.0), window);
        if (origin is null) return false;

        centerY = origin.Value.Y;
        return true;
    }

    public void SetHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            _sashLine.Background = b;
        }
        else if (!_draggingTx)
        {
            _sashLine.Background = Brushes.Transparent;
        }
    }

    public double BeginExternalResize()
    {
        var session = _getActiveSession();
        if (session is null || session.IsTxHidden) return 0.0;
        if (_txCard.IsEffectivelyVisible && _txCard.Bounds.Height > 0)
        {
            return _txCard.Bounds.Height;
        }

        return session.IsTxCollapsed ? HeaderHeight : HeaderHeight + session.TxBodyHeight;
    }

    public void ApplyExternalResize(double startTotalHeight, double deltaY)
    {
        var session = _getActiveSession();
        if (session is null) return;

        // Dragging UP produces negative deltaY -> increases TX total height; dragging DOWN decreases it.
        var wantTotal = startTotalHeight - deltaY;
        var maxTotal = Math.Max(HeaderHeight + 80.0, _hostView.Bounds.Height - 130.0);

        if (wantTotal < HideSnapThreshold)
        {
            // Snap completely hidden (docked to bottom edge), keeping pointer capture so dragging back UP re-opens!
            session.IsTxHidden = true;
        }
        else if (wantTotal < CollapseSnapThreshold)
        {
            // Snap cleanly to the compact 1-line Quick-Send bar
            session.IsTxHidden = false;
            session.IsTxCollapsed = true;
        }
        else
        {
            // Smooth 1:1 continuous pixel resize following the cursor
            session.IsTxHidden = false;
            session.IsTxCollapsed = false;
            var clampedTotal = Math.Clamp(wantTotal, HeaderHeight + MinExpandedBodyHeight, maxTotal);
            session.TxBodyHeight = Math.Round(clampedTotal - HeaderHeight);
        }
    }

    public void OnPointerEntered(PointerEventArgs e)
    {
        SetHighlighted(true);
        UpdateJunctionHover(e.GetPosition(_splitter));
    }

    public void OnPointerExited()
    {
        if (!_draggingTx)
        {
            SetHighlighted(false);
            if (TopLevel.GetTopLevel(_hostView) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            _splitter.Cursor = CursorVertical;
        }
    }

    public void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_getActiveSession() is null || !e.GetCurrentPoint(_hostView).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTx = true;
        var win = TopLevel.GetTopLevel(_hostView) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(_hostView);
        _dragStartX = winPos.X;
        _dragStartY = winPos.Y;
        _dragStartTotalHeight = BeginExternalResize();
        _draggingJunction = win is not null && IsNearLeftSidebarJunction(e.GetPosition(_splitter));
        if (_draggingJunction && win is not null)
        {
            _dragStartSidebarWidth = win.BeginExternalSidebarResize();
            win.SetSidebarSashHighlighted(true);
            _splitter.Cursor = CursorJunction;
        }

        SetHighlighted(true);
        e.Pointer.Capture(_splitter);
        e.Handled = true;
    }

    public void OnPointerMoved(PointerEventArgs e)
    {
        if (!_draggingTx)
        {
            UpdateJunctionHover(e.GetPosition(_splitter));
            return;
        }

        var win = TopLevel.GetTopLevel(_hostView) as MainWindow;
        var winPos = win is not null ? e.GetPosition(win) : e.GetPosition(_hostView);
        ApplyExternalResize(_dragStartTotalHeight, winPos.Y - _dragStartY);
        if (_draggingJunction && win is not null)
        {
            win.ApplyExternalSidebarResize(_dragStartSidebarWidth, winPos.X - _dragStartX);
        }
    }

    public void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_draggingTx)
        {
            _draggingTx = false;
            _draggingJunction = false;
            e.Pointer.Capture(null);
            SetHighlighted(false);
            if (TopLevel.GetTopLevel(_hostView) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            _splitter.Cursor = CursorVertical;
            if (_getActiveSession() is { } session)
            {
                if (session.IsTxHidden)
                {
                    session.IsTxCollapsed = false;
                }

                _getMainVm()?.UpdateTxLayout(session.TxBodyHeight, session.IsTxCollapsed, session.IsTxHidden);
            }

            e.Handled = true;
        }
    }

    public void OnPointerCaptureLost()
    {
        if (_draggingTx)
        {
            _draggingTx = false;
            _draggingJunction = false;
            SetHighlighted(false);
            if (TopLevel.GetTopLevel(_hostView) is MainWindow mw)
            {
                mw.SetSidebarSashHighlighted(false);
            }

            _splitter.Cursor = CursorVertical;
        }
    }

    public void OnDoubleTapped(TappedEventArgs e)
    {
        var session = _getActiveSession();
        if (session is null || session.IsDraft) return;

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

    private bool IsNearLeftSidebarJunction(Point splitterLocalPoint) =>
        _getGroupVm() is { IsSecondaryPane: false }
        && splitterLocalPoint.X <= JunctionHitWidth
        && TopLevel.GetTopLevel(_hostView) is MainWindow;

    private void UpdateJunctionHover(Point localPoint)
    {
        var nearJunction = IsNearLeftSidebarJunction(localPoint);
        _splitter.Cursor = nearJunction ? CursorJunction : CursorVertical;
        if (TopLevel.GetTopLevel(_hostView) is MainWindow mw)
        {
            mw.SetSidebarSashHighlighted(nearJunction);
        }
    }
}
