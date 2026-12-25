using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace HaGemiSerial.App.Services;

public sealed record FileFilterOption(string Name, IReadOnlyList<string> Patterns);

/// <summary>
/// Platform-facing UI service abstracting file pickers, clipboard access, and OS shell exploration
/// so ViewModels stay testable and free of direct Avalonia TopLevel / Process.Start calls.
/// </summary>
public interface IDialogService
{
    void AttachWindow(Window? window);
    Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilterOption>? filters = null);
    Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string? suggestedDirectory = null);
    Task<string?> PickFolderAsync(string title);
    Task<string?> GetClipboardTextAsync();
    Task SetClipboardTextAsync(string text);
    void OpenDirectoryInShell(string directoryPath, bool createIfMissing = false);
    void RevealFileInShell(string filePath);
}

public sealed class AvaloniaDialogService : IDialogService
{
    private Window? _window;

    public void AttachWindow(Window? window) => _window = window;

    public async Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilterOption>? filters = null)
    {
        var storage = _window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }

        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        };

        if (filters is { Count: > 0 })
        {
            var list = new List<FilePickerFileType>(filters.Count + 1);
            foreach (var f in filters)
            {
                list.Add(new FilePickerFileType(f.Name) { Patterns = f.Patterns });
            }
            list.Add(FilePickerFileTypes.All);
            options.FileTypeFilter = list;
        }

        var files = await storage.OpenFilePickerAsync(options);
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string? suggestedDirectory = null)
    {
        var storage = _window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(suggestedDirectory) && Directory.Exists(suggestedDirectory))
        {
            try
            {
                startFolder = await storage.TryGetFolderFromPathAsync(suggestedDirectory);
            }
            catch
            {
                startFolder = null;
            }
        }

        var ext = (defaultExtension ?? string.Empty).Trim().TrimStart('.');
        var options = new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ext,
            SuggestedStartLocation = startFolder,
        };

        if (!string.IsNullOrEmpty(ext))
        {
            options.FileTypeChoices =
            [
                new FilePickerFileType(ext.ToUpperInvariant()) { Patterns = [$"*.{ext}"] },
                FilePickerFileTypes.All,
            ];
        }

        var file = await storage.SaveFilePickerAsync(options);
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var storage = _window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> GetClipboardTextAsync()
    {
        var clipboard = _window?.Clipboard;
        if (clipboard is null)
        {
            return null;
        }

        return await clipboard.TryGetTextAsync();
    }

    public async Task SetClipboardTextAsync(string text)
    {
        var clipboard = _window?.Clipboard;
        if (clipboard is not null && !string.IsNullOrEmpty(text))
        {
            await clipboard.SetTextAsync(text);
        }
    }

    public void OpenDirectoryInShell(string directoryPath, bool createIfMissing = false)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        try
        {
            if (createIfMissing)
            {
                Directory.CreateDirectory(directoryPath);
            }

            if (Directory.Exists(directoryPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = directoryPath,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Best-effort shell open
        }
    }

    public void RevealFileInShell(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath == "—")
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true,
                });
                return;
            }

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Best-effort shell reveal
        }
    }
}
