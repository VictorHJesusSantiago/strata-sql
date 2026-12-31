using System;
using System.Collections.Generic;

namespace Strata.Core.Index.BulkLoad;

public sealed record PackedEntry<TKey, TValue>(TKey Key, TValue Value, int EncodedSize);

public sealed record PagePackerOptions(
    int PageSizeBytes = 4096,
    int PageHeaderBytes = 32,
    int EntryOverheadBytes = 8,
    double FillFactor = 0.85,
    bool RebalanceLastPage = true);

public sealed record PackingSummary(
    int PageCount,
    int TotalEntries,
    long TotalCapacityBytes,
    long TotalUsedBytes,
    double AverageFillRatio,
    double MinFillRatio,
    double MaxFillRatio);

public sealed class PackedPage<TKey, TValue>
{
    private readonly List<PackedEntry<TKey, TValue>> _entries = new();

    public PackedPage(int pageIndex, int capacityBytes, int headerBytes)
    {
        PageIndex = pageIndex;
        CapacityBytes = capacityBytes;
        HeaderBytes = headerBytes;
        UsedBytes = headerBytes;
    }

    public int PageIndex { get; }
    public int CapacityBytes { get; }
    public int HeaderBytes { get; }
    public int UsedBytes { get; private set; }
    public int FreeBytes => CapacityBytes - UsedBytes;
    public double FillRatio => CapacityBytes == 0 ? 0.0 : (double)UsedBytes / CapacityBytes;
    public IReadOnlyList<PackedEntry<TKey, TValue>> Entries => _entries;
    public bool HasEntries => _entries.Count > 0;
    public TKey MinKey => _entries[0].Key;
    public TKey MaxKey => _entries[^1].Key;

    internal void Append(PackedEntry<TKey, TValue> entry)
    {
        _entries.Add(entry);
        UsedBytes += entry.EncodedSize;
    }

    internal void Prepend(PackedEntry<TKey, TValue> entry)
    {
        _entries.Insert(0, entry);
        UsedBytes += entry.EncodedSize;
    }

    internal PackedEntry<TKey, TValue> RemoveLast()
    {
        int lastIndex = _entries.Count - 1;
        PackedEntry<TKey, TValue> entry = _entries[lastIndex];
        _entries.RemoveAt(lastIndex);
        UsedBytes -= entry.EncodedSize;
        return entry;
    }
}

public sealed class FillFactorPagePacker<TKey, TValue>
{
    private readonly PagePackerOptions _options;
    private readonly Func<TKey, TValue, int> _sizeEstimator;
    private readonly int _targetPageBytes;
    private readonly int _minTailPayloadBytes;

    public FillFactorPagePacker(
        PagePackerOptions? options = null,
        Func<TKey, TValue, int>? sizeEstimator = null)
    {
        _options = options ?? new PagePackerOptions();
        ValidateOptions(_options);

        _sizeEstimator = sizeEstimator ?? ((_, _) => 16);
        _targetPageBytes = Math.Max(
            _options.PageHeaderBytes + 1,
            (int)Math.Floor(_options.PageSizeBytes * _options.FillFactor));
        _minTailPayloadBytes = Math.Max(1, (_targetPageBytes - _options.PageHeaderBytes) / 2);
    }

    public PagePackerOptions Options => _options;
    public int EffectiveBudgetBytes => _targetPageBytes - _options.PageHeaderBytes;

    public IReadOnlyList<PackedPage<TKey, TValue>> Pack(IEnumerable<KeyValuePair<TKey, TValue>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        List<PackedPage<TKey, TValue>> pages = new();
        PackedPage<TKey, TValue>? current = null;

        foreach (KeyValuePair<TKey, TValue> pair in entries)
        {
            int payloadSize = _sizeEstimator(pair.Key, pair.Value);
            if (payloadSize < 0)
            {
                throw new InvalidOperationException("Entry payload size estimator returned a negative size.");
            }

            int encodedSize = payloadSize + _options.EntryOverheadBytes;
            if (_options.PageHeaderBytes + encodedSize > _options.PageSizeBytes)
            {
                throw new InvalidOperationException(
                    $"Entry encoded size ({encodedSize} bytes) exceeds available page capacity ({_options.PageSizeBytes - _options.PageHeaderBytes} bytes).");
            }

            if (current is null || (current.HasEntries && current.UsedBytes + encodedSize > _targetPageBytes))
            {
                current = new PackedPage<TKey, TValue>(
                    pages.Count,
                    _options.PageSizeBytes,
                    _options.PageHeaderBytes);
                pages.Add(current);
            }

            current.Append(new PackedEntry<TKey, TValue>(pair.Key, pair.Value, encodedSize));
        }

        if (_options.RebalanceLastPage && pages.Count >= 2)
        {
            RebalanceTail(pages[^2], pages[^1]);
        }

        return pages;
    }

    public PackingSummary Summarize(IReadOnlyList<PackedPage<TKey, TValue>> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        if (pages.Count == 0)
        {
            return new PackingSummary(0, 0, 0, 0, 0.0, 0.0, 0.0);
        }

        int totalEntries = 0;
        long totalCapacity = 0;
        long totalUsed = 0;
        double minFill = double.MaxValue;
        double maxFill = double.MinValue;

        foreach (PackedPage<TKey, TValue> page in pages)
        {
            totalEntries += page.Entries.Count;
            totalCapacity += page.CapacityBytes;
            totalUsed += page.UsedBytes;

            double ratio = page.FillRatio;
            if (ratio < minFill)
            {
                minFill = ratio;
            }

            if (ratio > maxFill)
            {
                maxFill = ratio;
            }
        }

        double averageFill = totalCapacity == 0 ? 0.0 : (double)totalUsed / totalCapacity;
        return new PackingSummary(
            pages.Count,
            totalEntries,
            totalCapacity,
            totalUsed,
            averageFill,
            minFill,
            maxFill);
    }

    public int EstimatePageCount(int entryCount, int averagePayloadSizeBytes)
    {
        if (entryCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entryCount), "Entry count must be non-negative.");
        }

        if (averagePayloadSizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(averagePayloadSizeBytes),
                "Average payload size must be non-negative.");
        }

        if (entryCount == 0)
        {
            return 0;
        }

        int entryBytes = averagePayloadSizeBytes + _options.EntryOverheadBytes;
        int entriesPerPage = Math.Max(1, EffectiveBudgetBytes / entryBytes);
        return (int)Math.Ceiling((double)entryCount / entriesPerPage);
    }

    private void RebalanceTail(PackedPage<TKey, TValue> previous, PackedPage<TKey, TValue> last)
    {
        int lastPayload = last.UsedBytes - last.HeaderBytes;
        while (lastPayload < _minTailPayloadBytes && previous.Entries.Count > 1)
        {
            PackedEntry<TKey, TValue> candidate = previous.Entries[^1];
            if (last.UsedBytes + candidate.EncodedSize > last.CapacityBytes)
            {
                break;
            }

            int previousPayloadAfter = (previous.UsedBytes - previous.HeaderBytes) - candidate.EncodedSize;
            int lastPayloadAfter = lastPayload + candidate.EncodedSize;

            if (Math.Abs(previousPayloadAfter - lastPayloadAfter) > Math.Abs((previous.UsedBytes - previous.HeaderBytes) - lastPayload))
            {
                break;
            }

            previous.RemoveLast();
            last.Prepend(candidate);
            lastPayload = lastPayloadAfter;
        }
    }

    private static void ValidateOptions(PagePackerOptions options)
    {
        if (options.PageSizeBytes < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Page size must be at least 64 bytes.");
        }

        if (options.PageHeaderBytes < 0 || options.PageHeaderBytes >= options.PageSizeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Page header size must be in [0, PageSizeBytes).");
        }

        if (options.EntryOverheadBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Entry overhead bytes must be non-negative.");
        }

        if (options.FillFactor < 0.25 || options.FillFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Fill factor must be within [0.25, 1.0].");
        }
    }
}
