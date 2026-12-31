using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Maintenance.Rebuild;

public enum SwapPhase
{
    Idle,
    ShadowCreated,
    Backfilled,
    DeltaSynced,
    Validated,
    Swapped,
    RolledBack,
    CleanedUp
}

public sealed record TableSchemaSignature(IReadOnlyList<string> Columns, string Fingerprint);

public sealed record ShadowRow(long RowId, string Payload, long Version);

public sealed record SwapValidationReport(
    bool IsValid,
    long LiveRowCount,
    long ShadowRowCount,
    long PendingDeltas,
    string LiveChecksum,
    string ShadowChecksum,
    IReadOnlyList<string> Errors);

public sealed record SwapAuditRecord(
    string TableName,
    string ShadowName,
    SwapPhase FinalPhase,
    int Generation,
    long SwappedRowCount,
    string Checksum);

public sealed class ShadowTableSwapper
{
    private sealed record StagedDelta(ShadowRow Row, bool IsDelete);

    private Dictionary<long, ShadowRow> _liveRows = new();
    private Dictionary<long, ShadowRow> _shadowRows = new();
    private readonly Queue<StagedDelta> _stagedDeltas = new();
    private readonly List<SwapAuditRecord> _auditHistory = [];
    private TableSchemaSignature? _liveSchema;
    private TableSchemaSignature? _shadowSchema;
    private string? _lastValidatedChecksum;
    private SwapPhase _phase = SwapPhase.Idle;
    private int _generation;

    public string? LiveTableName { get; private set; }

    public string? ShadowTableName { get; private set; }

    public SwapPhase Phase => _phase;

    public int Generation => _generation;

    public int PendingDeltaCount => _stagedDeltas.Count;

    public void PrepareShadow(
        string liveTableName,
        string shadowTableName,
        TableSchemaSignature liveSchema,
        TableSchemaSignature shadowSchema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveTableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(shadowTableName);
        ArgumentNullException.ThrowIfNull(liveSchema);
        ArgumentNullException.ThrowIfNull(shadowSchema);

        if (_phase is not (SwapPhase.Idle or SwapPhase.CleanedUp))
        {
            throw new InvalidOperationException($"Cannot prepare shadow table while in phase '{_phase}'.");
        }

        if (string.Equals(liveTableName, shadowTableName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Shadow table name must differ from live table name.", nameof(shadowTableName));
        }

        ValidateSchemaCompatibility(liveSchema, shadowSchema);

        LiveTableName = liveTableName;
        ShadowTableName = shadowTableName;
        _liveSchema = liveSchema;
        _shadowSchema = shadowSchema;
        _stagedDeltas.Clear();
        _shadowRows = new Dictionary<long, ShadowRow>();
        _lastValidatedChecksum = null;
        _phase = SwapPhase.ShadowCreated;
    }

    public int BackfillBatch(IEnumerable<ShadowRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        EnsurePhase(SwapPhase.ShadowCreated, SwapPhase.Backfilled);

        int applied = 0;
        foreach (ShadowRow row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            ApplyVersionedRow(_liveRows, row);
            if (ApplyVersionedRow(_shadowRows, row))
            {
                applied++;
            }
        }

        _phase = SwapPhase.Backfilled;
        return applied;
    }

    public void StageLiveChange(ShadowRow row, bool isDelete = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        EnsurePhase(SwapPhase.ShadowCreated, SwapPhase.Backfilled, SwapPhase.DeltaSynced, SwapPhase.Validated);

        if (isDelete)
        {
            _liveRows.Remove(row.RowId);
        }
        else
        {
            ApplyVersionedRow(_liveRows, row);
        }

        _stagedDeltas.Enqueue(new StagedDelta(row, isDelete));
        _lastValidatedChecksum = null;

        if (_phase == SwapPhase.Validated)
        {
            _phase = SwapPhase.Backfilled;
        }
    }

    public int SyncDeltas(int maxCount = int.MaxValue)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be positive.");
        }

        EnsurePhase(SwapPhase.Backfilled, SwapPhase.DeltaSynced);

        int synced = 0;
        while (synced < maxCount && _stagedDeltas.Count > 0)
        {
            StagedDelta delta = _stagedDeltas.Dequeue();
            if (delta.IsDelete)
            {
                if (_shadowRows.TryGetValue(delta.Row.RowId, out ShadowRow? existing) &&
                    existing.Version <= delta.Row.Version)
                {
                    _shadowRows.Remove(delta.Row.RowId);
                }
            }
            else
            {
                ApplyVersionedRow(_shadowRows, delta.Row);
            }

            synced++;
        }

        _phase = SwapPhase.DeltaSynced;
        return synced;
    }

    public SwapValidationReport ValidateSwap()
    {
        EnsurePhase(SwapPhase.Backfilled, SwapPhase.DeltaSynced, SwapPhase.Validated);

        List<string> errors = [];
        if (_liveSchema is not null && _shadowSchema is not null &&
            !string.Equals(_liveSchema.Fingerprint, _shadowSchema.Fingerprint, StringComparison.Ordinal))
        {
            errors.Add("Schema fingerprint mismatch between live and shadow tables.");
        }

        if (_stagedDeltas.Count > 0)
        {
            errors.Add($"There are {_stagedDeltas.Count} unsynced live delta(s) pending.");
        }

        string liveChecksum = ComputeTableChecksum(_liveRows);
        string shadowChecksum = ComputeTableChecksum(_shadowRows);

        if (_liveRows.Count != _shadowRows.Count)
        {
            errors.Add($"Row count mismatch: live has {_liveRows.Count}, shadow has {_shadowRows.Count}.");
        }

        if (!string.Equals(liveChecksum, shadowChecksum, StringComparison.Ordinal))
        {
            errors.Add($"Checksum mismatch: live={liveChecksum}, shadow={shadowChecksum}.");
        }

        bool isValid = errors.Count == 0;
        if (isValid)
        {
            _lastValidatedChecksum = shadowChecksum;
            _phase = SwapPhase.Validated;
        }

        return new SwapValidationReport(
            isValid,
            _liveRows.Count,
            _shadowRows.Count,
            _stagedDeltas.Count,
            liveChecksum,
            shadowChecksum,
            errors);
    }

    public SwapAuditRecord ExecuteAtomicSwap()
    {
        EnsurePhase(SwapPhase.Validated);

        if (_stagedDeltas.Count > 0)
        {
            throw new InvalidOperationException("Cannot swap while unsynced deltas remain.");
        }

        (_liveRows, _shadowRows) = (_shadowRows, _liveRows);
        (_liveSchema, _shadowSchema) = (_shadowSchema, _liveSchema);
        _generation++;
        _phase = SwapPhase.Swapped;

        SwapAuditRecord record = new(
            LiveTableName!,
            ShadowTableName!,
            SwapPhase.Swapped,
            _generation,
            _liveRows.Count,
            _lastValidatedChecksum ?? ComputeTableChecksum(_liveRows));

        _auditHistory.Add(record);
        return record;
    }

    public SwapAuditRecord Rollback(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (_phase is SwapPhase.Idle or SwapPhase.CleanedUp)
        {
            throw new InvalidOperationException($"Nothing to roll back in phase '{_phase}'.");
        }

        if (_phase == SwapPhase.Swapped)
        {
            (_liveRows, _shadowRows) = (_shadowRows, _liveRows);
            (_liveSchema, _shadowSchema) = (_shadowSchema, _liveSchema);
        }

        _stagedDeltas.Clear();
        _lastValidatedChecksum = null;
        _phase = SwapPhase.RolledBack;

        SwapAuditRecord record = new(
            LiveTableName ?? string.Empty,
            ShadowTableName ?? string.Empty,
            SwapPhase.RolledBack,
            _generation,
            _liveRows.Count,
            ComputeTableChecksum(_liveRows));

        _auditHistory.Add(record);
        return record;
    }

    public void DropOldShadow()
    {
        EnsurePhase(SwapPhase.Swapped, SwapPhase.RolledBack);
        _shadowRows.Clear();
        _stagedDeltas.Clear();
        _lastValidatedChecksum = null;
        ShadowTableName = null;
        _phase = SwapPhase.CleanedUp;
    }

    public IReadOnlyList<ShadowRow> GetLiveRows() =>
        _liveRows.Values.OrderBy(r => r.RowId).ToList();

    public IReadOnlyList<ShadowRow> GetShadowRows() =>
        _shadowRows.Values.OrderBy(r => r.RowId).ToList();

    public IReadOnlyList<SwapAuditRecord> GetAuditHistory() => _auditHistory.AsReadOnly();

    private static bool ApplyVersionedRow(Dictionary<long, ShadowRow> target, ShadowRow row)
    {
        if (target.TryGetValue(row.RowId, out ShadowRow? existing) && existing.Version > row.Version)
        {
            return false;
        }

        target[row.RowId] = row;
        return true;
    }

    private static void ValidateSchemaCompatibility(TableSchemaSignature live, TableSchemaSignature shadow)
    {
        if (!string.Equals(live.Fingerprint, shadow.Fingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Shadow table schema fingerprint does not match live table.");
        }

        if (!live.Columns.SequenceEqual(shadow.Columns, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Shadow table columns do not match live table columns.");
        }
    }

    private static string ComputeTableChecksum(IReadOnlyDictionary<long, ShadowRow> rows)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        ulong hash = fnvOffset;
        foreach (ShadowRow row in rows.Values.OrderBy(r => r.RowId))
        {
            string line = $"{row.RowId}|{row.Version}|{row.Payload}\n";
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            foreach (byte b in bytes)
            {
                hash ^= b;
                hash *= fnvPrime;
            }
        }

        return hash.ToString("X16");
    }

    private void EnsurePhase(params SwapPhase[] allowed)
    {
        if (!allowed.Contains(_phase))
        {
            string expected = string.Join(", ", allowed);
            throw new InvalidOperationException($"Invalid phase '{_phase}'. Expected one of: {expected}.");
        }
    }
}
