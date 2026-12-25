using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.Core.Buffers;

public readonly record struct FrameRecord(
    long SequenceId,
    long TimestampTicks,
    int SlabIndex,
    int SlabGeneration,
    int Offset,
    int Length,
    FrameDirection Direction,
    byte Flags);

public readonly record struct RingBufferStats(
    int Count,
    int Capacity,
    long FirstSequenceId,
    long LastSequenceId,
    long TotalAppendedFrames,
    long TotalAppendedBytes,
    long Version);

/// <summary>
/// Fixed-capacity slab-backed ring buffer designed for 100k–500k serial frames at up to 10+ MB/s
/// with near-zero GC heap allocations after initialization.
/// </summary>
public sealed class SlabRingBuffer
{
    private readonly Lock _sync = new();
    private readonly FrameRecord[] _entries;
    private readonly byte[][] _slabs;
    private readonly int[] _slabGenerations;
    private readonly int _entryCapacity;
    private readonly int _slabSizeBytes;
    private readonly int _slabCount;

    private int _writeSlabIndex;
    private int _writeOffset;
    private long _nextSequenceId;
    private long _oldestValidSequenceId;
    private long _totalAppendedBytes;
    private long _version;
    private long _clearVersion;

    public SlabRingBuffer(int entryCapacity = 200_000, int slabSizeBytes = 1024 * 1024, int slabCount = 64)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(entryCapacity, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(slabSizeBytes, 4096);
        ArgumentOutOfRangeException.ThrowIfLessThan(slabCount, 2);

        _entryCapacity = entryCapacity;
        _slabSizeBytes = slabSizeBytes;
        _slabCount = slabCount;

        _entries = new FrameRecord[entryCapacity];
        _slabs = new byte[slabCount][];
        _slabGenerations = new int[slabCount];
        for (var i = 0; i < slabCount; i++)
        {
            // Lazy-allocate each 1MB slab on first write so idle/draft tabs don't reserve 64MB LOH upfront.
            _slabGenerations[i] = 1;
        }
    }

    public int EntryCapacity => _entryCapacity;
    public int SlabSizeBytes => _slabSizeBytes;
    public int SlabCount => _slabCount;
    public long TotalByteCapacity => (long)_slabSizeBytes * _slabCount;

    public long ClearVersion => Volatile.Read(ref _clearVersion);
    public long Version => Volatile.Read(ref _version);

    public RingBufferStats GetStats()
    {
        using (_sync.EnterScope())
        {
            var count = (int)(_nextSequenceId - _oldestValidSequenceId);
            return new RingBufferStats(
                Count: count,
                Capacity: _entryCapacity,
                FirstSequenceId: count > 0 ? _oldestValidSequenceId : 0,
                LastSequenceId: count > 0 ? _nextSequenceId - 1 : 0,
                TotalAppendedFrames: _nextSequenceId,
                TotalAppendedBytes: _totalAppendedBytes,
                Version: _version);
        }
    }

    public long Append(ReadOnlySpan<byte> payload, FrameDirection direction, long timestampTicks, byte flags = 0)
    {
        using (_sync.EnterScope())
        {
            return AppendCore(payload, direction, timestampTicks, flags);
        }
    }

    public void AppendBatch(ReadOnlySpan<BatchAppendItem> items)
    {
        if (items.IsEmpty)
        {
            return;
        }

        using (_sync.EnterScope())
        {
            for (var i = 0; i < items.Length; i++)
            {
                ref readonly var item = ref items[i];
                AppendCore(item.Payload.Span, item.Direction, item.TimestampTicks, item.Flags);
            }
        }
    }

    public void AppendBatch(
        ReadOnlySpan<byte> batchPayload,
        ReadOnlySpan<FrameSlice> slices,
        FrameDirection direction,
        byte flags = 0)
    {
        if (slices.IsEmpty)
        {
            return;
        }

        using (_sync.EnterScope())
        {
            for (var i = 0; i < slices.Length; i++)
            {
                ref readonly var slice = ref slices[i];
                AppendCore(batchPayload.Slice(slice.Offset, slice.Length), direction, slice.TimestampTicks, flags);
            }
        }
    }

    /// <summary>
    /// Copies the payload of the logical row at <paramref name="logicalIndex"/> (0 = oldest retained frame)
    /// into <paramref name="destination"/>. Returns false if index is out of range.
    /// </summary>
    public bool TryCopyFrame(int logicalIndex, Span<byte> destination, out FrameRecord record, out int bytesCopied)
    {
        using (_sync.EnterScope())
        {
            var count = (int)(_nextSequenceId - _oldestValidSequenceId);
            if ((uint)logicalIndex >= (uint)count)
            {
                record = default;
                bytesCopied = 0;
                return false;
            }

            var seq = _oldestValidSequenceId + logicalIndex;
            record = _entries[seq % _entryCapacity];

            if (_slabGenerations[record.SlabIndex] != record.SlabGeneration)
            {
                record = default;
                bytesCopied = 0;
                return false;
            }

            bytesCopied = Math.Min(record.Length, destination.Length);
            if (bytesCopied > 0)
            {
                _slabs[record.SlabIndex].AsSpan(record.Offset, bytesCopied).CopyTo(destination);
            }

            return true;
        }
    }

    /// <summary>
    /// Copies the payload by absolute <paramref name="sequenceId"/>.
    /// </summary>
    public bool TryCopyFrameBySequence(long sequenceId, Span<byte> destination, out FrameRecord record, out int bytesCopied)
    {
        using (_sync.EnterScope())
        {
            if (sequenceId < _oldestValidSequenceId || sequenceId >= _nextSequenceId)
            {
                record = default;
                bytesCopied = 0;
                return false;
            }

            record = _entries[sequenceId % _entryCapacity];
            if (_slabGenerations[record.SlabIndex] != record.SlabGeneration)
            {
                record = default;
                bytesCopied = 0;
                return false;
            }

            bytesCopied = Math.Min(record.Length, destination.Length);
            if (bytesCopied > 0)
            {
                _slabs[record.SlabIndex].AsSpan(record.Offset, bytesCopied).CopyTo(destination);
            }

            return true;
        }
    }

    public void Clear()
    {
        using (_sync.EnterScope())
        {
            _writeSlabIndex = 0;
            _writeOffset = 0;
            _oldestValidSequenceId = _nextSequenceId;
            for (var i = 0; i < _slabCount; i++)
            {
                _slabGenerations[i]++;
            }

            Volatile.Write(ref _version, _version + 1);
            Interlocked.Increment(ref _clearVersion);
        }
    }

    private long AppendCore(ReadOnlySpan<byte> payload, FrameDirection direction, long timestampTicks, byte flags)
    {
        var length = Math.Min(payload.Length, _slabSizeBytes);

        if (_writeOffset + length > _slabSizeBytes)
        {
            _writeSlabIndex = (_writeSlabIndex + 1) % _slabCount;
            _writeOffset = 0;
            _slabGenerations[_writeSlabIndex]++;
            EvictInvalidSlabEntries(_writeSlabIndex, _slabGenerations[_writeSlabIndex]);
        }

        if (length > 0)
        {
            var slab = _slabs[_writeSlabIndex] ??= new byte[_slabSizeBytes];
            payload[..length].CopyTo(slab.AsSpan(_writeOffset, length));
        }

        var seq = _nextSequenceId++;
        var slot = (int)(seq % _entryCapacity);
        _entries[slot] = new FrameRecord(
            SequenceId: seq,
            TimestampTicks: timestampTicks,
            SlabIndex: _writeSlabIndex,
            SlabGeneration: _slabGenerations[_writeSlabIndex],
            Offset: _writeOffset,
            Length: length,
            Direction: direction,
            Flags: flags);

        _writeOffset += length;
        _totalAppendedBytes += length;

        var minAllowedSeq = _nextSequenceId - _entryCapacity;
        if (_oldestValidSequenceId < minAllowedSeq)
        {
            _oldestValidSequenceId = minAllowedSeq;
        }

        Volatile.Write(ref _version, _version + 1);
        return seq;
    }

    private void EvictInvalidSlabEntries(int overwrittenSlabIndex, int newGeneration)
    {
        while (_oldestValidSequenceId < _nextSequenceId)
        {
            ref readonly var oldest = ref _entries[_oldestValidSequenceId % _entryCapacity];
            if (oldest.SlabIndex == overwrittenSlabIndex && oldest.SlabGeneration != newGeneration)
            {
                _oldestValidSequenceId++;
            }
            else
            {
                break;
            }
        }
    }
}

public readonly record struct BatchAppendItem(
    ReadOnlyMemory<byte> Payload,
    FrameDirection Direction,
    long TimestampTicks,
    byte Flags = 0);
