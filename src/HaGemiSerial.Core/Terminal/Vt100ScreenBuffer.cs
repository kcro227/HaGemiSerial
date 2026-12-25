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
    private readonly TerminalCell[]?[] _scrollbackRing = new TerminalCell[MaxScrollbackLines][];
    private int _scrollbackHead;
    private int _scrollbackCount;
    private long _scrollbackBaseIndex;
    private readonly StringBuilder _escapeCarry = new(64);
    private TerminalCell[][] _screen;
    private Encoding _decoderEncoding = Encoding.UTF8;
    private Decoder _decoder = Encoding.UTF8.GetDecoder();

    private int _cols;
    private int _rows;
    private int _cursorRow;
    private int _cursorCol;
    private string? _curFg;
    private string? _curBg;
    private bool _curBold;
    private readonly record struct Cursor(int Row, int Col, string? Fg, string? Bg, bool Bold);
    private sealed record SavedScreen(TerminalCell[][] Cells, Cursor Current, Cursor Saved, int Top, int Bottom);
    private SavedScreen? _primary;
    private int _scrollTop;
    private int _scrollBottom;
    private Cursor _savedCursor;
    private bool _cursorVisible = true;
    private bool _applicationCursorKeys;
    private bool _bracketedPaste;
    private long _version;
    private long _screenGeneration;

    public Vt100ScreenBuffer(int cols = 120, int rows = 32)
    {
        _cols = Math.Clamp(cols, 20, 400);
        _rows = Math.Clamp(rows, 5, 200);
        _scrollBottom = _rows - 1;
        _screen = CreateEmptyGrid(_rows, _cols);
    }

    public long Version => Volatile.Read(ref _version);
    // A full erase or buffer swap also invalidates selections and scroll positions.
    public long ScreenGeneration => Volatile.Read(ref _screenGeneration);
    public int Cols { get { using (_sync.EnterScope()) return _cols; } }
    public int Rows { get { using (_sync.EnterScope()) return _rows; } }
    public bool ApplicationCursorKeys { get { using (_sync.EnterScope()) return _applicationCursorKeys; } }
    public bool BracketedPaste { get { using (_sync.EnterScope()) return _bracketedPaste; } }
    private int VisibleHistoryCount => _primary is null ? _scrollbackCount : 0;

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

            ResizeLocked(newCols, newRows);
            Interlocked.Increment(ref _version);
        }
    }

    private void ResizeLocked(int cols, int rows)
    {
        var next = CreateEmptyGrid(rows, cols);
        // Keep the prompt visible. Only rows above it can enter normal scrollback.
        var shift = Math.Max(0, _cursorRow + 1 - rows);
        if (_primary is null)
        {
            for (var r = 0; r < shift; r++) PushHistory(_screen[r]);
        }
        var copyRows = Math.Min(rows, _rows - shift);
        for (var r = 0; r < copyRows; r++)
        {
            Array.Copy(_screen[r + shift], next[r], Math.Min(cols, _cols));
        }
        _screen = next;
        _rows = rows;
        _scrollTop = 0;
        _scrollBottom = rows - 1;
        _cursorRow -= shift;
        _savedCursor = _savedCursor with { Row = Math.Clamp(_savedCursor.Row - shift, 0, rows - 1) };
        if (_cols != cols) _cursorCol = Math.Min(_cursorCol, cols - 1);
        _cols = cols;
    }

    private Cursor CurrentCursor() => new(_cursorRow, _cursorCol, _curFg, _curBg, _curBold);

    private void RestoreCursor(Cursor cursor)
    {
        _cursorRow = Math.Min(cursor.Row, _rows - 1);
        _cursorCol = Math.Min(cursor.Col, _cols);
        _curFg = cursor.Fg;
        _curBg = cursor.Bg;
        _curBold = cursor.Bold;
    }

    private void SetAlternateScreen(bool enabled)
    {
        if (enabled == (_primary is not null)) return;
        Interlocked.Increment(ref _screenGeneration);
        if (enabled)
        {
            _primary = new SavedScreen(_screen, CurrentCursor(), _savedCursor, _scrollTop, _scrollBottom);
            _screen = CreateEmptyGrid(_rows, _cols);
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _savedCursor = default;
            RestoreCursor(default);
            return;
        }

        var (cols, rows) = (_cols, _rows);
        _screen = _primary!.Cells;
        _rows = _screen.Length;
        _cols = _screen[0].Length;
        _savedCursor = _primary.Saved;
        _scrollTop = _primary.Top;
        _scrollBottom = _primary.Bottom;
        RestoreCursor(_primary.Current);
        _primary = null;
        if (_cols != cols || _rows != rows) ResizeLocked(cols, rows);
    }

    public void Clear()
    {
        using (_sync.EnterScope())
        {
            Array.Clear(_scrollbackRing);
            _scrollbackHead = 0;
            _scrollbackCount = 0;
            _scrollbackBaseIndex = 0;
            _primary = null;
            _screen = CreateEmptyGrid(_rows, _cols);
            Interlocked.Increment(ref _screenGeneration);
            _cursorRow = 0;
            _cursorCol = 0;
            ResetDeviceStateLocked();
        }
    }

    internal void ResetInputStream()
    {
        using (_sync.EnterScope())
        {
            _decoder.Reset();
            _escapeCarry.Clear();
        }
    }

    internal void ResetDeviceState()
    {
        using (_sync.EnterScope())
        {
            SetAlternateScreen(false);
            ResetDeviceStateLocked();
        }
    }

    private void ResetDeviceStateLocked()
    {
        _decoder.Reset();
        _escapeCarry.Clear();
        _savedCursor = default;
        _cursorVisible = true;
        _applicationCursorKeys = false;
        _bracketedPaste = false;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _curFg = null;
        _curBg = null;
        _curBold = false;
        Interlocked.Increment(ref _version);
    }

    public void Feed(ReadOnlySpan<byte> bytes, Encoding? encoding = null)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var enc = encoding ?? Encoding.UTF8;
        var maxChars = enc.GetMaxCharCount(bytes.Length);
        var charBuf = System.Buffers.ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            using (_sync.EnterScope())
            {
                if (!ReferenceEquals(enc, _decoderEncoding))
                {
                    _decoderEncoding = enc;
                    _decoder = enc.GetDecoder();
                }

                var charCount = _decoder.GetChars(bytes, charBuf, flush: false);
                if (charCount > 0)
                {
                    FeedTextLocked(charBuf.AsSpan(0, charCount));
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(charBuf);
        }
    }

    // Local keys are not a second RX stream. Never complete a partial device CSI or
    // UTF-8 character with them, and don't execute navigation keys on the local grid.
    public void EchoInput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\u001b[200~"u8) && bytes.EndsWith("\u001b[201~"u8))
            bytes = bytes[6..^6];
        else if (bytes.StartsWith("\u001b"u8))
            return;

        var text = Encoding.UTF8.GetString(bytes);
        using (_sync.EnterScope())
        {
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                switch (ch)
                {
                    case '\r':
                    case '\n':
                        if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        _cursorCol = 0;
                        LineFeed();
                        break;
                    case '\b':
                    case '\u007f':
                        if (_cursorCol > 0) _screen[_cursorRow][--_cursorCol] = TerminalCell.Empty;
                        break;
                    case '\t':
                        _cursorCol = Math.Min(_cols - 1, (_cursorCol / 8 + 1) * 8);
                        break;
                    case < ' ':
                        WriteGlyph('^');
                        WriteGlyph((char)('@' + ch));
                        break;
                    default:
                        WriteGlyph(ch);
                        break;
                }
            }
            Interlocked.Increment(ref _version);
        }
    }

    public void FeedText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        using (_sync.EnterScope())
        {
            FeedTextLocked(text.AsSpan());
        }
    }

    private void FeedTextLocked(ReadOnlySpan<char> text)
    {
            string? carryCombined = null;
            ReadOnlySpan<char> input;
            if (_escapeCarry.Length > 0)
            {
                _escapeCarry.Append(text);
                carryCombined = _escapeCarry.ToString();
                _escapeCarry.Clear();
                input = carryCombined.AsSpan();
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
                        _escapeCarry.Append(input.Slice(i));
                        break;
                    }

                    var next = input[i + 1];
                    if (next == '[')
                    {
                        var end = FindCsiEnd(input, i + 2);
                        if (end == -1)
                        {
                            // Incomplete CSI sequence split across reads
                            if (input.Length - i < 64)
                            {
                                _escapeCarry.Append(input.Slice(i));
                                break;
                            }

                            i += 2;
                            continue;
                        }

                        if (end == -2)
                        {
                            // Malformed CSI sequence (encountered control/invalid byte before final char)
                            i += 2;
                            continue;
                        }

                        var paramSpan = input.Slice(i + 2, end - (i + 2));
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
                                _escapeCarry.Append(input.Slice(i));
                                break;
                            }

                            i += 2;
                            continue;
                        }

                        i = end;
                        continue;
                    }

                    switch (next)
                    {
                        case '7': _savedCursor = CurrentCursor(); break;
                        case '8': RestoreCursor(_savedCursor); break;
                        case 'D': LineFeed(); break;
                        case 'E': _cursorCol = 0; LineFeed(); break;
                        case 'M': ReverseIndex(); break;
                    }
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
                            WriteGlyph(ch);
                        }
                        break;
                }

                i++;
            }

            Interlocked.Increment(ref _version);
    }

    private void WriteGlyph(char ch)
    {
        if (_cursorCol >= _cols)
        {
            _cursorCol = 0;
            LineFeed();
        }
        _screen[_cursorRow][_cursorCol++] = new TerminalCell(ch, _curFg, _curBg, _curBold);
    }

    public int GetTotalLineCount()
    {
        using (_sync.EnterScope())
        {
            return VisibleHistoryCount + GetActiveScreenRowCount();
        }
    }

    public (long BaseIndex, int TotalLines) GetHistoryRange()
    {
        using (_sync.EnterScope())
        {
            var baseIndex = _primary is null ? _scrollbackBaseIndex : 0;
            return (baseIndex, VisibleHistoryCount + GetActiveScreenRowCount());
        }
    }

    private TerminalCell[] GetScrollbackRow(int logicalIndex) =>
        _scrollbackRing[(_scrollbackHead + logicalIndex) % MaxScrollbackLines]!;

    public void SnapshotViewport(
        int firstRow,
        int maxRows,
        List<TerminalCell[]> destination,
        out int totalLines,
        out int cursorAbsoluteRow,
        out int cursorCol,
        bool reuseRows = false)
    {
        if (!reuseRows) destination.Clear();
        using (_sync.EnterScope())
        {
            var activeRows = GetActiveScreenRowCount();
            var history = VisibleHistoryCount;
            totalLines = history + activeRows;
            cursorAbsoluteRow = _cursorVisible ? history + _cursorRow : -1;
            cursorCol = Math.Clamp(_cursorCol, 0, Math.Max(0, _cols - 1));

            if (totalLines == 0 || maxRows <= 0)
            {
                destination.Clear();
                return;
            }

            var start = Math.Clamp(firstRow, 0, Math.Max(0, totalLines - 1));
            var count = Math.Min(totalLines - start, maxRows);
            if (destination.Count > count) destination.RemoveRange(count, destination.Count - count);
            for (var i = 0; i < count; i++)
            {
                var r = start + i;
                var src = r < history
                    ? GetScrollbackRow(r)
                    : _screen[r - history];
                if (i == destination.Count) destination.Add(new TerminalCell[src.Length]);
                else if (destination[i].Length != src.Length) destination[i] = new TerminalCell[src.Length];
                Array.Copy(src, destination[i], src.Length);
            }
        }
    }

    public string GetSelectedText(int startRow, int startCol, int endRow, int endCol)
    {
        // Read a single consistent selection without allocating a snapshot per row.
        var result = new StringBuilder();
        using (_sync.EnterScope())
        {
            var history = VisibleHistoryCount;
            var last = Math.Min(endRow, history + GetActiveScreenRowCount() - 1);
            for (var r = Math.Max(0, startRow); r <= last; r++)
            {
                var row = r < history ? GetScrollbackRow(r) : _screen[r - history];
                var start = r == startRow ? Math.Max(0, startCol) : 0;
                var end = r == endRow ? Math.Min(row.Length, endCol) : row.Length;
                while (end > start && row[end - 1].Glyph == ' ') end--;
                for (var i = start; i < end; i++) result.Append(row[i].Glyph);
                if (r < last) result.AppendLine();
            }
        }
        return result.ToString();
    }

    public string ExportPlainText(int maxLines = 10_000)
    {
        using (_sync.EnterScope())
        {
            var activeRows = GetActiveScreenRowCount();
            var history = VisibleHistoryCount;
            var total = history + activeRows;
            var start = Math.Max(0, total - maxLines);
            var sb = new StringBuilder();
            for (var r = start; r < total; r++)
            {
                var row = r < history ? GetScrollbackRow(r) : _screen[r - history];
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

        return string.Create(lastNonSpace + 1, row, static (span, cells) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = cells[i].Glyph;
            }
        });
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
        if (_cursorRow != _scrollBottom)
        {
            _cursorRow = Math.Min(_rows - 1, _cursorRow + 1);
            return;
        }

        var fullScreen = _primary is null && _scrollTop == 0 && _scrollBottom == _rows - 1;
        var recycled = fullScreen ? PushHistory(_screen[0]) : _screen[_scrollTop];
        Array.Copy(_screen, _scrollTop + 1, _screen, _scrollTop, _scrollBottom - _scrollTop);
        if (recycled is not null && recycled.Length == _cols)
        {
            Array.Fill(recycled, TerminalCell.Empty);
            _screen[_scrollBottom] = recycled;
        }
        else
        {
            _screen[_scrollBottom] = CreateEmptyRow(_cols);
        }
    }

    private void ReverseIndex()
    {
        if (_cursorRow != _scrollTop)
        {
            _cursorRow = Math.Max(0, _cursorRow - 1);
            return;
        }
        var recycled = _screen[_scrollBottom];
        Array.Copy(_screen, _scrollTop, _screen, _scrollTop + 1, _scrollBottom - _scrollTop);
        Array.Fill(recycled, TerminalCell.Empty);
        _screen[_scrollTop] = recycled;
    }

    private TerminalCell[]? PushHistory(TerminalCell[] row)
    {
        TerminalCell[]? recycled = null;
        if (_scrollbackCount < MaxScrollbackLines)
        {
            var tail = (_scrollbackHead + _scrollbackCount) % MaxScrollbackLines;
            _scrollbackRing[tail] = row;
            _scrollbackCount++;
        }
        else
        {
            recycled = _scrollbackRing[_scrollbackHead];
            _scrollbackRing[_scrollbackHead] = row;
            _scrollbackHead = (_scrollbackHead + 1) % MaxScrollbackLines;
            _scrollbackBaseIndex++;
        }

        return recycled;
    }

    private void HandleCsi(ReadOnlySpan<char> parameters, char cmd)
    {
        Span<int> nums = stackalloc int[12];
        var count = ParseParams(parameters, nums);
        static int Param(ReadOnlySpan<int> n, int c, int idx, int def) => idx < c && n[idx] > 0 ? n[idx] : def;

        if (parameters.StartsWith("?"))
        {
            if (cmd is not ('h' or 'l')) return;
            var enabled = cmd == 'h';
            foreach (var mode in nums[..count])
            {
                switch (mode)
                {
                    case 1: _applicationCursorKeys = enabled; break;
                    case 25: _cursorVisible = enabled; break;
                    case 1049: SetAlternateScreen(enabled); break;
                    case 2004: _bracketedPaste = enabled; break;
                }
            }
            return;
        }

        // Ignore unsupported private CSI prefixes (>, <, =, !) so they never fall through to standard cursor/erase commands
        if (!parameters.IsEmpty && parameters[0] is '>' or '<' or '=' or '!')
        {
            return;
        }

        switch (cmd)
        {
            case 'r':
                var top = Param(nums, count, 0, 1) - 1;
                var bottom = Param(nums, count, 1, _rows) - 1;
                if (top < bottom && bottom < _rows)
                {
                    _scrollTop = top;
                    _scrollBottom = bottom;
                    _cursorRow = _cursorCol = 0;
                }
                break;
            case 's':
                _savedCursor = CurrentCursor();
                break;
            case 'u':
                RestoreCursor(_savedCursor);
                break;
            case 'm':
                ApplySgr(nums[..Math.Max(1, count)], count == 0);
                break;
            case 'H':
            case 'f':
                _cursorRow = Math.Clamp(Param(nums, count, 0, 1) - 1, 0, _rows - 1);
                _cursorCol = Math.Clamp(Param(nums, count, 1, 1) - 1, 0, _cols - 1);
                break;
            case 'A':
                _cursorRow = (int)Math.Clamp((long)_cursorRow - Param(nums, count, 0, 1), 0, _rows - 1);
                break;
            case 'B':
                _cursorRow = (int)Math.Clamp((long)_cursorRow + Param(nums, count, 0, 1), 0, _rows - 1);
                break;
            case 'C':
                _cursorCol = (int)Math.Clamp((long)_cursorCol + Param(nums, count, 0, 1), 0, _cols - 1);
                break;
            case 'D':
                _cursorCol = (int)Math.Clamp((long)_cursorCol - Param(nums, count, 0, 1), 0, _cols - 1);
                break;
            case 'G':
                _cursorCol = Math.Clamp(Param(nums, count, 0, 1) - 1, 0, _cols - 1);
                break;
            case 'J':
                var jMode = count > 0 ? nums[0] : 0;
                if (jMode is 2 or 3)
                {
                    foreach (var row in _screen) Array.Fill(row, TerminalCell.Empty);
                    Interlocked.Increment(ref _screenGeneration);
                    if (jMode == 3 && _primary is null)
                    {
                        Array.Clear(_scrollbackRing);
                        _scrollbackHead = 0;
                        _scrollbackCount = 0;
                        _scrollbackBaseIndex = 0;
                    }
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
            else if (code is 38 or 48 && i + 4 < nums.Length && nums[i + 1] == 2)
            {
                var r = Math.Clamp(nums[i + 2], 0, 255);
                var g = Math.Clamp(nums[i + 3], 0, 255);
                var b = Math.Clamp(nums[i + 4], 0, 255);
                var c = $"#{r:X2}{g:X2}{b:X2}";
                if (code == 38) _curFg = c;
                else _curBg = c;
                i += 4;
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
                // Saturate CSI numeric params to prevent 32-bit signed overflow
                cur = Math.Min(65535, cur * 10 + (ch - '0'));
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

    private static int FindCsiEnd(ReadOnlySpan<char> input, int start)
    {
        for (var i = start; i < input.Length; i++)
        {
            var c = input[i];
            if (c is >= (char)0x40 and <= (char)0x7E)
            {
                return i;
            }

            if (c is < (char)0x20 or > (char)0x3F)
            {
                return -2;
            }
        }

        return -1;
    }

    private static int FindOscEnd(ReadOnlySpan<char> input, int start)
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
        if (n < 0) return AnsiStandard[7];
        if (n < 8) return AnsiStandard[n];
        if (n < 16) return AnsiBright[n - 8];
        return Formatting.AnsiParser.Color256ToHex(n);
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
