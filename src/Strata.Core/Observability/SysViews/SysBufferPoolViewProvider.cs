using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.SysViews;

public enum SysBufferPageKind
{
    Free = 0,
    Data = 1,
    Index = 2,
    Undo = 3,
    Temp = 4,
    Catalog = 5
}

public sealed record SysBufferFrameEntry(
    int FrameId,
    int PartitionId,
    long? PageId,
    SysBufferPageKind PageKind,
    string? ObjectName,
    int PinCount,
    bool IsDirty,
    bool IsReferenced,
    long AccessCount,
    DateTimeOffset LastAccessUtc,
    int PageSizeBytes = 8192);

public sealed record SysBufferPoolFilter(
    int? PartitionId = null,
    SysBufferPageKind? PageKind = null,
    bool? IsDirty = null,
    bool? IsPinned = null,
    bool? IsReferenced = null,
    string? ObjectNameContains = null,
    long? MinAccessCount = null);

public sealed record SysBufferPoolPartitionStats(
    int PartitionId,
    int TotalFrames,
    int UsedFrames,
    int DirtyFrames,
    int PinnedFrames,
    long MemoryBytes);

public sealed record SysBufferPoolStats(
    int TotalFrames,
    int UsedFrames,
    int FreeFrames,
    int DirtyFrames,
    int PinnedFrames,
    long TotalMemoryBytes,
    double UtilizationRatio,
    double DirtyRatio,
    double HitRatio,
    IReadOnlyDictionary<SysBufferPageKind, int> FramesByKind,
    IReadOnlyDictionary<string, int> TopObjectsByFrameCount);

public sealed class SysBufferPoolViewProvider
{
    private readonly Dictionary<int, SysBufferFrameEntry> _frames = new();

    public int FrameCount => _frames.Count;

    public static double ComputeHitRatio(long cacheHits, long cacheMisses)
    {
        if (cacheHits < 0 || cacheMisses < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheHits), "Cache hits and misses cannot be negative.");
        }

        long total = cacheHits + cacheMisses;
        return total == 0 ? 0.0 : (double)cacheHits / total;
    }

    public void UpsertFrame(SysBufferFrameEntry frame)
    {
        ValidateFrame(frame);
        _frames[frame.FrameId] = frame;
    }

    public bool RemoveFrame(int frameId)
    {
        if (frameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), "Frame ID cannot be negative.");
        }

        return _frames.Remove(frameId);
    }

    public void ReplaceSnapshot(IEnumerable<SysBufferFrameEntry> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        Dictionary<int, SysBufferFrameEntry> next = new();

        foreach (SysBufferFrameEntry frame in frames)
        {
            ValidateFrame(frame);
            if (!next.TryAdd(frame.FrameId, frame))
            {
                throw new InvalidOperationException($"Duplicate frame ID {frame.FrameId} detected in snapshot.");
            }
        }

        _frames.Clear();
        foreach (KeyValuePair<int, SysBufferFrameEntry> kv in next)
        {
            _frames[kv.Key] = kv.Value;
        }
    }

    public IReadOnlyList<SysBufferFrameEntry> Query(SysBufferPoolFilter? filter = null, int? limit = null)
    {
        if (limit.HasValue && limit.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }

        IEnumerable<SysBufferFrameEntry> result = _frames.Values;
        if (filter is not null)
        {
            if (filter.PartitionId.HasValue)
            {
                result = result.Where(f => f.PartitionId == filter.PartitionId.Value);
            }

            if (filter.PageKind.HasValue)
            {
                result = result.Where(f => f.PageKind == filter.PageKind.Value);
            }

            if (filter.IsDirty.HasValue)
            {
                result = result.Where(f => f.IsDirty == filter.IsDirty.Value);
            }

            if (filter.IsPinned.HasValue)
            {
                result = filter.IsPinned.Value
                    ? result.Where(f => f.PinCount > 0)
                    : result.Where(f => f.PinCount == 0);
            }

            if (filter.IsReferenced.HasValue)
            {
                result = result.Where(f => f.IsReferenced == filter.IsReferenced.Value);
            }

            if (!string.IsNullOrWhiteSpace(filter.ObjectNameContains))
            {
                string pattern = filter.ObjectNameContains.Trim();
                result = result.Where(f => f.ObjectName is not null &&
                                           f.ObjectName.Contains(pattern, StringComparison.OrdinalIgnoreCase));
            }

            if (filter.MinAccessCount.HasValue)
            {
                result = result.Where(f => f.AccessCount >= filter.MinAccessCount.Value);
            }
        }

        result = result.OrderBy(f => f.PartitionId).ThenBy(f => f.FrameId);
        if (limit.HasValue)
        {
            result = result.Take(limit.Value);
        }

        return result.ToArray();
    }

    public IReadOnlyList<SysBufferFrameEntry> FindPinLeaks(DateTimeOffset asOfUtc, TimeSpan maxPinAge)
    {
        if (maxPinAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPinAge), "Max pin age cannot be negative.");
        }

        return _frames.Values
            .Where(f => f.PinCount > 0 && (asOfUtc - f.LastAccessUtc) >= maxPinAge)
            .OrderBy(f => f.LastAccessUtc)
            .ThenBy(f => f.FrameId)
            .ToArray();
    }

    public IReadOnlyList<SysBufferFrameEntry> FindColdDirtyFrames(DateTimeOffset asOfUtc, TimeSpan minIdleAge)
    {
        if (minIdleAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minIdleAge), "Minimum idle age cannot be negative.");
        }

        return _frames.Values
            .Where(f => f.PageKind != SysBufferPageKind.Free && f.IsDirty && f.PinCount == 0)
            .Where(f => (asOfUtc - f.LastAccessUtc) >= minIdleAge)
            .OrderBy(f => f.LastAccessUtc)
            .ThenBy(f => f.AccessCount)
            .ThenBy(f => f.FrameId)
            .ToArray();
    }

    public IReadOnlyList<SysBufferPoolPartitionStats> BuildPartitionStats()
    {
        return _frames.Values
            .GroupBy(f => f.PartitionId)
            .OrderBy(g => g.Key)
            .Select(group =>
            {
                int total = group.Count();
                int used = group.Count(f => f.PageKind != SysBufferPageKind.Free);
                int dirty = group.Count(f => f.IsDirty);
                int pinned = group.Count(f => f.PinCount > 0);
                long memory = group.Sum(f => (long)f.PageSizeBytes);
                return new SysBufferPoolPartitionStats(group.Key, total, used, dirty, pinned, memory);
            })
            .ToArray();
    }

    public SysBufferPoolStats BuildStats(long cacheHits = 0, long cacheMisses = 0, int topObjectLimit = 5)
    {
        if (topObjectLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topObjectLimit), "Top object limit cannot be negative.");
        }

        double hitRatio = ComputeHitRatio(cacheHits, cacheMisses);
        List<SysBufferFrameEntry> all = _frames.Values.ToList();

        if (all.Count == 0)
        {
            return new SysBufferPoolStats(
                0,
                0,
                0,
                0,
                0,
                0,
                0.0,
                0.0,
                hitRatio,
                new Dictionary<SysBufferPageKind, int>(),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        }

        int used = 0;
        int free = 0;
        int dirty = 0;
        int pinned = 0;
        long totalMemory = 0;
        Dictionary<SysBufferPageKind, int> byKind = new();
        Dictionary<string, int> byObject = new(StringComparer.OrdinalIgnoreCase);

        foreach (SysBufferFrameEntry frame in all)
        {
            totalMemory += frame.PageSizeBytes;
            byKind[frame.PageKind] = byKind.TryGetValue(frame.PageKind, out int kindCount) ? kindCount + 1 : 1;

            if (frame.PageKind == SysBufferPageKind.Free)
            {
                free++;
            }
            else
            {
                used++;
                if (!string.IsNullOrWhiteSpace(frame.ObjectName))
                {
                    byObject[frame.ObjectName] = byObject.TryGetValue(frame.ObjectName, out int objCount) ? objCount + 1 : 1;
                }
            }

            if (frame.IsDirty)
            {
                dirty++;
            }

            if (frame.PinCount > 0)
            {
                pinned++;
            }
        }

        Dictionary<string, int> topObjects = byObject
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(topObjectLimit)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        double utilizationRatio = (double)used / all.Count;
        double dirtyRatio = used == 0 ? 0.0 : (double)dirty / used;

        return new SysBufferPoolStats(
            all.Count,
            used,
            free,
            dirty,
            pinned,
            totalMemory,
            utilizationRatio,
            dirtyRatio,
            hitRatio,
            byKind,
            topObjects);
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExportRows(SysBufferPoolFilter? filter = null)
    {
        IReadOnlyList<SysBufferFrameEntry> entries = Query(filter);
        List<IReadOnlyDictionary<string, object?>> rows = new(entries.Count);

        foreach (SysBufferFrameEntry frame in entries)
        {
            rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["frame_id"] = frame.FrameId,
                ["partition_id"] = frame.PartitionId,
                ["page_id"] = frame.PageId,
                ["page_kind"] = frame.PageKind.ToString(),
                ["object_name"] = frame.ObjectName,
                ["pin_count"] = frame.PinCount,
                ["is_dirty"] = frame.IsDirty,
                ["is_referenced"] = frame.IsReferenced,
                ["access_count"] = frame.AccessCount,
                ["page_size_bytes"] = frame.PageSizeBytes,
                ["last_access_utc"] = frame.LastAccessUtc
            });
        }

        return rows;
    }

    private static void ValidateFrame(SysBufferFrameEntry frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.FrameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame ID cannot be negative.");
        }

        if (frame.PartitionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Partition ID cannot be negative.");
        }

        if (frame.PinCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Pin count cannot be negative.");
        }

        if (frame.AccessCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Access count cannot be negative.");
        }

        if (frame.PageSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Page size must be positive.");
        }

        if (frame.PageKind == SysBufferPageKind.Free && frame.PageId.HasValue)
        {
            throw new ArgumentException("Free buffer frames cannot be assigned a PageId.", nameof(frame));
        }

        if (frame.PageKind != SysBufferPageKind.Free && !frame.PageId.HasValue)
        {
            throw new ArgumentException("Non-free buffer frames must specify a PageId.", nameof(frame));
        }

        if (frame.PageId.HasValue && frame.PageId.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "PageId cannot be negative.");
        }
    }
}
