using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Abstractions;

public interface ISerialTransport : IAsyncDisposable
{
    string PortName { get; }
    bool IsOpen { get; }
    SerialPortSettings CurrentSettings { get; }
    SerialPinStates PinStates { get; }

    event EventHandler<SerialPinStates>? PinStatesChanged;
    event EventHandler<Exception?>? Disconnected;

    Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default);
    Task CloseAsync(CancellationToken cancellationToken = default);
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
    Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default);
    Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default);
    Task PurgeAsync(CancellationToken cancellationToken = default);
    Task ReconfigureAsync(SerialPortSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface ISerialDeviceEnumerator
{
    IReadOnlyList<SerialPortInfo> EnumeratePorts();
}

public interface IDeviceHotPlugMonitor : IDisposable
{
    event EventHandler<DeviceChangeEventArgs>? DeviceChanged;
    void Start();
    void Stop();
}

public enum DeviceChangeKind
{
    Arrived = 0,
    Removed = 1,
}

public sealed class DeviceChangeEventArgs(DeviceChangeKind kind, string? portName = null) : EventArgs
{
    public DeviceChangeKind Kind { get; } = kind;
    public string? PortName { get; } = portName;
}
