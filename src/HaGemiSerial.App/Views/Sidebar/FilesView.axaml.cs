using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class FilesView : UserControl
{
    public FilesView()
    {
        InitializeComponent();
    }

    private async void OnBrowseTransferFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择串口传输文件",
            AllowMultiple = false,
        });

        var localPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrEmpty(localPath))
        {
            viewModel.SidebarSession.TransferFilePath = localPath;
        }
    }
}
