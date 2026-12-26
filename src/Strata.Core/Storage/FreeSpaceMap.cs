using System;
using System.Collections.Generic;

namespace Strata.Core.Storage;

public enum FreeSpaceBucket : byte
{
    Full = 0,
    Quarter = 1,
    Half = 2,
    ThreeQuarters = 3,
    Empty = 4
}

public sealed record FreeSpaceSummary(
    int TrackedPages,
    long EstimatedFreeBytes,
    int FullPages,
    int NearlyEmptyPages);

/// <summary>
/// Mapa de espaço livre (FSM) por página para localizar rapidamente páginas com espaço
/// suficiente sem varrer todas as páginas do heap da tabela.
/// </summary>
public sealed class FreeSpaceMap
{
    private readonly Dictionary<int, int> _freeBytesByPage = new();
    private readonly Dictionary<int, FreeSpaceBucket> _bucketByPage = new();

    public int TrackedPageCount => _freeBytesByPage.Count;

    public void UpdatePage(PageId pageId, int freeBytes)
    {
        if (!pageId.IsValid)
        {
            throw new StrataStorageException("ST1101", $"PageId inválido para FSM: {pageId}.");
        }
        int clamped = Math.Clamp(freeBytes, 0, PageManager.PageSize);
        _freeBytesByPage[pageId.Value] = clamped;
        _bucketByPage[pageId.Value] = Classify(clamped);
    }

    public int GetFreeBytes(PageId pageId)
    {
        return _freeBytesByPage.TryGetValue(pageId.Value, out int bytes) ? bytes : 0;
    }

    public FreeSpaceBucket GetBucket(PageId pageId)
    {
        return _bucketByPage.TryGetValue(pageId.Value, out FreeSpaceBucket bucket)
            ? bucket
            : FreeSpaceBucket.Full;
    }

    public PageId FindPageWithFreeSpace(int requiredBytes, IEnumerable<PageId>? candidateOrder = null)
    {
        if (requiredBytes <= 0 || requiredBytes > PageManager.PageSize)
        {
            return PageId.Invalid;
        }

        if (candidateOrder is not null)
        {
            foreach (PageId pid in candidateOrder)
            {
                if (_freeBytesByPage.TryGetValue(pid.Value, out int free) && free >= requiredBytes)
                {
                    return pid;
                }
            }
            return PageId.Invalid;
        }

        int bestPage = -1;
        int bestFree = int.MaxValue;
        foreach (KeyValuePair<int, int> kv in _freeBytesByPage)
        {
            if (kv.Value >= requiredBytes && kv.Value < bestFree)
            {
                bestFree = kv.Value;
                bestPage = kv.Key;
            }
        }
        return bestPage >= 0 ? new PageId(bestPage) : PageId.Invalid;
    }

    public IReadOnlyList<PageId> FindCompactionCandidates(int minFragmentedBytes = 512)
    {
        List<PageId> candidates = new();
        foreach (KeyValuePair<int, int> kv in _freeBytesByPage)
        {
            if (kv.Value >= minFragmentedBytes && kv.Value < PageManager.PageSize - 128)
            {
                candidates.Add(new PageId(kv.Key));
            }
        }
        candidates.Sort((a, b) => a.Value.CompareTo(b.Value));
        return candidates;
    }

    public FreeSpaceSummary Summarize()
    {
        long total = 0;
        int full = 0;
        int empty = 0;
        foreach (KeyValuePair<int, int> kv in _freeBytesByPage)
        {
            total += kv.Value;
            FreeSpaceBucket b = _bucketByPage[kv.Key];
            if (b == FreeSpaceBucket.Full) full += 1;
            if (b is FreeSpaceBucket.ThreeQuarters or FreeSpaceBucket.Empty) empty += 1;
        }
        return new FreeSpaceSummary(_freeBytesByPage.Count, total, full, empty);
    }

    public static FreeSpaceBucket Classify(int freeBytes)
    {
        double ratio = (double)Math.Clamp(freeBytes, 0, PageManager.PageSize) / PageManager.PageSize;
        if (ratio < 0.10) return FreeSpaceBucket.Full;
        if (ratio < 0.35) return FreeSpaceBucket.Quarter;
        if (ratio < 0.65) return FreeSpaceBucket.Half;
        if (ratio < 0.90) return FreeSpaceBucket.ThreeQuarters;
        return FreeSpaceBucket.Empty;
    }
}
