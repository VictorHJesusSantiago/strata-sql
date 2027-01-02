using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Pipeline;

public enum CommitLeaderState
{
    Idle = 0,
    Collecting = 1,
    Flushing = 2
}

public enum CommitParticipantRole
{
    Leader = 0,
    Follower = 1
}

public sealed record GroupCommitRequest(
    long TransactionId,
    long Lsn,
    int PayloadBytes,
    long EnqueuedAtTicks,
    bool Urgent = false);

public sealed record GroupCommitAssignment(
    long BatchId,
    long LeadershipTerm,
    CommitParticipantRole Role,
    int QueuePosition,
    long TransactionId,
    long Lsn);

public sealed record GroupCommitBatch(
    long BatchId,
    long LeadershipTerm,
    long FormedAtTicks,
    long MaxLsn,
    int TotalBytes,
    IReadOnlyList<GroupCommitRequest> Requests);

public sealed record GroupCommitBatchOutcome(
    long BatchId,
    long LeadershipTerm,
    bool Succeeded,
    long FlushedLsn,
    int CommittedCount,
    int TotalBytes,
    string? ErrorMessage);

public sealed record CommitGroupLeaderSnapshot(
    CommitLeaderState State,
    long LeadershipTerm,
    long NextBatchId,
    long? ActiveBatchId,
    int PendingCount,
    long PendingBytes,
    long LastDurableLsn,
    long TotalBatchesCompleted,
    long TotalBatchesFailed,
    long TotalCommitsSucceeded,
    long TotalFollowersCoalesced,
    double AverageBatchSize);

public sealed class CommitGroupLeader
{
    private readonly object _gate = new();
    private readonly List<GroupCommitRequest> _pending = new();
    private readonly int _maxPendingRequests;
    private CommitLeaderState _state = CommitLeaderState.Idle;
    private long _leadershipTerm;
    private long _nextBatchId = 1;
    private long? _activeBatchId;
    private long _activeBatchTerm;
    private int _activeBatchCount;
    private int _activeBatchBytes;
    private long _activeBatchMaxLsn;
    private long _pendingBytes;
    private long _lastDurableLsn;
    private long _totalBatchesCompleted;
    private long _totalBatchesFailed;
    private long _totalCommitsSucceeded;
    private long _totalFollowersCoalesced;

    public CommitGroupLeader(int maxPendingRequests = 1024, long initialDurableLsn = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingRequests);
        ArgumentOutOfRangeException.ThrowIfNegative(initialDurableLsn);
        _maxPendingRequests = maxPendingRequests;
        _lastDurableLsn = initialDurableLsn;
    }

    public GroupCommitAssignment Submit(GroupCommitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.TransactionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(request.PayloadBytes);

        lock (_gate)
        {
            if (_pending.Count >= _maxPendingRequests)
            {
                throw new InvalidOperationException(
                    $"Commit group queue reached capacity ({_maxPendingRequests}).");
            }

            if (_pending.Any(existing => existing.TransactionId == request.TransactionId))
            {
                throw new InvalidOperationException(
                    $"Transaction {request.TransactionId} is already waiting in the commit group.");
            }

            CommitParticipantRole role;
            if (_state == CommitLeaderState.Idle)
            {
                _state = CommitLeaderState.Collecting;
                _leadershipTerm++;
                role = CommitParticipantRole.Leader;
            }
            else
            {
                role = CommitParticipantRole.Follower;
                _totalFollowersCoalesced++;
            }

            _pending.Add(request);
            _pendingBytes += request.PayloadBytes;
            int position = _pending.Count - 1;

            return new GroupCommitAssignment(
                _nextBatchId,
                _leadershipTerm,
                role,
                position,
                request.TransactionId,
                request.Lsn);
        }
    }

    public bool TryFormBatch(
        int maxBatchCount,
        int maxBatchBytes,
        long nowTicks,
        long maxCoalesceTicks,
        out GroupCommitBatch? batch)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCoalesceTicks);

        lock (_gate)
        {
            if (_state == CommitLeaderState.Flushing || _pending.Count == 0)
            {
                batch = null;
                return false;
            }

            bool hasUrgent = _pending.Any(item => item.Urgent);
            long oldestTicks = _pending.Min(item => item.EnqueuedAtTicks);
            bool coalesceExpired = nowTicks >= oldestTicks && (nowTicks - oldestTicks) >= maxCoalesceTicks;
            bool thresholdReached = _pending.Count >= maxBatchCount || _pendingBytes >= maxBatchBytes;

            if (!hasUrgent && !coalesceExpired && !thresholdReached)
            {
                batch = null;
                return false;
            }

            List<GroupCommitRequest> selected = new();
            int selectedBytes = 0;
            int index = 0;
            while (index < _pending.Count && selected.Count < maxBatchCount)
            {
                GroupCommitRequest candidate = _pending[index];
                if (selected.Count > 0 && selectedBytes + candidate.PayloadBytes > maxBatchBytes)
                {
                    break;
                }

                selected.Add(candidate);
                selectedBytes += candidate.PayloadBytes;
                index++;
            }

            _pending.RemoveRange(0, selected.Count);
            _pendingBytes -= selectedBytes;

            long batchId = _nextBatchId++;
            long maxLsn = selected.Max(item => item.Lsn);
            _state = CommitLeaderState.Flushing;
            _activeBatchId = batchId;
            _activeBatchTerm = _leadershipTerm;
            _activeBatchCount = selected.Count;
            _activeBatchBytes = selectedBytes;
            _activeBatchMaxLsn = maxLsn;

            batch = new GroupCommitBatch(
                batchId,
                _leadershipTerm,
                nowTicks,
                maxLsn,
                selectedBytes,
                selected);
            return true;
        }
    }

    public GroupCommitBatchOutcome CompleteBatch(
        long batchId,
        bool succeeded,
        long? flushedLsnOverride = null,
        string? errorMessage = null)
    {
        lock (_gate)
        {
            if (_state != CommitLeaderState.Flushing || _activeBatchId != batchId)
            {
                throw new InvalidOperationException(
                    $"Batch {batchId} is not the active flushing batch.");
            }

            long resolvedLsn = flushedLsnOverride ?? _activeBatchMaxLsn;
            if (succeeded)
            {
                if (resolvedLsn > _lastDurableLsn)
                {
                    _lastDurableLsn = resolvedLsn;
                }

                _totalBatchesCompleted++;
                _totalCommitsSucceeded += _activeBatchCount;
            }
            else
            {
                _totalBatchesFailed++;
                resolvedLsn = _lastDurableLsn;
            }

            GroupCommitBatchOutcome outcome = new(
                batchId,
                _activeBatchTerm,
                succeeded,
                resolvedLsn,
                succeeded ? _activeBatchCount : 0,
                _activeBatchBytes,
                succeeded ? null : (errorMessage ?? "Flush failed."));

            _activeBatchId = null;
            _activeBatchCount = 0;
            _activeBatchBytes = 0;
            _activeBatchMaxLsn = 0;

            if (_pending.Count > 0)
            {
                _state = CommitLeaderState.Collecting;
                _leadershipTerm++;
            }
            else
            {
                _state = CommitLeaderState.Idle;
            }

            return outcome;
        }
    }

    public bool CancelPending(long transactionId)
    {
        lock (_gate)
        {
            int idx = _pending.FindIndex(item => item.TransactionId == transactionId);
            if (idx < 0)
            {
                return false;
            }

            _pendingBytes -= _pending[idx].PayloadBytes;
            _pending.RemoveAt(idx);
            if (_pending.Count == 0 && _state == CommitLeaderState.Collecting)
            {
                _state = CommitLeaderState.Idle;
            }

            return true;
        }
    }

    public CommitGroupLeaderSnapshot Snapshot()
    {
        lock (_gate)
        {
            double avgBatch = _totalBatchesCompleted > 0
                ? (double)_totalCommitsSucceeded / _totalBatchesCompleted
                : 0.0;

            return new CommitGroupLeaderSnapshot(
                _state,
                _leadershipTerm,
                _nextBatchId,
                _activeBatchId,
                _pending.Count,
                _pendingBytes,
                _lastDurableLsn,
                _totalBatchesCompleted,
                _totalBatchesFailed,
                _totalCommitsSucceeded,
                _totalFollowersCoalesced,
                avgBatch);
        }
    }
}
