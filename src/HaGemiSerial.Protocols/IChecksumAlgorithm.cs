namespace HaGemiSerial.Protocols;

/// <summary>
/// Pluggable frame checksum algorithm contract.
/// Register custom implementations with <see cref="Checksums.ChecksumCalculator.Register"/>
/// to make them automatically available to TX payload encoding, protocol verification, and UI pickers.
/// </summary>
public interface IChecksumAlgorithm
{
    string Name { get; }
    int OutputLength { get; }
    void Compute(ReadOnlySpan<byte> input, Span<byte> destination);
}
