using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.TimeSeries.Rollups;

public readonly record struct DirtyTimeRange(DateTimeOffset Start, DateTimeOffset End)
{
    public bool OverlapsOrTouches(DirtyTimeRange other)
    {
        return Start <= other.End && other.Start <= End;
    }

    public DirtyTimeRange Merge(DirtyTimeRange other)
    {
        DateTimeOffset minStart = Start < other.Start ? Start : other.Start;
        DateTimeOffset maxEnd = End > other.End ? End : other.End;
        return new DirtyTimeRange(minStart, maxEnd);
    }

    public bool Contains(DateTimeOffset timestamp)
    {
        return timestamp >= Start && timestamp < End;
    }
}

public sealed record WatermarkSnapshot(
    string RollupName,
    DateTimeOffset? HighWatermark,
    DateTimeOffset? LastMaterializedAt,
    IReadOnlyList<DirtyTimeRange> DirtyRanges,
    long MaterializedBucketsTotal);

public sealed class IncrementalWatermarkTracker
{
    private readonly string _rollupName;
    private readonly TimeSpan _bucketInterval;
    private readonly List<DirtyTimeRange> _dirtyRanges = new List<DirtyTimeRange>();
    private DateTimeOffset? _highWatermark;
    private DateTimeOffset? _lastMaterializedAt;
    private long _materializedBucketsTotal;

    public string RollupName => _rollupName;
    public TimeSpan BucketInterval => _bucketInterval;
    public DateTimeOffset? HighWatermark => _highWatermark;
    public DateTimeOffset? LastMaterializedAt => _lastMaterializedAt;
    public long MaterializedBucketsTotal => _materializedBucketsTotal;
    public IReadOnlyList<DirtyTimeRange> DirtyRanges => _dirtyRanges;

    public IncrementalWatermarkTracker(string rollupName, TimeSpan bucketInterval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rollupName);
        if (bucketInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketInterval), "Bucket interval must be positive.");
        }

        _rollupName = rollupName.Trim();
        _bucketInterval = bucketInterval;
    }

    public void AdvanceWatermark(DateTimeOffset newWatermark, DateTimeOffset materializedAt, long bucketsProcessed)
    {
        if (bucketsProcessed < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketsProcessed), "Buckets processed cannot be negative.");
        }

        DateTimeOffset aligned = AlignDown(newWatermark);
        if (_highWatermark.HasValue && aligned < _highWatermark.Value)
        {
            throw new InvalidOperationException(
                $"Cannot move watermark backward from {_highWatermark.Value:O} to {aligned:O}.");
        }

        _highWatermark = aligned;
        _lastMaterializedAt = materializedAt.ToUniversalTime();
        _materializedBucketsTotal += bucketsProcessed;
    }

    public bool RecordLateData(DateTimeOffset eventTimestamp)
    {
        DateTimeOffset bucketStart = AlignDown(eventTimestamp);
        DateTimeOffset bucketEnd = bucketStart.Add(_bucketInterval);
        if (!_highWatermark.HasValue || bucketStart >= _highWatermark.Value)
        {
            return false;
        }

        InvalidateRange(bucketStart, bucketEnd);
        return true;
    }

    public void InvalidateRange(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
        {
            throw new ArgumentException("Range end must be greater than range start.", nameof(end));
        }

        DateTimeOffset alignedStart = AlignDown(start);
        DateTimeOffset alignedEnd = AlignDown(end);
        if (end > alignedEnd)
        {
            alignedEnd = alignedEnd.Add(_bucketInterval);
        }

        _dirtyRanges.Add(new DirtyTimeRange(alignedStart, alignedEnd));
        CoalesceDirtyRanges();
    }

    public DirtyTimeRange? PeekNextDirtyRange()
    {
        return _dirtyRanges.Count == 0 ? null : _dirtyRanges[0];
    }

    public bool MarkDirtyRangeResolved(DirtyTimeRange resolved)
    {
        bool changed = false;
        List<DirtyTimeRange> updated = new List<DirtyTimeRange>();
        for (int i = 0; i < _dirtyRanges.Count; i++)
        {
            DirtyTimeRange current = _dirtyRanges[i];
            if (resolved.End <= current.Start || resolved.Start >= current.End)
            {
                updated.Add(current);
                continue;
            }

            changed = true;
            if (current.Start < resolved.Start)
            {
                updated.Add(new DirtyTimeRange(current.Start, resolved.Start));
            }

            if (current.End > resolved.End)
            {
                updated.Add(new DirtyTimeRange(resolved.End, current.End));
            }
        }

        if (changed)
        {
            _dirtyRanges.Clear();
            _dirtyRanges.AddRange(updated);
            CoalesceDirtyRanges();
        }
        return changed;
    }

    public DirtyTimeRange? ComputeIncrementalWindow(DateTimeOffset safeCutoff, int maxBucketsPerRun)
    {
        if (maxBucketsPerRun <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBucketsPerRun), "Max buckets per run must be positive.");
        }

        DateTimeOffset alignedCutoff = AlignDown(safeCutoff);
        if (!_highWatermark.HasValue)
        {
            DateTimeOffset initialStart = alignedCutoff.AddTicks(-_bucketInterval.Ticks * maxBucketsPerRun);
            return new DirtyTimeRange(initialStart, alignedCutoff);
        }

        if (alignedCutoff <= _highWatermark.Value)
        {
            return null;
        }

        DateTimeOffset start = _highWatermark.Value;
        long availableBuckets = (alignedCutoff.UtcTicks - start.UtcTicks) / _bucketInterval.Ticks;
        long takeBuckets = Math.Min(availableBuckets, maxBucketsPerRun);
        return new DirtyTimeRange(start, start.AddTicks(_bucketInterval.Ticks * takeBuckets));
    }

    public WatermarkSnapshot CreateSnapshot()
    {
        return new WatermarkSnapshot(
            _rollupName,
            _highWatermark,
            _lastMaterializedAt,
            _dirtyRanges.ToArray(),
            _materializedBucketsTotal);
    }

    public void RestoreSnapshot(WatermarkSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!string.Equals(snapshot.RollupName, _rollupName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Snapshot rollup '{snapshot.RollupName}' does not match '{_rollupName}'.", nameof(snapshot));
        }

        _highWatermark = snapshot.HighWatermark;
        _lastMaterializedAt = snapshot.LastMaterializedAt;
        _materializedBucketsTotal = snapshot.MaterializedBucketsTotal;
        _dirtyRanges.Clear();
        _dirtyRanges.AddRange(snapshot.DirtyRanges);
        CoalesceDirtyRanges();
    }

    public string SerializeState()
    {
        string wm = _highWatermark.HasValue ? _highWatermark.Value.ToString("O", CultureInfo.InvariantCulture) : "NONE";
        string last = _lastMaterializedAt.HasValue ? _lastMaterializedAt.Value.ToString("O", CultureInfo.InvariantCulture) : "NONE";
        string dirty = string.Join(";", _dirtyRanges.Select(r =>
            $"{r.Start.ToString("O", CultureInfo.InvariantCulture)}|{r.End.ToString("O", CultureInfo.InvariantCulture)}"));
        return $"{_rollupName}\t{wm}\t{last}\t{_materializedBucketsTotal.ToString(CultureInfo.InvariantCulture)}\t{dirty}";
    }

    private DateTimeOffset AlignDown(DateTimeOffset timestamp)
    {
        long intervalTicks = _bucketInterval.Ticks;
        long utcTicks = timestamp.UtcTicks;
        long aligned = utcTicks - (utcTicks % intervalTicks);
        return new DateTimeOffset(aligned < 0 ? 0 : aligned, TimeSpan.Zero);
    }

    private void CoalesceDirtyRanges()
    {
        if (_dirtyRanges.Count <= 1)
        {
            return;
        }

        _dirtyRanges.Sort((a, b) => a.Start.CompareTo(b.Start));
        List<DirtyTimeRange> merged = new List<DirtyTimeRange> { _dirtyRanges[0] };
        for (int i = 1; i < _dirtyRanges.Count; i++)
        {
            DirtyTimeRange current = _dirtyRanges[i];
            DirtyTimeRange last = merged[merged.Count - 1];
            if (last.OverlapsOrTouches(current))
            {
                merged[merged.Count - 1] = last.Merge(current);
            }
            else
            {
                merged.Add(current);
            }
        }

        _dirtyRanges.Clear();
        _dirtyRanges.AddRange(merged);
    }
}
