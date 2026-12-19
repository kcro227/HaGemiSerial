using Avalonia.Controls;
using Avalonia;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    public void ScrollToCustomColorControls()
    {
        UpdateLayout();
        var maxOffset = Math.Max(0, SettingsScrollViewer.Extent.Height - SettingsScrollViewer.Viewport.Height);
        SettingsScrollViewer.Offset = new Vector(0, maxOffset);
        UpdateLayout();
    }
}
