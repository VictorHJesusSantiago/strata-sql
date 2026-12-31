using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Strata.Core.Execution.Exchange
{
    public enum NullPartitionStrategy
    {
        NullToZero = 0,
        NullRoundRobin = 1,
        NullHashFallback = 2
    }

    public sealed record PartitionExchangeStats(
        int PartitionCount,
        long TotalRouted,
        long TotalNullKeys,
        long MaxPartitionCount,
        long MinPartitionCount,
        double SkewRatio,
        int HottestPartitionId,
        int ColdestPartitionId);

    public sealed class HashPartitionExchange<T>
    {
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        private readonly Func<T, object?> _keySelector;
        private readonly Queue<T>[] _partitions;
        private readonly long[] _partitionCounts;
        private readonly int _maxBufferSize;
        private readonly ulong _seed;
        private readonly NullPartitionStrategy _nullStrategy;
        private int _nullRoundRobinCursor;
        private long _totalRouted;
        private long _totalNullKeys;
        private bool _isCompleted;

        public HashPartitionExchange(
            int partitionCount,
            Func<T, object?> keySelector,
            int maxBufferSize = int.MaxValue,
            ulong seed = 0UL,
            NullPartitionStrategy nullStrategy = NullPartitionStrategy.NullToZero)
        {
            if (partitionCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be at least 1.");
            }
            if (maxBufferSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBufferSize), "Max buffer size must be at least 1.");
            }

            _keySelector = keySelector ?? throw new ArgumentNullException(nameof(keySelector));
            _maxBufferSize = maxBufferSize;
            _seed = seed;
            _nullStrategy = nullStrategy;
            _partitions = new Queue<T>[partitionCount];
            _partitionCounts = new long[partitionCount];

            for (int i = 0; i < partitionCount; i++)
            {
                _partitions[i] = new Queue<T>();
            }
        }

        public int PartitionCount => _partitions.Length;
        public long TotalRouted => _totalRouted;
        public long TotalNullKeys => _totalNullKeys;
        public bool IsCompleted => _isCompleted;

        public int ComputeTargetPartition(object? key)
        {
            if (key is null)
            {
                return _nullStrategy switch
                {
                    NullPartitionStrategy.NullToZero => 0,
                    NullPartitionStrategy.NullRoundRobin => (_nullRoundRobinCursor++) % _partitions.Length,
                    NullPartitionStrategy.NullHashFallback => (int)(Mix64(_seed ^ 0x9E3779B97F4A7C15UL) % (ulong)_partitions.Length),
                    _ => 0
                };
            }

            ulong hash = ComputeDeterministicHash(key, _seed);
            return (int)(hash % (ulong)_partitions.Length);
        }

        public int Route(T item)
        {
            if (!TryRoute(item, out int partitionId))
            {
                throw new InvalidOperationException($"Target partition {partitionId} buffer is full ({_maxBufferSize}).");
            }
            return partitionId;
        }

        public bool TryRoute(T item, out int partitionId)
        {
            EnsureNotCompleted();
            object? key = _keySelector(item);
            partitionId = ComputeTargetPartition(key);
            Queue<T> target = _partitions[partitionId];
            if (target.Count >= _maxBufferSize)
            {
                return false;
            }

            if (key is null)
            {
                _totalNullKeys++;
            }

            target.Enqueue(item);
            _partitionCounts[partitionId]++;
            _totalRouted++;
            return true;
        }

        public IReadOnlyList<int> RouteRange(IEnumerable<T> items)
        {
            ArgumentNullException.ThrowIfNull(items);
            EnsureNotCompleted();
            var assigned = new List<int>();
            foreach (T item in items)
            {
                assigned.Add(Route(item));
            }
            return assigned;
        }

        public bool IsPartitionFull(int partitionId)
        {
            ValidatePartitionId(partitionId);
            return _partitions[partitionId].Count >= _maxBufferSize;
        }

        public int GetBufferedCount(int partitionId)
        {
            ValidatePartitionId(partitionId);
            return _partitions[partitionId].Count;
        }

        public bool TryDequeue(int partitionId, [MaybeNullWhen(false)] out T item)
        {
            ValidatePartitionId(partitionId);
            return _partitions[partitionId].TryDequeue(out item);
        }

        public IReadOnlyList<T> DrainPartition(int partitionId)
        {
            ValidatePartitionId(partitionId);
            Queue<T> queue = _partitions[partitionId];
            if (queue.Count == 0)
            {
                return Array.Empty<T>();
            }

            var result = new List<T>(queue.Count);
            while (queue.Count > 0)
            {
                result.Add(queue.Dequeue());
            }
            return result;
        }

        public IReadOnlyList<IReadOnlyList<T>> DrainAll()
        {
            var result = new IReadOnlyList<T>[_partitions.Length];
            for (int i = 0; i < _partitions.Length; i++)
            {
                result[i] = DrainPartition(i);
            }
            return result;
        }

        public void Complete()
        {
            _isCompleted = true;
        }

        public long[] GetPartitionCounts()
        {
            var copy = new long[_partitionCounts.Length];
            Array.Copy(_partitionCounts, copy, _partitionCounts.Length);
            return copy;
        }

        public PartitionExchangeStats GetStats()
        {
            long maxCount = long.MinValue;
            long minCount = long.MaxValue;
            int hottest = 0;
            int coldest = 0;

            for (int i = 0; i < _partitionCounts.Length; i++)
            {
                long count = _partitionCounts[i];
                if (count > maxCount)
                {
                    maxCount = count;
                    hottest = i;
                }
                if (count < minCount)
                {
                    minCount = count;
                    coldest = i;
                }
            }

            double average = _totalRouted / (double)_partitions.Length;
            double skew = average <= 0.0 ? 1.0 : maxCount / average;

            return new PartitionExchangeStats(
                _partitions.Length,
                _totalRouted,
                _totalNullKeys,
                maxCount,
                minCount,
                skew,
                hottest,
                coldest);
        }

        public static ulong ComputeDeterministicHash(object key, ulong seed)
        {
            ulong hash = FnvOffsetBasis ^ seed;
            switch (key)
            {
                case int i:
                    hash = Mix64(hash ^ (uint)i);
                    break;
                case long l:
                    hash = Mix64(hash ^ unchecked((ulong)l));
                    break;
                case string s:
                    byte[] bytes = Encoding.UTF8.GetBytes(s);
                    for (int idx = 0; idx < bytes.Length; idx++)
                    {
                        hash ^= bytes[idx];
                        hash *= FnvPrime;
                    }
                    hash = Mix64(hash);
                    break;
                case byte[] raw:
                    for (int idx = 0; idx < raw.Length; idx++)
                    {
                        hash ^= raw[idx];
                        hash *= FnvPrime;
                    }
                    hash = Mix64(hash);
                    break;
                default:
                    string repr = key.ToString() ?? string.Empty;
                    byte[] reprBytes = Encoding.UTF8.GetBytes(repr);
                    for (int idx = 0; idx < reprBytes.Length; idx++)
                    {
                        hash ^= reprBytes[idx];
                        hash *= FnvPrime;
                    }
                    hash = Mix64(hash);
                    break;
            }
            return hash;
        }

        private static ulong Mix64(ulong value)
        {
            value ^= value >> 33;
            value *= 0xFF51AFD7ED558CCDUL;
            value ^= value >> 33;
            value *= 0xC4CEB9FE1A85EC53UL;
            value ^= value >> 33;
            return value;
        }

        private void ValidatePartitionId(int partitionId)
        {
            if (partitionId < 0 || partitionId >= _partitions.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionId), $"Partition id {partitionId} is out of range [0, {_partitions.Length - 1}].");
            }
        }

        private void EnsureNotCompleted()
        {
            if (_isCompleted)
            {
                throw new InvalidOperationException("Cannot route items after the exchange has been completed.");
            }
        }
    }
}
