using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Index.Probabilistic;

public sealed class CountingBloomFilter
{
    public const int MaxCounterValue = 15;

    private readonly byte[] _nibbles;
    private readonly int _bucketCount;
    private readonly int _hashCount;
    private readonly HashSet<int> _saturatedBuckets;
    private long _activeItemCount;
    private long _overflowCount;

    public CountingBloomFilter(int bucketCount, int hashCount)
    {
        if (bucketCount < 32)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketCount), "Bucket count must be at least 32.");
        }

        if (hashCount < 1 || hashCount > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(hashCount), "Hash count must be between 1 and 32.");
        }

        _bucketCount = bucketCount;
        _hashCount = hashCount;
        _nibbles = new byte[(bucketCount + 1) / 2];
        _saturatedBuckets = new HashSet<int>();
    }

    public static CountingBloomFilter CreateOptimal(int expectedInsertions, double falsePositiveRate)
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
        int bucketCount = Math.Max(32, (int)Math.Ceiling(-expectedInsertions * Math.Log(falsePositiveRate) / (ln2 * ln2)));
        int hashCount = Math.Clamp((int)Math.Round((bucketCount / (double)expectedInsertions) * ln2), 1, 32);
        return new CountingBloomFilter(bucketCount, hashCount);
    }

    public int BucketCount => _bucketCount;

    public int HashCount => _hashCount;

    public long ActiveItemCount => _activeItemCount;

    public long OverflowCount => _overflowCount;

    public int SaturatedBucketCount => _saturatedBuckets.Count;

    public void Add(ReadOnlySpan<byte> key)
    {
        (ulong h1, ulong h2) = ComputeHashes(key);
        for (int i = 0; i < _hashCount; i++)
        {
            int bucket = ComputeBucketIndex(h1, h2, i);
            int current = ReadCounter(bucket);
            if (current >= MaxCounterValue)
            {
                _overflowCount++;
                _saturatedBuckets.Add(bucket);
                continue;
            }

            int next = current + 1;
            WriteCounter(bucket, next);
            if (next == MaxCounterValue)
            {
                _saturatedBuckets.Add(bucket);
            }
        }

        _activeItemCount++;
    }

    public void Add(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Add(Encoding.UTF8.GetBytes(key));
    }

    public bool MayContain(ReadOnlySpan<byte> key)
    {
        (ulong h1, ulong h2) = ComputeHashes(key);
        for (int i = 0; i < _hashCount; i++)
        {
            int bucket = ComputeBucketIndex(h1, h2, i);
            if (ReadCounter(bucket) == 0)
            {
                return false;
            }
        }

        return true;
    }

    public bool MayContain(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return MayContain(Encoding.UTF8.GetBytes(key));
    }

    public int EstimateCount(ReadOnlySpan<byte> key)
    {
        (ulong h1, ulong h2) = ComputeHashes(key);
        int minimum = MaxCounterValue;
        for (int i = 0; i < _hashCount; i++)
        {
            int bucket = ComputeBucketIndex(h1, h2, i);
            int count = ReadCounter(bucket);
            if (count < minimum)
            {
                minimum = count;
            }

            if (minimum == 0)
            {
                return 0;
            }
        }

        return minimum;
    }

    public int EstimateCount(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return EstimateCount(Encoding.UTF8.GetBytes(key));
    }

    public bool Remove(ReadOnlySpan<byte> key)
    {
        if (!MayContain(key))
        {
            return false;
        }

        (ulong h1, ulong h2) = ComputeHashes(key);
        for (int i = 0; i < _hashCount; i++)
        {
            int bucket = ComputeBucketIndex(h1, h2, i);
            if (_saturatedBuckets.Contains(bucket))
            {
                continue;
            }

            int current = ReadCounter(bucket);
            if (current > 0)
            {
                WriteCounter(bucket, current - 1);
            }
        }

        if (_activeItemCount > 0)
        {
            _activeItemCount--;
        }

        return true;
    }

    public bool Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Remove(Encoding.UTF8.GetBytes(key));
    }

    public int GetCounter(int bucketIndex)
    {
        if (bucketIndex < 0 || bucketIndex >= _bucketCount)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketIndex), "Bucket index is out of range.");
        }

        return ReadCounter(bucketIndex);
    }

    public double EstimateFillRatio()
    {
        int nonZero = 0;
        for (int i = 0; i < _bucketCount; i++)
        {
            if (ReadCounter(i) > 0)
            {
                nonZero++;
            }
        }

        return (double)nonZero / _bucketCount;
    }

    public void MergeFrom(CountingBloomFilter other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_bucketCount != other._bucketCount || _hashCount != other._hashCount)
        {
            throw new ArgumentException("Cannot merge counting Bloom filters with different dimensions.", nameof(other));
        }

        for (int i = 0; i < _bucketCount; i++)
        {
            int sum = ReadCounter(i) + other.ReadCounter(i);
            if (sum >= MaxCounterValue)
            {
                if (sum > MaxCounterValue)
                {
                    _overflowCount++;
                }

                WriteCounter(i, MaxCounterValue);
                _saturatedBuckets.Add(i);
            }
            else
            {
                WriteCounter(i, sum);
            }
        }

        _activeItemCount += other._activeItemCount;
    }

    public ulong[] ToBloomBitmap()
    {
        int wordCount = (_bucketCount + 63) / 64;
        ulong[] bitmap = new ulong[wordCount];
        for (int i = 0; i < _bucketCount; i++)
        {
            if (ReadCounter(i) > 0)
            {
                bitmap[i >> 6] |= 1UL << (i & 63);
            }
        }

        return bitmap;
    }

    public void Clear()
    {
        Array.Clear(_nibbles, 0, _nibbles.Length);
        _saturatedBuckets.Clear();
        _activeItemCount = 0;
        _overflowCount = 0;
    }

    private int ReadCounter(int bucketIndex)
    {
        byte packed = _nibbles[bucketIndex >> 1];
        return (bucketIndex & 1) == 0 ? packed & 0x0F : (packed >> 4) & 0x0F;
    }

    private void WriteCounter(int bucketIndex, int value)
    {
        int byteIndex = bucketIndex >> 1;
        byte packed = _nibbles[byteIndex];
        if ((bucketIndex & 1) == 0)
        {
            _nibbles[byteIndex] = (byte)((packed & 0xF0) | (value & 0x0F));
        }
        else
        {
            _nibbles[byteIndex] = (byte)((packed & 0x0F) | ((value & 0x0F) << 4));
        }
    }

    private int ComputeBucketIndex(ulong h1, ulong h2, int iteration)
    {
        ulong combined = unchecked(h1 + ((ulong)iteration * h2));
        return (int)(combined % (ulong)_bucketCount);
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

        ulong z = unchecked(hash1 ^ (ulong)data.Length);
        z = unchecked((z + 0x9E3779B97F4A7C15UL));
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        ulong hash2 = z ^ (z >> 31);
        if (hash2 == 0)
        {
            hash2 = 0xD6E8FEB86659FD93UL;
        }

        return (hash1, hash2);
    }
}
