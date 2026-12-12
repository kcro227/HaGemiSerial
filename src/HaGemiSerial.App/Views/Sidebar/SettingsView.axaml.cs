using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Sidebar;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private async void OnBrowseBackgroundImageClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider is null || DataContext is not MainWindowViewModel vm)
            {
                return;
            }

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择自定义背景图片",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("图片文件") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] },
                    FilePickerFileTypes.All,
                ],
            });

            var localPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrEmpty(localPath))
            {
                vm.BackgroundImagePath = localPath;
            }
        }
        catch (Exception ex)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ShowToast($"选择背景图片失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnExportAllConfigClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider is null || DataContext is not MainWindowViewModel vm)
            {
                return;
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出完整配置 (JSON)",
                SuggestedFileName = $"HaGemiSerial-config-{DateTime.Now:yyyyMMdd}.json",
                DefaultExtension = "json",
            });

            var localPath = file?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(localPath))
            {
                await vm.ExportAllSettingsToFileAsync(localPath);
            }
        }
        catch (Exception ex)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ShowToast($"导出配置失败: {ex.Message}", ToastKind.Error);
            }
        }
    }

    private async void OnImportAllConfigClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider is null || DataContext is not MainWindowViewModel vm)
            {
                return;
            }

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入完整配置 (JSON)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("JSON 配置文件") { Patterns = ["*.json"] },
                    FilePickerFileTypes.All,
                ],
            });

            var localPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrEmpty(localPath))
            {
                await vm.ImportAllSettingsFromFileAsync(localPath);
            }
        }
        catch (Exception ex)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ShowToast($"导入配置失败: {ex.Message}", ToastKind.Error);
            }
        }
    }
}
