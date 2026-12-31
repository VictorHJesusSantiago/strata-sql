using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.Exchange
{
    public sealed record WorkerBalanceSnapshot(
        int WorkerId,
        int CurrentMorselSize,
        double EwmaRowsPerMs,
        long CompletedMorsels,
        long CompletedRows,
        double TotalElapsedMs,
        long StealWins,
        long StealDonations);

    public sealed class AdaptiveMorselBalancer
    {
        private sealed class WorkerState
        {
            public WorkerState(int workerId, int initialMorselSize)
            {
                WorkerId = workerId;
                CurrentMorselSize = initialMorselSize;
            }

            public int WorkerId { get; }
            public int CurrentMorselSize { get; set; }
            public double EwmaRowsPerMs { get; set; }
            public bool HasThroughputSample { get; set; }
            public long CompletedMorsels { get; set; }
            public long CompletedRows { get; set; }
            public double TotalElapsedMs { get; set; }
            public long StealWins { get; set; }
            public long StealDonations { get; set; }
        }

        private readonly WorkerState[] _workers;
        private readonly int _minMorselSize;
        private readonly int _maxMorselSize;
        private readonly int _initialMorselSize;
        private readonly double _targetLatencyMs;
        private readonly double _ewmaAlpha;

        public AdaptiveMorselBalancer(
            int workerCount,
            int minMorselSize = 16,
            int maxMorselSize = 4096,
            int initialMorselSize = 256,
            double targetLatencyMs = 10.0,
            double ewmaAlpha = 0.35)
        {
            if (workerCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be at least 1.");
            }
            if (minMorselSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minMorselSize), "Min morsel size must be at least 1.");
            }
            if (maxMorselSize < minMorselSize)
            {
                throw new ArgumentOutOfRangeException(nameof(maxMorselSize), "Max morsel size must be greater than or equal to min morsel size.");
            }
            if (initialMorselSize < minMorselSize || initialMorselSize > maxMorselSize)
            {
                throw new ArgumentOutOfRangeException(nameof(initialMorselSize), "Initial morsel size must lie within [minMorselSize, maxMorselSize].");
            }
            if (double.IsNaN(targetLatencyMs) || double.IsInfinity(targetLatencyMs) || targetLatencyMs <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetLatencyMs), "Target latency must be a finite positive number.");
            }
            if (double.IsNaN(ewmaAlpha) || double.IsInfinity(ewmaAlpha) || ewmaAlpha <= 0.0 || ewmaAlpha > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(ewmaAlpha), "EWMA alpha must lie within (0, 1].");
            }

            _minMorselSize = minMorselSize;
            _maxMorselSize = maxMorselSize;
            _initialMorselSize = initialMorselSize;
            _targetLatencyMs = targetLatencyMs;
            _ewmaAlpha = ewmaAlpha;
            _workers = new WorkerState[workerCount];

            for (int i = 0; i < workerCount; i++)
            {
                _workers[i] = new WorkerState(i, initialMorselSize);
            }
        }

        public int WorkerCount => _workers.Length;
        public int MinMorselSize => _minMorselSize;
        public int MaxMorselSize => _maxMorselSize;
        public int InitialMorselSize => _initialMorselSize;
        public double TargetLatencyMs => _targetLatencyMs;
        public double EwmaAlpha => _ewmaAlpha;

        public void RecordCompletion(int workerId, int rowsProcessed, double elapsedMs)
        {
            ValidateWorkerId(workerId);
            if (rowsProcessed < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowsProcessed), "Rows processed cannot be negative.");
            }
            if (double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs) || elapsedMs <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(elapsedMs), "Elapsed time must be a finite positive number.");
            }

            WorkerState worker = _workers[workerId];
            double sampleRate = rowsProcessed / elapsedMs;
            if (!worker.HasThroughputSample)
            {
                worker.EwmaRowsPerMs = sampleRate;
                worker.HasThroughputSample = true;
            }
            else
            {
                worker.EwmaRowsPerMs = (_ewmaAlpha * sampleRate) + ((1.0 - _ewmaAlpha) * worker.EwmaRowsPerMs);
            }

            worker.CompletedMorsels++;
            worker.CompletedRows += rowsProcessed;
            worker.TotalElapsedMs += elapsedMs;
            worker.CurrentMorselSize = ComputeSmoothedMorselSize(worker);
        }

        public int RecommendMorselSize(int workerId)
        {
            ValidateWorkerId(workerId);
            return _workers[workerId].CurrentMorselSize;
        }

        public bool TryAssignNextMorsel(int workerId, ref int remainingRows, out int assignedRows)
        {
            ValidateWorkerId(workerId);
            if (remainingRows <= 0)
            {
                assignedRows = 0;
                return false;
            }

            int desired = _workers[workerId].CurrentMorselSize;
            int tailCap = Math.Max(_minMorselSize, (int)Math.Ceiling(remainingRows / (double)_workers.Length));
            if (remainingRows <= desired * _workers.Length)
            {
                assignedRows = Math.Min(remainingRows, Math.Min(desired, tailCap));
            }
            else
            {
                assignedRows = Math.Min(remainingRows, desired);
            }

            remainingRows -= assignedRows;
            return true;
        }

        public int EvaluateStealCandidate(int idleWorkerId, IReadOnlyList<int> queueDepths)
        {
            ValidateWorkerId(idleWorkerId);
            ArgumentNullException.ThrowIfNull(queueDepths);
            if (queueDepths.Count != _workers.Length)
            {
                throw new ArgumentException($"Queue depth count {queueDepths.Count} must match worker count {_workers.Length}.", nameof(queueDepths));
            }

            int bestDonor = -1;
            double bestScore = 0.0;

            for (int i = 0; i < _workers.Length; i++)
            {
                if (i == idleWorkerId)
                {
                    continue;
                }
                int depth = queueDepths[i];
                if (depth < 2)
                {
                    continue;
                }

                double donorRate = _workers[i].HasThroughputSample && _workers[i].EwmaRowsPerMs > 0.0
                    ? _workers[i].EwmaRowsPerMs
                    : 1.0;
                double score = depth / donorRate;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestDonor = i;
                }
            }

            return bestDonor;
        }

        public void RecordSteal(int thiefWorkerId, int donorWorkerId)
        {
            ValidateWorkerId(thiefWorkerId);
            ValidateWorkerId(donorWorkerId);
            if (thiefWorkerId == donorWorkerId)
            {
                throw new ArgumentException("Thief and donor worker ids must be distinct.");
            }
            _workers[thiefWorkerId].StealWins++;
            _workers[donorWorkerId].StealDonations++;
        }

        public double ComputeLoadImbalanceFactor()
        {
            long maxRows = 0;
            long sumRows = 0;
            for (int i = 0; i < _workers.Length; i++)
            {
                long rows = _workers[i].CompletedRows;
                sumRows += rows;
                if (rows > maxRows)
                {
                    maxRows = rows;
                }
            }

            double average = sumRows / (double)_workers.Length;
            return average <= 0.0 ? 1.0 : maxRows / average;
        }

        public WorkerBalanceSnapshot GetWorkerSnapshot(int workerId)
        {
            ValidateWorkerId(workerId);
            WorkerState w = _workers[workerId];
            return new WorkerBalanceSnapshot(
                w.WorkerId,
                w.CurrentMorselSize,
                w.EwmaRowsPerMs,
                w.CompletedMorsels,
                w.CompletedRows,
                w.TotalElapsedMs,
                w.StealWins,
                w.StealDonations);
        }

        public IReadOnlyList<WorkerBalanceSnapshot> GetAllSnapshots()
        {
            var snapshots = new WorkerBalanceSnapshot[_workers.Length];
            for (int i = 0; i < _workers.Length; i++)
            {
                snapshots[i] = GetWorkerSnapshot(i);
            }
            return snapshots;
        }

        private int ComputeSmoothedMorselSize(WorkerState worker)
        {
            double rawTarget = worker.EwmaRowsPerMs * _targetLatencyMs;
            int clampedTarget = (int)Math.Round(Math.Clamp(rawTarget, _minMorselSize, _maxMorselSize));
            int maxStepUp = Math.Max(_minMorselSize, worker.CurrentMorselSize * 2);
            int maxStepDown = Math.Max(_minMorselSize, worker.CurrentMorselSize / 2);
            return Math.Clamp(clampedTarget, maxStepDown, maxStepUp);
        }

        private void ValidateWorkerId(int workerId)
        {
            if (workerId < 0 || workerId >= _workers.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(workerId), $"Worker id {workerId} is out of range [0, {_workers.Length - 1}].");
            }
        }
    }
}
