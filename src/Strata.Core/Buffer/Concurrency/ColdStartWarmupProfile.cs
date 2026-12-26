using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Concurrency;

public enum WarmupPageClass : byte
{
    CatalogRoot = 0,
    IndexInternal = 1,
    FreeSpaceMap = 2,
    IndexLeaf = 3,
    HeapHot = 4,
    Auxiliary = 5
}

public sealed record WarmupPageEntry(
    BufferPageKey Key,
    WarmupPageClass PageClass,
    double HeatScore,
    long AccessCount,
    long LastSeenTick,
    bool WasDirtyAtCapture);

public sealed record WarmupIoBatch(
    int BatchIndex,
    int SpaceId,
    int StartPageId,
    int PageCount,
    WarmupPageClass HighestPriorityClass,
    double TotalHeatScore);

public sealed record WarmupExecutionPlan(
    int PoolCapacity,
    int ReservedFreeFrames,
    int UsableWarmupBudget,
    int SelectedPageCount,
    int SkippedByBudgetCount,
    IReadOnlyList<WarmupIoBatch> Batches,
    IReadOnlyList<BufferPageKey> OrderedPages);

public sealed record WarmupCoverageReport(
    int PlannedPages,
    int ActualHotPages,
    int MatchedPages,
    double RecallRatio,
    double PrecisionRatio,
    double WeightedHeatCaptureRatio);

/// <summary>
/// Perfil persistente de aquecimento de cache a frio (cold-start warmup),
/// ranqueando páginas quentes por classe e calor acumulado, coalescendo leituras sequenciais
/// e serializando snapshots com verificação de integridade.
/// </summary>
public sealed class ColdStartWarmupProfile
{
    private const uint BinaryMagic = 0x53545750u;
    private const int BinaryVersion = 1;
    private const int BinaryHeaderSize = 20;
    private const int BinaryEntrySize = 34;
    private const double MinRetainedHeatScore = 1e-4;

    private sealed class MutableEntry
    {
        public required BufferPageKey Key { get; init; }
        public WarmupPageClass PageClass { get; set; }
        public double HeatScore { get; set; }
        public long AccessCount { get; set; }
        public long LastSeenTick { get; set; }
        public bool WasDirtyAtCapture { get; set; }
    }

    private readonly Dictionary<BufferPageKey, MutableEntry> _entries = new();
    private long _currentTick;

    public int EntryCount => _entries.Count;

    public long CurrentTick => _currentTick;

    public void RecordPageAccess(
        PageId pageId,
        int spaceId = 0,
        WarmupPageClass pageClass = WarmupPageClass.HeapHot,
        double weight = 1.0,
        bool isDirty = false)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"PageId must be valid (received {pageId}).");
        }
        if (spaceId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(spaceId), $"SpaceId cannot be negative (received {spaceId}).");
        }
        if (!Enum.IsDefined(pageClass))
        {
            throw new ArgumentOutOfRangeException(nameof(pageClass), $"Unknown page class: {pageClass}.");
        }
        if (weight <= 0.0 || double.IsNaN(weight) || double.IsInfinity(weight))
        {
            throw new ArgumentOutOfRangeException(nameof(weight), "Access weight must be positive and finite.");
        }

        _currentTick += 1;
        BufferPageKey key = new(spaceId, pageId);
        double delta = weight * GetClassWeight(pageClass);

        if (!_entries.TryGetValue(key, out MutableEntry? entry))
        {
            entry = new MutableEntry
            {
                Key = key,
                PageClass = pageClass,
                HeatScore = delta,
                AccessCount = 1,
                LastSeenTick = _currentTick,
                WasDirtyAtCapture = isDirty
            };
            _entries[key] = entry;
            return;
        }

        if ((byte)pageClass < (byte)entry.PageClass)
        {
            entry.PageClass = pageClass;
        }
        entry.HeatScore += delta;
        entry.AccessCount += 1;
        entry.LastSeenTick = _currentTick;
        entry.WasDirtyAtCapture = isDirty;
    }

    public int ApplyDecay(double decayFactor)
    {
        if (decayFactor < 0.0 || decayFactor > 1.0 || double.IsNaN(decayFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(decayFactor), "Decay factor must be in [0.0..1.0].");
        }

        List<BufferPageKey> toRemove = new();
        foreach (MutableEntry entry in _entries.Values)
        {
            entry.HeatScore *= decayFactor;
            if (entry.HeatScore < MinRetainedHeatScore)
            {
                toRemove.Add(entry.Key);
            }
        }

        foreach (BufferPageKey key in toRemove)
        {
            _entries.Remove(key);
        }
        return toRemove.Count;
    }

    public int TrimToTopEntries(int maxEntries)
    {
        if (maxEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries cannot be negative.");
        }
        if (_entries.Count <= maxEntries)
        {
            return 0;
        }

        List<MutableEntry> ranked = OrderEntries(_entries.Values);
        int removed = 0;
        for (int i = maxEntries; i < ranked.Count; i++)
        {
            if (_entries.Remove(ranked[i].Key))
            {
                removed += 1;
            }
        }
        return removed;
    }

    public IReadOnlyList<WarmupPageEntry> GetRankedPages(int maxCount = int.MaxValue)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Max count cannot be negative.");
        }
        if (maxCount == 0 || _entries.Count == 0)
        {
            return Array.Empty<WarmupPageEntry>();
        }

        List<MutableEntry> ranked = OrderEntries(_entries.Values);
        int take = Math.Min(maxCount, ranked.Count);
        List<WarmupPageEntry> result = new(take);
        for (int i = 0; i < take; i++)
        {
            MutableEntry e = ranked[i];
            result.Add(new WarmupPageEntry(e.Key, e.PageClass, e.HeatScore, e.AccessCount, e.LastSeenTick, e.WasDirtyAtCapture));
        }
        return result;
    }

    public WarmupExecutionPlan BuildWarmupPlan(
        int poolCapacity,
        int reservedFreeFrames = 4,
        int maxWarmupPages = int.MaxValue,
        int maxContiguousPagesPerBatch = 16,
        Func<BufferPageKey, bool>? isPageValid = null)
    {
        if (poolCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(poolCapacity), "Pool capacity must be >= 1.");
        }
        if (reservedFreeFrames < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(reservedFreeFrames), "Reserved free frames cannot be negative.");
        }
        if (maxWarmupPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWarmupPages), "Max warmup pages cannot be negative.");
        }
        if (maxContiguousPagesPerBatch < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxContiguousPagesPerBatch), "Max contiguous batch size must be >= 1.");
        }

        int usableBudget = Math.Min(maxWarmupPages, Math.Max(0, poolCapacity - reservedFreeFrames));
        List<MutableEntry> validRanked = new();
        foreach (MutableEntry entry in OrderEntries(_entries.Values))
        {
            if (isPageValid is null || isPageValid(entry.Key))
            {
                validRanked.Add(entry);
            }
        }

        int selectedCount = Math.Min(usableBudget, validRanked.Count);
        int skippedCount = validRanked.Count - selectedCount;
        if (selectedCount == 0)
        {
            return new WarmupExecutionPlan(
                poolCapacity,
                reservedFreeFrames,
                usableBudget,
                0,
                skippedCount,
                Array.Empty<WarmupIoBatch>(),
                Array.Empty<BufferPageKey>());
        }

        List<MutableEntry> selected = validRanked.GetRange(0, selectedCount);
        List<BufferPageKey> orderedPages = selected.Select(static e => e.Key).ToList();

        List<MutableEntry> spatialOrder = selected
            .OrderBy(static e => e.Key.SpaceId)
            .ThenBy(static e => e.Key.PageId.Value)
            .ToList();

        List<(double MaxHeat, int SpaceId, int StartPage, int Count, WarmupPageClass Class, double SumHeat)> rawBatches = new();
        int idx = 0;
        while (idx < spatialOrder.Count)
        {
            MutableEntry first = spatialOrder[idx];
            int spaceId = first.Key.SpaceId;
            int startPage = first.Key.PageId.Value;
            int count = 1;
            WarmupPageClass bestClass = first.PageClass;
            double sumHeat = first.HeatScore;
            double maxHeat = first.HeatScore;

            while (idx + count < spatialOrder.Count && count < maxContiguousPagesPerBatch)
            {
                MutableEntry next = spatialOrder[idx + count];
                if (next.Key.SpaceId != spaceId || next.Key.PageId.Value != startPage + count)
                {
                    break;
                }
                if ((byte)next.PageClass < (byte)bestClass)
                {
                    bestClass = next.PageClass;
                }
                sumHeat += next.HeatScore;
                if (next.HeatScore > maxHeat)
                {
                    maxHeat = next.HeatScore;
                }
                count += 1;
            }

            rawBatches.Add((maxHeat, spaceId, startPage, count, bestClass, sumHeat));
            idx += count;
        }

        List<WarmupIoBatch> finalBatches = rawBatches
            .OrderByDescending(static b => b.MaxHeat)
            .ThenBy(static b => (byte)b.Class)
            .ThenBy(static b => b.SpaceId)
            .ThenBy(static b => b.StartPage)
            .Select((b, batchIdx) => new WarmupIoBatch(batchIdx, b.SpaceId, b.StartPage, b.Count, b.Class, b.SumHeat))
            .ToList();

        return new WarmupExecutionPlan(
            poolCapacity,
            reservedFreeFrames,
            usableBudget,
            selectedCount,
            skippedCount,
            finalBatches,
            orderedPages);
    }

    public void MergeFrom(ColdStartWarmupProfile other, double otherWeight = 1.0)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (otherWeight < 0.0 || double.IsNaN(otherWeight) || double.IsInfinity(otherWeight))
        {
            throw new ArgumentOutOfRangeException(nameof(otherWeight), "Merge weight must be non-negative and finite.");
        }

        IEnumerable<MutableEntry> snapshot = ReferenceEquals(this, other)
            ? other._entries.Values.ToList()
            : other._entries.Values;
        foreach (MutableEntry src in snapshot)
        {
            double scaledHeat = src.HeatScore * otherWeight;
            if (scaledHeat < MinRetainedHeatScore && !_entries.ContainsKey(src.Key))
            {
                continue;
            }

            if (!_entries.TryGetValue(src.Key, out MutableEntry? dest))
            {
                _entries[src.Key] = new MutableEntry
                {
                    Key = src.Key,
                    PageClass = src.PageClass,
                    HeatScore = scaledHeat,
                    AccessCount = src.AccessCount,
                    LastSeenTick = Math.Max(_currentTick, src.LastSeenTick),
                    WasDirtyAtCapture = src.WasDirtyAtCapture
                };
            }
            else
            {
                if ((byte)src.PageClass < (byte)dest.PageClass)
                {
                    dest.PageClass = src.PageClass;
                }
                dest.HeatScore += scaledHeat;
                dest.AccessCount += src.AccessCount;
                dest.LastSeenTick = Math.Max(dest.LastSeenTick, src.LastSeenTick);
                dest.WasDirtyAtCapture = dest.WasDirtyAtCapture || src.WasDirtyAtCapture;
            }
        }

        _currentTick = Math.Max(_currentTick, other._currentTick);
    }

    public WarmupCoverageReport EvaluateCoverage(IReadOnlyCollection<BufferPageKey> actualHotPages, WarmupExecutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(actualHotPages);
        ArgumentNullException.ThrowIfNull(plan);

        HashSet<BufferPageKey> actualSet = actualHotPages.ToHashSet();
        int matched = 0;
        double matchedHeat = 0.0;
        foreach (BufferPageKey key in plan.OrderedPages)
        {
            if (actualSet.Contains(key))
            {
                matched += 1;
                if (_entries.TryGetValue(key, out MutableEntry? e))
                {
                    matchedHeat += e.HeatScore;
                }
            }
        }

        double totalActualHeat = 0.0;
        foreach (BufferPageKey key in actualSet)
        {
            totalActualHeat += _entries.TryGetValue(key, out MutableEntry? e) ? e.HeatScore : 1.0;
        }

        double recall = actualSet.Count == 0 ? 1.0 : (double)matched / actualSet.Count;
        double precision = plan.SelectedPageCount == 0 ? 1.0 : (double)matched / plan.SelectedPageCount;
        double weightedCapture = totalActualHeat <= 0.0 ? 1.0 : Math.Min(1.0, matchedHeat / totalActualHeat);
        return new WarmupCoverageReport(
            plan.SelectedPageCount,
            actualSet.Count,
            matched,
            recall,
            precision,
            weightedCapture);
    }

    public byte[] Serialize()
    {
        List<MutableEntry> ordered = OrderEntries(_entries.Values);
        int payloadSize = BinaryHeaderSize + (ordered.Count * BinaryEntrySize);
        byte[] buffer = new byte[payloadSize + 4];
        Span<byte> span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], BinaryMagic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], BinaryVersion);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..16], _currentTick);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], ordered.Count);

        int offset = BinaryHeaderSize;
        foreach (MutableEntry e in ordered)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), e.Key.SpaceId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 4, 4), e.Key.PageId.Value);
            span[offset + 8] = (byte)e.PageClass;
            span[offset + 9] = e.WasDirtyAtCapture ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 10, 8), BitConverter.DoubleToInt64Bits(e.HeatScore));
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 18, 8), e.AccessCount);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 26, 8), e.LastSeenTick);
            offset += BinaryEntrySize;
        }

        uint checksum = ComputeFnv1a(span[..payloadSize]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(payloadSize, 4), checksum);
        return buffer;
    }

    public static ColdStartWarmupProfile Deserialize(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length < BinaryHeaderSize + 4)
        {
            throw new StrataStorageException("ST3131", "Warmup profile binary payload is truncated.");
        }

        ReadOnlySpan<byte> span = payload.AsSpan();
        int dataLength = payload.Length - 4;
        uint expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(dataLength, 4));
        uint actualChecksum = ComputeFnv1a(span[..dataLength]);
        if (expectedChecksum != actualChecksum)
        {
            throw new StrataStorageException(
                "ST3131",
                $"Warmup profile checksum mismatch (expected 0x{expectedChecksum:X8}, actual 0x{actualChecksum:X8}).");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(span[0..4]);
        int version = BinaryPrimitives.ReadInt32LittleEndian(span[4..8]);
        long currentTick = BinaryPrimitives.ReadInt64LittleEndian(span[8..16]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(span[16..20]);

        if (magic != BinaryMagic || version != BinaryVersion || currentTick < 0 || count < 0)
        {
            throw new StrataStorageException("ST3131", "Invalid warmup profile binary header or unsupported version.");
        }

        long expectedDataLength = BinaryHeaderSize + ((long)count * BinaryEntrySize);
        if (expectedDataLength != dataLength)
        {
            throw new StrataStorageException("ST3131", "Warmup profile entry count does not match payload size.");
        }

        ColdStartWarmupProfile profile = new() { _currentTick = currentTick };
        int offset = BinaryHeaderSize;
        for (int i = 0; i < count; i++)
        {
            int spaceId = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            int pageIdVal = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 4, 4));
            WarmupPageClass pageClass = (WarmupPageClass)span[offset + 8];
            bool wasDirty = span[offset + 9] != 0;
            double heat = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset + 10, 8)));
            long accessCount = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset + 18, 8));
            long lastSeenTick = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset + 26, 8));
            offset += BinaryEntrySize;

            if (spaceId < 0 || pageIdVal < 0 || !Enum.IsDefined(pageClass) || heat < 0.0 || double.IsNaN(heat) || double.IsInfinity(heat) || accessCount < 0 || lastSeenTick < 0)
            {
                throw new StrataStorageException("ST3131", $"Corrupted warmup profile entry at index {i}.");
            }

            BufferPageKey key = new(spaceId, new PageId(pageIdVal));
            profile._entries[key] = new MutableEntry
            {
                Key = key,
                PageClass = pageClass,
                HeatScore = heat,
                AccessCount = accessCount,
                LastSeenTick = lastSeenTick,
                WasDirtyAtCapture = wasDirty
            };
        }

        return profile;
    }

    private static List<MutableEntry> OrderEntries(IEnumerable<MutableEntry> entries)
    {
        return entries
            .OrderByDescending(static e => e.HeatScore)
            .ThenBy(static e => (byte)e.PageClass)
            .ThenByDescending(static e => e.LastSeenTick)
            .ThenBy(static e => e.Key.SpaceId)
            .ThenBy(static e => e.Key.PageId.Value)
            .ToList();
    }

    private static double GetClassWeight(WarmupPageClass pageClass) => pageClass switch
    {
        WarmupPageClass.CatalogRoot => 4.0,
        WarmupPageClass.IndexInternal => 3.0,
        WarmupPageClass.FreeSpaceMap => 2.5,
        WarmupPageClass.IndexLeaf => 2.0,
        WarmupPageClass.HeapHot => 1.2,
        WarmupPageClass.Auxiliary => 1.0,
        _ => 1.0
    };

    private static uint ComputeFnv1a(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= 16777619u;
        }
        return hash;
    }
}
