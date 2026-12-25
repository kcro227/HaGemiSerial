using System.Globalization;
using System.Text;

namespace HaGemiSerial.Core.Formatting;

public readonly record struct AnsiSegment(string Text, string? ForegroundHex, string? BackgroundHex, bool IsBold);

/// <summary>
/// Faithful C# port of FeiyuSerial's ui/lib/ansi.js SGR escape sequence parser.
/// Supports 16 standard/bright colors, xterm 256-color palette (38;5;n / 48;5;n),
/// 24-bit TrueColor (38;2;r;g;b / 48;2;r;g;b), bold, reset, and strips non-SGR CSI/OSC sequences.
/// </summary>
public static class AnsiParser
{
    private static readonly Dictionary<int, string> AnsiFg = new()
    {
        [30] = "#3F3F3F", [31] = "#F14C4C", [32] = "#89D185", [33] = "#CCA700",
        [34] = "#4DAAFC", [35] = "#C586C0", [36] = "#4EC9B0", [37] = "#CCCCCC",
        [90] = "#6A6A6A", [91] = "#FF7B72", [92] = "#B5E8A8", [93] = "#E8D44D",
        [94] = "#75BEFF", [95] = "#D7A0E8", [96] = "#7EE0D8", [97] = "#FFFFFF",
    };

    private static readonly Dictionary<int, string> AnsiBg = new()
    {
        [40] = "#3F3F3F", [41] = "#7A1F1F", [42] = "#1F5C2A", [43] = "#6B5300",
        [44] = "#123A63", [45] = "#5B2A63", [46] = "#14524D", [47] = "#CCCCCC",
        [100] = "#6A6A6A", [101] = "#AA3333", [102] = "#2D7A3A", [103] = "#8A6D00",
        [104] = "#1B5288", [105] = "#7A3A85", [106] = "#1D6A63", [107] = "#FFFFFF",
    };

    private static readonly string[] Basic16 =
    [
        "#000000", "#800000", "#008000", "#808000", "#000080", "#800080", "#008080", "#C0C0C0",
        "#808080", "#FF0000", "#00FF00", "#FFFF00", "#0000FF", "#FF00FF", "#00FFFF", "#FFFFFF",
    ];

    private static readonly int[] CubeSteps = [0, 95, 135, 175, 215, 255];
    private static readonly string[] Xterm256Table = BuildXterm256Table();

    [ThreadStatic]
    private static StringBuilder? t_segScratch;

    private static string[] BuildXterm256Table()
    {
        var table = new string[256];
        for (var i = 0; i < 16; i++)
        {
            table[i] = Basic16[i];
        }

        for (var n = 16; n < 232; n++)
        {
            var v = n - 16;
            var r = CubeSteps[v / 36];
            var g = CubeSteps[(v % 36) / 6];
            var b = CubeSteps[v % 6];
            table[n] = $"#{r:X2}{g:X2}{b:X2}";
        }

        for (var n = 232; n < 256; n++)
        {
            var gray = Math.Clamp(8 + (n - 232) * 10, 0, 255);
            table[n] = $"#{gray:X2}{gray:X2}{gray:X2}";
        }

        return table;
    }

    public static bool ContainsEscape(string text) => text.Contains('\x1B');

    public static void ParseLine(string input, List<AnsiSegment> segments, StringBuilder plainOut)
    {
        segments.Clear();
        plainOut.Clear();

        if (string.IsNullOrEmpty(input))
        {
            return;
        }

        string? fg = null;
        string? bg = null;
        var bold = false;
        var segBuf = t_segScratch ??= new StringBuilder(256);
        segBuf.Clear();

        void Flush()
        {
            if (segBuf.Length > 0)
            {
                var s = segBuf.ToString();
                segments.Add(new AnsiSegment(s, fg, bg, bold));
                plainOut.Append(s);
                segBuf.Clear();
            }
        }

        var i = 0;
        while (i < input.Length)
        {
            var ch = input[i];
            if (ch != '\x1B')
            {
                if (ch != '\r')
                {
                    segBuf.Append(ch < 0x20 && ch != '\t' ? '·' : ch);
                }

                i++;
                continue;
            }

            // CSI sequence: ESC [ <parameter bytes 0x30..0x3F>* <intermediate bytes 0x20..0x2F>* <final byte 0x40..0x7E>
            if (i + 1 < input.Length && input[i + 1] == '[')
            {
                var j = i + 2;
                while (j < input.Length && input[j] is >= (char)0x30 and <= (char)0x3F)
                {
                    j++;
                }

                var paramEnd = j;
                while (j < input.Length && input[j] is >= (char)0x20 and <= (char)0x2F)
                {
                    j++;
                }

                if (j < input.Length && input[j] is >= '@' and <= '~')
                {
                    Flush();
                    if (input[j] == 'm' && paramEnd == j)
                    {
                        ApplySgr(input.AsSpan(i + 2, paramEnd - (i + 2)), ref fg, ref bg, ref bold);
                    }

                    i = j + 1;
                    continue;
                }
            }
            // OSC sequence: ESC ] ... (BEL or ESC \)
            else if (i + 1 < input.Length && input[i + 1] == ']')
            {
                var j = i + 2;
                while (j < input.Length)
                {
                    if (input[j] == '\x07')
                    {
                        j++;
                        break;
                    }

                    if (input[j] == '\x1B' && j + 1 < input.Length && input[j + 1] == '\\')
                    {
                        j += 2;
                        break;
                    }

                    j++;
                }

                Flush();
                i = j;
                continue;
            }

            // Lone ESC byte: skip cleanly
            i++;
        }

        Flush();
    }

    public static string Color256ToHex(int n)
    {
        if ((uint)n < 256u)
        {
            return Xterm256Table[n];
        }

        return n < 0 ? "#CCCCCC" : Xterm256Table[255];
    }

    private static void ApplySgr(ReadOnlySpan<char> paramSpan, ref string? fg, ref string? bg, ref bool bold)
    {
        if (paramSpan.IsEmpty)
        {
            fg = null;
            bg = null;
            bold = false;
            return;
        }

        if (paramSpan[0] is '?' or '>' or '<' or '=')
        {
            return;
        }

        Span<int> codes = stackalloc int[16];
        var count = 0;
        var start = 0;
        for (var p = 0; p <= paramSpan.Length && count < codes.Length; p++)
        {
            if (p == paramSpan.Length || paramSpan[p] is ';' or ':')
            {
                var slice = paramSpan.Slice(start, p - start);
                codes[count++] = slice.IsEmpty
                    ? 0
                    : (int.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : -1);
                start = p + 1;
            }
        }

        for (var k = 0; k < count; k++)
        {
            var c = codes[k];
            if (c < 0)
            {
                continue;
            }

            switch (c)
            {
                case 0:
                    fg = null;
                    bg = null;
                    bold = false;
                    break;
                case 1:
                    bold = true;
                    break;
                case 22:
                    bold = false;
                    break;
                case 39:
                    fg = null;
                    break;
                case 49:
                    bg = null;
                    break;
                case 38 or 48:
                    var isFg = c == 38;
                    if (k + 2 < count && codes[k + 1] == 5)
                    {
                        var hex = Color256ToHex(codes[k + 2]);
                        if (isFg) { fg = hex; } else { bg = hex; }
                        k += 2;
                    }
                    else if (k + 4 < count && codes[k + 1] == 2)
                    {
                        var r = Math.Clamp(codes[k + 2], 0, 255);
                        var g = Math.Clamp(codes[k + 3], 0, 255);
                        var b = Math.Clamp(codes[k + 4], 0, 255);
                        var hex = $"#{r:X2}{g:X2}{b:X2}";
                        if (isFg) { fg = hex; } else { bg = hex; }
                        k += 4;
                    }

                    break;
                default:
                    if (AnsiFg.TryGetValue(c, out var fgHex))
                    {
                        fg = fgHex;
                    }
                    else if (AnsiBg.TryGetValue(c, out var bgHex))
                    {
                        bg = bgHex;
                    }

                    break;
            }
        }
    }
}
