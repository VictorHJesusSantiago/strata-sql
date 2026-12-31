using System;
using System.Numerics;

namespace Strata.Core.Index.Bitmap;

public sealed class CardinalityEstimatorBitmap
{
    public const int MinBitCount = 64;
    public const int MaxBitCount = 1 << 20;

    private readonly ulong[] _words;
    private readonly int _bitCount;
    private int _setBits;

    public CardinalityEstimatorBitmap(int bitCount = 4096)
    {
        if (bitCount < MinBitCount || bitCount > MaxBitCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitCount),
                bitCount,
                $"Bit count must be between {MinBitCount} and {MaxBitCount}.");
        }
        if ((bitCount & (bitCount - 1)) != 0)
        {
            throw new ArgumentException("Bit count must be a power of two.", nameof(bitCount));
        }

        _bitCount = bitCount;
        _words = new ulong[bitCount / 64];
        _setBits = 0;
    }

    private CardinalityEstimatorBitmap(int bitCount, ulong[] words, int setBits)
    {
        _bitCount = bitCount;
        _words = words;
        _setBits = setBits;
    }

    public int BitCount => _bitCount;

    public int SetBitCount => _setBits;

    public int ZeroBitCount => _bitCount - _setBits;

    public double SaturationRatio => (double)_setBits / _bitCount;

    public bool IsSaturated => _setBits == _bitCount;

    public void Add(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ulong hash = ComputeHash(value);
        SetBitForHash(hash);
    }

    public void Add(long value)
    {
        ulong hash = Mix64(unchecked((ulong)value));
        SetBitForHash(hash);
    }

    public void Reset()
    {
        Array.Clear(_words, 0, _words.Length);
        _setBits = 0;
    }

    public void Merge(CardinalityEstimatorBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_bitCount != other._bitCount)
        {
            throw new ArgumentException("Cannot merge estimators with different bit counts.", nameof(other));
        }

        int count = 0;
        for (int i = 0; i < _words.Length; i++)
        {
            ulong merged = _words[i] | other._words[i];
            _words[i] = merged;
            count += BitOperations.PopCount(merged);
        }
        _setBits = count;
    }

    public CardinalityEstimatorBitmap Clone()
    {
        var copy = new ulong[_words.Length];
        Array.Copy(_words, copy, _words.Length);
        return new CardinalityEstimatorBitmap(_bitCount, copy, _setBits);
    }

    public long EstimateDistinctCount()
    {
        if (_setBits == 0)
        {
            return 0;
        }

        int zeroBits = ZeroBitCount;
        if (zeroBits == 0)
        {
            return (long)Math.Round(_bitCount * Math.Log(_bitCount));
        }

        double estimate = _bitCount * Math.Log((double)_bitCount / zeroBits);
        return Math.Max(1L, (long)Math.Round(estimate));
    }

    public long EstimateOverlap(CardinalityEstimatorBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_bitCount != other._bitCount)
        {
            throw new ArgumentException("Cannot estimate overlap for estimators with different bit counts.", nameof(other));
        }

        long left = EstimateDistinctCount();
        long right = other.EstimateDistinctCount();
        CardinalityEstimatorBitmap union = Clone();
        union.Merge(other);
        long unionCount = union.EstimateDistinctCount();
        return Math.Max(0L, left + right - unionCount);
    }

    public double EstimateJaccardSimilarity(CardinalityEstimatorBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_bitCount != other._bitCount)
        {
            throw new ArgumentException("Cannot compute similarity for estimators with different bit counts.", nameof(other));
        }

        CardinalityEstimatorBitmap union = Clone();
        union.Merge(other);
        long unionCount = union.EstimateDistinctCount();
        if (unionCount == 0)
        {
            return 0.0;
        }

        long overlap = EstimateOverlap(other);
        return Math.Clamp((double)overlap / unionCount, 0.0, 1.0);
    }

    public double EstimateSelectivity(long totalRows)
    {
        if (totalRows <= 0)
        {
            return 0.0;
        }
        return Math.Clamp((double)EstimateDistinctCount() / totalRows, 0.0, 1.0);
    }

    public byte[] Serialize()
    {
        var buffer = new byte[sizeof(int) + _words.Length * sizeof(ulong)];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, sizeof(int)), _bitCount);
        System.Buffer.BlockCopy(_words, 0, buffer, sizeof(int), _words.Length * sizeof(ulong));
        return buffer;
    }

    public static CardinalityEstimatorBitmap Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < sizeof(int))
        {
            throw new ArgumentException("Serialized estimator buffer is too short.", nameof(data));
        }

        int bitCount = BitConverter.ToInt32(data, 0);
        if (bitCount < MinBitCount || bitCount > MaxBitCount || (bitCount & (bitCount - 1)) != 0)
        {
            throw new ArgumentException($"Invalid serialized bit count: {bitCount}.", nameof(data));
        }

        int expectedBytes = sizeof(int) + (bitCount / 64) * sizeof(ulong);
        if (data.Length != expectedBytes)
        {
            throw new ArgumentException("Serialized estimator buffer length does not match bit count.", nameof(data));
        }

        var words = new ulong[bitCount / 64];
        System.Buffer.BlockCopy(data, sizeof(int), words, 0, words.Length * sizeof(ulong));
        int setBits = 0;
        for (int i = 0; i < words.Length; i++)
        {
            setBits += BitOperations.PopCount(words[i]);
        }
        return new CardinalityEstimatorBitmap(bitCount, words, setBits);
    }

    public static double ComputeSelectivity(RoaringBitmapLite bitmap, long totalRows)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (totalRows <= 0)
        {
            return 0.0;
        }
        return Math.Clamp((double)bitmap.Cardinality / totalRows, 0.0, 1.0);
    }

    public static double ComputeDensity(RoaringBitmapLite bitmap, long minRowId, long maxRowId)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (maxRowId < minRowId)
        {
            throw new ArgumentException("maxRowId must be greater than or equal to minRowId.");
        }
        long span = maxRowId - minRowId + 1;
        return Math.Clamp((double)bitmap.Cardinality / span, 0.0, 1.0);
    }

    public static int GetRecommendedBitCount(long expectedDistinct, double targetErrorRate = 0.02)
    {
        if (expectedDistinct <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedDistinct), expectedDistinct, "Expected distinct count must be positive.");
        }
        if (targetErrorRate <= 0.0 || targetErrorRate >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetErrorRate), targetErrorRate, "Target error rate must be in (0, 1).");
        }

        double needed = expectedDistinct / Math.Max(0.01, targetErrorRate * 12.0);
        int size = MinBitCount;
        while (size < MaxBitCount && size < needed)
        {
            size <<= 1;
        }
        return size;
    }

    private void SetBitForHash(ulong hash)
    {
        int bitIndex = (int)(hash & (ulong)(_bitCount - 1));
        int wordIndex = bitIndex >> 6;
        ulong mask = 1UL << (bitIndex & 63);
        if ((_words[wordIndex] & mask) == 0)
        {
            _words[wordIndex] |= mask;
            _setBits++;
        }
    }

    private static ulong ComputeHash(string value)
    {
        const ulong FnvOffset = 14695981039346656037UL;
        const ulong FnvPrime = 1099511628211UL;
        ulong hash = FnvOffset;
        for (int i = 0; i < value.Length; i++)
        {
            hash ^= value[i];
            hash *= FnvPrime;
        }
        return Mix64(hash);
    }

    private static ulong Mix64(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }
}
