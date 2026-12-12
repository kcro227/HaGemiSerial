using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Abstractions;

/// <summary>
/// Parameters passed when creating a transport instance for a session.
/// </summary>
public sealed record SerialTransportCreationContext(
    SerialPortInfo? Port,
    MockThroughputPreset MockPreset = MockThroughputPreset.High2MBps);

/// <summary>
/// Pluggable transport provider (e.g. Win32 serial, Mock loopback, TCP/UDP bridge, BLE UART).
/// Register new providers in <see cref="SerialTransportRegistry"/> to extend supported transports
/// without modifying ViewModels or session orchestration code.
/// </summary>
public interface ISerialTransportProvider
{
    bool CanCreate(SerialTransportCreationContext context);
    ISerialTransport Create(SerialTransportCreationContext context);
}

/// <summary>
/// Resolves and constructs an <see cref="ISerialTransport"/> for the requested endpoint.
/// </summary>
public interface ISerialTransportFactory
{
    ISerialTransport CreateTransport(SerialTransportCreationContext context);
}

/// <summary>
/// Ordered registry of <see cref="ISerialTransportProvider"/> instances.
/// </summary>
public sealed class SerialTransportRegistry : ISerialTransportFactory
{
    private readonly List<ISerialTransportProvider> _providers = [];

    public SerialTransportRegistry(IEnumerable<ISerialTransportProvider>? providers = null)
    {
        if (providers is not null)
        {
            _providers.AddRange(providers);
        }
    }

    public SerialTransportRegistry Register(ISerialTransportProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providers.Add(provider);
        return this;
    }

    public ISerialTransport CreateTransport(SerialTransportCreationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        for (var i = 0; i < _providers.Count; i++)
        {
            var provider = _providers[i];
            if (provider.CanCreate(context))
            {
                return provider.Create(context);
            }
        }

        throw new InvalidOperationException(
            $"No registered transport provider can handle port '{context.Port?.PortName ?? "(none)"}'.");
    }
}
