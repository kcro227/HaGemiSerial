using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.Views.Interactions;
using HaGemiSerial.Core.Configuration;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView
{
    private const double FloatingPillHeight = 24.0;
    private const double AttachedCompactPillHeight = 22.0;
    private const double FloatingDragThresholdPx = 5.0;

    internal enum BuiltInHeaderTarget
    {
        None = 0,
        WaveformHeader = 1,
        PrimaryChannelHeader = 2,
        FindBar = 3,
    }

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
        Rect SlotRect,
        BuiltInHeaderTarget AttachedHeader = BuiltInHeaderTarget.None,
        double AttachedTabScrollMaxWidth = double.PositiveInfinity);

    private bool _dockDragPressed;
    private bool _dockDragActive;
    private bool _dockDragToTitleBar;
    private Point _dockDragStartInPane;
    private Point _dockDragStartPillCenter;
    private FloatingTabDockPosition _dockDragTarget = FloatingTabDockPosition.TopRight;
    private TranslateTransform? _dockDragTransform;
    private Border[]? _dockPreviewSlots;

    // Apple/Argus FLIP spring morph for PaneTabBar (corner <-> built-in header <-> avoidance shifts)
    private SpringMotion2D? _floatingPillSpring;
    private TranslateTransform? _pillSpringTranslate;
    private ScaleTransform? _pillSpringScale;
    private TransformGroup? _pillSpringGroup;
    private bool _hasLastPillSlot;
    private Rect _lastPillSlot;
    private BuiltInHeaderTarget _attachedHeaderTarget;

    internal BuiltInHeaderTarget AttachedHeaderTarget => _attachedHeaderTarget;
    internal bool IsAttachedToBuiltInHeader => _attachedHeaderTarget != BuiltInHeaderTarget.None;

    private void InitializeFloatingTabMotion()
    {
        _pillSpringScale = new ScaleTransform(1.0, 1.0);
        _pillSpringTranslate = new TranslateTransform(0.0, 0.0);
        _pillSpringGroup = new TransformGroup();
        _pillSpringGroup.Children.Add(_pillSpringScale);
        _pillSpringGroup.Children.Add(_pillSpringTranslate);
        _floatingPillSpring = new SpringMotion2D(
            PaneTabBar,
            ApplyPillSpringVisual,
            OnPillSpringSettled,
            omega: 22.0,
            zeta: 0.86);
    }

    private void StopFloatingTabMotion()
    {
        _floatingPillSpring?.Stop();
        _hasLastPillSlot = false;
        ClearPillSpringTransform();
    }

    private void ApplyPillSpringVisual(double tx, double ty, double scale)
    {
        if (_dockDragActive || _pillSpringTranslate is null || _pillSpringScale is null || _pillSpringGroup is null)
        {
            return;
        }

        _pillSpringTranslate.X = tx;
        _pillSpringTranslate.Y = ty;
        _pillSpringScale.ScaleX = scale;
        _pillSpringScale.ScaleY = scale;
        if (!ReferenceEquals(PaneTabBar.RenderTransform, _pillSpringGroup))
        {
            PaneTabBar.RenderTransformOrigin = RelativePoint.Center;
            PaneTabBar.RenderTransform = _pillSpringGroup;
        }
    }

    private void OnPillSpringSettled()
    {
        if (!_dockDragActive)
        {
            ClearPillSpringTransform();
        }
    }

    private void ClearPillSpringTransform()
    {
        if (_pillSpringTranslate is not null)
        {
            _pillSpringTranslate.X = 0;
            _pillSpringTranslate.Y = 0;
        }

        if (_pillSpringScale is not null)
        {
            _pillSpringScale.ScaleX = 1.0;
            _pillSpringScale.ScaleY = 1.0;
        }

        if (!_dockDragActive && ReferenceEquals(PaneTabBar.RenderTransform, _pillSpringGroup))
        {
            PaneTabBar.ClearValue(RenderTransformProperty);
        }
    }

    private void UpdateWaveformHeaderCompactState(double headerWidth)
    {
        if (headerWidth <= 0)
        {
            return;
        }

        var wantsHeaderTabs = _groupVm is { IsFloatingTabBar: true, ShowTabBar: true, IsActiveTabWaveform: true }
            && _groupVm.FloatingTabDock is FloatingTabDockPosition.Auto or FloatingTabDockPosition.TopRight;
        var compactThreshold = wantsHeaderTabs ? 920.0 : 700.0;
        WaveformHeaderBar.Classes.Set("compact-wf", headerWidth < compactThreshold);
    }

    private void UpdateFloatingTabBarLayout(bool allowSpringAnimation = false)
    {
        if (_dockDragActive)
        {
            return;
        }

        if (_groupVm is not { IsFloatingTabBar: true, ShowTabBar: true })
        {
            ClearBuiltInHeaderAttachments();
            _floatingPillSpring?.Stop();
            ClearPillSpringTransform();
            _hasLastPillSlot = false;
            PaneTabBar.ClearValue(MarginProperty);
            if (!double.IsPositiveInfinity(PaneTabBar.MaxWidth))
            {
                PaneTabBar.MaxWidth = double.PositiveInfinity;
            }

            if (!double.IsPositiveInfinity(TabStripScrollViewer.MaxWidth))
            {
                TabStripScrollViewer.MaxWidth = double.PositiveInfinity;
            }

            ResetPlotterLegendInsets();
            if (WaveformHeaderBar.Bounds.Width > 0)
            {
                UpdateWaveformHeaderCompactState(WaveformHeaderBar.Bounds.Width);
            }

            return;
        }

        var isWaveform = _groupVm.IsActiveTabWaveform;
        if (isWaveform && WaveformHeaderBar.Bounds.Width > 0)
        {
            UpdateWaveformHeaderCompactState(WaveformHeaderBar.Bounds.Width);
        }

        var maxPillW = ResolveFloatingMaxWidth(isWaveform);
        FloatingDockLayout layout;
        if (TryComputeBuiltInHeaderLayout(out var headerLayout))
        {
            layout = headerLayout;
        }
        else
        {
            ClearBuiltInHeaderAnchors();
            _attachedHeaderTarget = BuiltInHeaderTarget.None;
            PaneTabBar.Classes.Set("attached-header", false);
            PaneTabBar.Classes.Set("attached-compact", false);
            if (!double.IsPositiveInfinity(TabStripScrollViewer.MaxWidth))
            {
                TabStripScrollViewer.MaxWidth = double.PositiveInfinity;
            }

            if (!double.IsPositiveInfinity(maxPillW)
                && (double.IsInfinity(PaneTabBar.MaxWidth) || Math.Abs(PaneTabBar.MaxWidth - maxPillW) >= 0.5))
            {
                PaneTabBar.MaxWidth = maxPillW;
            }

            layout = ComputeFloatingDockLayout(_groupVm.FloatingTabDock, PaneTabBar.Bounds.Width, maxPillW);
        }

        if (layout.AttachedHeader != BuiltInHeaderTarget.None)
        {
            _attachedHeaderTarget = layout.AttachedHeader;
            PaneTabBar.Classes.Set("attached-header", true);
            PaneTabBar.Classes.Set("attached-compact", layout.AttachedHeader == BuiltInHeaderTarget.PrimaryChannelHeader);
            if (!double.IsPositiveInfinity(PaneTabBar.MaxWidth))
            {
                PaneTabBar.MaxWidth = double.PositiveInfinity;
            }

            if (double.IsFinite(layout.AttachedTabScrollMaxWidth)
                && (double.IsInfinity(TabStripScrollViewer.MaxWidth)
                    || Math.Abs(TabStripScrollViewer.MaxWidth - layout.AttachedTabScrollMaxWidth) >= 0.5))
            {
                TabStripScrollViewer.MaxWidth = layout.AttachedTabScrollMaxWidth;
            }
        }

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

        // Apple/Argus FLIP spring morph when moving cleanly between corners, headers, or avoidance offsets
        if (allowSpringAnimation && _hasLastPillSlot && PaneTabBar.IsEffectivelyVisible && _floatingPillSpring is not null)
        {
            var dx = (_lastPillSlot.X - layout.SlotRect.X) + _floatingPillSpring.CurrentX;
            var dy = (_lastPillSlot.Y - layout.SlotRect.Y) + _floatingPillSpring.CurrentY;
            if (Math.Abs(dx) >= 3.0 || Math.Abs(dy) >= 3.0)
            {
                _floatingPillSpring.AnimateFrom(
                    Math.Clamp(dx, -420.0, 420.0),
                    Math.Clamp(dy, -320.0, 320.0),
                    0.965,
                    0.0,
                    0.0,
                    1.0,
                    preserveVelocity: true);
            }
        }
        else if (!allowSpringAnimation && _floatingPillSpring is { IsRunning: true })
        {
            _floatingPillSpring.SnapTo(0.0, 0.0, 1.0);
        }

        _lastPillSlot = layout.SlotRect;
        _hasLastPillSlot = Bounds.Width > 0 && Bounds.Height > 0;
    }

    private double MeasureRestingPillWidth(double fallbackWidth)
    {
        var itemsW = TabStripItems.Bounds.Width;
        if (itemsW <= 0 && TabStripItems.DesiredSize.Width > 0)
        {
            itemsW = TabStripItems.DesiredSize.Width;
        }

        if (itemsW > 0)
        {
            // Resting pill = tab items + grip handle (14px) + horizontal padding/borders (10px)
            return itemsW + 24.0;
        }

        if (!PaneActionsPanel.IsVisible && PaneTabBar.Bounds.Width > 0)
        {
            return PaneTabBar.Bounds.Width;
        }

        return Math.Max(84.0, fallbackWidth);
    }

    private bool TryComputeBuiltInHeaderLayout(out FloatingDockLayout layout)
    {
        layout = default;
        if (_groupVm is not { IsFloatingTabBar: true, ShowTabBar: true }
            || _groupVm.FloatingTabDock is not (FloatingTabDockPosition.Auto or FloatingTabDockPosition.TopRight))
        {
            return false;
        }

        var paneW = Bounds.Width;
        if (paneW <= 0)
        {
            return false;
        }

        var restingW = MeasureRestingPillWidth(116.0);

        // 1. Waveform view -> embed cleanly into WaveformHeaderBar (34px built-in instrument title bar)
        if (_groupVm.IsActiveTabWaveform)
        {
            var headerW = WaveformHeaderBar.Bounds.Width > 0 ? WaveformHeaderBar.Bounds.Width : Math.Max(0.0, paneW - 2.0);
            var headerH = WaveformHeaderBar.Bounds.Height > 0 ? WaveformHeaderBar.Bounds.Height : 34.0;
            var rightW = WaveformHeaderTools.Bounds.Width > 0
                ? WaveformHeaderTools.Bounds.Width
                : (headerW < 920.0 ? 228.0 : 435.0);
            const double minLeftW = 122.0;
            var availableW = headerW - 16.0 - rightW - minLeftW - 14.0;
            if (headerW >= 380.0 && availableW >= 88.0)
            {
                var slotW = Math.Clamp(restingW, 72.0, availableW);
                SetSingleHeaderAnchor(WaveformTabAnchor, slotW, new Thickness(6, 0, 8, 0));
                var topOffset = Math.Round(1.0 + (headerH - FloatingPillHeight) * 0.5);
                var rightInset = Math.Round(1.0 + 8.0 + rightW + 8.0);
                var slotX = Math.Max(4.0, paneW - rightInset - slotW);
                layout = new FloatingDockLayout(
                    new Thickness(0, topOffset, rightInset, 0),
                    TopLeftLegendInset: 0.0,
                    TopRightLegendInset: 0.0,
                    new Rect(slotX, topOffset, slotW, FloatingPillHeight),
                    AttachedHeader: BuiltInHeaderTarget.WaveformHeader,
                    AttachedTabScrollMaxWidth: Math.Max(48.0, availableW - 24.0));
                return true;
            }

            return false;
        }

        // 2. Split-Channel terminal view -> embed cleanly into PrimaryChannelHeader (#1 28px header bar)
        if (_activeSession is { ShowSplitChannels: true })
        {
            var headerW = PrimaryChannelHeader.Bounds.Width > 0 ? PrimaryChannelHeader.Bounds.Width : Math.Max(0.0, paneW - 2.0);
            var headerH = PrimaryChannelHeader.Bounds.Height > 0 ? PrimaryChannelHeader.Bounds.Height : 28.0;
            var rightToolsW = PrimaryChannelRightTools.Bounds.Width > 0 ? PrimaryChannelRightTools.Bounds.Width : 156.0;
            const double minLeftW = 104.0;
            var availableW = headerW - 12.0 - rightToolsW - minLeftW - 12.0;
            if (headerW >= 300.0 && availableW >= 84.0)
            {
                var slotW = Math.Clamp(restingW, 68.0, availableW);
                SetSingleHeaderAnchor(PrimaryChannelTabAnchor, slotW, new Thickness(6, 0, 6, 0));
                var findH = _activeSession.IsFindBarOpen
                    ? (FindBarHost.Bounds.Height > 0 ? FindBarHost.Bounds.Height : 38.0)
                    : 0.0;
                var topOffset = Math.Round(1.0 + findH + (headerH - AttachedCompactPillHeight) * 0.5);
                var headerRightInPane = paneW - 1.0;
                if (PrimaryChannelHeader.Bounds.Width > 0 && TerminalCardHost.Bounds.Width > 0)
                {
                    var rightPt = PrimaryChannelHeader.TranslatePoint(new Point(PrimaryChannelHeader.Bounds.Width, 0), TerminalCardHost);
                    if (rightPt is not null && rightPt.Value.X > 0)
                    {
                        headerRightInPane = rightPt.Value.X;
                    }
                }

                var rightInset = Math.Round(Math.Max(8.0, (paneW - headerRightInPane) + 6.0 + rightToolsW + 6.0));
                var slotX = Math.Max(4.0, paneW - rightInset - slotW);
                layout = new FloatingDockLayout(
                    new Thickness(0, topOffset, rightInset, 0),
                    TopLeftLegendInset: 0.0,
                    TopRightLegendInset: 0.0,
                    new Rect(slotX, topOffset, slotW, AttachedCompactPillHeight),
                    AttachedHeader: BuiltInHeaderTarget.PrimaryChannelHeader,
                    AttachedTabScrollMaxWidth: Math.Max(44.0, availableW - 24.0));
                return true;
            }
        }

        // 3. Open Find Bar on wide terminal -> embed cleanly on right side of FindBarHost (38px bar)
        if (_activeSession is { IsFindBarOpen: true })
        {
            var barW = FindBarHost.Bounds.Width > 0 ? FindBarHost.Bounds.Width : Math.Max(0.0, paneW - 2.0);
            var barH = FindBarHost.Bounds.Height > 0 ? FindBarHost.Bounds.Height : 38.0;
            var availableW = Math.Min(barW - 320.0, barW * 0.42);
            if (barW >= 500.0 && availableW >= 92.0)
            {
                var slotW = Math.Clamp(restingW, 72.0, availableW);
                SetSingleHeaderAnchor(FindBarTabAnchor, slotW, new Thickness(8, 0, 0, 0));
                var topOffset = Math.Round(1.0 + (barH - FloatingPillHeight) * 0.5);
                const double rightInset = 11.0;
                var slotX = Math.Max(4.0, paneW - rightInset - slotW);
                layout = new FloatingDockLayout(
                    new Thickness(0, topOffset, rightInset, 0),
                    TopLeftLegendInset: 0.0,
                    TopRightLegendInset: 0.0,
                    new Rect(slotX, topOffset, slotW, FloatingPillHeight),
                    AttachedHeader: BuiltInHeaderTarget.FindBar,
                    AttachedTabScrollMaxWidth: Math.Max(48.0, availableW - 24.0));
                return true;
            }
        }

        return false;
    }

    private void ClearBuiltInHeaderAttachments()
    {
        ClearBuiltInHeaderAnchors();
        _attachedHeaderTarget = BuiltInHeaderTarget.None;
        PaneTabBar.Classes.Set("attached-header", false);
        PaneTabBar.Classes.Set("attached-compact", false);
    }

    private void ClearBuiltInHeaderAnchors()
    {
        ResetAnchor(WaveformTabAnchor);
        ResetAnchor(PrimaryChannelTabAnchor);
        ResetAnchor(FindBarTabAnchor);
    }

    private void SetSingleHeaderAnchor(Border target, double width, Thickness margin)
    {
        if (!ReferenceEquals(target, WaveformTabAnchor)) ResetAnchor(WaveformTabAnchor);
        if (!ReferenceEquals(target, PrimaryChannelTabAnchor)) ResetAnchor(PrimaryChannelTabAnchor);
        if (!ReferenceEquals(target, FindBarTabAnchor)) ResetAnchor(FindBarTabAnchor);

        var roundedW = Math.Round(width);
        if (Math.Abs(target.Width - roundedW) >= 1.0)
        {
            target.Width = roundedW;
        }

        if (!target.Margin.Equals(margin))
        {
            target.Margin = margin;
        }
    }

    private static void ResetAnchor(Border anchor)
    {
        if (anchor.Width != 0.0)
        {
            anchor.Width = 0.0;
        }

        if (!anchor.Margin.Equals(default))
        {
            anchor.Margin = default;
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
        if (dock is FloatingTabDockPosition.Auto or FloatingTabDockPosition.TitleBar)
        {
            dock = FloatingTabDockPosition.TopRight;
        }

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
            var headerH = WaveformHeaderBar.Bounds.Height > 0 ? WaveformHeaderBar.Bounds.Height : 34.0;
            var showCursorBar = _activeWaveform?.ShowCursorReadoutBar == true;
            var cursorH = showCursorBar
                ? (WaveformCursorBar.Bounds.Height > 0 ? WaveformCursorBar.Bounds.Height : 36.0)
                : 0.0;
            topSafe = 1.0 + headerH + cursorH + 1.0;

            var showStatsBar = _activeWaveform?.ShowChannelStatsBar == true;
            var statsH = showStatsBar
                ? (WaveformChannelStatsBar.Bounds.Height > 0 ? WaveformChannelStatsBar.Bounds.Height : 78.0)
                : 0.0;
            var plotterBottomPad = PlotterControl.BottomReservedHeight;
            bottomSafe = 1.0 + statsH + plotterBottomPad + 6.0;

            leftSafe = isBottom ? 64.0 : 10.0;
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
            var findH = _activeSession?.IsFindBarOpen == true
                ? (FindBarHost.Bounds.Height > 0 ? FindBarHost.Bounds.Height : 40.0)
                : 0.0;
            var channelH = _activeSession?.ShowSplitChannels == true
                ? (PrimaryChannelHeader.Bounds.Height > 0 ? PrimaryChannelHeader.Bounds.Height : 28.0)
                : 0.0;
            topSafe = 1.0 + findH + channelH + 6.0;

            leftSafe = 10.0;
            rightSafe = 18.0;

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

        // Double-click grip handle to quickly snap back to Smart Auto (built-in header / top window title bar).
        if (e.ClickCount >= 2)
        {
            CancelFloatingDockDrag();
            _groupVm.SetFloatingTabDock(FloatingTabDockPosition.Auto);
            e.Handled = true;
            return;
        }

        _floatingPillSpring?.Stop();
        ClearPillSpringTransform();
        _dockDragPressed = true;
        _dockDragActive = false;
        _dockDragToTitleBar = false;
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

        var mainWin = TopLevel.GetTopLevel(this) as MainWindow;
        var inTitleBarZone = mainWin is not null && mainWin.IsWindowPointInTitleBarDockZone(e.GetPosition(mainWin));
        _dockDragToTitleBar = inTitleBarZone;
        mainWin?.SetTitleBarDockPreview(inTitleBarZone);

        var pillW = Math.Max(48.0, PaneTabBar.Bounds.Width);
        var pillH = Math.Max(FloatingPillHeight, PaneTabBar.Bounds.Height);
        var clampedCenterX = Bounds.Width > 0
            ? Math.Clamp(_dockDragStartPillCenter.X + dx, pillW * 0.5 + 4.0, Math.Max(pillW * 0.5 + 4.0, Bounds.Width - pillW * 0.5 - 4.0))
            : _dockDragStartPillCenter.X + dx;
        var minY = inTitleBarZone ? -28.0 : pillH * 0.5 + 4.0;
        var clampedCenterY = Bounds.Height > 0
            ? Math.Clamp(_dockDragStartPillCenter.Y + dy, minY, Math.Max(pillH * 0.5 + 4.0, Bounds.Height - pillH * 0.5 - 4.0))
            : _dockDragStartPillCenter.Y + dy;

        if (_dockDragTransform is not null)
        {
            _dockDragTransform.X = clampedCenterX - _dockDragStartPillCenter.X;
            _dockDragTransform.Y = clampedCenterY - _dockDragStartPillCenter.Y;
        }

        if (inTitleBarZone)
        {
            _dockDragTarget = FloatingTabDockPosition.TitleBar;
            FloatingDockPreviewLayer.IsVisible = false;
        }
        else
        {
            // Resolve target anchor from the pointer itself so wide pills can still reach Left/Right corners
            _dockDragTarget = ResolveFloatingDockAnchor(pos);
            UpdateFloatingDockPreview(_dockDragTarget);
        }

        e.Handled = true;
    }

    private void OnDockHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dockDragPressed)
        {
            return;
        }

        var wasDragging = _dockDragActive;
        var toTitleBar = _dockDragToTitleBar;
        var target = toTitleBar ? FloatingTabDockPosition.TitleBar : _dockDragTarget;
        var releaseOffsetX = _dockDragTransform?.X ?? 0.0;
        var releaseOffsetY = _dockDragTransform?.Y ?? 0.0;
        _dockDragPressed = false;
        e.Pointer.Capture(null);
        EndFloatingDockVisualState();

        if (wasDragging && _groupVm is { IsFloatingTabBar: true } group)
        {
            // Seed FLIP spring from the exact release point so the pill springs magnetically into its slot!
            if (_hasLastPillSlot && !toTitleBar)
            {
                _lastPillSlot = new Rect(
                    _lastPillSlot.X + releaseOffsetX,
                    _lastPillSlot.Y + releaseOffsetY,
                    _lastPillSlot.Width,
                    _lastPillSlot.Height);
            }

            group.SetFloatingTabDock(target);
            UpdateFloatingTabBarLayout(allowSpringAnimation: !toTitleBar);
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
        _dockDragToTitleBar = false;
        (TopLevel.GetTopLevel(this) as MainWindow)?.SetTitleBarDockPreview(false);
        PaneTabBar.Classes.Set("dragging-dock", false);
        if (_dockDragTransform is not null)
        {
            _dockDragTransform.X = 0;
            _dockDragTransform.Y = 0;
        }

        PaneTabBar.ClearValue(RenderTransformProperty);
        FloatingDockPreviewLayer.IsVisible = false;
    }

    internal FloatingTabDockPosition? ShowExternalDockPreview(Visual window, Point pointInWindow)
    {
        if (_groupVm?.IsFloatingTabBar != true || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            FloatingDockPreviewLayer.IsVisible = false;
            return null;
        }

        var localPt = window.TranslatePoint(pointInWindow, this);
        if (localPt is null)
        {
            FloatingDockPreviewLayer.IsVisible = false;
            return null;
        }

        var anchor = ResolveFloatingDockAnchor(localPt.Value);
        UpdateFloatingDockPreview(anchor);
        return anchor;
    }

    internal void ClearExternalDockPreview() => FloatingDockPreviewLayer.IsVisible = false;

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
                Transitions =
                [
                    new Avalonia.Animation.DoubleTransition
                    {
                        Property = OpacityProperty,
                        Duration = TimeSpan.FromMilliseconds(140),
                        Easing = Avalonia.Animation.Easings.Easing.Parse("0.16,1,0.3,1"),
                    },
                ],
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
        var pillW = Math.Max(80.0, PaneTabBar.Bounds.Width > 0 ? PaneTabBar.Bounds.Width : 120.0);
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
