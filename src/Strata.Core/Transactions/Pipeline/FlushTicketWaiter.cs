using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Transactions.Pipeline;

public enum FlushTicketStatus
{
    Pending = 0,
    Flushed = 1,
    Failed = 2,
    TimedOut = 3,
    Cancelled = 4
}

public sealed record FlushTicket(
    long TicketId,
    long TransactionId,
    long TargetLsn,
    long IssuedAtTicks);

public sealed record FlushWaitResult(
    long TicketId,
    long TargetLsn,
    FlushTicketStatus Status,
    long DurableLsn,
    string? ErrorMessage);

public sealed record FlushWaiterSnapshot(
    long DurableLsn,
    long HighestTargetLsn,
    int PendingWaiterCount,
    long IssuedCount,
    long FlushedCount,
    long FailedCount,
    long TimedOutCount,
    long CancelledCount);

public sealed class FlushTicketWaiter
{
    private sealed class WaiterEntry
    {
        public WaiterEntry(FlushTicket ticket)
        {
            Ticket = ticket;
            Status = FlushTicketStatus.Pending;
            Completion = new TaskCompletionSource<FlushWaitResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public FlushTicket Ticket { get; }
        public FlushTicketStatus Status { get; set; }
        public string? ErrorMessage { get; set; }
        public TaskCompletionSource<FlushWaitResult> Completion { get; }
    }

    private readonly object _gate = new();
    private readonly SortedDictionary<long, List<WaiterEntry>> _pendingByLsn = new();
    private readonly Dictionary<long, WaiterEntry> _ticketsById = new();
    private long _nextTicketId = 1;
    private long _durableLsn;
    private long _highestTargetLsn;
    private long _issuedCount;
    private long _flushedCount;
    private long _failedCount;
    private long _timedOutCount;
    private long _cancelledCount;

    public FlushTicketWaiter(long initialDurableLsn = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialDurableLsn);
        _durableLsn = initialDurableLsn;
        _highestTargetLsn = initialDurableLsn;
    }

    public FlushTicket IssueTicket(long transactionId, long targetLsn, long issuedAtTicks = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transactionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetLsn);

        lock (_gate)
        {
            long id = _nextTicketId++;
            FlushTicket ticket = new(id, transactionId, targetLsn, issuedAtTicks);
            WaiterEntry entry = new(ticket);
            _issuedCount++;

            if (targetLsn > _highestTargetLsn)
            {
                _highestTargetLsn = targetLsn;
            }

            if (targetLsn <= _durableLsn)
            {
                entry.Status = FlushTicketStatus.Flushed;
                _flushedCount++;
                entry.Completion.TrySetResult(
                    new FlushWaitResult(id, targetLsn, FlushTicketStatus.Flushed, _durableLsn, null));
            }
            else
            {
                if (!_pendingByLsn.TryGetValue(targetLsn, out List<WaiterEntry>? list))
                {
                    list = new List<WaiterEntry>();
                    _pendingByLsn[targetLsn] = list;
                }

                list.Add(entry);
            }

            _ticketsById[id] = entry;
            return ticket;
        }
    }

    public int MarkFlushedUpTo(long durableLsn)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(durableLsn);

        List<(WaiterEntry Entry, FlushWaitResult Result)> ready = new();
        lock (_gate)
        {
            if (durableLsn > _durableLsn)
            {
                _durableLsn = durableLsn;
            }

            List<long> completedKeys = _pendingByLsn.Keys
                .TakeWhile(lsn => lsn <= _durableLsn)
                .ToList();

            foreach (long lsn in completedKeys)
            {
                List<WaiterEntry> entries = _pendingByLsn[lsn];
                _pendingByLsn.Remove(lsn);
                foreach (WaiterEntry entry in entries)
                {
                    if (entry.Status != FlushTicketStatus.Pending)
                    {
                        continue;
                    }

                    entry.Status = FlushTicketStatus.Flushed;
                    _flushedCount++;
                    FlushWaitResult result = new(
                        entry.Ticket.TicketId,
                        entry.Ticket.TargetLsn,
                        FlushTicketStatus.Flushed,
                        _durableLsn,
                        null);
                    ready.Add((entry, result));
                }
            }
        }

        foreach ((WaiterEntry entry, FlushWaitResult result) in ready)
        {
            entry.Completion.TrySetResult(result);
        }

        return ready.Count;
    }

    public int FailUpTo(long failedLsn, string errorMessage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(failedLsn);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);

        List<(WaiterEntry Entry, FlushWaitResult Result)> failed = new();
        lock (_gate)
        {
            List<long> affectedKeys = _pendingByLsn.Keys
                .TakeWhile(lsn => lsn <= failedLsn)
                .ToList();

            foreach (long lsn in affectedKeys)
            {
                List<WaiterEntry> entries = _pendingByLsn[lsn];
                _pendingByLsn.Remove(lsn);
                foreach (WaiterEntry entry in entries)
                {
                    if (entry.Status != FlushTicketStatus.Pending)
                    {
                        continue;
                    }

                    entry.Status = FlushTicketStatus.Failed;
                    entry.ErrorMessage = errorMessage;
                    _failedCount++;
                    FlushWaitResult result = new(
                        entry.Ticket.TicketId,
                        entry.Ticket.TargetLsn,
                        FlushTicketStatus.Failed,
                        _durableLsn,
                        errorMessage);
                    failed.Add((entry, result));
                }
            }
        }

        foreach ((WaiterEntry entry, FlushWaitResult result) in failed)
        {
            entry.Completion.TrySetResult(result);
        }

        return failed.Count;
    }

    public FlushWaitResult Wait(long ticketId, TimeSpan timeout)
    {
        WaiterEntry entry = GetEntry(ticketId);
        if (entry.Completion.Task.Wait(timeout))
        {
            return entry.Completion.Task.GetAwaiter().GetResult();
        }

        return MarkTerminalIfPending(entry, FlushTicketStatus.TimedOut, "Flush ticket wait timed out.");
    }

    public async Task<FlushWaitResult> WaitAsync(long ticketId, CancellationToken cancellationToken)
    {
        WaiterEntry entry = GetEntry(ticketId);
        if (entry.Completion.Task.IsCompleted)
        {
            return await entry.Completion.Task.ConfigureAwait(false);
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task delayTask = Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        Task completed = await Task.WhenAny(entry.Completion.Task, delayTask).ConfigureAwait(false);
        if (completed == entry.Completion.Task)
        {
            linked.Cancel();
            return await entry.Completion.Task.ConfigureAwait(false);
        }

        return MarkTerminalIfPending(entry, FlushTicketStatus.Cancelled, "Flush ticket wait cancelled.");
    }

    public bool CancelTicket(long ticketId)
    {
        WaiterEntry entry = GetEntry(ticketId);
        FlushWaitResult result = MarkTerminalIfPending(entry, FlushTicketStatus.Cancelled, "Cancelled by caller.");
        return result.Status == FlushTicketStatus.Cancelled;
    }

    public FlushTicketStatus GetTicketStatus(long ticketId)
    {
        lock (_gate)
        {
            if (!_ticketsById.TryGetValue(ticketId, out WaiterEntry? entry))
            {
                throw new KeyNotFoundException($"Flush ticket {ticketId} was not found.");
            }

            return entry.Status;
        }
    }

    public FlushWaiterSnapshot Snapshot()
    {
        lock (_gate)
        {
            int pendingCount = _pendingByLsn.Values.Sum(list => list.Count);
            return new FlushWaiterSnapshot(
                _durableLsn,
                _highestTargetLsn,
                pendingCount,
                _issuedCount,
                _flushedCount,
                _failedCount,
                _timedOutCount,
                _cancelledCount);
        }
    }

    private WaiterEntry GetEntry(long ticketId)
    {
        lock (_gate)
        {
            if (!_ticketsById.TryGetValue(ticketId, out WaiterEntry? entry))
            {
                throw new KeyNotFoundException($"Flush ticket {ticketId} was not found.");
            }

            return entry;
        }
    }

    private FlushWaitResult MarkTerminalIfPending(WaiterEntry entry, FlushTicketStatus status, string reason)
    {
        FlushWaitResult result;
        lock (_gate)
        {
            if (entry.Status == FlushTicketStatus.Pending)
            {
                entry.Status = status;
                entry.ErrorMessage = reason;
                RemovePendingEntryLocked(entry);
                if (status == FlushTicketStatus.TimedOut)
                {
                    _timedOutCount++;
                }
                else if (status == FlushTicketStatus.Cancelled)
                {
                    _cancelledCount++;
                }
            }

            result = new FlushWaitResult(
                entry.Ticket.TicketId,
                entry.Ticket.TargetLsn,
                entry.Status,
                _durableLsn,
                entry.ErrorMessage);
        }

        entry.Completion.TrySetResult(result);
        return result;
    }

    private void RemovePendingEntryLocked(WaiterEntry entry)
    {
        if (!_pendingByLsn.TryGetValue(entry.Ticket.TargetLsn, out List<WaiterEntry>? list))
        {
            return;
        }

        list.Remove(entry);
        if (list.Count == 0)
        {
            _pendingByLsn.Remove(entry.Ticket.TargetLsn);
        }
    }
}
