using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.Core.Sessions;

/// <summary>
/// Read-only context supplied to RX frame processors running on the serial session consumer thread.
/// </summary>
public readonly record struct SessionFrameContext(
    string SessionId,
    PlotDataBuffer PlotData,
    bool IsPlotterOpen,
    Action<string, int, byte[]> EnqueueAutoReply,
    Action<string, int, Func<byte[]?>>? EnqueueDeferredAutoReply = null);

/// <summary>
/// Extensible RX frame processing hook (e.g. protocol parsing, waveform extraction, auto-reply,
/// custom telemetry decoders). Processors run on the background session consumer thread, so
/// implementations must stay fast and thread-safe.
/// </summary>
public interface ISessionFrameProcessor
{
    void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context);
}
