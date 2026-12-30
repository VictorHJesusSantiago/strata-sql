using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Connectors.Cdc;

public enum LogicalChangeOperation
{
    Insert,
    Update,
    Delete,
    Truncate,
    Begin,
    Commit
}

public sealed record LogicalDecodingRecord(
    long Lsn,
    long TransactionId,
    string Schema,
    string Table,
    LogicalChangeOperation Operation,
    IReadOnlyDictionary<string, object?>? Before,
    IReadOnlyDictionary<string, object?>? After,
    DateTimeOffset TimestampUtc,
    IReadOnlyList<string> KeyColumns);

public sealed record LogicalSlotState(
    string SlotName,
    long ConfirmedFlushLsn,
    long RestartLsn,
    bool Active,
    int BufferedRecordCount);

public sealed class LogicalDecodingEmitter
{
    private readonly object _sync = new();
    private readonly Dictionary<string, SlotTracker> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LogicalDecodingRecord>> _activeTransactions = new();
    private readonly List<LogicalDecodingRecord> _committedWal = new();
    private readonly HashSet<string> _includedTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _keyColumnsByTable = new(StringComparer.OrdinalIgnoreCase);
    private long _nextLsn = 100;
    private long _nextTxId = 1;

    public void RegisterTableFilter(string schema, string table, IReadOnlyList<string>? keyColumns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string fullName = FormatTableKey(schema, table);
        lock (_sync)
        {
            _includedTables.Add(fullName);
            if (keyColumns is { Count: > 0 })
            {
                _keyColumnsByTable[fullName] = keyColumns.ToArray();
            }
        }
    }

    public void CreateSlot(string slotName, long startLsn = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        if (startLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startLsn), "Start LSN cannot be negative.");
        }

        lock (_sync)
        {
            if (_slots.ContainsKey(slotName))
            {
                throw new InvalidOperationException($"Replication slot '{slotName}' already exists.");
            }

            _slots[slotName] = new SlotTracker(slotName, startLsn, startLsn);
        }
    }

    public bool DropSlot(string slotName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        lock (_sync)
        {
            return _slots.Remove(slotName);
        }
    }

    public LogicalSlotState GetSlotState(string slotName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        lock (_sync)
        {
            SlotTracker tracker = GetSlotOrThrow(slotName);
            int buffered = _committedWal.Count(r => r.Lsn > tracker.ConfirmedFlushLsn);
            return new LogicalSlotState(
                tracker.SlotName,
                tracker.ConfirmedFlushLsn,
                tracker.RestartLsn,
                tracker.Active,
                buffered);
        }
    }

    public long BeginTransaction(DateTimeOffset? timestampUtc = null)
    {
        lock (_sync)
        {
            long txId = _nextTxId++;
            long lsn = _nextLsn++;
            var beginRecord = new LogicalDecodingRecord(
                lsn,
                txId,
                string.Empty,
                string.Empty,
                LogicalChangeOperation.Begin,
                null,
                null,
                timestampUtc ?? DateTimeOffset.UtcNow,
                Array.Empty<string>());
            _activeTransactions[txId.ToString()] = new List<LogicalDecodingRecord> { beginRecord };
            return txId;
        }
    }

    public long EmitInsert(long transactionId, string schema, string table, IReadOnlyDictionary<string, object?> after, DateTimeOffset? timestampUtc = null)
    {
        ArgumentNullException.ThrowIfNull(after);
        return EmitRowChange(transactionId, schema, table, LogicalChangeOperation.Insert, null, CloneRow(after), timestampUtc);
    }

    public long EmitUpdate(long transactionId, string schema, string table, IReadOnlyDictionary<string, object?> before, IReadOnlyDictionary<string, object?> after, DateTimeOffset? timestampUtc = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return EmitRowChange(transactionId, schema, table, LogicalChangeOperation.Update, CloneRow(before), CloneRow(after), timestampUtc);
    }

    public long EmitDelete(long transactionId, string schema, string table, IReadOnlyDictionary<string, object?> before, DateTimeOffset? timestampUtc = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        return EmitRowChange(transactionId, schema, table, LogicalChangeOperation.Delete, CloneRow(before), null, timestampUtc);
    }

    public long EmitTruncate(long transactionId, string schema, string table, DateTimeOffset? timestampUtc = null)
    {
        return EmitRowChange(transactionId, schema, table, LogicalChangeOperation.Truncate, null, null, timestampUtc);
    }

    public long CommitTransaction(long transactionId, DateTimeOffset? timestampUtc = null)
    {
        string txKey = transactionId.ToString();
        lock (_sync)
        {
            if (!_activeTransactions.TryGetValue(txKey, out List<LogicalDecodingRecord>? buffer))
            {
                throw new InvalidOperationException($"Transaction {transactionId} is not active.");
            }

            long commitLsn = _nextLsn++;
            var commitRecord = new LogicalDecodingRecord(
                commitLsn,
                transactionId,
                string.Empty,
                string.Empty,
                LogicalChangeOperation.Commit,
                null,
                null,
                timestampUtc ?? DateTimeOffset.UtcNow,
                Array.Empty<string>());
            buffer.Add(commitRecord);
            _committedWal.AddRange(buffer);
            _activeTransactions.Remove(txKey);
            return commitLsn;
        }
    }

    public bool RollbackTransaction(long transactionId)
    {
        lock (_sync)
        {
            return _activeTransactions.Remove(transactionId.ToString());
        }
    }

    public IReadOnlyList<LogicalDecodingRecord> Poll(string slotName, int maxRecords, bool includeTransactionMarkers = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        if (maxRecords <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecords), "Max records must be positive.");
        }

        lock (_sync)
        {
            SlotTracker tracker = GetSlotOrThrow(slotName);
            var results = new List<LogicalDecodingRecord>(Math.Min(maxRecords, 64));
            foreach (LogicalDecodingRecord record in _committedWal)
            {
                if (record.Lsn <= tracker.ConfirmedFlushLsn)
                {
                    continue;
                }

                if (!includeTransactionMarkers &&
                    (record.Operation == LogicalChangeOperation.Begin || record.Operation == LogicalChangeOperation.Commit))
                {
                    continue;
                }

                results.Add(record);
                if (results.Count >= maxRecords)
                {
                    break;
                }
            }

            return results;
        }
    }

    public void AdvanceSlot(string slotName, long confirmedFlushLsn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        lock (_sync)
        {
            SlotTracker tracker = GetSlotOrThrow(slotName);
            if (confirmedFlushLsn < tracker.ConfirmedFlushLsn)
            {
                throw new InvalidOperationException(
                    $"Cannot rewind slot '{slotName}' from LSN {tracker.ConfirmedFlushLsn} to {confirmedFlushLsn}.");
            }

            tracker.ConfirmedFlushLsn = confirmedFlushLsn;
            tracker.RestartLsn = Math.Max(tracker.RestartLsn, confirmedFlushLsn);
        }
    }

    public static IReadOnlyList<string> ComputeChangedColumns(LogicalDecodingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Operation != LogicalChangeOperation.Update || record.Before is null || record.After is null)
        {
            return Array.Empty<string>();
        }

        var keys = new HashSet<string>(record.Before.Keys, StringComparer.Ordinal);
        keys.UnionWith(record.After.Keys);
        var changed = new List<string>();
        foreach (string key in keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            record.Before.TryGetValue(key, out object? oldVal);
            record.After.TryGetValue(key, out object? newVal);
            if (!Equals(oldVal, newVal))
            {
                changed.Add(key);
            }
        }

        return changed;
    }

    private long EmitRowChange(
        long transactionId,
        string schema,
        string table,
        LogicalChangeOperation operation,
        Dictionary<string, object?>? before,
        Dictionary<string, object?>? after,
        DateTimeOffset? timestampUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        string txKey = transactionId.ToString();
        string fullName = FormatTableKey(schema, table);

        lock (_sync)
        {
            if (!_activeTransactions.TryGetValue(txKey, out List<LogicalDecodingRecord>? buffer))
            {
                throw new InvalidOperationException($"Transaction {transactionId} is not active.");
            }

            if (_includedTables.Count > 0 && !_includedTables.Contains(fullName))
            {
                return -1;
            }

            long lsn = _nextLsn++;
            IReadOnlyList<string> keyColumns = _keyColumnsByTable.TryGetValue(fullName, out string[]? keys)
                ? keys
                : Array.Empty<string>();

            var record = new LogicalDecodingRecord(
                lsn,
                transactionId,
                schema,
                table,
                operation,
                before,
                after,
                timestampUtc ?? DateTimeOffset.UtcNow,
                keyColumns);
            buffer.Add(record);
            return lsn;
        }
    }

    private SlotTracker GetSlotOrThrow(string slotName)
    {
        if (!_slots.TryGetValue(slotName, out SlotTracker? tracker))
        {
            throw new KeyNotFoundException($"Replication slot '{slotName}' was not found.");
        }

        return tracker;
    }

    private static string FormatTableKey(string schema, string table) => $"{schema}.{table}";

    private static Dictionary<string, object?> CloneRow(IReadOnlyDictionary<string, object?> row)
    {
        var copy = new Dictionary<string, object?>(row.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in row)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private sealed class SlotTracker
    {
        public SlotTracker(string slotName, long confirmedFlushLsn, long restartLsn)
        {
            SlotName = slotName;
            ConfirmedFlushLsn = confirmedFlushLsn;
            RestartLsn = restartLsn;
            Active = true;
        }

        public string SlotName { get; }
        public long ConfirmedFlushLsn { get; set; }
        public long RestartLsn { get; set; }
        public bool Active { get; set; }
    }
}
