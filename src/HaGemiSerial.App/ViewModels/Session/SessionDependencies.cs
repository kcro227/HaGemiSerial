using System.Collections.ObjectModel;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Grouped runtime dependencies for a <see cref="SessionDocumentViewModel"/>, replacing long
/// positional constructors and making transports, dialogs, and RX frame processors pluggable.
/// </summary>
public sealed record SessionDependencies(
    ISerialTransportFactory TransportFactory,
    HighlightEngine HighlightEngine,
    IDeviceHotPlugMonitor? HotPlugMonitor,
    IDialogService DialogService,
    ObservableCollection<SerialPortInfo> AvailablePorts,
    IReadOnlyList<ISessionFrameProcessor> FrameProcessors,
    Action<string> OnHistoryAdded,
    Action<SessionDocumentViewModel> OnCloseRequested,
    Func<string>? GetDataDirectory = null,
    Action? WakeRenderLoop = null);
