using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Runtime.Scheduler;

public enum QueryWorkState
{
    Queued,
    Running,
    Yielded,
    Completed,
    Cancelled,
    Faulted
}

public sealed class CooperativeWorkItem
{
    private readonly Func<CancellationToken, bool> _step;
    private readonly CancellationTokenSource _linkedCts;
    private readonly TaskCompletionSource<QueryWorkState> _tcs;

    internal CooperativeWorkItem(
        long workId,
        string groupName,
        int priority,
        Func<CancellationToken, bool> step,
        CancellationToken externalToken,
        DateTimeOffset enqueuedAtUtc)
    {
        WorkId = workId;
        GroupName = groupName;
        Priority = priority;
        _step = step;
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _tcs = new TaskCompletionSource<QueryWorkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueuedAtUtc = enqueuedAtUtc;
        State = QueryWorkState.Queued;
    }

    public long WorkId { get; }

    public string GroupName { get; }

    public int Priority { get; }

    public QueryWorkState State { get; internal set; }

    public int ExecutedSlices { get; internal set; }

    public TimeSpan TotalExecutionTime { get; internal set; }

    public Exception? LastError { get; internal set; }

    public DateTimeOffset EnqueuedAtUtc { get; }

    public DateTimeOffset? CompletedAtUtc { get; internal set; }

    public CancellationToken Token => _linkedCts.Token;

    public Task<QueryWorkState> Completion => _tcs.Task;

    internal bool ExecuteOneSlice() => _step(_linkedCts.Token);

    internal bool RequestCancel()
    {
        if (State is QueryWorkState.Completed or QueryWorkState.Faulted or QueryWorkState.Cancelled)
        {
            return false;
        }

        _linkedCts.Cancel();
        return true;
    }

    internal void Complete(QueryWorkState finalState, Exception? error = null)
    {
        State = finalState;
        LastError = error;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        _tcs.TrySetResult(finalState);
        _linkedCts.Dispose();
    }
}

public sealed record WorkerPoolSnapshot(
    int WorkerCount,
    int PendingCount,
    long CompletedCount,
    long FaultedCount,
    long CancelledCount,
    long TotalSlicesExecuted,
    bool IsPaused,
    bool IsDraining);

public sealed class CooperativeQueryWorkerPool : IDisposable
{
    private readonly object _sync = new();
    private readonly List<CooperativeWorkItem> _readyQueue = new();
    private readonly Dictionary<long, CooperativeWorkItem> _activeItems = new();
    private readonly List<Task> _workers = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly int _workerCount;
    private readonly int _maxSlicesPerTurn;
    private long _nextWorkId;
    private long _completedCount;
    private long _faultedCount;
    private long _cancelledCount;
    private long _totalSlicesExecuted;
    private int _runningWorkers;
    private bool _isPaused;
    private bool _isDraining;
    private bool _disposed;

    public CooperativeQueryWorkerPool(int workerCount, int maxSlicesPerTurn = 4)
    {
        if (workerCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be positive.");
        }

        if (maxSlicesPerTurn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlicesPerTurn), "Max slices per turn must be positive.");
        }

        _workerCount = workerCount;
        _maxSlicesPerTurn = maxSlicesPerTurn;
        for (int i = 0; i < workerCount; i++)
        {
            _workers.Add(Task.Run(WorkerLoop));
        }
    }

    public int WorkerCount => _workerCount;

    public int ActiveWorkers => Volatile.Read(ref _runningWorkers);

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _readyQueue.Count;
            }
        }
    }

    public CooperativeWorkItem Enqueue(
        string groupName,
        int priority,
        Func<CancellationToken, bool> step,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupName))
        {
            throw new ArgumentException("Group name must not be empty.", nameof(groupName));
        }

        ArgumentNullException.ThrowIfNull(step);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isDraining)
            {
                throw new InvalidOperationException("Cannot enqueue work while the pool is draining.");
            }

            long id = ++_nextWorkId;
            var item = new CooperativeWorkItem(id, groupName, priority, step, cancellationToken, DateTimeOffset.UtcNow);
            _activeItems[id] = item;
            InsertSortedLocked(item);
            Monitor.Pulse(_sync);
            return item;
        }
    }

    public bool TryCancel(long workId)
    {
        CooperativeWorkItem? item;
        lock (_sync)
        {
            if (!_activeItems.TryGetValue(workId, out item))
            {
                return false;
            }

            bool requested = item.RequestCancel();
            if (!requested)
            {
                return false;
            }

            int idx = _readyQueue.IndexOf(item);
            if (idx >= 0)
            {
                _readyQueue.RemoveAt(idx);
                _activeItems.Remove(workId);
                item.Complete(QueryWorkState.Cancelled);
                _cancelledCount++;
            }

            return true;
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            _isPaused = true;
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            _isPaused = false;
            Monitor.PulseAll(_sync);
        }
    }

    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative.");
        }

        Task[] workerSnapshot;
        lock (_sync)
        {
            if (_disposed)
            {
                return true;
            }

            _isDraining = true;
            _isPaused = false;
            workerSnapshot = _workers.ToArray();
            Monitor.PulseAll(_sync);
        }

        Task allWorkers = Task.WhenAll(workerSnapshot);
        Task completed = await Task.WhenAny(allWorkers, Task.Delay(timeout)).ConfigureAwait(false);
        return completed == allWorkers;
    }

    public WorkerPoolSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new WorkerPoolSnapshot(
                _workerCount,
                _readyQueue.Count,
                _completedCount,
                _faultedCount,
                _cancelledCount,
                _totalSlicesExecuted,
                _isPaused,
                _isDraining);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isDraining = true;
            _isPaused = false;
            foreach (CooperativeWorkItem item in _readyQueue)
            {
                item.Complete(QueryWorkState.Cancelled);
                _cancelledCount++;
            }

            _readyQueue.Clear();
            _activeItems.Clear();
            Monitor.PulseAll(_sync);
        }

        _shutdownCts.Cancel();
        try
        {
            Task.WaitAll(_workers.ToArray(), TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        _shutdownCts.Dispose();
    }

    private void InsertSortedLocked(CooperativeWorkItem item)
    {
        int index = _readyQueue.Count;
        for (int i = 0; i < _readyQueue.Count; i++)
        {
            if (item.Priority > _readyQueue[i].Priority)
            {
                index = i;
                break;
            }
        }

        _readyQueue.Insert(index, item);
    }

    private void WorkerLoop()
    {
        while (true)
        {
            CooperativeWorkItem? item = AcquireNextItem();
            if (item is null)
            {
                return;
            }

            Interlocked.Increment(ref _runningWorkers);
            try
            {
                ExecuteItemTurn(item);
            }
            finally
            {
                Interlocked.Decrement(ref _runningWorkers);
            }
        }
    }

    private CooperativeWorkItem? AcquireNextItem()
    {
        lock (_sync)
        {
            while (true)
            {
                if (_disposed)
                {
                    return null;
                }

                if (!_isPaused && _readyQueue.Count > 0)
                {
                    CooperativeWorkItem next = _readyQueue[0];
                    _readyQueue.RemoveAt(0);
                    next.State = QueryWorkState.Running;
                    return next;
                }

                if (_isDraining && _readyQueue.Count == 0)
                {
                    return null;
                }

                Monitor.Wait(_sync);
            }
        }
    }

    private void ExecuteItemTurn(CooperativeWorkItem item)
    {
        bool hasMore = true;
        int slices = 0;
        long startStamp = Stopwatch.GetTimestamp();

        try
        {
            while (hasMore && slices < _maxSlicesPerTurn)
            {
                if (item.Token.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
                {
                    FinalizeItem(item, QueryWorkState.Cancelled, null, slices, startStamp);
                    return;
                }

                hasMore = item.ExecuteOneSlice();
                slices++;
            }
        }
        catch (OperationCanceledException)
        {
            FinalizeItem(item, QueryWorkState.Cancelled, null, slices, startStamp);
            return;
        }
        catch (Exception ex)
        {
            FinalizeItem(item, QueryWorkState.Faulted, ex, slices, startStamp);
            return;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp);
        item.ExecutedSlices += slices;
        item.TotalExecutionTime += elapsed;

        lock (_sync)
        {
            _totalSlicesExecuted += slices;
            if (!hasMore)
            {
                _activeItems.Remove(item.WorkId);
                item.Complete(QueryWorkState.Completed);
                _completedCount++;
                if (_isDraining && _readyQueue.Count == 0)
                {
                    Monitor.PulseAll(_sync);
                }
            }
            else if (item.Token.IsCancellationRequested || _disposed)
            {
                _activeItems.Remove(item.WorkId);
                item.Complete(QueryWorkState.Cancelled);
                _cancelledCount++;
            }
            else
            {
                item.State = QueryWorkState.Yielded;
                InsertSortedLocked(item);
                Monitor.Pulse(_sync);
            }
        }
    }

    private void FinalizeItem(CooperativeWorkItem item, QueryWorkState state, Exception? error, int slices, long startStamp)
    {
        item.ExecutedSlices += slices;
        item.TotalExecutionTime += Stopwatch.GetElapsedTime(startStamp);

        lock (_sync)
        {
            _totalSlicesExecuted += slices;
            _activeItems.Remove(item.WorkId);
            item.Complete(state, error);
            if (state == QueryWorkState.Faulted)
            {
                _faultedCount++;
            }
            else if (state == QueryWorkState.Cancelled)
            {
                _cancelledCount++;
            }

            if (_isDraining && _readyQueue.Count == 0)
            {
                Monitor.PulseAll(_sync);
            }
        }
    }
}
