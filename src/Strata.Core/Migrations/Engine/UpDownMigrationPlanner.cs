using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Engine;

public enum MigrationDirection
{
    Up,
    Down
}

public sealed record PlannedMigrationStep(
    int Order,
    MigrationDirection Direction,
    string Version,
    string Name,
    string Sql,
    string ChecksumSha256,
    bool Transactional);

public sealed record MigrationPlan(
    MigrationDirection Direction,
    string? FromVersion,
    string? ToVersion,
    IReadOnlyList<PlannedMigrationStep> Steps,
    bool RequiresNonTransactionalStep);

public sealed class UpDownMigrationPlanner
{
    public MigrationPlan PlanUp(
        MigrationScriptManifest manifest,
        VersionLockTableManager lockManager,
        string? targetVersion = null,
        bool allowOutOfOrder = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(lockManager);

        if (targetVersion is not null)
        {
            _ = manifest.GetByVersion(targetVersion);
        }

        string? currentVersion = lockManager.GetCurrentVersion();
        IReadOnlyList<MigrationScriptEntry> ordered = manifest.GetOrdered();
        var steps = new List<PlannedMigrationStep>();
        int order = 1;

        foreach (MigrationScriptEntry entry in ordered)
        {
            if (targetVersion is not null && MigrationScriptManifest.CompareVersions(entry.Version, targetVersion) > 0)
            {
                break;
            }

            if (lockManager.IsApplied(entry.Version))
            {
                continue;
            }

            if (!allowOutOfOrder && currentVersion is not null &&
                MigrationScriptManifest.CompareVersions(entry.Version, currentVersion) < 0)
            {
                throw new InvalidOperationException(
                    $"Pending migration '{entry.Version}' is older than current applied version '{currentVersion}'.");
            }

            steps.Add(new PlannedMigrationStep(
                order++,
                MigrationDirection.Up,
                entry.Version,
                entry.Name,
                entry.UpSql,
                entry.ChecksumSha256,
                entry.Transactional));
        }

        string? toVersion = steps.Count > 0 ? steps[^1].Version : currentVersion;
        bool requiresNonTx = steps.Any(s => !s.Transactional);
        return new MigrationPlan(MigrationDirection.Up, currentVersion, toVersion, steps, requiresNonTx);
    }

    public MigrationPlan PlanDown(
        MigrationScriptManifest manifest,
        VersionLockTableManager lockManager,
        string? targetVersion = null,
        int? maxSteps = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(lockManager);

        if (maxSteps.HasValue && maxSteps.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), "maxSteps must be greater than zero.");
        }

        if (targetVersion is not null &&
            !manifest.TryGetByVersion(targetVersion, out _) &&
            !lockManager.IsApplied(targetVersion))
        {
            throw new KeyNotFoundException($"Target rollback version '{targetVersion}' was not found.");
        }

        IReadOnlyList<AppliedMigrationRecord> history = lockManager.GetAppliedHistory();
        string? currentVersion = history.Count > 0 ? history[^1].Version : null;

        var candidates = new List<AppliedMigrationRecord>();
        for (int i = history.Count - 1; i >= 0; i--)
        {
            AppliedMigrationRecord record = history[i];
            if (targetVersion is not null && MigrationScriptManifest.CompareVersions(record.Version, targetVersion) <= 0)
            {
                break;
            }

            candidates.Add(record);
            if (maxSteps.HasValue && candidates.Count >= maxSteps.Value)
            {
                break;
            }
        }

        var steps = new List<PlannedMigrationStep>();
        int order = 1;
        foreach (AppliedMigrationRecord record in candidates)
        {
            if (!manifest.TryGetByVersion(record.Version, out MigrationScriptEntry? entry) || entry is null)
            {
                throw new InvalidOperationException(
                    $"Cannot plan rollback: applied migration '{record.Version}' is missing from manifest.");
            }

            if (string.IsNullOrWhiteSpace(entry.DownSql))
            {
                throw new InvalidOperationException(
                    $"Cannot plan rollback: migration '{record.Version}' does not define a down script.");
            }

            steps.Add(new PlannedMigrationStep(
                order++,
                MigrationDirection.Down,
                entry.Version,
                entry.Name,
                entry.DownSql,
                entry.ChecksumSha256,
                entry.Transactional));
        }

        string? projectedVersion = ResolvePostRollbackVersion(history, candidates);
        bool requiresNonTx = steps.Any(s => !s.Transactional);
        return new MigrationPlan(MigrationDirection.Down, currentVersion, projectedVersion, steps, requiresNonTx);
    }

    public MigrationPlan PlanToTarget(
        MigrationScriptManifest manifest,
        VersionLockTableManager lockManager,
        string targetVersion,
        bool allowOutOfOrder = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(lockManager);
        _ = manifest.GetByVersion(targetVersion);

        string? currentVersion = lockManager.GetCurrentVersion();
        if (currentVersion is null)
        {
            return PlanUp(manifest, lockManager, targetVersion, allowOutOfOrder);
        }

        int cmp = MigrationScriptManifest.CompareVersions(currentVersion, targetVersion);
        if (cmp < 0)
        {
            return PlanUp(manifest, lockManager, targetVersion, allowOutOfOrder);
        }

        if (cmp > 0)
        {
            return PlanDown(manifest, lockManager, targetVersion);
        }

        return new MigrationPlan(MigrationDirection.Up, currentVersion, currentVersion, [], false);
    }

    private static string? ResolvePostRollbackVersion(
        IReadOnlyList<AppliedMigrationRecord> history,
        List<AppliedMigrationRecord> removed)
    {
        if (history.Count == 0 || removed.Count >= history.Count)
        {
            return null;
        }

        var removedSet = new HashSet<string>(removed.Select(r => r.Version), StringComparer.OrdinalIgnoreCase);
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (!removedSet.Contains(history[i].Version))
            {
                return history[i].Version;
            }
        }

        return null;
    }
}
