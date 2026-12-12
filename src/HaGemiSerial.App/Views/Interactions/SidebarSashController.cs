using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates VS Code sidebar vertical sash dragging and orthogonal T-junction
/// dual-axis resizing coordinated with the primary editor group's TX sash.
/// </summary>
internal sealed class SidebarSashController
{
    private const double JunctionHitRadius = 12.0;
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private readonly Visual _window;
    private readonly Border _splitter;
    private readonly Border _sashLine;
    private readonly Func<EditorGroupView?> _getPrimaryGroupView;
    private readonly Func<MainWindowViewModel?> _getVm;

    private bool _draggingSidebar;
    private bool _draggingJunction;
    private double _dragStartX;
    private double _dragStartY;
    private double _startWidth;
    private double _junctionStartTxHeight;

    public SidebarSashController(
        Visual window,
        Border splitter,
        Border sashLine,
        Func<EditorGroupView?> getPrimaryGroupView,
        Func<MainWindowViewModel?> getVm)
    {
        _window = window;
        _splitter = splitter;
        _sashLine = sashLine;
        _getPrimaryGroupView = getPrimaryGroupView;
        _getVm = getVm;
    }

    public void SetHighlighted(bool highlighted)
    {
        // Distraction-free sash: keep divider bar transparent (OS resize cursor indicates active hit area)
        _sashLine.Background = Brushes.Transparent;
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
            vm.SidebarWidth = Math.Clamp(want, 200, 620);
        }
    }

    public void OnPointerEntered(PointerEventArgs e)
    {
        SetHighlighted(true);
        UpdateJunctionHover(e.GetPosition(_window));
    }

    public void OnPointerExited()
    {
        if (!_draggingSidebar)
        {
            SetHighlighted(false);
            _getPrimaryGroupView()?.SetTxSashHighlighted(false);
            _splitter.Cursor = CursorHorizontal;
        }
    }

    public void OnPointerPressed(PointerPressedEventArgs e)
    {
        var vm = _getVm();
        if (vm is null || !e.GetCurrentPoint(_window).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = e.GetPosition(_window);
        _draggingSidebar = true;
        _dragStartX = pos.X;
        _dragStartY = pos.Y;
        _startWidth = vm.ShowSidebar ? vm.SidebarWidth : 0;
        _draggingJunction = IsNearTxJunction(pos);
        if (_draggingJunction && _getPrimaryGroupView() is { } primaryView)
        {
            _junctionStartTxHeight = primaryView.BeginExternalTxResize();
            primaryView.SetTxSashHighlighted(true);
            _splitter.Cursor = CursorJunction;
        }

        SetHighlighted(true);
        e.Pointer.Capture(_splitter);
        e.Handled = true;
    }

    public void OnPointerMoved(PointerEventArgs e)
    {
        var pos = e.GetPosition(_window);
        if (!_draggingSidebar)
        {
            UpdateJunctionHover(pos);
            return;
        }

        ApplyExternalResize(_startWidth, pos.X - _dragStartX);
        if (_draggingJunction)
        {
            _getPrimaryGroupView()?.ApplyExternalTxResize(_junctionStartTxHeight, pos.Y - _dragStartY);
        }
    }

    public void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_draggingSidebar)
        {
            _draggingSidebar = false;
            _draggingJunction = false;
            e.Pointer.Capture(null);
            SetHighlighted(false);
            _getPrimaryGroupView()?.SetTxSashHighlighted(false);
            _splitter.Cursor = CursorHorizontal;
        }
    }

    public void OnPointerCaptureLost()
    {
        if (_draggingSidebar)
        {
            _draggingSidebar = false;
            _draggingJunction = false;
            SetHighlighted(false);
            _getPrimaryGroupView()?.SetTxSashHighlighted(false);
            _splitter.Cursor = CursorHorizontal;
        }
    }

    private bool IsNearTxJunction(Point windowPoint) =>
        _getPrimaryGroupView() is { } primaryView
        && primaryView.TryGetTxSashYInWindow(_window, out var txSashY)
        && Math.Abs(windowPoint.Y - txSashY) <= JunctionHitRadius;

    private void UpdateJunctionHover(Point windowPoint)
    {
        var nearJunction = IsNearTxJunction(windowPoint);
        _splitter.Cursor = nearJunction ? CursorJunction : CursorHorizontal;
        _getPrimaryGroupView()?.SetTxSashHighlighted(nearJunction);
    }
}
