using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Resources;

public sealed record CpuPoolAllocation(string TenantId, int Shares, double MinFraction, double MaxFraction);

public sealed record CpuScheduleDecision(
    string TenantId,
    string TaskId,
    long VirtualFinishTime,
    double GrantedMs,
    bool WasThrottled);

public sealed record CpuPoolSnapshot(
    string TenantId,
    int Shares,
    long TotalConsumedMs,
    long PendingTasks,
    double VirtualRuntime);

public sealed class CpuShareScheduler
{
    private sealed record QueuedTask(
        string TenantId,
        string TaskId,
        double EstimatedMs,
        double VirtualFinish,
        long Sequence);

    private sealed class TenantState
    {
        public required CpuPoolAllocation Allocation { get; set; }
        public double VirtualRuntime { get; set; }
        public double TotalConsumedMs { get; set; }
        public Queue<QueuedTask> Pending { get; } = new();
        public int ThrottledCycles { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TenantState> _tenants = new(StringComparer.Ordinal);
    private readonly double _quantumMs;
    private readonly long _maxPendingPerTenant;
    private long _nextSequence;
    private double _globalMinVirtualRuntime;

    public CpuShareScheduler(double quantumMs = 10.0, long maxPendingPerTenant = 1024)
    {
        if (double.IsNaN(quantumMs) || double.IsInfinity(quantumMs) || quantumMs <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantumMs), "Quantum must be positive and finite.");
        }

        if (maxPendingPerTenant <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingPerTenant), "Max pending tasks must be positive.");
        }

        _quantumMs = quantumMs;
        _maxPendingPerTenant = maxPendingPerTenant;
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _tenants.Values.Sum(static t => t.Pending.Count);
            }
        }
    }

    public void RegisterTenant(string tenantId, int shares, double minFraction = 0.0, double maxFraction = 1.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (shares <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shares), "Shares must be strictly positive.");
        }

        if (minFraction < 0.0 || maxFraction > 1.0 || minFraction > maxFraction)
        {
            throw new ArgumentOutOfRangeException(nameof(minFraction), "Fractions must satisfy 0 <= min <= max <= 1.");
        }

        lock (_gate)
        {
            var allocation = new CpuPoolAllocation(tenantId, shares, minFraction, maxFraction);
            if (_tenants.TryGetValue(tenantId, out TenantState? existing))
            {
                existing.Allocation = allocation;
                return;
            }

            _tenants[tenantId] = new TenantState
            {
                Allocation = allocation,
                VirtualRuntime = _globalMinVirtualRuntime
            };
        }
    }

    public bool RemoveTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            return _tenants.Remove(tenantId);
        }
    }

    public void Enqueue(string tenantId, string taskId, double estimatedMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (double.IsNaN(estimatedMs) || double.IsInfinity(estimatedMs) || estimatedMs <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedMs), "Estimated duration must be positive and finite.");
        }

        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantState? state))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' is not registered.");
            }

            if (state.Pending.Count >= _maxPendingPerTenant)
            {
                throw new InvalidOperationException($"Tenant '{tenantId}' exceeded pending queue limit {_maxPendingPerTenant}.");
            }

            double baseRuntime = Math.Max(state.VirtualRuntime, _globalMinVirtualRuntime);
            if (state.Pending.Count > 0)
            {
                baseRuntime = Math.Max(baseRuntime, state.Pending.Last().VirtualFinish);
            }

            double virtualFinish = baseRuntime + (estimatedMs / state.Allocation.Shares);
            state.Pending.Enqueue(new QueuedTask(tenantId, taskId, estimatedMs, virtualFinish, ++_nextSequence));
        }
    }

    public CpuScheduleDecision? DequeueNext(double availableBudgetMs = 0.0)
    {
        double budget = availableBudgetMs > 0.0 ? availableBudgetMs : _quantumMs;
        lock (_gate)
        {
            Dictionary<string, double> effectiveShares = ComputeEffectiveSharesInternal();
            double totalConsumed = _tenants.Values.Sum(static t => t.TotalConsumedMs);

            TenantState? selectedState = null;
            QueuedTask? selectedTask = null;
            bool selectedWasThrottled = false;

            foreach (TenantState state in _tenants.Values)
            {
                if (state.Pending.Count == 0)
                {
                    continue;
                }

                QueuedTask candidate = state.Pending.Peek();
                double maxAllowedShare = effectiveShares[state.Allocation.TenantId];
                bool overCap = totalConsumed > _quantumMs
                    && (state.TotalConsumedMs / totalConsumed) > maxAllowedShare + 1e-6;

                if (overCap && state.Allocation.MaxFraction < 1.0)
                {
                    state.ThrottledCycles++;
                    if (selectedTask is not null && !selectedWasThrottled)
                    {
                        continue;
                    }
                }

                if (selectedTask is null
                    || (!overCap && selectedWasThrottled)
                    || (overCap == selectedWasThrottled && CompareTasks(candidate, selectedTask) < 0))
                {
                    selectedState = state;
                    selectedTask = candidate;
                    selectedWasThrottled = overCap && state.Allocation.MaxFraction < 1.0;
                }
            }

            if (selectedState is null || selectedTask is null)
            {
                return null;
            }

            selectedState.Pending.Dequeue();
            double grantedMs = Math.Min(selectedTask.EstimatedMs, budget);
            double runtimeDelta = grantedMs / selectedState.Allocation.Shares;
            selectedState.VirtualRuntime = Math.Max(selectedState.VirtualRuntime, _globalMinVirtualRuntime) + runtimeDelta;
            selectedState.TotalConsumedMs += grantedMs;

            UpdateGlobalMinVirtualRuntime();

            if (selectedTask.EstimatedMs > grantedMs + 1e-9)
            {
                double remainingMs = selectedTask.EstimatedMs - grantedMs;
                double requeueFinish = selectedState.VirtualRuntime + (remainingMs / selectedState.Allocation.Shares);
                selectedState.Pending.Enqueue(new QueuedTask(
                    selectedTask.TenantId,
                    selectedTask.TaskId,
                    remainingMs,
                    requeueFinish,
                    ++_nextSequence));
            }

            return new CpuScheduleDecision(
                selectedTask.TenantId,
                selectedTask.TaskId,
                (long)Math.Round(selectedTask.VirtualFinish * 1000.0, MidpointRounding.AwayFromZero),
                grantedMs,
                selectedWasThrottled);
        }
    }

    public IReadOnlyDictionary<string, double> ComputeEffectiveShares()
    {
        lock (_gate)
        {
            return ComputeEffectiveSharesInternal();
        }
    }

    public void ResetAccounting()
    {
        lock (_gate)
        {
            _globalMinVirtualRuntime = 0.0;
            foreach (TenantState state in _tenants.Values)
            {
                state.VirtualRuntime = 0.0;
                state.TotalConsumedMs = 0.0;
                state.ThrottledCycles = 0;
            }
        }
    }

    public CpuPoolSnapshot GetSnapshot(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantState? state))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' is not registered.");
            }

            return new CpuPoolSnapshot(
                tenantId,
                state.Allocation.Shares,
                (long)Math.Round(state.TotalConsumedMs, MidpointRounding.AwayFromZero),
                state.Pending.Count,
                state.VirtualRuntime);
        }
    }

    public IReadOnlyList<CpuPoolSnapshot> GetAllSnapshots()
    {
        lock (_gate)
        {
            return _tenants.Values
                .OrderBy(static t => t.Allocation.TenantId, StringComparer.Ordinal)
                .Select(static t => new CpuPoolSnapshot(
                    t.Allocation.TenantId,
                    t.Allocation.Shares,
                    (long)Math.Round(t.TotalConsumedMs, MidpointRounding.AwayFromZero),
                    t.Pending.Count,
                    t.VirtualRuntime))
                .ToList();
        }
    }

    private Dictionary<string, double> ComputeEffectiveSharesInternal()
    {
        var result = new Dictionary<string, double>(_tenants.Count, StringComparer.Ordinal);
        if (_tenants.Count == 0)
        {
            return result;
        }

        double remainingPool = 1.0;
        var undecided = _tenants.Values.Select(static t => t.Allocation).ToList();

        while (undecided.Count > 0)
        {
            double shareSum = undecided.Sum(static a => a.Shares);
            bool clampedAny = false;

            for (int i = undecided.Count - 1; i >= 0; i--)
            {
                CpuPoolAllocation alloc = undecided[i];
                double raw = remainingPool * (alloc.Shares / shareSum);
                if (raw < alloc.MinFraction)
                {
                    result[alloc.TenantId] = alloc.MinFraction;
                    remainingPool -= alloc.MinFraction;
                    undecided.RemoveAt(i);
                    clampedAny = true;
                }
                else if (raw > alloc.MaxFraction)
                {
                    result[alloc.TenantId] = alloc.MaxFraction;
                    remainingPool -= alloc.MaxFraction;
                    undecided.RemoveAt(i);
                    clampedAny = true;
                }
            }

            if (!clampedAny)
            {
                foreach (CpuPoolAllocation alloc in undecided)
                {
                    result[alloc.TenantId] = Math.Max(0.0, remainingPool) * (alloc.Shares / shareSum);
                }

                break;
            }
        }

        return result;
    }

    private void UpdateGlobalMinVirtualRuntime()
    {
        double min = double.PositiveInfinity;
        foreach (TenantState state in _tenants.Values)
        {
            if (state.Pending.Count > 0 && state.VirtualRuntime < min)
            {
                min = state.VirtualRuntime;
            }
        }

        if (!double.IsPositiveInfinity(min))
        {
            _globalMinVirtualRuntime = Math.Max(_globalMinVirtualRuntime, min);
        }
    }

    private static int CompareTasks(QueuedTask left, QueuedTask right)
    {
        int finishCmp = left.VirtualFinish.CompareTo(right.VirtualFinish);
        return finishCmp != 0 ? finishCmp : left.Sequence.CompareTo(right.Sequence);
    }
}
