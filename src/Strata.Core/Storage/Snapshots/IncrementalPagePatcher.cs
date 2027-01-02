using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Storage.Snapshots;

public sealed record PatchSegment(int Offset, byte[] Data);

public sealed record PagePatch(
    int PageId,
    ulong ExpectedBaseChecksum,
    ulong ExpectedTargetChecksum,
    IReadOnlyList<PatchSegment> Segments,
    bool IsAdd = false,
    bool IsDelete = false,
    byte[]? FullAddPayload = null);

public sealed record PatchResult(
    int PagesAdded,
    int PagesModified,
    int PagesDeleted,
    int BytesWritten,
    IReadOnlyList<int> TouchedPageIds);

public sealed class IncrementalPagePatcher
{
    public PagePatch BuildPatch(
        int pageId,
        ReadOnlySpan<byte> baseline,
        ReadOnlySpan<byte> target,
        int minGapToCoalesce = 8)
    {
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page id must be non-negative.");
        }

        if (baseline.Length != target.Length)
        {
            throw new ArgumentException("Baseline and target pages must have the same length.");
        }

        if (minGapToCoalesce < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minGapToCoalesce), "Gap threshold cannot be negative.");
        }

        ulong baseChecksum = DeltaBackupDiffer.ComputeChecksum(baseline);
        ulong targetChecksum = DeltaBackupDiffer.ComputeChecksum(target);

        List<PatchSegment> segments = new();
        int i = 0;
        while (i < baseline.Length)
        {
            if (baseline[i] == target[i])
            {
                i++;
                continue;
            }

            int start = i;
            int lastDiff = i;
            i++;

            while (i < baseline.Length)
            {
                if (baseline[i] != target[i])
                {
                    lastDiff = i;
                }
                else if (i - lastDiff > minGapToCoalesce)
                {
                    break;
                }

                i++;
            }

            int segLength = lastDiff - start + 1;
            byte[] slice = target.Slice(start, segLength).ToArray();
            segments.Add(new PatchSegment(start, slice));
        }

        return new PagePatch(pageId, baseChecksum, targetChecksum, segments);
    }

    public PagePatch InvertPatch(PagePatch patch, ReadOnlySpan<byte> baseline)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.IsAdd)
        {
            return new PagePatch(patch.PageId, patch.ExpectedTargetChecksum, 0UL, Array.Empty<PatchSegment>(), IsDelete: true);
        }

        if (patch.IsDelete)
        {
            return new PagePatch(
                patch.PageId,
                0UL,
                patch.ExpectedBaseChecksum,
                Array.Empty<PatchSegment>(),
                IsAdd: true,
                FullAddPayload: baseline.ToArray());
        }

        List<PatchSegment> inverted = new(patch.Segments.Count);
        foreach (PatchSegment segment in patch.Segments)
        {
            if (segment.Offset < 0 || segment.Offset + segment.Data.Length > baseline.Length)
            {
                throw new ArgumentException($"Segment at offset {segment.Offset} exceeds baseline length {baseline.Length}.");
            }

            byte[] originalSlice = baseline.Slice(segment.Offset, segment.Data.Length).ToArray();
            inverted.Add(new PatchSegment(segment.Offset, originalSlice));
        }

        return new PagePatch(patch.PageId, patch.ExpectedTargetChecksum, patch.ExpectedBaseChecksum, inverted);
    }

    public void ValidatePatch(PagePatch patch, IReadOnlyDictionary<int, byte[]> currentStore, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(currentStore);

        if (patch.PageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(patch), "Patch page id must be non-negative.");
        }

        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        if (patch.IsAdd && patch.IsDelete)
        {
            throw new InvalidOperationException($"Patch for page {patch.PageId} cannot be both add and delete.");
        }

        bool exists = currentStore.TryGetValue(patch.PageId, out byte[]? existing);

        if (patch.IsAdd)
        {
            if (exists)
            {
                throw new InvalidOperationException($"Cannot add page {patch.PageId}: page already exists.");
            }

            if (patch.FullAddPayload is null || patch.FullAddPayload.Length != pageSize)
            {
                throw new InvalidOperationException($"Add patch for page {patch.PageId} must contain a {pageSize}-byte payload.");
            }

            ulong payloadHash = DeltaBackupDiffer.ComputeChecksum(patch.FullAddPayload);
            if (payloadHash != patch.ExpectedTargetChecksum)
            {
                throw new InvalidOperationException($"Add patch payload checksum mismatch for page {patch.PageId}.");
            }

            return;
        }

        if (!exists || existing is null || existing.Length != pageSize)
        {
            throw new InvalidOperationException($"Base page {patch.PageId} is missing or has invalid length.");
        }

        ulong currentHash = DeltaBackupDiffer.ComputeChecksum(existing);
        if (currentHash != patch.ExpectedBaseChecksum)
        {
            throw new InvalidOperationException(
                $"Base checksum mismatch for page {patch.PageId}: expected {patch.ExpectedBaseChecksum}, got {currentHash}.");
        }

        if (patch.IsDelete)
        {
            return;
        }

        List<PatchSegment> ordered = patch.Segments.OrderBy(s => s.Offset).ToList();
        int previousEnd = 0;
        foreach (PatchSegment segment in ordered)
        {
            if (segment.Offset < 0 || segment.Data is null || segment.Data.Length == 0 || segment.Offset + segment.Data.Length > pageSize)
            {
                throw new InvalidOperationException($"Patch segment for page {patch.PageId} is out of bounds.");
            }

            if (segment.Offset < previousEnd)
            {
                throw new InvalidOperationException($"Overlapping patch segments detected for page {patch.PageId}.");
            }

            previousEnd = segment.Offset + segment.Data.Length;
        }
    }

    public PatchResult ApplyBatch(
        IDictionary<int, byte[]> store,
        IReadOnlyList<PagePatch> patches,
        int pageSize)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(patches);

        Dictionary<int, byte[]?> undoLog = new();
        IReadOnlyDictionary<int, byte[]> readOnlyView = store as IReadOnlyDictionary<int, byte[]>
            ?? new Dictionary<int, byte[]>(store);

        int added = 0;
        int modified = 0;
        int deleted = 0;
        int bytesWritten = 0;
        List<int> touched = new(patches.Count);

        try
        {
            foreach (PagePatch patch in patches)
            {
                ValidatePatch(patch, readOnlyView, pageSize);

                if (!undoLog.ContainsKey(patch.PageId))
                {
                    undoLog[patch.PageId] = store.TryGetValue(patch.PageId, out byte[]? prev) ? (byte[])prev.Clone() : null;
                }

                if (patch.IsAdd)
                {
                    store[patch.PageId] = (byte[])patch.FullAddPayload!.Clone();
                    added++;
                    bytesWritten += pageSize;
                }
                else if (patch.IsDelete)
                {
                    store.Remove(patch.PageId);
                    deleted++;
                }
                else
                {
                    byte[] working = (byte[])store[patch.PageId].Clone();
                    foreach (PatchSegment segment in patch.Segments)
                    {
                        System.Buffer.BlockCopy(segment.Data, 0, working, segment.Offset, segment.Data.Length);
                        bytesWritten += segment.Data.Length;
                    }

                    ulong afterHash = DeltaBackupDiffer.ComputeChecksum(working);
                    if (afterHash != patch.ExpectedTargetChecksum)
                    {
                        throw new InvalidOperationException(
                            $"Post-patch checksum mismatch for page {patch.PageId}: expected {patch.ExpectedTargetChecksum}, got {afterHash}.");
                    }

                    store[patch.PageId] = working;
                    modified++;
                }

                touched.Add(patch.PageId);
                if (readOnlyView is Dictionary<int, byte[]> copyView)
                {
                    if (patch.IsDelete)
                    {
                        copyView.Remove(patch.PageId);
                    }
                    else
                    {
                        copyView[patch.PageId] = store[patch.PageId];
                    }
                }
            }
        }
        catch
        {
            foreach (KeyValuePair<int, byte[]?> undo in undoLog)
            {
                if (undo.Value is null)
                {
                    store.Remove(undo.Key);
                }
                else
                {
                    store[undo.Key] = undo.Value;
                }
            }

            throw;
        }

        return new PatchResult(added, modified, deleted, bytesWritten, touched);
    }

    public PatchResult ApplyManifest(
        IDictionary<int, byte[]> store,
        DeltaManifest manifest,
        bool strictChecksums = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(manifest);

        if (strictChecksums && !DeltaBackupDiffer.VerifyManifestIntegrity(manifest))
        {
            throw new InvalidOperationException($"Delta manifest '{manifest.TargetLabel}' failed integrity verification.");
        }

        List<PagePatch> patches = new(manifest.Entries.Count);
        foreach (PageDiffEntry entry in manifest.Entries)
        {
            switch (entry.Kind)
            {
                case PageChangeKind.Added:
                    if (entry.Payload is null)
                    {
                        throw new InvalidOperationException($"Added page {entry.PageId} is missing payload data.");
                    }

                    patches.Add(new PagePatch(entry.PageId, 0UL, entry.TargetChecksum, Array.Empty<PatchSegment>(), IsAdd: true, FullAddPayload: entry.Payload));
                    break;

                case PageChangeKind.Deleted:
                    patches.Add(new PagePatch(entry.PageId, entry.BaseChecksum, 0UL, Array.Empty<PatchSegment>(), IsDelete: true));
                    break;

                case PageChangeKind.Modified:
                    if (entry.Payload is null)
                    {
                        throw new InvalidOperationException($"Modified page {entry.PageId} is missing payload data.");
                    }

                    PatchSegment fullSegment = new(0, entry.Payload);
                    patches.Add(new PagePatch(entry.PageId, entry.BaseChecksum, entry.TargetChecksum, [fullSegment]));
                    break;
            }
        }

        return ApplyBatch(store, patches, manifest.PageSize);
    }
}
