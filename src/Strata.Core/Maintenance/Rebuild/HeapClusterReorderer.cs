using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Rebuild;

public sealed record HeapTuple(long TupleId, long Key, int SizeBytes, bool IsDead = false);

public sealed record HeapPage(
    int PageId,
    IReadOnlyList<HeapTuple> Tuples,
    int UsedBytes,
    int CapacityBytes);

public sealed record ClusterReorderPlan(
    int TotalTuples,
    int LiveTuples,
    int DeadTuplesRemoved,
    int SourcePageCount,
    int TargetPageCount,
    double CorrelationBefore,
    double CorrelationAfter,
    int EstimatedPagesMoved);

public sealed record ClusterReorderResult(
    IReadOnlyList<HeapPage> Pages,
    ClusterReorderPlan Plan,
    IReadOnlyDictionary<long, int> TupleToPageMap);

public sealed class HeapClusterReorderer
{
    private readonly int _pageCapacityBytes;
    private readonly double _fillFactor;

    public HeapClusterReorderer(int pageCapacityBytes = 8192, double fillFactor = 0.9)
    {
        if (pageCapacityBytes < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCapacityBytes), "Page capacity must be at least 64 bytes.");
        }

        if (fillFactor <= 0.1 || fillFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fillFactor), "Fill factor must be in the range (0.1, 1.0].");
        }

        _pageCapacityBytes = pageCapacityBytes;
        _fillFactor = fillFactor;
    }

    public int PageCapacityBytes => _pageCapacityBytes;

    public double FillFactor => _fillFactor;

    public bool NeedsClustering(
        IReadOnlyList<HeapPage> sourcePages,
        double minCorrelationThreshold = 0.85,
        double maxDeadRatioThreshold = 0.25)
    {
        ArgumentNullException.ThrowIfNull(sourcePages);

        if (minCorrelationThreshold is < -1.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCorrelationThreshold));
        }

        if (maxDeadRatioThreshold is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDeadRatioThreshold));
        }

        int totalTuples = 0;
        int deadTuples = 0;
        foreach (HeapPage page in sourcePages)
        {
            foreach (HeapTuple tuple in page.Tuples)
            {
                totalTuples++;
                if (tuple.IsDead)
                {
                    deadTuples++;
                }
            }
        }

        if (totalTuples == 0)
        {
            return false;
        }

        double deadRatio = (double)deadTuples / totalTuples;
        if (deadRatio > maxDeadRatioThreshold)
        {
            return true;
        }

        double correlation = ComputePhysicalCorrelation(sourcePages);
        return correlation < minCorrelationThreshold;
    }

    public ClusterReorderPlan PlanReorder(IReadOnlyList<HeapPage> sourcePages)
    {
        ArgumentNullException.ThrowIfNull(sourcePages);
        ClusterReorderResult result = Reorder(sourcePages);
        return result.Plan;
    }

    public ClusterReorderResult Reorder(IReadOnlyList<HeapPage> sourcePages)
    {
        ArgumentNullException.ThrowIfNull(sourcePages);

        Dictionary<long, int> originalPageByTuple = [];
        List<HeapTuple> liveTuples = [];
        int totalTuples = 0;
        int deadTuples = 0;

        foreach (HeapPage page in sourcePages)
        {
            ArgumentNullException.ThrowIfNull(page);
            foreach (HeapTuple tuple in page.Tuples)
            {
                ArgumentNullException.ThrowIfNull(tuple);
                totalTuples++;

                if (tuple.SizeBytes <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(sourcePages), $"Tuple {tuple.TupleId} has non-positive size.");
                }

                if (tuple.IsDead)
                {
                    deadTuples++;
                    continue;
                }

                if (!originalPageByTuple.TryAdd(tuple.TupleId, page.PageId))
                {
                    throw new InvalidOperationException($"Duplicate live tuple ID detected: {tuple.TupleId}.");
                }

                liveTuples.Add(tuple);
            }
        }

        double correlationBefore = ComputePhysicalCorrelation(sourcePages);
        List<HeapTuple> ordered = liveTuples
            .OrderBy(t => t.Key)
            .ThenBy(t => t.TupleId)
            .ToList();

        List<HeapPage> targetPages = PackTuples(ordered, out Dictionary<long, int> tupleToPageMap);
        int movedCount = 0;
        foreach (KeyValuePair<long, int> pair in tupleToPageMap)
        {
            if (originalPageByTuple.TryGetValue(pair.Key, out int oldPageId) && oldPageId != pair.Value)
            {
                movedCount++;
            }
        }

        double correlationAfter = ComputePhysicalCorrelation(targetPages);
        ClusterReorderPlan plan = new(
            TotalTuples: totalTuples,
            LiveTuples: liveTuples.Count,
            DeadTuplesRemoved: deadTuples,
            SourcePageCount: sourcePages.Count,
            TargetPageCount: targetPages.Count,
            CorrelationBefore: correlationBefore,
            CorrelationAfter: correlationAfter,
            EstimatedPagesMoved: movedCount);

        return new ClusterReorderResult(targetPages, plan, tupleToPageMap);
    }

    public static double ComputePhysicalCorrelation(IReadOnlyList<HeapPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        List<long> keys = [];
        foreach (HeapPage page in pages)
        {
            foreach (HeapTuple tuple in page.Tuples)
            {
                if (!tuple.IsDead)
                {
                    keys.Add(tuple.Key);
                }
            }
        }

        int n = keys.Count;
        if (n < 2)
        {
            return 1.0;
        }

        double[] ranks = ComputeAverageRanks(keys);
        double meanX = (n - 1) / 2.0;
        double meanY = ranks.Average();

        double numerator = 0.0;
        double denomX = 0.0;
        double denomY = 0.0;

        for (int i = 0; i < n; i++)
        {
            double dx = i - meanX;
            double dy = ranks[i] - meanY;
            numerator += dx * dy;
            denomX += dx * dx;
            denomY += dy * dy;
        }

        if (denomX == 0.0 || denomY == 0.0)
        {
            return 1.0;
        }

        return Math.Clamp(numerator / Math.Sqrt(denomX * denomY), -1.0, 1.0);
    }

    private List<HeapPage> PackTuples(IReadOnlyList<HeapTuple> orderedTuples, out Dictionary<long, int> tupleToPageMap)
    {
        List<HeapPage> pages = [];
        tupleToPageMap = [];

        if (orderedTuples.Count == 0)
        {
            return pages;
        }

        int targetCapacity = Math.Max(1, (int)Math.Floor(_pageCapacityBytes * _fillFactor));
        List<HeapTuple> current = [];
        int usedBytes = 0;

        foreach (HeapTuple tuple in orderedTuples)
        {
            if (tuple.SizeBytes > _pageCapacityBytes)
            {
                throw new InvalidOperationException(
                    $"Tuple {tuple.TupleId} ({tuple.SizeBytes} bytes) exceeds page capacity ({_pageCapacityBytes} bytes).");
            }

            if (current.Count > 0 && usedBytes + tuple.SizeBytes > targetCapacity)
            {
                pages.Add(new HeapPage(pages.Count + 1, current, usedBytes, _pageCapacityBytes));
                current = [];
                usedBytes = 0;
            }

            int pageId = pages.Count + 1;
            current.Add(tuple);
            usedBytes += tuple.SizeBytes;
            tupleToPageMap[tuple.TupleId] = pageId;
        }

        if (current.Count > 0)
        {
            pages.Add(new HeapPage(pages.Count + 1, current, usedBytes, _pageCapacityBytes));
        }

        return pages;
    }

    private static double[] ComputeAverageRanks(IReadOnlyList<long> values)
    {
        int n = values.Count;
        int[] indices = Enumerable.Range(0, n)
            .OrderBy(i => values[i])
            .ToArray();

        double[] ranks = new double[n];
        int i = 0;
        while (i < n)
        {
            int j = i;
            while (j + 1 < n && values[indices[j + 1]] == values[indices[i]])
            {
                j++;
            }

            double averageRank = (i + j) / 2.0;
            for (int k = i; k <= j; k++)
            {
                ranks[indices[k]] = averageRank;
            }

            i = j + 1;
        }

        return ranks;
    }
}
