using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Storage.Snapshots;

public enum PageChangeKind
{
    Unchanged = 0,
    Added = 1,
    Modified = 2,
    Deleted = 3
}

public sealed record ByteRange(int Offset, int Length);

public sealed record PageDiffEntry(
    int PageId,
    PageChangeKind Kind,
    ulong BaseChecksum,
    ulong TargetChecksum,
    IReadOnlyList<ByteRange> DiffRanges,
    int ChangedBytes,
    byte[]? Payload);

public sealed record DeltaManifest(
    string BaseLabel,
    string TargetLabel,
    int PageSize,
    long CreatedAtUtcTicks,
    IReadOnlyList<PageDiffEntry> Entries,
    int TotalPagesScanned,
    int TotalChangedBytes,
    ulong ManifestChecksum);

public sealed class DeltaBackupDiffer
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static ulong ComputeChecksum(ReadOnlySpan<byte> data)
    {
        ulong hash = FnvOffsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= FnvPrime;
        }

        return hash;
    }

    public static IReadOnlyList<ByteRange> ComputeDiffRanges(
        ReadOnlySpan<byte> baseline,
        ReadOnlySpan<byte> target,
        int granularity = 16)
    {
        if (baseline.Length != target.Length)
        {
            throw new ArgumentException("Baseline and target spans must have identical lengths.");
        }

        if (granularity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(granularity), "Granularity must be positive.");
        }

        List<ByteRange> ranges = new();
        int rangeStart = -1;
        int length = baseline.Length;

        for (int offset = 0; offset < length; offset += granularity)
        {
            int chunkLen = Math.Min(granularity, length - offset);
            bool chunkDiffers = !baseline.Slice(offset, chunkLen).SequenceEqual(target.Slice(offset, chunkLen));
            if (chunkDiffers)
            {
                if (rangeStart < 0)
                {
                    rangeStart = offset;
                }
            }
            else if (rangeStart >= 0)
            {
                ranges.Add(new ByteRange(rangeStart, offset - rangeStart));
                rangeStart = -1;
            }
        }

        if (rangeStart >= 0)
        {
            ranges.Add(new ByteRange(rangeStart, length - rangeStart));
        }

        return ranges;
    }

    public DeltaManifest ComputeDelta(
        IReadOnlyDictionary<int, byte[]> baseline,
        IReadOnlyDictionary<int, byte[]> target,
        string baseLabel,
        string targetLabel,
        int pageSize,
        bool includePayloads = true,
        int diffGranularity = 16,
        DateTimeOffset? timestampUtc = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(baseLabel))
        {
            throw new ArgumentException("Base label cannot be empty.", nameof(baseLabel));
        }

        if (string.IsNullOrWhiteSpace(targetLabel))
        {
            throw new ArgumentException("Target label cannot be empty.", nameof(targetLabel));
        }

        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        SortedSet<int> allPageIds = new(baseline.Keys);
        allPageIds.UnionWith(target.Keys);

        List<PageDiffEntry> entries = new();
        int totalChangedBytes = 0;

        foreach (int pageId in allPageIds)
        {
            if (pageId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(pageId), $"Negative page id {pageId} is not allowed.");
            }

            bool inBase = baseline.TryGetValue(pageId, out byte[]? baseBytes);
            bool inTarget = target.TryGetValue(pageId, out byte[]? targetBytes);

            if (inBase && (baseBytes is null || baseBytes.Length != pageSize))
            {
                throw new ArgumentException($"Baseline page {pageId} must have length {pageSize}.", nameof(baseline));
            }

            if (inTarget && (targetBytes is null || targetBytes.Length != pageSize))
            {
                throw new ArgumentException($"Target page {pageId} must have length {pageSize}.", nameof(target));
            }

            if (!inBase && inTarget)
            {
                ulong targetHash = ComputeChecksum(targetBytes);
                ByteRange[] ranges = [new ByteRange(0, pageSize)];
                byte[]? payload = includePayloads ? (byte[])targetBytes!.Clone() : null;
                entries.Add(new PageDiffEntry(pageId, PageChangeKind.Added, 0UL, targetHash, ranges, pageSize, payload));
                totalChangedBytes += pageSize;
            }
            else if (inBase && !inTarget)
            {
                ulong baseHash = ComputeChecksum(baseBytes);
                entries.Add(new PageDiffEntry(pageId, PageChangeKind.Deleted, baseHash, 0UL, Array.Empty<ByteRange>(), pageSize, null));
                totalChangedBytes += pageSize;
            }
            else if (inBase && inTarget)
            {
                ulong baseHash = ComputeChecksum(baseBytes);
                ulong targetHash = ComputeChecksum(targetBytes);
                if (baseHash != targetHash || !baseBytes.AsSpan().SequenceEqual(targetBytes))
                {
                    IReadOnlyList<ByteRange> ranges = ComputeDiffRanges(baseBytes, targetBytes, diffGranularity);
                    int changed = ranges.Sum(r => r.Length);
                    byte[]? payload = includePayloads ? (byte[])targetBytes!.Clone() : null;
                    entries.Add(new PageDiffEntry(pageId, PageChangeKind.Modified, baseHash, targetHash, ranges, changed, payload));
                    totalChangedBytes += changed;
                }
            }
        }

        long ticks = (timestampUtc ?? DateTimeOffset.UtcNow).UtcTicks;
        ulong manifestChecksum = ComputeManifestChecksum(baseLabel, targetLabel, pageSize, ticks, entries, allPageIds.Count, totalChangedBytes);
        return new DeltaManifest(baseLabel, targetLabel, pageSize, ticks, entries, allPageIds.Count, totalChangedBytes, manifestChecksum);
    }

    public static IReadOnlyList<PageDiffEntry> FilterByKind(DeltaManifest manifest, PageChangeKind kind)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Entries.Where(e => e.Kind == kind).ToList();
    }

    public static double ComputeDeltaRatio(DeltaManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        long totalPotentialBytes = (long)manifest.TotalPagesScanned * manifest.PageSize;
        if (totalPotentialBytes == 0)
        {
            return 0.0;
        }

        return (double)manifest.TotalChangedBytes / totalPotentialBytes;
    }

    public static bool VerifyManifestIntegrity(DeltaManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.PageSize <= 0 || manifest.TotalPagesScanned < 0 || manifest.TotalChangedBytes < 0)
        {
            return false;
        }

        int summedBytes = 0;
        for (int i = 0; i < manifest.Entries.Count; i++)
        {
            PageDiffEntry entry = manifest.Entries[i];
            if (entry.PageId < 0 || entry.ChangedBytes < 0)
            {
                return false;
            }

            if (i > 0 && manifest.Entries[i - 1].PageId >= entry.PageId)
            {
                return false;
            }

            if (entry.Payload is not null && entry.Payload.Length != manifest.PageSize)
            {
                return false;
            }

            if (entry.Payload is not null && ComputeChecksum(entry.Payload) != entry.TargetChecksum)
            {
                return false;
            }

            summedBytes += entry.ChangedBytes;
        }

        if (summedBytes != manifest.TotalChangedBytes)
        {
            return false;
        }

        ulong recomputed = ComputeManifestChecksum(
            manifest.BaseLabel,
            manifest.TargetLabel,
            manifest.PageSize,
            manifest.CreatedAtUtcTicks,
            manifest.Entries,
            manifest.TotalPagesScanned,
            manifest.TotalChangedBytes);

        return recomputed == manifest.ManifestChecksum;
    }

    private static ulong ComputeManifestChecksum(
        string baseLabel,
        string targetLabel,
        int pageSize,
        long ticks,
        IReadOnlyList<PageDiffEntry> entries,
        int totalPagesScanned,
        int totalChangedBytes)
    {
        ulong hash = FnvOffsetBasis;
        hash = MixBytes(hash, Encoding.UTF8.GetBytes(baseLabel));
        hash = MixBytes(hash, BitConverter.GetBytes(0xFF));
        hash = MixBytes(hash, Encoding.UTF8.GetBytes(targetLabel));
        hash = MixBytes(hash, BitConverter.GetBytes(pageSize));
        hash = MixBytes(hash, BitConverter.GetBytes(ticks));
        hash = MixBytes(hash, BitConverter.GetBytes(totalPagesScanned));
        hash = MixBytes(hash, BitConverter.GetBytes(totalChangedBytes));

        foreach (PageDiffEntry entry in entries)
        {
            hash = MixBytes(hash, BitConverter.GetBytes(entry.PageId));
            hash = MixBytes(hash, BitConverter.GetBytes((int)entry.Kind));
            hash = MixBytes(hash, BitConverter.GetBytes(entry.BaseChecksum));
            hash = MixBytes(hash, BitConverter.GetBytes(entry.TargetChecksum));
            hash = MixBytes(hash, BitConverter.GetBytes(entry.ChangedBytes));
        }

        return hash;
    }

    private static ulong MixBytes(ulong hash, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= FnvPrime;
        }

        return hash;
    }
}
