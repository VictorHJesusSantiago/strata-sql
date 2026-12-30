using System;
using System.Numerics;
using System.Text;

namespace Strata.Core.Analytics.Sketches
{
    public sealed class HyperLogLogCardinality
    {
        public const int MinPrecision = 4;
        public const int MaxPrecision = 18;
        public const int DefaultPrecision = 12;

        private readonly byte[] _registers;
        private readonly double _alphaM;
        private readonly int _shift;
        private long _observedCount;

        public HyperLogLogCardinality(int precision = DefaultPrecision)
        {
            if (precision < MinPrecision || precision > MaxPrecision)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(precision),
                    precision,
                    $"Precision must be between {MinPrecision} and {MaxPrecision}.");
            }

            Precision = precision;
            RegisterCount = 1 << precision;
            _shift = 64 - precision;
            _registers = new byte[RegisterCount];
            _alphaM = ComputeAlpha(RegisterCount);
        }

        private HyperLogLogCardinality(int precision, byte[] registers, long observedCount)
        {
            Precision = precision;
            RegisterCount = 1 << precision;
            _shift = 64 - precision;
            _registers = registers;
            _alphaM = ComputeAlpha(RegisterCount);
            _observedCount = observedCount;
        }

        public int Precision { get; }

        public int RegisterCount { get; }

        public long ObservedCount => _observedCount;

        public void Add(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            Add(utf8.AsSpan());
        }

        public void Add(ReadOnlySpan<byte> value)
        {
            ulong hash = HashBytes(value);
            AddHash(hash);
        }

        public void AddInt64(long value)
        {
            ulong mixed = SplitMix64(unchecked((ulong)value));
            AddHash(mixed);
        }

        public void AddHash(ulong hash)
        {
            int index = (int)(hash >> _shift);
            ulong remaining = (hash << Precision) | (1UL << (Precision - 1));
            int leadingZeros = BitOperations.LeadingZeroCount(remaining);
            byte rank = (byte)Math.Min(leadingZeros + 1, _shift + 1);

            if (rank > _registers[index])
            {
                _registers[index] = rank;
            }

            _observedCount++;
        }

        public long EstimateCardinality()
        {
            double inverseSum = 0.0;
            int zeroRegisters = 0;

            for (int i = 0; i < _registers.Length; i++)
            {
                byte registerValue = _registers[i];
                if (registerValue == 0)
                {
                    zeroRegisters++;
                    inverseSum += 1.0;
                }
                else
                {
                    inverseSum += Math.Pow(2.0, -registerValue);
                }
            }

            double rawEstimate = _alphaM * RegisterCount * RegisterCount / inverseSum;
            double adjusted = rawEstimate;

            if (rawEstimate <= 2.5 * RegisterCount && zeroRegisters > 0)
            {
                adjusted = RegisterCount * Math.Log((double)RegisterCount / zeroRegisters);
            }

            return Math.Max(0L, (long)Math.Round(adjusted, MidpointRounding.AwayFromZero));
        }

        public double EstimateRelativeError()
        {
            return 1.04 / Math.Sqrt(RegisterCount);
        }

        public void Merge(HyperLogLogCardinality other)
        {
            ValidateCompatible(other);

            for (int i = 0; i < _registers.Length; i++)
            {
                if (other._registers[i] > _registers[i])
                {
                    _registers[i] = other._registers[i];
                }
            }

            _observedCount += other._observedCount;
        }

        public long EstimateUnionCardinality(HyperLogLogCardinality other)
        {
            ValidateCompatible(other);
            HyperLogLogCardinality merged = Clone();
            merged.Merge(other);
            return merged.EstimateCardinality();
        }

        public long EstimateIntersectionCardinality(HyperLogLogCardinality other)
        {
            ValidateCompatible(other);
            long left = EstimateCardinality();
            long right = other.EstimateCardinality();
            long union = EstimateUnionCardinality(other);
            long intersection = left + right - union;
            return Math.Max(0L, intersection);
        }

        public double EstimateJaccard(HyperLogLogCardinality other)
        {
            ValidateCompatible(other);
            long union = EstimateUnionCardinality(other);
            if (union == 0)
            {
                return 1.0;
            }

            long intersection = EstimateIntersectionCardinality(other);
            return Math.Clamp((double)intersection / union, 0.0, 1.0);
        }

        public HyperLogLogCardinality Clone()
        {
            byte[] copy = new byte[_registers.Length];
            System.Buffer.BlockCopy(_registers, 0, copy, 0, _registers.Length);
            return new HyperLogLogCardinality(Precision, copy, _observedCount);
        }

        public void Reset()
        {
            Array.Clear(_registers, 0, _registers.Length);
            _observedCount = 0;
        }

        public byte[] ExportRegisters()
        {
            byte[] copy = new byte[_registers.Length];
            System.Buffer.BlockCopy(_registers, 0, copy, 0, _registers.Length);
            return copy;
        }

        public static HyperLogLogCardinality FromRegisters(int precision, ReadOnlySpan<byte> registers)
        {
            if (precision < MinPrecision || precision > MaxPrecision)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(precision),
                    precision,
                    $"Precision must be between {MinPrecision} and {MaxPrecision}.");
            }

            int expected = 1 << precision;
            if (registers.Length != expected)
            {
                throw new ArgumentException(
                    $"Expected {expected} registers for precision {precision}, but got {registers.Length}.",
                    nameof(registers));
            }

            byte maxRank = (byte)(64 - precision + 1);
            byte[] copy = new byte[expected];
            for (int i = 0; i < expected; i++)
            {
                if (registers[i] > maxRank)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(registers),
                        registers[i],
                        $"Register rank at index {i} exceeds maximum {maxRank} for precision {precision}.");
                }

                copy[i] = registers[i];
            }

            return new HyperLogLogCardinality(precision, copy, 0L);
        }

        private void ValidateCompatible(HyperLogLogCardinality other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.Precision != Precision)
            {
                throw new ArgumentException(
                    $"Cannot combine HyperLogLog sketches with different precisions ({Precision} vs {other.Precision}).",
                    nameof(other));
            }
        }

        private static double ComputeAlpha(int m) => m switch
        {
            16 => 0.673,
            32 => 0.697,
            64 => 0.709,
            _ => 0.7213 / (1.0 + (1.079 / m))
        };

        private static ulong HashBytes(ReadOnlySpan<byte> data)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= fnvPrime;
            }

            return SplitMix64(hash ^ (ulong)data.Length);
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
