using HaGemiSerial.Core.Abstractions;

namespace HaGemiSerial.Core.Mock;

/// <summary>
/// Transport provider for built-in hardware-free Mock serial ports.
/// </summary>
public sealed class MockSerialTransportProvider : ISerialTransportProvider
{
    public bool CanCreate(SerialTransportCreationContext context) => context.Port?.IsMock == true;

    public ISerialTransport Create(SerialTransportCreationContext context)
    {
        var port = context.Port ?? throw new InvalidOperationException("Mock port metadata is required.");
        return new MockSerialTransport(new MockSerialOptions
        {
            PortName = port.PortName,
            Preset = context.MockPreset,
            ChunkSizeBytes = context.MockPreset == MockThroughputPreset.Extreme10MBps ? 32 * 1024 : 16 * 1024,
            EnableLoopback = true,
            UseAsciiTelemetryLines = true,
        });
    }
}
