namespace HaGemiSerial.Protocols;

/// <summary>
/// Phase 0 contract anchor for checksums, structured protocol parsers, auto-responders, and file transfers.
/// Full implementations are scheduled for Phase 4.
/// </summary>
public interface IChecksumAlgorithm
{
    string Name { get; }
    int OutputLength { get; }
    void Compute(ReadOnlySpan<byte> input, Span<byte> destination);
}
