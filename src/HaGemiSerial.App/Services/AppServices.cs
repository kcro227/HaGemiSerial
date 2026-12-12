using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Parsing;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App.Services;

/// <summary>
/// Deterministic device enumerator used by visual verification and automated unit tests
/// so real Win32 COM enumeration and hot-plug monitoring are never touched.
/// </summary>
public sealed class StaticDeviceEnumerator(IReadOnlyList<SerialPortInfo> ports) : ISerialDeviceEnumerator
{
    private readonly SerialPortInfo[] _ports = ports.ToArray();

    public IReadOnlyList<SerialPortInfo> EnumeratePorts() => _ports;
}

/// <summary>
/// Lightweight, AOT-friendly Composition Root assembling all application services,
/// pluggable transport providers, and RX frame processors.
/// </summary>
public sealed class AppServices
{
    public required AppConfigStore ConfigStore { get; init; }
    public required ISerialDeviceEnumerator DeviceEnumerator { get; init; }
    public IDeviceHotPlugMonitor? HotPlugMonitor { get; init; }
    public required SerialTransportRegistry TransportRegistry { get; init; }
    public required HighlightEngine HighlightEngine { get; init; }
    public required ProtocolParserEngine ProtocolParser { get; init; }
    public required AutoResponderService AutoResponder { get; init; }
    public required IDialogService DialogService { get; init; }
    public required IToastService ToastService { get; init; }
    public required List<ISessionFrameProcessor> CustomFrameProcessors { get; init; }

    public ISerialTransportFactory TransportFactory => TransportRegistry;

    /// <summary>
    /// Creates the default application service graph. Supplying <paramref name="validationPorts"/>
    /// switches to a deterministic, hardware-free enumerator with no Win32 hot-plug watcher.
    /// </summary>
    public static AppServices CreateDefault(IReadOnlyList<SerialPortInfo>? validationPorts = null)
    {
        var transportRegistry = new SerialTransportRegistry()
            .Register(new MockSerialTransportProvider())
            .Register(new Win32SerialTransportProvider());

        return new AppServices
        {
            ConfigStore = new AppConfigStore(),
            DeviceEnumerator = validationPorts is not null
                ? new StaticDeviceEnumerator(validationPorts)
                : new Win32DeviceEnumerator(),
            HotPlugMonitor = validationPorts is null ? new Win32HotPlugMonitor() : null,
            TransportRegistry = transportRegistry,
            HighlightEngine = new HighlightEngine(),
            ProtocolParser = new ProtocolParserEngine(),
            AutoResponder = new AutoResponderService(),
            DialogService = new AvaloniaDialogService(),
            ToastService = new ToastService(),
            CustomFrameProcessors = [],
        };
    }
}
