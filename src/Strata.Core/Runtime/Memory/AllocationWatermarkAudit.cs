using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.Memory;

public sealed record ScopeAllocationRecord(
    string ScopeId,
    string Category,
    long CurrentBytes,
    long PeakBytes,
    long LowWatermarkBytes,
    long CumulativeAllocatedBytes,
    long CumulativeReleasedBytes,
    long AllocationCount,
    bool IsClosed,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUpdatedAt);

public sealed record LeakSuspect(string ScopeId, string Category, long ResidualBytes, TimeSpan Age, bool IsClosed);

public sealed record AllocationSpike(string ScopeId, string Category, long Bytes, double BaselineBytes, DateTimeOffset Timestamp);

public sealed record WatermarkAuditReport(
    DateTimeOffset GeneratedAt,
    long TotalCurrentBytes,
    long GlobalPeakBytes,
    int ActiveScopeCount,
    int ClosedScopeCount,
    IReadOnlyList<LeakSuspect> LeakSuspects,
    IReadOnlyList<AllocationSpike> Spikes,
    IReadOnlyList<ScopeAllocationRecord> TopConsumers,
    IReadOnlyDictionary<string, long> CategoryTotals);

public sealed class AllocationWatermarkAudit
{
    private sealed class MutableScope
    {
        public MutableScope(string scopeId, string category, DateTimeOffset now)
        {
            ScopeId = scopeId;
            Category = category;
            CreatedAt = now;
            LastUpdatedAt = now;
            LowWatermarkBytes = 0;
        }

        public string ScopeId { get; }
        public string Category { get; }
        public long CurrentBytes { get; set; }
        public long PeakBytes { get; set; }
        public long LowWatermarkBytes { get; set; }
        public long CumulativeAllocatedBytes { get; set; }
        public long CumulativeReleasedBytes { get; set; }
        public long AllocationCount { get; set; }
        public bool IsClosed { get; set; }
        public DateTimeOffset CreatedAt { get; }
        public DateTimeOffset LastUpdatedAt { get; set; }
        public double BaselineEma { get; set; }

        public ScopeAllocationRecord ToRecord() => new(
            ScopeId,
            Category,
            CurrentBytes,
            PeakBytes,
            LowWatermarkBytes,
            CumulativeAllocatedBytes,
            CumulativeReleasedBytes,
            AllocationCount,
            IsClosed,
            CreatedAt,
            LastUpdatedAt);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, MutableScope> _scopes = new(StringComparer.Ordinal);
    private readonly Queue<AllocationSpike> _spikes = new();
    private readonly long _leakThresholdBytes;
    private readonly double _spikeMultiplier;
    private readonly long _minSpikeBytes;
    private readonly int _maxTrackedSpikes;
    private readonly Func<DateTimeOffset> _clock;
    private long _totalCurrentBytes;
    private long _globalPeakBytes;

    public AllocationWatermarkAudit(
        long leakThresholdBytes = 1024,
        double spikeMultiplier = 4.0,
        long minSpikeBytes = 64 * 1024,
        int maxTrackedSpikes = 64,
        Func<DateTimeOffset>? clock = null)
    {
        if (leakThresholdBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(leakThresholdBytes), "Leak threshold cannot be negative.");
        if (spikeMultiplier <= 1.0)
            throw new ArgumentOutOfRangeException(nameof(spikeMultiplier), "Spike multiplier must be > 1.0.");
        if (minSpikeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(minSpikeBytes), "Min spike bytes must be positive.");
        if (maxTrackedSpikes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTrackedSpikes), "Max tracked spikes must be positive.");

        _leakThresholdBytes = leakThresholdBytes;
        _spikeMultiplier = spikeMultiplier;
        _minSpikeBytes = minSpikeBytes;
        _maxTrackedSpikes = maxTrackedSpikes;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public long TotalCurrentBytes { get { lock (_gate) return _totalCurrentBytes; } }
    public long GlobalPeakBytes { get { lock (_gate) return _globalPeakBytes; } }

    public ScopeAllocationRecord RecordAllocation(string scopeId, string category, long bytes)
    {
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new ArgumentException("Scope ID must not be empty.", nameof(scopeId));
        if (string.IsNullOrWhiteSpace(category))
            throw new ArgumentException("Category must not be empty.", nameof(category));
        if (bytes < 0)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Allocation bytes cannot be negative.");

        lock (_gate)
        {
            DateTimeOffset now = _clock();
            if (!_scopes.TryGetValue(scopeId, out MutableScope? scope))
            {
                scope = new MutableScope(scopeId, category, now);
                _scopes.Add(scopeId, scope);
            }

            if (scope.AllocationCount > 0 && bytes >= _minSpikeBytes && scope.BaselineEma > 0 && bytes >= scope.BaselineEma * _spikeMultiplier)
            {
                _spikes.Enqueue(new AllocationSpike(scopeId, scope.Category, bytes, scope.BaselineEma, now));
                while (_spikes.Count > _maxTrackedSpikes)
                    _spikes.Dequeue();
            }

            scope.BaselineEma = scope.AllocationCount == 0 ? bytes : (scope.BaselineEma * 0.7) + (bytes * 0.3);
            scope.CurrentBytes += bytes;
            scope.CumulativeAllocatedBytes += bytes;
            scope.AllocationCount++;
            scope.LastUpdatedAt = now;
            if (scope.CurrentBytes > scope.PeakBytes)
                scope.PeakBytes = scope.CurrentBytes;

            _totalCurrentBytes += bytes;
            if (_totalCurrentBytes > _globalPeakBytes)
                _globalPeakBytes = _totalCurrentBytes;

            return scope.ToRecord();
        }
    }

    public ScopeAllocationRecord RecordRelease(string scopeId, long bytes, bool strict = true)
    {
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new ArgumentException("Scope ID must not be empty.", nameof(scopeId));
        if (bytes < 0)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Release bytes cannot be negative.");

        lock (_gate)
        {
            if (!_scopes.TryGetValue(scopeId, out MutableScope? scope))
                throw new KeyNotFoundException($"Scope '{scopeId}' has not been registered.");

            if (strict && bytes > scope.CurrentBytes)
                throw new InvalidOperationException($"Cannot release {bytes} bytes from scope '{scopeId}' holding only {scope.CurrentBytes} bytes.");

            long applied = Math.Min(bytes, scope.CurrentBytes);
            scope.CurrentBytes -= applied;
            scope.CumulativeReleasedBytes += applied;
            scope.LastUpdatedAt = _clock();
            if (scope.CurrentBytes < scope.LowWatermarkBytes)
                scope.LowWatermarkBytes = scope.CurrentBytes;

            _totalCurrentBytes = Math.Max(0, _totalCurrentBytes - applied);
            return scope.ToRecord();
        }
    }

    public ScopeAllocationRecord CloseScope(string scopeId)
    {
        if (string.IsNullOrWhiteSpace(scopeId))
            throw new ArgumentException("Scope ID must not be empty.", nameof(scopeId));

        lock (_gate)
        {
            if (!_scopes.TryGetValue(scopeId, out MutableScope? scope))
                throw new KeyNotFoundException($"Scope '{scopeId}' has not been registered.");

            scope.IsClosed = true;
            scope.LastUpdatedAt = _clock();
            return scope.ToRecord();
        }
    }

    public IReadOnlyList<LeakSuspect> FindLeakSuspects(TimeSpan minAge, long? minResidualBytes = null)
    {
        if (minAge < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minAge), "Minimum age cannot be negative.");

        long threshold = minResidualBytes ?? _leakThresholdBytes;
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            return _scopes.Values
                .Where(s => s.CurrentBytes >= threshold && (s.IsClosed || now - s.CreatedAt >= minAge))
                .OrderByDescending(s => s.CurrentBytes)
                .Select(s => new LeakSuspect(s.ScopeId, s.Category, s.CurrentBytes, now - s.CreatedAt, s.IsClosed))
                .ToArray();
        }
    }

    public IReadOnlyList<ScopeAllocationRecord> GetTopConsumers(int count = 10)
    {
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive.");

        lock (_gate)
        {
            return _scopes.Values
                .OrderByDescending(s => s.PeakBytes)
                .ThenByDescending(s => s.CurrentBytes)
                .Take(count)
                .Select(s => s.ToRecord())
                .ToArray();
        }
    }

    public IReadOnlyDictionary<string, long> GetCategoryTotals()
    {
        lock (_gate)
        {
            return _scopes.Values
                .GroupBy(s => s.Category, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(s => s.CurrentBytes), StringComparer.Ordinal);
        }
    }

    public WatermarkAuditReport BuildReport(TimeSpan leakMinAge, int topConsumerCount = 10)
    {
        if (topConsumerCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(topConsumerCount), "Top consumer count must be positive.");

        lock (_gate)
        {
            DateTimeOffset now = _clock();
            LeakSuspect[] leaks = _scopes.Values
                .Where(s => s.CurrentBytes >= _leakThresholdBytes && (s.IsClosed || now - s.CreatedAt >= leakMinAge))
                .OrderByDescending(s => s.CurrentBytes)
                .Select(s => new LeakSuspect(s.ScopeId, s.Category, s.CurrentBytes, now - s.CreatedAt, s.IsClosed))
                .ToArray();

            ScopeAllocationRecord[] top = _scopes.Values
                .OrderByDescending(s => s.PeakBytes)
                .Take(topConsumerCount)
                .Select(s => s.ToRecord())
                .ToArray();

            Dictionary<string, long> byCategory = _scopes.Values
                .GroupBy(s => s.Category, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(s => s.CurrentBytes), StringComparer.Ordinal);

            return new WatermarkAuditReport(
                now,
                _totalCurrentBytes,
                _globalPeakBytes,
                _scopes.Values.Count(s => !s.IsClosed),
                _scopes.Values.Count(s => s.IsClosed),
                leaks,
                _spikes.ToArray(),
                top,
                byCategory);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _scopes.Clear();
            _spikes.Clear();
            _totalCurrentBytes = 0;
            _globalPeakBytes = 0;
        }
    }
}
