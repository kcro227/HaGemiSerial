using HaGemiSerial.Core.Abstractions;

namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// Transport provider for native Windows Overlapped COM / USB-CDC serial ports.
/// </summary>
public sealed class Win32SerialTransportProvider : ISerialTransportProvider
{
    public bool CanCreate(SerialTransportCreationContext context) => context.Port?.IsMock != true;

    public ISerialTransport Create(SerialTransportCreationContext context) => new Win32SerialTransport();
}
