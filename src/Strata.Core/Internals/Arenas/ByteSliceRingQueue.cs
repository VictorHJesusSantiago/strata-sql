using System;
using System.Buffers.Binary;

namespace Strata.Core.Internals.Arenas;

public sealed class ByteSliceRingQueue
{
    private const int LengthPrefixSize = sizeof(int);

    private byte[] _buffer;
    private readonly int _maxCapacity;
    private readonly bool _autoGrow;
    private int _head;
    private int _tail;
    private int _usedBytes;
    private int _count;

    public ByteSliceRingQueue(int initialCapacity = 4096, int? maxCapacity = null, bool autoGrow = true)
    {
        if (initialCapacity < LengthPrefixSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialCapacity),
                $"Initial capacity must be at least {LengthPrefixSize} bytes.");
        }

        int resolvedMax = maxCapacity ?? (autoGrow ? Math.Max(initialCapacity, 1 << 24) : initialCapacity);
        if (resolvedMax < initialCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCapacity),
                "Max capacity must be greater than or equal to initial capacity.");
        }

        _buffer = new byte[initialCapacity];
        _maxCapacity = resolvedMax;
        _autoGrow = autoGrow;
    }

    public int Count => _count;

    public int Capacity => _buffer.Length;

    public int MaxCapacity => _maxCapacity;

    public int UsedBytes => _usedBytes;

    public int AvailableBytes => _buffer.Length - _usedBytes;

    public bool IsEmpty => _count == 0;

    public bool AutoGrow => _autoGrow;

    public void Enqueue(ReadOnlySpan<byte> slice)
    {
        if (!TryEnqueue(slice))
        {
            throw new InvalidOperationException(
                $"Ring queue does not have enough capacity for a {slice.Length}-byte slice (available: {AvailableBytes}, max: {_maxCapacity}).");
        }
    }

    public bool TryEnqueue(ReadOnlySpan<byte> slice)
    {
        int required = checked(LengthPrefixSize + slice.Length);
        if (required > AvailableBytes)
        {
            if (!_autoGrow || !TryGrow(_usedBytes + required))
            {
                return false;
            }
        }

        Span<byte> header = stackalloc byte[LengthPrefixSize];
        BinaryPrimitives.WriteInt32LittleEndian(header, slice.Length);
        WriteWrapped(header);
        WriteWrapped(slice);

        _usedBytes += required;
        _count++;
        return true;
    }

    public bool TryPeekLength(out int length)
    {
        if (_count == 0)
        {
            length = 0;
            return false;
        }

        length = ReadLengthAt(_head);
        return true;
    }

    public bool TryPeek(Span<byte> destination, out int bytesWritten)
    {
        if (_count == 0)
        {
            bytesWritten = 0;
            return false;
        }

        int sliceLength = ReadLengthAt(_head);
        if (destination.Length < sliceLength)
        {
            bytesWritten = sliceLength;
            return false;
        }

        int payloadOffset = AdvanceIndex(_head, LengthPrefixSize);
        ReadWrapped(payloadOffset, destination.Slice(0, sliceLength));
        bytesWritten = sliceLength;
        return true;
    }

    public bool TryDequeue(Span<byte> destination, out int bytesWritten)
    {
        if (_count == 0)
        {
            bytesWritten = 0;
            return false;
        }

        int sliceLength = ReadLengthAt(_head);
        if (destination.Length < sliceLength)
        {
            bytesWritten = sliceLength;
            return false;
        }

        int payloadOffset = AdvanceIndex(_head, LengthPrefixSize);
        ReadWrapped(payloadOffset, destination.Slice(0, sliceLength));

        _head = AdvanceIndex(payloadOffset, sliceLength);
        _usedBytes -= LengthPrefixSize + sliceLength;
        _count--;
        bytesWritten = sliceLength;
        return true;
    }

    public byte[] Dequeue()
    {
        if (!TryPeekLength(out int length))
        {
            throw new InvalidOperationException("Ring queue is empty.");
        }

        byte[] result = length == 0 ? Array.Empty<byte>() : new byte[length];
        TryDequeue(result, out _);
        return result;
    }

    public void Clear()
    {
        _head = 0;
        _tail = 0;
        _usedBytes = 0;
        _count = 0;
    }

    private bool TryGrow(int minRequiredBytes)
    {
        if (minRequiredBytes > _maxCapacity)
        {
            return false;
        }

        int newCapacity = _buffer.Length;
        while (newCapacity < minRequiredBytes)
        {
            long doubled = (long)newCapacity * 2;
            newCapacity = doubled >= _maxCapacity ? _maxCapacity : (int)doubled;
        }

        byte[] grown = new byte[newCapacity];
        if (_usedBytes > 0)
        {
            CopyLinearized(_head, _usedBytes, grown);
        }

        _buffer = grown;
        _head = 0;
        _tail = _usedBytes;
        return true;
    }

    private int ReadLengthAt(int offset)
    {
        Span<byte> header = stackalloc byte[LengthPrefixSize];
        ReadWrapped(offset, header);
        return BinaryPrimitives.ReadInt32LittleEndian(header);
    }

    private void WriteWrapped(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        int firstChunk = Math.Min(data.Length, _buffer.Length - _tail);
        data.Slice(0, firstChunk).CopyTo(_buffer.AsSpan(_tail, firstChunk));

        int remaining = data.Length - firstChunk;
        if (remaining > 0)
        {
            data.Slice(firstChunk, remaining).CopyTo(_buffer.AsSpan(0, remaining));
            _tail = remaining;
        }
        else
        {
            _tail = (_tail + firstChunk) % _buffer.Length;
        }
    }

    private void ReadWrapped(int offset, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        CopyLinearized(offset, destination.Length, destination);
    }

    private void CopyLinearized(int offset, int length, Span<byte> destination)
    {
        int firstChunk = Math.Min(length, _buffer.Length - offset);
        _buffer.AsSpan(offset, firstChunk).CopyTo(destination.Slice(0, firstChunk));

        int remaining = length - firstChunk;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstChunk, remaining));
        }
    }

    private int AdvanceIndex(int index, int delta)
    {
        return (index + delta) % _buffer.Length;
    }
}
