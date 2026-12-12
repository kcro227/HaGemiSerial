namespace HaGemiSerial.Core.Configuration;

/// <summary>
/// Single source of truth for bidirectional mapping between persisted <see cref="AppSettings"/>
/// keys and user-facing display option labels. Prevents load/import/save drift.
/// </summary>
public static class DisplaySettingCodec
{
    public static string[] EncodingLabels { get; } = ["UTF-8", "GBK / GB18030", "Latin-1"];
    public static string[] TimestampFormatLabels { get; } = ["10:04:05.123", "10:04:05", "2026-02-14 10:04:05.123", "自定义模板…", "不显示"];
    public static string[] RefreshCapLabels { get; } = ["无上限", "跟随刷新率", "120 / 秒", "60 / 秒", "30 / 秒"];

    public static string EncodingKeyToLabel(string? key) => key switch
    {
        "gbk" or "GBK / GB18030" => "GBK / GB18030",
        "latin1" or "Latin-1" => "Latin-1",
        _ => "UTF-8",
    };

    public static string EncodingLabelToKey(string? label) => label switch
    {
        "GBK / GB18030" or "gbk" => "gbk",
        "Latin-1" or "latin1" => "latin1",
        _ => "utf8",
    };

    public static string TimestampKeyToLabel(string? key) => key switch
    {
        "hms" or "10:04:05" => "10:04:05",
        "full" or "2026-02-14 10:04:05.123" => "2026-02-14 10:04:05.123",
        "custom" or "自定义模板…" => "自定义模板…",
        "none" or "不显示" => "不显示",
        _ => "10:04:05.123",
    };

    public static string TimestampLabelToKey(string? label) => label switch
    {
        "10:04:05" or "hms" => "hms",
        "2026-02-14 10:04:05.123" or "full" => "full",
        "自定义模板…" or "custom" => "custom",
        "不显示" or "none" => "none",
        _ => "hmsms",
    };

    public static string RefreshCapValueToLabel(int fpsCap) => fpsCap switch
    {
        0 => "无上限",
        -1 => "跟随刷新率",
        120 => "120 / 秒",
        60 => "60 / 秒",
        30 => "30 / 秒",
        _ => "无上限",
    };

    public static int RefreshCapLabelToValue(string? label) => label switch
    {
        "无上限" => 0,
        "跟随刷新率" => -1,
        "120 / 秒" => 120,
        "60 / 秒" => 60,
        "30 / 秒" => 30,
        _ => 0,
    };

    public static bool IsUnlimitedRefreshCap(string? label) => label == "无上限";

    public static double? GetRefreshMinIntervalMs(string? label) => label switch
    {
        "无上限" => null,
        "跟随刷新率" => null,
        "120 / 秒" => 1000.0 / 120.0,
        "60 / 秒" => 1000.0 / 60.0,
        "30 / 秒" => 1000.0 / 30.0,
        _ => null,
    };
}
