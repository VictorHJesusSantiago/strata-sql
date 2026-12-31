using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Observability.SlowLog;

public sealed record SlowQueryEntry(
    long SequenceId,
    string QueryId,
    string Fingerprint,
    string NormalizedSql,
    string PlanHash,
    double DurationMs,
    long RowsReturned,
    long BytesScanned,
    DateTimeOffset Timestamp,
    string? SessionId = null,
    IReadOnlyDictionary<string, string>? Tags = null);

public sealed record SlowQueryBufferSnapshot(
    int Capacity,
    int Count,
    long TotalRecorded,
    long TotalOverwritten,
    long TotalRejectedBelowThreshold,
    double MinDurationThresholdMs,
    IReadOnlyList<SlowQueryEntry> Entries);

public sealed class SlowQueryRingBuffer
{
    private readonly SlowQueryEntry?[] _entries;
    private readonly Lock _gate = new();
    private int _writeIndex;
    private int _count;
    private long _nextSequenceId = 1;
    private long _totalRecorded;
    private long _totalOverwritten;
    private long _totalRejected;

    public SlowQueryRingBuffer(int capacity, double minDurationThresholdMs = 0.0)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be greater than zero.");
        }

        if (minDurationThresholdMs < 0.0 || !double.IsFinite(minDurationThresholdMs))
        {
            throw new ArgumentOutOfRangeException(nameof(minDurationThresholdMs), "Threshold must be a finite non-negative value.");
        }

        Capacity = capacity;
        MinDurationThresholdMs = minDurationThresholdMs;
        _entries = new SlowQueryEntry?[capacity];
    }

    public int Capacity { get; }

    public double MinDurationThresholdMs { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public long TotalRecorded
    {
        get
        {
            lock (_gate)
            {
                return _totalRecorded;
            }
        }
    }

    public long TotalOverwritten
    {
        get
        {
            lock (_gate)
            {
                return _totalOverwritten;
            }
        }
    }

    public long TotalRejectedBelowThreshold
    {
        get
        {
            lock (_gate)
            {
                return _totalRejected;
            }
        }
    }

    public bool TryRecord(
        string queryId,
        string fingerprint,
        string normalizedSql,
        string planHash,
        double durationMs,
        long rowsReturned,
        long bytesScanned,
        DateTimeOffset timestamp,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedSql);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHash);

        if (durationMs < 0.0 || !double.IsFinite(durationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must be a finite non-negative number.");
        }

        if (rowsReturned < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowsReturned), "Rows returned cannot be negative.");
        }

        if (bytesScanned < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesScanned), "Bytes scanned cannot be negative.");
        }

        Dictionary<string, string>? copiedTags = null;
        if (tags is not null && tags.Count > 0)
        {
            copiedTags = new Dictionary<string, string>(tags, StringComparer.Ordinal);
        }

        lock (_gate)
        {
            if (durationMs < MinDurationThresholdMs)
            {
                _totalRejected++;
                return false;
            }

            if (_count == Capacity)
            {
                _totalOverwritten++;
            }
            else
            {
                _count++;
            }

            var entry = new SlowQueryEntry(
                _nextSequenceId++,
                queryId,
                fingerprint,
                normalizedSql,
                planHash,
                durationMs,
                rowsReturned,
                bytesScanned,
                timestamp,
                sessionId,
                copiedTags);

            _entries[_writeIndex] = entry;
            _writeIndex = (_writeIndex + 1) % Capacity;
            _totalRecorded++;
            return true;
        }
    }

    public IReadOnlyList<SlowQueryEntry> GetLatest(int maxCount)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Maximum count cannot be negative.");
        }

        if (maxCount == 0)
        {
            return Array.Empty<SlowQueryEntry>();
        }

        lock (_gate)
        {
            int take = Math.Min(maxCount, _count);
            var result = new List<SlowQueryEntry>(take);
            for (int i = 0; i < take; i++)
            {
                int index = (_writeIndex - 1 - i + Capacity) % Capacity;
                if (_entries[index] is { } entry)
                {
                    result.Add(entry);
                }
            }

            return result;
        }
    }

    public IReadOnlyList<SlowQueryEntry> GetSince(DateTimeOffset sinceInclusive)
    {
        lock (_gate)
        {
            var result = new List<SlowQueryEntry>();
            int start = (_writeIndex - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                int index = (start + i) % Capacity;
                if (_entries[index] is { } entry && entry.Timestamp >= sinceInclusive)
                {
                    result.Add(entry);
                }
            }

            return result;
        }
    }

    public IReadOnlyList<SlowQueryEntry> GetByFingerprint(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            var result = new List<SlowQueryEntry>();
            for (int i = 0; i < _count; i++)
            {
                int index = (_writeIndex - 1 - i + Capacity) % Capacity;
                if (_entries[index] is { } entry &&
                    string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    result.Add(entry);
                }
            }

            return result;
        }
    }

    public IReadOnlyList<SlowQueryEntry> GetByMinDuration(double minDurationMs)
    {
        if (minDurationMs < 0.0 || !double.IsFinite(minDurationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(minDurationMs), "Duration must be a finite non-negative number.");
        }

        lock (_gate)
        {
            var matches = new List<SlowQueryEntry>();
            for (int i = 0; i < _count; i++)
            {
                int index = (_writeIndex - 1 - i + Capacity) % Capacity;
                if (_entries[index] is { } entry && entry.DurationMs >= minDurationMs)
                {
                    matches.Add(entry);
                }
            }

            return matches.OrderByDescending(e => e.DurationMs).ThenByDescending(e => e.SequenceId).ToList();
        }
    }

    public double ComputePercentileDuration(double percentile)
    {
        if (percentile < 0.0 || percentile > 100.0 || !double.IsFinite(percentile))
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0 and 100.");
        }

        lock (_gate)
        {
            if (_count == 0)
            {
                return 0.0;
            }

            var values = new double[_count];
            int start = (_writeIndex - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                values[i] = _entries[(start + i) % Capacity]!.DurationMs;
            }

            Array.Sort(values);
            if (values.Length == 1)
            {
                return values[0];
            }

            double rank = (percentile / 100.0) * (values.Length - 1);
            int lower = (int)Math.Floor(rank);
            int upper = (int)Math.Ceiling(rank);
            double weight = rank - lower;
            return values[lower] + (values[upper] - values[lower]) * weight;
        }
    }

    public SlowQueryBufferSnapshot CreateSnapshot()
    {
        lock (_gate)
        {
            var items = new List<SlowQueryEntry>(_count);
            int start = (_writeIndex - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                if (_entries[(start + i) % Capacity] is { } entry)
                {
                    items.Add(entry);
                }
            }

            return new SlowQueryBufferSnapshot(
                Capacity,
                _count,
                _totalRecorded,
                _totalOverwritten,
                _totalRejected,
                MinDurationThresholdMs,
                items);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_entries, 0, _entries.Length);
            _writeIndex = 0;
            _count = 0;
            _totalRecorded = 0;
            _totalOverwritten = 0;
            _totalRejected = 0;
        }
    }
}
