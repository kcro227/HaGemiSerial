namespace HaGemiSerial.Core.Models;

public enum SerialParity
{
    None = 0,
    Odd = 1,
    Even = 2,
    Mark = 3,
    Space = 4,
}

public enum SerialStopBits
{
    One = 0,
    OnePointFive = 1,
    Two = 2,
}

public enum SerialFlowControl
{
    None = 0,
    RtsCts = 1,
    XOnXOff = 2,
}

public sealed record SerialPortSettings
{
    public string PortName { get; init; } = string.Empty;
    public int BaudRate { get; init; } = 115200;
    public int DataBits { get; init; } = 8;
    public SerialParity Parity { get; init; } = SerialParity.None;
    public SerialStopBits StopBits { get; init; } = SerialStopBits.One;
    public SerialFlowControl FlowControl { get; init; } = SerialFlowControl.None;
    public bool DtrEnable { get; init; } = true;
    public bool RtsEnable { get; init; } = true;
    public int DriverReadBufferBytes { get; init; } = 512 * 1024;
    public int DriverWriteBufferBytes { get; init; } = 256 * 1024;
    public bool AutoOpenOnStartup { get; init; }
    public bool AutoReconnect { get; init; } = true;

    public string ToShortSummary(string? baudText = null)
    {
        var parityChar = Parity switch
        {
            SerialParity.None => 'N',
            SerialParity.Odd => 'O',
            SerialParity.Even => 'E',
            SerialParity.Mark => 'M',
            SerialParity.Space => 'S',
            _ => 'N',
        };

        var stopText = StopBits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };

        return $"{baudText ?? BaudRate.ToString(System.Globalization.CultureInfo.InvariantCulture)} · {DataBits}{parityChar}{stopText}";
    }
}
