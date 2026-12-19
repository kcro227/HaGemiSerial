using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates the single workspace-level VS Code bottom-panel horizontal sash controller.
/// Captures the pointer on the always-visible workspace host (<c>WorkspaceColumnGrid</c>) so dragging
/// smoothly across hide/collapse/expand thresholds never loses pointer capture, and coordinates
/// 4-way dual-axis resizing with any intersecting vertical sash (sidebar or left/right split dividers).
/// </summary>
internal sealed class TxSashController
{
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
    private bool _externalDragging;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartTotalHeight;
    private List<ActiveOrthogonalDrag>? _orthogonalDrags;

    public bool IsDragging => _draggingTx || _externalDragging;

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

    public OrthogonalSashHandle CreateOrthogonalHandle() => new()
    {
        IsVerticalDrag = true,
        GetBoundsInWindow = win =>
        {
            var activeHandle = _splitter.IsEffectivelyVisible
                ? _splitter
                : (_restoreEdge.IsEffectivelyVisible ? _restoreEdge : null);
            return activeHandle is not null
                ? OrthogonalSashHandle.TryGetControlRectInWindow(activeHandle, win)
                : null;
        },
        BeginDrag = () =>
        {
            _externalDragging = true;
            return BeginExternalResize();
        },
        ApplyDelta = (state, deltaY) => ApplyExternalResize((double)state, deltaY),
        EndDrag = () =>
        {
            _externalDragging = false;
            CommitTxLayoutAfterResize();
        },
    };

    public void SetHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", Application.Current.ActualThemeVariant, out var res) == true && res is IBrush focusBrush)
        {
            _sashLine.Background = focusBrush;
        }
        else
        {
            _sashLine.Background = Brushes.Transparent;
        }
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

    public void CommitTxLayoutAfterResize()
    {
        if (GetActiveSession() is { } session)
        {
            if (session.IsTxHidden)
            {
                session.IsTxCollapsed = false;
            }

            _getMainVm()?.UpdateTxLayout(session.TxBodyHeight, session.IsTxCollapsed, session.IsTxHidden);
        }
    }

    public void OnHandlePointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Border handle) return;
        SetHighlighted(true);
        UpdateJunctionHover(handle, e);
    }

    public void OnHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingTx && sender is Border handle)
        {
            UpdateJunctionHover(handle, e);
        }
    }

    public void OnHandlePointerExited(object? sender)
    {
        if (!_draggingTx)
        {
            SetHighlighted(false);
            if (sender is Border handle)
            {
                handle.Cursor = CursorVertical;
            }
        }
    }

    public void OnHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border
            || e.ClickCount >= 2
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

        _orthogonalDrags = null;
        if (win is not null)
        {
            var matches = win.FindIntersectingOrthogonalSashes(winPos, wantVerticalDrag: false);
            if (matches.Count > 0)
            {
                _orthogonalDrags = new List<ActiveOrthogonalDrag>(matches.Count);
                foreach (var m in matches)
                {
                    _orthogonalDrags.Add(new ActiveOrthogonalDrag(m, m.BeginDrag()));
                }

                _captureHost.Cursor = CursorJunction;
            }
            else
            {
                _captureHost.Cursor = CursorVertical;
            }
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
        if (_orthogonalDrags is not null)
        {
            var dx = winPos.X - _dragStartX;
            foreach (var partner in _orthogonalDrags)
            {
                partner.Handle.ApplyDelta(partner.State, dx);
            }
        }
    }

    public void OnHostPointerReleased(PointerReleasedEventArgs e)
    {
        if (!_draggingTx) return;

        _draggingTx = false;
        e.Pointer.Capture(null);
        FinishOrthogonalDrags();
        _captureHost.Cursor = Cursor.Default;
        _splitter.Cursor = CursorVertical;
        _restoreEdge.Cursor = CursorVertical;
        SetHighlighted(false);
        CommitTxLayoutAfterResize();
        e.Handled = true;
    }

    public void OnHostPointerCaptureLost()
    {
        if (!_draggingTx) return;

        _draggingTx = false;
        FinishOrthogonalDrags();
        _captureHost.Cursor = Cursor.Default;
        _splitter.Cursor = CursorVertical;
        _restoreEdge.Cursor = CursorVertical;
        SetHighlighted(false);
        CommitTxLayoutAfterResize();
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

    private void FinishOrthogonalDrags()
    {
        if (_orthogonalDrags is not null)
        {
            foreach (var partner in _orthogonalDrags)
            {
                partner.Handle.EndDrag?.Invoke();
            }

            _orthogonalDrags = null;
        }
    }

    private void UpdateJunctionHover(Border handle, PointerEventArgs e)
    {
        if (TopLevel.GetTopLevel(_captureHost) is MainWindow mw)
        {
            var matches = mw.FindIntersectingOrthogonalSashes(e.GetPosition(mw), wantVerticalDrag: false);
            handle.Cursor = matches.Count > 0 ? CursorJunction : CursorVertical;
        }
        else
        {
            handle.Cursor = CursorVertical;
        }
    }
}
