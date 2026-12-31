using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Hash
{
    public enum SplitPhase
    {
        Idle = 0,
        Latching = 1,
        Allocating = 2,
        UpdatingDirectory = 3,
        Rehashing = 4,
        Completed = 5,
        Aborted = 6
    }

    public sealed record SplitPlan(
        Guid SplitId,
        int SourceBucketId,
        int PreviousLocalDepth,
        int TargetLocalDepth,
        bool RequiresDirectoryDoubling,
        long SequenceNumber,
        DateTimeOffset StartedAtUtc);

    public sealed record SplitExecutionResult(
        Guid SplitId,
        int SourceBucketId,
        int NewBucketId,
        SplitPhase FinalPhase,
        int MovedEntries,
        int RetainedEntries,
        long SequenceNumber,
        string? AbortReason,
        DateTimeOffset CompletedAtUtc);

    public sealed class BucketSplitCoordinator
    {
        private readonly object _gate = new object();
        private readonly Dictionary<int, SplitPlan> _activeByBucket = new Dictionary<int, SplitPlan>();
        private readonly Dictionary<Guid, SplitPlan> _activeById = new Dictionary<Guid, SplitPlan>();
        private readonly Dictionary<Guid, SplitPhase> _phases = new Dictionary<Guid, SplitPhase>();
        private readonly List<SplitExecutionResult> _history = new List<SplitExecutionResult>();
        private readonly int _maxConcurrentSplits;
        private readonly int _maxHistoryEntries;
        private readonly double _mergeThresholdRatio;
        private readonly int _overflowSplitTrigger;
        private long _nextSequenceNumber = 1;
        private int _totalCompleted;
        private int _totalAborted;

        public BucketSplitCoordinator(
            int maxConcurrentSplits = 8,
            int maxHistoryEntries = 256,
            double mergeThresholdRatio = 0.40,
            int overflowSplitTrigger = 1)
        {
            if (maxConcurrentSplits < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrentSplits), "Must allow at least 1 concurrent split.");
            }
            if (maxHistoryEntries < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxHistoryEntries), "History limit must be at least 1.");
            }
            if (mergeThresholdRatio <= 0.0 || mergeThresholdRatio >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(mergeThresholdRatio), "Merge threshold ratio must be strictly between 0 and 1.");
            }
            if (overflowSplitTrigger < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(overflowSplitTrigger), "Overflow split trigger must be at least 1.");
            }

            _maxConcurrentSplits = maxConcurrentSplits;
            _maxHistoryEntries = maxHistoryEntries;
            _mergeThresholdRatio = mergeThresholdRatio;
            _overflowSplitTrigger = overflowSplitTrigger;
        }

        public int MaxConcurrentSplits => _maxConcurrentSplits;
        public int ActiveSplitCount
        {
            get
            {
                lock (_gate)
                {
                    return _activeById.Count;
                }
            }
        }

        public int TotalCompletedSplits
        {
            get
            {
                lock (_gate)
                {
                    return _totalCompleted;
                }
            }
        }

        public int TotalAbortedSplits
        {
            get
            {
                lock (_gate)
                {
                    return _totalAborted;
                }
            }
        }

        public bool ShouldSplit(int entryCount, int capacity, int overflowChainLength)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Bucket capacity must be at least 1.");
            }
            if (entryCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(entryCount), "Entry count cannot be negative.");
            }
            if (overflowChainLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(overflowChainLength), "Overflow chain length cannot be negative.");
            }

            return entryCount > capacity || overflowChainLength >= _overflowSplitTrigger;
        }

        public bool ShouldMerge(int primaryCount, int buddyCount, int capacity)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Bucket capacity must be at least 1.");
            }
            if (primaryCount < 0 || buddyCount < 0)
            {
                throw new ArgumentOutOfRangeException("Entry counts cannot be negative.");
            }

            double combinedRatio = (double)(primaryCount + buddyCount) / capacity;
            return combinedRatio <= _mergeThresholdRatio;
        }

        public int ComputeTargetDepth(int currentLocalDepth, int globalDepth)
        {
            if (currentLocalDepth < 0 || globalDepth < 0)
            {
                throw new ArgumentOutOfRangeException("Depth values must be non-negative.");
            }
            if (currentLocalDepth > globalDepth)
            {
                throw new ArgumentException("Local depth cannot exceed global depth.");
            }
            return currentLocalDepth + 1;
        }

        public bool IsSplitting(int bucketId)
        {
            lock (_gate)
            {
                return _activeByBucket.ContainsKey(bucketId);
            }
        }

        public bool TryBeginSplit(int bucketId, int currentLocalDepth, int globalDepth, int maxGlobalDepth, out SplitPlan? plan)
        {
            if (bucketId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketId), "Bucket ID must be non-negative.");
            }
            if (maxGlobalDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxGlobalDepth), "Max global depth must be at least 1.");
            }

            int targetDepth = ComputeTargetDepth(currentLocalDepth, globalDepth);
            if (targetDepth > maxGlobalDepth)
            {
                plan = null;
                return false;
            }

            lock (_gate)
            {
                if (_activeByBucket.ContainsKey(bucketId) || _activeById.Count >= _maxConcurrentSplits)
                {
                    plan = null;
                    return false;
                }

                bool requiresDoubling = currentLocalDepth == globalDepth;
                var created = new SplitPlan(
                    Guid.NewGuid(),
                    bucketId,
                    currentLocalDepth,
                    targetDepth,
                    requiresDoubling,
                    _nextSequenceNumber++,
                    DateTimeOffset.UtcNow);

                _activeByBucket[bucketId] = created;
                _activeById[created.SplitId] = created;
                _phases[created.SplitId] = SplitPhase.Latching;
                plan = created;
                return true;
            }
        }

        public SplitPhase GetPhase(Guid splitId)
        {
            lock (_gate)
            {
                if (!_phases.TryGetValue(splitId, out var phase))
                {
                    throw new KeyNotFoundException($"No active split found with ID {splitId}.");
                }
                return phase;
            }
        }

        public void AdvancePhase(Guid splitId, SplitPhase nextPhase)
        {
            if (nextPhase == SplitPhase.Idle || nextPhase == SplitPhase.Completed || nextPhase == SplitPhase.Aborted)
            {
                throw new ArgumentException($"Use CompleteSplit or AbortSplit to transition to terminal phase {nextPhase}.", nameof(nextPhase));
            }

            lock (_gate)
            {
                if (!_phases.TryGetValue(splitId, out var current))
                {
                    throw new KeyNotFoundException($"No active split found with ID {splitId}.");
                }
                if ((int)nextPhase <= (int)current)
                {
                    throw new InvalidOperationException($"Cannot transition split {splitId} backwards from {current} to {nextPhase}.");
                }
                _phases[splitId] = nextPhase;
            }
        }

        public SplitExecutionResult CompleteSplit(Guid splitId, int newBucketId, int movedEntries, int retainedEntries)
        {
            if (newBucketId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(newBucketId), "New bucket ID must be non-negative.");
            }
            if (movedEntries < 0 || retainedEntries < 0)
            {
                throw new ArgumentOutOfRangeException("Entry counts cannot be negative.");
            }

            lock (_gate)
            {
                if (!_activeById.TryGetValue(splitId, out var plan))
                {
                    throw new KeyNotFoundException($"No active split found with ID {splitId}.");
                }

                _activeById.Remove(splitId);
                _activeByBucket.Remove(plan.SourceBucketId);
                _phases.Remove(splitId);
                _totalCompleted++;

                var result = new SplitExecutionResult(
                    splitId,
                    plan.SourceBucketId,
                    newBucketId,
                    SplitPhase.Completed,
                    movedEntries,
                    retainedEntries,
                    plan.SequenceNumber,
                    null,
                    DateTimeOffset.UtcNow);

                RecordHistory(result);
                return result;
            }
        }

        public SplitExecutionResult AbortSplit(Guid splitId, string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new ArgumentException("Abort reason must be provided.", nameof(reason));
            }

            lock (_gate)
            {
                if (!_activeById.TryGetValue(splitId, out var plan))
                {
                    throw new KeyNotFoundException($"No active split found with ID {splitId}.");
                }

                _activeById.Remove(splitId);
                _activeByBucket.Remove(plan.SourceBucketId);
                _phases.Remove(splitId);
                _totalAborted++;

                var result = new SplitExecutionResult(
                    splitId,
                    plan.SourceBucketId,
                    -1,
                    SplitPhase.Aborted,
                    0,
                    0,
                    plan.SequenceNumber,
                    reason,
                    DateTimeOffset.UtcNow);

                RecordHistory(result);
                return result;
            }
        }

        public IReadOnlyList<SplitPlan> GetActiveSplits()
        {
            lock (_gate)
            {
                return _activeById.Values.OrderBy(p => p.SequenceNumber).ToList();
            }
        }

        public IReadOnlyList<SplitExecutionResult> GetRecentHistory(int maxCount)
        {
            if (maxCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCount), "Requested count must be at least 1.");
            }

            lock (_gate)
            {
                int skip = Math.Max(0, _history.Count - maxCount);
                return _history.Skip(skip).ToList();
            }
        }

        private void RecordHistory(SplitExecutionResult result)
        {
            _history.Add(result);
            if (_history.Count > _maxHistoryEntries)
            {
                _history.RemoveAt(0);
            }
        }
    }
}
