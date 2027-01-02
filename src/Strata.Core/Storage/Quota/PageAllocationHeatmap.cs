using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace Strata.Core.Storage.Quota;

public enum PageHeatLevel
{
    Cold,
    Warm,
    Hot,
    Critical
}

public readonly record struct HeatmapBucket(
    int BucketIndex,
    int StartPage,
    int EndPage,
    int AllocatedPages,
    int TotalPages,
    long WriteHits,
    long ReadHits,
    double Density,
    PageHeatLevel HeatLevel);

public sealed class PageAllocationHeatmap
{
    private const string DensityRamp = " .:-=+*#%@";

    private readonly Lock _gate = new();
    private readonly int _totalPages;
    private readonly int _pagesPerBucket;
    private readonly int _bucketCount;
    private readonly double _warmThreshold;
    private readonly double _hotThreshold;
    private readonly double _criticalThreshold;
    private readonly bool[] _allocated;
    private readonly int[] _bucketAllocated;
    private readonly long[] _bucketWrites;
    private readonly long[] _bucketReads;
    private int _totalAllocated;

    public int TotalPages => _totalPages;
    public int BucketCount => _bucketCount;

    public PageAllocationHeatmap(
        int totalPages,
        int pagesPerBucket,
        double warmThreshold = 0.5,
        double hotThreshold = 0.8,
        double criticalThreshold = 0.95)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalPages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pagesPerBucket);
        if (warmThreshold <= 0.0 || warmThreshold >= hotThreshold || hotThreshold >= criticalThreshold || criticalThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(warmThreshold), "Heat thresholds must satisfy 0 < warm < hot < critical <= 1.");
        }

        _totalPages = totalPages;
        _pagesPerBucket = pagesPerBucket;
        _bucketCount = (totalPages + pagesPerBucket - 1) / pagesPerBucket;
        _warmThreshold = warmThreshold;
        _hotThreshold = hotThreshold;
        _criticalThreshold = criticalThreshold;
        _allocated = new bool[totalPages];
        _bucketAllocated = new int[_bucketCount];
        _bucketWrites = new long[_bucketCount];
        _bucketReads = new long[_bucketCount];
    }

    public bool RecordAllocation(int pageId)
    {
        ValidatePageId(pageId);
        lock (_gate)
        {
            if (_allocated[pageId])
            {
                return false;
            }

            _allocated[pageId] = true;
            _bucketAllocated[pageId / _pagesPerBucket]++;
            _totalAllocated++;
            return true;
        }
    }

    public bool RecordFree(int pageId)
    {
        ValidatePageId(pageId);
        lock (_gate)
        {
            if (!_allocated[pageId])
            {
                return false;
            }

            _allocated[pageId] = false;
            _bucketAllocated[pageId / _pagesPerBucket]--;
            _totalAllocated--;
            return true;
        }
    }

    public int RecordRangeAllocation(int startPage, int pageCount)
    {
        ValidateRange(startPage, pageCount);
        int changed = 0;
        lock (_gate)
        {
            for (int page = startPage; page < startPage + pageCount; page++)
            {
                if (!_allocated[page])
                {
                    _allocated[page] = true;
                    _bucketAllocated[page / _pagesPerBucket]++;
                    _totalAllocated++;
                    changed++;
                }
            }
        }

        return changed;
    }

    public int RecordRangeFree(int startPage, int pageCount)
    {
        ValidateRange(startPage, pageCount);
        int changed = 0;
        lock (_gate)
        {
            for (int page = startPage; page < startPage + pageCount; page++)
            {
                if (_allocated[page])
                {
                    _allocated[page] = false;
                    _bucketAllocated[page / _pagesPerBucket]--;
                    _totalAllocated--;
                    changed++;
                }
            }
        }

        return changed;
    }

    public void RecordWriteHit(int pageId, long weight = 1)
    {
        ValidatePageId(pageId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);
        lock (_gate)
        {
            _bucketWrites[pageId / _pagesPerBucket] += weight;
        }
    }

    public void RecordReadHit(int pageId, long weight = 1)
    {
        ValidatePageId(pageId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);
        lock (_gate)
        {
            _bucketReads[pageId / _pagesPerBucket] += weight;
        }
    }

    public void DecayHits(double factor)
    {
        if (factor < 0.0 || factor > 1.0 || double.IsNaN(factor))
        {
            throw new ArgumentOutOfRangeException(nameof(factor), "Decay factor must be between 0.0 and 1.0.");
        }

        lock (_gate)
        {
            for (int i = 0; i < _bucketCount; i++)
            {
                _bucketWrites[i] = (long)(_bucketWrites[i] * factor);
                _bucketReads[i] = (long)(_bucketReads[i] * factor);
            }
        }
    }

    public HeatmapBucket GetBucket(int bucketIndex)
    {
        if (bucketIndex < 0 || bucketIndex >= _bucketCount)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketIndex));
        }

        lock (_gate)
        {
            return BuildBucket(bucketIndex);
        }
    }

    public IReadOnlyList<HeatmapBucket> GetAllBuckets()
    {
        lock (_gate)
        {
            var result = new HeatmapBucket[_bucketCount];
            for (int i = 0; i < _bucketCount; i++)
            {
                result[i] = BuildBucket(i);
            }

            return result;
        }
    }

    public IReadOnlyList<HeatmapBucket> GetTopHotBuckets(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_gate)
        {
            return Enumerable.Range(0, _bucketCount)
                .Select(BuildBucket)
                .OrderByDescending(b => b.WriteHits + b.ReadHits)
                .ThenByDescending(b => b.Density)
                .ThenBy(b => b.BucketIndex)
                .Take(count)
                .ToArray();
        }
    }

    public int FindContiguousFreeExtent(int requiredPages)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requiredPages);
        lock (_gate)
        {
            if (requiredPages > _totalPages - _totalAllocated)
            {
                return -1;
            }

            int runStart = -1;
            int runLength = 0;
            for (int page = 0; page < _totalPages; page++)
            {
                if (!_allocated[page])
                {
                    if (runStart < 0)
                    {
                        runStart = page;
                    }

                    runLength++;
                    if (runLength == requiredPages)
                    {
                        return runStart;
                    }
                }
                else
                {
                    runStart = -1;
                    runLength = 0;
                }
            }

            return -1;
        }
    }

    public double GetOverallDensity()
    {
        lock (_gate)
        {
            return (double)_totalAllocated / _totalPages;
        }
    }

    public double GetFragmentationRatio()
    {
        lock (_gate)
        {
            int totalFree = _totalPages - _totalAllocated;
            if (totalFree == 0)
            {
                return 0.0;
            }

            int largestRun = 0;
            int currentRun = 0;
            for (int i = 0; i < _totalPages; i++)
            {
                if (!_allocated[i])
                {
                    currentRun++;
                    if (currentRun > largestRun)
                    {
                        largestRun = currentRun;
                    }
                }
                else
                {
                    currentRun = 0;
                }
            }

            return 1.0 - ((double)largestRun / totalFree);
        }
    }

    public string RenderAsciiHistogram()
    {
        lock (_gate)
        {
            var sb = new StringBuilder(_bucketCount);
            for (int i = 0; i < _bucketCount; i++)
            {
                double density = BuildBucket(i).Density;
                int index = (int)Math.Round(density * (DensityRamp.Length - 1));
                index = Math.Clamp(index, 0, DensityRamp.Length - 1);
                sb.Append(DensityRamp[index]);
            }

            return sb.ToString();
        }
    }

    private HeatmapBucket BuildBucket(int index)
    {
        int start = index * _pagesPerBucket;
        int end = Math.Min(start + _pagesPerBucket, _totalPages) - 1;
        int total = end - start + 1;
        int allocated = _bucketAllocated[index];
        double density = (double)allocated / total;
        PageHeatLevel level = Classify(density);
        return new HeatmapBucket(index, start, end, allocated, total, _bucketWrites[index], _bucketReads[index], density, level);
    }

    private PageHeatLevel Classify(double density)
    {
        if (density >= _criticalThreshold)
        {
            return PageHeatLevel.Critical;
        }

        if (density >= _hotThreshold)
        {
            return PageHeatLevel.Hot;
        }

        if (density >= _warmThreshold)
        {
            return PageHeatLevel.Warm;
        }

        return PageHeatLevel.Cold;
    }

    private void ValidatePageId(int pageId)
    {
        if (pageId < 0 || pageId >= _totalPages)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"Page id {pageId} is outside [0, {_totalPages - 1}].");
        }
    }

    private void ValidateRange(int startPage, int pageCount)
    {
        ValidatePageId(startPage);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageCount);
        if (startPage + pageCount > _totalPages)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount), "Page range exceeds total page count.");
        }
    }
}
