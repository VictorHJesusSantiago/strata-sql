using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Sql.Security
{
    public enum AuditAction
    {
        Insert = 0,
        Update = 1,
        Delete = 2
    }

    public sealed record ColumnDiff(string ColumnName, object? OldValue, object? NewValue);

    public sealed record AuditEntry(
        long SequenceId,
        DateTimeOffset TimestampUtc,
        string Actor,
        string TableName,
        AuditAction Action,
        string RowKey,
        IReadOnlyList<ColumnDiff> ChangedColumns,
        IReadOnlyDictionary<string, object?>? BeforeSnapshot,
        IReadOnlyDictionary<string, object?>? AfterSnapshot,
        string? CorrelationId,
        string PreviousHash,
        string EntryHash);

    public sealed class AuditTrailRowInterceptor
    {
        public const string RedactedMarker = "***REDACTED***";
        private const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

        private readonly object _sync = new object();
        private readonly HashSet<string> _maskedColumns;
        private readonly HashSet<string> _excludedTables;
        private readonly List<AuditEntry> _entries = new List<AuditEntry>();
        private long _nextSequence = 1;
        private string _lastHash = GenesisHash;

        public AuditTrailRowInterceptor(
            IEnumerable<string>? maskedColumns = null,
            IEnumerable<string>? excludedTables = null)
        {
            _maskedColumns = maskedColumns is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(maskedColumns.Where(c => !string.IsNullOrWhiteSpace(c)), StringComparer.OrdinalIgnoreCase);

            _excludedTables = excludedTables is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(excludedTables.Where(t => !string.IsNullOrWhiteSpace(t)), StringComparer.OrdinalIgnoreCase);
        }

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _entries.Count;
                }
            }
        }

        public AuditEntry? RecordInsert(
            string tableName,
            string rowKey,
            IReadOnlyDictionary<string, object?> afterRow,
            string actor,
            string? correlationId = null,
            DateTimeOffset? timestampUtc = null)
        {
            ValidateCommon(tableName, rowKey, actor);
            ArgumentNullException.ThrowIfNull(afterRow);

            if (IsExcluded(tableName))
            {
                return null;
            }

            Dictionary<string, object?> maskedAfter = MaskSnapshot(afterRow);
            List<ColumnDiff> diffs = maskedAfter
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new ColumnDiff(kv.Key, null, kv.Value))
                .ToList();

            return AppendEntry(
                tableName,
                rowKey,
                actor,
                AuditAction.Insert,
                diffs,
                beforeSnapshot: null,
                afterSnapshot: maskedAfter,
                correlationId,
                timestampUtc);
        }

        public AuditEntry? RecordUpdate(
            string tableName,
            string rowKey,
            IReadOnlyDictionary<string, object?> beforeRow,
            IReadOnlyDictionary<string, object?> afterRow,
            string actor,
            string? correlationId = null,
            DateTimeOffset? timestampUtc = null)
        {
            ValidateCommon(tableName, rowKey, actor);
            ArgumentNullException.ThrowIfNull(beforeRow);
            ArgumentNullException.ThrowIfNull(afterRow);

            if (IsExcluded(tableName))
            {
                return null;
            }

            Dictionary<string, object?> maskedBefore = MaskSnapshot(beforeRow);
            Dictionary<string, object?> maskedAfter = MaskSnapshot(afterRow);
            List<ColumnDiff> diffs = ComputeDiffs(beforeRow, afterRow);

            if (diffs.Count == 0)
            {
                return null;
            }

            return AppendEntry(
                tableName,
                rowKey,
                actor,
                AuditAction.Update,
                diffs,
                maskedBefore,
                maskedAfter,
                correlationId,
                timestampUtc);
        }

        public AuditEntry? RecordDelete(
            string tableName,
            string rowKey,
            IReadOnlyDictionary<string, object?> beforeRow,
            string actor,
            string? correlationId = null,
            DateTimeOffset? timestampUtc = null)
        {
            ValidateCommon(tableName, rowKey, actor);
            ArgumentNullException.ThrowIfNull(beforeRow);

            if (IsExcluded(tableName))
            {
                return null;
            }

            Dictionary<string, object?> maskedBefore = MaskSnapshot(beforeRow);
            List<ColumnDiff> diffs = maskedBefore
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new ColumnDiff(kv.Key, kv.Value, null))
                .ToList();

            return AppendEntry(
                tableName,
                rowKey,
                actor,
                AuditAction.Delete,
                diffs,
                maskedBefore,
                afterSnapshot: null,
                correlationId,
                timestampUtc);
        }

        public bool VerifyIntegrity(out int failedIndex)
        {
            lock (_sync)
            {
                string expectedPrev = GenesisHash;
                for (int i = 0; i < _entries.Count; i++)
                {
                    AuditEntry entry = _entries[i];
                    if (!string.Equals(entry.PreviousHash, expectedPrev, StringComparison.Ordinal))
                    {
                        failedIndex = i;
                        return false;
                    }

                    string recomputed = ComputeEntryHash(
                        entry.SequenceId,
                        entry.TimestampUtc,
                        entry.Actor,
                        entry.TableName,
                        entry.Action,
                        entry.RowKey,
                        entry.ChangedColumns,
                        entry.CorrelationId,
                        entry.PreviousHash);

                    if (!string.Equals(entry.EntryHash, recomputed, StringComparison.Ordinal))
                    {
                        failedIndex = i;
                        return false;
                    }

                    expectedPrev = entry.EntryHash;
                }

                failedIndex = -1;
                return true;
            }
        }

        public IReadOnlyList<AuditEntry> GetAllEntries()
        {
            lock (_sync)
            {
                return _entries.ToList();
            }
        }

        public IReadOnlyList<AuditEntry> GetEntriesForTable(string tableName)
        {
            lock (_sync)
            {
                return _entries
                    .Where(e => string.Equals(e.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        public IReadOnlyList<AuditEntry> GetEntriesForRow(string tableName, string rowKey)
        {
            lock (_sync)
            {
                return _entries
                    .Where(e =>
                        string.Equals(e.TableName, tableName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(e.RowKey, rowKey, StringComparison.Ordinal))
                    .ToList();
            }
        }

        public IReadOnlyList<AuditEntry> GetEntriesByActor(string actor)
        {
            lock (_sync)
            {
                return _entries
                    .Where(e => string.Equals(e.Actor, actor, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _entries.Clear();
                _nextSequence = 1;
                _lastHash = GenesisHash;
            }
        }

        private bool IsExcluded(string tableName)
        {
            return _excludedTables.Contains(tableName);
        }

        private AuditEntry AppendEntry(
            string tableName,
            string rowKey,
            string actor,
            AuditAction action,
            IReadOnlyList<ColumnDiff> diffs,
            IReadOnlyDictionary<string, object?>? beforeSnapshot,
            IReadOnlyDictionary<string, object?>? afterSnapshot,
            string? correlationId,
            DateTimeOffset? timestampUtc)
        {
            DateTimeOffset ts = timestampUtc?.ToUniversalTime() ?? DateTimeOffset.UtcNow;

            lock (_sync)
            {
                long seq = _nextSequence++;
                string prevHash = _lastHash;
                string hash = ComputeEntryHash(seq, ts, actor, tableName, action, rowKey, diffs, correlationId, prevHash);

                AuditEntry entry = new AuditEntry(
                    seq,
                    ts,
                    actor,
                    tableName,
                    action,
                    rowKey,
                    diffs,
                    beforeSnapshot,
                    afterSnapshot,
                    correlationId,
                    prevHash,
                    hash);

                _entries.Add(entry);
                _lastHash = hash;
                return entry;
            }
        }

        private Dictionary<string, object?> MaskSnapshot(IReadOnlyDictionary<string, object?> row)
        {
            Dictionary<string, object?> copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object?> kv in row)
            {
                copy[kv.Key] = _maskedColumns.Contains(kv.Key) && kv.Value is not null
                    ? RedactedMarker
                    : kv.Value;
            }

            return copy;
        }

        private List<ColumnDiff> ComputeDiffs(
            IReadOnlyDictionary<string, object?> beforeRow,
            IReadOnlyDictionary<string, object?> afterRow)
        {
            HashSet<string> allColumns = new HashSet<string>(beforeRow.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (string key in afterRow.Keys)
            {
                allColumns.Add(key);
            }

            List<ColumnDiff> diffs = new List<ColumnDiff>();
            foreach (string col in allColumns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
            {
                beforeRow.TryGetValue(col, out object? oldVal);
                afterRow.TryGetValue(col, out object? newVal);

                if (Equals(oldVal, newVal))
                {
                    continue;
                }

                if (_maskedColumns.Contains(col))
                {
                    diffs.Add(new ColumnDiff(
                        col,
                        oldVal is null ? null : RedactedMarker,
                        newVal is null ? null : RedactedMarker));
                }
                else
                {
                    diffs.Add(new ColumnDiff(col, oldVal, newVal));
                }
            }

            return diffs;
        }

        private static string ComputeEntryHash(
            long sequenceId,
            DateTimeOffset timestampUtc,
            string actor,
            string tableName,
            AuditAction action,
            string rowKey,
            IReadOnlyList<ColumnDiff> diffs,
            string? correlationId,
            string previousHash)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(sequenceId.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(timestampUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(actor).Append('|');
            sb.Append(tableName).Append('|');
            sb.Append(action.ToString()).Append('|');
            sb.Append(rowKey).Append('|');
            sb.Append(correlationId ?? string.Empty).Append('|');
            sb.Append(previousHash);

            foreach (ColumnDiff diff in diffs)
            {
                sb.Append('|').Append(diff.ColumnName).Append('=');
                sb.Append(FormatValue(diff.OldValue)).Append("->").Append(FormatValue(diff.NewValue));
            }

            byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] digest = SHA256.HashData(bytes);
            return Convert.ToHexString(digest);
        }

        private static string FormatValue(object? value)
        {
            if (value is null)
            {
                return "<NULL>";
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private static void ValidateCommon(string tableName, string rowKey, string actor)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
            }

            if (string.IsNullOrWhiteSpace(rowKey))
            {
                throw new ArgumentException("Row key cannot be null or whitespace.", nameof(rowKey));
            }

            if (string.IsNullOrWhiteSpace(actor))
            {
                throw new ArgumentException("Actor cannot be null or whitespace.", nameof(actor));
            }
        }
    }
}
