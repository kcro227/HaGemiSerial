using System.Text.Json;
using System.Text.Json.Serialization;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Configuration;

public enum AppBackdropMode
{
    Mica = 0,
    Acrylic = 1,
    Solid = 2,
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

public sealed record AppSettings
{
    public string Language { get; init; } = "zh-CN";
    public bool IsDarkTheme { get; init; } = true;
    public string ThemePreset { get; init; } = "VS Code Dark+";
    public string AccentPreset { get; init; } = "TechBlue";
    public string CustomAccentHex { get; init; } = "#0E639C";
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
    public double PanelGlassOpacity { get; init; } = 0.84;
    public string UiFontFamily { get; init; } = "Segoe UI, Microsoft YaHei UI, Inter";
    public string TerminalFontFamily { get; init; } = "Cascadia Mono, Consolas, Courier New";
    public double TerminalFontSize { get; init; } = 13.0;
    public int RingBufferCapacity { get; init; } = 200_000;
    public int RingBufferSizeMb { get; init; } = 64;
    public double LeftDrawerWidth { get; init; } = 300.0;
    public bool? SidebarWidthUser { get; init; }
    public bool IsLeftDrawerOpen { get; init; } = true;
    public double TxPaneHeight { get; init; } = 124.0;
    public bool IsTxPaneCollapsed { get; init; }
    public double WindowWidth { get; init; } = 1280.0;
    public double WindowHeight { get; init; } = 800.0;
    public bool IsWindowMaximized { get; init; }
    public bool IsFocusMode { get; init; }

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
    public FramingOptions DefaultFramingOptions { get; init; } = new();
    public bool HighlightRulesEnabled { get; init; } = true;
    public List<HighlightRuleGroup> HighlightRuleGroups { get; init; } = [];
    public List<HighlightRule> HighlightRules { get; init; } = [];
    public List<QuickCommandItem> QuickCommands { get; init; } = [];
    public List<ProtocolRuleConfig> ProtocolRules { get; init; } = [];
    public List<AutoReplyRuleConfig> AutoReplyRules { get; init; } = [];
    public List<string> SendHistory { get; init; } = [];
    public int SendHistoryLimit { get; init; } = 50;

    public static AppSettings CreateDefault() => new()
    {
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
[JsonSerializable(typeof(SerialPortSettings))]
[JsonSerializable(typeof(SerialPortInfo))]
[JsonSerializable(typeof(FramingOptions))]
[JsonSerializable(typeof(HighlightRule))]
[JsonSerializable(typeof(HighlightRuleSetExport))]
[JsonSerializable(typeof(QuickCommandItem))]
[JsonSerializable(typeof(ProtocolRuleConfig))]
[JsonSerializable(typeof(ProtocolFieldConfig))]
[JsonSerializable(typeof(AutoReplyRuleConfig))]
public sealed partial class AppJsonSerializerContext : JsonSerializerContext;

public sealed class AppConfigStore
{
    private readonly string _settingsPath;

    public AppConfigStore(string? directoryPath = null)
    {
        var dataDirectory = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var dir = directoryPath ?? (string.IsNullOrWhiteSpace(dataDirectory) ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HaGemiSerial") : dataDirectory);
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public string SettingsFilePath => _settingsPath;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return AppSettings.CreateDefault();
            }

            var json = File.ReadAllText(_settingsPath);
            var loaded = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings);
            if (loaded is null)
            {
                return AppSettings.CreateDefault();
            }

            // Ensure default lists if upgrading from minimal config
            var hasSidebarWidthUser = false;
            var hasLeftDrawerWidth = false;
            using (var document = JsonDocument.Parse(json))
            {
                hasSidebarWidthUser = document.RootElement.TryGetProperty("sidebarWidthUser", out _);
                hasLeftDrawerWidth = document.RootElement.TryGetProperty("leftDrawerWidth", out _);
            }

            // Earlier C# builds persisted a width without recording whether it came from a drag.
            // Their untouched defaults were 285 px or 300 px; missing leftDrawerWidth means adaptive.
            if (!hasSidebarWidthUser)
            {
                var isCustomWidth = hasLeftDrawerWidth
                    && Math.Abs(loaded.LeftDrawerWidth - 285.0) > 0.01
                    && Math.Abs(loaded.LeftDrawerWidth - 300.0) > 0.01;
                loaded = loaded with { SidebarWidthUser = isCustomWidth };
            }

            if (loaded.HighlightRules.Count == 0 && loaded.QuickCommands.Count == 0)
            {
                var def = AppSettings.CreateDefault();
                return loaded with
                {
                    HighlightRules = def.HighlightRules,
                    QuickCommands = def.QuickCommands,
                    ProtocolRules = def.ProtocolRules,
                    AutoReplyRules = def.AutoReplyRules,
                };
            }

            return loaded;
        }
        catch
        {
            return AppSettings.CreateDefault();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var tmp = $"{_settingsPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(settings, AppJsonSerializerContext.Default.AppSettings);
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, _settingsPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore cleanup fault */ }
            throw;
        }
    }

    public static string ExportSettingsJson(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(settings, AppJsonSerializerContext.Default.AppSettings);
    }

    public static AppSettings ImportSettingsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("配置内容为空。");
        }

        var loaded = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings)
                     ?? throw new InvalidDataException("无法解析配置 JSON。");
        return loaded;
    }

    public static string ExportHighlightRules(IEnumerable<HighlightRule> rules) =>
        JsonSerializer.Serialize(
            new HighlightRuleSetExport { Rules = [.. rules] },
            AppJsonSerializerContext.Default.HighlightRuleSetExport);

    public static List<HighlightRule> ImportHighlightRules(string json)
    {
        var parsed = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.HighlightRuleSetExport);
        return parsed?.Rules ?? [];
    }
}
