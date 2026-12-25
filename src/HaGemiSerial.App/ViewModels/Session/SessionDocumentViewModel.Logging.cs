using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Logging;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel
{
    public static string[] LogTextFormatOptions { get; } = ["ASCII（原样）", "HEX（每行 16 字节）"];

    private bool _suppressRecordingNotify;
    private (string? RawPath, string? TextPath, string? DisplayPath)? _recordedPaths;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLogConfigurationLocked))] private bool _isLoggingToDisk;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLogConfigurationLocked))] private bool _isLogTransitioning;
    public bool IsLogConfigurationLocked => IsLoggingToDisk || IsLogTransitioning;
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

    private (string? RawPath, string? TextPath, string? DisplayPath) OutputPaths =>
        _recordedPaths ?? LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay);

    public string LogRawPathDisplay => OutputPaths.RawPath ?? "—";
    public string LogTextPathDisplay => OutputPaths.TextPath ?? "—";
    public string LogDisplayPathDisplay => OutputPaths.DisplayPath ?? "—";
    public bool CanRevealRawLog => LogWriteRaw && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealTextLog => LogWriteText && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealDisplayLog => LogWriteDisplay && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealAnyLog => CanRevealRawLog || CanRevealTextLog || CanRevealDisplayLog;

    private string DefaultLogBaseDirectory => string.IsNullOrWhiteSpace(LogDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HaGemiSerialLogs")
        : LogDirectory;

    private string EffectiveLogBasePath => !string.IsNullOrWhiteSpace(ActiveLogFilePath)
        ? ActiveLogFilePath
        : (!string.IsNullOrWhiteSpace(LogFilePath)
            ? LogFilePath
            : Path.Combine(
                DefaultLogBaseDirectory,
                $"{(SelectedPort?.PortName ?? "session").Replace(" ", "_")}.{LogPathDeriver.PickSuggestedExtension(LogWriteRaw, LogWriteText, LogWriteDisplay)}"));

    public RecordingOptions BuildRecordingOptions()
    {
        var trimmedPath = LogFilePath?.Trim() ?? string.Empty;
        var dir = !string.IsNullOrWhiteSpace(trimmedPath) ? Path.GetDirectoryName(trimmedPath) : null;
        return new RecordingOptions
        {
            LastPath = trimmedPath,
            LastDirectory = !string.IsNullOrWhiteSpace(dir) ? dir : (LogDirectory?.Trim() ?? string.Empty),
            WriteRaw = LogWriteRaw,
            WriteText = LogWriteText,
            WriteDisplay = LogWriteDisplay,
            AppendMode = LogAppendMode,
            TextFormatIndex = Math.Clamp(LogTextFormatIndex, 0, 1),
            RotateMaxMb = Math.Clamp(LogMaxFileSizeMb, 0, 10240),
        };
    }

    public void ApplyRecordingOptions(RecordingOptions? options, RecordingOptions? fallback = null)
    {
        if (IsLogConfigurationLocked) return;
        var source = options ?? fallback;
        if (source is null) return;

        _suppressRecordingNotify = true;
        try
        {
            LogWriteRaw = source.WriteRaw;
            LogWriteText = source.WriteText;
            LogWriteDisplay = source.WriteDisplay;
            LogAppendMode = source.AppendMode;
            LogTextFormatIndex = Math.Clamp(source.TextFormatIndex, 0, 1);
            LogMaxFileSizeMb = Math.Clamp(source.RotateMaxMb, 0, 10240);

            var path = !string.IsNullOrWhiteSpace(source.LastPath)
                ? source.LastPath.Trim()
                : (fallback?.LastPath?.Trim() ?? string.Empty);
            LogFilePath = path;

            var dir = !string.IsNullOrWhiteSpace(path)
                ? Path.GetDirectoryName(path)
                : (!string.IsNullOrWhiteSpace(source.LastDirectory)
                    ? source.LastDirectory.Trim()
                    : fallback?.LastDirectory?.Trim());
            if (!string.IsNullOrWhiteSpace(dir))
            {
                LogDirectory = dir;
            }
        }
        finally
        {
            _suppressRecordingNotify = false;
        }

        ResetRecordingPaths();
    }

    partial void OnLogFilePathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var dir = Path.GetDirectoryName(value.Trim());
            if (!string.IsNullOrWhiteSpace(dir))
            {
                _logDirectory = dir;
                OnPropertyChanged(nameof(LogDirectory));
            }
        }

        ResetRecordingPaths();
        NotifyRecordingSettingsChanged();
    }

    partial void OnLogDirectoryChanged(string value) => ResetRecordingPaths();
    partial void OnActiveLogFilePathChanged(string value) => NotifyLogPathProperties();

    partial void OnLogWriteRawChanged(bool value)
    {
        ResetRecordingPaths();
        NotifyRecordingSettingsChanged();
    }

    partial void OnLogWriteTextChanged(bool value)
    {
        ResetRecordingPaths();
        NotifyRecordingSettingsChanged();
    }

    partial void OnLogWriteDisplayChanged(bool value)
    {
        ResetRecordingPaths();
        NotifyRecordingSettingsChanged();
    }

    partial void OnLogAppendModeChanged(bool value) => NotifyRecordingSettingsChanged();

    partial void OnLogTextFormatIndexChanged(int value)
    {
        LogFormat = value == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;
        NotifyRecordingSettingsChanged();
    }

    partial void OnLogMaxFileSizeMbChanged(int value) => NotifyRecordingSettingsChanged();

    private void NotifyRecordingSettingsChanged()
    {
        if (!_suppressRecordingNotify)
        {
            SettingsModified?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ResetRecordingPaths()
    {
        _recordedPaths = null;
        NotifyLogPathProperties();
    }

    // A collision or a rotation can change just one output. Keep its actual location
    // available to Reveal after stop, until the user edits the target or formats.
    private void RefreshRecordingPaths()
    {
        var (raw, text, display) = Session.GetRecordingPaths();
        if (raw.Length == 0 && text.Length == 0 && display.Length == 0) return;
        var paths = (raw.Length == 0 ? null : raw, text.Length == 0 ? null : text, display.Length == 0 ? null : display);
        if (_recordedPaths == paths) return;
        _recordedPaths = paths;
        NotifyLogPathProperties();
    }

    private void NotifyLogPathProperties()
    {
        OnPropertyChanged(nameof(LogRawPathDisplay));
        OnPropertyChanged(nameof(LogTextPathDisplay));
        OnPropertyChanged(nameof(LogDisplayPathDisplay));
        OnPropertyChanged(nameof(CanRevealRawLog));
        OnPropertyChanged(nameof(CanRevealTextLog));
        OnPropertyChanged(nameof(CanRevealDisplayLog));
        OnPropertyChanged(nameof(CanRevealAnyLog));
    }

    [RelayCommand]
    public async Task BrowseLogFileAsync()
    {
        if (IsLogConfigurationLocked) return;

        try
        {
            var ext = LogPathDeriver.PickSuggestedExtension(LogWriteRaw, LogWriteText, LogWriteDisplay);
            var existingPath = LogFilePath?.Trim() ?? string.Empty;
            var suggestedDir = !string.IsNullOrWhiteSpace(existingPath)
                ? Path.GetDirectoryName(existingPath)
                : LogDirectory;

            var existingFileName = !string.IsNullOrWhiteSpace(existingPath)
                ? Path.GetFileName(existingPath)
                : null;
            string suggestedName;
            if (!string.IsNullOrWhiteSpace(existingFileName))
            {
                var stem = Path.GetFileNameWithoutExtension(LogPathDeriver.StripOwnSuffixOnce(existingFileName));
                suggestedName = string.IsNullOrWhiteSpace(stem) ? $"session.{ext}" : $"{stem}.{ext}";
            }
            else
            {
                var portName = (SelectedPort?.PortName ?? "session").Replace(" ", "_");
                suggestedName = $"{portName}_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}";
            }

            var path = await _deps.DialogService.PickSaveFileAsync(
                "选择记录文件路径",
                suggestedName,
                ext,
                suggestedDir);
            if (!string.IsNullOrEmpty(path) && !IsLogConfigurationLocked)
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
        if (IsLogTransitioning || Volatile.Read(ref _disposed) != 0) return;
        if (IsDraft || (!IsConnected && !IsLoggingToDisk))
        {
            LogErrorText = "请先打开串口再开始记录";
            return;
        }
        LogErrorText = string.Empty;
        IsLogTransitioning = true;
        try
        {
            if (IsLoggingToDisk) await StopRecordingAsync();
            else await StartRecordingAsync();
        }
        finally
        {
            IsLogTransitioning = false;
        }
    }

    private async Task StopRecordingAsync()
    {
        await Session.StopDiskLoggingAsync();
        if (Volatile.Read(ref _disposed) != 0) return;
        RefreshRecordingPaths();
        if (Session.LogLastError is { Length: > 0 } error)
        {
            LogErrorText = $"记录写入异常：{error}";
        }
        IsLoggingToDisk = false;
        IsLoggingPaused = false;
        ActiveLogFilePath = string.Empty;
        _lastStatLoggedBytes = -1;
        _lastStatLoggedSeconds = -1;
        _lastStatLoggedSkippedBytes = -1;
        LoggedSkippedBytesText = "0 B";
        LoggedDroppedChunks = 0;
        LoggedBytesText = "0 B";
        LoggedDisplayLines = 0;
        LogDurationText = DisplayFormatters.FormatDuration(TimeSpan.Zero);
    }

    private async Task StartRecordingAsync()
    {
        // Zero-friction start (matching FeiyuSerial): if all three formats are unchecked, default to Text log.
        if (!LogWriteRaw && !LogWriteText && !LogWriteDisplay)
        {
            LogWriteText = true;
        }

        var targetPath = EffectiveLogBasePath.Trim();
        string? fallbackPath;
        try
        {
            fallbackPath = await OpenRecordingAsync(targetPath);
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            IsLoggingToDisk = false;
            ActiveLogFilePath = string.Empty;
            LogErrorText = $"启动日志记录失败：{ex.Message}";
            return;
        }

        if (Volatile.Read(ref _disposed) != 0) return;
        if (fallbackPath is not null || string.IsNullOrWhiteSpace(LogFilePath))
        {
            LogFilePath = fallbackPath ?? targetPath;
        }
        RefreshRecordingPaths();
        ActiveLogFilePath = OutputPaths.TextPath ?? OutputPaths.RawPath ?? OutputPaths.DisplayPath ?? targetPath;
        _lastStatLoggedBytes = -1;
        _lastStatLoggedSeconds = -1;
        _lastStatLoggedSkippedBytes = -1;
        IsLoggingToDisk = true;
        IsLoggingPaused = false;
        if (fallbackPath is not null)
        {
            LogErrorText = $"原路径不可写，已自动改存至：{ActiveLogFilePath}";
        }

        NotifyRecordingSettingsChanged();
    }

    private async Task<string?> OpenRecordingAsync(string targetPath)
    {
        try
        {
            await StartDiskLoggingToPathAsync(targetPath);
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if (Volatile.Read(ref _disposed) != 0) throw;
            var fallbackPath = LogPathDeriver.BuildFallbackPath(
                _deps.GetDataDirectory?.Invoke() ?? AppConfigStore.DefaultDataDirectory,
                SelectedPort?.PortName, LogWriteRaw, LogWriteText, LogWriteDisplay);
            await StartDiskLoggingToPathAsync(fallbackPath, createNew: true);
            return fallbackPath;
        }
    }

    private Task StartDiskLoggingToPathAsync(string targetPath, bool createNew = false)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = DefaultLogBaseDirectory;
            targetPath = Path.Combine(dir, targetPath);
        }

        var filePrefix = Path.GetFileNameWithoutExtension(targetPath);
        if (string.IsNullOrWhiteSpace(filePrefix))
        {
            filePrefix = SelectedPort?.PortName.Replace(" ", "_") ?? "serial";
        }

        var (rawPath, textPath, displayPath) = LogPathDeriver.DerivePaths(targetPath, LogWriteRaw, LogWriteText, LogWriteDisplay);
        var textFormat = LogTextFormatIndex == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;

        return Session.StartDiskLoggingAsync(new LogWriterOptions
        {
            DirectoryPath = dir,
            FilePrefix = filePrefix,
            Format = LogWriteText ? textFormat : LogFileFormat.RawBinary,
            RawFilePath = rawPath,
            TextFilePath = textPath,
            DisplayFilePath = displayPath,
            TextFormat = textFormat,
            AppendMode = LogAppendMode,
            CreateNew = createNew,
            StreamBufferBytes = 128 * 1024,
            FlushIntervalMs = 200,
            MaxFileSizeBytes = LogMaxFileSizeMb <= 0 ? long.MaxValue : LogMaxFileSizeMb * 1024L * 1024L,
        });
    }

    [RelayCommand]
    public void RevealLogFile(string? kind)
    {
        if (IsLoggingToDisk) RefreshRecordingPaths();
        var raw = LogRawPathDisplay;
        var text = LogTextPathDisplay;
        var display = LogDisplayPathDisplay;

        var path = kind switch
        {
            "raw" => raw,
            "display" => display,
            "any" => text != "—" ? text : (raw != "—" ? raw : display),
            _ => text,
        };

        _deps.DialogService.RevealFileInShell(path);
    }

    [RelayCommand]
    public void TogglePauseLogging()
    {
        if (!IsLoggingToDisk || IsLogTransitioning || !_session.IsValueCreated)
        {
            return;
        }

        var next = !IsLoggingPaused;
        Session.SetLoggingPaused(next);
        IsLoggingPaused = next;
    }
}
