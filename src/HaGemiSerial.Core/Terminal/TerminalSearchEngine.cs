using System.Text;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;

namespace HaGemiSerial.Core.Terminal;

/// <summary>
/// Pure, UI-independent terminal search and VT100 export helpers so search behavior
/// (including paused frozen-sequence windows and ANSI escape stripping) is cleanly testable.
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

        var scanStart = Math.Max(0, totalLines - Math.Max(1, maxScanRows));
        var localScratch = new byte[8192];
        var localAnsiSegs = stripAnsi && !isHexMode ? new List<AnsiSegment>(16) : null;
        var localAnsiPlain = stripAnsi && !isHexMode ? new StringBuilder(256) : null;

        for (var i = scanStart; i < totalLines; i++)
        {
            if ((i & 0x3FF) == 0 && cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var ok = isPaused
                ? ringBuffer.TryCopyFrameBySequence(frozenFirstSeq + i, localScratch, out _, out var copied)
                : ringBuffer.TryCopyFrame(i, localScratch, out _, out copied);
            if (!ok) continue;

            string text;
            if (isHexMode)
            {
                text = hexFormatter(localScratch.AsSpan(0, copied));
            }
            else
            {
                text = encoding.GetString(localScratch, 0, copied);
                if (stripAnsi && AnsiParser.ContainsEscape(text))
                {
                    localAnsiSegs!.Clear();
                    localAnsiPlain!.Clear();
                    AnsiParser.ParseLine(text, localAnsiSegs, localAnsiPlain);
                    text = localAnsiPlain.ToString();
                }
            }

            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(i);
            }
        }

        return found;
    }

    public static string ExportVt100ScreenText(Vt100ScreenBuffer screen, int maxLines = 100_000)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var total = screen.GetTotalLineCount();
        if (total <= 0) return string.Empty;

        var start = Math.Max(0, total - Math.Max(1, maxLines));
        var count = total - start;
        var vtRows = new List<TerminalCell[]>(Math.Min(count, 4096));
        screen.SnapshotViewport(start, count, vtRows, out _, out _, out _);

        var sb = new StringBuilder(vtRows.Count * 32);
        for (var i = 0; i < vtRows.Count; i++)
        {
            sb.AppendLine(Vt100ScreenBuffer.RowToTrimmedString(vtRows[i]));
        }

        return sb.ToString();
    }
}
