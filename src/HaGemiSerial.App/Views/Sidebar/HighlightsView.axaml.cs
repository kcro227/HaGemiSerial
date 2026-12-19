using Avalonia.Controls;
using Avalonia.Input;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.ViewModels.Features;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class HighlightsView : UserControl
{
    public HighlightsView()
    {
        InitializeComponent();
    }

    private void OnRuleEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel vm && vm.Highlights.IsRuleEditorOpen)
        {
            vm.Highlights.CancelRuleEditorCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRulePatternKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm && vm.Highlights.IsRuleEditorOpen)
        {
            vm.Highlights.SaveRuleEditorCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnGroupRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { DataContext: HighlightRuleGroupViewModel group }
            || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.Highlights.CommitRenameHighlightGroupCommand.Execute(group);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.Highlights.CancelRenameHighlightGroupCommand.Execute(group);
            e.Handled = true;
        }
    }
}
