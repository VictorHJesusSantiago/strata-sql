using System;
using System.Numerics;
using System.Text;

namespace Strata.Core.Analytics.Sketches
{
    public sealed class BloomJoinCardinalitySketch
    {
        private readonly ulong[] _bits;
        private long _insertedCount;

        public BloomJoinCardinalitySketch(long bitCount, int hashCount)
        {
            if (bitCount < 64)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(bitCount),
                    bitCount,
                    "Bit count must be at least 64.");
            }

            if (hashCount < 1 || hashCount > 32)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(hashCount),
                    hashCount,
                    "Hash count must be between 1 and 32.");
            }

            BitCount = bitCount;
            HashCount = hashCount;
            int words = (int)((bitCount + 63) / 64);
            _bits = new ulong[words];
        }

        private BloomJoinCardinalitySketch(long bitCount, int hashCount, ulong[] bits, long insertedCount)
        {
            BitCount = bitCount;
            HashCount = hashCount;
            _bits = bits;
            _insertedCount = insertedCount;
        }

        public long BitCount { get; }

        public int HashCount { get; }

        public long InsertedCount => _insertedCount;

        public long SetBitCount => CountSetBits(_bits);

        public double FillRatio => (double)SetBitCount / BitCount;

        public static BloomJoinCardinalitySketch CreateForCapacity(
            long expectedElements,
            double falsePositiveRate = 0.01)
        {
            if (expectedElements < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(expectedElements),
                    expectedElements,
                    "Expected elements must be at least 1.");
            }

            if (!double.IsFinite(falsePositiveRate) || falsePositiveRate <= 0.0 || falsePositiveRate >= 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(falsePositiveRate),
                    falsePositiveRate,
                    "False positive rate must be strictly between 0 and 1.");
            }

            double ln2 = Math.Log(2.0);
            double bits = -(expectedElements * Math.Log(falsePositiveRate)) / (ln2 * ln2);
            long bitCount = Math.Max(64L, (long)Math.Ceiling(bits));
            int hashCount = Math.Clamp((int)Math.Round((bitCount / (double)expectedElements) * ln2), 1, 32);
            return new BloomJoinCardinalitySketch(bitCount, hashCount);
        }

        public void AddKey(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            byte[] utf8 = Encoding.UTF8.GetBytes(key);
            AddKey(utf8.AsSpan());
        }

        public void AddKey(long key)
        {
            Span<byte> buffer = stackalloc byte[sizeof(long)];
            BitConverter.TryWriteBytes(buffer, key);
            AddKey(buffer);
        }

        public void AddKey(ReadOnlySpan<byte> key)
        {
            (ulong h1, ulong h2) = ComputeHashes(key);
            for (int i = 0; i < HashCount; i++)
            {
                long bitIndex = ComputeBitIndex(h1, h2, i);
                SetBit(bitIndex);
            }

            _insertedCount++;
        }

        public bool MightContain(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            byte[] utf8 = Encoding.UTF8.GetBytes(key);
            return MightContain(utf8.AsSpan());
        }

        public bool MightContain(long key)
        {
            Span<byte> buffer = stackalloc byte[sizeof(long)];
            BitConverter.TryWriteBytes(buffer, key);
            return MightContain(buffer);
        }

        public bool MightContain(ReadOnlySpan<byte> key)
        {
            (ulong h1, ulong h2) = ComputeHashes(key);
            for (int i = 0; i < HashCount; i++)
            {
                long bitIndex = ComputeBitIndex(h1, h2, i);
                if (!GetBit(bitIndex))
                {
                    return false;
                }
            }

            return true;
        }

        public double EstimateFalsePositiveRate()
        {
            double ratio = FillRatio;
            return Math.Pow(ratio, HashCount);
        }

        public long EstimateDistinctCount()
        {
            return EstimateCardinalityFromBits(SetBitCount, BitCount, HashCount);
        }

        public long EstimateInnerJoinCardinality(BloomJoinCardinalitySketch other)
        {
            ValidateCompatible(other);
            long leftDistinct = EstimateDistinctCount();
            long rightDistinct = other.EstimateDistinctCount();

            long unionBits = 0;
            for (int i = 0; i < _bits.Length; i++)
            {
                unionBits += BitOperations.PopCount(_bits[i] | other._bits[i]);
            }

            long unionDistinct = EstimateCardinalityFromBits(unionBits, BitCount, HashCount);
            long intersection = leftDistinct + rightDistinct - unionDistinct;
            return Math.Max(0L, Math.Min(intersection, Math.Min(leftDistinct, rightDistinct)));
        }

        public double EstimateJoinSelectivity(BloomJoinCardinalitySketch probeSide)
        {
            ValidateCompatible(probeSide);
            long probeCardinality = probeSide.EstimateDistinctCount();
            if (probeCardinality == 0)
            {
                return 0.0;
            }

            long joinCardinality = EstimateInnerJoinCardinality(probeSide);
            return Math.Clamp((double)joinCardinality / probeCardinality, 0.0, 1.0);
        }

        public BloomJoinCardinalitySketch Union(BloomJoinCardinalitySketch other)
        {
            ValidateCompatible(other);
            ulong[] combined = new ulong[_bits.Length];
            for (int i = 0; i < _bits.Length; i++)
            {
                combined[i] = _bits[i] | other._bits[i];
            }

            return new BloomJoinCardinalitySketch(BitCount, HashCount, combined, _insertedCount + other._insertedCount);
        }

        public BloomJoinCardinalitySketch Intersect(BloomJoinCardinalitySketch other)
        {
            ValidateCompatible(other);
            ulong[] combined = new ulong[_bits.Length];
            for (int i = 0; i < _bits.Length; i++)
            {
                combined[i] = _bits[i] & other._bits[i];
            }

            return new BloomJoinCardinalitySketch(BitCount, HashCount, combined, 0L);
        }

        public void Merge(BloomJoinCardinalitySketch other)
        {
            ValidateCompatible(other);
            for (int i = 0; i < _bits.Length; i++)
            {
                _bits[i] |= other._bits[i];
            }

            _insertedCount += other._insertedCount;
        }

        public void Reset()
        {
            Array.Clear(_bits, 0, _bits.Length);
            _insertedCount = 0;
        }

        public BloomJoinCardinalitySketch Clone()
        {
            ulong[] copy = new ulong[_bits.Length];
            System.Buffer.BlockCopy(_bits, 0, copy, 0, sizeof(ulong) * _bits.Length);
            return new BloomJoinCardinalitySketch(BitCount, HashCount, copy, _insertedCount);
        }

        private void SetBit(long bitIndex)
        {
            int word = (int)(bitIndex >> 6);
            int offset = (int)(bitIndex & 63);
            _bits[word] |= 1UL << offset;
        }

        private bool GetBit(long bitIndex)
        {
            int word = (int)(bitIndex >> 6);
            int offset = (int)(bitIndex & 63);
            return (_bits[word] & (1UL << offset)) != 0;
        }

        private long ComputeBitIndex(ulong h1, ulong h2, int i)
        {
            unchecked
            {
                ulong combined = h1 + ((ulong)i * h2);
                return (long)(combined % (ulong)BitCount);
            }
        }

        private void ValidateCompatible(BloomJoinCardinalitySketch other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.BitCount != BitCount || other.HashCount != HashCount)
            {
                throw new ArgumentException(
                    $"Cannot combine Bloom sketches with mismatched shape ({BitCount}/{HashCount} vs {other.BitCount}/{other.HashCount}).",
                    nameof(other));
            }
        }

        private static long EstimateCardinalityFromBits(long setBits, long bitCount, int hashCount)
        {
            if (setBits <= 0)
            {
                return 0L;
            }

            if (setBits >= bitCount)
            {
                return long.MaxValue;
            }

            double estimate = -(bitCount / (double)hashCount) * Math.Log(1.0 - ((double)setBits / bitCount));
            return Math.Max(0L, (long)Math.Round(estimate, MidpointRounding.AwayFromZero));
        }

        private static long CountSetBits(ulong[] bits)
        {
            long total = 0;
            for (int i = 0; i < bits.Length; i++)
            {
                total += BitOperations.PopCount(bits[i]);
            }

            return total;
        }

        private static (ulong H1, ulong H2) ComputeHashes(ReadOnlySpan<byte> data)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= fnvPrime;
            }

            ulong h1 = SplitMix64(hash ^ (ulong)data.Length);
            ulong h2 = SplitMix64(h1 ^ 0xA0761D6478BD642FUL) | 1UL;
            return (h1, h2);
        }

        private static ulong SplitMix64(ulong x)
        {
            unchecked
            {
                x += 0x9E3779B97F4A7C15UL;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                return x ^ (x >> 31);
            }
        }
    }
}
