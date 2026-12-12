using CommunityToolkit.Mvvm.ComponentModel;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Base node in the VS Code-style N-ary recursive split workspace tree.
/// Same-orientation splits add equal-weight siblings inside one <see cref="WorkspaceSplitGroupNode"/>
/// (e.g. 3 columns = 33.3% | 33.3% | 33.3%), while perpendicular splits nest a child group.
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
/// N-ary container dividing available space horizontally (Left | Mid | Right) or vertically (Top / Mid / Bottom)
/// among 2..N children with independent proportional weights (summing to ~1.0).
/// </summary>
public sealed class WorkspaceSplitGroupNode : WorkspaceSplitNode
{
    public WorkspaceSplitGroupNode(bool isVertical, IEnumerable<WorkspaceSplitNode> children, IEnumerable<double>? weights = null)
    {
        IsVertical = isVertical;
        Children = [.. children];
        Weights = weights is not null ? [.. weights] : CreateEqualWeights(Children.Count);
        NormalizeWeights();
    }

    public bool IsVertical { get; set; }
    public List<WorkspaceSplitNode> Children { get; }
    public List<double> Weights { get; }

    public void EqualizeWeights()
    {
        Weights.Clear();
        var count = Math.Max(1, Children.Count);
        var w = 1.0 / count;
        for (var i = 0; i < count; i++) Weights.Add(w);
    }

    public void NormalizeWeights()
    {
        while (Weights.Count < Children.Count) Weights.Add(1.0 / Math.Max(1, Children.Count));
        while (Weights.Count > Children.Count) Weights.RemoveAt(Weights.Count - 1);

        var sum = 0.0;
        for (var i = 0; i < Weights.Count; i++)
        {
            Weights[i] = Math.Max(0.08, Weights[i]);
            sum += Weights[i];
        }

        if (sum <= 0.0001)
        {
            EqualizeWeights();
            return;
        }

        for (var i = 0; i < Weights.Count; i++)
        {
            Weights[i] /= sum;
        }
    }

    public override void CollectLeaves(List<EditorGroupViewModel> result)
    {
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].CollectLeaves(result);
        }
    }

    public override bool ContainsGroup(EditorGroupViewModel group)
    {
        for (var i = 0; i < Children.Count; i++)
        {
            if (Children[i].ContainsGroup(group)) return true;
        }

        return false;
    }

    private static List<double> CreateEqualWeights(int count)
    {
        var list = new List<double>(Math.Max(1, count));
        var w = 1.0 / Math.Max(1, count);
        for (var i = 0; i < count; i++) list.Add(w);
        return list;
    }
}
