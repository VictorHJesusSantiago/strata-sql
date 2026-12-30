using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Connectors.Cdc;

public enum SinkApplyOutcome
{
    Applied,
    SkippedDuplicate,
    SkippedStale,
    Failed
}

public sealed record SinkApplyResult(
    string EventId,
    string TargetKey,
    SinkApplyOutcome Outcome,
    long AppliedLsn,
    string? ErrorMessage);

public sealed record SinkApplySummary(
    int Total,
    int Applied,
    int SkippedDuplicate,
    int SkippedStale,
    int Failed);

public sealed class IdempotentSinkApplier
{
    private readonly object _sync = new();
    private readonly int _maxDedupWindowSize;
    private readonly string _defaultKeyColumn;
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _keyHighWatermarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, object?>?> _rows = new(StringComparer.Ordinal);
    private long _appliedCount;

    public IdempotentSinkApplier(int maxDedupWindowSize = 4096, string defaultKeyColumn = "id")
    {
        if (maxDedupWindowSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDedupWindowSize), "Dedup window must be positive.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(defaultKeyColumn);
        _maxDedupWindowSize = maxDedupWindowSize;
        _defaultKeyColumn = defaultKeyColumn;
    }

    public SinkApplyResult ApplyEnvelope(
        string eventId,
        DebeziumEnvelope envelope,
        string? primaryKeyOverride = null,
        bool tombstoneOnDelete = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentNullException.ThrowIfNull(envelope);

        string tablePrefix = BuildTablePrefix(envelope.Source.Schema, envelope.Source.Table);
        long lsn = envelope.Source.Lsn;

        lock (_sync)
        {
            if (_seenEventIds.Contains(eventId))
            {
                return new SinkApplyResult(eventId, tablePrefix, SinkApplyOutcome.SkippedDuplicate, lsn, null);
            }

            if (string.Equals(envelope.Op, "t", StringComparison.OrdinalIgnoreCase))
            {
                ApplyTruncateLocked(tablePrefix);
                RecordSeenEventLocked(eventId);
                _appliedCount++;
                return new SinkApplyResult(eventId, tablePrefix, SinkApplyOutcome.Applied, lsn, null);
            }

            string? pk = primaryKeyOverride ?? ExtractPrimaryKey(envelope);
            if (string.IsNullOrWhiteSpace(pk))
            {
                return new SinkApplyResult(
                    eventId,
                    tablePrefix,
                    SinkApplyOutcome.Failed,
                    lsn,
                    "Unable to determine primary key for sink row.");
            }

            string targetKey = $"{tablePrefix}:{pk}";
            if (_keyHighWatermarks.TryGetValue(targetKey, out long watermark) && lsn < watermark)
            {
                RecordSeenEventLocked(eventId);
                return new SinkApplyResult(eventId, targetKey, SinkApplyOutcome.SkippedStale, watermark, null);
            }

            bool applied = ApplyMutationLocked(targetKey, envelope, tombstoneOnDelete, out string? error);
            if (!applied)
            {
                return new SinkApplyResult(eventId, targetKey, SinkApplyOutcome.Failed, lsn, error);
            }

            _keyHighWatermarks[targetKey] = lsn;
            RecordSeenEventLocked(eventId);
            _appliedCount++;
            return new SinkApplyResult(eventId, targetKey, SinkApplyOutcome.Applied, lsn, null);
        }
    }

    public (SinkApplySummary Summary, IReadOnlyList<SinkApplyResult> Results) ApplyBatch(
        IEnumerable<(string EventId, DebeziumEnvelope Envelope)> items,
        bool tombstoneOnDelete = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        var results = new List<SinkApplyResult>();
        int applied = 0;
        int duplicate = 0;
        int stale = 0;
        int failed = 0;

        foreach ((string eventId, DebeziumEnvelope envelope) in items)
        {
            SinkApplyResult result = ApplyEnvelope(eventId, envelope, null, tombstoneOnDelete);
            results.Add(result);
            switch (result.Outcome)
            {
                case SinkApplyOutcome.Applied:
                    applied++;
                    break;
                case SinkApplyOutcome.SkippedDuplicate:
                    duplicate++;
                    break;
                case SinkApplyOutcome.SkippedStale:
                    stale++;
                    break;
                case SinkApplyOutcome.Failed:
                    failed++;
                    break;
            }
        }

        var summary = new SinkApplySummary(results.Count, applied, duplicate, stale, failed);
        return (summary, results);
    }

    public bool TryGetRow(string schema, string table, string primaryKey, out IReadOnlyDictionary<string, object?>? row)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryKey);

        string targetKey = $"{BuildTablePrefix(schema, table)}:{primaryKey}";
        lock (_sync)
        {
            if (_rows.TryGetValue(targetKey, out Dictionary<string, object?>? stored))
            {
                row = stored is null ? null : new Dictionary<string, object?>(stored, StringComparer.Ordinal);
                return true;
            }

            row = null;
            return false;
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>?> SnapshotTable(string schema, string table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string prefix = $"{BuildTablePrefix(schema, table)}:";

        lock (_sync)
        {
            var snapshot = new Dictionary<string, IReadOnlyDictionary<string, object?>?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Dictionary<string, object?>?> pair in _rows)
            {
                if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string pk = pair.Key[prefix.Length..];
                snapshot[pk] = pair.Value is null ? null : new Dictionary<string, object?>(pair.Value, StringComparer.Ordinal);
            }

            return snapshot;
        }
    }

    public long GetAppliedCount()
    {
        lock (_sync)
        {
            return _appliedCount;
        }
    }

    public int GetDedupWindowCount()
    {
        lock (_sync)
        {
            return _seenEventIds.Count;
        }
    }

    private bool ApplyMutationLocked(
        string targetKey,
        DebeziumEnvelope envelope,
        bool tombstoneOnDelete,
        out string? error)
    {
        error = null;
        string op = envelope.Op.ToLowerInvariant();
        switch (op)
        {
            case "c":
            case "u":
            case "r":
                if (envelope.After is null)
                {
                    error = $"Envelope op '{envelope.Op}' requires a non-null 'after' payload.";
                    return false;
                }

                _rows[targetKey] = new Dictionary<string, object?>(envelope.After, StringComparer.Ordinal);
                return true;
            case "d":
                if (tombstoneOnDelete)
                {
                    _rows[targetKey] = null;
                }
                else
                {
                    _rows.Remove(targetKey);
                }

                return true;
            default:
                error = $"Unsupported Debezium op '{envelope.Op}'.";
                return false;
        }
    }

    private void ApplyTruncateLocked(string tablePrefix)
    {
        string prefix = $"{tablePrefix}:";
        List<string> keysToRemove = _rows.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();

        foreach (string key in keysToRemove)
        {
            _rows.Remove(key);
            _keyHighWatermarks.Remove(key);
        }
    }

    private void RecordSeenEventLocked(string eventId)
    {
        if (!_seenEventIds.Add(eventId))
        {
            return;
        }

        _seenOrder.Enqueue(eventId);
        while (_seenOrder.Count > _maxDedupWindowSize)
        {
            string evicted = _seenOrder.Dequeue();
            _seenEventIds.Remove(evicted);
        }
    }

    private string? ExtractPrimaryKey(DebeziumEnvelope envelope)
    {
        IReadOnlyDictionary<string, object?>? candidate = envelope.After ?? envelope.Before;
        if (candidate is null)
        {
            return null;
        }

        if (candidate.TryGetValue(_defaultKeyColumn, out object? value) && value is not null)
        {
            return value.ToString();
        }

        return null;
    }

    private static string BuildTablePrefix(string schema, string table) => $"{schema}.{table}";
}
