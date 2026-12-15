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

    public void SelectAll()
    {
        var total = GetEffectiveTotalLines();
        if (total <= 0) return;

        _selAnchor = (0, 0);
        var lastRow = total - 1;
        var lastLen = TryGetFormattedLine(lastRow, out var lastText, out _) ? lastText.Length : 0;
        _selActive = (lastRow, lastLen);
        NotifySelectionSummary();
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        _selAnchor = (-1, -1);
        _selActive = (-1, -1);
        _isSelecting = false;
        SelectionSummaryChanged?.Invoke(this, null);
        InvalidateVisual();
    }

    public string GetSelectedText()
    {
        if (_selAnchor.Row < 0 || _selActive.Row < 0) return string.Empty;

        var (startRow, startCol, endRow, endCol) = NormalizeSelection();
        if (startRow == endRow && startCol == endCol) return string.Empty;

        var sb = new StringBuilder();
        var maxLines = Math.Min(endRow - startRow + 1, 5000);
        for (var i = 0; i < maxLines; i++)
        {
            var row = startRow + i;
            if (!TryGetFormattedLine(row, out var text, out _)) continue;

            var s = row == startRow ? Math.Clamp(startCol, 0, text.Length) : 0;
            var e = row == endRow ? Math.Clamp(endCol, 0, text.Length) : text.Length;
            if (e > s) sb.Append(text, s, e - s);
            if (i < maxLines - 1) sb.AppendLine();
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

        // In VT100 interactive terminal mode, avoid creating invisible selections that intercept Ctrl+C (0x03)
        if (_isInteractiveTerminalMode)
        {
            _selAnchor = (-1, -1);
            _selActive = (-1, -1);
            _isSelecting = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var pos = HitTestCell(e.GetPosition(this));
        if (e.ClickCount >= 2)
        {
            _selAnchor = (pos.Row, 0);
            _selActive = (pos.Row, 10000);
            _isSelecting = false;
            NotifySelectionSummary();
        }
        else
        {
            _selAnchor = pos;
            _selActive = pos;
            _isSelecting = true;
            e.Pointer.Capture(this);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isSelecting) return;

        _selActive = HitTestCell(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isSelecting)
        {
            _isSelecting = false;
            e.Pointer.Capture(null);
            NotifySelectionSummary();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isSelecting)
        {
            _isSelecting = false;
            InvalidateVisual();
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C)
        {
            var selected = _isInteractiveTerminalMode ? string.Empty : GetSelectedText();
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
                TerminalInputBytes?.Invoke(this, [0x03]);
                e.Handled = true;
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
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.V)
            {
                e.Handled = true;
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null)
                    {
                        var text = await clipboard.TryGetTextAsync();
                        if (!string.IsNullOrEmpty(text))
                        {
                            var bytes = _encoding.GetBytes(text);
                            if (bytes.Length > 0) TerminalInputBytes?.Invoke(this, bytes);
                        }
                    }
                }
                catch
                {
                    // Ignore transient Win32 clipboard lock faults
                }

                return;
            }

            var seq = MapVtKeySequence(e.Key, e.KeyModifiers);
            if (seq is not null)
            {
                TerminalInputBytes?.Invoke(this, seq);
                e.Handled = true;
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

        var bytes = _encoding.GetBytes(filtered);
        if (bytes.Length > 0)
        {
            TerminalInputBytes?.Invoke(this, bytes);
            e.Handled = true;
        }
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

    private static byte[]? MapVtKeySequence(Key key, KeyModifiers modifiers)
    {
        if (modifiers == KeyModifiers.Control)
        {
            if (key is Key.A or Key.B or Key.D or Key.E or Key.G or Key.H or Key.K or Key.L
                or Key.N or Key.O or Key.P or Key.Q or Key.R or Key.S or Key.T or Key.U
                or Key.W or Key.X or Key.Y or Key.Z)
            {
                return [(byte)(key - Key.A + 1)];
            }

            return null;
        }

        return key switch
        {
            Key.Enter => [(byte)'\r'],
            Key.Back => [0x08],
            Key.Tab => [0x09],
            Key.Escape => [0x1B],
            Key.Up => [0x1B, (byte)'[', (byte)'A'],
            Key.Down => [0x1B, (byte)'[', (byte)'B'],
            Key.Right => [0x1B, (byte)'[', (byte)'C'],
            Key.Left => [0x1B, (byte)'[', (byte)'D'],
            Key.Home => [0x1B, (byte)'[', (byte)'H'],
            Key.End => [0x1B, (byte)'[', (byte)'F'],
            Key.Delete => [0x1B, (byte)'[', (byte)'3', (byte)'~'],
            Key.PageUp => [0x1B, (byte)'[', (byte)'5', (byte)'~'],
            Key.PageDown => [0x1B, (byte)'[', (byte)'6', (byte)'~'],
            _ => null,
        };
    }

    private void NotifySelectionSummary() =>
        SelectionSummaryChanged?.Invoke(this, SelectionInspector.Inspect(GetSelectedText(), _isHexMode, _encoding));

    internal (int Row, int Col) HitTestCell(Point point)
    {
        EnsureFontMetrics();
        var total = GetEffectiveTotalLines();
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
        if (_selAnchor.Row < _selActive.Row || (_selAnchor.Row == _selActive.Row && _selAnchor.Col <= _selActive.Col))
        {
            return (_selAnchor.Row, _selAnchor.Col, _selActive.Row, _selActive.Col);
        }

        return (_selActive.Row, _selActive.Col, _selAnchor.Row, _selAnchor.Col);
    }
}
