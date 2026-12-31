using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.Tracing
{
    public sealed record MemoryAllocationSnapshot(
        string SpanId,
        string OperationName,
        long AllocatedBytes,
        long FreedBytes,
        long NetBytes,
        long PeakBytes,
        int AllocationCount,
        long? BudgetBytes,
        bool ExceededBudget,
        long ThreadAllocatedDeltaBytes);

    public sealed class MemoryAllocSpanTracker
    {
        private readonly object _sync = new();
        private readonly Func<long> _threadAllocatedBytesProvider;
        private readonly long? _defaultBudgetBytes;
        private readonly Dictionary<string, ActiveAllocation> _active = new(StringComparer.Ordinal);
        private readonly List<MemoryAllocationSnapshot> _completed = new();
        private long _totalAllocatedBytes;
        private long _totalFreedBytes;
        private long _globalPeakNetBytes;

        public MemoryAllocSpanTracker(
            long? defaultBudgetBytes = null,
            Func<long>? threadAllocatedBytesProvider = null)
        {
            if (defaultBudgetBytes is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(defaultBudgetBytes), "Default budget must be positive.");
            }

            _defaultBudgetBytes = defaultBudgetBytes;
            _threadAllocatedBytesProvider = threadAllocatedBytesProvider ?? GC.GetAllocatedBytesForCurrentThread;
        }

        public long TotalAllocatedBytes
        {
            get
            {
                lock (_sync)
                {
                    return _totalAllocatedBytes;
                }
            }
        }

        public long TotalFreedBytes
        {
            get
            {
                lock (_sync)
                {
                    return _totalFreedBytes;
                }
            }
        }

        public long CurrentNetBytes
        {
            get
            {
                lock (_sync)
                {
                    return Math.Max(0, _totalAllocatedBytes - _totalFreedBytes);
                }
            }
        }

        public long GlobalPeakNetBytes
        {
            get
            {
                lock (_sync)
                {
                    return _globalPeakNetBytes;
                }
            }
        }

        public int ActiveSpanCount
        {
            get
            {
                lock (_sync)
                {
                    return _active.Count;
                }
            }
        }

        public void BeginSpan(string spanId, string operationName, long? budgetBytes = null)
        {
            if (string.IsNullOrWhiteSpace(spanId))
            {
                throw new ArgumentException("Span ID cannot be null or whitespace.", nameof(spanId));
            }

            if (string.IsNullOrWhiteSpace(operationName))
            {
                throw new ArgumentException("Operation name cannot be null or whitespace.", nameof(operationName));
            }

            if (budgetBytes is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(budgetBytes), "Budget must be positive.");
            }

            var effectiveBudget = budgetBytes ?? _defaultBudgetBytes;
            var threadStart = _threadAllocatedBytesProvider();

            lock (_sync)
            {
                if (_active.ContainsKey(spanId))
                {
                    throw new InvalidOperationException($"Span '{spanId}' is already being tracked.");
                }

                _active[spanId] = new ActiveAllocation(spanId, operationName.Trim(), effectiveBudget, threadStart);
            }
        }

        public void RecordAllocation(string spanId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Allocated bytes cannot be negative.");
            }

            lock (_sync)
            {
                var entry = GetRequiredActive(spanId);
                entry.AllocatedBytes += bytes;
                entry.AllocationCount++;

                var net = entry.AllocatedBytes - entry.FreedBytes;
                if (net > entry.PeakBytes)
                {
                    entry.PeakBytes = net;
                }

                if (entry.BudgetBytes.HasValue && entry.PeakBytes > entry.BudgetBytes.Value)
                {
                    entry.ExceededBudget = true;
                }

                _totalAllocatedBytes += bytes;
                var globalNet = _totalAllocatedBytes - _totalFreedBytes;
                if (globalNet > _globalPeakNetBytes)
                {
                    _globalPeakNetBytes = globalNet;
                }
            }
        }

        public void RecordFree(string spanId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Freed bytes cannot be negative.");
            }

            lock (_sync)
            {
                var entry = GetRequiredActive(spanId);
                var currentNet = entry.AllocatedBytes - entry.FreedBytes;
                if (bytes > currentNet)
                {
                    throw new InvalidOperationException(
                        $"Cannot free {bytes} bytes on span '{spanId}'; only {currentNet} bytes are currently allocated.");
                }

                entry.FreedBytes += bytes;
                _totalFreedBytes += bytes;
            }
        }

        public MemoryAllocationSnapshot EndSpan(string spanId)
        {
            var threadEnd = _threadAllocatedBytesProvider();

            lock (_sync)
            {
                var entry = GetRequiredActive(spanId);
                _active.Remove(spanId);

                var threadDelta = Math.Max(0, threadEnd - entry.ThreadStartBytes);
                var snapshot = BuildSnapshot(entry, threadDelta);
                _completed.Add(snapshot);
                return snapshot;
            }
        }

        public MemoryAllocationSnapshot GetActiveSnapshot(string spanId)
        {
            var currentThreadBytes = _threadAllocatedBytesProvider();
            lock (_sync)
            {
                var entry = GetRequiredActive(spanId);
                var threadDelta = Math.Max(0, currentThreadBytes - entry.ThreadStartBytes);
                return BuildSnapshot(entry, threadDelta);
            }
        }

        public IReadOnlyList<MemoryAllocationSnapshot> GetCompletedSnapshots()
        {
            lock (_sync)
            {
                return _completed.ToList();
            }
        }

        public IReadOnlyList<MemoryAllocationSnapshot> GetBudgetViolations()
        {
            lock (_sync)
            {
                return _completed.Where(s => s.ExceededBudget).ToList();
            }
        }

        public IReadOnlyList<MemoryAllocationSnapshot> GetTopAllocators(int count)
        {
            if (count <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive.");
            }

            lock (_sync)
            {
                return _completed
                    .OrderByDescending(s => s.PeakBytes)
                    .ThenByDescending(s => s.AllocatedBytes)
                    .Take(count)
                    .ToList();
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                _active.Clear();
                _completed.Clear();
                _totalAllocatedBytes = 0;
                _totalFreedBytes = 0;
                _globalPeakNetBytes = 0;
            }
        }

        private ActiveAllocation GetRequiredActive(string spanId)
        {
            if (string.IsNullOrWhiteSpace(spanId))
            {
                throw new ArgumentException("Span ID cannot be null or whitespace.", nameof(spanId));
            }

            if (!_active.TryGetValue(spanId, out var entry))
            {
                throw new KeyNotFoundException($"No active allocation tracker found for span '{spanId}'.");
            }

            return entry;
        }

        private static MemoryAllocationSnapshot BuildSnapshot(ActiveAllocation entry, long threadDelta)
        {
            var net = entry.AllocatedBytes - entry.FreedBytes;
            return new MemoryAllocationSnapshot(
                entry.SpanId,
                entry.OperationName,
                entry.AllocatedBytes,
                entry.FreedBytes,
                net,
                entry.PeakBytes,
                entry.AllocationCount,
                entry.BudgetBytes,
                entry.ExceededBudget,
                threadDelta);
        }

        private sealed class ActiveAllocation
        {
            public ActiveAllocation(string spanId, string operationName, long? budgetBytes, long threadStartBytes)
            {
                SpanId = spanId;
                OperationName = operationName;
                BudgetBytes = budgetBytes;
                ThreadStartBytes = threadStartBytes;
            }

            public string SpanId { get; }
            public string OperationName { get; }
            public long? BudgetBytes { get; }
            public long ThreadStartBytes { get; }
            public long AllocatedBytes { get; set; }
            public long FreedBytes { get; set; }
            public long PeakBytes { get; set; }
            public int AllocationCount { get; set; }
            public bool ExceededBudget { get; set; }
        }
    }
}
