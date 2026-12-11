namespace HaGemiSerial.Core.Framing;

public enum FramingMode
{
    None = 0,
    NewLine = 1,
    Timeout = 2,
    FixedLength = 3,
    Delimiter = 4,
}

public enum FramingReason : byte
{
    None = 0,
    NewLine = 1,
    IdleTimeout = 2,
    FixedChunk = 3,
    CustomDelimiter = 4,
}

public sealed record FramingOptions
{
    public FramingMode Mode { get; init; } = FramingMode.NewLine;
    public int TimeoutMs { get; init; } = 20;
    public int FixedLengthBytes { get; init; } = 64;
    public byte[] HeaderBytes { get; init; } = [0xAA, 0x55];
    public byte[] FooterBytes { get; init; } = [0x0D, 0x0A];
    public int MaxFrameLength { get; init; } = 64 * 1024;

    // Reference framing-meta format: "<idle> · <mode>" (ui/core/layout.js updateMetaHints).
    // Idle-off renders "关"/"off"; the newline preset renders the mode "换行"/"Newline".
    public string ToShortSummary(bool isChinese = true) => Mode switch
    {
        FramingMode.None => isChinese ? "关 · 原始流" : "off · Raw",
        FramingMode.NewLine => isChinese ? "关 · 换行" : "off · Newline",
        FramingMode.Timeout => isChinese ? $"{TimeoutMs}ms · 换行+空闲" : $"{TimeoutMs}ms · Newline + idle",
        FramingMode.FixedLength => isChinese ? $"关 · 定长 {FixedLengthBytes}B" : $"off · Fixed {FixedLengthBytes}B",
        FramingMode.Delimiter => isChinese ? "关 · 自定义" : "off · Custom",
        _ => isChinese ? "关" : "off",
    };
}
