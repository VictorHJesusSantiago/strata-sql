using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Connectors.Cdc;

public enum OutboxMessageStatus
{
    Pending,
    Dispatched,
    Failed,
    DeadLettered
}

public sealed record OutboxMessage(
    Guid Id,
    string AggregateType,
    string AggregateId,
    string EventType,
    string PayloadJson,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset CreatedAtUtc,
    OutboxMessageStatus Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAtUtc,
    DateTimeOffset? DispatchedAtUtc,
    string? LastError);

public sealed record OutboxDispatchResult(
    int Attempted,
    int Dispatched,
    int Retried,
    int DeadLettered,
    IReadOnlyList<Guid> DispatchedIds,
    IReadOnlyList<Guid> DeadLetteredIds);

public sealed class OutboxEventDispatcher
{
    private readonly object _sync = new();
    private readonly List<OutboxMessage> _messages = new();
    private readonly Dictionary<Guid, int> _indexById = new();
    private readonly int _maxAttempts;
    private readonly TimeSpan _baseBackoff;
    private readonly TimeSpan _maxBackoff;

    public OutboxEventDispatcher(
        int maxAttempts = 5,
        TimeSpan? baseBackoff = null,
        TimeSpan? maxBackoff = null)
    {
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max attempts must be at least 1.");
        }

        _maxAttempts = maxAttempts;
        _baseBackoff = baseBackoff ?? TimeSpan.FromSeconds(1);
        _maxBackoff = maxBackoff ?? TimeSpan.FromMinutes(1);
        if (_baseBackoff < TimeSpan.Zero || _maxBackoff < _baseBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBackoff), "Backoff range is invalid.");
        }
    }

    public OutboxMessage Enqueue(
        string aggregateType,
        string aggregateId,
        string eventType,
        string payloadJson,
        IReadOnlyDictionary<string, string>? headers = null,
        Guid? messageId = null,
        DateTimeOffset? createdAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(payloadJson);

        Guid id = messageId ?? Guid.NewGuid();
        var copiedHeaders = headers is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(headers, StringComparer.Ordinal);

        lock (_sync)
        {
            if (_indexById.TryGetValue(id, out int existingIndex))
            {
                return _messages[existingIndex];
            }

            var message = new OutboxMessage(
                id,
                aggregateType,
                aggregateId,
                eventType,
                payloadJson,
                copiedHeaders,
                createdAtUtc ?? DateTimeOffset.UtcNow,
                OutboxMessageStatus.Pending,
                0,
                null,
                null,
                null);

            _indexById[id] = _messages.Count;
            _messages.Add(message);
            return message;
        }
    }

    public OutboxDispatchResult DispatchBatch(
        Func<OutboxMessage, bool> publisher,
        int maxBatchSize,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        if (maxBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchSize), "Batch size must be positive.");
        }

        List<OutboxMessage> candidates;
        lock (_sync)
        {
            candidates = SelectEligibleMessagesLocked(maxBatchSize, nowUtc);
        }

        int attempted = 0;
        var dispatchedIds = new List<Guid>();
        var deadLetteredIds = new List<Guid>();
        int retried = 0;

        foreach (OutboxMessage candidate in candidates)
        {
            attempted++;
            bool succeeded = false;
            string? error = null;

            try
            {
                succeeded = publisher(candidate);
                if (!succeeded)
                {
                    error = "Publisher returned false.";
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            lock (_sync)
            {
                if (!_indexById.TryGetValue(candidate.Id, out int index))
                {
                    continue;
                }

                OutboxMessage current = _messages[index];
                int attempts = current.AttemptCount + 1;
                if (succeeded)
                {
                    _messages[index] = current with
                    {
                        Status = OutboxMessageStatus.Dispatched,
                        AttemptCount = attempts,
                        NextAttemptAtUtc = null,
                        DispatchedAtUtc = nowUtc,
                        LastError = null
                    };
                    dispatchedIds.Add(current.Id);
                }
                else if (attempts >= _maxAttempts)
                {
                    _messages[index] = current with
                    {
                        Status = OutboxMessageStatus.DeadLettered,
                        AttemptCount = attempts,
                        NextAttemptAtUtc = null,
                        LastError = error
                    };
                    deadLetteredIds.Add(current.Id);
                }
                else
                {
                    TimeSpan delay = ComputeBackoff(attempts);
                    _messages[index] = current with
                    {
                        Status = OutboxMessageStatus.Failed,
                        AttemptCount = attempts,
                        NextAttemptAtUtc = nowUtc + delay,
                        LastError = error
                    };
                    retried++;
                }
            }
        }

        return new OutboxDispatchResult(
            attempted,
            dispatchedIds.Count,
            retried,
            deadLetteredIds.Count,
            dispatchedIds,
            deadLetteredIds);
    }

    public bool RequeueDeadLetter(Guid messageId, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (!_indexById.TryGetValue(messageId, out int index))
            {
                return false;
            }

            OutboxMessage current = _messages[index];
            if (current.Status != OutboxMessageStatus.DeadLettered)
            {
                return false;
            }

            _messages[index] = current with
            {
                Status = OutboxMessageStatus.Pending,
                AttemptCount = 0,
                NextAttemptAtUtc = nowUtc,
                LastError = null
            };
            return true;
        }
    }

    public int PurgeDispatched(DateTimeOffset olderThanUtc)
    {
        lock (_sync)
        {
            int removed = _messages.RemoveAll(m =>
                m.Status == OutboxMessageStatus.Dispatched &&
                m.DispatchedAtUtc.HasValue &&
                m.DispatchedAtUtc.Value <= olderThanUtc);

            if (removed > 0)
            {
                _indexById.Clear();
                for (int i = 0; i < _messages.Count; i++)
                {
                    _indexById[_messages[i].Id] = i;
                }
            }

            return removed;
        }
    }

    public OutboxMessage GetMessage(Guid messageId)
    {
        lock (_sync)
        {
            if (!_indexById.TryGetValue(messageId, out int index))
            {
                throw new KeyNotFoundException($"Outbox message '{messageId}' was not found.");
            }

            return _messages[index];
        }
    }

    public IReadOnlyDictionary<OutboxMessageStatus, int> GetStatusCounts()
    {
        lock (_sync)
        {
            var counts = new Dictionary<OutboxMessageStatus, int>
            {
                [OutboxMessageStatus.Pending] = 0,
                [OutboxMessageStatus.Dispatched] = 0,
                [OutboxMessageStatus.Failed] = 0,
                [OutboxMessageStatus.DeadLettered] = 0
            };

            foreach (OutboxMessage message in _messages)
            {
                counts[message.Status]++;
            }

            return counts;
        }
    }

    private List<OutboxMessage> SelectEligibleMessagesLocked(int maxBatchSize, DateTimeOffset nowUtc)
    {
        var blockedAggregates = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<OutboxMessage>(Math.Min(maxBatchSize, 64));

        foreach (OutboxMessage message in _messages)
        {
            if (message.Status == OutboxMessageStatus.Dispatched ||
                message.Status == OutboxMessageStatus.DeadLettered)
            {
                continue;
            }

            string aggregateKey = $"{message.AggregateType}\u001f{message.AggregateId}";
            if (blockedAggregates.Contains(aggregateKey))
            {
                continue;
            }

            bool ready = message.NextAttemptAtUtc is null || message.NextAttemptAtUtc.Value <= nowUtc;
            if (!ready)
            {
                blockedAggregates.Add(aggregateKey);
                continue;
            }

            selected.Add(message);
            blockedAggregates.Add(aggregateKey);
            if (selected.Count >= maxBatchSize)
            {
                break;
            }
        }

        return selected;
    }

    private TimeSpan ComputeBackoff(int attemptCount)
    {
        double multiplier = Math.Pow(2, Math.Max(0, attemptCount - 1));
        double ticks = _baseBackoff.Ticks * multiplier;
        if (ticks >= _maxBackoff.Ticks)
        {
            return _maxBackoff;
        }

        return TimeSpan.FromTicks((long)ticks);
    }
}
