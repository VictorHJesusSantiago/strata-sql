using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Strata.Core.Index.Probabilistic;

public sealed class BloomFilterIndexGuard
{
    private readonly ulong[] _bits;
    private readonly int _bitCount;
    private readonly int _hashCount;
    private long _insertedCount;
    private long _lookupCount;
    private long _definiteMissCount;

    public BloomFilterIndexGuard(int bitCount, int hashCount)
    {
        if (bitCount < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(bitCount), "Bit count must be at least 64.");
        }

        if (hashCount < 1 || hashCount > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(hashCount), "Hash count must be between 1 and 32.");
        }

        _bitCount = bitCount;
        _hashCount = hashCount;
        int wordCount = (bitCount + 63) / 64;
        _bits = new ulong[wordCount];
    }

    public static BloomFilterIndexGuard CreateOptimal(int expectedInsertions, double falsePositiveRate)
    {
        if (expectedInsertions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedInsertions), "Expected insertions must be at least 1.");
        }

        if (double.IsNaN(falsePositiveRate) || falsePositiveRate <= 0.0 || falsePositiveRate >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(falsePositiveRate), "False positive rate must be strictly between 0 and 1.");
        }

        double ln2 = Math.Log(2.0);
        double optimalBits = -expectedInsertions * Math.Log(falsePositiveRate) / (ln2 * ln2);
        int bitCount = Math.Max(64, (int)Math.Ceiling(optimalBits));
        int hashCount = Math.Clamp((int)Math.Round((bitCount / (double)expectedInsertions) * ln2), 1, 32);
        return new BloomFilterIndexGuard(bitCount, hashCount);
    }

    public int BitCount => _bitCount;

    public int HashCount => _hashCount;

    public long InsertedCount => _insertedCount;

    public long LookupCount => _lookupCount;

    public long DefiniteMissCount => _definiteMissCount;

    public long PossibleHitCount => _lookupCount - _definiteMissCount;

    public double MissRate => _lookupCount == 0 ? 0.0 : (double)_definiteMissCount / _lookupCount;

    public int SetBitCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _bits.Length; i++)
            {
                total += BitOperations.PopCount(_bits[i]);
            }

            return total;
        }
    }

    public double EstimatedFillRatio => (double)SetBitCount / _bitCount;

    public void Add(ReadOnlySpan<byte> key)
    {
        (ulong h1, ulong h2) = ComputeHashes(key);
        for (int i = 0; i < _hashCount; i++)
        {
            int bitIndex = ComputeBitIndex(h1, h2, i);
            int wordIndex = bitIndex >> 6;
            ulong mask = 1UL << (bitIndex & 63);
            _bits[wordIndex] |= mask;
        }

        _insertedCount++;
    }

    public void Add(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        Add(bytes);
    }

    public void Add(long key)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, key);
        Add(buffer);
    }

    public bool MayContain(ReadOnlySpan<byte> key)
    {
        _lookupCount++;
        (ulong h1, ulong h2) = ComputeHashes(key);
        for (int i = 0; i < _hashCount; i++)
        {
            int bitIndex = ComputeBitIndex(h1, h2, i);
            int wordIndex = bitIndex >> 6;
            ulong mask = 1UL << (bitIndex & 63);
            if ((_bits[wordIndex] & mask) == 0)
            {
                _definiteMissCount++;
                return false;
            }
        }

        return true;
    }

    public bool MayContain(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        return MayContain(bytes);
    }

    public bool MayContain(long key)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, key);
        return MayContain(buffer);
    }

    public void MergeFrom(BloomFilterIndexGuard other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_bitCount != other._bitCount || _hashCount != other._hashCount)
        {
            throw new ArgumentException("Cannot merge Bloom filters with different bit counts or hash counts.", nameof(other));
        }

        for (int i = 0; i < _bits.Length; i++)
        {
            _bits[i] |= other._bits[i];
        }

        _insertedCount += other._insertedCount;
    }

    public double EstimateFalsePositiveRate()
    {
        if (_insertedCount == 0)
        {
            return 0.0;
        }

        double exponent = -(_hashCount * (double)_insertedCount) / _bitCount;
        double probabilitySingleBitSet = 1.0 - Math.Exp(exponent);
        return Math.Pow(probabilitySingleBitSet, _hashCount);
    }

    public void Clear()
    {
        Array.Clear(_bits, 0, _bits.Length);
        _insertedCount = 0;
        _lookupCount = 0;
        _definiteMissCount = 0;
    }

    public void ResetTelemetry()
    {
        _lookupCount = 0;
        _definiteMissCount = 0;
    }

    public ulong[] ExportBits()
    {
        ulong[] copy = new ulong[_bits.Length];
        Array.Copy(_bits, copy, _bits.Length);
        return copy;
    }

    public static BloomFilterIndexGuard FromSnapshot(int bitCount, int hashCount, long insertedCount, ulong[] bits)
    {
        ArgumentNullException.ThrowIfNull(bits);
        if (insertedCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(insertedCount), "Inserted count cannot be negative.");
        }

        BloomFilterIndexGuard guard = new BloomFilterIndexGuard(bitCount, hashCount);
        if (bits.Length != guard._bits.Length)
        {
            throw new ArgumentException($"Expected {guard._bits.Length} ulong words but received {bits.Length}.", nameof(bits));
        }

        Array.Copy(bits, guard._bits, bits.Length);
        guard._insertedCount = insertedCount;
        return guard;
    }

    private int ComputeBitIndex(ulong h1, ulong h2, int iteration)
    {
        ulong combined = unchecked(h1 + ((ulong)iteration * h2));
        return (int)(combined % (ulong)_bitCount);
    }

    private static (ulong H1, ulong H2) ComputeHashes(ReadOnlySpan<byte> data)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        ulong hash1 = fnvOffset;
        for (int i = 0; i < data.Length; i++)
        {
            hash1 ^= data[i];
            hash1 = unchecked(hash1 * fnvPrime);
        }

        ulong hash2 = SplitMix64(hash1 ^ (ulong)data.Length ^ 0x9E3779B97F4A7C15UL);
        if (hash2 == 0)
        {
            hash2 = 0x517CC1B727220A95UL;
        }

        return (hash1, hash2);
    }

    private static ulong SplitMix64(ulong value)
    {
        ulong z = unchecked(value + 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }
}
