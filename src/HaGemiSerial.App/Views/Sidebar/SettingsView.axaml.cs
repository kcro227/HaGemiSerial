using Avalonia.Controls;
using Avalonia;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as MainWindowViewModel)?.Appearance.EnsureSystemFontsLoaded();
    }

    public void ScrollToCustomColorControls()
    {
        UpdateLayout();
        var maxOffset = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
        SettingsScrollViewer.Offset = new Vector(0, maxOffset);
        UpdateLayout();
    }
}
