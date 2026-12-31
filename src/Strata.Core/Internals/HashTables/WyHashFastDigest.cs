using System;
using System.Buffers.Binary;
using System.Text;

namespace Strata.Core.Internals.HashTables;

public static class WyHashFastDigest
{
    private const ulong Secret0 = 0xA0761D6478BD642FUL;
    private const ulong Secret1 = 0xE7037ED1A0B428DBUL;
    private const ulong Secret2 = 0x8EBC6AF09C88C6E3UL;
    private const ulong Secret3 = 0x589965CC75374CC3UL;

    public static ulong Mum(ulong a, ulong b)
    {
        ulong high = Math.BigMul(a, b, out ulong low);
        return high ^ low;
    }

    public static (ulong S0, ulong S1, ulong S2, ulong S3) MakeSecret(ulong seed)
    {
        ulong s0 = Mum(seed ^ Secret0, Secret1);
        ulong s1 = Mum(s0 ^ Secret1, Secret2);
        ulong s2 = Mum(s1 ^ Secret2, Secret3);
        ulong s3 = Mum(s2 ^ Secret3, Secret0);
        return (s0, s1, s2, s3);
    }

    public static ulong Hash(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        seed ^= Mum(seed ^ Secret0, Secret1);
        int length = data.Length;
        ulong a;
        ulong b;

        if (length <= 16)
        {
            if (length >= 4)
            {
                a = ((ulong)ReadU32(data, 0) << 32) | ReadU32(data, (length >> 3) << 2);
                b = ((ulong)ReadU32(data, length - 4) << 32) | ReadU32(data, length - 4 - ((length >> 3) << 2));
            }
            else if (length > 0)
            {
                a = ReadK3(data);
                b = 0;
            }
            else
            {
                a = 0;
                b = 0;
            }
        }
        else
        {
            int offset = 0;
            int remaining = length;
            if (remaining > 48)
            {
                ulong see1 = seed;
                ulong see2 = seed;
                do
                {
                    seed = Mum(ReadU64(data, offset) ^ Secret1, ReadU64(data, offset + 8) ^ seed);
                    see1 = Mum(ReadU64(data, offset + 16) ^ Secret2, ReadU64(data, offset + 24) ^ see1);
                    see2 = Mum(ReadU64(data, offset + 32) ^ Secret3, ReadU64(data, offset + 40) ^ see2);
                    offset += 48;
                    remaining -= 48;
                }
                while (remaining > 48);

                seed ^= see1 ^ see2;
            }

            while (remaining > 16)
            {
                seed = Mum(ReadU64(data, offset) ^ Secret1, ReadU64(data, offset + 8) ^ seed);
                offset += 16;
                remaining -= 16;
            }

            a = ReadU64(data, length - 16);
            b = ReadU64(data, length - 8);
        }

        a ^= Secret1;
        b ^= seed;
        ulong high = Math.BigMul(a, b, out ulong low);
        return Mum(low ^ Secret0 ^ (ulong)length, high ^ Secret1);
    }

    public static ulong HashUInt64(ulong value, ulong seed = 0)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        return Hash(buffer, seed);
    }

    public static ulong HashInt64(long value, ulong seed = 0)
    {
        return HashUInt64(unchecked((ulong)value), seed);
    }

    public static ulong HashString(string text, ulong seed = 0)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= 256)
        {
            Span<byte> buffer = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, buffer);
            return Hash(buffer, seed);
        }

        return Hash(Encoding.UTF8.GetBytes(text), seed);
    }

    public static ulong HashComposite(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ulong seed = 0)
    {
        ulong h1 = Hash(first, seed);
        ulong h2 = Hash(second, h1 ^ Secret2);
        return Mum(h1 ^ (ulong)first.Length, h2 ^ (ulong)second.Length ^ Secret3);
    }

    private static ulong ReadK3(ReadOnlySpan<byte> data)
    {
        return ((ulong)data[0] << 16) | ((ulong)data[data.Length >> 1] << 8) | data[data.Length - 1];
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, int offset)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    }

    private static ulong ReadU64(ReadOnlySpan<byte> data, int offset)
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
    }

    public struct DigestBuilder
    {
        private ulong _state;
        private ulong _totalLength;
        private ulong _seed;

        public DigestBuilder(ulong seed = 0)
        {
            _seed = seed;
            _state = seed ^ Mum(seed ^ Secret0, Secret1);
            _totalLength = 0;
        }

        public readonly ulong TotalLength => _totalLength;

        public void Update(ReadOnlySpan<byte> chunk)
        {
            ulong chunkHash = Hash(chunk, _state);
            _totalLength += (ulong)chunk.Length;
            _state = Mum(_state ^ chunkHash, Secret2 ^ _totalLength);
        }

        public readonly ulong FinalizeDigest()
        {
            return Mum(_state ^ _totalLength, Secret3 ^ _seed);
        }

        public void Reset(ulong seed = 0)
        {
            _seed = seed;
            _state = seed ^ Mum(seed ^ Secret0, Secret1);
            _totalLength = 0;
        }
    }
}
