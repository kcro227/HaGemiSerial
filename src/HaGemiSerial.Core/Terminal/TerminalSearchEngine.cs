using System.Buffers;
using System.Text;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Terminal;

/// <summary>
/// Pure, UI-independent terminal search and VT100 export helpers so search behavior
/// (including paused frozen-sequence windows, active row filters, and ANSI escape stripping) is cleanly testable.
/// </summary>
public static class TerminalSearchEngine
{
    public static List<int> SearchRingBuffer(
        SlabRingBuffer ringBuffer,
        string needle,
        bool isHexMode,
        bool stripAnsi,
        Encoding encoding,
        bool isPaused,
        long frozenFirstSeq,
        int totalLines,
        int maxScanRows,
        Func<ReadOnlySpan<byte>, string> hexFormatter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ringBuffer);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(hexFormatter);

        var found = new List<int>();
        if (string.IsNullOrWhiteSpace(needle) || totalLines <= 0)
        {
            return found;
        }

        var stats = ringBuffer.GetStats();
        var firstSeq = isPaused ? frozenFirstSeq : stats.FirstSequenceId;
        var sequences = SearchRingBufferSequences(
            ringBuffer,
            needle,
            isHexMode,
            stripAnsi,
            encoding,
            firstSeq,
            totalLines,
            maxScanRows,
            hexFormatter,
            rowFilter: null,
            cancellationToken);

        found.Capacity = sequences.Count;
        for (var i = 0; i < sequences.Count; i++)
        {
            var rel = sequences[i] - firstSeq;
            if (rel >= 0 && rel < int.MaxValue)
            {
                found.Add((int)rel);
            }
        }

        return found;
    }

    public static List<long> SearchRingBufferSequences(
        SlabRingBuffer ringBuffer,
        string needle,
        bool isHexMode,
        bool stripAnsi,
        Encoding encoding,
        long firstSeq,
        int totalLines,
        int maxScanRows,
        Func<ReadOnlySpan<byte>, string> hexFormatter,
        Func<FrameRecord, string, bool>? rowFilter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ringBuffer);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(hexFormatter);

        var found = new List<long>();
        if (string.IsNullOrWhiteSpace(needle) || totalLines <= 0)
        {
            return found;
        }

        var scanStart = Math.Max(0, totalLines - Math.Max(1, maxScanRows));
        var localScratch = ArrayPool<byte>.Shared.Rent(8192);
        var localAnsiSegs = stripAnsi && !isHexMode ? new List<AnsiSegment>(16) : null;
        var localAnsiPlain = stripAnsi && !isHexMode ? new StringBuilder(256) : null;

        try
        {
            for (var i = scanStart; i < totalLines; i++)
            {
                if ((i & 0x3FF) == 0 && cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var seq = firstSeq + i;
                if (!ringBuffer.TryCopyFrameBySequence(seq, localScratch, out var record, out var copied))
                {
                    continue;
                }

                // Grow scratch buffer if a frame exceeds 8 KB so matches in long payloads are never truncated
                if (record.Length > copied && record.Length <= 1024 * 1024)
                {
                    ArrayPool<byte>.Shared.Return(localScratch);
                    localScratch = ArrayPool<byte>.Shared.Rent(record.Length);
                    if (!ringBuffer.TryCopyFrameBySequence(seq, localScratch, out record, out copied))
                    {
                        continue;
                    }
                }

                string text;
                if (isHexMode && record.Direction != FrameDirection.System)
                {
                    text = hexFormatter(localScratch.AsSpan(0, copied));
                }
                else
                {
                    var trimLen = copied;
                    while (trimLen > 0 && (localScratch[trimLen - 1] == '\n' || localScratch[trimLen - 1] == '\r'))
                    {
                        trimLen--;
                    }

                    text = trimLen > 0 ? encoding.GetString(localScratch, 0, trimLen) : string.Empty;
                    if (stripAnsi && AnsiParser.ContainsEscape(text))
                    {
                        localAnsiSegs!.Clear();
                        localAnsiPlain!.Clear();
                        AnsiParser.ParseLine(text, localAnsiSegs, localAnsiPlain);
                        text = localAnsiPlain.ToString();
                    }
                }

                if (rowFilter is not null && !rowFilter(record, text))
                {
                    continue;
                }

                if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(seq);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(localScratch);
        }

        return found;
    }

    public static string ExportVt100ScreenText(Vt100ScreenBuffer screen, int maxLines = 100_000)
    {
        ArgumentNullException.ThrowIfNull(screen);
        return screen.ExportPlainText(Math.Max(1, maxLines));
    }
}
