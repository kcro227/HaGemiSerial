using System.Text.Json;
using System.Text.Json.Serialization;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Routing;

namespace HaGemiSerial.Core.Configuration;

public sealed record RecordingOptions
{
    public string LastPath { get; init; } = string.Empty;
    public string LastDirectory { get; init; } = string.Empty;
    public bool WriteRaw { get; init; } = true;
    public bool WriteText { get; init; } = true;
    public bool WriteDisplay { get; init; }
    public bool AppendMode { get; init; }
    public int TextFormatIndex { get; init; }
    public int RotateMaxMb { get; init; }
}

public sealed record PortProfile
{
    public SerialPortSettings Port { get; init; } = new();
    public FramingOptions Framing { get; init; } = new();
    public double? FontSize { get; init; }
    public bool Hex { get; init; }
    public bool LineMode { get; init; } = true;
    public Mock.MockThroughputPreset? MockPreset { get; init; }
    public RecordingOptions? Recording { get; init; }
    public SessionSplitChannelsConfig? SplitChannels { get; init; }
}

public sealed record SavedTab
{
    public string Id { get; init; } = string.Empty;
    public string? PortKey { get; init; }
    public PlotExtractorConfig? Waveform { get; init; }
    public string? Source { get; init; }
}

public enum FloatingTabDockPosition
{
    TopRight = 0,
    TopCenter = 1,
    TopLeft = 2,
    BottomRight = 3,
    BottomCenter = 4,
    BottomLeft = 5,
    TitleBar = 6,
    Auto = 7,
}

public sealed record SavedPane
{
    public bool Vertical { get; init; }
    public double Weight { get; init; } = 1;
    public SavedPane[] Children { get; init; } = [];
    public SavedTab[] Tabs { get; init; } = [];
    public string? ActiveTab { get; init; }
    public bool Focused { get; init; }
    public FloatingTabDockPosition? FloatingTabDock { get; init; }
}

public enum AppBackdropMode
{
    Mica = 0,
    Acrylic = 1,
    Solid = 2,
    LiquidGlass = 3,
}

public sealed record QuickCommandItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string GroupName { get; init; } = "AT Commands";
    public string Name { get; init; } = "AT Check";
    public string Payload { get; init; } = "AT";
    public bool IsHex { get; init; }
    public string LineEnding { get; init; } = "CRLF";
    public bool EnableEscape { get; init; }
    public string ChecksumMode { get; init; } = "None";
    public string WaitForKeyword { get; init; } = string.Empty;
    public int WaitTimeoutMs { get; init; } = 1000;
}

public sealed record ProtocolFieldConfig
{
    public string Name { get; init; } = "Field";
    public int ByteOffset { get; init; }
    public string DataType { get; init; } = "uint16";
    public bool BigEndian { get; init; }
    public int Length { get; init; } = 2;
    public double Scale { get; init; } = 1.0;
    public string Unit { get; init; } = string.Empty;
}

public sealed record ProtocolRuleConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "Telemetry Frame";
    public bool IsEnabled { get; init; } = true;
    public string HeaderHex { get; init; } = "AA 55";
    public int LengthFieldOffset { get; init; } = 2;
    public int LengthFieldSize { get; init; } = 1;
    public int MinFrameLength { get; init; } = 6;
    public string ChecksumMode { get; init; } = "CRC16-Modbus";
    public List<ProtocolFieldConfig> Fields { get; init; } = [];
}

public sealed record AutoReplyRuleConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "PING -> PONG";
    public bool IsEnabled { get; init; } = true;
    public string MatchMode { get; init; } = "PlainText";
    public string MatchPattern { get; init; } = "PING";
    public int DelayMs { get; init; } = 10;
    public bool UseScript { get; init; }
    public string ReplyPayload { get; init; } = "PONG\\r\\n";
    public bool ReplyIsHex { get; init; }
    public string ScriptCode { get; init; } = "return 'ACK:' + text.trim() + '\\r\\n';";
    public int MaxTriggersPerSecond { get; init; } = 20;
}

public sealed record CustomThemeDefinition
{
    public string Name { get; init; } = "自定义主题";
    public bool IsDark { get; init; } = true;
    public AppBackdropMode BackdropMode { get; init; } = AppBackdropMode.Acrylic;
    public double PanelGlassOpacity { get; init; } = 0.82;
    public string AccentHex { get; init; } = "#0E639C";
    public string DeepHex { get; init; } = "#181818";
    public string SidebarHex { get; init; } = "#252526";
    public string EditorHex { get; init; } = "#1E1E1E";
    public string TitlebarHex { get; init; } = "#323233";
}

public sealed record AppSettings
{
    public string Language { get; init; } = "zh-CN";
    public bool IsDarkTheme { get; init; } = true;
    public string ThemePreset { get; init; } = "VS Code Dark+";
    public string AccentPreset { get; init; } = "TechBlue";
    public string CustomAccentHex { get; init; } = "#0E639C";
    public string CustomDeepHex { get; init; } = string.Empty;
    public string CustomSidebarHex { get; init; } = string.Empty;
    public string CustomEditorHex { get; init; } = string.Empty;
    public string CustomTitlebarHex { get; init; } = string.Empty;
    public List<CustomThemeDefinition> CustomThemes { get; init; } = [];
    public string RxColorHex { get; init; } = "#E7E7E7";
    public string TxColorHex { get; init; } = "#569CD6";
    public string SysColorHex { get; init; } = "#8F8F8F";
    public string TimestampColorHex { get; init; } = "#6A9955";
    public string RxMarkColorHex { get; init; } = "#8F8F8F";
    public string TxMarkColorHex { get; init; } = "#569CD6";
    public AppBackdropMode BackdropMode { get; init; } = AppBackdropMode.Solid;
    public string BackgroundImagePath { get; init; } = string.Empty;
    public double BackgroundImageOpacity { get; init; } = 0.22;
    public double BackgroundImageBlurRadius { get; init; }
    public string BackgroundImageStretch { get; init; } = "UniformToFill";
    public double BackgroundImageCropX { get; init; }
    public double BackgroundImageCropY { get; init; }
    public double BackgroundImageCropW { get; init; } = 1.0;
    public double BackgroundImageCropH { get; init; } = 1.0;
    public string BackgroundImageCropAspect { get; init; } = "Free";
    public double PanelGlassOpacity { get; init; } = 0.84;
    public string UiFontFamily { get; init; } = "Segoe UI, Microsoft YaHei UI, Inter";
    public string TerminalFontFamily { get; init; } = "JetBrains Mono";
    public double TerminalFontSize { get; init; } = 13.0;
    public int RingBufferCapacity { get; init; } = 200_000;
    public int RingBufferSizeMb { get; init; } = 64;
    public double LeftDrawerWidth { get; init; } = 300.0;
    public bool? SidebarWidthUser { get; init; }
    public bool IsLeftDrawerOpen { get; init; } = true;
    public double TxPaneHeight { get; init; } = 124.0;
    public double PlotterHeight { get; init; } = 180.0;
    public bool IsTxPaneCollapsed { get; init; }
    public bool IsTxPaneHidden { get; init; }
    public double WindowWidth { get; init; } = 1280.0;
    public double WindowHeight { get; init; } = 800.0;
    public bool IsWindowMaximized { get; init; }
    public bool IsFocusMode { get; init; }
    public bool UseFloatingTabs { get; init; } = true;
    public FloatingTabDockPosition FloatingTabDock { get; init; } = FloatingTabDockPosition.Auto;

    // FeiyuSerial Display view settings
    public string EncodingName { get; init; } = "utf8";
    public bool EnableAnsiColors { get; init; } = true;
    public bool ShowTimestamp { get; init; } = true;
    public string TimestampFormat { get; init; } = "hmsms";
    public string TimestampCustomTemplate { get; init; } = "%h:%m:%s.%f";
    public bool ShowGapMarker { get; init; } = true;
    public bool ShowFramingReason { get; init; } = true;
    public bool ShowDeltaTime { get; init; }
    public bool WordWrap { get; init; }
    public bool FilterOnlyMatching { get; init; }
    public bool ShowTxInRx { get; init; } = true;
    public string TxMark { get; init; } = "»";
    public string RxMark { get; init; } = "«";
    public int RefreshFpsCap { get; init; } // 0 = uncapped, -1 = follow display VSync, >0 = explicit FPS cap
    public Dictionary<string, string> PortAliases { get; init; } = [];
    public string? DockLayoutJson { get; init; }
    public SerialPortSettings DefaultPortSettings { get; init; } = new();
    public Dictionary<string, PortProfile> PortProfiles { get; init; } = [];
    public SavedPane? Workspace { get; init; }
    public string? ActiveSessionId { get; init; }
    public string? PreferredPortKey { get; init; }
    public bool RestoreWorkspace { get; init; } = true;
    public FramingOptions DefaultFramingOptions { get; init; } = new();
    public RecordingOptions Recording { get; init; } = new();
    public bool HighlightRulesEnabled { get; init; } = true;
    public List<HighlightRuleGroup> HighlightRuleGroups { get; init; } = [];
    public List<HighlightRule> HighlightRules { get; init; } = [];
    public List<QuickCommandItem> QuickCommands { get; init; } = [];
    public List<ProtocolRuleConfig> ProtocolRules { get; init; } = [];
    public List<AutoReplyRuleConfig> AutoReplyRules { get; init; } = [];
    public PlotExtractorConfig PlotExtractor { get; init; } = new();
    public List<string> SendHistory { get; init; } = [];
    public int SendHistoryLimit { get; init; } = 50;

    public static AppSettings CreateDefault() => new()
    {
        ThemePreset = "Signal Dark",
        AccentPreset = "SignalBlue",
        HighlightRulesEnabled = true,
        HighlightRuleGroups =
        [
            new HighlightRuleGroup
            {
                Id = "g-default",
                Name = "默认",
                IsEnabled = true,
                IsCollapsed = false,
                Rules = [.. HighlightEngine.CreateDefaultRules()],
            },
        ],
        HighlightRules = [.. HighlightEngine.CreateDefaultRules()],
        QuickCommands =
        [
            new QuickCommandItem { GroupName = "AT Commands", Name = "AT Handshake", Payload = "AT", LineEnding = "CRLF" },
            new QuickCommandItem { GroupName = "AT Commands", Name = "Firmware Info", Payload = "AT+GMR", LineEnding = "CRLF" },
            new QuickCommandItem { GroupName = "AT Commands", Name = "Reset Module", Payload = "AT+RST", LineEnding = "CRLF" },
            new QuickCommandItem { GroupName = "Modbus RTU", Name = "Read Holding Regs (01 03)", Payload = "01 03 00 00 00 04", IsHex = true, LineEnding = "None", ChecksumMode = "CRC16-Modbus" },
            new QuickCommandItem { GroupName = "Diagnostics", Name = "PING Loopback", Payload = "PING", LineEnding = "CRLF" },
        ],
        ProtocolRules =
        [
            new ProtocolRuleConfig
            {
                Name = "AA55 Sensor Telemetry",
                IsEnabled = true,
                HeaderHex = "AA 55",
                LengthFieldOffset = 2,
                LengthFieldSize = 1,
                MinFrameLength = 11,
                ChecksumMode = "CRC16-Modbus",
                Fields =
                [
                    new ProtocolFieldConfig { Name = "Seq", ByteOffset = 3, DataType = "uint16", BigEndian = false, Length = 2 },
                    new ProtocolFieldConfig { Name = "Temp", ByteOffset = 5, DataType = "int16", BigEndian = false, Length = 2, Scale = 0.01, Unit = "°C" },
                    new ProtocolFieldConfig { Name = "Voltage", ByteOffset = 7, DataType = "uint16", BigEndian = false, Length = 2, Scale = 0.001, Unit = "V" },
                ],
            },
        ],
        AutoReplyRules =
        [
            new AutoReplyRuleConfig
            {
                Name = "PING Auto-PONG",
                IsEnabled = false,
                MatchMode = "PlainText",
                MatchPattern = "PING",
                DelayMs = 15,
                UseScript = false,
                ReplyPayload = "PONG\\r\\n",
            },
        ],
    };
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(CustomThemeDefinition))]
[JsonSerializable(typeof(SerialPortSettings))]
[JsonSerializable(typeof(SerialPortInfo))]
[JsonSerializable(typeof(FramingOptions))]
[JsonSerializable(typeof(HighlightRule))]
[JsonSerializable(typeof(HighlightRuleSetExport))]
[JsonSerializable(typeof(QuickCommandItem))]
[JsonSerializable(typeof(ProtocolRuleConfig))]
[JsonSerializable(typeof(ProtocolFieldConfig))]
[JsonSerializable(typeof(AutoReplyRuleConfig))]
[JsonSerializable(typeof(PlotExtractorConfig))]
[JsonSerializable(typeof(SessionSplitChannelsConfig))]
[JsonSerializable(typeof(ChannelPaneConfig))]
[JsonSerializable(typeof(ChannelRouteRule))]
[JsonSerializable(typeof(ChannelRuleMatchMode))]
[JsonSerializable(typeof(FloatingTabDockPosition))]
public sealed partial class AppJsonSerializerContext : JsonSerializerContext;

public sealed class AppConfigStore
{
    private readonly Lock _fileSync = new();
    private readonly bool _hasExplicitOverride;
    private string _settingsPath;

    public static string DefaultDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HaGemiSerial");

    private static string PointerFilePath => Path.Combine(DefaultDataDirectory, "config-dir.txt");

    public AppConfigStore(string? directoryPath = null)
    {
        var envDirectory = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        _hasExplicitOverride = !string.IsNullOrWhiteSpace(directoryPath) || !string.IsNullOrWhiteSpace(envDirectory);

        string dir;
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            dir = directoryPath.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(envDirectory))
        {
            dir = envDirectory.Trim();
        }
        else
        {
            dir = ReadCustomDirectoryPointer() ?? DefaultDataDirectory;
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            dir = DefaultDataDirectory;
            Directory.CreateDirectory(dir);
        }

        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public string SettingsFilePath
    {
        get
        {
            using (_fileSync.EnterScope())
            {
                return _settingsPath;
            }
        }
    }

    public string DataDirectoryPath => Path.GetDirectoryName(SettingsFilePath) ?? DefaultDataDirectory;

    public static string? ReadCustomDirectoryPointer(string? pointerFileOverride = null)
    {
        var path = pointerFileOverride ?? PointerFilePath;
        try
        {
            if (!File.Exists(path)) return null;
            var raw = File.ReadAllText(path, System.Text.Encoding.UTF8).Trim();
            return !string.IsNullOrWhiteSpace(raw) && Path.IsPathRooted(raw) ? raw : null;
        }
        catch
        {
            return null;
        }
    }

    public bool SetDataDirectory(string? newDirectoryPath, AppSettings? settingsToMigrate = null, string? pointerFileOverride = null)
    {
        var trimmed = newDirectoryPath?.Trim();
        var useDefault = string.IsNullOrWhiteSpace(trimmed);
        var targetDir = useDefault ? DefaultDataDirectory : Path.GetFullPath(trimmed!);
        bool targetHadExistingSettings;

        using (_fileSync.EnterScope())
        {
            Directory.CreateDirectory(targetDir);
            var targetSettingsPath = Path.Combine(targetDir, "settings.json");
            targetHadExistingSettings = File.Exists(targetSettingsPath);

            if (!_hasExplicitOverride || pointerFileOverride is not null)
            {
                var ptrPath = pointerFileOverride ?? PointerFilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(ptrPath) ?? DefaultDataDirectory);
                if (useDefault || string.Equals(
                        targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        DefaultDataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(ptrPath)) File.Delete(ptrPath);
                }
                else
                {
                    File.WriteAllText(ptrPath, targetDir, System.Text.Encoding.UTF8);
                }
            }

            _settingsPath = targetSettingsPath;
        }

        if (settingsToMigrate is not null && !targetHadExistingSettings)
        {
            Save(settingsToMigrate);
        }

        return targetHadExistingSettings;
    }

    public AppSettings Load()
    {
        using (_fileSync.EnterScope())
        {
            try
            {
                if (!File.Exists(_settingsPath))
                {
                    return AppSettings.CreateDefault();
                }

                var json = File.ReadAllText(_settingsPath);
                AppSettings? loaded;
                bool hasSidebarWidthUser;
                bool hasLeftDrawerWidth;
                bool hasHighlightGroups;
                bool hasHighlightRules;
                bool hasQuickCommands;
                bool hasProtocolRules;
                bool hasAutoReplyRules;
                using (var document = JsonDocument.Parse(json))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        BackupCorruptSettingsFile();
                        return AppSettings.CreateDefault();
                    }

                    hasSidebarWidthUser = root.TryGetProperty("sidebarWidthUser", out _);
                    hasLeftDrawerWidth = root.TryGetProperty("leftDrawerWidth", out _);
                    hasHighlightGroups = root.TryGetProperty("highlightRuleGroups", out _);
                    hasHighlightRules = root.TryGetProperty("highlightRules", out _);
                    hasQuickCommands = root.TryGetProperty("quickCommands", out _);
                    hasProtocolRules = root.TryGetProperty("protocolRules", out _);
                    hasAutoReplyRules = root.TryGetProperty("autoReplyRules", out _);
                    loaded = root.Deserialize(AppJsonSerializerContext.Default.AppSettings);
                }

                if (loaded is null)
                {
                    BackupCorruptSettingsFile();
                    return AppSettings.CreateDefault();
                }

                loaded = Sanitize(loaded, fromExternalImport: false);

                // Earlier C# builds persisted a width without recording whether it came from a drag.
                if (!hasSidebarWidthUser)
                {
                    var isCustomWidth = hasLeftDrawerWidth
                        && Math.Abs(loaded.LeftDrawerWidth - 285.0) > 0.01
                        && Math.Abs(loaded.LeftDrawerWidth - 300.0) > 0.01;
                    loaded = loaded with { SidebarWidthUser = isCustomWidth };
                }

                // Only fill missing default sections when upgrading from minimal configs (never wipe explicit empty arrays)
                if (!hasHighlightGroups && !hasHighlightRules && !hasQuickCommands)
                {
                    var def = AppSettings.CreateDefault();
                    loaded = loaded with
                    {
                        HighlightRuleGroups = def.HighlightRuleGroups,
                        HighlightRules = def.HighlightRules,
                        QuickCommands = def.QuickCommands,
                        ProtocolRules = hasProtocolRules ? loaded.ProtocolRules : def.ProtocolRules,
                        AutoReplyRules = hasAutoReplyRules ? loaded.AutoReplyRules : def.AutoReplyRules,
                    };
                }

                return loaded;
            }
            catch
            {
                BackupCorruptSettingsFile();
                return AppSettings.CreateDefault();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using (_fileSync.EnterScope())
        {
            var sanitized = Sanitize(settings, fromExternalImport: false);
            var tmp = $"{_settingsPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(sanitized, AppJsonSerializerContext.Default.AppSettings);
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192))
                using (var sw = new StreamWriter(fs, System.Text.Encoding.UTF8))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        File.Move(tmp, _settingsPath, overwrite: true);
                        return;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(25 * (attempt + 1));
                    }
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore cleanup fault */ }
                throw;
            }
        }
    }

    public static string ExportSettingsJson(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(Sanitize(settings, fromExternalImport: false), AppJsonSerializerContext.Default.AppSettings);
    }

    public static AppSettings ImportSettingsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("配置内容为空。");
        }

        var loaded = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings)
                     ?? throw new InvalidDataException("无法解析配置 JSON。");
        return Sanitize(loaded, fromExternalImport: true);
    }

    public static string ExportHighlightRules(IEnumerable<HighlightRule> rules) =>
        JsonSerializer.Serialize(
            new HighlightRuleSetExport { Rules = [.. rules.Where(r => r is not null)] },
            AppJsonSerializerContext.Default.HighlightRuleSetExport);

    public static List<HighlightRule> ImportHighlightRules(string json)
    {
        var parsed = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.HighlightRuleSetExport);
        return parsed?.Rules?.Where(r => r is not null).ToList() ?? [];
    }

    private static RecordingOptions SanitizeRecording(RecordingOptions? recording)
    {
        if (recording is null) return new RecordingOptions();
        return recording with
        {
            LastPath = recording.LastPath?.Trim() ?? string.Empty,
            LastDirectory = recording.LastDirectory?.Trim() ?? string.Empty,
            TextFormatIndex = Math.Clamp(recording.TextFormatIndex, 0, 1),
            RotateMaxMb = Math.Clamp(recording.RotateMaxMb, 0, 10240),
        };
    }

    private static Dictionary<string, PortProfile> SanitizeProfiles(Dictionary<string, PortProfile>? profiles)
    {
        var result = new Dictionary<string, PortProfile>(StringComparer.OrdinalIgnoreCase);
        if (profiles is null) return result;
        foreach (var (key, profile) in profiles)
        {
            if (string.IsNullOrWhiteSpace(key) || profile?.Port is not { } port ||
                port.BaudRate < 110 || port.DataBits is < 5 or > 8 || !Enum.IsDefined(port.Parity) ||
                !Enum.IsDefined(port.StopBits) || !Enum.IsDefined(port.FlowControl)) continue;
            var framing = profile.Framing ?? new FramingOptions();
            result[key] = profile with
            {
                FontSize = profile.FontSize is >= 8 and <= 32 ? profile.FontSize : null,
                MockPreset = profile.MockPreset is { } preset && Enum.IsDefined(preset) ? preset : null,
                Recording = profile.Recording is not null ? SanitizeRecording(profile.Recording) : null,
                Framing = framing with
                {
                    Mode = Enum.IsDefined(framing.Mode) ? framing.Mode : FramingMode.NewLine,
                    HeaderBytes = framing.HeaderBytes ?? [], FooterBytes = framing.FooterBytes ?? [],
                    TimeoutMs = Math.Clamp(framing.TimeoutMs, 1, 5000),
                    FixedLengthBytes = Math.Clamp(framing.FixedLengthBytes, 1, 65536),
                },
            };
        }
        return result;
    }

    public static AppSettings Sanitize(AppSettings settings, bool fromExternalImport)
    {
        var bgPath = settings.BackgroundImagePath ?? string.Empty;
        // Reject UNC network paths (\\server\share) to prevent outbound SMB/NTLM credential leakage
        if (bgPath.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) || bgPath.TrimStart().StartsWith("//", StringComparison.Ordinal))
        {
            bgPath = string.Empty;
        }

        var framing = settings.DefaultFramingOptions ?? new FramingOptions();
        framing = framing with
        {
            HeaderBytes = framing.HeaderBytes ?? [],
            FooterBytes = framing.FooterBytes ?? [],
            MaxFrameLength = Math.Clamp(framing.MaxFrameLength, 64, 16 * 1024 * 1024),
            FixedLengthBytes = Math.Clamp(framing.FixedLengthBytes, 1, 1024 * 1024),
            TimeoutMs = Math.Clamp(framing.TimeoutMs, 1, 60_000),
        };

        var autoReplies = (settings.AutoReplyRules ?? [])
            .Where(r => r is not null)
            .Select(r => fromExternalImport && r.UseScript ? r with { IsEnabled = false } : r)
            .ToList();

        var groups = (settings.HighlightRuleGroups ?? [])
            .Where(g => g is not null)
            .Select(g => g with { Rules = (g.Rules ?? []).Where(r => r is not null).ToList() })
            .ToList();

        var protocols = (settings.ProtocolRules ?? [])
            .Where(p => p is not null)
            .Select(p => p with { Fields = (p.Fields ?? []).Where(f => f is not null).ToList() })
            .ToList();

        var customThemes = (settings.CustomThemes ?? [])
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => t with
            {
                Name = t.Name.Trim(),
                BackdropMode = Enum.IsDefined(t.BackdropMode) ? t.BackdropMode : AppBackdropMode.Acrylic,
                PanelGlassOpacity = ClampFinite(t.PanelGlassOpacity, 0.05, 1.0, 0.82),
            })
            .ToList();

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (settings.PortAliases is not null)
        {
            foreach (var (k, v) in settings.PortAliases)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is not null)
                {
                    aliases[k.Trim()] = v;
                }
            }
        }

        var cropX = ClampFinite(settings.BackgroundImageCropX, 0.0, 0.95, 0.0);
        var cropY = ClampFinite(settings.BackgroundImageCropY, 0.0, 0.95, 0.0);
        var rawCropW = double.IsFinite(settings.BackgroundImageCropW) && settings.BackgroundImageCropW > 0
            ? settings.BackgroundImageCropW
            : 1.0;
        var rawCropH = double.IsFinite(settings.BackgroundImageCropH) && settings.BackgroundImageCropH > 0
            ? settings.BackgroundImageCropH
            : 1.0;
        var historyLimit = Math.Clamp(settings.SendHistoryLimit, 10, 500);
        var defaultPort = settings.DefaultPortSettings ?? new SerialPortSettings();
        defaultPort = defaultPort with
        {
            BaudRate = Math.Clamp(defaultPort.BaudRate, 110, 12_000_000),
            DataBits = Math.Clamp(defaultPort.DataBits, 5, 8),
            Parity = Enum.IsDefined(defaultPort.Parity) ? defaultPort.Parity : SerialParity.None,
            StopBits = Enum.IsDefined(defaultPort.StopBits) ? defaultPort.StopBits : SerialStopBits.One,
            FlowControl = Enum.IsDefined(defaultPort.FlowControl) ? defaultPort.FlowControl : SerialFlowControl.None,
        };

        return settings with
        {
            Language = string.IsNullOrWhiteSpace(settings.Language) ? "zh-CN" : settings.Language,
            ThemePreset = string.IsNullOrWhiteSpace(settings.ThemePreset) ? "VS Code Dark+" : settings.ThemePreset,
            AccentPreset = string.IsNullOrWhiteSpace(settings.AccentPreset) ? "TechBlue" : settings.AccentPreset,
            BackdropMode = Enum.IsDefined(settings.BackdropMode) ? settings.BackdropMode : AppBackdropMode.Solid,
            CustomDeepHex = settings.CustomDeepHex ?? string.Empty,
            CustomSidebarHex = settings.CustomSidebarHex ?? string.Empty,
            CustomEditorHex = settings.CustomEditorHex ?? string.Empty,
            CustomTitlebarHex = settings.CustomTitlebarHex ?? string.Empty,
            TimestampColorHex = settings.TimestampColorHex ?? "#6A9955",
            RxMarkColorHex = settings.RxMarkColorHex ?? "#8F8F8F",
            TxMarkColorHex = settings.TxMarkColorHex ?? "#569CD6",
            TxMark = settings.TxMark ?? "»",
            RxMark = settings.RxMark ?? "«",
            CustomThemes = customThemes,
            BackgroundImagePath = bgPath,
            BackgroundImageOpacity = ClampFinite(settings.BackgroundImageOpacity, 0.0, 1.0, 0.22),
            BackgroundImageBlurRadius = ClampFinite(settings.BackgroundImageBlurRadius, 0.0, 48.0, 0.0),
            BackgroundImageCropX = cropX,
            BackgroundImageCropY = cropY,
            BackgroundImageCropW = ClampFinite(rawCropW, 0.05, 1.0 - cropX, 1.0 - cropX),
            BackgroundImageCropH = ClampFinite(rawCropH, 0.05, 1.0 - cropY, 1.0 - cropY),
            BackgroundImageCropAspect = settings.BackgroundImageCropAspect is "1:1" or "4:3" or "16:9" ? settings.BackgroundImageCropAspect : "Free",
            PanelGlassOpacity = ClampFinite(settings.PanelGlassOpacity, 0.05, 1.0, 0.84),
            TerminalFontSize = ClampFinite(settings.TerminalFontSize, 8.0, 32.0, 13.0),
            RingBufferCapacity = Math.Clamp(settings.RingBufferCapacity, 10_000, 2_000_000),
            RingBufferSizeMb = Math.Clamp(settings.RingBufferSizeMb, 1, 256),
            LeftDrawerWidth = ClampFinite(settings.LeftDrawerWidth, 200.0, 620.0, 300.0),
            TxPaneHeight = ClampFinite(settings.TxPaneHeight, 64.0, 480.0, 124.0),
            PlotterHeight = double.IsFinite(settings.PlotterHeight) && settings.PlotterHeight > 0
                ? Math.Clamp(settings.PlotterHeight, 90.0, 560.0)
                : 180.0,
            WindowWidth = ClampFinite(settings.WindowWidth, 1024.0, 7680.0, 1280.0),
            WindowHeight = ClampFinite(settings.WindowHeight, 640.0, 4320.0, 800.0),
            FloatingTabDock = Enum.IsDefined(settings.FloatingTabDock) ? settings.FloatingTabDock : FloatingTabDockPosition.Auto,
            Workspace = SanitizeSavedPane(settings.Workspace),
            SendHistoryLimit = historyLimit,
            PortAliases = aliases,
            DefaultPortSettings = defaultPort,
            PortProfiles = SanitizeProfiles(settings.PortProfiles),
            DefaultFramingOptions = framing,
            Recording = SanitizeRecording(settings.Recording),
            HighlightRuleGroups = groups,
            HighlightRules = (settings.HighlightRules ?? []).Where(r => r is not null).ToList(),
            QuickCommands = (settings.QuickCommands ?? []).Where(q => q is not null).ToList(),
            ProtocolRules = protocols,
            AutoReplyRules = autoReplies,
            PlotExtractor = settings.PlotExtractor ?? new PlotExtractorConfig(),
            SendHistory = (settings.SendHistory ?? []).Where(h => !string.IsNullOrEmpty(h)).Take(historyLimit).ToList(),
        };
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static SavedPane? SanitizeSavedPane(SavedPane? pane, int depth = 0)
    {
        if (pane is null || depth > 16) return null;
        var children = pane.Children is { Length: > 0 }
            ? pane.Children.Select(c => SanitizeSavedPane(c, depth + 1)).Where(c => c is not null).Select(c => c!).ToArray()
            : [];
        var tabs = pane.Tabs is { Length: > 0 }
            ? pane.Tabs.Where(t => t is not null).ToArray()
            : [];
        return pane with
        {
            Weight = ClampFinite(pane.Weight, 0.05, 100.0, 1.0),
            Children = children,
            Tabs = tabs,
            FloatingTabDock = pane.FloatingTabDock is { } dock && Enum.IsDefined(dock) ? dock : null,
        };
    }

    private void BackupCorruptSettingsFile()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var bak = $"{_settingsPath}.corrupt.bak";
                File.Copy(_settingsPath, bak, overwrite: true);
            }
        }
        catch
        {
            // Best-effort backup
        }
    }
}
