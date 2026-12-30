using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Statistics;

public sealed record LinearRegressionModel(
    long Count,
    double Slope,
    double Intercept,
    double RSquared,
    double StandardErrorOfEstimate,
    double StandardErrorOfSlope,
    double StandardErrorOfIntercept);

public sealed class LinearRegressionSlope
{
    private long _count;
    private double _meanX;
    private double _meanY;
    private double _m2X;
    private double _m2Y;
    private double _coMoment;

    public long Count => _count;

    public double MeanX => _count > 0 ? _meanX : throw new InvalidOperationException("No points have been added.");

    public double MeanY => _count > 0 ? _meanY : throw new InvalidOperationException("No points have been added.");

    public double Slope
    {
        get
        {
            if (_count < 2)
            {
                throw new InvalidOperationException("At least two points are required to compute slope.");
            }

            if (_m2X <= 0.0)
            {
                throw new InvalidOperationException("Cannot compute slope when variance of x is zero.");
            }

            return _coMoment / _m2X;
        }
    }

    public double Intercept => _meanY - Slope * _meanX;

    public double TotalSumOfSquares =>
        _count > 1 ? Math.Max(0.0, _m2Y) : throw new InvalidOperationException("At least two points are required.");

    public double ResidualSumOfSquares
    {
        get
        {
            if (_count < 2)
            {
                throw new InvalidOperationException("At least two points are required.");
            }

            double slope = Slope;
            return Math.Max(0.0, _m2Y - slope * _coMoment);
        }
    }

    public double RSquared
    {
        get
        {
            if (_count < 2)
            {
                throw new InvalidOperationException("At least two points are required.");
            }

            double sst = TotalSumOfSquares;
            if (sst <= 0.0)
            {
                return 1.0;
            }

            return Math.Clamp(1.0 - (ResidualSumOfSquares / sst), 0.0, 1.0);
        }
    }

    public double StandardErrorOfEstimate
    {
        get
        {
            if (_count < 3)
            {
                throw new InvalidOperationException("At least three points are required for standard error of estimate.");
            }

            return Math.Sqrt(ResidualSumOfSquares / (_count - 2));
        }
    }

    public double StandardErrorOfSlope
    {
        get
        {
            double s = StandardErrorOfEstimate;
            return s / Math.Sqrt(_m2X);
        }
    }

    public double StandardErrorOfIntercept
    {
        get
        {
            double s = StandardErrorOfEstimate;
            return s * Math.Sqrt((1.0 / _count) + ((_meanX * _meanX) / _m2X));
        }
    }

    public double TStatisticSlope
    {
        get
        {
            double se = StandardErrorOfSlope;
            if (se <= 0.0)
            {
                double slope = Slope;
                if (slope > 0.0)
                {
                    return double.PositiveInfinity;
                }

                return slope < 0.0 ? double.NegativeInfinity : 0.0;
            }

            return Slope / se;
        }
    }

    public void Add(double x, double y)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Value x must be finite.");
        }

        if (!double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Value y must be finite.");
        }

        _count++;
        double dx = x - _meanX;
        double dy = y - _meanY;
        _meanX += dx / _count;
        _meanY += dy / _count;
        double dx2 = x - _meanX;
        double dy2 = y - _meanY;
        _m2X += dx * dx2;
        _m2Y += dy * dy2;
        _coMoment += dx * dy2;
    }

    public void AddRange(IEnumerable<(double X, double Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        foreach ((double x, double y) in points)
        {
            Add(x, y);
        }
    }

    public void AddRange(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        if (xs.Count != ys.Count)
        {
            throw new ArgumentException("Input series must have the same length.");
        }

        for (int i = 0; i < xs.Count; i++)
        {
            Add(xs[i], ys[i]);
        }
    }

    public void Merge(LinearRegressionSlope other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._count == 0)
        {
            return;
        }

        if (_count == 0)
        {
            _count = other._count;
            _meanX = other._meanX;
            _meanY = other._meanY;
            _m2X = other._m2X;
            _m2Y = other._m2Y;
            _coMoment = other._coMoment;
            return;
        }

        double nA = _count;
        double nB = other._count;
        double n = nA + nB;
        double dx = other._meanX - _meanX;
        double dy = other._meanY - _meanY;
        double weight = (nA * nB) / n;

        _meanX = (nA * _meanX + nB * other._meanX) / n;
        _meanY = (nA * _meanY + nB * other._meanY) / n;
        _m2X += other._m2X + dx * dx * weight;
        _m2Y += other._m2Y + dy * dy * weight;
        _coMoment += other._coMoment + dx * dy * weight;
        _count += other._count;
    }

    public void Reset()
    {
        _count = 0;
        _meanX = 0.0;
        _meanY = 0.0;
        _m2X = 0.0;
        _m2Y = 0.0;
        _coMoment = 0.0;
    }

    public double Predict(double x)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Value x must be finite.");
        }

        return Intercept + Slope * x;
    }

    public double[] PredictMany(IReadOnlyList<double> xs)
    {
        ArgumentNullException.ThrowIfNull(xs);
        double slope = Slope;
        double intercept = _meanY - slope * _meanX;
        double[] predictions = new double[xs.Count];
        for (int i = 0; i < xs.Count; i++)
        {
            if (!double.IsFinite(xs[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(xs), xs[i], "All input x values must be finite.");
            }

            predictions[i] = intercept + slope * xs[i];
        }

        return predictions;
    }

    public double ComputeResidual(double x, double y)
    {
        if (!double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Value y must be finite.");
        }

        return y - Predict(x);
    }

    public (double Lower, double Upper) GetSlopeConfidenceInterval(double tCritical)
    {
        if (!double.IsFinite(tCritical) || tCritical <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(tCritical), tCritical, "Critical t value must be positive and finite.");
        }

        double slope = Slope;
        double margin = tCritical * StandardErrorOfSlope;
        return (slope - margin, slope + margin);
    }

    public (double Lower, double Upper) GetPredictionInterval(double x, double tCritical)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Value x must be finite.");
        }

        if (!double.IsFinite(tCritical) || tCritical <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(tCritical), tCritical, "Critical t value must be positive and finite.");
        }

        double yHat = Predict(x);
        double s = StandardErrorOfEstimate;
        double diff = x - _meanX;
        double leverage = 1.0 + (1.0 / _count) + ((diff * diff) / _m2X);
        double margin = tCritical * s * Math.Sqrt(leverage);
        return (yHat - margin, yHat + margin);
    }

    public LinearRegressionModel ToModel()
    {
        double slope = Slope;
        double intercept = _meanY - slope * _meanX;
        double r2 = RSquared;
        double see = _count >= 3 ? StandardErrorOfEstimate : 0.0;
        double seSlope = _count >= 3 ? StandardErrorOfSlope : 0.0;
        double seIntercept = _count >= 3 ? StandardErrorOfIntercept : 0.0;
        return new LinearRegressionModel(_count, slope, intercept, r2, see, seSlope, seIntercept);
    }

    public static LinearRegressionModel Fit(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        var regression = new LinearRegressionSlope();
        regression.AddRange(xs, ys);
        return regression.ToModel();
    }
}
