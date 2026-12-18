using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Initiates cross-pane tab drag-to-split gestures from any <see cref="EditorGroupView"/> tab pill
/// and delegates workspace-wide 5-zone hit-testing & spring-damper drop previews to <see cref="WorkspaceSplitHost"/>.
/// </summary>
internal sealed class TabDragSplitController
{
    private readonly Control _hostView;
    private readonly Func<EditorGroupViewModel?> _getGroupVm;
    private readonly Func<MainWindowViewModel?> _getMainVm;

    private WorkspaceDocumentViewModel? _dragTab;
    private Border? _dragTabBorder;
    private Point _tabDragStart;
    private bool _tabDragActive;
    private bool _releasingOwnCapture;

    public TabDragSplitController(
        Control hostView,
        Func<EditorGroupViewModel?> getGroupVm,
        Func<MainWindowViewModel?> getMainVm)
    {
        _hostView = hostView;
        _getGroupVm = getGroupVm;
        _getMainVm = getMainVm;
    }

    public void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_hostView).Properties.IsLeftButtonPressed
            || sender is not Border { DataContext: WorkspaceDocumentViewModel tab } tabBorder)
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
        // Capture immediately on press so fast downward flicks off the 22px tab pill never miss PointerMoved
        e.Pointer.Capture(tabBorder);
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
            ReleaseOwnCapture(e.Pointer);
            ResetDragState();
            return;
        }

        var localPos = e.GetPosition(_hostView);
        if (!_tabDragActive)
        {
            if (Math.Abs(localPos.X - _tabDragStart.X) < 8 && Math.Abs(localPos.Y - _tabDragStart.Y) < 8)
            {
                return;
            }

            _tabDragActive = true;
            tabBorder.Opacity = 0.45;
        }

        var splitHost = FindWorkspaceSplitHost();
        var groupVm = _getGroupVm();
        if (splitHost is not null && groupVm is not null)
        {
            splitHost.UpdateCrossPaneTabDrag(_dragTab, groupVm, e.GetPosition(splitHost));
        }
    }

    public void OnTabPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragTab is null)
        {
            return;
        }

        var wasDragging = _tabDragActive;
        var splitHost = FindWorkspaceSplitHost();
        if (wasDragging && splitHost is not null && _getGroupVm() is { } sourceGroup)
        {
            splitHost.UpdateCrossPaneTabDrag(_dragTab, sourceGroup, e.GetPosition(splitHost));
        }

        RestoreTabVisual();
        // Release capture under _releasingOwnCapture guard so synchronous PointerCaptureLost
        // NEVER wipes WorkspaceSplitHost's pending drop target before CommitCrossPaneTabDrag() runs!
        ReleaseOwnCapture(e.Pointer);

        if (wasDragging && splitHost is not null && splitHost.CommitCrossPaneTabDrag())
        {
            e.Handled = true;
        }
    }

    public void OnTabPointerCaptureLost()
    {
        if (_releasingOwnCapture)
        {
            return;
        }

        ResetDragState();
    }

    public void StopAnimation() => FindWorkspaceSplitHost()?.CancelCrossPaneTabDrag();

    private void ReleaseOwnCapture(IPointer pointer)
    {
        _releasingOwnCapture = true;
        try
        {
            pointer.Capture(null);
        }
        finally
        {
            _releasingOwnCapture = false;
        }
    }

    private void ResetDragState()
    {
        RestoreTabVisual();
        FindWorkspaceSplitHost()?.CancelCrossPaneTabDrag();
    }

    private void RestoreTabVisual()
    {
        if (_dragTabBorder is not null)
        {
            _dragTabBorder.Opacity = 1.0;
            _dragTabBorder = null;
        }

        _dragTab = null;
        _tabDragActive = false;
    }

    private WorkspaceSplitHost? FindWorkspaceSplitHost() =>
        _hostView.FindAncestorOfType<WorkspaceSplitHost>();
}
