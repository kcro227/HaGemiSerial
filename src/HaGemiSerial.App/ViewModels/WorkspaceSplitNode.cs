using CommunityToolkit.Mvvm.ComponentModel;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Base node in the VS Code-style recursive binary split workspace tree.
/// </summary>
public abstract class WorkspaceSplitNode : ViewModelBase
{
    public abstract void CollectLeaves(List<EditorGroupViewModel> result);
    public abstract bool ContainsGroup(EditorGroupViewModel group);
}

/// <summary>
/// Leaf node hosting a single <see cref="EditorGroupViewModel"/> pane.
/// </summary>
public sealed class WorkspaceLeafNode : WorkspaceSplitNode
{
    public WorkspaceLeafNode(EditorGroupViewModel group) => Group = group;

    public EditorGroupViewModel Group { get; }

    public override void CollectLeaves(List<EditorGroupViewModel> result) => result.Add(Group);

    public override bool ContainsGroup(EditorGroupViewModel group) => ReferenceEquals(Group, group);
}

/// <summary>
/// Branch node dividing available space horizontally (Left | Right) or vertically (Top / Bottom)
/// between two child subtrees with a user-resizable proportional ratio.
/// </summary>
public sealed partial class WorkspaceBranchNode : WorkspaceSplitNode
{
    public WorkspaceBranchNode(bool isVertical, WorkspaceSplitNode first, WorkspaceSplitNode second, double ratio = 0.5)
    {
        IsVertical = isVertical;
        First = first;
        Second = second;
        _ratio = Math.Clamp(ratio, 0.15, 0.85);
    }

    public bool IsVertical { get; set; }
    public WorkspaceSplitNode First { get; set; }
    public WorkspaceSplitNode Second { get; set; }

    [ObservableProperty]
    private double _ratio = 0.5;

    public override void CollectLeaves(List<EditorGroupViewModel> result)
    {
        First.CollectLeaves(result);
        Second.CollectLeaves(result);
    }

    public override bool ContainsGroup(EditorGroupViewModel group) =>
        First.ContainsGroup(group) || Second.ContainsGroup(group);
}
