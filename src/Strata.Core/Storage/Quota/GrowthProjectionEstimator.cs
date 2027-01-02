using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Storage.Quota;

public readonly record struct StorageUsagePoint(DateTimeOffset TimestampUtc, long UsedBytes);

public enum GrowthTrend
{
    Unknown,
    Shrinking,
    Flat,
    Linear,
    Accelerating
}

public readonly record struct GrowthProjection(
    double BytesPerSecond,
    double BytesPerDay,
    double RSquared,
    GrowthTrend Trend,
    DateTimeOffset? EstimatedExhaustionUtc,
    TimeSpan? TimeToExhaustion,
    long ProjectedBytesAtHorizon);

public sealed class GrowthProjectionEstimator
{
    private const double SecondsPerDay = 86_400.0;
    private const double FlatSlopeEpsilon = 1e-6;

    private readonly Lock _gate = new();
    private readonly int _maxHistoryPoints;
    private readonly double _accelerationThreshold;
    private readonly List<StorageUsagePoint> _observations = new();

    public GrowthProjectionEstimator(int maxHistoryPoints = 512, double accelerationThreshold = 1.25)
    {
        if (maxHistoryPoints < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryPoints), "At least 2 history points are required.");
        }

        if (accelerationThreshold <= 1.0 || double.IsNaN(accelerationThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(accelerationThreshold), "Acceleration threshold must be greater than 1.0.");
        }

        _maxHistoryPoints = maxHistoryPoints;
        _accelerationThreshold = accelerationThreshold;
    }

    public int ObservationCount
    {
        get
        {
            lock (_gate)
            {
                return _observations.Count;
            }
        }
    }

    public void AddObservation(DateTimeOffset timestampUtc, long usedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usedBytes);
        lock (_gate)
        {
            if (_observations.Count > 0 && timestampUtc < _observations[^1].TimestampUtc)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timestampUtc),
                    "Observation timestamp must not precede the most recent observation.");
            }

            _observations.Add(new StorageUsagePoint(timestampUtc, usedBytes));
            if (_observations.Count > _maxHistoryPoints)
            {
                _observations.RemoveAt(0);
            }
        }
    }

    public GrowthProjection Estimate(long capacityBytes, TimeSpan horizon, DateTimeOffset asOfUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        if (horizon < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(horizon), "Projection horizon cannot be negative.");
        }

        lock (_gate)
        {
            if (_observations.Count < 2)
            {
                long baseline = _observations.Count == 1 ? _observations[0].UsedBytes : 0;
                return new GrowthProjection(0.0, 0.0, 0.0, GrowthTrend.Unknown, null, null, baseline);
            }

            (double slope, double intercept, double rSquared) = ComputeLinearRegression(_observations, 0, _observations.Count);
            GrowthTrend trend = ClassifyTrend(_observations, slope);

            DateTimeOffset origin = _observations[0].TimestampUtc;
            double asOfSeconds = (asOfUtc - origin).TotalSeconds;
            double currentProjected = intercept + (slope * asOfSeconds);
            double horizonProjected = currentProjected + (slope * horizon.TotalSeconds);
            long projectedBytes = horizonProjected <= 0.0 ? 0 : (long)Math.Round(horizonProjected);

            DateTimeOffset? exhaustionUtc = null;
            TimeSpan? timeToExhaustion = null;
            if (currentProjected >= capacityBytes)
            {
                exhaustionUtc = asOfUtc;
                timeToExhaustion = TimeSpan.Zero;
            }
            else if (slope > FlatSlopeEpsilon)
            {
                double secondsRemaining = (capacityBytes - currentProjected) / slope;
                if (secondsRemaining < TimeSpan.MaxValue.TotalSeconds / 2.0)
                {
                    TimeSpan remaining = TimeSpan.FromSeconds(secondsRemaining);
                    if (asOfUtc <= DateTimeOffset.MaxValue - remaining)
                    {
                        timeToExhaustion = remaining;
                        exhaustionUtc = asOfUtc.Add(remaining);
                    }
                }
            }

            return new GrowthProjection(
                slope,
                slope * SecondsPerDay,
                rSquared,
                trend,
                exhaustionUtc,
                timeToExhaustion,
                projectedBytes);
        }
    }

    public long ProjectAt(DateTimeOffset targetUtc)
    {
        lock (_gate)
        {
            if (_observations.Count == 0)
            {
                return 0;
            }

            if (_observations.Count == 1)
            {
                return _observations[0].UsedBytes;
            }

            (double slope, double intercept, _) = ComputeLinearRegression(_observations, 0, _observations.Count);
            double elapsedSeconds = (targetUtc - _observations[0].TimestampUtc).TotalSeconds;
            double projected = intercept + (slope * elapsedSeconds);
            return projected <= 0.0 ? 0 : (long)Math.Round(projected);
        }
    }

    public IReadOnlyList<StorageUsagePoint> GetObservations()
    {
        lock (_gate)
        {
            return _observations.ToArray();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _observations.Clear();
        }
    }

    private GrowthTrend ClassifyTrend(List<StorageUsagePoint> points, double overallSlope)
    {
        if (overallSlope < -FlatSlopeEpsilon)
        {
            return GrowthTrend.Shrinking;
        }

        if (Math.Abs(overallSlope) <= FlatSlopeEpsilon)
        {
            return GrowthTrend.Flat;
        }

        if (points.Count >= 4)
        {
            int mid = points.Count / 2;
            (double firstSlope, _, _) = ComputeLinearRegression(points, 0, mid);
            (double secondSlope, _, _) = ComputeLinearRegression(points, mid, points.Count - mid);
            if (firstSlope > FlatSlopeEpsilon && secondSlope >= firstSlope * _accelerationThreshold)
            {
                return GrowthTrend.Accelerating;
            }
        }

        return GrowthTrend.Linear;
    }

    private static (double Slope, double Intercept, double RSquared) ComputeLinearRegression(
        List<StorageUsagePoint> points,
        int startIndex,
        int count)
    {
        DateTimeOffset origin = points[0].TimestampUtc;
        double sumX = 0.0;
        double sumY = 0.0;
        for (int i = startIndex; i < startIndex + count; i++)
        {
            sumX += (points[i].TimestampUtc - origin).TotalSeconds;
            sumY += points[i].UsedBytes;
        }

        double meanX = sumX / count;
        double meanY = sumY / count;
        double sxx = 0.0;
        double sxy = 0.0;
        double syy = 0.0;
        for (int i = startIndex; i < startIndex + count; i++)
        {
            double dx = (points[i].TimestampUtc - origin).TotalSeconds - meanX;
            double dy = points[i].UsedBytes - meanY;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }

        if (sxx <= 1e-12)
        {
            return (0.0, meanY, syy <= 1e-12 ? 1.0 : 0.0);
        }

        double slope = sxy / sxx;
        double intercept = meanY - (slope * meanX);
        if (syy <= 1e-12)
        {
            return (0.0, meanY, 1.0);
        }

        double rSquared = (sxy * sxy) / (sxx * syy);
        return (slope, intercept, Math.Clamp(rSquared, 0.0, 1.0));
    }
}
