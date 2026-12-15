using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Logging;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel
{
    public static string[] LogTextFormatOptions { get; } = ["ASCII（原样）", "HEX（每行 16 字节）"];

    [ObservableProperty] private bool _isLoggingToDisk;
    [ObservableProperty] private bool _isLoggingPaused;
    [ObservableProperty] private string _logDirectory;
    [ObservableProperty] private string _logFilePath = string.Empty;
    [ObservableProperty] private bool _logWriteRaw = true;
    [ObservableProperty] private bool _logWriteText = true;
    [ObservableProperty] private bool _logWriteDisplay;
    [ObservableProperty] private bool _logAppendMode;
    [ObservableProperty] private int _logTextFormatIndex;
    [ObservableProperty] private LogFileFormat _logFormat = LogFileFormat.RawBinary;
    [ObservableProperty] private int _logMaxFileSizeMb;
    [ObservableProperty] private string _loggedBytesText = "0 B";
    [ObservableProperty] private string _loggedSkippedBytesText = "0 B";
    [ObservableProperty] private long _loggedDroppedChunks;
    [ObservableProperty] private long _loggedDisplayLines;
    [ObservableProperty] private string _logDurationText = DisplayFormatters.FormatDuration(TimeSpan.Zero);
    [ObservableProperty] private string _logErrorText = string.Empty;
    [ObservableProperty] private string _activeLogFilePath = string.Empty;

    public string LogRawPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).RawPath ?? "—";
    public string LogTextPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).TextPath ?? "—";
    public string LogDisplayPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).DisplayPath ?? "—";
    public bool CanRevealRawLog => LogWriteRaw && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealTextLog => LogWriteText && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealDisplayLog => LogWriteDisplay && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);

    private string EffectiveLogBasePath => !string.IsNullOrWhiteSpace(ActiveLogFilePath)
        ? ActiveLogFilePath
        : (!string.IsNullOrWhiteSpace(LogFilePath)
            ? LogFilePath
            : Path.Combine(
                string.IsNullOrWhiteSpace(LogDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HaGemiSerialLogs")
                    : LogDirectory,
                $"{(SelectedPort?.PortName ?? "session").Replace(" ", "_")}.log"));

    partial void OnLogFilePathChanged(string value) => NotifyLogPathProperties();
    partial void OnLogDirectoryChanged(string value) => NotifyLogPathProperties();
    partial void OnActiveLogFilePathChanged(string value) => NotifyLogPathProperties();
    partial void OnLogWriteRawChanged(bool value) => NotifyLogPathProperties();
    partial void OnLogWriteTextChanged(bool value) => NotifyLogPathProperties();
    partial void OnLogWriteDisplayChanged(bool value) => NotifyLogPathProperties();

    partial void OnLogTextFormatIndexChanged(int value)
    {
        LogFormat = value == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;
    }

    private void NotifyLogPathProperties()
    {
        OnPropertyChanged(nameof(LogRawPathDisplay));
        OnPropertyChanged(nameof(LogTextPathDisplay));
        OnPropertyChanged(nameof(LogDisplayPathDisplay));
        OnPropertyChanged(nameof(CanRevealRawLog));
        OnPropertyChanged(nameof(CanRevealTextLog));
        OnPropertyChanged(nameof(CanRevealDisplayLog));
    }

    [RelayCommand]
    public async Task BrowseLogFileAsync()
    {
        try
        {
            var portName = SelectedPort?.PortName ?? "session";
            var path = await _deps.DialogService.PickSaveFileAsync(
                "选择记录文件路径",
                $"{portName}_{DateTime.Now:yyyyMMdd_HHmmss}.log",
                "log");
            if (!string.IsNullOrEmpty(path))
            {
                LogFilePath = path;
            }
        }
        catch (Exception ex)
        {
            LogErrorText = $"选择记录路径失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ToggleDiskLoggingAsync()
    {
        if (IsDraft)
        {
            LogErrorText = "请先打开串口再开始记录";
            return;
        }
        LogErrorText = string.Empty;
        if (IsLoggingToDisk)
        {
            await Session.StopDiskLoggingAsync();
            IsLoggingToDisk = false;
            IsLoggingPaused = false;
            ActiveLogFilePath = string.Empty;
            LoggedSkippedBytesText = "0 B";
            LoggedDroppedChunks = 0;
            LoggedBytesText = "0 B";
            LoggedDisplayLines = 0;
            LogDurationText = DisplayFormatters.FormatDuration(TimeSpan.Zero);
            NotifyLogPathProperties();
            return;
        }

        if (!LogWriteRaw && !LogWriteText && !LogWriteDisplay)
        {
            LogErrorText = "请至少勾选一种输出格式（原始数据 / 文本日志 / 显示文本）";
            return;
        }

        try
        {
            var targetPath = EffectiveLogBasePath;
            var dir = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = string.IsNullOrWhiteSpace(LogDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HaGemiSerialLogs")
                    : LogDirectory;
            }
            else
            {
                LogDirectory = dir;
            }

            var filePrefix = Path.GetFileNameWithoutExtension(targetPath);
            if (string.IsNullOrWhiteSpace(filePrefix))
            {
                filePrefix = SelectedPort?.PortName.Replace(" ", "_") ?? "serial";
            }

            var (rawPath, textPath, displayPath) = LogPathDeriver.DerivePaths(targetPath, LogWriteRaw, LogWriteText, LogWriteDisplay);
            var textFormat = LogTextFormatIndex == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;

            Session.StartDiskLogging(new LogWriterOptions
            {
                DirectoryPath = dir,
                FilePrefix = filePrefix,
                Format = LogWriteText ? textFormat : LogFileFormat.RawBinary,
                RawFilePath = rawPath,
                TextFilePath = textPath,
                DisplayFilePath = displayPath,
                TextFormat = textFormat,
                AppendMode = LogAppendMode,
                StreamBufferBytes = 128 * 1024,
                FlushIntervalMs = 200,
                MaxFileSizeBytes = LogMaxFileSizeMb <= 0 ? long.MaxValue : LogMaxFileSizeMb * 1024L * 1024L,
            });
            ActiveLogFilePath = targetPath;
            IsLoggingToDisk = true;
            IsLoggingPaused = false;
            NotifyLogPathProperties();
        }
        catch (Exception ex)
        {
            IsLoggingToDisk = false;
            ActiveLogFilePath = string.Empty;
            LogErrorText = $"启动日志记录失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public void RevealLogFile(string? kind)
    {
        var path = kind switch
        {
            "raw" => !string.IsNullOrWhiteSpace(Session.CurrentLogRawPath) ? Session.CurrentLogRawPath : LogRawPathDisplay,
            "display" => !string.IsNullOrWhiteSpace(Session.CurrentLogDisplayPath) ? Session.CurrentLogDisplayPath : LogDisplayPathDisplay,
            _ => !string.IsNullOrWhiteSpace(Session.CurrentLogTextPath) ? Session.CurrentLogTextPath : LogTextPathDisplay,
        };

        _deps.DialogService.RevealFileInShell(path);
    }

    [RelayCommand]
    public void TogglePauseLogging()
    {
        if (!IsLoggingToDisk || !_session.IsValueCreated)
        {
            return;
        }

        var next = !IsLoggingPaused;
        Session.SetLoggingPaused(next);
        IsLoggingPaused = next;
    }
}
