using System.Text;

namespace HaGemiSerial.Core.Terminal;

public readonly record struct TerminalCell(
    char Glyph,
    string? ForegroundHex = null,
    string? BackgroundHex = null,
    bool IsBold = false)
{
    public static readonly TerminalCell Empty = new(' ', null, null, false);
}

/// <summary>
/// Pure-managed VT100/ANSI screen emulator with 10,000-line scrollback, in-place \r overwrite,
/// backspace/tab handling, CSI cursor movement/erase, SGR color state, and split-chunk escape carry.
/// </summary>
public sealed class Vt100ScreenBuffer
{
    public const int MaxScrollbackLines = 10_000;

    private static readonly string[] AnsiStandard =
    [
        "#1E1E1E", "#F14C4C", "#89D185", "#CCA700",
        "#569CD6", "#C586C0", "#4EC9B0", "#CCCCCC",
    ];

    private static readonly string[] AnsiBright =
    [
        "#8F8F8F", "#FF6B68", "#B5CEA8", "#F5F543",
        "#75BEFF", "#D670D6", "#29B8DB", "#FFFFFF",
    ];

    private readonly Lock _sync = new();
    private readonly List<TerminalCell[]> _scrollback = [];
    private readonly StringBuilder _escapeCarry = new(64);
    private TerminalCell[][] _screen;

    private int _cols;
    private int _rows;
    private int _cursorRow;
    private int _cursorCol;
    private string? _curFg;
    private string? _curBg;
    private bool _curBold;
    private long _version;

    public Vt100ScreenBuffer(int cols = 120, int rows = 32)
    {
        _cols = Math.Clamp(cols, 20, 400);
        _rows = Math.Clamp(rows, 5, 200);
        _screen = CreateEmptyGrid(_rows, _cols);
    }

    public long Version => Volatile.Read(ref _version);
    public int Cols { get { using (_sync.EnterScope()) return _cols; } }
    public int Rows { get { using (_sync.EnterScope()) return _rows; } }

    public void Resize(int cols, int rows)
    {
        var newCols = Math.Clamp(cols, 20, 400);
        var newRows = Math.Clamp(rows, 5, 200);
        using (_sync.EnterScope())
        {
            if (newCols == _cols && newRows == _rows)
            {
                return;
            }

            var next = CreateEmptyGrid(newRows, newCols);
            var copyRows = Math.Min(_rows, newRows);
            var copyCols = Math.Min(_cols, newCols);
            for (var r = 0; r < copyRows; r++)
            {
                Array.Copy(_screen[r], next[r], copyCols);
            }

            _screen = next;
            _cols = newCols;
            _rows = newRows;
            _cursorRow = Math.Clamp(_cursorRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_cursorCol, 0, _cols - 1);
            Interlocked.Increment(ref _version);
        }
    }

    public void Clear()
    {
        using (_sync.EnterScope())
        {
            _scrollback.Clear();
            _escapeCarry.Clear();
            _screen = CreateEmptyGrid(_rows, _cols);
            _cursorRow = 0;
            _cursorCol = 0;
            _curFg = null;
            _curBg = null;
            _curBold = false;
            Interlocked.Increment(ref _version);
        }
    }

    public void Feed(ReadOnlySpan<byte> bytes, Encoding? encoding = null)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var text = (encoding ?? Encoding.UTF8).GetString(bytes);
        FeedText(text);
    }

    public void FeedText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        using (_sync.EnterScope())
        {
            string input;
            if (_escapeCarry.Length > 0)
            {
                _escapeCarry.Append(text);
                input = _escapeCarry.ToString();
                _escapeCarry.Clear();
            }
            else
            {
                input = text;
            }

            var i = 0;
            while (i < input.Length)
            {
                var ch = input[i];
                if (ch == '\x1b')
                {
                    if (i + 1 >= input.Length)
                    {
                        _escapeCarry.Append(input, i, input.Length - i);
                        break;
                    }

                    var next = input[i + 1];
                    if (next == '[')
                    {
                        var end = FindCsiEnd(input, i + 2);
                        if (end < 0)
                        {
                            // Incomplete CSI sequence split across reads
                            if (input.Length - i < 64)
                            {
                                _escapeCarry.Append(input, i, input.Length - i);
                                break;
                            }

                            i += 2;
                            continue;
                        }

                        var paramSpan = input.AsSpan(i + 2, end - (i + 2));
                        HandleCsi(paramSpan, input[end]);
                        i = end + 1;
                        continue;
                    }

                    if (next == ']')
                    {
                        var end = FindOscEnd(input, i + 2);
                        if (end < 0)
                        {
                            if (input.Length - i < 256)
                            {
                                _escapeCarry.Append(input, i, input.Length - i);
                                break;
                            }

                            i += 2;
                            continue;
                        }

                        i = end;
                        continue;
                    }

                    // 2-byte ESC sequence
                    i += 2;
                    continue;
                }

                switch (ch)
                {
                    case '\r':
                        _cursorCol = 0;
                        break;
                    case '\n':
                        LineFeed();
                        break;
                    case '\b':
                        if (_cursorCol > 0)
                        {
                            _cursorCol--;
                        }
                        break;
                    case '\t':
                        var nextTab = ((_cursorCol / 8) + 1) * 8;
                        _cursorCol = Math.Min(_cols - 1, nextTab);
                        break;
                    case '\x07': // BEL
                        break;
                    case '\x7f': // DEL
                        if (_cursorCol > 0)
                        {
                            _cursorCol--;
                            _screen[_cursorRow][_cursorCol] = TerminalCell.Empty;
                        }
                        break;
                    default:
                        if (ch >= ' ')
                        {
                            if (_cursorCol >= _cols)
                            {
                                _cursorCol = 0;
                                LineFeed();
                            }

                            _screen[_cursorRow][_cursorCol] = new TerminalCell(ch, _curFg, _curBg, _curBold);
                            _cursorCol++;
                        }
                        break;
                }

                i++;
            }

            Interlocked.Increment(ref _version);
        }
    }

    public int GetTotalLineCount()
    {
        using (_sync.EnterScope())
        {
            return _scrollback.Count + GetActiveScreenRowCount();
        }
    }

    public void SnapshotViewport(
        int firstRow,
        int maxRows,
        List<TerminalCell[]> destination,
        out int totalLines,
        out int cursorAbsoluteRow,
        out int cursorCol)
    {
        destination.Clear();
        using (_sync.EnterScope())
        {
            var activeRows = GetActiveScreenRowCount();
            totalLines = _scrollback.Count + activeRows;
            cursorAbsoluteRow = _scrollback.Count + _cursorRow;
            cursorCol = Math.Clamp(_cursorCol, 0, Math.Max(0, _cols - 1));

            if (totalLines == 0 || maxRows <= 0)
            {
                return;
            }

            var start = Math.Clamp(firstRow, 0, Math.Max(0, totalLines - 1));
            var end = Math.Min(totalLines - 1, start + maxRows - 1);
            for (var r = start; r <= end; r++)
            {
                var src = r < _scrollback.Count
                    ? _scrollback[r]
                    : _screen[r - _scrollback.Count];
                var copy = new TerminalCell[src.Length];
                Array.Copy(src, copy, src.Length);
                destination.Add(copy);
            }
        }
    }

    public string ExportPlainText(int maxLines = 10_000)
    {
        using (_sync.EnterScope())
        {
            var activeRows = GetActiveScreenRowCount();
            var total = _scrollback.Count + activeRows;
            var start = Math.Max(0, total - maxLines);
            var sb = new StringBuilder();
            for (var r = start; r < total; r++)
            {
                var row = r < _scrollback.Count ? _scrollback[r] : _screen[r - _scrollback.Count];
                sb.AppendLine(RowToTrimmedString(row));
            }

            return sb.ToString();
        }
    }

    public static string RowToTrimmedString(TerminalCell[] row)
    {
        var lastNonSpace = row.Length - 1;
        while (lastNonSpace >= 0 && row[lastNonSpace].Glyph == ' ' && row[lastNonSpace].BackgroundHex is null)
        {
            lastNonSpace--;
        }

        if (lastNonSpace < 0)
        {
            return string.Empty;
        }

        var chars = new char[lastNonSpace + 1];
        for (var i = 0; i <= lastNonSpace; i++)
        {
            chars[i] = row[i].Glyph;
        }

        return new string(chars);
    }

    private int GetActiveScreenRowCount()
    {
        var lastNonEmpty = _cursorRow;
        for (var r = _rows - 1; r > lastNonEmpty; r--)
        {
            var row = _screen[r];
            for (var c = 0; c < row.Length; c++)
            {
                if (row[c].Glyph != ' ' || row[c].BackgroundHex is not null)
                {
                    return r + 1;
                }
            }
        }

        return Math.Max(1, lastNonEmpty + 1);
    }

    private void LineFeed()
    {
        if (_cursorRow + 1 < _rows)
        {
            _cursorRow++;
            return;
        }

        // Scroll top screen row into scrollback
        _scrollback.Add(_screen[0]);
        if (_scrollback.Count > MaxScrollbackLines)
        {
            _scrollback.RemoveAt(0);
        }

        for (var r = 0; r < _rows - 1; r++)
        {
            _screen[r] = _screen[r + 1];
        }

        _screen[_rows - 1] = CreateEmptyRow(_cols);
    }

    private void HandleCsi(ReadOnlySpan<char> parameters, char cmd)
    {
        Span<int> nums = stackalloc int[12];
        var count = ParseParams(parameters, nums);
        static int Param(ReadOnlySpan<int> n, int c, int idx, int def) => idx < c && n[idx] > 0 ? n[idx] : def;

        switch (cmd)
        {
            case 'm':
                ApplySgr(nums[..Math.Max(1, count)], count == 0);
                break;
            case 'H':
            case 'f':
                _cursorRow = Math.Clamp(Param(nums, count, 0, 1) - 1, 0, _rows - 1);
                _cursorCol = Math.Clamp(Param(nums, count, 1, 1) - 1, 0, _cols - 1);
                break;
            case 'A':
                _cursorRow = Math.Max(0, _cursorRow - Param(nums, count, 0, 1));
                break;
            case 'B':
                _cursorRow = Math.Min(_rows - 1, _cursorRow + Param(nums, count, 0, 1));
                break;
            case 'C':
                _cursorCol = Math.Min(_cols - 1, _cursorCol + Param(nums, count, 0, 1));
                break;
            case 'D':
                _cursorCol = Math.Max(0, _cursorCol - Param(nums, count, 0, 1));
                break;
            case 'G':
                _cursorCol = Math.Clamp(Param(nums, count, 0, 1) - 1, 0, _cols - 1);
                break;
            case 'J':
                var jMode = count > 0 ? nums[0] : 0;
                if (jMode is 2 or 3)
                {
                    _screen = CreateEmptyGrid(_rows, _cols);
                    if (jMode == 3) _scrollback.Clear();
                    _cursorRow = 0;
                    _cursorCol = 0;
                }
                else if (jMode == 0)
                {
                    ClearRowRange(_cursorRow, _cursorCol, _cols);
                    for (var r = _cursorRow + 1; r < _rows; r++) ClearRowRange(r, 0, _cols);
                }
                else if (jMode == 1)
                {
                    for (var r = 0; r < _cursorRow; r++) ClearRowRange(r, 0, _cols);
                    ClearRowRange(_cursorRow, 0, Math.Min(_cols, _cursorCol + 1));
                }
                break;
            case 'K':
                var kMode = count > 0 ? nums[0] : 0;
                if (kMode == 0) ClearRowRange(_cursorRow, _cursorCol, _cols);
                else if (kMode == 1) ClearRowRange(_cursorRow, 0, Math.Min(_cols, _cursorCol + 1));
                else if (kMode == 2) ClearRowRange(_cursorRow, 0, _cols);
                break;
        }
    }

    private void ApplySgr(ReadOnlySpan<int> nums, bool empty)
    {
        if (empty)
        {
            _curFg = null;
            _curBg = null;
            _curBold = false;
            return;
        }

        for (var i = 0; i < nums.Length; i++)
        {
            var code = nums[i];
            if (code == 0)
            {
                _curFg = null;
                _curBg = null;
                _curBold = false;
            }
            else if (code == 1) _curBold = true;
            else if (code == 22) _curBold = false;
            else if (code == 39) _curFg = null;
            else if (code == 49) _curBg = null;
            else if (code is >= 30 and <= 37) _curFg = AnsiStandard[code - 30];
            else if (code is >= 90 and <= 97) _curFg = AnsiBright[code - 90];
            else if (code is >= 40 and <= 47) _curBg = AnsiStandard[code - 40];
            else if (code is >= 100 and <= 107) _curBg = AnsiBright[code - 100];
            else if (code is 38 or 48 && i + 2 < nums.Length && nums[i + 1] == 5)
            {
                var c = Color256(nums[i + 2]);
                if (code == 38) _curFg = c;
                else _curBg = c;
                i += 2;
            }
        }
    }

    private void ClearRowRange(int row, int startCol, int endCol)
    {
        var arr = _screen[row];
        var s = Math.Clamp(startCol, 0, arr.Length);
        var e = Math.Clamp(endCol, s, arr.Length);
        for (var c = s; c < e; c++)
        {
            arr[c] = TerminalCell.Empty;
        }
    }

    private static int ParseParams(ReadOnlySpan<char> span, Span<int> output)
    {
        if (span.IsEmpty) return 0;
        var count = 0;
        var cur = 0;
        var hasDigit = false;
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (ch is >= '0' and <= '9')
            {
                cur = cur * 10 + (ch - '0');
                hasDigit = true;
            }
            else if (ch == ';')
            {
                if (count < output.Length) output[count++] = hasDigit ? cur : 0;
                cur = 0;
                hasDigit = false;
            }
        }

        if (count < output.Length && (hasDigit || count > 0))
        {
            output[count++] = hasDigit ? cur : 0;
        }

        return count;
    }

    private static int FindCsiEnd(string input, int start)
    {
        for (var i = start; i < input.Length; i++)
        {
            var c = input[i];
            if (c is >= (char)0x40 and <= (char)0x7E)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindOscEnd(string input, int start)
    {
        for (var i = start; i < input.Length; i++)
        {
            if (input[i] == '\x07') return i + 1;
            if (input[i] == '\x1b' && i + 1 < input.Length && input[i + 1] == '\\') return i + 2;
        }

        return -1;
    }

    private static string Color256(int n)
    {
        if (n < 8) return AnsiStandard[n];
        if (n < 16) return AnsiBright[n - 8];
        if (n < 232)
        {
            var idx = n - 16;
            var r = (idx / 36) * 51;
            var g = ((idx / 6) % 6) * 51;
            var b = (idx % 6) * 51;
            return $"#{r:X2}{g:X2}{b:X2}";
        }

        var gray = Math.Clamp(8 + (n - 232) * 10, 0, 255);
        return $"#{gray:X2}{gray:X2}{gray:X2}";
    }

    private static TerminalCell[][] CreateEmptyGrid(int rows, int cols)
    {
        var grid = new TerminalCell[rows][];
        for (var r = 0; r < rows; r++)
        {
            grid[r] = CreateEmptyRow(cols);
        }

        return grid;
    }

    private static TerminalCell[] CreateEmptyRow(int cols)
    {
        var row = new TerminalCell[cols];
        Array.Fill(row, TerminalCell.Empty);
        return row;
    }
}
