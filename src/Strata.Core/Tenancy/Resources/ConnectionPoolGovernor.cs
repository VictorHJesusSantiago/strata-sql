using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Resources;

public sealed record ConnectionPoolPolicy(
    string TenantId,
    int GuaranteedSlots,
    int MaxSlots,
    int MaxQueuedRequests,
    int Priority = 0);

public sealed record ConnectionLease(
    string LeaseId,
    string TenantId,
    long AcquiredAtMs,
    bool IsBorrowed);

public sealed record ConnectionPoolSnapshot(
    string TenantId,
    int ActiveConnections,
    int BorrowedConnections,
    int QueuedRequests,
    int GuaranteedSlots,
    int MaxSlots,
    long TotalAcquired,
    long TotalRejected,
    long TotalTimedOut);

public sealed class ConnectionPoolGovernor
{
    private sealed class TenantPoolState
    {
        public required ConnectionPoolPolicy Policy { get; set; }
        public int ActiveConnections { get; set; }
        public int BorrowedConnections { get; set; }
        public long TotalAcquired { get; set; }
        public long TotalRejected { get; set; }
        public long TotalTimedOut { get; set; }
        public List<QueuedRequest> Waiters { get; } = [];
    }

    private sealed record QueuedRequest(string RequestId, string TenantId, long Sequence);

    private readonly Lock _gate = new();
    private readonly int _globalMaxConnections;
    private readonly Func<long> _clockMs;
    private readonly Dictionary<string, TenantPoolState> _tenants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConnectionLease> _leases = new(StringComparer.Ordinal);
    private long _nextLeaseSequence;
    private long _nextWaitSequence;

    public ConnectionPoolGovernor(int globalMaxConnections, Func<long>? clockMs = null)
    {
        if (globalMaxConnections <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalMaxConnections), "Global max connections must be positive.");
        }

        _globalMaxConnections = globalMaxConnections;
        _clockMs = clockMs ?? (static () => Environment.TickCount64);
    }

    public int GlobalActiveConnections
    {
        get
        {
            lock (_gate)
            {
                return _leases.Count;
            }
        }
    }

    public int GlobalAvailableConnections
    {
        get
        {
            lock (_gate)
            {
                return _globalMaxConnections - _leases.Count;
            }
        }
    }

    public void RegisterPolicy(ConnectionPoolPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        if (policy.GuaranteedSlots < 0 || policy.MaxSlots <= 0 || policy.GuaranteedSlots > policy.MaxSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Slots must satisfy 0 <= guaranteed <= max and max > 0.");
        }

        if (policy.MaxSlots > _globalMaxConnections)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Tenant max slots cannot exceed global max connections.");
        }

        if (policy.MaxQueuedRequests < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "MaxQueuedRequests cannot be negative.");
        }

        lock (_gate)
        {
            int otherGuaranteed = _tenants.Values
                .Where(t => !string.Equals(t.Policy.TenantId, policy.TenantId, StringComparison.Ordinal))
                .Sum(static t => t.Policy.GuaranteedSlots);

            if (otherGuaranteed + policy.GuaranteedSlots > _globalMaxConnections)
            {
                throw new InvalidOperationException("Sum of guaranteed slots across tenants exceeds global max connections.");
            }

            if (_tenants.TryGetValue(policy.TenantId, out TenantPoolState? existing))
            {
                existing.Policy = policy;
                return;
            }

            _tenants[policy.TenantId] = new TenantPoolState { Policy = policy };
        }
    }

    public bool RemovePolicy(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantPoolState? state))
            {
                return false;
            }

            if (state.ActiveConnections > 0)
            {
                throw new InvalidOperationException($"Cannot remove policy for tenant '{tenantId}' with {state.ActiveConnections} active connections.");
            }

            return _tenants.Remove(tenantId);
        }
    }

    public bool TryAcquire(string tenantId, out ConnectionLease? lease)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantPoolState? state))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' has no registered connection pool policy.");
            }

            if (CanAcquire(state, out bool isBorrowed))
            {
                lease = GrantLease(state, isBorrowed);
                return true;
            }

            state.TotalRejected++;
            lease = null;
            return false;
        }
    }

    public bool EnqueueWaiter(string tenantId, string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantPoolState? state))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' has no registered connection pool policy.");
            }

            if (state.Waiters.Count >= state.Policy.MaxQueuedRequests)
            {
                state.TotalRejected++;
                return false;
            }

            state.Waiters.Add(new QueuedRequest(requestId, tenantId, ++_nextWaitSequence));
            return true;
        }
    }

    public bool CancelWaiter(string tenantId, string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantPoolState? state))
            {
                return false;
            }

            int idx = state.Waiters.FindIndex(w => string.Equals(w.RequestId, requestId, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            state.Waiters.RemoveAt(idx);
            return true;
        }
    }

    public ConnectionLease? Release(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        lock (_gate)
        {
            if (!_leases.Remove(leaseId, out ConnectionLease? lease))
            {
                return null;
            }

            TenantPoolState releasing = _tenants[lease.TenantId];
            releasing.ActiveConnections--;
            if (lease.IsBorrowed)
            {
                releasing.BorrowedConnections--;
            }

            return PromoteNextWaiter();
        }
    }

    public int EvictIdle(long idleTimeoutMs)
    {
        if (idleTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeoutMs), "Idle timeout must be positive.");
        }

        lock (_gate)
        {
            long now = _clockMs();
            var expired = _leases.Values
                .Where(l => now - l.AcquiredAtMs >= idleTimeoutMs)
                .ToList();

            foreach (ConnectionLease lease in expired)
            {
                _leases.Remove(lease.LeaseId);
                TenantPoolState state = _tenants[lease.TenantId];
                state.ActiveConnections--;
                if (lease.IsBorrowed)
                {
                    state.BorrowedConnections--;
                }

                state.TotalTimedOut++;
            }

            return expired.Count;
        }
    }

    public ConnectionPoolSnapshot GetSnapshot(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantPoolState? state))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' has no registered connection pool policy.");
            }

            return ToSnapshot(state);
        }
    }

    public IReadOnlyList<ConnectionPoolSnapshot> GetAllSnapshots()
    {
        lock (_gate)
        {
            return _tenants.Values
                .OrderBy(static t => t.Policy.TenantId, StringComparer.Ordinal)
                .Select(ToSnapshot)
                .ToList();
        }
    }

    private bool CanAcquire(TenantPoolState state, out bool isBorrowed)
    {
        isBorrowed = false;
        if (state.ActiveConnections >= state.Policy.MaxSlots || _leases.Count >= _globalMaxConnections)
        {
            return false;
        }

        if (state.ActiveConnections < state.Policy.GuaranteedSlots)
        {
            return true;
        }

        int reservedForOthers = _tenants.Values
            .Where(t => !ReferenceEquals(t, state))
            .Sum(static t => Math.Max(0, t.Policy.GuaranteedSlots - t.ActiveConnections));

        int spareCapacity = _globalMaxConnections - _leases.Count - reservedForOthers;
        if (spareCapacity <= 0)
        {
            return false;
        }

        isBorrowed = true;
        return true;
    }

    private ConnectionLease GrantLease(TenantPoolState state, bool isBorrowed)
    {
        string leaseId = $"conn-{++_nextLeaseSequence}";
        var lease = new ConnectionLease(leaseId, state.Policy.TenantId, _clockMs(), isBorrowed);
        _leases[leaseId] = lease;
        state.ActiveConnections++;
        if (isBorrowed)
        {
            state.BorrowedConnections++;
        }

        state.TotalAcquired++;
        return lease;
    }

    private ConnectionLease? PromoteNextWaiter()
    {
        TenantPoolState? bestState = null;
        QueuedRequest? bestRequest = null;
        bool bestBorrowed = false;

        foreach (TenantPoolState state in _tenants.Values)
        {
            if (state.Waiters.Count == 0 || !CanAcquire(state, out bool isBorrowed))
            {
                continue;
            }

            QueuedRequest head = state.Waiters[0];
            if (bestState is null
                || state.Policy.Priority > bestState.Policy.Priority
                || (state.Policy.Priority == bestState.Policy.Priority && head.Sequence < bestRequest!.Sequence))
            {
                bestState = state;
                bestRequest = head;
                bestBorrowed = isBorrowed;
            }
        }

        if (bestState is null || bestRequest is null)
        {
            return null;
        }

        bestState.Waiters.RemoveAt(0);
        return GrantLease(bestState, bestBorrowed);
    }

    private static ConnectionPoolSnapshot ToSnapshot(TenantPoolState state) =>
        new(
            state.Policy.TenantId,
            state.ActiveConnections,
            state.BorrowedConnections,
            state.Waiters.Count,
            state.Policy.GuaranteedSlots,
            state.Policy.MaxSlots,
            state.TotalAcquired,
            state.TotalRejected,
            state.TotalTimedOut);
}
