using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Storage.Snapshots;

public enum BackupKind
{
    Full = 0,
    Incremental = 1
}

public sealed record BackupEntry(
    string BackupId,
    string? ParentBackupId,
    BackupKind Kind,
    DateTimeOffset CreatedAtUtc,
    long SizeBytes,
    ulong ManifestChecksum,
    int PageCount,
    bool IsPinned = false);

public sealed record RetentionPolicy(
    int KeepLast,
    int KeepDaily,
    int KeepWeekly,
    int KeepMonthly,
    TimeSpan? MaxAge = null);

public sealed record RetentionPlan(
    IReadOnlyList<string> RetainedIds,
    IReadOnlyList<string> PrunedIds,
    long ReclaimedBytes);

public sealed class BackupCatalogRetention
{
    private readonly Dictionary<string, BackupEntry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public IReadOnlyCollection<BackupEntry> GetAll() => _entries.Values.OrderBy(e => e.CreatedAtUtc).ToList();

    public BackupEntry Get(string backupId)
    {
        if (!_entries.TryGetValue(backupId, out BackupEntry? entry))
        {
            throw new KeyNotFoundException($"Backup '{backupId}' was not found in the catalog.");
        }

        return entry;
    }

    public bool TryGet(string backupId, out BackupEntry? entry) => _entries.TryGetValue(backupId, out entry);

    public void Register(BackupEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.BackupId))
        {
            throw new ArgumentException("Backup id cannot be empty.", nameof(entry));
        }

        if (_entries.ContainsKey(entry.BackupId))
        {
            throw new InvalidOperationException($"Backup '{entry.BackupId}' is already registered.");
        }

        if (entry.SizeBytes < 0 || entry.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Backup size and page count must be non-negative.");
        }

        if (entry.Kind == BackupKind.Full && entry.ParentBackupId is not null)
        {
            throw new InvalidOperationException($"Full backup '{entry.BackupId}' cannot specify a parent.");
        }

        if (entry.Kind == BackupKind.Incremental)
        {
            if (string.IsNullOrWhiteSpace(entry.ParentBackupId))
            {
                throw new InvalidOperationException($"Incremental backup '{entry.BackupId}' must specify a parent.");
            }

            if (string.Equals(entry.ParentBackupId, entry.BackupId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Backup '{entry.BackupId}' cannot reference itself as parent.");
            }

            if (!_entries.ContainsKey(entry.ParentBackupId))
            {
                throw new InvalidOperationException($"Parent backup '{entry.ParentBackupId}' does not exist.");
            }
        }

        _entries[entry.BackupId] = entry;
    }

    public void Pin(string backupId, bool pinned = true)
    {
        BackupEntry existing = Get(backupId);
        _entries[backupId] = existing with { IsPinned = pinned };
    }

    public IReadOnlyList<BackupEntry> GetRestoreChain(string backupId)
    {
        List<BackupEntry> chain = new();
        HashSet<string> visited = new(StringComparer.Ordinal);
        string? cursor = backupId;

        while (cursor is not null)
        {
            if (!visited.Add(cursor))
            {
                throw new InvalidOperationException($"Cycle detected in backup lineage at '{cursor}'.");
            }

            BackupEntry current = Get(cursor);
            chain.Add(current);

            if (current.Kind == BackupKind.Full)
            {
                break;
            }

            cursor = current.ParentBackupId;
        }

        if (chain.Count == 0 || chain[^1].Kind != BackupKind.Full)
        {
            throw new InvalidOperationException($"Backup '{backupId}' does not resolve to a full backup root.");
        }

        chain.Reverse();
        return chain;
    }

    public IReadOnlyList<string> GetDependents(string backupId)
    {
        _ = Get(backupId);
        HashSet<string> dependents = new(StringComparer.Ordinal);
        Queue<string> queue = new();
        queue.Enqueue(backupId);

        while (queue.Count > 0)
        {
            string parentId = queue.Dequeue();
            foreach (BackupEntry candidate in _entries.Values)
            {
                if (string.Equals(candidate.ParentBackupId, parentId, StringComparison.Ordinal) &&
                    dependents.Add(candidate.BackupId))
                {
                    queue.Enqueue(candidate.BackupId);
                }
            }
        }

        return dependents.OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    public RetentionPlan EvaluateRetention(RetentionPolicy policy, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.KeepLast < 0 || policy.KeepDaily < 0 || policy.KeepWeekly < 0 || policy.KeepMonthly < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Retention counts must be non-negative.");
        }

        List<BackupEntry> newestFirst = _entries.Values
            .OrderByDescending(e => e.CreatedAtUtc)
            .ThenByDescending(e => e.BackupId, StringComparer.Ordinal)
            .ToList();

        HashSet<string> retained = new(StringComparer.Ordinal);

        foreach (BackupEntry entry in newestFirst.Where(e => e.IsPinned))
        {
            retained.Add(entry.BackupId);
        }

        foreach (BackupEntry entry in newestFirst.Take(policy.KeepLast))
        {
            retained.Add(entry.BackupId);
        }

        RetainByBucket(newestFirst, policy.KeepDaily, e => e.CreatedAtUtc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), retained);
        RetainByBucket(newestFirst, policy.KeepWeekly, GetIsoWeekKey, retained);
        RetainByBucket(newestFirst, policy.KeepMonthly, e => e.CreatedAtUtc.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture), retained);

        if (policy.MaxAge.HasValue)
        {
            DateTimeOffset cutoff = nowUtc - policy.MaxAge.Value;
            foreach (BackupEntry entry in newestFirst)
            {
                if (!entry.IsPinned && entry.CreatedAtUtc < cutoff)
                {
                    retained.Remove(entry.BackupId);
                }
            }
        }

        // Guarantee restore-chain closure: any retained incremental pulls in all its ancestors.
        List<string> seed = retained.ToList();
        foreach (string id in seed)
        {
            foreach (BackupEntry ancestor in GetRestoreChain(id))
            {
                retained.Add(ancestor.BackupId);
            }
        }

        List<string> retainedList = newestFirst.Where(e => retained.Contains(e.BackupId)).Select(e => e.BackupId).ToList();
        List<string> prunedList = newestFirst.Where(e => !retained.Contains(e.BackupId)).Select(e => e.BackupId).ToList();
        long reclaimedBytes = prunedList.Sum(id => _entries[id].SizeBytes);

        return new RetentionPlan(retainedList, prunedList, reclaimedBytes);
    }

    public RetentionPlan ApplyPruning(RetentionPolicy policy, DateTimeOffset nowUtc)
    {
        RetentionPlan plan = EvaluateRetention(policy, nowUtc);
        foreach (string prunedId in plan.PrunedIds)
        {
            _entries.Remove(prunedId);
        }

        return plan;
    }

    private static void RetainByBucket(
        IReadOnlyList<BackupEntry> newestFirst,
        int limit,
        Func<BackupEntry, string> bucketSelector,
        HashSet<string> retained)
    {
        if (limit <= 0)
        {
            return;
        }

        HashSet<string> seenBuckets = new(StringComparer.Ordinal);
        foreach (BackupEntry entry in newestFirst)
        {
            if (seenBuckets.Count >= limit)
            {
                break;
            }

            string bucket = bucketSelector(entry);
            if (seenBuckets.Add(bucket))
            {
                retained.Add(entry.BackupId);
            }
        }
    }

    private static string GetIsoWeekKey(BackupEntry entry)
    {
        DateTime dt = entry.CreatedAtUtc.UtcDateTime;
        int week = ISOWeek.GetWeekOfYear(dt);
        int year = ISOWeek.GetYear(dt);
        return $"{year}-W{week:D2}";
    }
}
