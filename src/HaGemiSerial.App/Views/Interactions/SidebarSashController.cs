using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates VS Code sidebar vertical sash dragging and universal orthogonal T-junction
/// dual-axis resizing with ANY intersecting horizontal sash (shared TX sash OR top/bottom split dividers).
/// </summary>
internal sealed class SidebarSashController
{
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private readonly MainWindow _window;
    private readonly Border _splitter;
    private readonly Border _sashLine;
    private readonly Func<MainWindowViewModel?> _getVm;

    private SashDragFrame? _drag;
    private double _dragStartX;
    private double _dragStartY;
    private double _startWidth;
    private List<ActiveOrthogonalDrag>? _orthogonalDrags;

    public SidebarSashController(
        MainWindow window,
        Border splitter,
        Border sashLine,
        Func<MainWindowViewModel?> getVm)
    {
        _window = window;
        _splitter = splitter;
        _sashLine = sashLine;
        _getVm = getVm;
    }

    public OrthogonalSashHandle CreateOrthogonalHandle() => new()
    {
        IsVerticalDrag = false,
        GetBoundsInWindow = win => OrthogonalSashHandle.TryGetControlRectInWindow(_splitter, win),
        BeginDrag = () => BeginResize(),
        EndDrag = () => _getVm()?.CommitSidebarResize(),
        ApplyDelta = (state, deltaX) => ApplyExternalResize((double)state, deltaX),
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

    private double BeginResize()
    {
        _getVm()?.BeginSidebarResize();
        return BeginExternalResize();
    }

    public double BeginExternalResize() =>
        _getVm() is { ShowSidebar: true } vm ? vm.SidebarWidth : 0;

    public void ApplyExternalResize(double startWidth, double deltaX)
    {
        var vm = _getVm();
        if (vm is null) return;

        var want = startWidth + deltaX;
        if (want < 120)
        {
            vm.IsLeftDrawerOpen = false;
        }
        else
        {
            vm.IsLeftDrawerOpen = true;
            var width = Math.Round(Math.Clamp(want, 200, 620));
            if (Math.Abs(width - vm.SidebarWidth) >= 1) vm.SidebarWidth = width;
        }
    }

    public void OnPointerEntered(PointerEventArgs e)
    {
        SetHighlighted(true);
        UpdateJunctionHover(e.GetPosition(_window));
    }

    public void OnPointerExited()
    {
        if (_drag is null)
        {
            SetHighlighted(false);
            _splitter.Cursor = CursorHorizontal;
        }
    }

    public void OnPointerPressed(PointerPressedEventArgs e)
    {
        var vm = _getVm();
        if (_drag is not null || vm is null || !e.GetCurrentPoint(_window).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = e.GetPosition(_window);
        _drag = new SashDragFrame(_window, ApplyPosition);
        _dragStartX = pos.X;
        _dragStartY = pos.Y;
        _startWidth = BeginResize();

        _orthogonalDrags = null;
        var matches = _window.FindIntersectingOrthogonalSashes(pos, wantVerticalDrag: true);
        if (matches.Count > 0)
        {
            _orthogonalDrags = new List<ActiveOrthogonalDrag>(matches.Count);
            foreach (var m in matches)
            {
                _orthogonalDrags.Add(new ActiveOrthogonalDrag(m, m.BeginDrag()));
            }

            _splitter.Cursor = CursorJunction;
        }
        else
        {
            _splitter.Cursor = CursorHorizontal;
        }

        SetHighlighted(true);
        e.Pointer.Capture(_splitter);
        e.Handled = true;
    }

    public void OnPointerMoved(PointerEventArgs e)
    {
        var pos = e.GetPosition(_window);
        if (_drag is null)
        {
            UpdateJunctionHover(pos);
            return;
        }

        _drag.Move(pos);
        e.Handled = true;
    }

    private void ApplyPosition(Point pos)
    {
        ApplyExternalResize(_startWidth, pos.X - _dragStartX);
        if (_orthogonalDrags is not null)
        {
            var dy = pos.Y - _dragStartY;
            foreach (var partner in _orthogonalDrags)
            {
                partner.Handle.ApplyDelta(partner.State, dy);
            }
        }
    }

    public void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag is null) return;
        FinishDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    public void OnPointerCaptureLost() => FinishDrag();

    private void FinishDrag()
    {
        if (_drag is not { } drag) return;
        _drag = null;
        drag.Flush();
        FinishOrthogonalDrags();
        _getVm()?.CommitSidebarResize();
        SetHighlighted(false);
        _splitter.Cursor = CursorHorizontal;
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

    private void UpdateJunctionHover(Point windowPoint)
    {
        var matches = _window.FindIntersectingOrthogonalSashes(windowPoint, wantVerticalDrag: true);
        _splitter.Cursor = matches.Count > 0 ? CursorJunction : CursorHorizontal;
    }
}
