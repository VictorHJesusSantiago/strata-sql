using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Runtime.Scheduler;

public sealed class GateLease : IDisposable
{
    private readonly Action<GateLease> _onRelease;
    private int _released;

    internal GateLease(long leaseId, string category, DateTimeOffset acquiredAtUtc, Action<GateLease> onRelease)
    {
        LeaseId = leaseId;
        Category = category;
        AcquiredAtUtc = acquiredAtUtc;
        _onRelease = onRelease;
    }

    public long LeaseId { get; }

    public string Category { get; }

    public DateTimeOffset AcquiredAtUtc { get; }

    public bool IsReleased => Volatile.Read(ref _released) == 1;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _onRelease(this);
        }
    }
}

public sealed record GateStats(
    int CurrentInUse,
    int MaxConcurrency,
    int WaitingCount,
    int MaxQueueDepth,
    int PeakInUse,
    long TotalAcquired,
    long TotalRejected,
    long TotalTimedOut,
    long TotalReleased);

public sealed class ConcurrentLimiterGate : IDisposable
{
    private sealed class Waiter
    {
        public Waiter(string category)
        {
            Category = category;
            Tcs = new TaskCompletionSource<GateLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string Category { get; }

        public TaskCompletionSource<GateLease> Tcs { get; }

        public bool Completed { get; set; }
    }

    private readonly object _sync = new();
    private readonly LinkedList<Waiter> _waitQueue = new();
    private readonly Dictionary<string, int> _categoryLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _categoryInUse = new(StringComparer.OrdinalIgnoreCase);
    private int _maxConcurrency;
    private readonly int _maxQueueDepth;
    private int _inUse;
    private int _peakInUse;
    private long _nextLeaseId;
    private long _totalAcquired;
    private long _totalRejected;
    private long _totalTimedOut;
    private long _totalReleased;
    private bool _disposed;

    public ConcurrentLimiterGate(int maxConcurrency, int maxQueueDepth = 64)
    {
        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Max concurrency must be positive.");
        }

        if (maxQueueDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueueDepth), "Max queue depth must be non-negative.");
        }

        _maxConcurrency = maxConcurrency;
        _maxQueueDepth = maxQueueDepth;
    }

    public int MaxConcurrency
    {
        get
        {
            lock (_sync)
            {
                return _maxConcurrency;
            }
        }
    }

    public int CurrentInUse
    {
        get
        {
            lock (_sync)
            {
                return _inUse;
            }
        }
    }

    public int WaitingCount
    {
        get
        {
            lock (_sync)
            {
                return _waitQueue.Count;
            }
        }
    }

    public bool TryAcquire(string category, out GateLease? lease)
    {
        ValidateCategory(category);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_waitQueue.Count == 0 && CanGrantLocked(category))
            {
                lease = GrantLeaseLocked(category);
                return true;
            }

            _totalRejected++;
            lease = null;
            return false;
        }
    }

    public async Task<GateLease> AcquireAsync(
        string category,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ValidateCategory(category);
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        LinkedListNode<Waiter> node;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_waitQueue.Count == 0 && CanGrantLocked(category))
            {
                return GrantLeaseLocked(category);
            }

            if (_waitQueue.Count >= _maxQueueDepth)
            {
                _totalRejected++;
                throw new InvalidOperationException($"Admission wait queue is full ({_maxQueueDepth}).");
            }

            waiter = new Waiter(category);
            node = _waitQueue.AddLast(waiter);
        }

        using var timeoutCts = timeout == Timeout.InfiniteTimeSpan
            ? null
            : new CancellationTokenSource(timeout);
        using var linkedCts = timeoutCts is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using CancellationTokenRegistration registration = linkedCts.Token.Register(() =>
        {
            bool timedOut = timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            lock (_sync)
            {
                if (waiter.Completed)
                {
                    return;
                }

                waiter.Completed = true;
                if (node.List is not null)
                {
                    _waitQueue.Remove(node);
                }

                if (timedOut)
                {
                    _totalTimedOut++;
                    waiter.Tcs.TrySetException(new TimeoutException($"Timed out waiting for concurrency gate slot in category '{category}'."));
                }
                else
                {
                    waiter.Tcs.TrySetCanceled(cancellationToken);
                }
            }
        });

        return await waiter.Tcs.Task.ConfigureAwait(false);
    }

    public void SetMaxConcurrency(int newLimit)
    {
        if (newLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newLimit), "Concurrency limit must be positive.");
        }

        List<(Waiter Waiter, GateLease Lease)> granted;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _maxConcurrency = newLimit;
            granted = DispatchWaitersLocked();
        }

        CompleteGranted(granted);
    }

    public void SetCategoryLimit(string category, int maxForCategory)
    {
        ValidateCategory(category);
        if (maxForCategory <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxForCategory), "Category limit must be positive.");
        }

        List<(Waiter Waiter, GateLease Lease)> granted;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _categoryLimits[category] = maxForCategory;
            granted = DispatchWaitersLocked();
        }

        CompleteGranted(granted);
    }

    public bool RemoveCategoryLimit(string category)
    {
        ValidateCategory(category);
        List<(Waiter Waiter, GateLease Lease)> granted;
        bool removed;
        lock (_sync)
        {
            removed = _categoryLimits.Remove(category);
            granted = removed ? DispatchWaitersLocked() : new List<(Waiter, GateLease)>();
        }

        CompleteGranted(granted);
        return removed;
    }

    public int GetCategoryInUse(string category)
    {
        ValidateCategory(category);
        lock (_sync)
        {
            return _categoryInUse.TryGetValue(category, out int count) ? count : 0;
        }
    }

    public GateStats GetStats()
    {
        lock (_sync)
        {
            return new GateStats(
                _inUse,
                _maxConcurrency,
                _waitQueue.Count,
                _maxQueueDepth,
                _peakInUse,
                _totalAcquired,
                _totalRejected,
                _totalTimedOut,
                _totalReleased);
        }
    }

    public void Dispose()
    {
        List<Waiter> toFail;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toFail = new List<Waiter>(_waitQueue.Count);
            foreach (Waiter waiter in _waitQueue)
            {
                if (!waiter.Completed)
                {
                    waiter.Completed = true;
                    toFail.Add(waiter);
                }
            }

            _waitQueue.Clear();
        }

        foreach (Waiter waiter in toFail)
        {
            waiter.Tcs.TrySetException(new ObjectDisposedException(nameof(ConcurrentLimiterGate)));
        }
    }

    private bool CanGrantLocked(string category)
    {
        if (_inUse >= _maxConcurrency)
        {
            return false;
        }

        if (_categoryLimits.TryGetValue(category, out int catLimit))
        {
            int catUsed = _categoryInUse.TryGetValue(category, out int current) ? current : 0;
            if (catUsed >= catLimit)
            {
                return false;
            }
        }

        return true;
    }

    private GateLease GrantLeaseLocked(string category)
    {
        _inUse++;
        if (_inUse > _peakInUse)
        {
            _peakInUse = _inUse;
        }

        _categoryInUse[category] = (_categoryInUse.TryGetValue(category, out int current) ? current : 0) + 1;
        _totalAcquired++;
        long id = ++_nextLeaseId;
        return new GateLease(id, category, DateTimeOffset.UtcNow, ReleaseLease);
    }

    private void ReleaseLease(GateLease lease)
    {
        List<(Waiter Waiter, GateLease Lease)> granted;
        lock (_sync)
        {
            _inUse = Math.Max(0, _inUse - 1);
            if (_categoryInUse.TryGetValue(lease.Category, out int current))
            {
                if (current <= 1)
                {
                    _categoryInUse.Remove(lease.Category);
                }
                else
                {
                    _categoryInUse[lease.Category] = current - 1;
                }
            }

            _totalReleased++;
            granted = _disposed ? new List<(Waiter, GateLease)>() : DispatchWaitersLocked();
        }

        CompleteGranted(granted);
    }

    private List<(Waiter Waiter, GateLease Lease)> DispatchWaitersLocked()
    {
        var granted = new List<(Waiter Waiter, GateLease Lease)>();
        LinkedListNode<Waiter>? node = _waitQueue.First;
        while (node is not null && _inUse < _maxConcurrency)
        {
            LinkedListNode<Waiter>? next = node.Next;
            Waiter waiter = node.Value;
            if (!waiter.Completed && CanGrantLocked(waiter.Category))
            {
                waiter.Completed = true;
                _waitQueue.Remove(node);
                granted.Add((waiter, GrantLeaseLocked(waiter.Category)));
            }

            node = next;
        }

        return granted;
    }

    private static void CompleteGranted(List<(Waiter Waiter, GateLease Lease)> granted)
    {
        foreach ((Waiter waiter, GateLease lease) in granted)
        {
            if (!waiter.Tcs.TrySetResult(lease))
            {
                lease.Dispose();
            }
        }
    }

    private static void ValidateCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            throw new ArgumentException("Category must not be empty.", nameof(category));
        }
    }
}
