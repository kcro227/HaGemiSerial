using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates 4-way tab drag-to-split / cross-pane movement, ghost pill positioning,
/// and spring-damper physics animation for the split drop preview overlay in <see cref="EditorGroupView"/>.
/// </summary>
internal sealed class TabDragSplitController
{
    private readonly Control _hostView;
    private readonly Border _dragTabGhost;
    private readonly TextBlock _dragTabGhostLabel;
    private readonly Ellipse _dragTabGhostDot;
    private readonly Border _splitDropOverlay;
    private readonly TextBlock _splitDropArrowGlyph;
    private readonly TextBlock _splitDropHintText;
    private readonly Func<EditorGroupViewModel?> _getGroupVm;
    private readonly Func<MainWindowViewModel?> _getMainVm;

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

    public TabDragSplitController(
        Control hostView,
        Border dragTabGhost,
        TextBlock dragTabGhostLabel,
        Ellipse dragTabGhostDot,
        Border splitDropOverlay,
        TextBlock splitDropArrowGlyph,
        TextBlock splitDropHintText,
        Func<EditorGroupViewModel?> getGroupVm,
        Func<MainWindowViewModel?> getMainVm)
    {
        _hostView = hostView;
        _dragTabGhost = dragTabGhost;
        _dragTabGhostLabel = dragTabGhostLabel;
        _dragTabGhostDot = dragTabGhostDot;
        _splitDropOverlay = splitDropOverlay;
        _splitDropArrowGlyph = splitDropArrowGlyph;
        _splitDropHintText = splitDropHintText;
        _getGroupVm = getGroupVm;
        _getMainVm = getMainVm;
    }

    public void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_hostView).Properties.IsLeftButtonPressed
            || sender is not Border { DataContext: SessionDocumentViewModel tab } tabBorder)
        {
            return;
        }

        for (var v = e.Source as Visual; v is not null && v != sender; v = v.GetVisualParent())
        {
            if (v is Button { Name: "TabCloseBtn" })
            {
                return;
            }
        }

        var groupVm = _getGroupVm();
        groupVm?.SelectTab(tab);
        if (groupVm is not null && _getMainVm() is { } mainVm)
        {
            mainVm.FocusEditorGroup(groupVm);
        }

        _dragTab = tab;
        _dragTabBorder = tabBorder;
        _tabDragStart = e.GetPosition(_hostView);
        _tabDragActive = false;
        _tabDropDirection = SplitDropDirection.None;
        e.Handled = true;
    }

    public void OnTabPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTab is null || sender is not Border tabBorder)
        {
            return;
        }

        if (!e.GetCurrentPoint(_hostView).Properties.IsLeftButtonPressed)
        {
            ResetDragState();
            return;
        }

        var pos = e.GetPosition(_hostView);
        if (!_tabDragActive)
        {
            if (Math.Abs(pos.X - _tabDragStart.X) < 10 && Math.Abs(pos.Y - _tabDragStart.Y) < 10)
            {
                return;
            }

            _tabDragActive = true;
            tabBorder.Opacity = 0.45;
            _dragTabGhostLabel.Text = _dragTab.TabDisplayLabel;
            _dragTabGhostDot.Fill = _dragTab.StatusDotBrush;
            _dragTabGhost.IsVisible = true;
            e.Pointer.Capture(tabBorder);
        }

        var w = Math.Max(1, _hostView.Bounds.Width);
        var h = Math.Max(1, _hostView.Bounds.Height);
        Canvas.SetLeft(_dragTabGhost, Math.Clamp(pos.X + 12, 4, Math.Max(4, w - 120)));
        Canvas.SetTop(_dragTabGhost, Math.Clamp(pos.Y - 14, 4, Math.Max(4, h - 32)));

        var isSecondary = _getGroupVm()?.IsSecondaryPane == true;
        var mainVm = _getMainVm();
        var isSplit = mainVm?.IsSplitActive == true;
        var isVertical = mainVm?.IsVerticalSplit == true;

        var dir = ResolveDropDirection(pos, w, h, isSecondary, isVertical);
        _tabDropDirection = dir;
        UpdatePreviewTarget(dir, pos, w, h, isSecondary, isSplit);
    }

    public void OnTabPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragTab is null)
        {
            return;
        }

        var tab = _dragTab;
        var dropDir = _tabDropDirection;
        var wasDragging = _tabDragActive;

        ResetDragState();
        if (wasDragging)
        {
            e.Pointer.Capture(null);
            if (dropDir != SplitDropDirection.None && _getMainVm() is { } mainVm)
            {
                mainVm.SplitOrMoveTabByDirection(tab, dropDir);
                e.Handled = true;
            }
        }
    }

    public void OnTabPointerCaptureLost() => ResetDragState();

    public void ShowPreviewForVerification(SplitDropDirection dir, string tabLabel)
    {
        var w = Math.Max(320, _hostView.Bounds.Width);
        var h = Math.Max(260, _hostView.Bounds.Height);
        var (tx, ty, tw, th, arrow, hint) = ComputeTargetRect(dir, w, h, isSecondary: false, isSplit: false);
        StopAnimation();
        _dropCurX = _dropTargetX = tx;
        _dropCurY = _dropTargetY = ty;
        _dropCurW = _dropTargetW = tw;
        _dropCurH = _dropTargetH = th;
        _dropCurOpacity = _dropTargetOpacity = 1.0;
        _dropCurScale = _dropTargetScale = 1.0;
        _dropHasRect = true;
        _splitDropArrowGlyph.Text = arrow;
        _splitDropHintText.Text = hint;
        ApplyRectToVisual();
        _splitDropOverlay.IsVisible = true;

        _dragTabGhostLabel.Text = tabLabel;
        Canvas.SetLeft(_dragTabGhost, Math.Max(16, tx + tw * 0.35));
        Canvas.SetTop(_dragTabGhost, Math.Max(48, ty + th * 0.25));
        _dragTabGhost.IsVisible = true;
    }

    public void StopAnimation()
    {
        if (_dropAnimTimer is not null)
        {
            _dropAnimTimer.Stop();
            _dropAnimTimer = null;
        }
    }

    private void ResetDragState()
    {
        if (_dragTabBorder is not null)
        {
            _dragTabBorder.Opacity = 1.0;
            _dragTabBorder = null;
        }

        _dragTab = null;
        _tabDragActive = false;
        _tabDropDirection = SplitDropDirection.None;
        _dragTabGhost.IsVisible = false;
        if (_dropHasRect && App.VisualVerification is null)
        {
            _dropTargetOpacity = 0.0;
            _dropTargetScale = 0.92;
            EnsureTimerRunning();
        }
        else
        {
            StopAnimation();
            _dropHasRect = false;
            _splitDropOverlay.Opacity = 0;
            _splitDropOverlay.IsVisible = false;
        }
    }

    private static SplitDropDirection ResolveDropDirection(Point pos, double w, double h, bool isSecondary, bool isVertical)
    {
        if (isSecondary)
        {
            if (!isVertical && pos.X < w * 0.30) return SplitDropDirection.Left;
            if (isVertical && pos.Y < h * 0.30) return SplitDropDirection.Top;
            if (!isVertical && pos.Y >= h * 0.68) return SplitDropDirection.Bottom;
            if (isVertical && pos.X >= w * 0.72) return SplitDropDirection.Right;
            return SplitDropDirection.None;
        }

        if (pos.Y >= 38 || pos.X < 36 || pos.X > w - 36)
        {
            if (pos.X < w * 0.28) return SplitDropDirection.Left;
            if (pos.X > w * 0.72) return SplitDropDirection.Right;
            return pos.Y < h * 0.48 ? SplitDropDirection.Top : SplitDropDirection.Bottom;
        }

        return SplitDropDirection.None;
    }

    private static (double X, double Y, double W, double H, string Arrow, string Hint) ComputeTargetRect(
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

    private void UpdatePreviewTarget(SplitDropDirection dir, Point pointerPos, double w, double h, bool isSecondary, bool isSplit)
    {
        if (dir == SplitDropDirection.None)
        {
            if (_dropHasRect)
            {
                _dropTargetOpacity = 0.0;
                _dropTargetScale = 0.92;
                EnsureTimerRunning();
            }
            return;
        }

        var (tx, ty, tw, th, arrow, hint) = ComputeTargetRect(dir, w, h, isSecondary, isSplit);
        _splitDropArrowGlyph.Text = arrow;
        _splitDropHintText.Text = hint;

        _dropTargetX = tx;
        _dropTargetY = ty;
        _dropTargetW = tw;
        _dropTargetH = th;
        _dropTargetOpacity = 1.0;
        _dropTargetScale = 1.0;

        if (!_dropHasRect)
        {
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
            ApplyRectToVisual();
            _splitDropOverlay.IsVisible = true;
        }

        EnsureTimerRunning();
    }

    private void EnsureTimerRunning()
    {
        if (_dropAnimTimer is not null) return;
        _dropLastTickUtc = DateTime.UtcNow;
        _dropAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, OnAnimTick);
        _dropAnimTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _dropLastTickUtc).TotalSeconds, 0.001, 0.04);
        _dropLastTickUtc = now;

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

        ApplyRectToVisual();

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
            ApplyRectToVisual();

            if (_dropTargetOpacity <= 0.01)
            {
                _splitDropOverlay.IsVisible = false;
                _dropHasRect = false;
            }

            StopAnimation();
        }
    }

    private static void StepSpring(ref double value, ref double velocity, double target, double omega, double zeta, double dt)
    {
        var accel = (omega * omega) * (target - value) - 2.0 * zeta * omega * velocity;
        velocity += accel * dt;
        value += velocity * dt;
    }

    private void ApplyRectToVisual()
    {
        Canvas.SetLeft(_splitDropOverlay, _dropCurX);
        Canvas.SetTop(_splitDropOverlay, _dropCurY);
        _splitDropOverlay.Width = _dropCurW;
        _splitDropOverlay.Height = _dropCurH;
        _splitDropOverlay.Opacity = _dropCurOpacity;
        _splitDropOverlay.RenderTransform = TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"scale({_dropCurScale:0.###})"));
    }
}
