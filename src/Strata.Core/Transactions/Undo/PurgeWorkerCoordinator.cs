using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Transactions.Undo;

public readonly record struct PurgeWorkItem(
    int SegmentId,
    long TxId,
    int FirstPageId,
    int LastPageId,
    int EstimatedRecords,
    long EnqueuedAtSeq);

public readonly record struct PurgeClaim(
    string WorkerId,
    PurgeWorkItem Item,
    DateTimeOffset ClaimedAtUtc);

public readonly record struct PurgeWorkerStats(
    long TotalEnqueued,
    long TotalCompleted,
    long TotalAbandoned,
    long TotalStaleReclaimed,
    long ReclaimedBytes,
    long ReclaimedRecords,
    int PendingItems,
    int InFlightItems,
    int ActiveWorkers,
    long ReadViewWatermark);

public sealed class PurgeWorkerCoordinator
{
    private readonly Lock _sync = new();
    private readonly int _maxConcurrentWorkers;
    private readonly bool _exclusivePerSegment;
    private readonly List<PurgeWorkItem> _pending = new();
    private readonly HashSet<(int SegmentId, long TxId)> _knownKeys = new();
    private readonly Dictionary<(int SegmentId, long TxId), PurgeClaim> _inFlight = new();
    private readonly Dictionary<string, int> _activeWorkerCounts = new(StringComparer.Ordinal);
    private readonly HashSet<int> _lockedSegments = new();
    private long _readViewWatermark;
    private long _totalEnqueued;
    private long _totalCompleted;
    private long _totalAbandoned;
    private long _totalStaleReclaimed;
    private long _reclaimedBytes;
    private long _reclaimedRecords;

    public PurgeWorkerCoordinator(int maxConcurrentWorkers = 4, bool exclusivePerSegment = true)
    {
        if (maxConcurrentWorkers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentWorkers), "Max concurrent workers must be positive.");
        }

        _maxConcurrentWorkers = maxConcurrentWorkers;
        _exclusivePerSegment = exclusivePerSegment;
    }

    public int MaxConcurrentWorkers => _maxConcurrentWorkers;

    public bool ExclusivePerSegment => _exclusivePerSegment;

    public long ReadViewWatermark
    {
        get
        {
            lock (_sync)
            {
                return _readViewWatermark;
            }
        }
    }

    public void UpdateReadViewWatermark(long oldestActiveTxId)
    {
        if (oldestActiveTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(oldestActiveTxId), "Read-view watermark cannot be negative.");
        }

        lock (_sync)
        {
            if (oldestActiveTxId < _readViewWatermark)
            {
                throw new InvalidOperationException(
                    $"Read-view watermark cannot regress from {_readViewWatermark} to {oldestActiveTxId}.");
            }

            _readViewWatermark = oldestActiveTxId;
        }
    }

    public void EnqueueHistory(PurgeWorkItem item)
    {
        if (item.SegmentId < 0 || item.TxId <= 0 || item.FirstPageId < 0 || item.LastPageId < 0 || item.EstimatedRecords < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(item), "Purge work item contains invalid negative or non-positive identifiers.");
        }

        lock (_sync)
        {
            var key = (item.SegmentId, item.TxId);
            if (!_knownKeys.Add(key))
            {
                throw new InvalidOperationException($"History entry for segment {item.SegmentId}, tx {item.TxId} is already tracked.");
            }

            _pending.Add(item);
            _pending.Sort(static (a, b) =>
            {
                int cmp = a.TxId.CompareTo(b.TxId);
                return cmp != 0 ? cmp : a.EnqueuedAtSeq.CompareTo(b.EnqueuedAtSeq);
            });
            _totalEnqueued++;
        }
    }

    public bool TryClaimNextBatch(
        string workerId,
        int maxItems,
        DateTimeOffset nowUtc,
        out IReadOnlyList<PurgeClaim> claims)
    {
        if (string.IsNullOrWhiteSpace(workerId))
        {
            throw new ArgumentException("Worker ID must not be empty.", nameof(workerId));
        }

        if (maxItems <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems), "Batch size must be positive.");
        }

        lock (_sync)
        {
            bool workerAlreadyActive = _activeWorkerCounts.ContainsKey(workerId);
            if (!workerAlreadyActive && _activeWorkerCounts.Count >= _maxConcurrentWorkers)
            {
                claims = Array.Empty<PurgeClaim>();
                return false;
            }

            var selected = new List<PurgeClaim>();
            for (int i = 0; i < _pending.Count && selected.Count < maxItems; i++)
            {
                PurgeWorkItem item = _pending[i];
                if (item.TxId >= _readViewWatermark)
                {
                    break;
                }

                if (_exclusivePerSegment && _lockedSegments.Contains(item.SegmentId))
                {
                    bool ownedBySameWorker = _inFlight.Values.Any(c => c.Item.SegmentId == item.SegmentId && c.WorkerId == workerId);
                    if (!ownedBySameWorker)
                    {
                        continue;
                    }
                }

                var claim = new PurgeClaim(workerId, item, nowUtc);
                selected.Add(claim);
                _inFlight[(item.SegmentId, item.TxId)] = claim;
                _lockedSegments.Add(item.SegmentId);
                _pending.RemoveAt(i);
                i--;
            }

            if (selected.Count == 0)
            {
                claims = Array.Empty<PurgeClaim>();
                return false;
            }

            _activeWorkerCounts[workerId] = _activeWorkerCounts.GetValueOrDefault(workerId) + selected.Count;
            claims = selected;
            return true;
        }
    }

    public void CompleteBatch(string workerId, IReadOnlyList<PurgeClaim> claims, long reclaimedBytes, long reclaimedRecords)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (string.IsNullOrWhiteSpace(workerId))
        {
            throw new ArgumentException("Worker ID must not be empty.", nameof(workerId));
        }

        if (reclaimedBytes < 0 || reclaimedRecords < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(reclaimedBytes), "Reclaimed metrics cannot be negative.");
        }

        lock (_sync)
        {
            foreach (PurgeClaim claim in claims)
            {
                var key = (claim.Item.SegmentId, claim.Item.TxId);
                if (!_inFlight.TryGetValue(key, out PurgeClaim active) || !string.Equals(active.WorkerId, workerId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Worker '{workerId}' does not own claim for segment {claim.Item.SegmentId}, tx {claim.Item.TxId}.");
                }

                _inFlight.Remove(key);
                _knownKeys.Remove(key);
                ReleaseSegmentLockIfUnusedCore(claim.Item.SegmentId);
                DecrementWorkerCountCore(workerId);
                _totalCompleted++;
            }

            _reclaimedBytes += reclaimedBytes;
            _reclaimedRecords += reclaimedRecords;
        }
    }

    public int AbandonClaims(string workerId, IReadOnlyList<PurgeClaim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (string.IsNullOrWhiteSpace(workerId))
        {
            throw new ArgumentException("Worker ID must not be empty.", nameof(workerId));
        }

        lock (_sync)
        {
            int abandoned = 0;
            foreach (PurgeClaim claim in claims)
            {
                var key = (claim.Item.SegmentId, claim.Item.TxId);
                if (!_inFlight.TryGetValue(key, out PurgeClaim active) || !string.Equals(active.WorkerId, workerId, StringComparison.Ordinal))
                {
                    continue;
                }

                RequeueClaimCore(key, active);
                abandoned++;
                _totalAbandoned++;
            }

            if (abandoned > 0)
            {
                _pending.Sort(static (a, b) =>
                {
                    int cmp = a.TxId.CompareTo(b.TxId);
                    return cmp != 0 ? cmp : a.EnqueuedAtSeq.CompareTo(b.EnqueuedAtSeq);
                });
            }

            return abandoned;
        }
    }

    public int ReclaimStaleClaims(TimeSpan maxAge, DateTimeOffset nowUtc)
    {
        if (maxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "Max age must be positive.");
        }

        lock (_sync)
        {
            var stale = _inFlight
                .Where(kv => nowUtc - kv.Value.ClaimedAtUtc >= maxAge)
                .ToArray();

            foreach (var pair in stale)
            {
                RequeueClaimCore(pair.Key, pair.Value);
                _totalStaleReclaimed++;
            }

            if (stale.Length > 0)
            {
                _pending.Sort(static (a, b) =>
                {
                    int cmp = a.TxId.CompareTo(b.TxId);
                    return cmp != 0 ? cmp : a.EnqueuedAtSeq.CompareTo(b.EnqueuedAtSeq);
                });
            }

            return stale.Length;
        }
    }

    public PurgeWorkerStats GetStats()
    {
        lock (_sync)
        {
            return new PurgeWorkerStats(
                _totalEnqueued,
                _totalCompleted,
                _totalAbandoned,
                _totalStaleReclaimed,
                _reclaimedBytes,
                _reclaimedRecords,
                _pending.Count,
                _inFlight.Count,
                _activeWorkerCounts.Count,
                _readViewWatermark);
        }
    }

    private void RequeueClaimCore((int SegmentId, long TxId) key, PurgeClaim claim)
    {
        _inFlight.Remove(key);
        _pending.Add(claim.Item);
        ReleaseSegmentLockIfUnusedCore(claim.Item.SegmentId);
        DecrementWorkerCountCore(claim.WorkerId);
    }

    private void ReleaseSegmentLockIfUnusedCore(int segmentId)
    {
        if (!_inFlight.Values.Any(c => c.Item.SegmentId == segmentId))
        {
            _lockedSegments.Remove(segmentId);
        }
    }

    private void DecrementWorkerCountCore(string workerId)
    {
        if (!_activeWorkerCounts.TryGetValue(workerId, out int count))
        {
            return;
        }

        if (count <= 1)
        {
            _activeWorkerCounts.Remove(workerId);
        }
        else
        {
            _activeWorkerCounts[workerId] = count - 1;
        }
    }
}
