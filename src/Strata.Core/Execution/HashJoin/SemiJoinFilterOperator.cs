using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.HashJoin
{
    public sealed class SemiJoinBloomFilter
    {
        private readonly bool[] _bits;
        private readonly int _hashCount;
        public int BitCount => _bits.Length;
        public int HashCount => _hashCount;
        public int InsertedCount { get; private set; }

        public SemiJoinBloomFilter(int bitCount = 1024, int hashCount = 3)
        {
            if (bitCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bitCount), "Bloom filter bit count must be positive.");
            }
            if (hashCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hashCount), "Bloom filter hash count must be positive.");
            }

            _bits = new bool[bitCount];
            _hashCount = hashCount;
        }

        public void Add(IReadOnlyList<object?> keyValues)
        {
            ArgumentNullException.ThrowIfNull(keyValues);
            (ulong h1, ulong h2) = ComputeDoubleHash(keyValues);
            for (int i = 0; i < _hashCount; i++)
            {
                int index = ComputeSlot(h1, h2, i);
                _bits[index] = true;
            }
            InsertedCount++;
        }

        public bool MayContain(IReadOnlyList<object?> keyValues)
        {
            ArgumentNullException.ThrowIfNull(keyValues);
            (ulong h1, ulong h2) = ComputeDoubleHash(keyValues);
            for (int i = 0; i < _hashCount; i++)
            {
                int index = ComputeSlot(h1, h2, i);
                if (!_bits[index])
                {
                    return false;
                }
            }
            return true;
        }

        public double EstimateFalsePositiveRate()
        {
            if (InsertedCount == 0)
            {
                return 0.0;
            }
            double exponent = -(double)_hashCount * InsertedCount / _bits.Length;
            return Math.Pow(1.0 - Math.Exp(exponent), _hashCount);
        }

        public double GetFillRatio()
        {
            int setBits = 0;
            for (int i = 0; i < _bits.Length; i++)
            {
                if (_bits[i])
                {
                    setBits++;
                }
            }
            return (double)setBits / _bits.Length;
        }

        private int ComputeSlot(ulong h1, ulong h2, int iteration)
        {
            ulong combined = unchecked(h1 + (ulong)iteration * h2);
            return (int)(combined % (ulong)_bits.Length);
        }

        private static (ulong H1, ulong H2) ComputeDoubleHash(IReadOnlyList<object?> keyValues)
        {
            ulong h1 = PartitionedHashBuilder.ComputeHash(keyValues, 0);
            ulong h2 = PartitionedHashBuilder.ComputeHash(keyValues, 0x517CC1B7) | 1UL;
            return (h1, h2);
        }
    }

    public sealed record SemiJoinResult(
        List<IReadOnlyDictionary<string, object?>> Rows,
        int ExactMatches,
        int BloomRejects,
        int BloomFalsePositives,
        int NullSkippedCount);

    public sealed class SemiJoinFilterOperator
    {
        public int BloomBitCount { get; }
        public int BloomHashCount { get; }

        public SemiJoinFilterOperator(int bloomBitCount = 1024, int bloomHashCount = 3)
        {
            if (bloomBitCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bloomBitCount), "Bloom bit count must be positive.");
            }
            if (bloomHashCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bloomHashCount), "Bloom hash count must be positive.");
            }

            BloomBitCount = bloomBitCount;
            BloomHashCount = bloomHashCount;
        }

        public SemiJoinBloomFilter BuildFilter(
            IEnumerable<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> rightKeyColumns,
            bool nullSafe = false)
        {
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(rightKeyColumns);
            if (rightKeyColumns.Count == 0)
            {
                throw new ArgumentException("At least one right key column must be specified.", nameof(rightKeyColumns));
            }

            SemiJoinBloomFilter filter = new SemiJoinBloomFilter(BloomBitCount, BloomHashCount);
            foreach (IReadOnlyDictionary<string, object?> row in rightRows)
            {
                ArgumentNullException.ThrowIfNull(row);
                object?[] keyValues = PartitionedHashBuilder.ExtractKeyValues(row, rightKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(keyValues))
                {
                    continue;
                }
                filter.Add(keyValues);
            }
            return filter;
        }

        public SemiJoinResult Execute(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> leftKeyColumns,
            IReadOnlyList<string> rightKeyColumns,
            bool nullSafe = false,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate = null)
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(leftKeyColumns);
            ArgumentNullException.ThrowIfNull(rightKeyColumns);
            if (leftKeyColumns.Count == 0 || leftKeyColumns.Count != rightKeyColumns.Count)
            {
                throw new ArgumentException("Left and right key column lists must be non-empty and of equal length.");
            }

            SemiJoinBloomFilter bloom = new SemiJoinBloomFilter(BloomBitCount, BloomHashCount);
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable =
                new Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>>();

            for (int r = 0; r < rightRows.Count; r++)
            {
                IReadOnlyDictionary<string, object?> rightRow = rightRows[r];
                object?[] rKeyVals = PartitionedHashBuilder.ExtractKeyValues(rightRow, rightKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(rKeyVals))
                {
                    continue;
                }
                bloom.Add(rKeyVals);
                CompositeJoinKey key = new CompositeJoinKey(rKeyVals, nullSafe);
                if (!buildTable.TryGetValue(key, out List<IReadOnlyDictionary<string, object?>>? bucket))
                {
                    bucket = new List<IReadOnlyDictionary<string, object?>>();
                    buildTable[key] = bucket;
                }
                bucket.Add(rightRow);
            }

            List<IReadOnlyDictionary<string, object?>> output = new List<IReadOnlyDictionary<string, object?>>();
            int exactMatches = 0;
            int bloomRejects = 0;
            int bloomFalsePositives = 0;
            int nullSkippedCount = 0;

            for (int l = 0; l < leftRows.Count; l++)
            {
                IReadOnlyDictionary<string, object?> leftRow = leftRows[l];
                object?[] lKeyVals = PartitionedHashBuilder.ExtractKeyValues(leftRow, leftKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(lKeyVals))
                {
                    nullSkippedCount++;
                    continue;
                }

                if (!bloom.MayContain(lKeyVals))
                {
                    bloomRejects++;
                    continue;
                }

                CompositeJoinKey key = new CompositeJoinKey(lKeyVals, nullSafe);
                if (!buildTable.TryGetValue(key, out List<IReadOnlyDictionary<string, object?>>? candidates))
                {
                    bloomFalsePositives++;
                    continue;
                }

                bool matched = false;
                for (int c = 0; c < candidates.Count; c++)
                {
                    if (residualPredicate is null || residualPredicate(leftRow, candidates[c]))
                    {
                        matched = true;
                        break;
                    }
                }

                if (matched)
                {
                    output.Add(leftRow);
                    exactMatches++;
                }
            }

            return new SemiJoinResult(output, exactMatches, bloomRejects, bloomFalsePositives, nullSkippedCount);
        }
    }
}
