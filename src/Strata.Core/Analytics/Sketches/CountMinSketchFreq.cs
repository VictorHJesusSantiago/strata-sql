using System;
using System.Text;

namespace Strata.Core.Analytics.Sketches
{
    public sealed class CountMinSketchFreq
    {
        public const ulong DefaultSeed = 0x9E3779B97F4A7C15UL;

        private readonly long[,] _table;
        private long _totalWeight;

        public CountMinSketchFreq(int width, int depth, ulong seed = DefaultSeed)
        {
            if (width < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be at least 1.");
            }

            if (depth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(depth), depth, "Depth must be at least 1.");
            }

            Width = width;
            Depth = depth;
            Seed = seed;
            _table = new long[depth, width];
        }

        private CountMinSketchFreq(int width, int depth, ulong seed, long[,] table, long totalWeight)
        {
            Width = width;
            Depth = depth;
            Seed = seed;
            _table = table;
            _totalWeight = totalWeight;
        }

        public int Width { get; }

        public int Depth { get; }

        public ulong Seed { get; }

        public long TotalWeight => _totalWeight;

        public static CountMinSketchFreq CreateForErrorBounds(
            double epsilon,
            double delta,
            ulong seed = DefaultSeed)
        {
            if (!double.IsFinite(epsilon) || epsilon <= 0.0 || epsilon >= 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(epsilon),
                    epsilon,
                    "Epsilon must be strictly between 0 and 1.");
            }

            if (!double.IsFinite(delta) || delta <= 0.0 || delta >= 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(delta),
                    delta,
                    "Delta must be strictly between 0 and 1.");
            }

            int width = Math.Max(1, (int)Math.Ceiling(Math.E / epsilon));
            int depth = Math.Max(1, (int)Math.Ceiling(Math.Log(1.0 / delta)));
            return new CountMinSketchFreq(width, depth, seed);
        }

        public void Add(string item, long count = 1)
        {
            ArgumentNullException.ThrowIfNull(item);
            byte[] utf8 = Encoding.UTF8.GetBytes(item);
            Add(utf8.AsSpan(), count);
        }

        public void Add(ReadOnlySpan<byte> item, long count = 1)
        {
            ValidateCount(count);
            if (count == 0)
            {
                return;
            }

            (ulong h1, ulong h2) = ComputeBaseHashes(item);
            for (int row = 0; row < Depth; row++)
            {
                int col = ColumnIndex(h1, h2, row);
                _table[row, col] = checked(_table[row, col] + count);
            }

            _totalWeight = checked(_totalWeight + count);
        }

        public void AddConservative(string item, long count = 1)
        {
            ArgumentNullException.ThrowIfNull(item);
            byte[] utf8 = Encoding.UTF8.GetBytes(item);
            AddConservative(utf8.AsSpan(), count);
        }

        public void AddConservative(ReadOnlySpan<byte> item, long count = 1)
        {
            ValidateCount(count);
            if (count == 0)
            {
                return;
            }

            (ulong h1, ulong h2) = ComputeBaseHashes(item);
            long minValue = long.MaxValue;
            int[] cols = new int[Depth];

            for (int row = 0; row < Depth; row++)
            {
                int col = ColumnIndex(h1, h2, row);
                cols[row] = col;
                if (_table[row, col] < minValue)
                {
                    minValue = _table[row, col];
                }
            }

            long target = checked(minValue + count);
            for (int row = 0; row < Depth; row++)
            {
                int col = cols[row];
                if (_table[row, col] < target)
                {
                    _table[row, col] = target;
                }
            }

            _totalWeight = checked(_totalWeight + count);
        }

        public long EstimateFrequency(string item)
        {
            ArgumentNullException.ThrowIfNull(item);
            byte[] utf8 = Encoding.UTF8.GetBytes(item);
            return EstimateFrequency(utf8.AsSpan());
        }

        public long EstimateFrequency(ReadOnlySpan<byte> item)
        {
            (ulong h1, ulong h2) = ComputeBaseHashes(item);
            long minValue = long.MaxValue;

            for (int row = 0; row < Depth; row++)
            {
                int col = ColumnIndex(h1, h2, row);
                long cell = _table[row, col];
                if (cell < minValue)
                {
                    minValue = cell;
                }
            }

            return minValue;
        }

        public double EstimateRelativeFrequency(string item)
        {
            if (_totalWeight == 0)
            {
                return 0.0;
            }

            return (double)EstimateFrequency(item) / _totalWeight;
        }

        public long EstimateInnerProduct(CountMinSketchFreq other)
        {
            ValidateCompatible(other);
            long minDot = long.MaxValue;

            for (int row = 0; row < Depth; row++)
            {
                long dot = 0;
                for (int col = 0; col < Width; col++)
                {
                    dot = checked(dot + checked(_table[row, col] * other._table[row, col]));
                }

                if (dot < minDot)
                {
                    minDot = dot;
                }
            }

            return minDot;
        }

        public void Merge(CountMinSketchFreq other)
        {
            ValidateCompatible(other);

            for (int row = 0; row < Depth; row++)
            {
                for (int col = 0; col < Width; col++)
                {
                    _table[row, col] = checked(_table[row, col] + other._table[row, col]);
                }
            }

            _totalWeight = checked(_totalWeight + other._totalWeight);
        }

        public void Decay(double factor)
        {
            if (!double.IsFinite(factor) || factor < 0.0 || factor > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(factor),
                    factor,
                    "Decay factor must be between 0 and 1 inclusive.");
            }

            long newTotal = 0;
            for (int row = 0; row < Depth; row++)
            {
                long rowSum = 0;
                for (int col = 0; col < Width; col++)
                {
                    long decayed = (long)Math.Floor(_table[row, col] * factor);
                    _table[row, col] = decayed;
                    rowSum += decayed;
                }

                if (row == 0)
                {
                    newTotal = rowSum;
                }
            }

            _totalWeight = newTotal;
        }

        public double ErrorBoundEpsilon() => Math.E / Width;

        public double FailureProbabilityDelta() => Math.Exp(-Depth);

        public void Reset()
        {
            Array.Clear(_table, 0, _table.Length);
            _totalWeight = 0;
        }

        public CountMinSketchFreq Clone()
        {
            long[,] copy = new long[Depth, Width];
            System.Buffer.BlockCopy(_table, 0, copy, 0, sizeof(long) * Depth * Width);
            return new CountMinSketchFreq(Width, Depth, Seed, copy, _totalWeight);
        }

        private int ColumnIndex(ulong h1, ulong h2, int row)
        {
            unchecked
            {
                ulong combined = h1 + ((ulong)row * h2);
                ulong mixed = Mix64(combined ^ ((ulong)row * 0x517CC1B727220A95UL));
                return (int)(mixed % (ulong)Width);
            }
        }

        private (ulong H1, ulong H2) ComputeBaseHashes(ReadOnlySpan<byte> data)
        {
            ulong h1 = Fnv1a64(data, Seed);
            ulong h2 = Mix64(h1 ^ Fnv1a64(data, Seed ^ 0xA0761D6478BD642FUL)) | 1UL;
            return (h1, h2);
        }

        private void ValidateCompatible(CountMinSketchFreq other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.Width != Width || other.Depth != Depth || other.Seed != Seed)
            {
                throw new ArgumentException(
                    "Cannot combine Count-Min sketches with mismatched dimensions or seed.",
                    nameof(other));
            }
        }

        private static void ValidateCount(long count)
        {
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be non-negative.");
            }
        }

        private static ulong Fnv1a64(ReadOnlySpan<byte> data, ulong seed)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong hash = fnvOffset ^ seed;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= fnvPrime;
            }

            return Mix64(hash ^ (ulong)data.Length);
        }

        private static ulong Mix64(ulong x)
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
