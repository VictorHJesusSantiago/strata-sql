using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Strata.Core.Internals.HashTables;

public readonly record struct MurmurHash128(ulong Low, ulong High);

public static class Murmur3Hash64Mixer
{
    private const ulong C1 = 0x87C37B91114253D5UL;
    private const ulong C2 = 0x4CF5AD432745937FUL;
    private const ulong MixM1 = 0xFF51AFD7ED558CCDUL;
    private const ulong MixM2 = 0xC4CEB9FE1A85EC53UL;
    private const ulong InvM1 = 0x4F74430C22A54005UL;
    private const ulong InvM2 = 0x9CB4B2F8129337DBUL;

    public static ulong Fmix64(ulong k)
    {
        k ^= k >> 33;
        k *= MixM1;
        k ^= k >> 33;
        k *= MixM2;
        k ^= k >> 33;
        return k;
    }

    public static ulong Unmix64(ulong k)
    {
        k ^= k >> 33;
        k *= InvM2;
        k ^= k >> 33;
        k *= InvM1;
        k ^= k >> 33;
        return k;
    }

    public static ulong MixUInt64(ulong value, ulong seed = 0)
    {
        return Fmix64(value ^ Fmix64(seed + C1));
    }

    public static ulong MixInt64(long value, ulong seed = 0)
    {
        return MixUInt64(unchecked((ulong)value), seed);
    }

    public static ulong MixPair(ulong first, ulong second, ulong seed = 0)
    {
        ulong h1 = seed ^ (first * C1);
        h1 = BitOperations.RotateLeft(h1, 31) * C2;
        ulong h2 = (seed + second) * C2;
        h2 = BitOperations.RotateLeft(h2, 33) * C1;
        return Fmix64(h1 ^ h2);
    }

    public static ulong Combine(ulong h1, ulong h2)
    {
        ulong combined = h1 ^ (h2 + 0x9E3779B97F4A7C15UL + (h1 << 6) + (h1 >> 2));
        return Fmix64(combined);
    }

    public static ulong ComputeHash64(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        MurmurHash128 h = ComputeHash128(data, seed);
        return h.Low ^ h.High;
    }

    public static MurmurHash128 ComputeHash128(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        ulong h1 = seed;
        ulong h2 = seed;
        int length = data.Length;
        int blockCount = length / 16;

        for (int i = 0; i < blockCount; i++)
        {
            ReadOnlySpan<byte> block = data.Slice(i * 16, 16);
            ulong k1 = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(0, 8));
            ulong k2 = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(8, 8));

            k1 *= C1;
            k1 = BitOperations.RotateLeft(k1, 31);
            k1 *= C2;
            h1 ^= k1;

            h1 = BitOperations.RotateLeft(h1, 27);
            h1 += h2;
            h1 = (h1 * 5) + 0x52DCE729UL;

            k2 *= C2;
            k2 = BitOperations.RotateLeft(k2, 33);
            k2 *= C1;
            h2 ^= k2;

            h2 = BitOperations.RotateLeft(h2, 31);
            h2 += h1;
            h2 = (h2 * 5) + 0x38495AB5UL;
        }

        ReadOnlySpan<byte> tail = data.Slice(blockCount * 16);
        ulong tk1 = 0;
        ulong tk2 = 0;

        switch (tail.Length)
        {
            case 15: tk2 ^= (ulong)tail[14] << 48; goto case 14;
            case 14: tk2 ^= (ulong)tail[13] << 40; goto case 13;
            case 13: tk2 ^= (ulong)tail[12] << 32; goto case 12;
            case 12: tk2 ^= (ulong)tail[11] << 24; goto case 11;
            case 11: tk2 ^= (ulong)tail[10] << 16; goto case 10;
            case 10: tk2 ^= (ulong)tail[9] << 8; goto case 9;
            case 9:
                tk2 ^= tail[8];
                tk2 *= C2;
                tk2 = BitOperations.RotateLeft(tk2, 33);
                tk2 *= C1;
                h2 ^= tk2;
                goto case 8;
            case 8: tk1 ^= (ulong)tail[7] << 56; goto case 7;
            case 7: tk1 ^= (ulong)tail[6] << 48; goto case 6;
            case 6: tk1 ^= (ulong)tail[5] << 40; goto case 5;
            case 5: tk1 ^= (ulong)tail[4] << 32; goto case 4;
            case 4: tk1 ^= (ulong)tail[3] << 24; goto case 3;
            case 3: tk1 ^= (ulong)tail[2] << 16; goto case 2;
            case 2: tk1 ^= (ulong)tail[1] << 8; goto case 1;
            case 1:
                tk1 ^= tail[0];
                tk1 *= C1;
                tk1 = BitOperations.RotateLeft(tk1, 31);
                tk1 *= C2;
                h1 ^= tk1;
                break;
        }

        h1 ^= (ulong)length;
        h2 ^= (ulong)length;

        h1 += h2;
        h2 += h1;

        h1 = Fmix64(h1);
        h2 = Fmix64(h2);

        h1 += h2;
        h2 += h1;

        return new MurmurHash128(h1, h2);
    }

    public static ulong ComputeStringHash64(string text, ulong seed = 0)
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
            return ComputeHash64(buffer, seed);
        }

        byte[] rented = Encoding.UTF8.GetBytes(text);
        return ComputeHash64(rented, seed);
    }

    public static void ComputeBatchHashes(
        ReadOnlySpan<ulong> values,
        Span<ulong> destination,
        ulong seed = 0)
    {
        if (destination.Length < values.Length)
        {
            throw new ArgumentException("Destination span must be at least as large as values span.", nameof(destination));
        }

        ulong seedMix = Fmix64(seed + C1);
        for (int i = 0; i < values.Length; i++)
        {
            destination[i] = Fmix64(values[i] ^ seedMix);
        }
    }
}
