using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;

namespace HaGemiSerial.App.Views;

/// <summary>
/// VS Code-style N-ary recursive split workspace host.
/// Renders arbitrary horizontal/vertical multi-pane trees from <see cref="MainWindowViewModel.RootSplitNode"/>,
/// preserves live <see cref="EditorGroupView"/> instances across reparenting without detaching Skia terminals,
/// resets Grid.Row/Grid.Column cleanly on reuse, provides transparent per-pair splitters (no blue bar),
/// and drives the workspace-wide spring-damper 5-zone cross-pane tab drag-to-split overlay.
/// </summary>
public sealed class WorkspaceSplitHost : Panel
{
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorVertical = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor CursorJunction = new(StandardCursorType.SizeAll);

    private readonly Border _treeHost = new() { ClipToBounds = false };
    private readonly Canvas _overlayCanvas = new() { IsHitTestVisible = false, ZIndex = 50 };
    private readonly Border _dropOverlay;
    private readonly TextBlock _dropArrowGlyph;
    private readonly TextBlock _dropHintText;
    private readonly Border _dragTabGhost;
    private readonly Ellipse _dragTabGhostDot;
    private readonly TextBlock _dragTabGhostLabel;

    private readonly Dictionary<string, EditorGroupView> _viewPool = new(StringComparer.Ordinal);
    private readonly Dictionary<WorkspaceSplitGroupNode, Grid> _groupGrids = [];
    private readonly List<OrthogonalSashHandle> _sashHandles = [];
    private MainWindowViewModel? _vm;
    private int _rebuildGeneration;

    // Cross-pane spring-damper drop preview state
    private WorkspaceDocumentViewModel? _activeDragTab;
    private EditorGroupViewModel? _activeDragTargetGroup;
    private SplitDropDirection _activeDropDirection;
    private readonly ScaleTransform _dropScaleTransform = new(0.94, 0.94);
    private readonly Action<TimeSpan> _dropAnimFrame;
    private DispatcherTimer? _dropAnimFallbackTimer;
    private bool _dropAnimRunning;
    private bool _dropRafScheduled;
    private long _dropLastTickTimestamp;
    private bool _dropHasRect;
    private double _dropCurX, _dropCurY, _dropCurW, _dropCurH, _dropCurOpacity, _dropCurScale = 0.92;
    private double _dropVelX, _dropVelY, _dropVelW, _dropVelH, _dropVelOpacity, _dropVelScale;
    private double _dropTargetX, _dropTargetY, _dropTargetW, _dropTargetH, _dropTargetOpacity, _dropTargetScale = 0.92;

    public WorkspaceSplitHost()
    {
        ClipToBounds = false;
        _dropAnimFrame = OnDropAnimFrame;

        _dropArrowGlyph = new TextBlock
        {
            Text = "→",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dropArrowGlyph.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Brush.Focus"));

        _dropHintText = new TextBlock
        {
            Text = "松开向右分栏",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dropHintText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Brush.TextPrimary"));

        var hintChip = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 7),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #38000000"),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _dropArrowGlyph, _dropHintText },
            },
        };
        hintChip.Bind(Border.BackgroundProperty, this.GetResourceObservable("Brush.BgPanelElevated"));
        hintChip.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Brush.Focus"));

        _dropOverlay = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            Opacity = 0,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            BoxShadow = BoxShadows.Parse("0 6 16 0 #38000000"),
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _dropScaleTransform,
            Child = hintChip,
        };
        _dropOverlay.Bind(Border.BackgroundProperty, this.GetResourceObservable("Brush.AccentSoft"));
        _dropOverlay.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Brush.Focus"));

        _dragTabGhostDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = Brushes.LightGreen,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dragTabGhostLabel = new TextBlock
        {
            Text = "COM",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dragTabGhostLabel.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Brush.TextPrimary"));

        _dragTabGhost = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            Opacity = 0.94,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 4),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #44000000"),
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = TransformOperations.Parse("rotate(-2deg) scale(1.03)"),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _dragTabGhostDot, _dragTabGhostLabel },
            },
        };
        _dragTabGhost.Bind(Border.BackgroundProperty, this.GetResourceObservable("Brush.BgPanelElevated"));
        _dragTabGhost.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Brush.Focus"));

        _overlayCanvas.Children.Add(_dropOverlay);
        _overlayCanvas.Children.Add(_dragTabGhost);

        Children.Add(_treeHost);
        Children.Add(_overlayCanvas);

        DataContextChanged += OnHostDataContextChanged;
    }

    public void AttachViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;

        if (_vm is not null)
        {
            _vm.SplitLayoutChanged -= OnSplitLayoutChanged;
        }

        _vm = vm;
        if (_vm is not null)
        {
            _vm.SplitLayoutChanged += OnSplitLayoutChanged;
        }

        RebuildTree();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopDropAnimation();
        ClearAllPooledViews();
        if (_vm is not null)
        {
            _vm.SplitLayoutChanged -= OnSplitLayoutChanged;
            _vm = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void ClearAllPooledViews()
    {
        _rebuildGeneration++;
        foreach (var view in _viewPool.Values)
        {
            view.IsReparenting = false;
            DetachFromParent(view);
        }

        _treeHost.Child = null;
        _viewPool.Clear();
        _groupGrids.Clear();
        _sashHandles.Clear();
    }

    private void OnHostDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            AttachViewModel(vm);
        }
    }

    private void OnSplitLayoutChanged(object? sender, EventArgs e) => RebuildTree();

    public void RebuildTree()
    {
        _rebuildGeneration++;
        if (_vm is null)
        {
            ClearAllPooledViews();
            return;
        }

        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _vm.EditorGroups)
        {
            liveIds.Add(group.GroupId);
        }

        // Preserve live views across reparenting so Skia terminals & active sessions never tear down
        foreach (var (id, view) in _viewPool)
        {
            view.IsReparenting = liveIds.Contains(id);
            DetachFromParent(view);
            Grid.SetRow(view, 0);
            Grid.SetColumn(view, 0);
        }

        _treeHost.Child = null;
        _groupGrids.Clear();
        _sashHandles.Clear();

        foreach (var staleKey in _viewPool.Keys.Where(k => !liveIds.Contains(k)).ToList())
        {
            _viewPool.Remove(staleKey);
        }

        var newlyCreated = new List<EditorGroupView>();
        _treeHost.Child = BuildNodeVisual(_vm.RootSplitNode, newlyCreated);

        foreach (var view in _viewPool.Values)
        {
            view.IsReparenting = false;
        }

        if (App.VisualVerification is null && _vm.IsSplitActive && newlyCreated.Count > 0)
        {
            foreach (var v in newlyCreated)
            {
                v.Opacity = 0.0;
                v.RenderTransformOrigin = RelativePoint.Center;
                v.RenderTransform = TransformOperations.Parse("scale(0.975)");
                Dispatcher.UIThread.Post(() =>
                {
                    v.Opacity = 1.0;
                    v.RenderTransform = TransformOperations.Parse("scale(1)");
                }, DispatcherPriority.Render);
            }
        }

        InvalidateMeasure();
    }

    private Control BuildNodeVisual(WorkspaceSplitNode node, List<EditorGroupView> newlyCreated)
    {
        if (node is WorkspaceLeafNode leaf)
        {
            if (!_viewPool.TryGetValue(leaf.Group.GroupId, out var view))
            {
                view = new EditorGroupView
                {
                    MinWidth = 140,
                    MinHeight = 120,
                    DataContext = leaf.Group,
                };
                view.Transitions =
                [
                    new Avalonia.Animation.DoubleTransition
                    {
                        Property = OpacityProperty,
                        Duration = TimeSpan.FromMilliseconds(220),
                        Easing = Avalonia.Animation.Easings.Easing.Parse("0.16,1,0.3,1"),
                    },
                    new Avalonia.Animation.TransformOperationsTransition
                    {
                        Property = RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(240),
                        Easing = Avalonia.Animation.Easings.Easing.Parse("0.16,1,0.3,1"),
                    },
                ];
                _viewPool[leaf.Group.GroupId] = view;
                newlyCreated.Add(view);
            }
            else if (!ReferenceEquals(view.DataContext, leaf.Group))
            {
                view.DataContext = leaf.Group;
            }

            // Always reset stale Grid coordinates before inserting into a new parent Grid
            Grid.SetRow(view, 0);
            Grid.SetColumn(view, 0);
            return view;
        }

        var group = (WorkspaceSplitGroupNode)node;
        group.NormalizeWeights();
        var grid = new Grid { ClipToBounds = false };
        var childVisuals = new List<Control>(group.Children.Count);

        for (var i = 0; i < group.Children.Count; i++)
        {
            var visual = BuildNodeVisual(group.Children[i], newlyCreated);
            Grid.SetRow(visual, 0);
            Grid.SetColumn(visual, 0);
            childVisuals.Add(visual);
        }

        for (var i = 0; i < group.Children.Count; i++)
        {
            var weight = Math.Max(0.08, group.Weights[i]);
            var cellIdx = i * 2;
            if (group.IsVertical)
            {
                grid.RowDefinitions.Add(new RowDefinition(weight, GridUnitType.Star));
                Grid.SetRow(childVisuals[i], cellIdx);
            }
            else
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(weight, GridUnitType.Star));
                Grid.SetColumn(childVisuals[i], cellIdx);
            }

            grid.Children.Add(childVisuals[i]);

            if (i + 1 < group.Children.Count)
            {
                var splitterIdx = cellIdx + 1;
                var splitter = CreateGroupSplitter(group, grid, i, childVisuals[i], childVisuals[i + 1]);
                if (group.IsVertical)
                {
                    grid.RowDefinitions.Add(new RowDefinition(6, GridUnitType.Pixel));
                    Grid.SetRow(splitter, splitterIdx);
                }
                else
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition(6, GridUnitType.Pixel));
                    Grid.SetColumn(splitter, splitterIdx);
                }

                grid.Children.Add(splitter);
            }
        }

        _groupGrids[group] = grid;
        return grid;
    }

    internal void CollectIntersectingSashes(
        Visual window,
        Point windowPos,
        bool wantVerticalDrag,
        List<OrthogonalSashHandle> results)
    {
        for (var i = 0; i < _sashHandles.Count; i++)
        {
            var handle = _sashHandles[i];
            if (handle.IsVerticalDrag == wantVerticalDrag && handle.IntersectsWindowPoint(window, windowPos))
            {
                results.Add(handle);
            }
        }
    }

    private readonly record struct SplitDragSnapshot(double StartLeftSize, double StartRightSize, double PairWeightSum);

    private Border CreateGroupSplitter(
        WorkspaceSplitGroupNode group,
        Grid groupGrid,
        int leftChildIndex,
        Control leftVisual,
        Control rightVisual)
    {
        var splitterGeneration = _rebuildGeneration;
        var baseCursor = group.IsVertical ? CursorVertical : CursorHorizontal;
        // Distraction-free transparent resize sash (NO blue highlight bar on hover/drag!)
        var splitter = new Border
        {
            Background = Brushes.Transparent,
            Cursor = baseCursor,
            Width = group.IsVertical ? double.NaN : 6,
            Height = group.IsVertical ? 6 : double.NaN,
            Margin = default,
        };
        ToolTip.SetTip(splitter, "拖动调整分栏比例（交汇处支持四向同时调整，双击均分全部同向分栏）");

        SplitDragSnapshot BeginPairSnapshot() => new(
            group.IsVertical ? leftVisual.Bounds.Height : leftVisual.Bounds.Width,
            group.IsVertical ? rightVisual.Bounds.Height : rightVisual.Bounds.Width,
            group.Weights[leftChildIndex] + group.Weights[leftChildIndex + 1]);

        void ApplyPairDelta(SplitDragSnapshot snap, double delta)
        {
            if (_rebuildGeneration != splitterGeneration || leftChildIndex + 1 >= group.Weights.Count)
            {
                return;
            }

            var pairPx = Math.Max(1.0, snap.StartLeftSize + snap.StartRightSize);
            var minPanePx = Math.Min(group.IsVertical ? 110.0 : 140.0, pairPx * 0.35);
            var wantLeftPx = Math.Clamp(snap.StartLeftSize + delta, minPanePx, Math.Max(minPanePx, pairPx - minPanePx));
            var leftFrac = Math.Clamp(wantLeftPx / pairPx, 0.12, 0.88);
            group.Weights[leftChildIndex] = snap.PairWeightSum * leftFrac;
            group.Weights[leftChildIndex + 1] = snap.PairWeightSum * (1.0 - leftFrac);
            ApplyGroupWeightsToGrid(group, groupGrid);
        }

        _sashHandles.Add(new OrthogonalSashHandle
        {
            IsVerticalDrag = group.IsVertical,
            GetBoundsInWindow = win => OrthogonalSashHandle.TryGetControlRectInWindow(splitter, win),
            BeginDrag = () => BeginPairSnapshot(),
            EndDrag = () => _vm?.ScheduleDeferredSettingsSave(),
            ApplyDelta = (state, delta) => ApplyPairDelta((SplitDragSnapshot)state, delta),
        });

        SashDragFrame? drag = null;
        double startX = 0;
        double startY = 0;
        SplitDragSnapshot primarySnapshot = default;
        List<ActiveOrthogonalDrag>? orthogonalDrags = null;

        void UpdateHoverCursor(PointerEventArgs e)
        {
            if (TopLevel.GetTopLevel(this) is MainWindow mw)
            {
                var matches = mw.FindIntersectingOrthogonalSashes(e.GetPosition(mw), wantVerticalDrag: !group.IsVertical);
                splitter.Cursor = matches.Count > 0 ? CursorJunction : baseCursor;
            }
            else
            {
                splitter.Cursor = baseCursor;
            }
        }

        void FinishOrthogonalDrags()
        {
            if (orthogonalDrags is not null)
            {
                foreach (var partner in orthogonalDrags)
                {
                    partner.Handle.EndDrag?.Invoke();
                }

                orthogonalDrags = null;
            }
        }

        splitter.PointerEntered += (_, e) =>
        {
            if (drag is null) UpdateHoverCursor(e);
        };

        splitter.PointerExited += (_, _) =>
        {
            if (drag is null) splitter.Cursor = baseCursor;
        };

        splitter.PointerPressed += (_, e) =>
        {
            if (e.ClickCount >= 2 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (drag is not null || TopLevel.GetTopLevel(this) is not { } host) return;
            drag = new SashDragFrame(host, ApplyPosition);
            var win = TopLevel.GetTopLevel(this) as MainWindow;
            var pos = win is not null ? e.GetPosition(win) : e.GetPosition(groupGrid);
            startX = pos.X;
            startY = pos.Y;
            primarySnapshot = BeginPairSnapshot();

            orthogonalDrags = null;
            if (win is not null)
            {
                var matches = win.FindIntersectingOrthogonalSashes(pos, wantVerticalDrag: !group.IsVertical);
                if (matches.Count > 0)
                {
                    orthogonalDrags = new List<ActiveOrthogonalDrag>(matches.Count);
                    foreach (var m in matches)
                    {
                        orthogonalDrags.Add(new ActiveOrthogonalDrag(m, m.BeginDrag()));
                    }

                    splitter.Cursor = CursorJunction;
                }
                else
                {
                    splitter.Cursor = baseCursor;
                }
            }

            e.Pointer.Capture(splitter);
            e.Handled = true;
        };

        splitter.PointerMoved += (_, e) =>
        {
            if (drag is null)
            {
                UpdateHoverCursor(e);
                return;
            }

            var win = TopLevel.GetTopLevel(this) as MainWindow;
            var pos = win is not null ? e.GetPosition(win) : e.GetPosition(groupGrid);
            drag.Move(pos);
            e.Handled = true;
        };

        void ApplyPosition(Point pos)
        {
            if (_rebuildGeneration != splitterGeneration)
            {
                return;
            }

            var dx = pos.X - startX;
            var dy = pos.Y - startY;

            ApplyPairDelta(primarySnapshot, group.IsVertical ? dy : dx);
            if (orthogonalDrags is not null)
            {
                var orthoDelta = group.IsVertical ? dx : dy;
                foreach (var partner in orthogonalDrags)
                {
                    partner.Handle.ApplyDelta(partner.State, orthoDelta);
                }
            }
        }

        void FinishDrag()
        {
            if (drag is not { } pending) return;
            drag = null;
            if (_rebuildGeneration == splitterGeneration)
            {
                pending.Flush();
                FinishOrthogonalDrags();
                _vm?.ScheduleDeferredSettingsSave();
            }
            else
            {
                orthogonalDrags = null;
            }
            splitter.Cursor = baseCursor;
        }

        splitter.PointerReleased += (_, e) =>
        {
            if (drag is null) return;
            FinishDrag();
            e.Pointer.Capture(null);
            e.Handled = true;
        };

        splitter.PointerCaptureLost += (_, _) => FinishDrag();

        splitter.DoubleTapped += (_, e) =>
        {
            if (_rebuildGeneration != splitterGeneration) return;
            group.EqualizeWeights();
            ApplyGroupWeightsToGrid(group, groupGrid);
            _vm?.ScheduleDeferredSettingsSave();
            e.Handled = true;
        };

        return splitter;
    }

    private static void ApplyGroupWeightsToGrid(WorkspaceSplitGroupNode group, Grid grid)
    {
        group.NormalizeWeights();
        for (var i = 0; i < group.Children.Count; i++)
        {
            var cellIdx = i * 2;
            var w = group.Weights[i];
            if (group.IsVertical && cellIdx < grid.RowDefinitions.Count)
            {
                grid.RowDefinitions[cellIdx].Height = new GridLength(w, GridUnitType.Star);
            }
            else if (!group.IsVertical && cellIdx < grid.ColumnDefinitions.Count)
            {
                grid.ColumnDefinitions[cellIdx].Width = new GridLength(w, GridUnitType.Star);
            }
        }
    }

    public void SetRootSplitRatio(double ratio)
    {
        if (_vm?.RootSplitNode is WorkspaceSplitGroupNode rootGroup
            && rootGroup.Children.Count >= 2
            && _groupGrids.TryGetValue(rootGroup, out var grid))
        {
            var clamped = Math.Clamp(ratio, 0.15, 0.85);
            var pairSum = rootGroup.Weights[0] + rootGroup.Weights[1];
            rootGroup.Weights[0] = pairSum * clamped;
            rootGroup.Weights[1] = pairSum * (1.0 - clamped);
            ApplyGroupWeightsToGrid(rootGroup, grid);
        }
    }

    public EditorGroupView? FindViewForGroup(EditorGroupViewModel? group) =>
        group is not null && _viewPool.TryGetValue(group.GroupId, out var view) ? view : null;

    internal EditorGroupView? FindViewAtWindowPoint(Visual window, Point pointInWindow)
    {
        foreach (var view in _viewPool.Values)
        {
            if (!view.IsEffectivelyVisible || view.Bounds.Width <= 0 || view.Bounds.Height <= 0)
            {
                continue;
            }

            var origin = view.TranslatePoint(new Point(0, 0), window);
            if (origin is not null && new Rect(origin.Value, view.Bounds.Size).Contains(pointInWindow))
            {
                return view;
            }
        }

        return null;
    }

    public EditorGroupView? FindViewForSession(SessionDocumentViewModel? session)
    {
        if (session is null) return null;
        foreach (var view in _viewPool.Values)
        {
            if (view.DataContext is EditorGroupViewModel g && g.Tabs.Contains(session))
            {
                return view;
            }
        }

        return FindLeftmostView();
    }

    public EditorGroupView? FindLeftmostView() =>
        _vm is not null ? FindViewForGroup(_vm.PrimaryGroup) : null;

    public (double PrimaryWidth, double SecondaryWidth) GetVerificationPaneWidths()
    {
        if (_vm is null) return (0, 0);
        var pW = FindViewForGroup(_vm.PrimaryGroup)?.Bounds.Width ?? 0;
        var sW = _vm.IsSplitActive ? (FindViewForGroup(_vm.SecondaryGroup)?.Bounds.Width ?? 0) : 0;
        return (pW, sW);
    }

    // ==================== CROSS-PANE TAB DRAG-TO-SPLIT OVERLAY ====================

    public void UpdateCrossPaneTabDrag(
        WorkspaceDocumentViewModel tab,
        EditorGroupViewModel sourceGroup,
        Point pointerInHost)
    {
        _activeDragTab = tab;
        _dragTabGhostLabel.Text = tab.TabDisplayLabel;
        _dragTabGhostDot.Fill = tab.StatusDotBrush;
        _dragTabGhost.IsVisible = true;

        var hostW = Math.Max(1, Bounds.Width);
        var hostH = Math.Max(1, Bounds.Height);
        Canvas.SetLeft(_dragTabGhost, Math.Clamp(pointerInHost.X + 12, 4, Math.Max(4, hostW - 120)));
        Canvas.SetTop(_dragTabGhost, Math.Clamp(pointerInHost.Y - 14, 4, Math.Max(4, hostH - 32)));

        if (!TryHitTestPane(pointerInHost, out var targetGroup, out var paneRect))
        {
            _activeDragTargetGroup = null;
            _activeDropDirection = SplitDropDirection.None;
            HideDropOverlaySmooth();
            return;
        }

        var localPos = new Point(pointerInHost.X - paneRect.X, pointerInHost.Y - paneRect.Y);
        var samePane = ReferenceEquals(targetGroup, sourceGroup);
        var overTabBar = FindViewForGroup(targetGroup)?.PaneTabBar is { IsEffectivelyVisible: true } tabBar
            && this.TranslatePoint(pointerInHost, tabBar) is { } tabPoint
            && new Rect(tabBar.Bounds.Size).Contains(tabPoint);
        var dir = overTabBar
            ? (samePane ? SplitDropDirection.None : SplitDropDirection.Center)
            : ResolveDropDirectionInPane(localPos, paneRect.Width, paneRect.Height, samePane, targetGroup.IsFloatingTabBar);

        // Dropping the only tab of a pane onto its own edge when already split is a no-op
        if (samePane && dir != SplitDropDirection.None && targetGroup.Tabs.Count <= 1 && (_vm?.PaneCount ?? 1) > 1)
        {
            dir = SplitDropDirection.None;
        }

        _activeDragTargetGroup = targetGroup;
        _activeDropDirection = dir;

        if (dir == SplitDropDirection.None)
        {
            HideDropOverlaySmooth();
            return;
        }

        var (tx, ty, tw, th, arrow, hint) = ComputeDropRectInHost(dir, paneRect, samePane);
        _dropArrowGlyph.Text = arrow;
        _dropHintText.Text = hint;
        AnimateDropOverlayTo(tx, ty, tw, th, pointerInHost);
    }

    public bool CommitCrossPaneTabDrag()
    {
        var tab = _activeDragTab;
        var target = _activeDragTargetGroup;
        var dir = _activeDropDirection;
        CancelCrossPaneTabDrag();

        if (tab is not null && target is not null && dir != SplitDropDirection.None && _vm is not null)
        {
            _vm.SplitPaneByDirection(target, tab, dir);
            return true;
        }

        return false;
    }

    public void CancelCrossPaneTabDrag()
    {
        _activeDragTab = null;
        _activeDragTargetGroup = null;
        _activeDropDirection = SplitDropDirection.None;
        _dragTabGhost.IsVisible = false;
        HideDropOverlaySmooth();
    }

    public void ShowDropPreviewForVerification(SplitDropDirection dir, string tabLabel)
    {
        var paneRect = new Rect(0, 0, Math.Max(320, Bounds.Width), Math.Max(260, Bounds.Height));
        var (tx, ty, tw, th, arrow, hint) = ComputeDropRectInHost(dir, paneRect, samePane: true);
        StopDropAnimation();
        _dropCurX = _dropTargetX = tx;
        _dropCurY = _dropTargetY = ty;
        _dropCurW = _dropTargetW = tw;
        _dropCurH = _dropTargetH = th;
        _dropCurOpacity = _dropTargetOpacity = 1.0;
        _dropCurScale = _dropTargetScale = 1.0;
        _dropHasRect = true;
        _dropArrowGlyph.Text = arrow;
        _dropHintText.Text = hint;
        ApplyDropRectToVisual();
        _dropOverlay.IsVisible = true;

        _dragTabGhostLabel.Text = tabLabel;
        Canvas.SetLeft(_dragTabGhost, Math.Max(16, tx + tw * 0.35));
        Canvas.SetTop(_dragTabGhost, Math.Max(48, ty + th * 0.25));
        _dragTabGhost.IsVisible = true;
    }

    private bool TryHitTestPane(Point pointerInHost, out EditorGroupViewModel group, out Rect paneRect)
    {
        foreach (var view in _viewPool.Values)
        {
            if (view.DataContext is not EditorGroupViewModel g || !view.IsEffectivelyVisible || view.Bounds.Width <= 0)
            {
                continue;
            }

            var origin = view.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;

            var rect = new Rect(origin.Value, view.Bounds.Size);
            if (rect.Contains(pointerInHost))
            {
                group = g;
                paneRect = rect;
                return true;
            }
        }

        group = null!;
        paneRect = default;
        return false;
    }

    private static SplitDropDirection ResolveDropDirectionInPane(
        Point localPos,
        double w,
        double h,
        bool samePane,
        bool isFloatingTabBar = false)
    {
        if (w <= 0 || h <= 0) return SplitDropDirection.None;

        var rx = localPos.X / w;
        var ry = localPos.Y / h;

        if (!samePane)
        {
            if (rx < 0.24) return SplitDropDirection.Left;
            if (rx > 0.76) return SplitDropDirection.Right;
            if (ry < 0.24) return SplitDropDirection.Top;
            if (ry > 0.76) return SplitDropDirection.Bottom;
            return SplitDropDirection.Center;
        }

        if (isFloatingTabBar || localPos.Y >= 34 || localPos.X < 32 || localPos.X > w - 32)
        {
            if (rx < 0.28) return SplitDropDirection.Left;
            if (rx > 0.72) return SplitDropDirection.Right;
            return ry < 0.48 ? SplitDropDirection.Top : SplitDropDirection.Bottom;
        }

        return SplitDropDirection.None;
    }

    private static (double X, double Y, double W, double H, string Arrow, string Hint) ComputeDropRectInHost(
        SplitDropDirection dir,
        Rect pane,
        bool samePane)
    {
        const double pad = 6.0;
        var usableW = Math.Max(80.0, pane.Width - pad * 2.0);
        var usableH = Math.Max(80.0, pane.Height - pad * 2.0);
        var halfW = Math.Max(70.0, usableW * 0.49);
        var halfH = Math.Max(70.0, usableH * 0.49);
        var zh = LocalizationService.IsChinese;

        return dir switch
        {
            SplitDropDirection.Left => (
                pane.X + pad, pane.Y + pad, halfW, usableH, "←",
                zh ? "松开向左分栏" : "Drop to Split Left"),
            SplitDropDirection.Right => (
                pane.Right - pad - halfW, pane.Y + pad, halfW, usableH, "→",
                zh ? "松开向右分栏" : "Drop to Split Right"),
            SplitDropDirection.Top => (
                pane.X + pad, pane.Y + pad, usableW, halfH, "↑",
                zh ? "松开向上分栏" : "Drop to Split Top"),
            SplitDropDirection.Bottom => (
                pane.X + pad, pane.Bottom - pad - halfH, usableW, halfH, "↓",
                zh ? "松开向下分栏" : "Drop to Split Bottom"),
            SplitDropDirection.Center => (
                pane.X + pad, pane.Y + pad, usableW, usableH, "↳",
                samePane ? "" : (zh ? "松开移入此栏" : "Drop to Move Here")),
            _ => (pane.X + pad, pane.Y + pad, halfW, usableH, "", ""),
        };
    }

    private void AnimateDropOverlayTo(double tx, double ty, double tw, double th, Point pointerPos)
    {
        _dropTargetX = tx;
        _dropTargetY = ty;
        _dropTargetW = tw;
        _dropTargetH = th;
        _dropTargetOpacity = 1.0;
        _dropTargetScale = 1.0;

        if (!_dropHasRect)
        {
            var initW = Math.Max(80.0, tw * 0.65);
            var initH = Math.Max(60.0, th * 0.65);
            var cx = tx + tw * 0.5;
            var cy = ty + th * 0.5;
            var startCx = cx + (pointerPos.X - cx) * 0.35;
            var startCy = cy + (pointerPos.Y - cy) * 0.35;
            _dropCurX = startCx - initW * 0.5;
            _dropCurY = startCy - initH * 0.5;
            _dropCurW = initW;
            _dropCurH = initH;
            _dropCurOpacity = 0.0;
            _dropCurScale = 0.90;
            _dropVelX = _dropVelY = _dropVelW = _dropVelH = _dropVelOpacity = _dropVelScale = 0.0;
            _dropHasRect = true;
            ApplyDropRectToVisual();
            _dropOverlay.IsVisible = true;
        }

        EnsureDropTimerRunning();
    }

    private void HideDropOverlaySmooth()
    {
        if (_dropHasRect && App.VisualVerification is null)
        {
            _dropTargetOpacity = 0.0;
            _dropTargetScale = 0.92;
            EnsureDropTimerRunning();
        }
        else
        {
            StopDropAnimation();
            _dropHasRect = false;
            _dropOverlay.Opacity = 0;
            _dropOverlay.IsVisible = false;
        }
    }

    private void EnsureDropTimerRunning()
    {
        if (_dropAnimRunning) return;
        _dropAnimRunning = true;
        _dropLastTickTimestamp = Stopwatch.GetTimestamp();
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            if (!_dropRafScheduled)
            {
                _dropRafScheduled = true;
                topLevel.RequestAnimationFrame(_dropAnimFrame);
            }
        }
        else
        {
            _dropAnimFallbackTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnDropFallbackTick);
            _dropAnimFallbackTimer.Start();
        }
    }

    private void StopDropAnimation()
    {
        _dropAnimRunning = false;
        if (_dropAnimFallbackTimer is not null)
        {
            _dropAnimFallbackTimer.Stop();
            _dropAnimFallbackTimer = null;
        }
    }

    private void OnDropAnimFrame(TimeSpan _)
    {
        _dropRafScheduled = false;
        if (!_dropAnimRunning) return;
        if (!StepDropAnimation()) return;
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _dropRafScheduled = true;
            topLevel.RequestAnimationFrame(_dropAnimFrame);
        }
        else
        {
            StopDropAnimation();
        }
    }

    private void OnDropFallbackTick(object? sender, EventArgs e)
    {
        if (!_dropAnimRunning) return;
        StepDropAnimation();
    }

    private bool StepDropAnimation()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_dropLastTickTimestamp, now).TotalSeconds, 0.001, 0.04);
        _dropLastTickTimestamp = now;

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
        ApplyDropRectToVisual();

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
            ApplyDropRectToVisual();
            if (_dropTargetOpacity <= 0.01)
            {
                _dropOverlay.IsVisible = false;
                _dropHasRect = false;
            }
            StopDropAnimation();
            return false;
        }

        return true;
    }

    private static void StepSpring(ref double value, ref double velocity, double target, double omega, double zeta, double dt)
    {
        var accel = (omega * omega) * (target - value) - 2.0 * zeta * omega * velocity;
        velocity += accel * dt;
        value += velocity * dt;
    }

    private void ApplyDropRectToVisual()
    {
        Canvas.SetLeft(_dropOverlay, _dropCurX);
        Canvas.SetTop(_dropOverlay, _dropCurY);
        _dropOverlay.Width = _dropCurW;
        _dropOverlay.Height = _dropCurH;
        _dropOverlay.Opacity = _dropCurOpacity;
        _dropScaleTransform.ScaleX = _dropCurScale;
        _dropScaleTransform.ScaleY = _dropCurScale;
    }

    private static void DetachFromParent(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
            case ContentControl content:
                content.Content = null;
                break;
        }
    }
}
