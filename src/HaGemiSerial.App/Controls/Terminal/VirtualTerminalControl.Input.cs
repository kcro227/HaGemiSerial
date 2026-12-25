using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using HaGemiSerial.Core.Formatting;

namespace HaGemiSerial.App.Controls;

public sealed partial class VirtualTerminalControl
{
    private bool _isSelecting;
    private (int Row, int Col) _selAnchor = (-1, -1);
    private (int Row, int Col) _selActive = (-1, -1);
    private long _selAnchorSeq = -1;
    private long _selActiveSeq = -1;

    private bool HasNonEmptySelection =>
        _selAnchor.Row >= 0 && _selActive.Row >= 0 && _selAnchor != _selActive;

    private long ResolveSequenceForRow(int row)
    {
        if (row < 0) return -1;
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
        {
            return _terminalScreen.GetHistoryRange().BaseIndex + row;
        }

        if (_ringBuffer is null) return -1;
        var firstSeq = _isPaused ? _frozenFirstSeq : _ringBuffer.GetStats().FirstSequenceId;
        return firstSeq + row;
    }

    private void PauseAutoScrollForSelection()
    {
        if (!_autoScroll) return;

        var total = GetEffectiveTotalLines();
        var visible = GetVisibleLineCount();
        var maxOffset = Math.Max(0, total - visible);
        _autoScroll = false;
        _scrollOffsetRow = Math.Clamp(_scrollOffsetRow, 0, maxOffset);
        RaiseViewportChanged(total, visible);
    }

    public void SelectAll()
    {
        var total = GetRawTotalLines();
        if (total <= 0) return;

        _selAnchor = (0, 0);
        var lastRow = total - 1;
        var lastLen = TryGetFormattedLine(lastRow, out var lastText, out _) ? lastText.Length : 0;
        _selActive = (lastRow, lastLen);
        _selAnchorSeq = ResolveSequenceForRow(0);
        _selActiveSeq = ResolveSequenceForRow(lastRow);
        NotifySelectionSummary();
        InvalidateVisual();
    }

    private void SetIsSelecting(bool value)
    {
        if (_isSelecting == value) return;
        _isSelecting = value;
        SelectionDraggingChanged?.Invoke(this, value);
    }

    public void ClearSelection()
    {
        _selAnchor = (-1, -1);
        _selActive = (-1, -1);
        _selAnchorSeq = -1;
        _selActiveSeq = -1;
        SetIsSelecting(false);
        SelectionSummaryChanged?.Invoke(this, null);
        InvalidateVisual();
    }

    public string GetSelectedText()
    {
        var (startRow, startCol, endRow, endCol) = NormalizeSelection();
        if (startRow < 0 || endRow < 0 || (startRow == endRow && startCol == endCol)) return string.Empty;
        if (_isInteractiveTerminalMode && _terminalScreen is not null)
            return _terminalScreen.GetSelectedText(startRow, startCol, endRow, endCol);

        var sb = new StringBuilder();
        var filtering = IsRowFilteringActive && _ringBuffer is not null;
        var evalHighlight = false;
        long firstSeq = 0;
        if (filtering)
        {
            var stats = _ringBuffer!.GetStats();
            firstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
            evalHighlight = _channelRouter is null && (
                _highlightEngine is { HasActiveFilters: true }
                || (_filterOnlyMatching && _highlightEngine is { ActiveRuleCount: > 0 }));
        }

        var copiedLines = 0;
        var scanLimit = filtering ? Math.Min(endRow - startRow + 1, 50_000) : Math.Min(endRow - startRow + 1, 5000);
        for (var i = 0; i < scanLimit && copiedLines < 5000; i++)
        {
            var row = startRow + i;
            if (filtering && !MatchesFilterSequence(firstSeq + row, evalHighlight)) continue;
            if (!TryGetFormattedLine(row, out var text, out _)) continue;

            if (copiedLines > 0) sb.AppendLine();
            var s = row == startRow ? Math.Clamp(startCol, 0, text.Length) : 0;
            var e = row == endRow ? Math.Clamp(endCol, 0, text.Length) : text.Length;
            if (e > s) sb.Append(text, s, e - s);
            copiedLines++;
        }

        return sb.ToString();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var step = e.Delta.Y > 0 ? 1.0 : -1.0;
            var nextSize = Math.Clamp(Math.Round(_terminalFontSize + step), 8.0, 32.0);
            if (Math.Abs(nextSize - _terminalFontSize) > 0.1)
            {
                _terminalFontSize = nextSize;
                _metricsDirty = true;
                SyncVtScreenSize();
                InvalidateVisual();
                RaiseViewportChanged();
                FontSizeZoomed?.Invoke(this, nextSize);
            }

            e.Handled = true;
            return;
        }

        var deltaRows = (int)Math.Round(-e.Delta.Y * 4.0);
        if (deltaRows != 0)
        {
            SetScrollOffset(_scrollOffsetRow + deltaRows);
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed) return;

        var pos = HitTestCell(e.GetPosition(this));
        if (e.ClickCount >= 2)
        {
            _selAnchor = (pos.Row, 0);
            _selActive = (pos.Row, 10000);
            _selAnchorSeq = ResolveSequenceForRow(pos.Row);
            _selActiveSeq = _selAnchorSeq;
            SetIsSelecting(false);
            if (pos.Row >= 0) PauseAutoScrollForSelection();
            NotifySelectionSummary();
        }
        else
        {
            _selAnchor = pos;
            _selActive = pos;
            _selAnchorSeq = ResolveSequenceForRow(pos.Row);
            _selActiveSeq = _selAnchorSeq;
            SetIsSelecting(pos.Row >= 0);
            if (_isSelecting) e.Pointer.Capture(this);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isSelecting) return;

        var next = HitTestCell(e.GetPosition(this));
        if (next.Row < 0) return;
        _selActive = next;
        _selActiveSeq = ResolveSequenceForRow(next.Row);
        if (_selActive != _selAnchor)
        {
            PauseAutoScrollForSelection();
        }

        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isSelecting)
        {
            SetIsSelecting(false);
            e.Pointer.Capture(null);
            if (!HasNonEmptySelection && _autoScroll)
            {
                var total = GetEffectiveTotalLines();
                var visible = GetVisibleLineCount();
                _scrollOffsetRow = Math.Max(0, total - visible);
                RaiseViewportChanged(total, visible);
            }

            InvalidateVisual();
            NotifySelectionSummary();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isSelecting)
        {
            SetIsSelecting(false);
            InvalidateVisual();
            NotifySelectionSummary();
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C)
        {
            var selected = GetSelectedText();
            if (!string.IsNullOrEmpty(selected))
            {
                e.Handled = true;
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null)
                    {
                        await clipboard.SetTextAsync(selected);
                        TextCopied?.Invoke(this, selected.Length);
                    }
                }
                catch
                {
                    // Ignore transient Win32 clipboard lock faults
                }

                return;
            }
            else if (_isInteractiveTerminalMode)
            {
                e.Handled = true;
                if (e.KeyModifiers == KeyModifiers.Control) SendInput([0x03]);
                return;
            }
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A)
        {
            if (!_isInteractiveTerminalMode)
            {
                SelectAll();
                e.Handled = true;
                return;
            }
        }
        else if (e.Key == Key.End && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            JumpToBottom();
            e.Handled = true;
            return;
        }

        if (_isInteractiveTerminalMode)
        {
            if ((e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.V)
                || (e.KeyModifiers == KeyModifiers.Shift && e.Key == Key.Insert))
            {
                e.Handled = true;
                TerminalPasteRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            var seq = MapVtKeySequence(e.Key, e.KeyModifiers);
            if (seq is not null)
            {
                e.Handled = true;
                SendInput(seq);
            }
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (!_isInteractiveTerminalMode || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        // Control characters (< 0x20, 0x7F) such as Enter/Backspace/Tab/Esc/Ctrl+* are already
        // dispatched in OnKeyDown via MapVtKeySequence; filter them here to prevent duplicate sends.
        var filtered = e.Text.Length == 1 && (e.Text[0] < 0x20 || e.Text[0] == 0x7F)
            ? string.Empty
            : FilterPrintableTerminalText(e.Text);
        if (filtered.Length == 0)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        SendInput(Encoding.UTF8.GetBytes(filtered));
    }

    private void SendInput(byte[] bytes)
    {
        FollowInput();
        TerminalInputBytes?.Invoke(this, bytes);
    }

    private void FollowInput()
    {
        if (_selAnchor.Row >= 0) ClearSelection();
        if (!_autoScroll) JumpToBottom();
    }

    internal byte[] PreparePaste(string text)
    {
        if (!_isInteractiveTerminalMode) return Encoding.UTF8.GetBytes(text);
        FollowInput();
        text = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (_terminalScreen?.BracketedPaste == true)
        {
            // Pasted content must not close the bracket before the actual end.
            text = text.Replace("\u001b", "").Replace("\u009b", "");
            text = "\u001b[200~" + text + "\u001b[201~";
        }
        return Encoding.UTF8.GetBytes(text);
    }

    private static string FilterPrintableTerminalText(string text)
    {
        var hasControl = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] < 0x20 || text[i] == 0x7F)
            {
                hasControl = true;
                break;
            }
        }

        if (!hasControl) return text;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= 0x20 && text[i] != 0x7F) sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private byte[]? MapVtKeySequence(Key key, KeyModifiers modifiers)
    {
        if (modifiers == KeyModifiers.Control)
        {
            // Ctrl+F belongs to terminal search. Copy and paste were handled above.
            if (key is >= Key.A and <= Key.Z and not Key.F)
            {
                return [(byte)(key - Key.A + 1)];
            }

            return null;
        }

        var prefix = _terminalScreen?.ApplicationCursorKeys == true ? (byte)'O' : (byte)'[';
        return key switch
        {
            Key.Enter => [(byte)'\r'],
            Key.Back => [0x08],
            Key.Tab when modifiers == KeyModifiers.Shift => [0x1B, (byte)'[', (byte)'Z'],
            Key.Tab => [0x09],
            Key.Escape => [0x1B],
            Key.Up => [0x1B, prefix, (byte)'A'],
            Key.Down => [0x1B, prefix, (byte)'B'],
            Key.Right => [0x1B, prefix, (byte)'C'],
            Key.Left => [0x1B, prefix, (byte)'D'],
            Key.Home => [0x1B, prefix, (byte)'H'],
            Key.End => [0x1B, prefix, (byte)'F'],
            Key.Insert => [0x1B, (byte)'[', (byte)'2', (byte)'~'],
            Key.Delete => [0x1B, (byte)'[', (byte)'3', (byte)'~'],
            Key.PageUp => [0x1B, (byte)'[', (byte)'5', (byte)'~'],
            Key.PageDown => [0x1B, (byte)'[', (byte)'6', (byte)'~'],
            >= Key.F1 and <= Key.F4 => [0x1B, (byte)'O', (byte)('P' + (key - Key.F1))],
            Key.F5 => "\u001b[15~"u8.ToArray(),
            Key.F6 => "\u001b[17~"u8.ToArray(),
            Key.F7 => "\u001b[18~"u8.ToArray(),
            Key.F8 => "\u001b[19~"u8.ToArray(),
            Key.F9 => "\u001b[20~"u8.ToArray(),
            Key.F10 => "\u001b[21~"u8.ToArray(),
            Key.F12 => "\u001b[24~"u8.ToArray(),
            _ => null,
        };
    }

    private void NotifySelectionSummary() =>
        SelectionSummaryChanged?.Invoke(this, _isInteractiveTerminalMode
            ? null
            : SelectionInspector.Inspect(GetSelectedText(), _isHexMode, _encoding));

    internal (int Row, int Col) HitTestCell(Point point)
    {
        EnsureFontMetrics();
        var total = GetRawTotalLines();
        if (total == 0) return (-1, -1);

        int row;
        if (_renderedRows.Count > 0)
        {
            if (point.Y < _renderedRows[0].TopY)
            {
                row = _renderedRows[0].Row;
            }
            else if (point.Y >= _renderedRows[^1].BottomY)
            {
                row = _renderedRows[^1].Row;
            }
            else
            {
                row = _renderedRows[^1].Row;
                for (var i = 0; i < _renderedRows.Count; i++)
                {
                    var span = _renderedRows[i];
                    if (point.Y >= span.TopY && point.Y < span.BottomY)
                    {
                        row = span.Row;
                        break;
                    }
                }
            }
        }
        else if (IsRowFilteringActive)
        {
            return (-1, -1);
        }
        else
        {
            var (firstRow, _, startY) = ComputeViewportRows(total, GetVisibleLineCount(), Bounds.Height);
            var relRow = (int)Math.Floor((point.Y - startY) / _lineHeight);
            row = Math.Clamp(firstRow + relRow, 0, total - 1);
        }

        row = Math.Clamp(row, 0, total - 1);
        var col = Math.Max(0, (int)Math.Round((point.X - LeftPadding) / Math.Max(4.0, _charWidth)));
        return (row, col);
    }

    private (int StartRow, int StartCol, int EndRow, int EndCol) NormalizeSelection()
    {
        var aRow = _selAnchor.Row;
        var aCol = _selAnchor.Col;
        var bRow = _selActive.Row;
        var bCol = _selActive.Col;

        if (_selAnchorSeq >= 0 && _selActiveSeq >= 0)
        {
            long firstSeq = 0;
            int total = 0;
            var hasRange = false;
            if (_isInteractiveTerminalMode && _terminalScreen is not null)
            {
                (firstSeq, total) = _terminalScreen.GetHistoryRange();
                hasRange = true;
            }
            else if (!_isInteractiveTerminalMode && _ringBuffer is not null)
            {
                var stats = _ringBuffer.GetStats();
                firstSeq = _isPaused ? _frozenFirstSeq : stats.FirstSequenceId;
                total = _isPaused ? _frozenLineCount : stats.Count;
                hasRange = true;
            }

            if (hasRange)
            {
                if (total <= 0) return (-1, -1, -1, -1);

                var anchorRel = _selAnchorSeq - firstSeq;
                var activeRel = _selActiveSeq - firstSeq;
                if (anchorRel < 0 && activeRel < 0) return (-1, -1, -1, -1);

                if (anchorRel < 0) { aRow = 0; aCol = 0; }
                else if (anchorRel >= total) { aRow = total - 1; aCol = 10000; }
                else aRow = (int)anchorRel;

                if (activeRel < 0) { bRow = 0; bCol = 0; }
                else if (activeRel >= total) { bRow = total - 1; bCol = 10000; }
                else bRow = (int)activeRel;
            }
        }

        if (aRow < bRow || (aRow == bRow && aCol <= bCol))
        {
            return (aRow, aCol, bRow, bCol);
        }

        return (bRow, bCol, aRow, aCol);
    }
}
