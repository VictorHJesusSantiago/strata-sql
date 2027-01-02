using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage.Snapshots;
using Xunit;

namespace Strata.Core.Tests.Storage.Snapshots;

public sealed class SnapshotRestoreTests
{
    private static byte[] MakePage(int pageSize, byte fill, int markerOffset = -1, byte markerValue = 0)
    {
        byte[] page = new byte[pageSize];
        Array.Fill(page, fill);
        if (markerOffset >= 0 && markerOffset < pageSize)
        {
            page[markerOffset] = markerValue;
        }

        return page;
    }

    [Fact]
    public void CopyOnWriteOverlay_SupportsBranchingTombstonesAndMaterialize()
    {
        const int pageSize = 64;
        Dictionary<int, byte[]> baseStore = new()
        {
            [0] = MakePage(pageSize, 0x10),
            [1] = MakePage(pageSize, 0x20),
            [2] = MakePage(pageSize, 0x30)
        };

        CopyOnWritePageOverlay root = new(pageSize, baseStore, maxOverlayPages: 4);
        root.WritePage(1, MakePage(pageSize, 0x21));
        Assert.True(root.DeletePage(2));

        CopyOnWritePageOverlay branch = root.CreateSnapshot();
        Assert.True(root.IsFrozen);
        Assert.Throws<InvalidOperationException>(() => root.WritePage(0, MakePage(pageSize, 0x99)));

        branch.WritePage(3, MakePage(pageSize, 0x40));
        branch.WritePage(2, MakePage(pageSize, 0x35));

        Assert.Equal(0x21, branch.ReadPage(1)![0]);
        Assert.Equal(0x35, branch.ReadPage(2)![0]);
        Assert.Null(root.ReadPage(2));
        Assert.Equal(0x20, baseStore[1][0]);

        Dictionary<int, byte[]> materialized = branch.Materialize([0, 1, 2]);
        Assert.Equal(4, materialized.Count);
        Assert.Equal(0x10, materialized[0][0]);
        Assert.Equal(0x40, materialized[3][0]);
        Assert.Equal(new[] { 1, 2, 3 }, branch.GetChangedPageIds(includeAncestors: true));
    }

    [Fact]
    public void CopyOnWriteOverlay_EnforcesCapacityAndValidation()
    {
        CopyOnWritePageOverlay overlay = new(32, maxOverlayPages: 1);
        overlay.WritePage(0, MakePage(32, 1));
        overlay.WritePage(0, MakePage(32, 2));

        Assert.Throws<InvalidOperationException>(() => overlay.WritePage(1, MakePage(32, 3)));
        Assert.Throws<ArgumentException>(() => overlay.WritePage(0, MakePage(16, 4)));
        Assert.Throws<ArgumentOutOfRangeException>(() => overlay.ReadPage(-1));

        overlay.DiscardOverlay();
        Assert.Equal(0, overlay.OverlayPageCount);
    }

    [Fact]
    public void DeltaBackupDiffer_ComputesDiffRangesAndDetectsTampering()
    {
        const int pageSize = 64;
        Dictionary<int, byte[]> baseline = new()
        {
            [0] = MakePage(pageSize, 0xAA),
            [1] = MakePage(pageSize, 0xBB),
            [2] = MakePage(pageSize, 0xCC)
        };
        Dictionary<int, byte[]> target = new()
        {
            [0] = MakePage(pageSize, 0xAA),
            [1] = MakePage(pageSize, 0xBB, markerOffset: 18, markerValue: 0xFF),
            [3] = MakePage(pageSize, 0xDD)
        };

        DeltaBackupDiffer differ = new();
        DeltaManifest manifest = differ.ComputeDelta(baseline, target, "base", "inc1", pageSize);

        Assert.Equal(4, manifest.TotalPagesScanned);
        Assert.Equal(3, manifest.Entries.Count);
        Assert.Single(DeltaBackupDiffer.FilterByKind(manifest, PageChangeKind.Added));
        Assert.Single(DeltaBackupDiffer.FilterByKind(manifest, PageChangeKind.Modified));
        Assert.Single(DeltaBackupDiffer.FilterByKind(manifest, PageChangeKind.Deleted));
        Assert.True(DeltaBackupDiffer.VerifyManifestIntegrity(manifest));
        Assert.True(DeltaBackupDiffer.ComputeDeltaRatio(manifest) > 0.0);

        DeltaManifest tampered = manifest with { TotalChangedBytes = manifest.TotalChangedBytes + 1 };
        Assert.False(DeltaBackupDiffer.VerifyManifestIntegrity(tampered));
    }

    [Fact]
    public void IncrementalPagePatcher_AppliesPatchesInvertsAndRollsBackOnError()
    {
        const int pageSize = 64;
        byte[] p0Base = MakePage(pageSize, 0x11);
        byte[] p0Target = MakePage(pageSize, 0x11, markerOffset: 5, markerValue: 0xEE);
        byte[] p1Base = MakePage(pageSize, 0x22);

        IncrementalPagePatcher patcher = new();
        PagePatch modifyPatch = patcher.BuildPatch(0, p0Base, p0Target);
        PagePatch invert = patcher.InvertPatch(modifyPatch, p0Base);

        Dictionary<int, byte[]> store = new()
        {
            [0] = (byte[])p0Base.Clone(),
            [1] = (byte[])p1Base.Clone()
        };

        PatchResult applied = patcher.ApplyBatch(store, [modifyPatch], pageSize);
        Assert.Equal(1, applied.PagesModified);
        Assert.Equal(0xEE, store[0][5]);

        patcher.ApplyBatch(store, [invert], pageSize);
        Assert.Equal(0x11, store[0][5]);

        PagePatch badPatch = new(1, ExpectedBaseChecksum: 999UL, ExpectedTargetChecksum: 0UL, Array.Empty<PatchSegment>(), IsDelete: true);
        Assert.Throws<InvalidOperationException>(() => patcher.ApplyBatch(store, [modifyPatch, badPatch], pageSize));
        Assert.Equal(0x11, store[0][5]);
        Assert.True(store.ContainsKey(1));
    }

    [Fact]
    public void BackupCatalogRetention_MaintainsChainClosureAndHandlesErrors()
    {
        BackupCatalogRetention catalog = new();
        DateTimeOffset t0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        catalog.Register(new BackupEntry("full-1", null, BackupKind.Full, t0, 1000, 1UL, 10));
        catalog.Register(new BackupEntry("inc-1", "full-1", BackupKind.Incremental, t0.AddDays(1), 200, 2UL, 10));
        catalog.Register(new BackupEntry("inc-2", "inc-1", BackupKind.Incremental, t0.AddDays(2), 150, 3UL, 10));
        catalog.Register(new BackupEntry("full-2", null, BackupKind.Full, t0.AddDays(10), 1100, 4UL, 11));

        IReadOnlyList<BackupEntry> chain = catalog.GetRestoreChain("inc-2");
        Assert.Equal(new[] { "full-1", "inc-1", "inc-2" }, chain.Select(e => e.BackupId));
        Assert.Equal(new[] { "inc-1", "inc-2" }, catalog.GetDependents("full-1"));

        catalog.Pin("inc-2");
        RetentionPolicy policy = new(KeepLast: 1, KeepDaily: 0, KeepWeekly: 0, KeepMonthly: 0);
        RetentionPlan plan = catalog.EvaluateRetention(policy, t0.AddDays(11));
        Assert.Contains("full-1", plan.RetainedIds);
        Assert.Contains("inc-1", plan.RetainedIds);
        Assert.Contains("inc-2", plan.RetainedIds);
        Assert.Contains("full-2", plan.RetainedIds);
        Assert.Empty(plan.PrunedIds);

        Assert.Throws<InvalidOperationException>(() =>
            catalog.Register(new BackupEntry("bad", "missing", BackupKind.Incremental, t0, 10, 5UL, 1)));
    }

    [Fact]
    public void PointInTimeVerifyHarness_ReplaysAndDetectsStateMismatch()
    {
        const int pageSize = 64;
        DateTimeOffset t0 = new(2026, 2, 1, 10, 0, 0, TimeSpan.Zero);
        Dictionary<int, byte[]> s0 = new()
        {
            [0] = MakePage(pageSize, 0x01),
            [1] = MakePage(pageSize, 0x02)
        };
        Dictionary<int, byte[]> s1 = new()
        {
            [0] = MakePage(pageSize, 0x01),
            [1] = MakePage(pageSize, 0x22),
            [2] = MakePage(pageSize, 0x03)
        };

        DeltaBackupDiffer differ = new();
        DeltaManifest incManifest = differ.ComputeDelta(s0, s1, "full-0", "inc-1", pageSize, timestampUtc: t0.AddHours(1));

        BackupCatalogRetention catalog = new();
        PointInTimeVerifyHarness harness = new(catalog);
        harness.RegisterFullSnapshot("full-0", s0, t0, pageSize);
        harness.RegisterIncrementalManifest("inc-1", "full-0", incManifest, t0.AddHours(1));

        Assert.True(harness.VerifyChainIntegrity("inc-1", out IReadOnlyList<string> errors));
        Assert.Empty(errors);

        VerificationReport okReport = harness.VerifyAtTimestamp(t0.AddMinutes(90), s1);
        Assert.True(okReport.Passed);
        Assert.Equal(2, okReport.ChainLength);
        Assert.Equal(3, okReport.RestoredPageCount);

        Dictionary<int, byte[]> wrongExpected = new(s1) { [2] = MakePage(pageSize, 0x99) };
        VerificationReport badReport = harness.VerifyAtTimestamp(t0.AddHours(2), wrongExpected);
        Assert.False(badReport.Passed);
        Assert.Single(badReport.Mismatches);
        Assert.Equal("ChecksumMismatch", badReport.Mismatches[0].Reason);
    }
}
