using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.Memory;

public enum WorkMemGrantStatus
{
    Granted = 0,
    PartialGrant = 1,
    Queued = 2
}

public sealed record WorkMemGrant(
    Guid GrantId,
    string QueryId,
    string OperatorId,
    long GrantedBytes,
    long DesiredBytes,
    long MinAcceptableBytes,
    double Weight,
    WorkMemGrantStatus Status);

public sealed record WorkMemSchedulerSnapshot(
    long TotalBudgetBytes,
    long AllocatableBudgetBytes,
    long ReservedBytes,
    long AllocatedBytes,
    long AvailableBytes,
    int ActiveGrantCount,
    int PendingRequestCount);

public sealed class WorkMemFairShareScheduler
{
    private sealed class ActiveEntry
    {
        public ActiveEntry(Guid id, string queryId, string operatorId, long granted, long desired, long minAcceptable, double weight)
        {
            Id = id;
            QueryId = queryId;
            OperatorId = operatorId;
            GrantedBytes = granted;
            DesiredBytes = desired;
            MinAcceptableBytes = minAcceptable;
            Weight = weight;
        }

        public Guid Id { get; }
        public string QueryId { get; }
        public string OperatorId { get; }
        public long GrantedBytes { get; set; }
        public long DesiredBytes { get; set; }
        public long MinAcceptableBytes { get; }
        public double Weight { get; }

        public WorkMemGrant ToRecord()
        {
            WorkMemGrantStatus status = GrantedBytes >= DesiredBytes ? WorkMemGrantStatus.Granted : WorkMemGrantStatus.PartialGrant;
            return new WorkMemGrant(Id, QueryId, OperatorId, GrantedBytes, DesiredBytes, MinAcceptableBytes, Weight, status);
        }
    }

    private sealed class PendingEntry
    {
        public PendingEntry(Guid id, string queryId, string operatorId, long desired, long minAcceptable, double weight, long sequence)
        {
            Id = id;
            QueryId = queryId;
            OperatorId = operatorId;
            DesiredBytes = desired;
            MinAcceptableBytes = minAcceptable;
            Weight = weight;
            Sequence = sequence;
        }

        public Guid Id { get; }
        public string QueryId { get; }
        public string OperatorId { get; }
        public long DesiredBytes { get; }
        public long MinAcceptableBytes { get; }
        public double Weight { get; }
        public long Sequence { get; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<Guid, ActiveEntry> _active = new();
    private readonly List<PendingEntry> _pending = new();
    private readonly long _totalBudgetBytes;
    private readonly long _allocatableBudgetBytes;
    private readonly long _minGrantBytes;
    private readonly long _maxGrantBytes;
    private long _allocatedBytes;
    private long _sequence;

    public WorkMemFairShareScheduler(
        long totalBudgetBytes,
        long minGrantBytes = 1024,
        long maxGrantBytes = long.MaxValue,
        double reserveRatio = 0.10)
    {
        if (totalBudgetBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(totalBudgetBytes), "Total budget must be positive.");
        if (minGrantBytes <= 0 || minGrantBytes > totalBudgetBytes)
            throw new ArgumentOutOfRangeException(nameof(minGrantBytes), "Min grant must be in (0, totalBudgetBytes].");
        if (maxGrantBytes < minGrantBytes)
            throw new ArgumentOutOfRangeException(nameof(maxGrantBytes), "Max grant must be >= min grant.");
        if (reserveRatio < 0 || reserveRatio >= 1.0)
            throw new ArgumentOutOfRangeException(nameof(reserveRatio), "Reserve ratio must be in [0, 1).");

        _totalBudgetBytes = totalBudgetBytes;
        long reserved = (long)Math.Floor(totalBudgetBytes * reserveRatio);
        _allocatableBudgetBytes = Math.Max(minGrantBytes, totalBudgetBytes - reserved);
        _minGrantBytes = minGrantBytes;
        _maxGrantBytes = Math.Min(maxGrantBytes, _allocatableBudgetBytes);
    }

    public WorkMemGrant Request(
        string queryId,
        string operatorId,
        long requestedBytes,
        double weight = 1.0,
        long minAcceptableBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(queryId))
            throw new ArgumentException("Query ID must not be empty.", nameof(queryId));
        if (string.IsNullOrWhiteSpace(operatorId))
            throw new ArgumentException("Operator ID must not be empty.", nameof(operatorId));
        if (requestedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedBytes), "Requested bytes must be positive.");
        if (weight <= 0 || double.IsNaN(weight) || double.IsInfinity(weight))
            throw new ArgumentOutOfRangeException(nameof(weight), "Weight must be a finite positive number.");
        if (minAcceptableBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(minAcceptableBytes), "Min acceptable bytes cannot be negative.");

        long cappedDesired = Math.Min(requestedBytes, _maxGrantBytes);
        long effectiveMin = minAcceptableBytes == 0 ? Math.Min(_minGrantBytes, cappedDesired) : Math.Min(minAcceptableBytes, cappedDesired);
        Guid id = Guid.NewGuid();

        lock (_gate)
        {
            long available = _allocatableBudgetBytes - _allocatedBytes;
            if (available >= effectiveMin)
            {
                long granted = Math.Min(available, cappedDesired);
                ActiveEntry entry = new(id, queryId, operatorId, granted, cappedDesired, effectiveMin, weight);
                _active.Add(id, entry);
                _allocatedBytes += granted;
                return entry.ToRecord();
            }

            PendingEntry pending = new(id, queryId, operatorId, cappedDesired, effectiveMin, weight, ++_sequence);
            _pending.Add(pending);
            return new WorkMemGrant(id, queryId, operatorId, 0, cappedDesired, effectiveMin, weight, WorkMemGrantStatus.Queued);
        }
    }

    public bool Release(Guid grantId)
    {
        lock (_gate)
        {
            if (!_active.Remove(grantId, out ActiveEntry? entry))
                return false;

            _allocatedBytes -= entry.GrantedBytes;
            SatisfyPendingLocked();
            return true;
        }
    }

    public bool CancelPending(Guid requestId)
    {
        lock (_gate)
        {
            int idx = _pending.FindIndex(p => p.Id == requestId);
            if (idx < 0)
                return false;
            _pending.RemoveAt(idx);
            return true;
        }
    }

    public WorkMemGrant Resize(Guid grantId, long newDesiredBytes)
    {
        if (newDesiredBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(newDesiredBytes), "New desired bytes must be positive.");

        lock (_gate)
        {
            if (!_active.TryGetValue(grantId, out ActiveEntry? entry))
                throw new KeyNotFoundException($"No active grant found for ID '{grantId}'.");

            long capped = Math.Min(newDesiredBytes, _maxGrantBytes);
            entry.DesiredBytes = capped;

            if (capped < entry.GrantedBytes)
            {
                long reclaimed = entry.GrantedBytes - capped;
                entry.GrantedBytes = capped;
                _allocatedBytes -= reclaimed;
                SatisfyPendingLocked();
            }
            else if (capped > entry.GrantedBytes)
            {
                long available = _allocatableBudgetBytes - _allocatedBytes;
                long extra = Math.Min(available, capped - entry.GrantedBytes);
                entry.GrantedBytes += extra;
                _allocatedBytes += extra;
            }

            return entry.ToRecord();
        }
    }

    public IReadOnlyList<WorkMemGrant> Rebalance()
    {
        lock (_gate)
        {
            if (_active.Count == 0)
                return Array.Empty<WorkMemGrant>();

            double totalWeight = _active.Values.Sum(a => a.Weight);
            Dictionary<Guid, long> targets = new(_active.Count);

            foreach (ActiveEntry entry in _active.Values)
            {
                long share = (long)Math.Floor(_allocatableBudgetBytes * (entry.Weight / totalWeight));
                long bounded = Math.Clamp(share, entry.MinAcceptableBytes, entry.DesiredBytes);
                targets[entry.Id] = bounded;
            }

            foreach (ActiveEntry entry in _active.Values)
            {
                long target = targets[entry.Id];
                if (entry.GrantedBytes > target)
                {
                    _allocatedBytes -= entry.GrantedBytes - target;
                    entry.GrantedBytes = target;
                }
            }

            foreach (ActiveEntry entry in _active.Values.OrderByDescending(a => a.Weight))
            {
                long target = targets[entry.Id];
                if (entry.GrantedBytes < target)
                {
                    long available = _allocatableBudgetBytes - _allocatedBytes;
                    long grantMore = Math.Min(available, target - entry.GrantedBytes);
                    entry.GrantedBytes += grantMore;
                    _allocatedBytes += grantMore;
                }
            }

            SatisfyPendingLocked();
            return _active.Values.Select(a => a.ToRecord()).ToArray();
        }
    }

    public IReadOnlyList<WorkMemGrant> GetActiveGrants(string? queryId = null)
    {
        lock (_gate)
        {
            IEnumerable<ActiveEntry> items = _active.Values;
            if (!string.IsNullOrWhiteSpace(queryId))
                items = items.Where(e => string.Equals(e.QueryId, queryId, StringComparison.Ordinal));
            return items.Select(e => e.ToRecord()).ToArray();
        }
    }

    public WorkMemSchedulerSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new WorkMemSchedulerSnapshot(
                _totalBudgetBytes,
                _allocatableBudgetBytes,
                _totalBudgetBytes - _allocatableBudgetBytes,
                _allocatedBytes,
                Math.Max(0, _allocatableBudgetBytes - _allocatedBytes),
                _active.Count,
                _pending.Count);
        }
    }

    private void SatisfyPendingLocked()
    {
        if (_pending.Count == 0)
            return;

        _pending.Sort((a, b) =>
        {
            int weightCmp = b.Weight.CompareTo(a.Weight);
            return weightCmp != 0 ? weightCmp : a.Sequence.CompareTo(b.Sequence);
        });

        for (int i = 0; i < _pending.Count;)
        {
            PendingEntry p = _pending[i];
            long available = _allocatableBudgetBytes - _allocatedBytes;
            if (available >= p.MinAcceptableBytes)
            {
                long grant = Math.Min(available, p.DesiredBytes);
                _active.Add(p.Id, new ActiveEntry(p.Id, p.QueryId, p.OperatorId, grant, p.DesiredBytes, p.MinAcceptableBytes, p.Weight));
                _allocatedBytes += grant;
                _pending.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }
    }
}
