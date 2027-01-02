using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Storage;

public enum DuplicateTimestampPolicy
{
    KeepFirst,
    KeepLast,
    RejectDuplicate
}

public sealed record BufferedWriteResult(
    bool Accepted,
    bool ReplacedExisting,
    bool RejectedAsTooLate,
    string Reason);

public sealed record FlushBatch(
    string SeriesKey,
    IReadOnlyList<TimeSeriesSample> Samples,
    long HighWatermarkTicks);

public sealed class OutOfOrderWriteBuffer
{
    private readonly int _maxBufferPerSeries;
    private readonly long _maxLatenessTicks;
    private readonly DuplicateTimestampPolicy _duplicatePolicy;
    private readonly object _gate = new object();
    private readonly Dictionary<string, SeriesBufferState> _buffers =
        new Dictionary<string, SeriesBufferState>(StringComparer.Ordinal);

    public OutOfOrderWriteBuffer(
        int maxBufferPerSeries,
        long maxLatenessTicks,
        DuplicateTimestampPolicy duplicatePolicy = DuplicateTimestampPolicy.KeepLast)
    {
        if (maxBufferPerSeries <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBufferPerSeries),
                maxBufferPerSeries,
                "Maximum buffer capacity per series must be positive.");
        }

        if (maxLatenessTicks < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLatenessTicks),
                maxLatenessTicks,
                "Maximum lateness ticks cannot be negative.");
        }

        _maxBufferPerSeries = maxBufferPerSeries;
        _maxLatenessTicks = maxLatenessTicks;
        _duplicatePolicy = duplicatePolicy;
    }

    public int MaxBufferPerSeries => _maxBufferPerSeries;
    public long MaxLatenessTicks => _maxLatenessTicks;
    public DuplicateTimestampPolicy DuplicatePolicy => _duplicatePolicy;

    public long TotalAccepted { get; private set; }
    public long TotalReplaced { get; private set; }
    public long TotalRejectedLate { get; private set; }

    public int TotalBufferedCount
    {
        get
        {
            lock (_gate)
            {
                return _buffers.Values.Sum(state => state.SamplesByTimestamp.Count);
            }
        }
    }

    public BufferedWriteResult Write(string seriesKey, long timestampTicks, double value)
    {
        ValidateSeriesKey(seriesKey);
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Sample value must be finite.");
        }

        lock (_gate)
        {
            if (!_buffers.TryGetValue(seriesKey, out SeriesBufferState? state))
            {
                state = new SeriesBufferState();
                _buffers[seriesKey] = state;
            }

            if (state.HasWatermark && timestampTicks < state.HighWatermarkTicks - _maxLatenessTicks)
            {
                TotalRejectedLate += 1;
                return new BufferedWriteResult(
                    Accepted: false,
                    ReplacedExisting: false,
                    RejectedAsTooLate: true,
                    Reason: $"Timestamp {timestampTicks} exceeds allowed lateness behind watermark {state.HighWatermarkTicks}.");
            }

            if (state.SamplesByTimestamp.ContainsKey(timestampTicks))
            {
                switch (_duplicatePolicy)
                {
                    case DuplicateTimestampPolicy.KeepFirst:
                        return new BufferedWriteResult(
                            Accepted: false,
                            ReplacedExisting: false,
                            RejectedAsTooLate: false,
                            Reason: "Duplicate timestamp ignored under KeepFirst policy.");
                    case DuplicateTimestampPolicy.KeepLast:
                        state.SamplesByTimestamp[timestampTicks] = value;
                        TotalReplaced += 1;
                        return new BufferedWriteResult(
                            Accepted: true,
                            ReplacedExisting: true,
                            RejectedAsTooLate: false,
                            Reason: "Duplicate timestamp replaced under KeepLast policy.");
                    case DuplicateTimestampPolicy.RejectDuplicate:
                        throw new InvalidOperationException(
                            $"Duplicate timestamp {timestampTicks} rejected for series '{seriesKey}'.");
                    default:
                        throw new InvalidOperationException($"Unsupported duplicate policy '{_duplicatePolicy}'.");
                }
            }

            if (state.SamplesByTimestamp.Count >= _maxBufferPerSeries)
            {
                throw new InvalidOperationException(
                    $"Buffer capacity {_maxBufferPerSeries} exceeded for series '{seriesKey}'.");
            }

            state.SamplesByTimestamp[timestampTicks] = value;
            if (!state.HasWatermark || timestampTicks > state.HighWatermarkTicks)
            {
                state.HighWatermarkTicks = timestampTicks;
                state.HasWatermark = true;
            }

            TotalAccepted += 1;
            return new BufferedWriteResult(
                Accepted: true,
                ReplacedExisting: false,
                RejectedAsTooLate: false,
                Reason: "Accepted.");
        }
    }

    public FlushBatch DrainReady(string seriesKey)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (!_buffers.TryGetValue(seriesKey, out SeriesBufferState? state) || !state.HasWatermark)
            {
                return new FlushBatch(seriesKey, Array.Empty<TimeSeriesSample>(), 0);
            }

            long cutoff = state.HighWatermarkTicks - _maxLatenessTicks;
            List<long> keysToRemove = new List<long>();
            List<TimeSeriesSample> drained = new List<TimeSeriesSample>();

            foreach (KeyValuePair<long, double> pair in state.SamplesByTimestamp)
            {
                if (pair.Key > cutoff)
                {
                    break;
                }

                keysToRemove.Add(pair.Key);
                drained.Add(new TimeSeriesSample(pair.Key, pair.Value));
            }

            foreach (long key in keysToRemove)
            {
                state.SamplesByTimestamp.Remove(key);
            }

            return new FlushBatch(seriesKey, drained, state.HighWatermarkTicks);
        }
    }

    public FlushBatch FlushAll(string seriesKey)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (!_buffers.TryGetValue(seriesKey, out SeriesBufferState? state))
            {
                return new FlushBatch(seriesKey, Array.Empty<TimeSeriesSample>(), 0);
            }

            List<TimeSeriesSample> drained = state.SamplesByTimestamp
                .Select(pair => new TimeSeriesSample(pair.Key, pair.Value))
                .ToList();
            state.SamplesByTimestamp.Clear();
            return new FlushBatch(seriesKey, drained, state.HighWatermarkTicks);
        }
    }

    public IReadOnlyList<FlushBatch> FlushAllSeries()
    {
        lock (_gate)
        {
            List<FlushBatch> batches = new List<FlushBatch>();
            foreach (string key in _buffers.Keys.OrderBy(item => item, StringComparer.Ordinal))
            {
                SeriesBufferState state = _buffers[key];
                if (state.SamplesByTimestamp.Count == 0)
                {
                    continue;
                }

                List<TimeSeriesSample> drained = state.SamplesByTimestamp
                    .Select(pair => new TimeSeriesSample(pair.Key, pair.Value))
                    .ToList();
                state.SamplesByTimestamp.Clear();
                batches.Add(new FlushBatch(key, drained, state.HighWatermarkTicks));
            }

            return batches;
        }
    }

    public int GetBufferedCount(string seriesKey)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            return _buffers.TryGetValue(seriesKey, out SeriesBufferState? state)
                ? state.SamplesByTimestamp.Count
                : 0;
        }
    }

    public bool TryGetHighWatermark(string seriesKey, out long watermarkTicks)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (_buffers.TryGetValue(seriesKey, out SeriesBufferState? state) && state.HasWatermark)
            {
                watermarkTicks = state.HighWatermarkTicks;
                return true;
            }

            watermarkTicks = 0;
            return false;
        }
    }

    public void Clear(string seriesKey)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            _buffers.Remove(seriesKey);
        }
    }

    private static void ValidateSeriesKey(string seriesKey)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }
    }

    private sealed class SeriesBufferState
    {
        public SortedDictionary<long, double> SamplesByTimestamp { get; } = new SortedDictionary<long, double>();
        public long HighWatermarkTicks { get; set; }
        public bool HasWatermark { get; set; }
    }
}
