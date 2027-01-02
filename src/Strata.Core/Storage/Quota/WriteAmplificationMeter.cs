using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Storage.Quota;

public enum WriteCategory
{
    LogicalPayload,
    WalAppend,
    PageFlush,
    Compaction,
    IndexUpdate,
    Metadata
}

public readonly record struct WriteSample(
    DateTimeOffset TimestampUtc,
    WriteCategory Category,
    long Bytes);

public readonly record struct WriteAmplificationReport(
    long LogicalBytes,
    long PhysicalBytes,
    double AmplificationFactor,
    double WindowSeconds,
    IReadOnlyDictionary<WriteCategory, long> BreakdownByCategory);

public sealed class WriteAmplificationMeter
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _rollingWindow;
    private readonly int _maxSamples;
    private readonly Queue<WriteSample> _samples = new();
    private readonly Dictionary<WriteCategory, long> _windowByCategory = new();
    private readonly Dictionary<WriteCategory, long> _cumulativeByCategory = new();
    private long _windowLogicalBytes;
    private long _windowPhysicalBytes;
    private long _cumulativeLogicalBytes;
    private long _cumulativePhysicalBytes;

    public TimeSpan RollingWindow => _rollingWindow;
    public int MaxSamples => _maxSamples;

    public WriteAmplificationMeter(TimeSpan rollingWindow, int maxSamples = 10_000)
    {
        if (rollingWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(rollingWindow), "Rolling window must be positive.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSamples);
        _rollingWindow = rollingWindow;
        _maxSamples = maxSamples;
    }

    public int SampleCount
    {
        get
        {
            lock (_gate)
            {
                return _samples.Count;
            }
        }
    }

    public void RecordWrite(WriteCategory category, long bytes, DateTimeOffset timestampUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            EnqueueSample(new WriteSample(timestampUtc, category, bytes));
            PruneExpiredLocked(timestampUtc);
        }
    }

    public void RecordLogicalAndPhysical(
        long logicalBytes,
        long physicalBytes,
        DateTimeOffset timestampUtc,
        WriteCategory physicalCategory = WriteCategory.PageFlush)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(logicalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(physicalBytes);
        if (physicalCategory == WriteCategory.LogicalPayload)
        {
            throw new ArgumentException("Physical category cannot be LogicalPayload.", nameof(physicalCategory));
        }

        lock (_gate)
        {
            EnqueueSample(new WriteSample(timestampUtc, WriteCategory.LogicalPayload, logicalBytes));
            EnqueueSample(new WriteSample(timestampUtc, physicalCategory, physicalBytes));
            PruneExpiredLocked(timestampUtc);
        }
    }

    public WriteAmplificationReport ComputeReport(DateTimeOffset asOfUtc)
    {
        lock (_gate)
        {
            PruneExpiredLocked(asOfUtc);
            double factor = ComputeFactor(_windowLogicalBytes, _windowPhysicalBytes);
            var copy = new Dictionary<WriteCategory, long>(_windowByCategory);
            return new WriteAmplificationReport(
                _windowLogicalBytes,
                _windowPhysicalBytes,
                factor,
                _rollingWindow.TotalSeconds,
                copy);
        }
    }

    public WriteAmplificationReport ComputeCumulativeReport()
    {
        lock (_gate)
        {
            double factor = ComputeFactor(_cumulativeLogicalBytes, _cumulativePhysicalBytes);
            var copy = new Dictionary<WriteCategory, long>(_cumulativeByCategory);
            return new WriteAmplificationReport(
                _cumulativeLogicalBytes,
                _cumulativePhysicalBytes,
                factor,
                0.0,
                copy);
        }
    }

    public double GetCategoryShare(WriteCategory category, DateTimeOffset asOfUtc)
    {
        if (category == WriteCategory.LogicalPayload)
        {
            throw new ArgumentException("Category share applies to physical write categories.", nameof(category));
        }

        lock (_gate)
        {
            PruneExpiredLocked(asOfUtc);
            if (_windowPhysicalBytes == 0)
            {
                return 0.0;
            }

            _windowByCategory.TryGetValue(category, out long categoryBytes);
            return (double)categoryBytes / _windowPhysicalBytes;
        }
    }

    public bool IsThresholdExceeded(double maxAllowedFactor, DateTimeOffset asOfUtc)
    {
        if (maxAllowedFactor < 0.0 || double.IsNaN(maxAllowedFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(maxAllowedFactor), "Factor threshold must be non-negative.");
        }

        WriteAmplificationReport report = ComputeReport(asOfUtc);
        return report.AmplificationFactor > maxAllowedFactor;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _samples.Clear();
            _windowByCategory.Clear();
            _cumulativeByCategory.Clear();
            _windowLogicalBytes = 0;
            _windowPhysicalBytes = 0;
            _cumulativeLogicalBytes = 0;
            _cumulativePhysicalBytes = 0;
        }
    }

    private void EnqueueSample(WriteSample sample)
    {
        _samples.Enqueue(sample);
        AddToCounters(_windowByCategory, sample, ref _windowLogicalBytes, ref _windowPhysicalBytes);
        AddToCounters(_cumulativeByCategory, sample, ref _cumulativeLogicalBytes, ref _cumulativePhysicalBytes);

        while (_samples.Count > _maxSamples)
        {
            RemoveOldestFromWindow();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset asOfUtc)
    {
        DateTimeOffset cutoff = asOfUtc.Subtract(_rollingWindow);
        while (_samples.Count > 0 && _samples.Peek().TimestampUtc < cutoff)
        {
            RemoveOldestFromWindow();
        }
    }

    private void RemoveOldestFromWindow()
    {
        WriteSample oldest = _samples.Dequeue();
        if (oldest.Category == WriteCategory.LogicalPayload)
        {
            _windowLogicalBytes -= oldest.Bytes;
        }
        else
        {
            _windowPhysicalBytes -= oldest.Bytes;
        }

        if (_windowByCategory.TryGetValue(oldest.Category, out long current))
        {
            long updated = current - oldest.Bytes;
            if (updated <= 0)
            {
                _windowByCategory.Remove(oldest.Category);
            }
            else
            {
                _windowByCategory[oldest.Category] = updated;
            }
        }
    }

    private static void AddToCounters(
        Dictionary<WriteCategory, long> byCategory,
        WriteSample sample,
        ref long logicalTotal,
        ref long physicalTotal)
    {
        if (sample.Category == WriteCategory.LogicalPayload)
        {
            logicalTotal += sample.Bytes;
        }
        else
        {
            physicalTotal += sample.Bytes;
        }

        byCategory[sample.Category] = byCategory.GetValueOrDefault(sample.Category) + sample.Bytes;
    }

    private static double ComputeFactor(long logicalBytes, long physicalBytes)
    {
        if (logicalBytes == 0)
        {
            return physicalBytes == 0 ? 0.0 : double.PositiveInfinity;
        }

        return (double)physicalBytes / logicalBytes;
    }
}
