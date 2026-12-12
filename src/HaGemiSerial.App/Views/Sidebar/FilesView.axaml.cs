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

    private async void OnBrowseLogFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || viewModel.ActiveSession is null)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        var portName = viewModel.ActiveSession.SelectedPort?.PortName ?? "session";
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "选择记录文件路径",
            SuggestedFileName = $"{portName}_{DateTime.Now:yyyyMMdd_HHmmss}.log",
            DefaultExtension = "log",
        });

        var localPath = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
        {
            viewModel.ActiveSession.LogFilePath = localPath;
        }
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
