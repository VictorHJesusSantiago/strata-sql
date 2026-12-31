using System;
using System.Buffers.Binary;
using System.Text;

namespace Strata.Core.Internals.Arenas;

public ref struct ZeroCopySpanReader
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;

    public ZeroCopySpanReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public readonly int Position => _position;

    public readonly int Length => _buffer.Length;

    public readonly int Remaining => _buffer.Length - _position;

    public readonly bool IsAtEnd => _position >= _buffer.Length;

    public void Seek(int position)
    {
        if (position < 0 || position > _buffer.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(position),
                $"Position {position} is outside valid range [0, {_buffer.Length}].");
        }

        _position = position;
    }

    public void Advance(int count)
    {
        if (count < 0 || count > Remaining)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count),
                $"Cannot advance by {count} bytes with only {Remaining} bytes remaining.");
        }

        _position += count;
    }

    public void Rewind(int count)
    {
        if (count < 0 || count > _position)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count),
                $"Cannot rewind by {count} bytes from position {_position}.");
        }

        _position -= count;
    }

    public ReadOnlySpan<byte> Slice(int length)
    {
        EnsureAvailable(length);
        ReadOnlySpan<byte> result = _buffer.Slice(_position, length);
        _position += length;
        return result;
    }

    public bool TrySlice(int length, out ReadOnlySpan<byte> slice)
    {
        if (length < 0 || length > Remaining)
        {
            slice = ReadOnlySpan<byte>.Empty;
            return false;
        }

        slice = _buffer.Slice(_position, length);
        _position += length;
        return true;
    }

    public ReadOnlySpan<byte> SliceRemaining()
    {
        ReadOnlySpan<byte> result = _buffer.Slice(_position);
        _position = _buffer.Length;
        return result;
    }

    public readonly bool PeekByte(out byte value)
    {
        if (IsAtEnd)
        {
            value = 0;
            return false;
        }

        value = _buffer[_position];
        return true;
    }

    public byte ReadByte()
    {
        EnsureAvailable(1);
        return _buffer[_position++];
    }

    public bool TryReadByte(out byte value)
    {
        if (Remaining < 1)
        {
            value = 0;
            return false;
        }

        value = _buffer[_position++];
        return true;
    }

    public bool ReadBoolean()
    {
        return ReadByte() != 0;
    }

    public short ReadInt16()
    {
        return BinaryPrimitives.ReadInt16LittleEndian(Slice(sizeof(short)));
    }

    public ushort ReadUInt16()
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(Slice(sizeof(ushort)));
    }

    public int ReadInt32()
    {
        return BinaryPrimitives.ReadInt32LittleEndian(Slice(sizeof(int)));
    }

    public bool TryReadInt32(out int value)
    {
        if (!TrySlice(sizeof(int), out ReadOnlySpan<byte> slice))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(slice);
        return true;
    }

    public uint ReadUInt32()
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(Slice(sizeof(uint)));
    }

    public long ReadInt64()
    {
        return BinaryPrimitives.ReadInt64LittleEndian(Slice(sizeof(long)));
    }

    public bool TryReadInt64(out long value)
    {
        if (!TrySlice(sizeof(long), out ReadOnlySpan<byte> slice))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadInt64LittleEndian(slice);
        return true;
    }

    public ulong ReadUInt64()
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(Slice(sizeof(ulong)));
    }

    public float ReadSingle()
    {
        return BinaryPrimitives.ReadSingleLittleEndian(Slice(sizeof(float)));
    }

    public double ReadDouble()
    {
        return BinaryPrimitives.ReadDoubleLittleEndian(Slice(sizeof(double)));
    }

    public ulong ReadVarUInt64()
    {
        ulong result = 0;
        int shift = 0;

        while (true)
        {
            byte current = ReadByte();
            if (shift == 63 && current > 1)
            {
                throw new FormatException("Varint exceeds 64-bit unsigned integer range.");
            }

            result |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new FormatException("Varint is malformed or exceeds maximum length.");
            }
        }
    }

    public bool TryReadVarUInt64(out ulong value)
    {
        int start = _position;
        ulong result = 0;
        int shift = 0;

        while (Remaining > 0)
        {
            byte current = _buffer[_position++];
            if (shift == 63 && current > 1)
            {
                _position = start;
                value = 0;
                return false;
            }

            result |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                value = result;
                return true;
            }

            shift += 7;
            if (shift > 63)
            {
                _position = start;
                value = 0;
                return false;
            }
        }

        _position = start;
        value = 0;
        return false;
    }

    public long ReadVarInt64()
    {
        ulong raw = ReadVarUInt64();
        return (long)(raw >> 1) ^ -(long)(raw & 1);
    }

    public ReadOnlySpan<byte> ReadLengthPrefixedBytes()
    {
        ulong rawLength = ReadVarUInt64();
        if (rawLength > int.MaxValue)
        {
            throw new FormatException($"Length-prefixed slice size {rawLength} exceeds maximum supported length.");
        }

        return Slice((int)rawLength);
    }

    public string ReadLengthPrefixedString()
    {
        ReadOnlySpan<byte> utf8 = ReadLengthPrefixedBytes();
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    public ReadOnlySpan<byte> ReadNullTerminatedBytes()
    {
        return ReadUntil(0x00, consumeDelimiter: true);
    }

    public ReadOnlySpan<byte> ReadUntil(byte delimiter, bool consumeDelimiter = true)
    {
        ReadOnlySpan<byte> remaining = _buffer.Slice(_position);
        int index = remaining.IndexOf(delimiter);
        if (index < 0)
        {
            throw new FormatException($"Delimiter byte 0x{delimiter:X2} was not found before end of buffer.");
        }

        ReadOnlySpan<byte> result = remaining.Slice(0, index);
        _position += consumeDelimiter ? index + 1 : index;
        return result;
    }

    private readonly void EnsureAvailable(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Requested byte count cannot be negative.");
        }

        if (count > Remaining)
        {
            throw new InvalidOperationException(
                $"Unexpected end of buffer: requested {count} bytes with only {Remaining} bytes remaining.");
        }
    }
}
