using System.Globalization;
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

namespace HaGemiSerial.App.Views;

/// <summary>
/// VS Code-style recursive binary split workspace host.
/// Renders arbitrary multi-pane horizontal/vertical split trees from <see cref="MainWindowViewModel.RootSplitNode"/>,
/// pools <see cref="EditorGroupView"/> instances by GroupId so Skia terminals never reset on split/merge,
/// provides distraction-free transparent resize sashes (no blue highlight bar), and drives the workspace-wide
/// spring-damper 5-zone cross-pane tab drag-to-split overlay.
/// </summary>
public sealed class WorkspaceSplitHost : Panel
{
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorVertical = new(StandardCursorType.SizeNorthSouth);

    private readonly Border _treeHost = new() { ClipToBounds = false };
    private readonly Canvas _overlayCanvas = new() { IsHitTestVisible = false, ZIndex = 50 };
    private readonly Border _dropOverlay;
    private readonly TextBlock _dropArrowGlyph;
    private readonly TextBlock _dropHintText;
    private readonly Border _dragTabGhost;
    private readonly Ellipse _dragTabGhostDot;
    private readonly TextBlock _dragTabGhostLabel;

    private readonly Dictionary<string, EditorGroupView> _viewPool = new(StringComparer.Ordinal);
    private readonly Dictionary<WorkspaceBranchNode, Grid> _branchGrids = [];
    private MainWindowViewModel? _vm;

    // Cross-pane spring-damper drop preview state
    private SessionDocumentViewModel? _activeDragTab;
    private EditorGroupViewModel? _activeDragTargetGroup;
    private SplitDropDirection _activeDropDirection;
    private DispatcherTimer? _dropAnimTimer;
    private DateTime _dropLastTickUtc;
    private bool _dropHasRect;
    private double _dropCurX, _dropCurY, _dropCurW, _dropCurH, _dropCurOpacity, _dropCurScale = 0.92;
    private double _dropVelX, _dropVelY, _dropVelW, _dropVelH, _dropVelOpacity, _dropVelScale;
    private double _dropTargetX, _dropTargetY, _dropTargetW, _dropTargetH, _dropTargetOpacity, _dropTargetScale = 0.92;

    public WorkspaceSplitHost()
    {
        ClipToBounds = false;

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
            BoxShadow = BoxShadows.Parse("0 6 18 0 #55000000"),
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
            BoxShadow = BoxShadows.Parse("0 10 28 0 #55000000"),
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = TransformOperations.Parse("scale(0.94)"),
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
            BoxShadow = BoxShadows.Parse("0 8 22 0 #66000000"),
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
        if (_vm is not null)
        {
            _vm.SplitLayoutChanged -= OnSplitLayoutChanged;
            _vm = null;
        }

        base.OnDetachedFromVisualTree(e);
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
        if (_vm is null)
        {
            _treeHost.Child = null;
            return;
        }

        // Detach all pooled views from old parent grids before rebuilding so Avalonia never complains
        foreach (var view in _viewPool.Values)
        {
            DetachFromParent(view);
        }

        _treeHost.Child = null;
        _branchGrids.Clear();

        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _vm.EditorGroups)
        {
            liveIds.Add(group.GroupId);
        }

        foreach (var staleKey in _viewPool.Keys.Where(k => !liveIds.Contains(k)).ToList())
        {
            _viewPool.Remove(staleKey);
        }

        var newlyCreated = new List<EditorGroupView>();
        _treeHost.Child = BuildNodeVisual(_vm.RootSplitNode, newlyCreated);

        if (App.VisualVerification is null && _vm.IsSplitActive && newlyCreated.Count > 0)
        {
            foreach (var v in newlyCreated)
            {
                v.Opacity = 0.0;
                v.RenderTransformOrigin = RelativePoint.Center;
                v.RenderTransform = TransformOperations.Parse("scale(0.97)");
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
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = Avalonia.Animation.Easings.Easing.Parse("0.22,1,0.36,1"),
                    },
                    new Avalonia.Animation.TransformOperationsTransition
                    {
                        Property = RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(220),
                        Easing = Avalonia.Animation.Easings.Easing.Parse("0.22,1,0.36,1"),
                    },
                ];
                _viewPool[leaf.Group.GroupId] = view;
                newlyCreated.Add(view);
            }
            else if (!ReferenceEquals(view.DataContext, leaf.Group))
            {
                view.DataContext = leaf.Group;
            }

            return view;
        }

        var branch = (WorkspaceBranchNode)node;
        var grid = new Grid { ClipToBounds = false };
        var ratio = Math.Clamp(branch.Ratio, 0.15, 0.85);

        var firstVisual = BuildNodeVisual(branch.First, newlyCreated);
        var secondVisual = BuildNodeVisual(branch.Second, newlyCreated);
        var splitter = CreateBranchSplitter(branch, grid, firstVisual);

        if (branch.IsVertical)
        {
            grid.RowDefinitions.Add(new RowDefinition(ratio, GridUnitType.Star));
            grid.RowDefinitions.Add(new RowDefinition(6, GridUnitType.Pixel));
            grid.RowDefinitions.Add(new RowDefinition(1.0 - ratio, GridUnitType.Star));
            Grid.SetRow(firstVisual, 0);
            Grid.SetRow(splitter, 1);
            Grid.SetRow(secondVisual, 2);
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(ratio, GridUnitType.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(6, GridUnitType.Pixel));
            grid.ColumnDefinitions.Add(new ColumnDefinition(1.0 - ratio, GridUnitType.Star));
            Grid.SetColumn(firstVisual, 0);
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(secondVisual, 2);
        }

        grid.Children.Add(firstVisual);
        grid.Children.Add(splitter);
        grid.Children.Add(secondVisual);
        _branchGrids[branch] = grid;
        return grid;
    }

    private Border CreateBranchSplitter(WorkspaceBranchNode branch, Grid branchGrid, Control firstVisual)
    {
        // Distraction-free transparent resize sash (NO blue highlight bar on hover/drag!)
        var splitter = new Border
        {
            Background = Brushes.Transparent,
            Cursor = branch.IsVertical ? CursorVertical : CursorHorizontal,
            Width = branch.IsVertical ? double.NaN : 6,
            Height = branch.IsVertical ? 6 : double.NaN,
            Margin = branch.IsVertical ? new Thickness(4, 0) : new Thickness(0, 4),
        };
        ToolTip.SetTip(splitter, "拖动调整分栏比例（双击恢复 50/50）");

        var dragging = false;
        double startPos = 0;
        double startFirstSize = 0;

        splitter.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            dragging = true;
            var pos = e.GetPosition(branchGrid);
            startPos = branch.IsVertical ? pos.Y : pos.X;
            startFirstSize = branch.IsVertical ? firstVisual.Bounds.Height : firstVisual.Bounds.Width;
            e.Pointer.Capture(splitter);
            e.Handled = true;
        };

        splitter.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var pos = e.GetPosition(branchGrid);
            var total = Math.Max(1.0, (branch.IsVertical ? branchGrid.Bounds.Height : branchGrid.Bounds.Width) - 6.0);
            var minPane = Math.Min(branch.IsVertical ? 120.0 : 150.0, total * 0.35);
            var delta = (branch.IsVertical ? pos.Y : pos.X) - startPos;
            var wantFirst = Math.Clamp(startFirstSize + delta, minPane, Math.Max(minPane, total - minPane));
            var nextRatio = Math.Clamp(wantFirst / total, 0.15, 0.85);
            ApplyBranchRatio(branch, branchGrid, nextRatio);
        };

        splitter.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        };

        splitter.PointerCaptureLost += (_, _) => dragging = false;

        splitter.DoubleTapped += (_, e) =>
        {
            ApplyBranchRatio(branch, branchGrid, 0.5);
            e.Handled = true;
        };

        return splitter;
    }

    private static void ApplyBranchRatio(WorkspaceBranchNode branch, Grid grid, double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.15, 0.85);
        branch.Ratio = clamped;
        if (branch.IsVertical && grid.RowDefinitions.Count == 3)
        {
            grid.RowDefinitions[0].Height = new GridLength(clamped, GridUnitType.Star);
            grid.RowDefinitions[2].Height = new GridLength(1.0 - clamped, GridUnitType.Star);
        }
        else if (!branch.IsVertical && grid.ColumnDefinitions.Count == 3)
        {
            grid.ColumnDefinitions[0].Width = new GridLength(clamped, GridUnitType.Star);
            grid.ColumnDefinitions[2].Width = new GridLength(1.0 - clamped, GridUnitType.Star);
        }
    }

    public void SetRootSplitRatio(double ratio)
    {
        if (_vm?.RootSplitNode is WorkspaceBranchNode rootBranch && _branchGrids.TryGetValue(rootBranch, out var grid))
        {
            ApplyBranchRatio(rootBranch, grid, ratio);
        }
    }

    public EditorGroupView? FindViewForGroup(EditorGroupViewModel? group) =>
        group is not null && _viewPool.TryGetValue(group.GroupId, out var view) ? view : null;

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
        SessionDocumentViewModel tab,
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
        var dir = ResolveDropDirectionInPane(localPos, paneRect.Width, paneRect.Height, samePane);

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

    private static SplitDropDirection ResolveDropDirectionInPane(Point localPos, double w, double h, bool samePane)
    {
        if (w <= 0 || h <= 0) return SplitDropDirection.None;

        var rx = localPos.X / w;
        var ry = localPos.Y / h;

        if (!samePane)
        {
            // Hovering another pane: outer 24% edges split that pane, center 52% moves tab into it
            if (rx < 0.24) return SplitDropDirection.Left;
            if (rx > 0.76) return SplitDropDirection.Right;
            if (ry < 0.24) return SplitDropDirection.Top;
            if (ry > 0.76) return SplitDropDirection.Bottom;
            return SplitDropDirection.Center;
        }

        // Hovering own pane: drag away from tab bar to split in any of the 4 directions
        if (localPos.Y >= 34 || localPos.X < 32 || localPos.X > w - 32)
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
        if (_dropAnimTimer is not null) return;
        _dropLastTickUtc = DateTime.UtcNow;
        _dropAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, OnDropAnimTick);
        _dropAnimTimer.Start();
    }

    private void StopDropAnimation()
    {
        if (_dropAnimTimer is not null)
        {
            _dropAnimTimer.Stop();
            _dropAnimTimer = null;
        }
    }

    private void OnDropAnimTick(object? sender, EventArgs e)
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
        }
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
        _dropOverlay.RenderTransform = TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"scale({_dropCurScale:0.###})"));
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
