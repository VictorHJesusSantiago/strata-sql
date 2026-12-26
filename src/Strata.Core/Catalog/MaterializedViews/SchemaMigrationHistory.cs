using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MaterializedViews;

public enum MigrationStatus
{
    Applied = 1,
    Failed = 2,
    RolledBack = 3
}

public sealed record MigrationScript(
    string MigrationId,
    long SequenceNumber,
    string Description,
    string UpSql,
    string? DownSql = null,
    IReadOnlyList<string>? DependsOn = null);

public sealed record MigrationRecord(
    string MigrationId,
    long SequenceNumber,
    string Description,
    string ScriptChecksum,
    MigrationStatus Status,
    long AppliedEpochMs,
    long DurationMs,
    string ExecutedBy,
    string? ErrorMessage = null);

public sealed record MigrationDriftItem(
    string MigrationId,
    string ExpectedChecksum,
    string ActualChecksum,
    string Reason);

public sealed record MigrationVerificationReport(
    bool IsClean,
    IReadOnlyList<MigrationDriftItem> DriftItems,
    IReadOnlyList<string> MissingScriptIds,
    IReadOnlyList<string> PendingScriptIds);

internal sealed record MigrationHistorySnapshot(
    MigrationRecord[] ActiveRecords,
    MigrationRecord[] AuditLog,
    Dictionary<string, string[]> Dependencies);

/// <summary>
/// Histórico auditável de migrações de esquema DDL com checksum SHA-256,
/// verificação de deriva (drift), ordenação por pré-requisitos e reversão controlada.
/// </summary>
public sealed class SchemaMigrationHistory
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<string, MigrationRecord> _activeRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MigrationRecord> _auditLog = new();

    public int ActiveCount => _activeRecords.Count;
    public int AuditLogCount => _auditLog.Count;
    public long CurrentVersion => _activeRecords.Count == 0 ? 0L : _activeRecords.Values.Max(r => r.SequenceNumber);

    public static string ComputeScriptChecksum(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new StrataStorageException("ST2509", "Conteúdo SQL da migração não pode ser vazio.");
        }
        string normalized = sql.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public MigrationRecord RecordApplied(
        MigrationScript script,
        long appliedEpochMs,
        long durationMs,
        string executedBy = "system",
        bool allowOutOfOrder = false)
    {
        MigrationScript valid = ValidateScript(script);
        if (durationMs < 0)
        {
            throw new StrataStorageException("ST2509", "Duração de execução da migração não pode ser negativa.");
        }
        string checksum = ComputeScriptChecksum(valid.UpSql);
        string actor = string.IsNullOrWhiteSpace(executedBy) ? "system" : executedBy.Trim();

        if (_activeRecords.TryGetValue(valid.MigrationId, out MigrationRecord? existing))
        {
            if (!string.Equals(existing.ScriptChecksum, checksum, StringComparison.Ordinal))
            {
                throw new StrataStorageException("ST2504", $"Checksum divergente para migração já aplicada '{valid.MigrationId}'.");
            }
            throw new StrataStorageException("ST2501", $"Migração '{valid.MigrationId}' já está aplicada.");
        }

        IReadOnlyList<string> deps = valid.DependsOn ?? Array.Empty<string>();
        foreach (string depId in deps)
        {
            if (string.IsNullOrWhiteSpace(depId) || !_activeRecords.ContainsKey(depId.Trim()))
            {
                throw new StrataStorageException("ST2502", $"Pré-requisito '{depId}' não foi aplicado antes de '{valid.MigrationId}'.");
            }
        }

        if (!allowOutOfOrder && _activeRecords.Count > 0 && valid.SequenceNumber <= CurrentVersion)
        {
            throw new StrataStorageException("ST2503", $"Sequência {valid.SequenceNumber} de '{valid.MigrationId}' viola ordem monotônica (atual={CurrentVersion}).");
        }

        MigrationRecord record = new(
            valid.MigrationId,
            valid.SequenceNumber,
            valid.Description,
            checksum,
            MigrationStatus.Applied,
            appliedEpochMs,
            durationMs,
            actor,
            ErrorMessage: null);

        _activeRecords[valid.MigrationId] = record;
        _dependencies[valid.MigrationId] = deps.Select(d => d.Trim()).ToList();
        _auditLog.Add(record);
        return record;
    }

    public MigrationRecord RecordFailure(
        MigrationScript script,
        long attemptEpochMs,
        long durationMs,
        string errorMessage,
        string executedBy = "system")
    {
        MigrationScript valid = ValidateScript(script);
        string checksum = ComputeScriptChecksum(valid.UpSql);
        string actor = string.IsNullOrWhiteSpace(executedBy) ? "system" : executedBy.Trim();
        string err = string.IsNullOrWhiteSpace(errorMessage) ? "Falha desconhecida." : errorMessage.Trim();

        MigrationRecord record = new(
            valid.MigrationId,
            valid.SequenceNumber,
            valid.Description,
            checksum,
            MigrationStatus.Failed,
            attemptEpochMs,
            Math.Max(0L, durationMs),
            actor,
            err);
        _auditLog.Add(record);
        return record;
    }

    public MigrationRecord RecordRollback(string migrationId, long rolledBackEpochMs, string executedBy = "system")
    {
        if (string.IsNullOrWhiteSpace(migrationId))
        {
            throw new StrataStorageException("ST2509", "Identificador da migração não pode ser vazio.");
        }
        string normalizedId = migrationId.Trim();
        if (!_activeRecords.TryGetValue(normalizedId, out MigrationRecord? current))
        {
            throw new StrataStorageException("ST2505", $"Migração '{normalizedId}' não está ativa para reversão.");
        }

        foreach (KeyValuePair<string, List<string>> pair in _dependencies)
        {
            if (_activeRecords.ContainsKey(pair.Key) && pair.Value.Any(d => string.Equals(d, normalizedId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new StrataStorageException("ST2506", $"Não é possível reverter '{normalizedId}': migração ativa '{pair.Key}' depende dela.");
            }
        }

        string actor = string.IsNullOrWhiteSpace(executedBy) ? "system" : executedBy.Trim();
        MigrationRecord rolled = current with
        {
            Status = MigrationStatus.RolledBack,
            AppliedEpochMs = rolledBackEpochMs,
            ExecutedBy = actor,
            ErrorMessage = null
        };
        _activeRecords.Remove(normalizedId);
        _dependencies.Remove(normalizedId);
        _auditLog.Add(rolled);
        return rolled;
    }

    public bool TryGetActive(string migrationId, [NotNullWhen(true)] out MigrationRecord? record)
    {
        if (string.IsNullOrWhiteSpace(migrationId))
        {
            record = null;
            return false;
        }
        return _activeRecords.TryGetValue(migrationId.Trim(), out record);
    }

    public MigrationVerificationReport VerifyIntegrity(IEnumerable<MigrationScript> availableScripts)
    {
        ArgumentNullException.ThrowIfNull(availableScripts);
        Dictionary<string, MigrationScript> byId = IndexScriptsOrThrow(availableScripts);

        List<MigrationDriftItem> drift = new();
        List<string> missing = new();
        foreach (MigrationRecord applied in _activeRecords.Values.OrderBy(r => r.SequenceNumber))
        {
            if (!byId.TryGetValue(applied.MigrationId, out MigrationScript? script))
            {
                missing.Add(applied.MigrationId);
                continue;
            }
            string actual = ComputeScriptChecksum(script.UpSql);
            if (!string.Equals(applied.ScriptChecksum, actual, StringComparison.Ordinal))
            {
                drift.Add(new MigrationDriftItem(applied.MigrationId, applied.ScriptChecksum, actual, "Script SQL alterado após aplicação."));
            }
        }

        List<string> pending = byId.Values
            .Where(s => !_activeRecords.ContainsKey(s.MigrationId))
            .OrderBy(s => s.SequenceNumber)
            .ThenBy(s => s.MigrationId, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.MigrationId)
            .ToList();

        return new MigrationVerificationReport(drift.Count == 0 && missing.Count == 0, drift, missing, pending);
    }

    public IReadOnlyList<MigrationScript> OrderPendingMigrations(IEnumerable<MigrationScript> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        Dictionary<string, MigrationScript> all = IndexScriptsOrThrow(candidates);
        Dictionary<string, MigrationScript> pending = all.Values
            .Where(s => !_activeRecords.ContainsKey(s.MigrationId))
            .ToDictionary(s => s.MigrationId, s => s, StringComparer.OrdinalIgnoreCase);

        if (pending.Count == 0)
        {
            return Array.Empty<MigrationScript>();
        }

        Dictionary<string, int> inDegree = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> adj = new(StringComparer.OrdinalIgnoreCase);
        foreach (MigrationScript s in pending.Values)
        {
            inDegree[s.MigrationId] = 0;
            adj[s.MigrationId] = new List<string>();
        }

        foreach (MigrationScript s in pending.Values)
        {
            foreach (string depRaw in s.DependsOn ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(depRaw))
                {
                    throw new StrataStorageException("ST2502", $"Migração pendente '{s.MigrationId}' contém dependência vazia.");
                }
                string dep = depRaw.Trim();
                if (_activeRecords.ContainsKey(dep))
                {
                    continue;
                }
                if (!pending.ContainsKey(dep))
                {
                    throw new StrataStorageException("ST2502", $"Migração pendente '{s.MigrationId}' depende de '{dep}', ausente e não aplicada.");
                }
                adj[dep].Add(s.MigrationId);
                inDegree[s.MigrationId]++;
            }
        }

        Comparer<MigrationScript> comparer = Comparer<MigrationScript>.Create((a, b) =>
        {
            int cmp = a.SequenceNumber.CompareTo(b.SequenceNumber);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.MigrationId, b.MigrationId);
        });

        SortedSet<MigrationScript> ready = new(comparer);
        foreach (KeyValuePair<string, int> kv in inDegree)
        {
            if (kv.Value == 0)
            {
                ready.Add(pending[kv.Key]);
            }
        }

        List<MigrationScript> ordered = new(pending.Count);
        while (ready.Count > 0)
        {
            MigrationScript next = ready.Min!;
            ready.Remove(next);
            ordered.Add(next);
            foreach (string childId in adj[next.MigrationId])
            {
                inDegree[childId]--;
                if (inDegree[childId] == 0)
                {
                    ready.Add(pending[childId]);
                }
            }
        }

        if (ordered.Count != pending.Count)
        {
            throw new StrataStorageException("ST2507", "Ciclo detectado entre dependências de migrações pendentes.");
        }
        return ordered;
    }

    public IReadOnlyList<MigrationRecord> GetAppliedMigrationsOrdered()
    {
        return _activeRecords.Values
            .OrderBy(r => r.SequenceNumber)
            .ThenBy(r => r.MigrationId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<MigrationRecord> GetAuditLog() => _auditLog.AsReadOnly();

    public string ExportJson()
    {
        MigrationHistorySnapshot snapshot = new(
            GetAppliedMigrationsOrdered().ToArray(),
            _auditLog.ToArray(),
            _dependencies.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase));
        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    public static SchemaMigrationHistory ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new StrataStorageException("ST2510", "JSON do histórico de migrações não pode ser vazio.");
        }
        MigrationHistorySnapshot? snapshot = JsonSerializer.Deserialize<MigrationHistorySnapshot>(json, JsonOptions);
        if (snapshot is null || snapshot.ActiveRecords is null || snapshot.AuditLog is null || snapshot.Dependencies is null)
        {
            throw new StrataStorageException("ST2510", "Dados JSON do histórico de migrações corrompidos.");
        }

        SchemaMigrationHistory history = new();
        foreach (MigrationRecord active in snapshot.ActiveRecords)
        {
            history._activeRecords[active.MigrationId] = active;
        }
        foreach (KeyValuePair<string, string[]> dep in snapshot.Dependencies)
        {
            history._dependencies[dep.Key] = dep.Value.ToList();
        }
        history._auditLog.AddRange(snapshot.AuditLog);
        return history;
    }

    private static Dictionary<string, MigrationScript> IndexScriptsOrThrow(IEnumerable<MigrationScript> scripts)
    {
        Dictionary<string, MigrationScript> map = new(StringComparer.OrdinalIgnoreCase);
        HashSet<long> sequences = new();
        foreach (MigrationScript script in scripts)
        {
            MigrationScript valid = ValidateScript(script);
            if (!map.TryAdd(valid.MigrationId, valid))
            {
                throw new StrataStorageException("ST2508", $"Identificador de migração duplicado: '{valid.MigrationId}'.");
            }
            if (!sequences.Add(valid.SequenceNumber))
            {
                throw new StrataStorageException("ST2508", $"Número de sequência duplicado: {valid.SequenceNumber}.");
            }
        }
        return map;
    }

    private static MigrationScript ValidateScript(MigrationScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (string.IsNullOrWhiteSpace(script.MigrationId))
        {
            throw new StrataStorageException("ST2509", "MigrationId não pode ser vazio.");
        }
        if (script.SequenceNumber <= 0)
        {
            throw new StrataStorageException("ST2509", $"SequenceNumber deve ser positivo em '{script.MigrationId}'.");
        }
        if (string.IsNullOrWhiteSpace(script.UpSql))
        {
            throw new StrataStorageException("ST2509", $"UpSql não pode ser vazio em '{script.MigrationId}'.");
        }
        return script with
        {
            MigrationId = script.MigrationId.Trim(),
            Description = (script.Description ?? string.Empty).Trim()
        };
    }
}
