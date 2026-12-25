using System.Diagnostics;

namespace HaGemiSerial.Core.Framing;

public delegate void FrameEmittedHandler(ReadOnlySpan<byte> frame, long timestampTicks);

/// <summary>
/// Zero-allocation reusable stream framer supporting Raw, NewLine, Timeout, FixedLength, and Header/Footer modes.
/// </summary>
public sealed class StreamFramer
{
    private FramingOptions _options;
    private byte[] _buffer;
    private int _count;
    private long _lastByteTimestampTicks;
    private long _frameStartTimestampTicks;
    private bool _inHeaderFrame;

    public const int AbsoluteMaxFrameLength = 16 * 1024 * 1024;

    public StreamFramer(FramingOptions? options = null)
    {
        _options = SanitizeOptions(options ?? new FramingOptions());
        _buffer = new byte[Math.Max(4096, _options.MaxFrameLength)];
    }

    public FramingOptions Options => _options;
    public int PendingBytes => _count;

    public void UpdateOptions(FramingOptions options)
    {
        _options = SanitizeOptions(options);
        var required = Math.Max(4096, _options.MaxFrameLength);
        if (_buffer.Length < required)
        {
            Array.Resize(ref _buffer, required);
        }

        Reset();
    }

    private static FramingOptions SanitizeOptions(FramingOptions options)
    {
        var header = options.HeaderBytes ?? [];
        var footer = options.FooterBytes ?? [];
        var minFrame = Math.Max(1, header.Length + footer.Length);
        var maxFrame = Math.Clamp(Math.Max(minFrame, options.MaxFrameLength), 1, AbsoluteMaxFrameLength);
        var fixedLen = Math.Clamp(options.FixedLengthBytes, 1, maxFrame);
        var timeoutMs = Math.Clamp(options.TimeoutMs, 1, 60_000);
        return options with
        {
            HeaderBytes = header,
            FooterBytes = footer,
            MaxFrameLength = maxFrame,
            FixedLengthBytes = fixedLen,
            TimeoutMs = timeoutMs,
        };
    }

    public void Reset()
    {
        _count = 0;
        _inHeaderFrame = false;
        _lastByteTimestampTicks = 0;
        _frameStartTimestampTicks = 0;
    }

    public void Feed(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        switch (_options.Mode)
        {
            case FramingMode.None:
                FeedRaw(chunk, timestampTicks, onFrame);
                break;
            case FramingMode.NewLine:
                FeedNewLine(chunk, timestampTicks, onFrame);
                break;
            case FramingMode.Timeout:
                FeedTimeout(chunk, timestampTicks, onFrame);
                break;
            case FramingMode.FixedLength:
                FeedFixedLength(chunk, timestampTicks, onFrame);
                break;
            case FramingMode.Delimiter:
                FeedDelimiter(chunk, timestampTicks, onFrame);
                break;
            default:
                FeedRaw(chunk, timestampTicks, onFrame);
                break;
        }
    }

    public void FlushIfTimedOut(long nowTicks, FrameEmittedHandler onFrame)
    {
        if (_count == 0)
        {
            return;
        }

        if (_options.Mode != FramingMode.Timeout)
        {
            return;
        }

        var timeoutTicks = (long)(Math.Max(1, _options.TimeoutMs) * (Stopwatch.Frequency / 1000.0));
        if (nowTicks - _lastByteTimestampTicks >= timeoutTicks)
        {
            EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : nowTicks, onFrame);
        }
    }

    public void FlushPending(long timestampTicks, FrameEmittedHandler onFrame)
    {
        if (_count > 0)
        {
            EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
        }
    }

    private void FeedRaw(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        var max = Math.Max(1, _options.MaxFrameLength);
        var offset = 0;
        while (offset < chunk.Length)
        {
            var len = Math.Min(max, chunk.Length - offset);
            onFrame(chunk.Slice(offset, len), timestampTicks);
            offset += len;
        }
    }

    private void FeedNewLine(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        var max = Math.Max(1, _options.MaxFrameLength);
        var remaining = chunk;

        while (!remaining.IsEmpty)
        {
            var lfIndex = remaining.IndexOf((byte)'\n');
            if (lfIndex >= 0)
            {
                var segment = remaining[..(lfIndex + 1)];
                if (_count == 0 && segment.Length <= max)
                {
                    onFrame(segment, timestampTicks);
                }
                else
                {
                    AppendToBufferWithOverflowFlush(segment, timestampTicks, max, onFrame);
                    if (_count > 0)
                    {
                        EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
                    }
                }

                remaining = remaining[(lfIndex + 1)..];
            }
            else
            {
                AppendToBufferWithOverflowFlush(remaining, timestampTicks, max, onFrame);
                break;
            }
        }
    }

    private void FeedTimeout(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        var max = Math.Max(1, _options.MaxFrameLength);
        var timeoutTicks = (long)(Math.Max(1, _options.TimeoutMs) * (Stopwatch.Frequency / 1000.0));

        if (_count > 0 && timestampTicks - _lastByteTimestampTicks >= timeoutTicks)
        {
            EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : _lastByteTimestampTicks, onFrame);
        }

        AppendToBufferWithOverflowFlush(chunk, timestampTicks, max, onFrame);
        _lastByteTimestampTicks = timestampTicks;
    }

    private void FeedFixedLength(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        var targetLen = Math.Clamp(_options.FixedLengthBytes, 1, Math.Max(1, _options.MaxFrameLength));
        var remaining = chunk;

        while (!remaining.IsEmpty)
        {
            if (_count == 0 && remaining.Length >= targetLen)
            {
                onFrame(remaining[..targetLen], timestampTicks);
                remaining = remaining[targetLen..];
                continue;
            }

            if (_count == 0)
            {
                _frameStartTimestampTicks = timestampTicks;
            }

            var need = targetLen - _count;
            var take = Math.Min(need, remaining.Length);
            remaining[..take].CopyTo(_buffer.AsSpan(_count, take));
            _count += take;
            remaining = remaining[take..];

            if (_count == targetLen)
            {
                EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
            }
        }
    }

    private void FeedDelimiter(ReadOnlySpan<byte> chunk, long timestampTicks, FrameEmittedHandler onFrame)
    {
        var header = _options.HeaderBytes ?? [];
        var footer = _options.FooterBytes ?? [];
        var max = Math.Max(1, _options.MaxFrameLength);

        if (header.Length == 0 && footer.Length == 0)
        {
            FeedRaw(chunk, timestampTicks, onFrame);
            return;
        }

        for (var i = 0; i < chunk.Length; i++)
        {
            if (_count >= _buffer.Length)
            {
                EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
                _inHeaderFrame = false;
            }

            if (_count == 0)
            {
                _frameStartTimestampTicks = timestampTicks;
            }

            _buffer[_count++] = chunk[i];

            if (!_inHeaderFrame && header.Length > 0)
            {
                if (_count >= header.Length && _buffer.AsSpan(_count - header.Length, header.Length).SequenceEqual(header))
                {
                    // Align frame start to header
                    if (_count > header.Length)
                    {
                        header.CopyTo(_buffer.AsSpan(0, header.Length));
                        _count = header.Length;
                        _frameStartTimestampTicks = timestampTicks;
                    }

                    _inHeaderFrame = true;
                    if (_count >= max)
                    {
                        EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
                        _inHeaderFrame = false;
                    }
                }
                else if (_count >= max)
                {
                    // Keep tail bytes that could start a header (clamped to _count to prevent negative slice)
                    var keep = Math.Clamp(header.Length - 1, 0, _count);
                    if (keep > 0)
                    {
                        _buffer.AsSpan(_count - keep, keep).CopyTo(_buffer.AsSpan(0, keep));
                    }

                    _count = keep;
                }

                continue;
            }

            // Inside frame (or headerless footer-only framing)
            if (footer.Length > 0 && _count >= header.Length + footer.Length)
            {
                if (_buffer.AsSpan(_count - footer.Length, footer.Length).SequenceEqual(footer))
                {
                    EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
                    _inHeaderFrame = false;
                    continue;
                }
            }
            else if (footer.Length == 0 && header.Length > 0 && _count > header.Length)
            {
                // Header-only mode: next header ends previous frame
                if (_count >= header.Length * 2 && _buffer.AsSpan(_count - header.Length, header.Length).SequenceEqual(header))
                {
                    var prevLen = _count - header.Length;
                    onFrame(_buffer.AsSpan(0, prevLen), _frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks);
                    header.CopyTo(_buffer.AsSpan(0, header.Length));
                    _count = header.Length;
                    _frameStartTimestampTicks = timestampTicks;
                    continue;
                }
            }

            if (_count >= max)
            {
                EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
                _inHeaderFrame = false;
            }
        }
    }

    private void AppendToBufferWithOverflowFlush(ReadOnlySpan<byte> data, long timestampTicks, int max, FrameEmittedHandler onFrame)
    {
        var remaining = data;
        while (!remaining.IsEmpty)
        {
            if (_count >= max)
            {
                EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
            }

            if (_count == 0)
            {
                _frameStartTimestampTicks = timestampTicks;
            }

            var space = Math.Max(1, max - _count);
            var take = Math.Min(space, remaining.Length);
            remaining[..take].CopyTo(_buffer.AsSpan(_count, take));
            _count += take;
            remaining = remaining[take..];

            if (_count >= max)
            {
                EmitPending(_frameStartTimestampTicks != 0 ? _frameStartTimestampTicks : timestampTicks, onFrame);
            }
        }
    }

    private void EmitPending(long timestampTicks, FrameEmittedHandler onFrame)
    {
        if (_count <= 0)
        {
            return;
        }

        var len = _count;
        _count = 0;
        _frameStartTimestampTicks = 0;
        onFrame(_buffer.AsSpan(0, len), timestampTicks);
    }
}
