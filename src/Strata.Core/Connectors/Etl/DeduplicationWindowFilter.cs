using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Connectors.Etl;

public enum DeduplicationPolicy
{
    KeepFirst,
    KeepLatest,
    KeepHighestPriority
}

public sealed record DeduplicationOptions
{
    public required IReadOnlyList<string> KeyColumns { get; init; }
    public required TimeSpan WindowDuration { get; init; }
    public int MaxEntries { get; init; } = 10_000;
    public DeduplicationPolicy Policy { get; init; } = DeduplicationPolicy.KeepFirst;
    public string? PriorityColumn { get; init; }
    public bool CaseInsensitiveKeys { get; init; } = true;
    public bool DropLateOutOfOrder { get; init; } = true;

    public void Validate()
    {
        if (KeyColumns is null || KeyColumns.Count == 0)
        {
            throw new ArgumentException("At least one key column is required.", nameof(KeyColumns));
        }

        if (WindowDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(WindowDuration), WindowDuration, "WindowDuration must be positive.");
        }

        if (MaxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEntries), MaxEntries, "MaxEntries must be positive.");
        }

        if (Policy == DeduplicationPolicy.KeepHighestPriority && string.IsNullOrWhiteSpace(PriorityColumn))
        {
            throw new ArgumentException("PriorityColumn is required for KeepHighestPriority policy.", nameof(PriorityColumn));
        }
    }
}

public sealed record DeduplicationDecision(bool Accepted, bool ReplacedExisting, bool DroppedAsLate, string Key, string Reason);

public sealed record DeduplicationStats(
    long TotalEvaluated,
    long AcceptedCount,
    long DuplicateDroppedCount,
    long ReplacedCount,
    long LateDroppedCount,
    long ExpiredEvictedCount,
    long CapacityEvictedCount,
    int ActiveEntryCount,
    DateTimeOffset? HighWatermark);

public sealed class DeduplicationWindowFilter
{
    private sealed class WindowEntry
    {
        public required string Key { get; init; }
        public DateTimeOffset Timestamp { get; set; }
        public double Priority { get; set; }
        public long Sequence { get; set; }
        public LinkedListNode<WindowEntry>? OrderNode { get; set; }
    }

    private readonly DeduplicationOptions _options;
    private readonly Dictionary<string, WindowEntry> _entries;
    private readonly LinkedList<WindowEntry> _insertionOrder = new();
    private DateTimeOffset? _highWatermark;
    private long _sequence;
    private long _totalEvaluated;
    private long _acceptedCount;
    private long _duplicateDroppedCount;
    private long _replacedCount;
    private long _lateDroppedCount;
    private long _expiredEvictedCount;
    private long _capacityEvictedCount;

    public DeduplicationWindowFilter(DeduplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        var comparer = options.CaseInsensitiveKeys ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _entries = new Dictionary<string, WindowEntry>(comparer);
    }

    public DeduplicationDecision Evaluate(IReadOnlyDictionary<string, object?> row, DateTimeOffset eventTime)
    {
        ArgumentNullException.ThrowIfNull(row);
        _totalEvaluated++;

        string key = BuildCompositeKey(row);

        if (_highWatermark is null || eventTime > _highWatermark.Value)
        {
            _highWatermark = eventTime;
        }

        DateTimeOffset cutoff = _highWatermark.Value - _options.WindowDuration;
        PurgeExpiredInternal(cutoff);

        if (_options.DropLateOutOfOrder && eventTime < cutoff)
        {
            _lateDroppedCount++;
            return new DeduplicationDecision(false, false, true, key, "Event timestamp fell behind active window.");
        }

        double priority = ExtractPriority(row);

        if (!_entries.TryGetValue(key, out WindowEntry? existing))
        {
            EnsureCapacity();
            var entry = new WindowEntry
            {
                Key = key,
                Timestamp = eventTime,
                Priority = priority,
                Sequence = ++_sequence
            };

            entry.OrderNode = _insertionOrder.AddLast(entry);
            _entries[key] = entry;
            _acceptedCount++;
            return new DeduplicationDecision(true, false, false, key, "New key accepted in window.");
        }

        bool shouldReplace = _options.Policy switch
        {
            DeduplicationPolicy.KeepFirst => false,
            DeduplicationPolicy.KeepLatest => eventTime >= existing.Timestamp,
            DeduplicationPolicy.KeepHighestPriority => priority > existing.Priority
                                                       || (priority == existing.Priority && eventTime > existing.Timestamp),
            _ => false
        };

        if (!shouldReplace)
        {
            _duplicateDroppedCount++;
            return new DeduplicationDecision(false, false, false, key, $"Duplicate rejected under {_options.Policy} policy.");
        }

        existing.Timestamp = eventTime;
        existing.Priority = priority;
        existing.Sequence = ++_sequence;
        if (existing.OrderNode is not null)
        {
            _insertionOrder.Remove(existing.OrderNode);
            existing.OrderNode = _insertionOrder.AddLast(existing);
        }

        _acceptedCount++;
        _replacedCount++;
        return new DeduplicationDecision(true, true, false, key, $"Replaced existing entry under {_options.Policy} policy.");
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> FilterBatch(
        IEnumerable<(IReadOnlyDictionary<string, object?> Row, DateTimeOffset Timestamp)> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var accepted = new List<IReadOnlyDictionary<string, object?>>();

        foreach (var (row, timestamp) in events)
        {
            var decision = Evaluate(row, timestamp);
            if (decision.Accepted)
            {
                accepted.Add(row);
            }
        }

        return accepted;
    }

    public int PurgeExpired(DateTimeOffset asOf)
    {
        DateTimeOffset cutoff = asOf - _options.WindowDuration;
        return PurgeExpiredInternal(cutoff);
    }

    public void Reset()
    {
        _entries.Clear();
        _insertionOrder.Clear();
        _highWatermark = null;
        _sequence = 0;
        _totalEvaluated = 0;
        _acceptedCount = 0;
        _duplicateDroppedCount = 0;
        _replacedCount = 0;
        _lateDroppedCount = 0;
        _expiredEvictedCount = 0;
        _capacityEvictedCount = 0;
    }

    public DeduplicationStats GetStats() =>
        new(
            _totalEvaluated,
            _acceptedCount,
            _duplicateDroppedCount,
            _replacedCount,
            _lateDroppedCount,
            _expiredEvictedCount,
            _capacityEvictedCount,
            _entries.Count,
            _highWatermark);

    private int PurgeExpiredInternal(DateTimeOffset cutoff)
    {
        int removed = 0;
        var node = _insertionOrder.First;
        while (node is not null)
        {
            var next = node.Next;
            if (node.Value.Timestamp < cutoff)
            {
                _insertionOrder.Remove(node);
                _entries.Remove(node.Value.Key);
                removed++;
                _expiredEvictedCount++;
            }

            node = next;
        }

        return removed;
    }

    private void EnsureCapacity()
    {
        while (_entries.Count >= _options.MaxEntries && _insertionOrder.First is not null)
        {
            var oldest = _insertionOrder.First;
            _insertionOrder.RemoveFirst();
            _entries.Remove(oldest.Value.Key);
            _capacityEvictedCount++;
        }
    }

    private double ExtractPriority(IReadOnlyDictionary<string, object?> row)
    {
        if (string.IsNullOrWhiteSpace(_options.PriorityColumn))
        {
            return 0d;
        }

        if (!row.TryGetValue(_options.PriorityColumn, out object? value) || value is null)
        {
            return double.NegativeInfinity;
        }

        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal dec => (double)dec,
            string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => throw new FormatException($"Priority column '{_options.PriorityColumn}' value '{value}' is not numeric.")
        };
    }

    private string BuildCompositeKey(IReadOnlyDictionary<string, object?> row)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < _options.KeyColumns.Count; i++)
        {
            string col = _options.KeyColumns[i];
            if (!row.TryGetValue(col, out object? value))
            {
                throw new KeyNotFoundException($"Missing deduplication key column '{col}'.");
            }

            if (value is null)
            {
                sb.Append("N;");
                continue;
            }

            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (_options.CaseInsensitiveKeys)
            {
                text = text.ToUpperInvariant();
            }

            sb.Append('V').Append(text.Length).Append(':').Append(text).Append(';');
        }

        return sb.ToString();
    }
}
