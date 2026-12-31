using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Execution.Exchange
{
    public sealed record ExchangeMorsel<T>(
        long MorselId,
        int AssignedWorkerId,
        long SequenceNumber,
        IReadOnlyList<T> Rows);

    public sealed class RoundRobinMorselSplitter<T>
    {
        private readonly Queue<ExchangeMorsel<T>>[] _workerQueues;
        private readonly long[] _workerRowCounts;
        private readonly long[] _workerMorselCounts;
        private readonly List<T> _staging;
        private readonly int _morselSize;
        private readonly int _maxQueuedMorselsPerWorker;
        private readonly bool _throwOnFull;
        private int _nextWorkerCursor;
        private long _nextMorselId;
        private long _totalRowsEmitted;
        private long _totalMorselsEmitted;
        private long _overflowRejections;
        private long _stealCount;
        private bool _isCompleted;

        public RoundRobinMorselSplitter(
            int workerCount,
            int morselSize,
            int maxQueuedMorselsPerWorker = int.MaxValue,
            bool throwOnFull = true)
        {
            if (workerCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be at least 1.");
            }
            if (morselSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(morselSize), "Morsel size must be at least 1.");
            }
            if (maxQueuedMorselsPerWorker < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxQueuedMorselsPerWorker), "Max queued morsels per worker must be at least 1.");
            }

            _morselSize = morselSize;
            _maxQueuedMorselsPerWorker = maxQueuedMorselsPerWorker;
            _throwOnFull = throwOnFull;
            _staging = new List<T>(morselSize);
            _workerQueues = new Queue<ExchangeMorsel<T>>[workerCount];
            _workerRowCounts = new long[workerCount];
            _workerMorselCounts = new long[workerCount];

            for (int i = 0; i < workerCount; i++)
            {
                _workerQueues[i] = new Queue<ExchangeMorsel<T>>();
            }
        }

        public int WorkerCount => _workerQueues.Length;
        public int MorselSize => _morselSize;
        public int StagingCount => _staging.Count;
        public long TotalRowsEmitted => _totalRowsEmitted;
        public long TotalMorselsEmitted => _totalMorselsEmitted;
        public long OverflowRejections => _overflowRejections;
        public long StealCount => _stealCount;
        public bool IsCompleted => _isCompleted;

        public bool HasPendingMorsels
        {
            get
            {
                for (int i = 0; i < _workerQueues.Length; i++)
                {
                    if (_workerQueues[i].Count > 0)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public bool Append(T row)
        {
            EnsureNotCompleted();
            _staging.Add(row);
            if (_staging.Count >= _morselSize)
            {
                return DispatchStaging();
            }
            return true;
        }

        public int AppendRange(IEnumerable<T> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            EnsureNotCompleted();
            int accepted = 0;
            foreach (T row in rows)
            {
                if (!Append(row))
                {
                    break;
                }
                accepted++;
            }
            return accepted;
        }

        public bool Flush()
        {
            EnsureNotCompleted();
            if (_staging.Count == 0)
            {
                return true;
            }
            return DispatchStaging();
        }

        public void Complete()
        {
            if (_isCompleted)
            {
                return;
            }
            if (_staging.Count > 0)
            {
                DispatchStaging();
            }
            _isCompleted = true;
        }

        public bool TryDequeueMorsel(int workerId, [MaybeNullWhen(false)] out ExchangeMorsel<T> morsel)
        {
            ValidateWorkerId(workerId);
            return _workerQueues[workerId].TryDequeue(out morsel);
        }

        public IReadOnlyList<ExchangeMorsel<T>> DrainWorker(int workerId)
        {
            ValidateWorkerId(workerId);
            Queue<ExchangeMorsel<T>> queue = _workerQueues[workerId];
            if (queue.Count == 0)
            {
                return Array.Empty<ExchangeMorsel<T>>();
            }

            var drained = new List<ExchangeMorsel<T>>(queue.Count);
            while (queue.TryDequeue(out ExchangeMorsel<T>? morsel))
            {
                drained.Add(morsel);
            }
            return drained;
        }

        public bool TryStealMorsel(int thiefWorkerId, [MaybeNullWhen(false)] out ExchangeMorsel<T> stolen)
        {
            ValidateWorkerId(thiefWorkerId);
            int donorId = -1;
            int maxDepth = 0;

            for (int i = 0; i < _workerQueues.Length; i++)
            {
                if (i == thiefWorkerId)
                {
                    continue;
                }
                int depth = _workerQueues[i].Count;
                if (depth > maxDepth)
                {
                    maxDepth = depth;
                    donorId = i;
                }
            }

            if (donorId < 0 || maxDepth == 0)
            {
                stolen = default;
                return false;
            }

            stolen = _workerQueues[donorId].Dequeue();
            _stealCount++;
            return true;
        }

        public int[] GetWorkerQueueDepths()
        {
            var depths = new int[_workerQueues.Length];
            for (int i = 0; i < _workerQueues.Length; i++)
            {
                depths[i] = _workerQueues[i].Count;
            }
            return depths;
        }

        public long[] GetWorkerRowCounts()
        {
            var counts = new long[_workerRowCounts.Length];
            Array.Copy(_workerRowCounts, counts, _workerRowCounts.Length);
            return counts;
        }

        public long[] GetWorkerMorselCounts()
        {
            var counts = new long[_workerMorselCounts.Length];
            Array.Copy(_workerMorselCounts, counts, _workerMorselCounts.Length);
            return counts;
        }

        private bool DispatchStaging()
        {
            int targetWorker = FindNextAvailableWorker();
            if (targetWorker < 0)
            {
                _overflowRejections++;
                if (_throwOnFull)
                {
                    throw new InvalidOperationException($"All {_workerQueues.Length} worker queues are full (limit {_maxQueuedMorselsPerWorker}).");
                }
                return false;
            }

            var rows = new T[_staging.Count];
            _staging.CopyTo(rows);
            _staging.Clear();

            long morselId = _nextMorselId++;
            var morsel = new ExchangeMorsel<T>(morselId, targetWorker, morselId, rows);
            _workerQueues[targetWorker].Enqueue(morsel);
            _workerRowCounts[targetWorker] += rows.Length;
            _workerMorselCounts[targetWorker]++;
            _totalRowsEmitted += rows.Length;
            _totalMorselsEmitted++;
            _nextWorkerCursor = (targetWorker + 1) % _workerQueues.Length;
            return true;
        }

        private int FindNextAvailableWorker()
        {
            for (int offset = 0; offset < _workerQueues.Length; offset++)
            {
                int candidate = (_nextWorkerCursor + offset) % _workerQueues.Length;
                if (_workerQueues[candidate].Count < _maxQueuedMorselsPerWorker)
                {
                    return candidate;
                }
            }
            return -1;
        }

        private void ValidateWorkerId(int workerId)
        {
            if (workerId < 0 || workerId >= _workerQueues.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(workerId), $"Worker id {workerId} is out of range [0, {_workerQueues.Length - 1}].");
            }
        }

        private void EnsureNotCompleted()
        {
            if (_isCompleted)
            {
                throw new InvalidOperationException("Cannot append or flush after the morsel splitter has been completed.");
            }
        }
    }
}
