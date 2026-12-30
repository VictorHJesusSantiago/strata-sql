using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Analytics.Statistics;

public sealed record CorrelatedPair(string ColumnA, string ColumnB, int IndexA, int IndexB, double Correlation);

public sealed class CovarianceMatrixBuilder
{
    private readonly int _dimension;
    private readonly string[] _columnNames;
    private readonly Dictionary<string, int> _nameIndex;
    private readonly double[] _means;
    private readonly double[] _deltas;
    private readonly double[,] _coMoments;
    private long _count;

    public CovarianceMatrixBuilder(int dimension, IReadOnlyList<string>? columnNames = null)
    {
        if (dimension <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Dimension must be positive.");
        }

        _dimension = dimension;
        _columnNames = new string[dimension];
        _nameIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        if (columnNames is not null)
        {
            if (columnNames.Count != dimension)
            {
                throw new ArgumentException("Column name count must match dimension.", nameof(columnNames));
            }

            for (int i = 0; i < dimension; i++)
            {
                string name = columnNames[i];
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ArgumentException($"Column name at index {i} cannot be empty.", nameof(columnNames));
                }

                if (!_nameIndex.TryAdd(name, i))
                {
                    throw new ArgumentException($"Duplicate column name '{name}'.", nameof(columnNames));
                }

                _columnNames[i] = name;
            }
        }
        else
        {
            for (int i = 0; i < dimension; i++)
            {
                string name = $"col_{i}";
                _columnNames[i] = name;
                _nameIndex[name] = i;
            }
        }

        _means = new double[dimension];
        _deltas = new double[dimension];
        _coMoments = new double[dimension, dimension];
    }

    public int Dimension => _dimension;

    public long Count => _count;

    public IReadOnlyList<string> ColumnNames => Array.AsReadOnly(_columnNames);

    public int GetColumnIndex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!_nameIndex.TryGetValue(name, out int idx))
        {
            throw new KeyNotFoundException($"Unknown column '{name}'.");
        }

        return idx;
    }

    public void AddObservation(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != _dimension)
        {
            throw new ArgumentException($"Expected {_dimension} values, got {values.Count}.", nameof(values));
        }

        for (int i = 0; i < _dimension; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(values), values[i], $"Value at index {i} must be finite.");
            }
        }

        _count++;
        for (int i = 0; i < _dimension; i++)
        {
            _deltas[i] = values[i] - _means[i];
            _means[i] += _deltas[i] / _count;
        }

        for (int i = 0; i < _dimension; i++)
        {
            double dy = values[i] - _means[i];
            _coMoments[i, i] += _deltas[i] * dy;
            for (int j = i + 1; j < _dimension; j++)
            {
                double update = _deltas[j] * dy;
                _coMoments[i, j] += update;
                _coMoments[j, i] += update;
            }
        }
    }

    public void AddObservations(IEnumerable<IReadOnlyList<double>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (IReadOnlyList<double> row in rows)
        {
            AddObservation(row);
        }
    }

    public void Merge(CovarianceMatrixBuilder other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._dimension != _dimension)
        {
            throw new ArgumentException("Cannot merge builders with different dimensions.", nameof(other));
        }

        if (other._count == 0)
        {
            return;
        }

        if (_count == 0)
        {
            _count = other._count;
            Array.Copy(other._means, _means, _dimension);
            Array.Copy(other._coMoments, _coMoments, _coMoments.Length);
            return;
        }

        double nA = _count;
        double nB = other._count;
        double n = nA + nB;
        double weight = (nA * nB) / n;
        double[] diff = new double[_dimension];

        for (int i = 0; i < _dimension; i++)
        {
            diff[i] = other._means[i] - _means[i];
            _means[i] = (nA * _means[i] + nB * other._means[i]) / n;
        }

        for (int i = 0; i < _dimension; i++)
        {
            for (int j = i; j < _dimension; j++)
            {
                double merged = _coMoments[i, j] + other._coMoments[i, j] + diff[i] * diff[j] * weight;
                _coMoments[i, j] = merged;
                _coMoments[j, i] = merged;
            }
        }

        _count += other._count;
    }

    public void Reset()
    {
        _count = 0;
        Array.Clear(_means);
        Array.Clear(_deltas);
        Array.Clear(_coMoments);
    }

    public double[] GetMeans()
    {
        EnsureMinimumObservations(1);
        return (double[])_means.Clone();
    }

    public double[] GetVariances(bool sample = true)
    {
        double divisor = GetDivisor(sample);
        double[] variances = new double[_dimension];
        for (int i = 0; i < _dimension; i++)
        {
            variances[i] = Math.Max(0.0, _coMoments[i, i] / divisor);
        }

        return variances;
    }

    public double[] GetStdDevs(bool sample = true)
    {
        double[] variances = GetVariances(sample);
        for (int i = 0; i < _dimension; i++)
        {
            variances[i] = Math.Sqrt(variances[i]);
        }

        return variances;
    }

    public double GetCovariance(int row, int col, bool sample = true)
    {
        ValidateIndex(row, nameof(row));
        ValidateIndex(col, nameof(col));
        return _coMoments[row, col] / GetDivisor(sample);
    }

    public double GetCorrelation(int row, int col)
    {
        ValidateIndex(row, nameof(row));
        ValidateIndex(col, nameof(col));
        EnsureMinimumObservations(2);
        if (row == col)
        {
            return 1.0;
        }

        double denom = Math.Sqrt(Math.Max(0.0, _coMoments[row, row]) * Math.Max(0.0, _coMoments[col, col]));
        if (denom <= 0.0)
        {
            return 0.0;
        }

        return Math.Clamp(_coMoments[row, col] / denom, -1.0, 1.0);
    }

    public double[,] BuildCovarianceMatrix(bool sample = true)
    {
        double divisor = GetDivisor(sample);
        double[,] matrix = new double[_dimension, _dimension];
        for (int i = 0; i < _dimension; i++)
        {
            for (int j = i; j < _dimension; j++)
            {
                double value = _coMoments[i, j] / divisor;
                if (i == j && value < 0.0)
                {
                    value = 0.0;
                }

                matrix[i, j] = value;
                matrix[j, i] = value;
            }
        }

        return matrix;
    }

    public double[,] BuildCorrelationMatrix()
    {
        EnsureMinimumObservations(2);
        double[,] matrix = new double[_dimension, _dimension];
        for (int i = 0; i < _dimension; i++)
        {
            matrix[i, i] = 1.0;
            for (int j = i + 1; j < _dimension; j++)
            {
                double r = GetCorrelation(i, j);
                matrix[i, j] = r;
                matrix[j, i] = r;
            }
        }

        return matrix;
    }

    public double Trace(bool sample = true)
    {
        double divisor = GetDivisor(sample);
        double sum = 0.0;
        for (int i = 0; i < _dimension; i++)
        {
            sum += Math.Max(0.0, _coMoments[i, i] / divisor);
        }

        return sum;
    }

    public bool IsPositiveSemiDefinite(double tolerance = 1e-10)
    {
        if (tolerance < 0.0 || !double.IsFinite(tolerance))
        {
            throw new ArgumentOutOfRangeException(nameof(tolerance), tolerance, "Tolerance must be non-negative and finite.");
        }

        double[,] cov = BuildCovarianceMatrix(sample: true);
        double[,] lower = new double[_dimension, _dimension];
        for (int i = 0; i < _dimension; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double sum = cov[i, j];
                for (int k = 0; k < j; k++)
                {
                    sum -= lower[i, k] * lower[j, k];
                }

                if (i == j)
                {
                    if (sum < -tolerance)
                    {
                        return false;
                    }

                    lower[i, i] = sum > 0.0 ? Math.Sqrt(sum) : 0.0;
                }
                else
                {
                    lower[i, j] = lower[j, j] > 0.0 ? sum / lower[j, j] : 0.0;
                }
            }
        }

        return true;
    }

    public IReadOnlyList<CorrelatedPair> GetTopCorrelatedPairs(int maxPairs)
    {
        if (maxPairs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPairs), maxPairs, "Max pairs must be positive.");
        }

        EnsureMinimumObservations(2);
        var pairs = new List<CorrelatedPair>();
        for (int i = 0; i < _dimension; i++)
        {
            for (int j = i + 1; j < _dimension; j++)
            {
                pairs.Add(new CorrelatedPair(_columnNames[i], _columnNames[j], i, j, GetCorrelation(i, j)));
            }
        }

        return pairs
            .OrderByDescending(p => Math.Abs(p.Correlation))
            .ThenBy(p => p.IndexA)
            .ThenBy(p => p.IndexB)
            .Take(maxPairs)
            .ToArray();
    }

    public static double[,] FromRows(IReadOnlyList<IReadOnlyList<double>> rows, bool sample = true)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            throw new ArgumentException("At least one row is required.", nameof(rows));
        }

        var builder = new CovarianceMatrixBuilder(rows[0].Count);
        builder.AddObservations(rows);
        return builder.BuildCovarianceMatrix(sample);
    }

    private double GetDivisor(bool sample)
    {
        if (sample)
        {
            EnsureMinimumObservations(2);
            return _count - 1;
        }

        EnsureMinimumObservations(1);
        return _count;
    }

    private void EnsureMinimumObservations(long minimum)
    {
        if (_count < minimum)
        {
            throw new InvalidOperationException($"At least {minimum} observation(s) are required.");
        }
    }

    private void ValidateIndex(int index, string paramName)
    {
        if (index < 0 || index >= _dimension)
        {
            throw new ArgumentOutOfRangeException(paramName, index, $"Index must be in [0, {_dimension - 1}].");
        }
    }
}
