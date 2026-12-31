using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Runtime.Scheduler;

public enum CancellationReason
{
    None,
    Manual,
    Timeout,
    LinkedParent,
    Shutdown
}

public sealed class WatchedQueryHandle
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationToken _token;

    internal WatchedQueryHandle(
        string queryId,
        DateTimeOffset startedAtUtc,
        DateTimeOffset? deadlineUtc,
        CancellationToken token,
        Func<DateTimeOffset> clock)
    {
        QueryId = queryId;
        StartedAtUtc = startedAtUtc;
        DeadlineUtc = deadlineUtc;
        _token = token;
        _clock = clock;
        Reason = CancellationReason.None;
    }

    public string QueryId { get; }

    public DateTimeOffset StartedAtUtc { get; }

    public DateTimeOffset? DeadlineUtc { get; internal set; }

    public CancellationReason Reason { get; internal set; }

    public CancellationToken Token => _token;

    public bool IsCancellationRequested => _token.IsCancellationRequested;

    public TimeSpan? RemainingTime
    {
        get
        {
            DateTimeOffset? deadline = DeadlineUtc;
            if (!deadline.HasValue)
            {
                return null;
            }

            TimeSpan remaining = deadline.Value - _clock();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
}

public sealed class CancellationTokenWatcher : IDisposable
{
    private sealed class WatchEntry : IDisposable
    {
        public WatchEntry(
            WatchedQueryHandle handle,
            CancellationTokenSource cts,
            CancellationTokenRegistration linkedRegistration,
            Action<string, CancellationReason>? onCancel)
        {
            Handle = handle;
            Cts = cts;
            LinkedRegistration = linkedRegistration;
            OnCancel = onCancel;
        }

        public WatchedQueryHandle Handle { get; }

        public CancellationTokenSource Cts { get; }

        public CancellationTokenRegistration LinkedRegistration { get; }

        public Action<string, CancellationReason>? OnCancel { get; }

        public int CallbackInvoked;

        public void Dispose()
        {
            LinkedRegistration.Dispose();
            Cts.Dispose();
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, WatchEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationReason> _reasons = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private long _totalRegistered;
    private long _totalCancelled;
    private bool _disposed;

    public CancellationTokenWatcher(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int ActiveCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public long TotalRegistered
    {
        get
        {
            lock (_sync)
            {
                return _totalRegistered;
            }
        }
    }

    public long TotalCancelled
    {
        get
        {
            lock (_sync)
            {
                return _totalCancelled;
            }
        }
    }

    public WatchedQueryHandle Register(
        string queryId,
        TimeSpan? timeout = null,
        CancellationToken linkedToken = default,
        Action<string, CancellationReason>? onCancel = null)
    {
        if (string.IsNullOrWhiteSpace(queryId))
        {
            throw new ArgumentException("Query ID must not be empty.", nameof(queryId));
        }

        if (timeout.HasValue && timeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive when specified.");
        }

        WatchEntry entry;
        bool triggerParentImmediately;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.ContainsKey(queryId))
            {
                throw new InvalidOperationException($"Query '{queryId}' is already being watched.");
            }

            DateTimeOffset now = _clock();
            DateTimeOffset? deadline = timeout.HasValue ? now + timeout.Value : null;
            var cts = new CancellationTokenSource();
            var handle = new WatchedQueryHandle(queryId, now, deadline, cts.Token, _clock);
            CancellationTokenRegistration registration = default;

            if (linkedToken.CanBeCanceled)
            {
                registration = linkedToken.Register(() => Cancel(queryId, CancellationReason.LinkedParent));
            }

            entry = new WatchEntry(handle, cts, registration, onCancel);
            _entries[queryId] = entry;
            _reasons[queryId] = CancellationReason.None;
            _totalRegistered++;
            triggerParentImmediately = linkedToken.IsCancellationRequested;
        }

        if (triggerParentImmediately)
        {
            Cancel(queryId, CancellationReason.LinkedParent);
        }

        return entry.Handle;
    }

    public bool Cancel(string queryId, CancellationReason reason = CancellationReason.Manual)
    {
        if (reason == CancellationReason.None)
        {
            throw new ArgumentException("Cancellation reason must not be None.", nameof(reason));
        }

        WatchEntry? entry;
        Action<string, CancellationReason>? callback = null;
        bool firstCancel = false;

        lock (_sync)
        {
            if (!_entries.TryGetValue(queryId, out entry))
            {
                return false;
            }

            if (entry.Handle.Reason == CancellationReason.None)
            {
                entry.Handle.Reason = reason;
                _reasons[queryId] = reason;
                _totalCancelled++;
                firstCancel = true;
                callback = entry.OnCancel;
            }
        }

        if (!firstCancel)
        {
            return false;
        }

        entry.Cts.Cancel();
        if (callback is not null && Interlocked.Exchange(ref entry.CallbackInvoked, 1) == 0)
        {
            callback(queryId, reason);
        }

        return true;
    }

    public int CancelAll(CancellationReason reason = CancellationReason.Shutdown)
    {
        if (reason == CancellationReason.None)
        {
            throw new ArgumentException("Cancellation reason must not be None.", nameof(reason));
        }

        string[] ids;
        lock (_sync)
        {
            ids = new string[_entries.Count];
            _entries.Keys.CopyTo(ids, 0);
        }

        int cancelled = 0;
        foreach (string id in ids)
        {
            if (Cancel(id, reason))
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    public bool ExtendDeadline(string queryId, TimeSpan extension)
    {
        if (extension <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(extension), "Extension must be positive.");
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(queryId, out WatchEntry? entry))
            {
                return false;
            }

            if (!entry.Handle.DeadlineUtc.HasValue || entry.Handle.Reason != CancellationReason.None)
            {
                return false;
            }

            entry.Handle.DeadlineUtc = entry.Handle.DeadlineUtc.Value + extension;
            return true;
        }
    }

    public int SweepExpired()
    {
        DateTimeOffset now = _clock();
        List<string>? expired = null;

        lock (_sync)
        {
            foreach (KeyValuePair<string, WatchEntry> pair in _entries)
            {
                WatchedQueryHandle handle = pair.Value.Handle;
                if (handle.Reason == CancellationReason.None &&
                    handle.DeadlineUtc.HasValue &&
                    now >= handle.DeadlineUtc.Value)
                {
                    expired ??= new List<string>();
                    expired.Add(pair.Key);
                }
            }
        }

        if (expired is null)
        {
            return 0;
        }

        int count = 0;
        foreach (string id in expired)
        {
            if (Cancel(id, CancellationReason.Timeout))
            {
                count++;
            }
        }

        return count;
    }

    public bool Unregister(string queryId)
    {
        WatchEntry? entry;
        lock (_sync)
        {
            if (!_entries.Remove(queryId, out entry))
            {
                return false;
            }
        }

        entry.Dispose();
        return true;
    }

    public bool TryGetReason(string queryId, out CancellationReason reason)
    {
        lock (_sync)
        {
            return _reasons.TryGetValue(queryId, out reason);
        }
    }

    public bool TryGetHandle(string queryId, out WatchedQueryHandle? handle)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(queryId, out WatchEntry? entry))
            {
                handle = entry.Handle;
                return true;
            }

            handle = null;
            return false;
        }
    }

    public IReadOnlyList<string> GetActiveQueryIds()
    {
        lock (_sync)
        {
            return new List<string>(_entries.Keys);
        }
    }

    public void Dispose()
    {
        List<WatchEntry> toDispose;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toDispose = new List<WatchEntry>(_entries.Values);
            _entries.Clear();
        }

        foreach (WatchEntry entry in toDispose)
        {
            if (entry.Handle.Reason == CancellationReason.None)
            {
                entry.Handle.Reason = CancellationReason.Shutdown;
                entry.Cts.Cancel();
                if (entry.OnCancel is not null && Interlocked.Exchange(ref entry.CallbackInvoked, 1) == 0)
                {
                    entry.OnCancel(entry.Handle.QueryId, CancellationReason.Shutdown);
                }
            }

            entry.Dispose();
        }
    }
}
