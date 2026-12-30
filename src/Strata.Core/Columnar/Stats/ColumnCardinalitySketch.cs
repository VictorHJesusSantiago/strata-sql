using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Strata.Core.Columnar.Stats
{
    public enum ColumnEncodingRecommendation
    {
        RunLength,
        Dictionary,
        Plain
    }

    public sealed class ColumnCardinalitySketch
    {
        private readonly byte[] _registers;
        private readonly double _alpha;

        public ColumnCardinalitySketch(int precision = 10)
        {
            if (precision < 4 || precision > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(precision), "HLL precision must be between 4 and 16.");
            }

            Precision = precision;
            RegisterCount = 1 << precision;
            _registers = new byte[RegisterCount];
            _alpha = ComputeAlpha(RegisterCount);
        }

        public int Precision { get; }
        public int RegisterCount { get; }
        public long ObservedValues { get; private set; }

        public void Add(string? value)
        {
            if (value is null)
            {
                return;
            }
            AddBytes(Encoding.UTF8.GetBytes(value));
        }

        public void Add(long value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            AddBytes(buffer);
        }

        public void AddBytes(ReadOnlySpan<byte> data)
        {
            ulong hash = ComputeHash64(data);
            int registerIndex = (int)(hash >> (64 - Precision));
            ulong remaining = (hash << Precision) | (1UL << (Precision - 1));
            byte rank = (byte)(BitOperations.LeadingZeroCount(remaining) + 1);

            if (rank > _registers[registerIndex])
            {
                _registers[registerIndex] = rank;
            }
            ObservedValues++;
        }

        public long EstimateCardinality()
        {
            double harmonicSum = 0.0;
            int zeroRegisters = 0;

            for (int i = 0; i < _registers.Length; i++)
            {
                byte r = _registers[i];
                if (r == 0)
                {
                    zeroRegisters++;
                }
                harmonicSum += Math.Pow(2.0, -r);
            }

            if (zeroRegisters == _registers.Length)
            {
                return 0;
            }

            double rawEstimate = _alpha * RegisterCount * RegisterCount / harmonicSum;
            if (rawEstimate <= 2.5 * RegisterCount && zeroRegisters > 0)
            {
                double linearCount = RegisterCount * Math.Log((double)RegisterCount / zeroRegisters);
                return (long)Math.Round(linearCount);
            }

            return (long)Math.Round(rawEstimate);
        }

        public void Merge(ColumnCardinalitySketch other)
        {
            ArgumentNullException.ThrowIfNull(other);
            EnsureCompatible(other);

            for (int i = 0; i < _registers.Length; i++)
            {
                if (other._registers[i] > _registers[i])
                {
                    _registers[i] = other._registers[i];
                }
            }
            ObservedValues += other.ObservedValues;
        }

        public ColumnCardinalitySketch Clone()
        {
            var copy = new ColumnCardinalitySketch(Precision);
            Array.Copy(_registers, copy._registers, _registers.Length);
            copy.ObservedValues = ObservedValues;
            return copy;
        }

        public long EstimateOverlapCardinality(ColumnCardinalitySketch other)
        {
            ArgumentNullException.ThrowIfNull(other);
            EnsureCompatible(other);

            long cardA = EstimateCardinality();
            long cardB = other.EstimateCardinality();
            if (cardA == 0 || cardB == 0)
            {
                return 0;
            }

            ColumnCardinalitySketch union = Clone();
            union.Merge(other);
            long cardUnion = union.EstimateCardinality();
            long overlap = cardA + cardB - cardUnion;
            return overlap < 0 ? 0 : overlap;
        }

        public double EstimateJaccardSimilarity(ColumnCardinalitySketch other)
        {
            ArgumentNullException.ThrowIfNull(other);
            EnsureCompatible(other);

            ColumnCardinalitySketch union = Clone();
            union.Merge(other);
            long cardUnion = union.EstimateCardinality();
            if (cardUnion == 0)
            {
                return 1.0;
            }

            long overlap = EstimateOverlapCardinality(other);
            return Math.Clamp((double)overlap / cardUnion, 0.0, 1.0);
        }

        public double GetRelativeStandardError()
        {
            return 1.04 / Math.Sqrt(RegisterCount);
        }

        public int GetRegisterFillCount()
        {
            int filled = 0;
            for (int i = 0; i < _registers.Length; i++)
            {
                if (_registers[i] > 0)
                {
                    filled++;
                }
            }
            return filled;
        }

        public void Reset()
        {
            Array.Clear(_registers, 0, _registers.Length);
            ObservedValues = 0;
        }

        public ColumnEncodingRecommendation RecommendEncoding(long totalRowCount)
        {
            if (totalRowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalRowCount), "Total row count must be non-negative.");
            }
            if (totalRowCount == 0)
            {
                return ColumnEncodingRecommendation.Plain;
            }

            long ndv = EstimateCardinality();
            double ratio = (double)ndv / totalRowCount;
            if (ndv <= 4 || ratio <= 0.01)
            {
                return ColumnEncodingRecommendation.RunLength;
            }
            if (ndv <= 65536 && ratio <= 0.35)
            {
                return ColumnEncodingRecommendation.Dictionary;
            }
            return ColumnEncodingRecommendation.Plain;
        }

        private void EnsureCompatible(ColumnCardinalitySketch other)
        {
            if (Precision != other.Precision)
            {
                throw new InvalidOperationException($"Cannot combine sketches with mismatched precision ({Precision} vs {other.Precision}).");
            }
        }

        private static double ComputeAlpha(int registerCount)
        {
            return registerCount switch
            {
                16 => 0.673,
                32 => 0.697,
                64 => 0.709,
                _ => 0.7213 / (1.0 + 1.079 / registerCount)
            };
        }

        private static ulong ComputeHash64(ReadOnlySpan<byte> data)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= fnvPrime;
            }

            hash ^= hash >> 30;
            hash *= 0xBF58476D1CE4E5B9UL;
            hash ^= hash >> 27;
            hash *= 0x94D049BB133111EBUL;
            hash ^= hash >> 31;
            return hash;
        }
    }
}
