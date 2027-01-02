using System;
using System.Collections.Generic;

namespace Strata.Core.TimeSeries.Compression;

/// <summary>
/// Represents a single numeric time-series observation.
/// </summary>
public readonly record struct TimeSeriesSample(long Timestamp, double Value);

/// <summary>
/// Configuration parameters for swinging-door deadband compression.
/// </summary>
public sealed record SwingCompressionOptions(
    double Deviation,
    long MaxIntervalTicks,
    double? MinValue = null,
    double? MaxValue = null);

/// <summary>
/// Implements Swinging Door Trending (SDT) deadband compression for time-series streams.
/// </summary>
public sealed class DeadbandSwingCompressor
{
    private readonly SwingCompressionOptions _options;
    private TimeSeriesSample _anchor;
    private TimeSeriesSample _lastSample;
    private double _upperSlope;
    private double _lowerSlope;
    private bool _hasAnchor;
    private bool _hasPending;

    public DeadbandSwingCompressor(SwingCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.Deviation) || options.Deviation < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Deviation must be a finite non-negative number.");
        }

        if (options.MaxIntervalTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxIntervalTicks must be strictly positive.");
        }

        if (options.MinValue.HasValue && options.MaxValue.HasValue && options.MinValue.Value > options.MaxValue.Value)
        {
            throw new ArgumentException("MinValue cannot exceed MaxValue.", nameof(options));
        }

        _options = options;
        Reset();
    }

    /// <summary>
    /// Resets the internal streaming state so a new time series can be compressed.
    /// </summary>
    public void Reset()
    {
        _anchor = default;
        _lastSample = default;
        _upperSlope = double.PositiveInfinity;
        _lowerSlope = double.NegativeInfinity;
        _hasAnchor = false;
        _hasPending = false;
    }

    /// <summary>
    /// Compresses a full batch of time-series samples and returns the retained pivot points.
    /// </summary>
    public TimeSeriesSample[] Compress(IReadOnlyList<TimeSeriesSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        Reset();

        if (samples.Count == 0)
        {
            return Array.Empty<TimeSeriesSample>();
        }

        var emitted = new List<TimeSeriesSample>(Math.Max(2, samples.Count / 2));
        for (int i = 0; i < samples.Count; i++)
        {
            if (Push(samples[i], out TimeSeriesSample retained))
            {
                emitted.Add(retained);
            }
        }

        if (Flush(out TimeSeriesSample finalPoint))
        {
            emitted.Add(finalPoint);
        }

        return emitted.ToArray();
    }

    /// <summary>
    /// Feeds a single sample into the swinging-door compressor and optionally emits a retained point.
    /// </summary>
    public bool Push(TimeSeriesSample sample, out TimeSeriesSample emitted)
    {
        ValidateSample(sample);
        emitted = default;

        if (!_hasAnchor)
        {
            _anchor = sample;
            _lastSample = sample;
            _upperSlope = double.PositiveInfinity;
            _lowerSlope = double.NegativeInfinity;
            _hasAnchor = true;
            _hasPending = false;
            emitted = sample;
            return true;
        }

        if (sample.Timestamp < _lastSample.Timestamp)
        {
            throw new ArgumentException(
                $"Sample timestamps must be non-decreasing ({sample.Timestamp} < {_lastSample.Timestamp}).",
                nameof(sample));
        }

        long deltaFromAnchor = sample.Timestamp - _anchor.Timestamp;
        if (deltaFromAnchor == 0)
        {
            _lastSample = sample;
            _hasPending = true;
            return false;
        }

        if (deltaFromAnchor >= _options.MaxIntervalTicks)
        {
            emitted = sample;
            ResetToAnchor(sample);
            return true;
        }

        double candidateUpper = (sample.Value + _options.Deviation - _anchor.Value) / deltaFromAnchor;
        double candidateLower = (sample.Value - _options.Deviation - _anchor.Value) / deltaFromAnchor;
        double chordSlope = (sample.Value - _anchor.Value) / deltaFromAnchor;

        double nextUpper = Math.Min(_upperSlope, candidateUpper);
        double nextLower = Math.Max(_lowerSlope, candidateLower);

        if (nextLower > nextUpper || chordSlope < _lowerSlope || chordSlope > _upperSlope)
        {
            emitted = _hasPending ? _lastSample : sample;
            ResetToAnchor(emitted);

            if (sample.Timestamp > _anchor.Timestamp)
            {
                long reDelta = sample.Timestamp - _anchor.Timestamp;
                _upperSlope = (sample.Value + _options.Deviation - _anchor.Value) / reDelta;
                _lowerSlope = (sample.Value - _options.Deviation - _anchor.Value) / reDelta;
                _lastSample = sample;
                _hasPending = true;
            }

            return true;
        }

        _upperSlope = nextUpper;
        _lowerSlope = nextLower;
        _lastSample = sample;
        _hasPending = true;
        return false;
    }

    /// <summary>
    /// Flushes the final buffered sample if it has not yet been emitted.
    /// </summary>
    public bool Flush(out TimeSeriesSample emitted)
    {
        if (_hasAnchor && _hasPending)
        {
            emitted = _lastSample;
            ResetToAnchor(_lastSample);
            return true;
        }

        emitted = default;
        return false;
    }

    /// <summary>
    /// Reconstructs values at the requested timestamps via linear interpolation over compressed pivots.
    /// </summary>
    public static double[] DecompressLinear(
        IReadOnlyList<TimeSeriesSample> compressed,
        IReadOnlyList<long> targetTimestamps)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        ArgumentNullException.ThrowIfNull(targetTimestamps);

        if (compressed.Count == 0 && targetTimestamps.Count > 0)
        {
            throw new ArgumentException("Cannot interpolate from an empty compressed series.", nameof(compressed));
        }

        double[] results = new double[targetTimestamps.Count];
        int pivotIndex = 0;

        for (int i = 0; i < targetTimestamps.Count; i++)
        {
            long t = targetTimestamps[i];
            if (t <= compressed[0].Timestamp)
            {
                results[i] = compressed[0].Value;
                continue;
            }

            int lastIdx = compressed.Count - 1;
            if (t >= compressed[lastIdx].Timestamp)
            {
                results[i] = compressed[lastIdx].Value;
                continue;
            }

            while (pivotIndex < lastIdx - 1 && compressed[pivotIndex + 1].Timestamp < t)
            {
                pivotIndex++;
            }

            TimeSeriesSample left = compressed[pivotIndex];
            TimeSeriesSample right = compressed[pivotIndex + 1];
            double span = right.Timestamp - left.Timestamp;
            if (span <= 0.0)
            {
                results[i] = right.Value;
                continue;
            }

            double ratio = (t - left.Timestamp) / span;
            results[i] = left.Value + ratio * (right.Value - left.Value);
        }

        return results;
    }

    /// <summary>
    /// Computes the maximum absolute vertical error between original samples and the compressed representation.
    /// </summary>
    public static double ComputeMaxError(
        IReadOnlyList<TimeSeriesSample> original,
        IReadOnlyList<TimeSeriesSample> compressed)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(compressed);

        if (original.Count == 0)
        {
            return 0.0;
        }

        long[] timestamps = new long[original.Count];
        for (int i = 0; i < original.Count; i++)
        {
            timestamps[i] = original[i].Timestamp;
        }

        double[] reconstructed = DecompressLinear(compressed, timestamps);
        double maxError = 0.0;
        for (int i = 0; i < original.Count; i++)
        {
            double error = Math.Abs(original[i].Value - reconstructed[i]);
            if (error > maxError)
            {
                maxError = error;
            }
        }

        return maxError;
    }

    private void ResetToAnchor(TimeSeriesSample newAnchor)
    {
        _anchor = newAnchor;
        _lastSample = newAnchor;
        _upperSlope = double.PositiveInfinity;
        _lowerSlope = double.NegativeInfinity;
        _hasPending = false;
    }

    private void ValidateSample(TimeSeriesSample sample)
    {
        if (!double.IsFinite(sample.Value))
        {
            throw new ArgumentException("Sample value must be finite.", nameof(sample));
        }

        if (_options.MinValue.HasValue && sample.Value < _options.MinValue.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sample),
                $"Sample value {sample.Value} is below configured minimum {_options.MinValue.Value}.");
        }

        if (_options.MaxValue.HasValue && sample.Value > _options.MaxValue.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sample),
                $"Sample value {sample.Value} exceeds configured maximum {_options.MaxValue.Value}.");
        }
    }
}
