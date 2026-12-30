using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Statistics;

public sealed record RunningStatsSnapshot(
    long Count,
    double Mean,
    double Min,
    double Max,
    double Sum,
    double SampleVariance,
    double PopulationVariance,
    double SampleStdDev,
    double PopulationStdDev,
    double Skewness,
    double ExcessKurtosis);

public sealed class RunningVarianceStdDev
{
    private long _count;
    private double _mean;
    private double _m2;
    private double _m3;
    private double _m4;
    private double _min = double.PositiveInfinity;
    private double _max = double.NegativeInfinity;
    private double _sum;

    public long Count => _count;

    public double Mean => _count > 0 ? _mean : throw new InvalidOperationException("No observations have been added.");

    public double Min => _count > 0 ? _min : throw new InvalidOperationException("No observations have been added.");

    public double Max => _count > 0 ? _max : throw new InvalidOperationException("No observations have been added.");

    public double Sum => _sum;

    public double Range => _count > 0 ? _max - _min : throw new InvalidOperationException("No observations have been added.");

    public double PopulationVariance =>
        _count > 0 ? Math.Max(0.0, _m2 / _count) : throw new InvalidOperationException("At least one observation is required.");

    public double SampleVariance =>
        _count > 1 ? Math.Max(0.0, _m2 / (_count - 1)) : throw new InvalidOperationException("At least two observations are required.");

    public double PopulationStdDev => Math.Sqrt(PopulationVariance);

    public double SampleStdDev => Math.Sqrt(SampleVariance);

    public double StandardError =>
        _count > 1 ? SampleStdDev / Math.Sqrt(_count) : throw new InvalidOperationException("At least two observations are required.");

    public double CoefficientOfVariation
    {
        get
        {
            if (_count < 2)
            {
                throw new InvalidOperationException("At least two observations are required.");
            }

            if (Math.Abs(_mean) <= double.Epsilon)
            {
                throw new InvalidOperationException("Coefficient of variation is undefined when the mean is zero.");
            }

            return SampleStdDev / Math.Abs(_mean);
        }
    }

    public double Skewness
    {
        get
        {
            if (_count < 3 || _m2 <= 0.0)
            {
                return 0.0;
            }

            return Math.Sqrt(_count) * _m3 / Math.Pow(_m2, 1.5);
        }
    }

    public double ExcessKurtosis
    {
        get
        {
            if (_count < 4 || _m2 <= 0.0)
            {
                return 0.0;
            }

            return (_count * _m4 / (_m2 * _m2)) - 3.0;
        }
    }

    public void Add(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be finite.");
        }

        long n1 = _count;
        _count++;
        double n = _count;
        double delta = value - _mean;
        double deltaN = delta / n;
        double deltaN2 = deltaN * deltaN;
        double term1 = delta * deltaN * n1;

        _mean += deltaN;
        _m4 += term1 * deltaN2 * (n * n - 3.0 * n + 3.0) + 6.0 * deltaN2 * _m2 - 4.0 * deltaN * _m3;
        _m3 += term1 * deltaN * (n - 2.0) - 3.0 * deltaN * _m2;
        _m2 += term1;
        _sum += value;

        if (value < _min)
        {
            _min = value;
        }

        if (value > _max)
        {
            _max = value;
        }
    }

    public void AddRange(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (double value in values)
        {
            Add(value);
        }
    }

    public void Merge(RunningVarianceStdDev other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._count == 0)
        {
            return;
        }

        if (_count == 0)
        {
            _count = other._count;
            _mean = other._mean;
            _m2 = other._m2;
            _m3 = other._m3;
            _m4 = other._m4;
            _min = other._min;
            _max = other._max;
            _sum = other._sum;
            return;
        }

        double nA = _count;
        double nB = other._count;
        double n = nA + nB;
        double delta = other._mean - _mean;
        double delta2 = delta * delta;
        double delta3 = delta2 * delta;
        double delta4 = delta2 * delta2;

        double m2 = _m2 + other._m2 + delta2 * nA * nB / n;
        double m3 = _m3 + other._m3
            + delta3 * nA * nB * (nA - nB) / (n * n)
            + 3.0 * delta * (nA * other._m2 - nB * _m2) / n;
        double m4 = _m4 + other._m4
            + delta4 * nA * nB * (nA * nA - nA * nB + nB * nB) / (n * n * n)
            + 6.0 * delta2 * (nA * nA * other._m2 + nB * nB * _m2) / (n * n)
            + 4.0 * delta * (nA * other._m3 - nB * _m3) / n;

        _mean = (nA * _mean + nB * other._mean) / n;
        _m2 = m2;
        _m3 = m3;
        _m4 = m4;
        _count += other._count;
        _sum += other._sum;
        _min = Math.Min(_min, other._min);
        _max = Math.Max(_max, other._max);
    }

    public void Reset()
    {
        _count = 0;
        _mean = 0.0;
        _m2 = 0.0;
        _m3 = 0.0;
        _m4 = 0.0;
        _min = double.PositiveInfinity;
        _max = double.NegativeInfinity;
        _sum = 0.0;
    }

    public double GetZScore(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be finite.");
        }

        double stdDev = SampleStdDev;
        if (stdDev <= 0.0)
        {
            return 0.0;
        }

        return (value - _mean) / stdDev;
    }

    public (double Lower, double Upper) GetConfidenceInterval(double zScore = 1.959963984540054)
    {
        if (!double.IsFinite(zScore) || zScore <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(zScore), zScore, "Z-score must be finite and positive.");
        }

        double margin = zScore * StandardError;
        return (_mean - margin, _mean + margin);
    }

    public RunningStatsSnapshot Snapshot()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("No observations have been added.");
        }

        double popVar = PopulationVariance;
        double sampleVar = _count > 1 ? SampleVariance : 0.0;
        return new RunningStatsSnapshot(
            Count: _count,
            Mean: _mean,
            Min: _min,
            Max: _max,
            Sum: _sum,
            SampleVariance: sampleVar,
            PopulationVariance: popVar,
            SampleStdDev: Math.Sqrt(sampleVar),
            PopulationStdDev: Math.Sqrt(popVar),
            Skewness: Skewness,
            ExcessKurtosis: ExcessKurtosis);
    }

    public static RunningStatsSnapshot Compute(IEnumerable<double> values)
    {
        var calc = new RunningVarianceStdDev();
        calc.AddRange(values);
        return calc.Snapshot();
    }
}
