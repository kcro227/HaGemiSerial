using Avalonia.Controls;
using Avalonia.Input;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class ConnectionsView : UserControl
{
    public ConnectionsView()
    {
        InitializeComponent();
    }

    private void OnPortAliasKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
        {
            vm.SavePortAliasCommand.Execute(null);
            e.Handled = true;
        }
    }
}
