using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.Core.Configuration;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView
{
    private const double FloatingPillHeight = 24.0;
    private const double FloatingDragThresholdPx = 5.0;

    private static readonly FloatingTabDockPosition[] AllFloatingDockAnchors =
    [
        FloatingTabDockPosition.TopLeft,
        FloatingTabDockPosition.TopCenter,
        FloatingTabDockPosition.TopRight,
        FloatingTabDockPosition.BottomLeft,
        FloatingTabDockPosition.BottomCenter,
        FloatingTabDockPosition.BottomRight,
    ];

    private static readonly IBrush PreviewIdleBg = new SolidColorBrush(Color.FromArgb(26, 148, 163, 184)).ToImmutable();
    private static readonly IBrush PreviewIdleBorder = new SolidColorBrush(Color.FromArgb(95, 148, 163, 184)).ToImmutable();
    private static readonly IBrush PreviewActiveBg = new SolidColorBrush(Color.FromArgb(46, 56, 152, 236)).ToImmutable();

    private readonly record struct FloatingDockLayout(
        Thickness Margin,
        double TopLeftLegendInset,
        double TopRightLegendInset,
        Rect SlotRect);

    private bool _dockDragPressed;
    private bool _dockDragActive;
    private Point _dockDragStartInPane;
    private Point _dockDragStartPillCenter;
    private FloatingTabDockPosition _dockDragTarget = FloatingTabDockPosition.TopRight;
    private TranslateTransform? _dockDragTransform;
    private Border[]? _dockPreviewSlots;

    private void UpdateFloatingTabBarLayout()
    {
        if (_dockDragActive)
        {
            return;
        }

        if (_groupVm?.IsFloatingTabBar != true)
        {
            PaneTabBar.ClearValue(MarginProperty);
            if (!double.IsPositiveInfinity(PaneTabBar.MaxWidth))
            {
                PaneTabBar.MaxWidth = double.PositiveInfinity;
            }

            ResetPlotterLegendInsets();
            return;
        }

        var isWaveform = _groupVm.IsActiveTabWaveform;
        var maxPillW = ResolveFloatingMaxWidth(isWaveform);
        if (!double.IsPositiveInfinity(maxPillW)
            && (double.IsInfinity(PaneTabBar.MaxWidth) || Math.Abs(PaneTabBar.MaxWidth - maxPillW) >= 0.5))
        {
            PaneTabBar.MaxWidth = maxPillW;
        }

        var layout = ComputeFloatingDockLayout(_groupVm.FloatingTabDock, PaneTabBar.Bounds.Width, maxPillW);

        if (!PaneTabBar.Margin.Equals(layout.Margin))
        {
            PaneTabBar.Margin = layout.Margin;
        }

        if (Math.Abs(PlotterControl.TopLeftLegendInset - layout.TopLeftLegendInset) >= 0.5)
        {
            PlotterControl.TopLeftLegendInset = layout.TopLeftLegendInset;
        }

        if (Math.Abs(PlotterControl.TopRightLegendInset - layout.TopRightLegendInset) >= 0.5)
        {
            PlotterControl.TopRightLegendInset = layout.TopRightLegendInset;
        }
    }

    private void ResetPlotterLegendInsets()
    {
        if (PlotterControl.TopLeftLegendInset != 0)
        {
            PlotterControl.TopLeftLegendInset = 0;
        }

        if (PlotterControl.TopRightLegendInset != 0)
        {
            PlotterControl.TopRightLegendInset = 0;
        }
    }

    private double ResolveFloatingMaxWidth(bool isWaveform)
    {
        if (Bounds.Width <= 0)
        {
            return double.PositiveInfinity;
        }

        return isWaveform
            ? Math.Max(110.0, Math.Min(Bounds.Width - 28.0, Bounds.Width * 0.65))
            : Math.Max(140.0, Math.Min(Bounds.Width - 36.0, Bounds.Width * 0.76));
    }

    private FloatingDockLayout ComputeFloatingDockLayout(
        FloatingTabDockPosition dock,
        double measuredPillWidth,
        double maxPillWidth)
    {
        var paneW = Bounds.Width;
        var paneH = Bounds.Height;
        var pillW = measuredPillWidth > 0 ? measuredPillWidth : 120.0;
        if (double.IsFinite(maxPillWidth) && maxPillWidth > 0)
        {
            pillW = Math.Min(pillW, maxPillWidth);
        }

        var showTabBar = _groupVm?.ShowTabBar == true;
        var isWaveform = _groupVm?.IsActiveTabWaveform == true;
        var isDraft = _groupVm?.IsActiveTabDraft == true;
        var isBottom = dock is FloatingTabDockPosition.BottomLeft
            or FloatingTabDockPosition.BottomCenter
            or FloatingTabDockPosition.BottomRight;

        double topSafe;
        double bottomSafe;
        double leftSafe;
        double rightSafe;
        double topLeftLegendInset = 0.0;
        double topRightLegendInset = 0.0;

        if (isWaveform)
        {
            // Top docks sit cleanly inside SerialPlotterControl's 26px PadTop strip, dynamically below
            // both WaveformHeaderBar and multi-line WaveformCursorBar (zero button overlap).
            var headerH = WaveformHeaderBar.Bounds.Height > 0 ? WaveformHeaderBar.Bounds.Height : 34.0;
            var showCursorBar = _activeWaveform?.ShowCursorReadoutBar == true;
            var cursorH = showCursorBar
                ? (WaveformCursorBar.Bounds.Height > 0 ? WaveformCursorBar.Bounds.Height : 36.0)
                : 0.0;
            topSafe = 1.0 + headerH + cursorH + 1.0;

            // Bottom docks clear WaveformChannelStatsBar, X-axis tick labels, and the timeline scrubber.
            var showStatsBar = _activeWaveform?.ShowChannelStatsBar == true;
            var statsH = showStatsBar
                ? (WaveformChannelStatsBar.Bounds.Height > 0 ? WaveformChannelStatsBar.Bounds.Height : 78.0)
                : 0.0;
            var plotterBottomPad = PlotterControl.BottomReservedHeight;
            bottomSafe = 1.0 + statsH + plotterBottomPad + 6.0;

            leftSafe = isBottom ? 64.0 : 10.0; // Bottom-left clears Plotter PadLeft (58px Y-axis ticks)
            rightSafe = isBottom ? 18.0 : 10.0;

            if (showTabBar && !isBottom)
            {
                if (dock == FloatingTabDockPosition.TopRight)
                {
                    topRightLegendInset = pillW + 16.0;
                }
                else if (dock == FloatingTabDockPosition.TopLeft)
                {
                    topLeftLegendInset = leftSafe + pillW + 8.0;
                }
                else if (dock == FloatingTabDockPosition.TopCenter && paneW > 0)
                {
                    topRightLegendInset = Math.Max(0.0, (paneW + pillW) * 0.5 + 10.0);
                }
            }
        }
        else if (isDraft)
        {
            topSafe = 8.0;
            bottomSafe = 8.0;
            leftSafe = 12.0;
            rightSafe = 12.0;
        }
        else
        {
            // Terminal view: clear FindBar & #1/#2 SplitChannel header at top; clear JumpToBottom & SelectionInspector at bottom.
            var findH = _activeSession?.IsFindBarOpen == true
                ? (FindBarHost.Bounds.Height > 0 ? FindBarHost.Bounds.Height : 40.0)
                : 0.0;
            var channelH = _activeSession?.ShowSplitChannels == true
                ? (PrimaryChannelHeader.Bounds.Height > 0 ? PrimaryChannelHeader.Bounds.Height : 28.0)
                : 0.0;
            topSafe = 1.0 + findH + channelH + 6.0;

            leftSafe = 10.0;
            rightSafe = 18.0; // Clears right vertical TerminalScrollBar

            var hasSplitChannels = _activeSession is { ShowSplitChannels: true, ChannelPanes.Count: > 0 };
            var isHorizontalSplit = hasSplitChannels && !_activeSession!.IsSplitChannelsVertical;
            var bottomRightChannelJumpVisible = hasSplitChannels && !_activeSession!.ChannelPanes[^1].IsAtBottom;
            var primaryJumpVisible = _activeSession is { IsAtBottom: false };
            var bottomRightJumpVisible = (primaryJumpVisible && !hasSplitChannels) || bottomRightChannelJumpVisible;
            var bottomLeftJumpVisible = primaryJumpVisible && isHorizontalSplit;
            var jumpH = (bottomRightJumpVisible || bottomLeftJumpVisible)
                ? (primaryJumpVisible && JumpToBottomButton.Bounds.Height > 0 ? JumpToBottomButton.Bounds.Height : 28.0)
                : 0.0;
            var jumpW = (bottomRightJumpVisible || bottomLeftJumpVisible)
                ? (primaryJumpVisible && JumpToBottomButton.Bounds.Width > 0 ? JumpToBottomButton.Bounds.Width : 96.0)
                : 0.0;

            var inspectorVisible = !string.IsNullOrEmpty(_activeSession?.SelectionInspectorText);
            var inspectorH = inspectorVisible
                ? (SelectionInspectorPill.Bounds.Height > 0 ? SelectionInspectorPill.Bounds.Height : 24.0)
                : 0.0;
            var inspectorW = inspectorVisible
                ? (SelectionInspectorPill.Bounds.Width > 0 ? SelectionInspectorPill.Bounds.Width : 180.0)
                : 0.0;

            var bottomRightSafe = bottomRightJumpVisible ? 14.0 + jumpH + 8.0 : 10.0;
            var bottomLeftSafe = Math.Max(
                inspectorVisible ? 12.0 + inspectorH + 8.0 : 10.0,
                bottomLeftJumpVisible ? 14.0 + jumpH + 8.0 : 10.0);

            if (dock == FloatingTabDockPosition.BottomRight)
            {
                bottomSafe = bottomRightSafe;
            }
            else if (dock == FloatingTabDockPosition.BottomLeft)
            {
                bottomSafe = bottomLeftSafe;
            }
            else if (dock == FloatingTabDockPosition.BottomCenter)
            {
                bottomSafe = 10.0;
                if (paneW > 0)
                {
                    var centerLeft = (paneW - pillW) * 0.5;
                    var centerRight = (paneW + pillW) * 0.5;
                    if (bottomRightJumpVisible && centerRight + 8.0 > paneW - 18.0 - jumpW)
                    {
                        bottomSafe = Math.Max(bottomSafe, bottomRightSafe);
                    }

                    if (bottomLeftJumpVisible)
                    {
                        bottomSafe = Math.Max(bottomSafe, bottomLeftSafe);
                    }

                    if (inspectorVisible && centerLeft - 8.0 < 12.0 + inspectorW)
                    {
                        bottomSafe = Math.Max(bottomSafe, bottomLeftSafe);
                    }
                }
            }
            else
            {
                bottomSafe = 10.0;
            }
        }

        if (paneH > 0)
        {
            var maxVerticalOffset = Math.Max(6.0, paneH - FloatingPillHeight - 4.0);
            topSafe = Math.Clamp(topSafe, 4.0, maxVerticalOffset);
            bottomSafe = Math.Clamp(bottomSafe, 4.0, maxVerticalOffset);
        }

        var topRounded = Math.Round(topSafe);
        var bottomRounded = Math.Round(bottomSafe);
        var margin = dock switch
        {
            FloatingTabDockPosition.TopLeft => new Thickness(leftSafe, topRounded, 0, 0),
            FloatingTabDockPosition.TopCenter => new Thickness(0, topRounded, 0, 0),
            FloatingTabDockPosition.TopRight => new Thickness(0, topRounded, rightSafe, 0),
            FloatingTabDockPosition.BottomLeft => new Thickness(leftSafe, 0, 0, bottomRounded),
            FloatingTabDockPosition.BottomCenter => new Thickness(0, 0, 0, bottomRounded),
            FloatingTabDockPosition.BottomRight => new Thickness(0, 0, rightSafe, bottomRounded),
            _ => new Thickness(0, topRounded, rightSafe, 0),
        };

        var slotX = dock switch
        {
            FloatingTabDockPosition.TopLeft or FloatingTabDockPosition.BottomLeft => margin.Left,
            FloatingTabDockPosition.TopCenter or FloatingTabDockPosition.BottomCenter => Math.Max(4.0, (paneW - pillW) * 0.5),
            _ => Math.Max(4.0, paneW - margin.Right - pillW),
        };
        var slotY = isBottom
            ? Math.Max(4.0, paneH - margin.Bottom - FloatingPillHeight)
            : margin.Top;

        if (paneW > 0)
        {
            slotX = Math.Clamp(slotX, 4.0, Math.Max(4.0, paneW - pillW - 4.0));
        }

        if (paneH > 0)
        {
            slotY = Math.Clamp(slotY, 4.0, Math.Max(4.0, paneH - FloatingPillHeight - 4.0));
        }

        return new FloatingDockLayout(
            margin,
            topLeftLegendInset,
            topRightLegendInset,
            new Rect(slotX, slotY, pillW, FloatingPillHeight));
    }

    private void OnDockHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_groupVm?.IsFloatingTabBar != true
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Double-click grip handle to quickly snap back to the default TopRight corner.
        if (e.ClickCount >= 2)
        {
            CancelFloatingDockDrag();
            _groupVm.SetFloatingTabDock(FloatingTabDockPosition.TopRight);
            e.Handled = true;
            return;
        }

        _dockDragPressed = true;
        _dockDragActive = false;
        _dockDragStartInPane = e.GetPosition(this);
        var origin = PaneTabBar.TranslatePoint(
            new Point(PaneTabBar.Bounds.Width * 0.5, PaneTabBar.Bounds.Height * 0.5),
            this);
        _dockDragStartPillCenter = origin ?? _dockDragStartInPane;
        _dockDragTarget = _groupVm.FloatingTabDock;
        e.Pointer.Capture(FloatingDockHandle);
        e.Handled = true;
    }

    private void OnDockHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dockDragPressed || _groupVm?.IsFloatingTabBar != true)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Pointer.Capture(null);
            CancelFloatingDockDrag();
            return;
        }

        var pos = e.GetPosition(this);
        var dx = pos.X - _dockDragStartInPane.X;
        var dy = pos.Y - _dockDragStartInPane.Y;

        if (!_dockDragActive)
        {
            if (Math.Abs(dx) < FloatingDragThresholdPx && Math.Abs(dy) < FloatingDragThresholdPx)
            {
                return;
            }

            _dockDragActive = true;
            PaneTabBar.Classes.Set("dragging-dock", true);
            _dockDragTransform ??= new TranslateTransform();
            PaneTabBar.RenderTransform = _dockDragTransform;
        }

        // Clamp translation so the dragged pill stays inside the pane viewport.
        var pillW = Math.Max(48.0, PaneTabBar.Bounds.Width);
        var pillH = Math.Max(FloatingPillHeight, PaneTabBar.Bounds.Height);
        var clampedCenterX = Bounds.Width > 0
            ? Math.Clamp(_dockDragStartPillCenter.X + dx, pillW * 0.5 + 4.0, Math.Max(pillW * 0.5 + 4.0, Bounds.Width - pillW * 0.5 - 4.0))
            : _dockDragStartPillCenter.X + dx;
        var clampedCenterY = Bounds.Height > 0
            ? Math.Clamp(_dockDragStartPillCenter.Y + dy, pillH * 0.5 + 4.0, Math.Max(pillH * 0.5 + 4.0, Bounds.Height - pillH * 0.5 - 4.0))
            : _dockDragStartPillCenter.Y + dy;

        if (_dockDragTransform is not null)
        {
            _dockDragTransform.X = clampedCenterX - _dockDragStartPillCenter.X;
            _dockDragTransform.Y = clampedCenterY - _dockDragStartPillCenter.Y;
        }

        _dockDragTarget = ResolveFloatingDockAnchor(new Point(clampedCenterX, clampedCenterY));
        UpdateFloatingDockPreview(_dockDragTarget);
        e.Handled = true;
    }

    private void OnDockHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dockDragPressed)
        {
            return;
        }

        var wasDragging = _dockDragActive;
        var target = _dockDragTarget;
        _dockDragPressed = false;
        e.Pointer.Capture(null);
        EndFloatingDockVisualState();

        if (wasDragging && _groupVm is { IsFloatingTabBar: true } group)
        {
            group.SetFloatingTabDock(target);
            UpdateFloatingTabBarLayout();
            e.Handled = true;
        }
    }

    private void OnDockHandlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        CancelFloatingDockDrag();

    private void CancelFloatingDockDrag()
    {
        _dockDragPressed = false;
        EndFloatingDockVisualState();
    }

    private void EndFloatingDockVisualState()
    {
        _dockDragActive = false;
        PaneTabBar.Classes.Set("dragging-dock", false);
        if (_dockDragTransform is not null)
        {
            _dockDragTransform.X = 0;
            _dockDragTransform.Y = 0;
        }

        PaneTabBar.ClearValue(RenderTransformProperty);
        FloatingDockPreviewLayer.IsVisible = false;
    }

    internal FloatingTabDockPosition ResolveFloatingDockAnchor(Point pillCenterInPane)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 1.0 || h <= 1.0)
        {
            return FloatingTabDockPosition.TopRight;
        }

        var nx = Math.Clamp(pillCenterInPane.X / w, 0.0, 1.0);
        var ny = Math.Clamp(pillCenterInPane.Y / h, 0.0, 1.0);
        var isBottom = ny >= 0.50;

        if (nx < 0.30)
        {
            return isBottom ? FloatingTabDockPosition.BottomLeft : FloatingTabDockPosition.TopLeft;
        }

        if (nx > 0.70)
        {
            return isBottom ? FloatingTabDockPosition.BottomRight : FloatingTabDockPosition.TopRight;
        }

        return isBottom ? FloatingTabDockPosition.BottomCenter : FloatingTabDockPosition.TopCenter;
    }

    private void EnsureFloatingDockPreviewSlots()
    {
        if (_dockPreviewSlots is not null)
        {
            return;
        }

        _dockPreviewSlots = new Border[AllFloatingDockAnchors.Length];
        for (var i = 0; i < AllFloatingDockAnchors.Length; i++)
        {
            var slot = new Border
            {
                CornerRadius = new CornerRadius(7),
                IsHitTestVisible = false,
            };
            _dockPreviewSlots[i] = slot;
            FloatingDockPreviewLayer.Children.Add(slot);
        }
    }

    private void UpdateFloatingDockPreview(FloatingTabDockPosition activeTarget)
    {
        if (_groupVm?.IsFloatingTabBar != true || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            FloatingDockPreviewLayer.IsVisible = false;
            return;
        }

        EnsureFloatingDockPreviewSlots();
        var maxPillW = ResolveFloatingMaxWidth(_groupVm.IsActiveTabWaveform);
        var pillW = Math.Max(80.0, PaneTabBar.Bounds.Width);
        var focusBrush = this.FindResource("Brush.Focus") as IBrush ?? Brushes.DeepSkyBlue;

        for (var i = 0; i < AllFloatingDockAnchors.Length; i++)
        {
            var anchor = AllFloatingDockAnchors[i];
            var slot = _dockPreviewSlots![i];
            var placement = ComputeFloatingDockLayout(anchor, pillW, maxPillW);
            var rect = placement.SlotRect;
            var isTarget = anchor == activeTarget;

            if (isTarget)
            {
                slot.Width = rect.Width;
                slot.Height = rect.Height;
                slot.Background = PreviewActiveBg;
                slot.BorderBrush = focusBrush;
                slot.BorderThickness = new Thickness(1.5);
                slot.Opacity = 1.0;
                Canvas.SetLeft(slot, rect.X);
                Canvas.SetTop(slot, rect.Y);
            }
            else
            {
                var hintW = Math.Min(46.0, rect.Width);
                var hintH = 12.0;
                var hintX = anchor switch
                {
                    FloatingTabDockPosition.TopLeft or FloatingTabDockPosition.BottomLeft => rect.X,
                    FloatingTabDockPosition.TopRight or FloatingTabDockPosition.BottomRight => rect.Right - hintW,
                    _ => rect.X + (rect.Width - hintW) * 0.5,
                };
                var hintY = rect.Y + (rect.Height - hintH) * 0.5;
                slot.Width = hintW;
                slot.Height = hintH;
                slot.Background = PreviewIdleBg;
                slot.BorderBrush = PreviewIdleBorder;
                slot.BorderThickness = new Thickness(1.0);
                slot.Opacity = 0.72;
                Canvas.SetLeft(slot, hintX);
                Canvas.SetTop(slot, hintY);
            }
        }

        FloatingDockPreviewLayer.IsVisible = true;
    }
}
