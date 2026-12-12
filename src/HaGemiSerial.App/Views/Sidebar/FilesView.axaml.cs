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
        try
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

            var session = viewModel.SidebarSession;
            var portName = session.SelectedPort?.PortName ?? "session";
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "选择记录文件路径",
                SuggestedFileName = $"{portName}_{DateTime.Now:yyyyMMdd_HHmmss}.log",
                DefaultExtension = "log",
            });

            var localPath = file?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(localPath))
            {
                session.LogFilePath = localPath;
            }
        }
        catch (Exception ex)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ShowToast($"选择记录路径失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnBrowseTransferFileClick(object? sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ShowToast($"选择传输文件失败: {ex.Message}", ToastKind.Error);
            }
        }
    }
}
