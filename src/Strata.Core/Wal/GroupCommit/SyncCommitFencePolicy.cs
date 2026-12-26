using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Wal.GroupCommit;

public enum SyncCommitLevel : byte
{
    Off = 0,
    Local = 1,
    RemoteWrite = 2,
    RemoteFlush = 3,
    RemoteApply = 4
}

public enum SyncStandbySelectionMode : byte
{
    FirstN = 0,
    AnyN = 1,
    AllRequired = 2
}

public sealed record ReplicaSyncState(
    string ReplicaId,
    int Priority,
    long WriteLsn,
    long FlushLsn,
    long ApplyLsn,
    long LastHeartbeatTicks,
    bool IsConnected,
    bool IsSyncCandidate);

public sealed record SyncFenceDecision(
    long CommitLsn,
    SyncCommitLevel EffectiveLevel,
    bool IsSatisfied,
    bool LocalSatisfied,
    bool ReplicaQuorumSatisfied,
    long LocalFlushedLsn,
    long EffectiveReplicaQuorumLsn,
    int RequiredQuorumCount,
    int HealthySyncCandidateCount,
    IReadOnlyList<string> SatisfyingReplicas,
    IReadOnlyList<string> BlockingReplicas,
    bool DegradedToLocal);

public sealed record PendingSyncCommitWaiter(
    long TicketId,
    long TransactionId,
    long CommitLsn,
    SyncCommitLevel EffectiveLevel,
    long SubmittedAtTicks);

public sealed record ReleasedSyncCommit(
    long TicketId,
    long TransactionId,
    long CommitLsn,
    SyncCommitLevel EffectiveLevel,
    long WaitTicks,
    bool DegradedToLocal);

public sealed record SyncFencePolicyStats(
    SyncCommitLevel DefaultLevel,
    SyncStandbySelectionMode SelectionMode,
    int RequiredQuorumCount,
    long LocalStagedLsn,
    long LocalFlushedLsn,
    int RegisteredReplicaCount,
    int PendingWaiterCount,
    long TotalReleasedCommits,
    long TotalDegradedCommits,
    long MaxObservedWaitTicks);

/// <summary>
/// Enforces synchronous commit durability fences across local WAL flushes and
/// configurable replica quorums (First-N, Any-N, All-Required) up to RemoteApply.
/// </summary>
public sealed class SyncCommitFencePolicy
{
    private readonly object _sync = new();
    private readonly long _staleReplicaTimeoutTicks;
    private readonly bool _allowLocalFallbackOnQuorumLoss;
    private readonly Dictionary<string, ReplicaSyncState> _replicas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingSyncCommitWaiter> _waiters = new();

    private SyncCommitLevel _defaultLevel;
    private SyncStandbySelectionMode _selectionMode;
    private int _requiredQuorumCount;
    private long _localStagedLsn;
    private long _localFlushedLsn;
    private long _nextTicketId = 1;
    private long _totalReleasedCommits;
    private long _totalDegradedCommits;
    private long _maxObservedWaitTicks;

    public SyncCommitFencePolicy(
        SyncCommitLevel defaultLevel = SyncCommitLevel.Local,
        SyncStandbySelectionMode selectionMode = SyncStandbySelectionMode.AnyN,
        int requiredQuorumCount = 1,
        long staleReplicaTimeoutTicks = 10_000,
        bool allowLocalFallbackOnQuorumLoss = false)
    {
        if (!Enum.IsDefined(defaultLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultLevel), "Invalid sync commit level.");
        }
        if (!Enum.IsDefined(selectionMode))
        {
            throw new ArgumentOutOfRangeException(nameof(selectionMode), "Invalid standby selection mode.");
        }
        if (requiredQuorumCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(requiredQuorumCount), "Required quorum count must be >= 1.");
        }
        if (staleReplicaTimeoutTicks < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(staleReplicaTimeoutTicks),
                "Stale replica timeout ticks must be >= 1.");
        }

        _defaultLevel = defaultLevel;
        _selectionMode = selectionMode;
        _requiredQuorumCount = requiredQuorumCount;
        _staleReplicaTimeoutTicks = staleReplicaTimeoutTicks;
        _allowLocalFallbackOnQuorumLoss = allowLocalFallbackOnQuorumLoss;
    }

    public long StaleReplicaTimeoutTicks => _staleReplicaTimeoutTicks;
    public bool AllowLocalFallbackOnQuorumLoss => _allowLocalFallbackOnQuorumLoss;

    public SyncCommitLevel DefaultLevel
    {
        get
        {
            lock (_sync)
            {
                return _defaultLevel;
            }
        }
    }

    public void UpdatePolicy(
        SyncCommitLevel defaultLevel,
        SyncStandbySelectionMode selectionMode,
        int requiredQuorumCount)
    {
        if (!Enum.IsDefined(defaultLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultLevel), "Invalid sync commit level.");
        }
        if (!Enum.IsDefined(selectionMode))
        {
            throw new ArgumentOutOfRangeException(nameof(selectionMode), "Invalid standby selection mode.");
        }
        if (requiredQuorumCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(requiredQuorumCount), "Required quorum count must be >= 1.");
        }

        lock (_sync)
        {
            _defaultLevel = defaultLevel;
            _selectionMode = selectionMode;
            _requiredQuorumCount = requiredQuorumCount;
        }
    }

    public void RegisterOrUpdateReplica(
        string replicaId,
        int priority = 1,
        bool isSyncCandidate = true,
        bool isConnected = true,
        long currentTicks = 0)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica ID cannot be empty or whitespace.", nameof(replicaId));
        }
        if (priority < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(priority), "Priority cannot be negative.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        string trimmedId = replicaId.Trim();
        lock (_sync)
        {
            if (_replicas.TryGetValue(trimmedId, out ReplicaSyncState? existing))
            {
                _replicas[trimmedId] = existing with
                {
                    Priority = priority,
                    IsSyncCandidate = isSyncCandidate,
                    IsConnected = isConnected,
                    LastHeartbeatTicks = currentTicks
                };
            }
            else
            {
                _replicas[trimmedId] = new ReplicaSyncState(
                    trimmedId,
                    priority,
                    0L,
                    0L,
                    0L,
                    currentTicks,
                    isConnected,
                    isSyncCandidate);
            }
        }
    }

    public bool RemoveReplica(string replicaId)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica ID cannot be empty or whitespace.", nameof(replicaId));
        }

        lock (_sync)
        {
            return _replicas.Remove(replicaId.Trim());
        }
    }

    public bool MarkReplicaDisconnected(string replicaId)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica ID cannot be empty or whitespace.", nameof(replicaId));
        }

        string key = replicaId.Trim();
        lock (_sync)
        {
            if (!_replicas.TryGetValue(key, out ReplicaSyncState? existing))
            {
                return false;
            }
            _replicas[key] = existing with { IsConnected = false };
            return true;
        }
    }

    public void ReportReplicaProgress(
        string replicaId,
        long writeLsn,
        long flushLsn,
        long applyLsn,
        long currentTicks)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica ID cannot be empty or whitespace.", nameof(replicaId));
        }
        if (writeLsn < 0 || flushLsn < 0 || applyLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(writeLsn), "Replica LSNs cannot be negative.");
        }
        if (applyLsn > flushLsn || flushLsn > writeLsn)
        {
            throw new ArgumentException(
                $"Replica causal invariant violated (apply={applyLsn} <= flush={flushLsn} <= write={writeLsn}).");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        string key = replicaId.Trim();
        lock (_sync)
        {
            if (!_replicas.TryGetValue(key, out ReplicaSyncState? existing))
            {
                throw new InvalidOperationException($"Replica '{key}' is not registered.");
            }
            if (writeLsn < existing.WriteLsn || flushLsn < existing.FlushLsn || applyLsn < existing.ApplyLsn)
            {
                throw new InvalidOperationException(
                    $"Replica '{key}' LSN cannot regress below ({existing.WriteLsn}/{existing.FlushLsn}/{existing.ApplyLsn}).");
            }

            _replicas[key] = existing with
            {
                WriteLsn = writeLsn,
                FlushLsn = flushLsn,
                ApplyLsn = applyLsn,
                LastHeartbeatTicks = currentTicks,
                IsConnected = true
            };
        }
    }

    public void AdvanceLocalStaged(long stagedLsn)
    {
        if (stagedLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stagedLsn), "Staged LSN cannot be negative.");
        }

        lock (_sync)
        {
            if (stagedLsn < _localStagedLsn)
            {
                throw new InvalidOperationException(
                    $"Local staged LSN ({stagedLsn}) cannot regress below {_localStagedLsn}.");
            }
            _localStagedLsn = stagedLsn;
        }
    }

    public void AdvanceLocalFlush(long flushedLsn)
    {
        if (flushedLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flushedLsn), "Flushed LSN cannot be negative.");
        }

        lock (_sync)
        {
            if (flushedLsn < _localFlushedLsn)
            {
                throw new InvalidOperationException(
                    $"Local flushed LSN ({flushedLsn}) cannot regress below {_localFlushedLsn}.");
            }
            _localFlushedLsn = flushedLsn;
            if (_localStagedLsn < flushedLsn)
            {
                _localStagedLsn = flushedLsn;
            }
        }
    }

    public SyncFenceDecision EvaluateFence(
        long commitLsn,
        long currentTicks,
        SyncCommitLevel? levelOverride = null)
    {
        if (commitLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(commitLsn), "Commit LSN must be >= 1.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (levelOverride.HasValue && !Enum.IsDefined(levelOverride.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(levelOverride), "Invalid sync commit level override.");
        }

        lock (_sync)
        {
            return EvaluateFenceUnsafe(commitLsn, currentTicks, levelOverride ?? _defaultLevel);
        }
    }

    public PendingSyncCommitWaiter AwaitFence(
        long transactionId,
        long commitLsn,
        long currentTicks,
        SyncCommitLevel? levelOverride = null)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Transaction ID must be > 0.");
        }
        if (commitLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(commitLsn), "Commit LSN must be >= 1.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (levelOverride.HasValue && !Enum.IsDefined(levelOverride.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(levelOverride), "Invalid sync commit level override.");
        }

        lock (_sync)
        {
            PendingSyncCommitWaiter waiter = new(
                _nextTicketId++,
                transactionId,
                commitLsn,
                levelOverride ?? _defaultLevel,
                currentTicks);
            _waiters.Add(waiter);
            return waiter;
        }
    }

    public IReadOnlyList<ReleasedSyncCommit> ReleaseSatisfiedCommits(long currentTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            if (_waiters.Count == 0)
            {
                return Array.Empty<ReleasedSyncCommit>();
            }

            List<PendingSyncCommitWaiter> ordered = _waiters
                .OrderBy(static w => w.CommitLsn)
                .ThenBy(static w => w.TicketId)
                .ToList();

            List<ReleasedSyncCommit> released = new();
            HashSet<long> releasedTicketIds = new();

            foreach (PendingSyncCommitWaiter waiter in ordered)
            {
                SyncFenceDecision decision = EvaluateFenceUnsafe(
                    waiter.CommitLsn,
                    currentTicks,
                    waiter.EffectiveLevel);
                if (!decision.IsSatisfied)
                {
                    continue;
                }

                long waitTicks = Math.Max(0L, currentTicks - waiter.SubmittedAtTicks);
                if (waitTicks > _maxObservedWaitTicks)
                {
                    _maxObservedWaitTicks = waitTicks;
                }

                _totalReleasedCommits += 1;
                if (decision.DegradedToLocal)
                {
                    _totalDegradedCommits += 1;
                }

                released.Add(new ReleasedSyncCommit(
                    waiter.TicketId,
                    waiter.TransactionId,
                    waiter.CommitLsn,
                    waiter.EffectiveLevel,
                    waitTicks,
                    decision.DegradedToLocal));
                releasedTicketIds.Add(waiter.TicketId);
            }

            if (releasedTicketIds.Count > 0)
            {
                _waiters.RemoveAll(w => releasedTicketIds.Contains(w.TicketId));
            }

            return released;
        }
    }

    public IReadOnlyList<PendingSyncCommitWaiter> FindTimedOutWaiters(long currentTicks, long maxWaitTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (maxWaitTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWaitTicks), "Max wait ticks cannot be negative.");
        }

        lock (_sync)
        {
            return _waiters
                .Where(w => currentTicks - w.SubmittedAtTicks >= maxWaitTicks)
                .OrderBy(static w => w.SubmittedAtTicks)
                .ThenBy(static w => w.TicketId)
                .ToList();
        }
    }

    public bool CancelWaiter(long ticketId)
    {
        lock (_sync)
        {
            int removed = _waiters.RemoveAll(w => w.TicketId == ticketId);
            return removed > 0;
        }
    }

    public long ComputeSafeClusterSyncLsn(long currentTicks, SyncCommitLevel? levelOverride = null)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (levelOverride.HasValue && !Enum.IsDefined(levelOverride.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(levelOverride), "Invalid sync commit level override.");
        }

        lock (_sync)
        {
            SyncCommitLevel level = levelOverride ?? _defaultLevel;
            if (level == SyncCommitLevel.Off)
            {
                return _localStagedLsn;
            }
            if (level == SyncCommitLevel.Local)
            {
                return _localFlushedLsn;
            }

            SyncFenceDecision probe = EvaluateFenceUnsafe(Math.Max(1L, _localFlushedLsn), currentTicks, level);
            if (probe.DegradedToLocal)
            {
                return _localFlushedLsn;
            }
            return Math.Min(_localFlushedLsn, probe.EffectiveReplicaQuorumLsn);
        }
    }

    public IReadOnlyList<ReplicaSyncState> GetReplicasSnapshot()
    {
        lock (_sync)
        {
            return _replicas.Values
                .OrderBy(static r => r.Priority)
                .ThenBy(static r => r.ReplicaId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public SyncFencePolicyStats GetStats()
    {
        lock (_sync)
        {
            return new SyncFencePolicyStats(
                _defaultLevel,
                _selectionMode,
                _requiredQuorumCount,
                _localStagedLsn,
                _localFlushedLsn,
                _replicas.Count,
                _waiters.Count,
                _totalReleasedCommits,
                _totalDegradedCommits,
                _maxObservedWaitTicks);
        }
    }

    private SyncFenceDecision EvaluateFenceUnsafe(long commitLsn, long currentTicks, SyncCommitLevel level)
    {
        if (level == SyncCommitLevel.Off)
        {
            return new SyncFenceDecision(
                commitLsn,
                level,
                IsSatisfied: true,
                LocalSatisfied: true,
                ReplicaQuorumSatisfied: true,
                _localFlushedLsn,
                commitLsn,
                0,
                0,
                Array.Empty<string>(),
                Array.Empty<string>(),
                DegradedToLocal: false);
        }

        bool localSatisfied = _localFlushedLsn >= commitLsn;
        if (level == SyncCommitLevel.Local)
        {
            return new SyncFenceDecision(
                commitLsn,
                level,
                IsSatisfied: localSatisfied,
                LocalSatisfied: localSatisfied,
                ReplicaQuorumSatisfied: true,
                _localFlushedLsn,
                _localFlushedLsn,
                0,
                0,
                Array.Empty<string>(),
                Array.Empty<string>(),
                DegradedToLocal: false);
        }

        List<ReplicaSyncState> allSyncCandidates = _replicas.Values
            .Where(static r => r.IsSyncCandidate)
            .ToList();

        List<ReplicaSyncState> healthySyncCandidates = allSyncCandidates
            .Where(r => r.IsConnected && (currentTicks - r.LastHeartbeatTicks) <= _staleReplicaTimeoutTicks)
            .ToList();

        int neededCount = _selectionMode == SyncStandbySelectionMode.AllRequired
            ? allSyncCandidates.Count
            : _requiredQuorumCount;

        if (neededCount == 0 || healthySyncCandidates.Count < neededCount)
        {
            List<string> missingIds = allSyncCandidates
                .Where(c => !healthySyncCandidates.Any(h => string.Equals(h.ReplicaId, c.ReplicaId, StringComparison.OrdinalIgnoreCase)))
                .Select(static c => c.ReplicaId)
                .ToList();

            bool degraded = _allowLocalFallbackOnQuorumLoss;
            return new SyncFenceDecision(
                commitLsn,
                level,
                IsSatisfied: degraded && localSatisfied,
                LocalSatisfied: localSatisfied,
                ReplicaQuorumSatisfied: degraded,
                _localFlushedLsn,
                0L,
                neededCount,
                healthySyncCandidates.Count,
                Array.Empty<string>(),
                missingIds,
                DegradedToLocal: degraded);
        }

        List<ReplicaSyncState> selected = SelectQuorumSet(healthySyncCandidates, level, neededCount);
        long effectiveQuorumLsn = selected.Min(r => GetStageLsn(r, level));

        List<string> satisfying = new();
        List<string> blocking = new();
        foreach (ReplicaSyncState replica in selected)
        {
            if (GetStageLsn(replica, level) >= commitLsn)
            {
                satisfying.Add(replica.ReplicaId);
            }
            else
            {
                blocking.Add(replica.ReplicaId);
            }
        }

        bool replicaSatisfied = effectiveQuorumLsn >= commitLsn;
        return new SyncFenceDecision(
            commitLsn,
            level,
            IsSatisfied: localSatisfied && replicaSatisfied,
            LocalSatisfied: localSatisfied,
            ReplicaQuorumSatisfied: replicaSatisfied,
            _localFlushedLsn,
            effectiveQuorumLsn,
            neededCount,
            healthySyncCandidates.Count,
            satisfying,
            blocking,
            DegradedToLocal: false);
    }

    private List<ReplicaSyncState> SelectQuorumSet(
        List<ReplicaSyncState> healthyCandidates,
        SyncCommitLevel level,
        int neededCount)
    {
        if (_selectionMode == SyncStandbySelectionMode.AllRequired)
        {
            return healthyCandidates
                .OrderBy(static r => r.Priority)
                .ThenBy(static r => r.ReplicaId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (_selectionMode == SyncStandbySelectionMode.FirstN)
        {
            return healthyCandidates
                .OrderBy(static r => r.Priority)
                .ThenBy(static r => r.ReplicaId, StringComparer.OrdinalIgnoreCase)
                .Take(neededCount)
                .ToList();
        }

        return healthyCandidates
            .OrderByDescending(r => GetStageLsn(r, level))
            .ThenBy(static r => r.Priority)
            .ThenBy(static r => r.ReplicaId, StringComparer.OrdinalIgnoreCase)
            .Take(neededCount)
            .ToList();
    }

    private static long GetStageLsn(ReplicaSyncState replica, SyncCommitLevel level)
    {
        return level switch
        {
            SyncCommitLevel.RemoteWrite => replica.WriteLsn,
            SyncCommitLevel.RemoteFlush => replica.FlushLsn,
            SyncCommitLevel.RemoteApply => replica.ApplyLsn,
            _ => replica.FlushLsn
        };
    }
}
