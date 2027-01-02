using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.Storage.Snapshots;

public sealed record PageMismatch(
    int PageId,
    string Reason,
    ulong ExpectedChecksum,
    ulong ActualChecksum);

public sealed record VerificationReport(
    string TargetBackupId,
    DateTimeOffset TargetTimestampUtc,
    int ChainLength,
    int RestoredPageCount,
    IReadOnlyList<string> ReplayedBackupIds,
    IReadOnlyList<PageMismatch> Mismatches,
    TimeSpan Elapsed)
{
    public bool Passed => Mismatches.Count == 0;
}

public sealed class PointInTimeVerifyHarness
{
    private readonly BackupCatalogRetention _catalog;
    private readonly IncrementalPagePatcher _patcher;
    private readonly Dictionary<string, Dictionary<int, byte[]>> _fullSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _fullPageSizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeltaManifest> _manifests = new(StringComparer.Ordinal);

    public PointInTimeVerifyHarness(
        BackupCatalogRetention catalog,
        IncrementalPagePatcher? patcher = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        _patcher = patcher ?? new IncrementalPagePatcher();
    }

    public void RegisterFullSnapshot(
        string backupId,
        IReadOnlyDictionary<int, byte[]> pages,
        DateTimeOffset createdAtUtc,
        int pageSize,
        ulong manifestChecksum = 0UL,
        bool registerInCatalog = true)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup id cannot be empty.", nameof(backupId));
        }

        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        Dictionary<int, byte[]> copy = new(pages.Count);
        foreach (KeyValuePair<int, byte[]> pair in pages)
        {
            if (pair.Value is null || pair.Value.Length != pageSize)
            {
                throw new ArgumentException($"Full snapshot page {pair.Key} must be {pageSize} bytes.", nameof(pages));
            }

            copy[pair.Key] = (byte[])pair.Value.Clone();
        }

        if (registerInCatalog)
        {
            long totalBytes = (long)copy.Count * pageSize;
            _catalog.Register(new BackupEntry(backupId, null, BackupKind.Full, createdAtUtc, totalBytes, manifestChecksum, copy.Count));
        }

        _fullSnapshots[backupId] = copy;
        _fullPageSizes[backupId] = pageSize;
    }

    public void RegisterIncrementalManifest(
        string backupId,
        string parentBackupId,
        DeltaManifest manifest,
        DateTimeOffset createdAtUtc,
        bool registerInCatalog = true)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup id cannot be empty.", nameof(backupId));
        }

        if (registerInCatalog)
        {
            _catalog.Register(new BackupEntry(
                backupId,
                parentBackupId,
                BackupKind.Incremental,
                createdAtUtc,
                manifest.TotalChangedBytes,
                manifest.ManifestChecksum,
                manifest.TotalPagesScanned));
        }

        _manifests[backupId] = manifest;
    }

    public BackupEntry FindBackupAtOrBefore(DateTimeOffset targetTimestampUtc)
    {
        BackupEntry? candidate = _catalog.GetAll()
            .Where(e => e.CreatedAtUtc <= targetTimestampUtc)
            .OrderByDescending(e => e.CreatedAtUtc)
            .ThenByDescending(e => e.BackupId, StringComparer.Ordinal)
            .FirstOrDefault();

        if (candidate is null)
        {
            throw new InvalidOperationException($"No backup exists at or before {targetTimestampUtc:O}.");
        }

        return candidate;
    }

    public bool VerifyChainIntegrity(string backupId, out IReadOnlyList<string> errors)
    {
        List<string> issues = new();
        IReadOnlyList<BackupEntry> chain;
        try
        {
            chain = _catalog.GetRestoreChain(backupId);
        }
        catch (Exception ex)
        {
            issues.Add(ex.Message);
            errors = issues;
            return false;
        }

        BackupEntry root = chain[0];
        if (!_fullSnapshots.ContainsKey(root.BackupId))
        {
            issues.Add($"Missing full snapshot payload for root backup '{root.BackupId}'.");
        }

        for (int i = 1; i < chain.Count; i++)
        {
            BackupEntry inc = chain[i];
            if (!_manifests.TryGetValue(inc.BackupId, out DeltaManifest? manifest))
            {
                issues.Add($"Missing delta manifest for incremental backup '{inc.BackupId}'.");
                continue;
            }

            if (!DeltaBackupDiffer.VerifyManifestIntegrity(manifest))
            {
                issues.Add($"Manifest integrity check failed for incremental backup '{inc.BackupId}'.");
            }

            if (inc.ManifestChecksum != 0UL && manifest.ManifestChecksum != inc.ManifestChecksum)
            {
                issues.Add($"Catalog checksum mismatch for backup '{inc.BackupId}'.");
            }
        }

        errors = issues;
        return issues.Count == 0;
    }

    public Dictionary<int, byte[]> ReplayToPointInTime(DateTimeOffset targetTimestampUtc, out IReadOnlyList<string> replayedIds)
    {
        BackupEntry target = FindBackupAtOrBefore(targetTimestampUtc);
        IReadOnlyList<BackupEntry> chain = _catalog.GetRestoreChain(target.BackupId);

        BackupEntry root = chain[0];
        if (!_fullSnapshots.TryGetValue(root.BackupId, out Dictionary<int, byte[]>? baseSnapshot))
        {
            throw new InvalidOperationException($"Full snapshot '{root.BackupId}' payload is not loaded.");
        }

        Dictionary<int, byte[]> working = new(baseSnapshot.Count);
        foreach (KeyValuePair<int, byte[]> pair in baseSnapshot)
        {
            working[pair.Key] = (byte[])pair.Value.Clone();
        }

        List<string> applied = new(chain.Count) { root.BackupId };

        for (int i = 1; i < chain.Count; i++)
        {
            BackupEntry inc = chain[i];
            if (!_manifests.TryGetValue(inc.BackupId, out DeltaManifest? manifest))
            {
                throw new InvalidOperationException($"Delta manifest '{inc.BackupId}' payload is not loaded.");
            }

            _patcher.ApplyManifest(working, manifest, strictChecksums: true);
            applied.Add(inc.BackupId);
        }

        replayedIds = applied;
        return working;
    }

    public VerificationReport VerifyAtTimestamp(
        DateTimeOffset targetTimestampUtc,
        IReadOnlyDictionary<int, byte[]> expectedState)
    {
        ArgumentNullException.ThrowIfNull(expectedState);
        Stopwatch sw = Stopwatch.StartNew();

        BackupEntry target = FindBackupAtOrBefore(targetTimestampUtc);
        Dictionary<int, byte[]> restored = ReplayToPointInTime(targetTimestampUtc, out IReadOnlyList<string> replayedIds);
        IReadOnlyList<PageMismatch> mismatches = CompareStates(expectedState, restored);

        sw.Stop();
        return new VerificationReport(
            target.BackupId,
            targetTimestampUtc,
            replayedIds.Count,
            restored.Count,
            replayedIds,
            mismatches,
            sw.Elapsed);
    }

    public static IReadOnlyList<PageMismatch> CompareStates(
        IReadOnlyDictionary<int, byte[]> expected,
        IReadOnlyDictionary<int, byte[]> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        List<PageMismatch> mismatches = new();
        SortedSet<int> allIds = new(expected.Keys);
        allIds.UnionWith(actual.Keys);

        foreach (int pageId in allIds)
        {
            bool hasExpected = expected.TryGetValue(pageId, out byte[]? expBytes);
            bool hasActual = actual.TryGetValue(pageId, out byte[]? actBytes);

            if (hasExpected && !hasActual)
            {
                mismatches.Add(new PageMismatch(pageId, "MissingPage", DeltaBackupDiffer.ComputeChecksum(expBytes), 0UL));
            }
            else if (!hasExpected && hasActual)
            {
                mismatches.Add(new PageMismatch(pageId, "UnexpectedPage", 0UL, DeltaBackupDiffer.ComputeChecksum(actBytes)));
            }
            else if (hasExpected && hasActual)
            {
                ulong expHash = DeltaBackupDiffer.ComputeChecksum(expBytes);
                ulong actHash = DeltaBackupDiffer.ComputeChecksum(actBytes);
                if (expBytes!.Length != actBytes!.Length)
                {
                    mismatches.Add(new PageMismatch(pageId, "LengthMismatch", expHash, actHash));
                }
                else if (expHash != actHash || !expBytes.AsSpan().SequenceEqual(actBytes))
                {
                    mismatches.Add(new PageMismatch(pageId, "ChecksumMismatch", expHash, actHash));
                }
            }
        }

        return mismatches;
    }

    public static IReadOnlyList<PageMismatch> VerifyOverlayRoundTrip(
        CopyOnWritePageOverlay overlay,
        IReadOnlyDictionary<int, byte[]> expectedState,
        IEnumerable<int>? knownBasePageIds = null)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(expectedState);
        Dictionary<int, byte[]> materialized = overlay.Materialize(knownBasePageIds);
        return CompareStates(expectedState, materialized);
    }
}
