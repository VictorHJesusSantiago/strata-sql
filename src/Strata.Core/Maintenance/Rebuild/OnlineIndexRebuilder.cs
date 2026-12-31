using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Rebuild;

public enum IndexDeltaOperation
{
    Insert,
    Update,
    Delete
}

public sealed record IndexEntry(string Key, long RowId, int SizeBytes = 16);

public sealed record IndexDelta(
    long Sequence,
    IndexDeltaOperation Operation,
    string Key,
    long RowId,
    int SizeBytes = 16);

public sealed record IndexPage(
    int PageNumber,
    IReadOnlyList<IndexEntry> Entries,
    int UsedBytes,
    int CapacityBytes);

public sealed record IndexRebuildMetrics(
    int EntryCount,
    int PageCount,
    int DeltaAppliedCount,
    int StaleEntryCount,
    double FragmentationRatio,
    double AverageFillRatio,
    int PeakBacklog);

public sealed record IndexRebuildResult(
    string IndexName,
    int Generation,
    IReadOnlyList<IndexPage> Pages,
    IReadOnlyList<IndexEntry> FinalEntries,
    IndexRebuildMetrics Metrics);

public sealed class OnlineIndexRebuilder
{
    private readonly SortedDictionary<string, IndexEntry> _workingEntries = new(StringComparer.Ordinal);
    private readonly Queue<IndexDelta> _pendingDeltas = new();
    private string? _activeIndexName;
    private double _fillFactor = 0.85;
    private int _pageCapacityBytes = 4096;
    private long _lastAppliedSequence = -1;
    private int _appliedDeltaCount;
    private int _staleEntryCount;
    private int _peakBacklog;
    private int _generation;

    public bool IsRebuildActive => _activeIndexName is not null;

    public int Generation => _generation;

    public int PendingDeltaCount => _pendingDeltas.Count;

    public void BeginRebuild(
        string indexName,
        IEnumerable<IndexEntry> snapshot,
        double fillFactor = 0.85,
        int pageCapacityBytes = 4096)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (IsRebuildActive)
        {
            throw new InvalidOperationException($"A rebuild is already active for index '{_activeIndexName}'.");
        }

        if (fillFactor <= 0.1 || fillFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fillFactor), "Fill factor must be in the range (0.1, 1.0].");
        }

        if (pageCapacityBytes < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCapacityBytes), "Page capacity must be at least 64 bytes.");
        }

        _workingEntries.Clear();
        _pendingDeltas.Clear();
        _lastAppliedSequence = -1;
        _appliedDeltaCount = 0;
        _staleEntryCount = 0;
        _peakBacklog = 0;

        foreach (IndexEntry entry in snapshot)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ValidateEntry(entry.Key, entry.SizeBytes);
            _workingEntries[entry.Key] = entry;
        }

        _activeIndexName = indexName;
        _fillFactor = fillFactor;
        _pageCapacityBytes = pageCapacityBytes;
    }

    public void CaptureDelta(IndexDelta delta)
    {
        EnsureActiveRebuild();
        ArgumentNullException.ThrowIfNull(delta);

        if (delta.Sequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "Delta sequence must be non-negative.");
        }

        ValidateEntry(delta.Key, delta.Operation == IndexDeltaOperation.Delete ? 1 : delta.SizeBytes);
        _pendingDeltas.Enqueue(delta);

        if (_pendingDeltas.Count > _peakBacklog)
        {
            _peakBacklog = _pendingDeltas.Count;
        }
    }

    public int ApplyDeltaBatch(int maxCount)
    {
        EnsureActiveRebuild();

        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Batch size must be positive.");
        }

        int processed = 0;
        while (processed < maxCount && _pendingDeltas.Count > 0)
        {
            IndexDelta delta = _pendingDeltas.Dequeue();
            if (delta.Sequence <= _lastAppliedSequence)
            {
                _staleEntryCount++;
                continue;
            }

            ApplySingleDelta(delta);
            _lastAppliedSequence = delta.Sequence;
            _appliedDeltaCount++;
            processed++;
        }

        return processed;
    }

    public int FlushAllDeltas()
    {
        EnsureActiveRebuild();
        return _pendingDeltas.Count == 0 ? 0 : ApplyDeltaBatch(_pendingDeltas.Count);
    }

    public void AbortRebuild()
    {
        _workingEntries.Clear();
        _pendingDeltas.Clear();
        _activeIndexName = null;
        _lastAppliedSequence = -1;
        _appliedDeltaCount = 0;
        _staleEntryCount = 0;
        _peakBacklog = 0;
    }

    public IndexRebuildResult CommitRebuild()
    {
        EnsureActiveRebuild();
        FlushAllDeltas();

        string indexName = _activeIndexName!;
        List<IndexEntry> sortedEntries = _workingEntries.Values
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ThenBy(e => e.RowId)
            .ToList();

        List<IndexPage> pages = PackEntriesIntoPages(sortedEntries, _fillFactor, _pageCapacityBytes);
        double fragmentation = ComputeFragmentation(pages);
        double averageFill = pages.Count == 0
            ? 0.0
            : pages.Average(p => (double)p.UsedBytes / p.CapacityBytes);

        _generation++;
        IndexRebuildMetrics metrics = new(
            EntryCount: sortedEntries.Count,
            PageCount: pages.Count,
            DeltaAppliedCount: _appliedDeltaCount,
            StaleEntryCount: _staleEntryCount,
            FragmentationRatio: fragmentation,
            AverageFillRatio: averageFill,
            PeakBacklog: _peakBacklog);

        AbortRebuild();
        return new IndexRebuildResult(indexName, _generation, pages, sortedEntries, metrics);
    }

    public static double ComputeFragmentation(IReadOnlyList<IndexPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        if (pages.Count <= 1)
        {
            return 0.0;
        }

        int outOfOrderTransitions = 0;
        int totalTransitions = 0;
        int underfilledPages = 0;
        string? previousLastKey = null;

        for (int i = 0; i < pages.Count; i++)
        {
            IndexPage page = pages[i];
            if (page.Entries.Count == 0)
            {
                underfilledPages++;
                continue;
            }

            if (previousLastKey is not null)
            {
                totalTransitions++;
                if (string.CompareOrdinal(page.Entries[0].Key, previousLastKey) < 0)
                {
                    outOfOrderTransitions++;
                }
            }

            for (int j = 1; j < page.Entries.Count; j++)
            {
                totalTransitions++;
                if (string.CompareOrdinal(page.Entries[j].Key, page.Entries[j - 1].Key) < 0)
                {
                    outOfOrderTransitions++;
                }
            }

            previousLastKey = page.Entries[^1].Key;

            bool isLastPage = i == pages.Count - 1;
            if (!isLastPage && page.CapacityBytes > 0 && (double)page.UsedBytes / page.CapacityBytes < 0.5)
            {
                underfilledPages++;
            }
        }

        double orderRatio = totalTransitions == 0 ? 0.0 : (double)outOfOrderTransitions / totalTransitions;
        double densityRatio = (double)underfilledPages / pages.Count;
        return Math.Clamp((orderRatio * 0.7) + (densityRatio * 0.3), 0.0, 1.0);
    }

    private void ApplySingleDelta(IndexDelta delta)
    {
        switch (delta.Operation)
        {
            case IndexDeltaOperation.Insert:
            case IndexDeltaOperation.Update:
                _workingEntries[delta.Key] = new IndexEntry(delta.Key, delta.RowId, delta.SizeBytes);
                break;
            case IndexDeltaOperation.Delete:
                _workingEntries.Remove(delta.Key);
                break;
            default:
                throw new InvalidOperationException($"Unsupported delta operation: {delta.Operation}.");
        }
    }

    private static List<IndexPage> PackEntriesIntoPages(
        IReadOnlyList<IndexEntry> entries,
        double fillFactor,
        int pageCapacityBytes)
    {
        List<IndexPage> pages = [];
        if (entries.Count == 0)
        {
            return pages;
        }

        int targetCapacity = Math.Max(1, (int)Math.Floor(pageCapacityBytes * fillFactor));
        List<IndexEntry> current = [];
        int usedBytes = 0;

        foreach (IndexEntry entry in entries)
        {
            if (entry.SizeBytes > pageCapacityBytes)
            {
                throw new InvalidOperationException(
                    $"Index entry '{entry.Key}' ({entry.SizeBytes} bytes) exceeds page capacity ({pageCapacityBytes} bytes).");
            }

            if (current.Count > 0 && usedBytes + entry.SizeBytes > targetCapacity)
            {
                pages.Add(new IndexPage(pages.Count + 1, current, usedBytes, pageCapacityBytes));
                current = [];
                usedBytes = 0;
            }

            current.Add(entry);
            usedBytes += entry.SizeBytes;
        }

        if (current.Count > 0)
        {
            pages.Add(new IndexPage(pages.Count + 1, current, usedBytes, pageCapacityBytes));
        }

        return pages;
    }

    private void EnsureActiveRebuild()
    {
        if (!IsRebuildActive)
        {
            throw new InvalidOperationException("No online index rebuild session is currently active.");
        }
    }

    private static void ValidateEntry(string key, int sizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (sizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Entry size must be positive.");
        }
    }
}
