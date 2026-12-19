using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.ViewModels.Features;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class QuickCommandsView : UserControl
{
    public QuickCommandsView()
    {
        InitializeComponent();
    }

    private void OnCommandItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border border
            || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Never send when the user clicked the Edit or Delete action buttons inside the row.
        if (e.Source is Visual sourceVisual && IsInsideButton(sourceVisual, border))
        {
            return;
        }

        if (DataContext is QuickCommandsViewModel vm
            && border.DataContext is QuickCommandItemViewModel item)
        {
            vm.SendQuickCommandCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnEditorPayloadKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is QuickCommandsViewModel vm)
        {
            vm.SaveQuickCommandCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnEditorBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is QuickCommandsViewModel vm && vm.IsEditorOpen)
        {
            vm.CancelEditorCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is QuickCommandsViewModel vm && !string.IsNullOrEmpty(vm.SearchQuery))
        {
            vm.SearchQuery = string.Empty;
            e.Handled = true;
        }
    }

    private void OnClearSearchClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is QuickCommandsViewModel vm)
        {
            vm.SearchQuery = string.Empty;
        }
    }

    private static bool IsInsideButton(Visual source, Visual stopAt)
    {
        for (Visual? cur = source; cur is not null && !ReferenceEquals(cur, stopAt); cur = cur.GetVisualParent())
        {
            if (cur is Button)
            {
                return true;
            }
        }

        return false;
    }
}
