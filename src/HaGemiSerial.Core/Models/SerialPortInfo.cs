namespace HaGemiSerial.Core.Models;

public sealed record SerialPortInfo
{
    public required string PortName { get; init; }
    public string FriendlyName { get; init; } = string.Empty;
    public string? Vid { get; init; }
    public string? Pid { get; init; }
    public string? Manufacturer { get; init; }
    public string? ProductName { get; init; }
    public string? SerialNumber { get; init; }
    public string? DeviceInstanceId { get; init; }
    public bool IsMock { get; init; }
    public string Alias { get; init; } = string.Empty;

    public string DeviceIdentityKey =>
        !string.IsNullOrWhiteSpace(Vid) && !string.IsNullOrWhiteSpace(Pid) && !string.IsNullOrWhiteSpace(SerialNumber)
            ? $"{Vid}:{Pid}:{SerialNumber}"
            : PortName;

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(Alias)
            ? $"{PortName} · {Alias}"
            : (string.IsNullOrWhiteSpace(FriendlyName) ? PortName : FriendlyName);

    public string VidPidDisplay =>
        !string.IsNullOrWhiteSpace(Vid) && !string.IsNullOrWhiteSpace(Pid)
            ? $"{Vid}:{Pid}"
            : "N/A";
}

public readonly record struct SerialPinStates(
    bool Dtr,
    bool Rts,
    bool Cts,
    bool Dsr,
    bool Dcd,
    bool Ri);

public enum FrameDirection : byte
{
    Rx = 0,
    Tx = 1,
    System = 2,
}

public readonly record struct FrameMetadata(
    long SequenceId,
    long TimestampTicks,
    int SlabIndex,
    int Offset,
    int Length,
    FrameDirection Direction,
    byte Flags);
