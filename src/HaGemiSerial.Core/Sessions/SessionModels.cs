namespace HaGemiSerial.Core.Sessions;

public enum SessionConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Reconnecting = 3,
    Faulted = 4,
}

public readonly record struct SessionThroughputSnapshot(
    long TotalRxBytes,
    long TotalTxBytes,
    long TotalRxFrames,
    long TotalTxFrames,
    long DroppedBatches,
    long DroppedFrames,
    double RxBytesPerSecond,
    double TxBytesPerSecond,
    TimeSpan ConnectedDuration,
    SessionConnectionState State,
    bool IsLoggingToDisk,
    long LoggedBytes,
    long LoggedDisplayLines = 0,
    TimeSpan LoggingDuration = default);

public readonly record struct FrameSlice(int Offset, int Length, long TimestampTicks);
