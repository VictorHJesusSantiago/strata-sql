using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Execution.Vectorized
{
    public readonly record struct ScanMorsel(int MorselId, int StartRow, int EndRow)
    {
        public int RowCount => EndRow - StartRow;
    }

    public sealed record WorkerStats(
        int WorkerId,
        int OwnedCompleted,
        int StolenCompleted,
        long RowsProcessed);

    public sealed class ParallelScanWorkStealer
    {
        private readonly LinkedList<ScanMorsel>[] _deques;
        private readonly object[] _locks;
        private readonly int[] _ownedCompleted;
        private readonly int[] _stolenCompleted;
        private readonly long[] _rowsProcessed;
        private int _remainingMorsels;

        public int TotalRows { get; }
        public int MorselSize { get; }
        public int WorkerCount { get; }
        public int TotalMorsels { get; }
        public int RemainingMorsels => Volatile.Read(ref _remainingMorsels);

        public ParallelScanWorkStealer(int totalRows, int morselSize, int workerCount)
        {
            if (totalRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalRows), "Total rows cannot be negative.");
            }

            if (morselSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(morselSize), "Morsel size must be positive.");
            }

            if (workerCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be positive.");
            }

            TotalRows = totalRows;
            MorselSize = morselSize;
            WorkerCount = workerCount;

            _deques = new LinkedList<ScanMorsel>[workerCount];
            _locks = new object[workerCount];
            _ownedCompleted = new int[workerCount];
            _stolenCompleted = new int[workerCount];
            _rowsProcessed = new long[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                _deques[w] = new LinkedList<ScanMorsel>();
                _locks[w] = new object();
            }

            int morselId = 0;
            for (int start = 0; start < totalRows; start += morselSize)
            {
                int end = Math.Min(start + morselSize, totalRows);
                int owner = morselId % workerCount;
                _deques[owner].AddLast(new ScanMorsel(morselId, start, end));
                morselId++;
            }

            TotalMorsels = morselId;
            _remainingMorsels = morselId;
        }

        public bool TryDequeue(int workerId, out ScanMorsel morsel, out bool wasStolen)
        {
            ValidateWorkerId(workerId);

            if (TryPopBack(workerId, out morsel))
            {
                wasStolen = false;
                Interlocked.Decrement(ref _remainingMorsels);
                return true;
            }

            for (int offset = 1; offset < WorkerCount; offset++)
            {
                int victimId = (workerId + offset) % WorkerCount;
                if (TryStealFront(victimId, out morsel))
                {
                    wasStolen = true;
                    Interlocked.Decrement(ref _remainingMorsels);
                    return true;
                }
            }

            morsel = default;
            wasStolen = false;
            return false;
        }

        public int GetQueueDepth(int workerId)
        {
            ValidateWorkerId(workerId);
            lock (_locks[workerId])
            {
                return _deques[workerId].Count;
            }
        }

        public void RecordCompletion(int workerId, ScanMorsel morsel, bool wasStolen)
        {
            ValidateWorkerId(workerId);
            if (wasStolen)
            {
                Interlocked.Increment(ref _stolenCompleted[workerId]);
            }
            else
            {
                Interlocked.Increment(ref _ownedCompleted[workerId]);
            }

            Interlocked.Add(ref _rowsProcessed[workerId], morsel.RowCount);
        }

        public TResult[] ExecuteAll<TResult>(Func<ScanMorsel, int, TResult> work)
        {
            ArgumentNullException.ThrowIfNull(work);

            var results = new TResult[TotalMorsels];
            if (TotalMorsels == 0)
            {
                return results;
            }

            var options = new ParallelOptions { MaxDegreeOfParallelism = WorkerCount };
            Parallel.For(0, WorkerCount, options, workerId =>
            {
                while (TryDequeue(workerId, out ScanMorsel morsel, out bool wasStolen))
                {
                    TResult value = work(morsel, workerId);
                    results[morsel.MorselId] = value;
                    RecordCompletion(workerId, morsel, wasStolen);
                }
            });

            return results;
        }

        public IReadOnlyList<WorkerStats> GetSnapshotStats()
        {
            var stats = new List<WorkerStats>(WorkerCount);
            for (int w = 0; w < WorkerCount; w++)
            {
                stats.Add(new WorkerStats(
                    w,
                    Volatile.Read(ref _ownedCompleted[w]),
                    Volatile.Read(ref _stolenCompleted[w]),
                    Volatile.Read(ref _rowsProcessed[w])));
            }

            return stats;
        }

        private bool TryPopBack(int workerId, out ScanMorsel morsel)
        {
            lock (_locks[workerId])
            {
                LinkedList<ScanMorsel> deque = _deques[workerId];
                if (deque.Last is null)
                {
                    morsel = default;
                    return false;
                }

                morsel = deque.Last.Value;
                deque.RemoveLast();
                return true;
            }
        }

        private bool TryStealFront(int victimId, out ScanMorsel morsel)
        {
            lock (_locks[victimId])
            {
                LinkedList<ScanMorsel> deque = _deques[victimId];
                if (deque.First is null)
                {
                    morsel = default;
                    return false;
                }

                morsel = deque.First.Value;
                deque.RemoveFirst();
                return true;
            }
        }

        private void ValidateWorkerId(int workerId)
        {
            if ((uint)workerId >= (uint)WorkerCount)
            {
                throw new ArgumentOutOfRangeException(nameof(workerId), $"Worker ID {workerId} is out of bounds for {WorkerCount} workers.");
            }
        }
    }
}
