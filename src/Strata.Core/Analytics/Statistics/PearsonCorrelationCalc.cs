using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Statistics;

public enum CorrelationStrength
{
    None,
    Negligible,
    Weak,
    Moderate,
    Strong,
    VeryStrong
}

public sealed record PearsonCorrelationResult(
    long Count,
    double MeanX,
    double MeanY,
    double SampleCovariance,
    double Correlation,
    double RSquared,
    double TStatistic,
    CorrelationStrength Strength);

public sealed class PearsonCorrelationCalc
{
    private long _count;
    private double _meanX;
    private double _meanY;
    private double _m2X;
    private double _m2Y;
    private double _coMoment;

    public long Count => _count;

    public double MeanX => _count > 0 ? _meanX : throw new InvalidOperationException("No pairs have been added.");

    public double MeanY => _count > 0 ? _meanY : throw new InvalidOperationException("No pairs have been added.");

    public bool HasZeroVariance => _count > 1 && (_m2X <= 0.0 || _m2Y <= 0.0);

    public double PopulationCovariance =>
        _count > 0 ? _coMoment / _count : throw new InvalidOperationException("At least one pair is required.");

    public double SampleCovariance =>
        _count > 1 ? _coMoment / (_count - 1) : throw new InvalidOperationException("At least two pairs are required.");

    public double VarianceX =>
        _count > 1 ? Math.Max(0.0, _m2X / (_count - 1)) : throw new InvalidOperationException("At least two pairs are required.");

    public double VarianceY =>
        _count > 1 ? Math.Max(0.0, _m2Y / (_count - 1)) : throw new InvalidOperationException("At least two pairs are required.");

    public double Correlation
    {
        get
        {
            if (_count < 2)
            {
                throw new InvalidOperationException("At least two pairs are required.");
            }

            double denom = Math.Sqrt(Math.Max(0.0, _m2X) * Math.Max(0.0, _m2Y));
            if (denom <= 0.0)
            {
                return 0.0;
            }

            return Math.Clamp(_coMoment / denom, -1.0, 1.0);
        }
    }

    public double RSquared
    {
        get
        {
            double r = Correlation;
            return r * r;
        }
    }

    public double TStatistic
    {
        get
        {
            if (_count < 3)
            {
                throw new InvalidOperationException("At least three pairs are required for the t-statistic.");
            }

            double r = Correlation;
            double oneMinusR2 = 1.0 - (r * r);
            if (oneMinusR2 <= 0.0)
            {
                return r >= 0.0 ? double.PositiveInfinity : double.NegativeInfinity;
            }

            return r * Math.Sqrt((_count - 2) / oneMinusR2);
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

    public void AddRange(IEnumerable<(double X, double Y)> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        foreach ((double x, double y) in pairs)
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

    public void Merge(PearsonCorrelationCalc other)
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

    public CorrelationStrength ClassifyStrength()
    {
        double absR = Math.Abs(Correlation);
        if (absR <= 1e-12)
        {
            return CorrelationStrength.None;
        }

        if (absR < 0.1)
        {
            return CorrelationStrength.Negligible;
        }

        if (absR < 0.3)
        {
            return CorrelationStrength.Weak;
        }

        if (absR < 0.5)
        {
            return CorrelationStrength.Moderate;
        }

        if (absR < 0.8)
        {
            return CorrelationStrength.Strong;
        }

        return CorrelationStrength.VeryStrong;
    }

    public (double Lower, double Upper) GetFisherZInterval(double zScore = 1.959963984540054)
    {
        if (!double.IsFinite(zScore) || zScore <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(zScore), zScore, "Z-score must be finite and positive.");
        }

        if (_count < 4)
        {
            throw new InvalidOperationException("At least four pairs are required for the Fisher z interval.");
        }

        double r = Correlation;
        if (Math.Abs(r) >= 1.0 - 1e-12)
        {
            return (r, r);
        }

        double z = 0.5 * Math.Log((1.0 + r) / (1.0 - r));
        double se = 1.0 / Math.Sqrt(_count - 3);
        double lower = Math.Tanh(z - zScore * se);
        double upper = Math.Tanh(z + zScore * se);
        return (Math.Clamp(lower, -1.0, 1.0), Math.Clamp(upper, -1.0, 1.0));
    }

    public PearsonCorrelationResult ToResult()
    {
        double r = Correlation;
        double t = _count >= 3 ? TStatistic : 0.0;
        return new PearsonCorrelationResult(
            Count: _count,
            MeanX: _meanX,
            MeanY: _meanY,
            SampleCovariance: SampleCovariance,
            Correlation: r,
            RSquared: r * r,
            TStatistic: t,
            Strength: ClassifyStrength());
    }

    public static PearsonCorrelationResult ComputeBatch(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        var calc = new PearsonCorrelationCalc();
        calc.AddRange(xs, ys);
        return calc.ToResult();
    }

    public static double[,] ComputePairwiseMatrix(IReadOnlyList<IReadOnlyList<double>> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("At least one column is required.", nameof(columns));
        }

        int dim = columns.Count;
        int len = columns[0].Count;
        for (int c = 1; c < dim; c++)
        {
            if (columns[c].Count != len)
            {
                throw new ArgumentException("All columns must have the same length.", nameof(columns));
            }
        }

        double[,] matrix = new double[dim, dim];
        for (int i = 0; i < dim; i++)
        {
            matrix[i, i] = 1.0;
            for (int j = i + 1; j < dim; j++)
            {
                var calc = new PearsonCorrelationCalc();
                calc.AddRange(columns[i], columns[j]);
                double r = calc.Correlation;
                matrix[i, j] = r;
                matrix[j, i] = r;
            }
        }

        return matrix;
    }
}
