using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates horizontal TX sash resizing and left T-junction dual-axis resize
/// coordinated with <see cref="MainWindow"/>'s sidebar sash.
/// </summary>
internal sealed class TxSashController
{
    private const double JunctionHitWidth = 14.0;
    private static readonly Cursor CursorVertical = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private readonly Control _hostView;
    private readonly Border _splitter;
    private readonly Border _sashLine;
    private readonly Grid _txBodyGrid;
    private readonly Func<EditorGroupViewModel?> _getGroupVm;
    private readonly Func<SessionDocumentViewModel?> _getActiveSession;
    private readonly Func<MainWindowViewModel?> _getMainVm;

    private bool _draggingTx;
    private bool _draggingJunction;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartHeight;
    private double _dragStartSidebarWidth;

    public TxSashController(
        Control hostView,
        Border splitter,
        Border sashLine,
        Grid txBodyGrid,
        Func<EditorGroupViewModel?> getGroupVm,
        Func<SessionDocumentViewModel?> getActiveSession,
        Func<MainWindowViewModel?> getMainVm)
    {
        _hostView = hostView;
        _splitter = splitter;
        _sashLine = sashLine;
        _txBodyGrid = txBodyGrid;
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

    public double BeginExternalResize() =>
        _getActiveSession() is { IsTxHidden: false, IsTxCollapsed: false } ? _txBodyGrid.Height : 0;

    public void ApplyExternalResize(double startHeight, double deltaY)
    {
        var session = _getActiveSession();
        if (session is null) return;

        var want = startHeight - deltaY;
        var startedCollapsed = startHeight <= 0.5;
        if (startedCollapsed)
        {
            if (want >= 32)
            {
                // Dragged up from collapsed bar: expand smoothly
                session.IsTxHidden = false;
                session.IsTxCollapsed = false;
                var maxH = Math.Max(100, _hostView.Bounds.Height - 240);
                _txBodyGrid.Height = Math.Clamp(want, 52, maxH);
                _getMainVm()?.UpdateTxLayout(_txBodyGrid.Height, isCollapsed: false, isHidden: false);
            }
            else if (want <= -28)
            {
                // Deliberately dragged downward past collapsed bar: completely hide TX
                session.IsTxCollapsed = false;
                session.IsTxHidden = true;
                OnPointerCaptureLost();
            }

            return;
        }

        if (want < -20)
        {
            // Deliberately dragged 20px past the bottom of the card: completely hide TX
            session.IsTxCollapsed = false;
            session.IsTxHidden = true;
            OnPointerCaptureLost();
        }
        else if (want < 52)
        {
            session.IsTxHidden = false;
            session.IsTxCollapsed = true;
        }
        else
        {
            session.IsTxHidden = false;
            session.IsTxCollapsed = false;
            var maxH = Math.Max(100, _hostView.Bounds.Height - 240);
            _txBodyGrid.Height = Math.Clamp(want, 52, maxH);
            _getMainVm()?.UpdateTxLayout(_txBodyGrid.Height, isCollapsed: false, isHidden: false);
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
        _dragStartHeight = BeginExternalResize();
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
        ApplyExternalResize(_dragStartHeight, winPos.Y - _dragStartY);
        if (!_draggingTx)
        {
            e.Pointer.Capture(null);
            return;
        }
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
