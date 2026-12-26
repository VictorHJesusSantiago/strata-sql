using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Math;

public sealed record LinearRegressionStats(
    long Count,
    double? Slope,
    double? Intercept,
    double? R2,
    double? AvgX,
    double? AvgY,
    double Sxx,
    double Syy,
    double Sxy);

/// <summary>
/// Acumulador incremental numericamente estável via algoritmo de Welford com suporte
/// a fusão paralela (Chan et al.) para variância e desvio padrão populacional/amostral.
/// </summary>
public sealed class WelfordAccumulator
{
    private long _count;
    private double _mean;
    private double _m2;
    private double _min = double.PositiveInfinity;
    private double _max = double.NegativeInfinity;

    public long Count => _count;
    public double? Mean => _count == 0L ? null : _mean;
    public double? Min => _count == 0L ? null : _min;
    public double? Max => _count == 0L ? null : _max;
    public double SumOfSquaredDeviations => _m2;

    public double? VariancePopulation => _count == 0L ? null : _m2 / _count;
    public double? VarianceSample => _count < 2L ? null : _m2 / (_count - 1L);
    public double? StdDevPopulation => VariancePopulation.HasValue ? System.Math.Sqrt(VariancePopulation.Value) : null;
    public double? StdDevSample => VarianceSample.HasValue ? System.Math.Sqrt(VarianceSample.Value) : null;

    public void Add(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new StrataStorageException("ST4344", $"Valor não finito '{value}' inválido para estatística Welford.");
        }

        _count++;
        double delta = value - _mean;
        _mean += delta / _count;
        double delta2 = value - _mean;
        _m2 += delta * delta2;

        if (value < _min)
        {
            _min = value;
        }
        if (value > _max)
        {
            _max = value;
        }
    }

    public void AddNullable(double? value)
    {
        if (value.HasValue)
        {
            Add(value.Value);
        }
    }

    public void Merge(WelfordAccumulator other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._count == 0L)
        {
            return;
        }
        if (_count == 0L)
        {
            _count = other._count;
            _mean = other._mean;
            _m2 = other._m2;
            _min = other._min;
            _max = other._max;
            return;
        }

        long combinedCount = _count + other._count;
        double delta = other._mean - _mean;
        double weight = ((double)_count * other._count) / combinedCount;

        _mean += delta * ((double)other._count / combinedCount);
        _m2 += other._m2 + (delta * delta * weight);
        _count = combinedCount;
        _min = System.Math.Min(_min, other._min);
        _max = System.Math.Max(_max, other._max);
    }

    public void Reset()
    {
        _count = 0L;
        _mean = 0.0;
        _m2 = 0.0;
        _min = double.PositiveInfinity;
        _max = double.NegativeInfinity;
    }
}

/// <summary>
/// Auxiliares estatísticos e de funções de janela SQL: VAR_POP/VAR_SAMP, STDDEV_POP/SAMP,
/// COVAR_POP/SAMP, CORR, REGR_*, PERCENTILE_CONT/DISC, MEDIAN, CUME_DIST, PERCENT_RANK,
/// NTILE, médias móveis em moldura deslizante e padronização Z-score.
/// </summary>
public static class StatisticalWindowHelpers
{
    public static double? VariancePopulation(IReadOnlyList<double?> values)
        => BuildAccumulator(values).VariancePopulation;

    public static double? VarianceSample(IReadOnlyList<double?> values)
        => BuildAccumulator(values).VarianceSample;

    public static double? StdDevPopulation(IReadOnlyList<double?> values)
        => BuildAccumulator(values).StdDevPopulation;

    public static double? StdDevSample(IReadOnlyList<double?> values)
        => BuildAccumulator(values).StdDevSample;

    public static double? CovariancePopulation(IReadOnlyList<double?> yValues, IReadOnlyList<double?> xValues)
    {
        LinearRegressionStats stats = ComputeLinearRegression(yValues, xValues);
        return stats.Count == 0L ? null : stats.Sxy / stats.Count;
    }

    public static double? CovarianceSample(IReadOnlyList<double?> yValues, IReadOnlyList<double?> xValues)
    {
        LinearRegressionStats stats = ComputeLinearRegression(yValues, xValues);
        return stats.Count < 2L ? null : stats.Sxy / (stats.Count - 1L);
    }

    public static double? PearsonCorrelation(IReadOnlyList<double?> yValues, IReadOnlyList<double?> xValues)
    {
        LinearRegressionStats stats = ComputeLinearRegression(yValues, xValues);
        if (stats.Count < 2L || stats.Sxx <= 0.0 || stats.Syy <= 0.0)
        {
            return null;
        }
        double denom = System.Math.Sqrt(stats.Sxx * stats.Syy);
        if (denom == 0.0)
        {
            return null;
        }
        return System.Math.Clamp(stats.Sxy / denom, -1.0, 1.0);
    }

    public static LinearRegressionStats ComputeLinearRegression(
        IReadOnlyList<double?> yValues,
        IReadOnlyList<double?> xValues)
    {
        ArgumentNullException.ThrowIfNull(yValues);
        ArgumentNullException.ThrowIfNull(xValues);
        if (yValues.Count != xValues.Count)
        {
            throw new StrataStorageException(
                "ST4340",
                $"Séries pareadas devem ter o mesmo comprimento (Y={yValues.Count}, X={xValues.Count}).");
        }

        long n = 0L;
        double meanX = 0.0;
        double meanY = 0.0;
        double sxx = 0.0;
        double syy = 0.0;
        double sxy = 0.0;

        for (int i = 0; i < yValues.Count; i++)
        {
            if (!yValues[i].HasValue || !xValues[i].HasValue)
            {
                continue;
            }
            double y = yValues[i]!.Value;
            double x = xValues[i]!.Value;
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new StrataStorageException("ST4344", $"Par não finito ({y}, {x}) inválido na posição {i}.");
            }

            n++;
            double dx = x - meanX;
            double dy = y - meanY;
            meanX += dx / n;
            meanY += dy / n;
            double dx2 = x - meanX;
            double dy2 = y - meanY;

            sxx += dx * dx2;
            syy += dy * dy2;
            sxy += dx * dy2;
        }

        if (n == 0L)
        {
            return new LinearRegressionStats(0L, null, null, null, null, null, 0.0, 0.0, 0.0);
        }

        double? slope = null;
        double? intercept = null;
        double? r2 = null;

        if (n >= 2L && sxx > 0.0)
        {
            slope = sxy / sxx;
            intercept = meanY - (slope.Value * meanX);
            if (syy == 0.0)
            {
                r2 = 1.0;
            }
            else
            {
                double ratio = (sxy * sxy) / (sxx * syy);
                r2 = System.Math.Clamp(ratio, 0.0, 1.0);
            }
        }

        return new LinearRegressionStats(n, slope, intercept, r2, meanX, meanY, sxx, syy, sxy);
    }

    public static double? PercentileCont(IReadOnlyList<double?> values, double fraction)
    {
        ValidateQuantileFraction(fraction);
        List<double> sorted = ExtractSortedFiniteNonNulls(values);
        if (sorted.Count == 0)
        {
            return null;
        }
        if (sorted.Count == 1)
        {
            return sorted[0];
        }

        double pos = fraction * (sorted.Count - 1);
        int lower = (int)System.Math.Floor(pos);
        int upper = (int)System.Math.Ceiling(pos);
        if (lower == upper)
        {
            return sorted[lower];
        }
        double weight = pos - lower;
        return sorted[lower] + (weight * (sorted[upper] - sorted[lower]));
    }

    public static double? PercentileDisc(IReadOnlyList<double?> values, double fraction)
    {
        ValidateQuantileFraction(fraction);
        List<double> sorted = ExtractSortedFiniteNonNulls(values);
        if (sorted.Count == 0)
        {
            return null;
        }
        if (fraction == 0.0)
        {
            return sorted[0];
        }
        int index = (int)System.Math.Ceiling(fraction * sorted.Count) - 1;
        return sorted[System.Math.Clamp(index, 0, sorted.Count - 1)];
    }

    public static double? Median(IReadOnlyList<double?> values) => PercentileCont(values, 0.5);

    public static double[] CumeDist(IReadOnlyList<double> sortedPartitionValues)
    {
        ValidateSortedPartition(sortedPartitionValues);
        int n = sortedPartitionValues.Count;
        if (n == 0)
        {
            return Array.Empty<double>();
        }

        double[] result = new double[n];
        int i = 0;
        while (i < n)
        {
            int j = i + 1;
            while (j < n && sortedPartitionValues[j] == sortedPartitionValues[i])
            {
                j++;
            }
            double cume = (double)j / n;
            for (int k = i; k < j; k++)
            {
                result[k] = cume;
            }
            i = j;
        }
        return result;
    }

    public static double[] PercentRank(IReadOnlyList<double> sortedPartitionValues)
    {
        ValidateSortedPartition(sortedPartitionValues);
        int n = sortedPartitionValues.Count;
        if (n == 0)
        {
            return Array.Empty<double>();
        }
        if (n == 1)
        {
            return new[] { 0.0 };
        }

        double[] result = new double[n];
        int i = 0;
        while (i < n)
        {
            int j = i + 1;
            while (j < n && sortedPartitionValues[j] == sortedPartitionValues[i])
            {
                j++;
            }
            double rank = (double)i / (n - 1);
            for (int k = i; k < j; k++)
            {
                result[k] = rank;
            }
            i = j;
        }
        return result;
    }

    public static int Ntile(long rowNumberOneBased, long partitionSize, int bucketCount)
    {
        if (bucketCount <= 0)
        {
            throw new StrataStorageException("ST4342", $"Número de buckets de NTILE() deve ser positivo (recebido {bucketCount}).");
        }
        if (partitionSize < 1L)
        {
            throw new StrataStorageException("ST4342", $"Tamanho de partição de NTILE() deve ser >= 1 (recebido {partitionSize}).");
        }
        if (rowNumberOneBased < 1L || rowNumberOneBased > partitionSize)
        {
            throw new StrataStorageException(
                "ST4342",
                $"Posição da linha {rowNumberOneBased} fora da partição [1, {partitionSize}] em NTILE().");
        }

        long zeroBasedRow = rowNumberOneBased - 1L;
        long baseSize = partitionSize / bucketCount;
        long remainder = partitionSize % bucketCount;
        long boundary = remainder * (baseSize + 1L);

        if (zeroBasedRow < boundary)
        {
            return (int)(zeroBasedRow / (baseSize + 1L)) + 1;
        }
        long remainingOffset = zeroBasedRow - boundary;
        return (int)(remainder + (remainingOffset / baseSize)) + 1;
    }

    public static double?[] MovingAverage(IReadOnlyList<double?> values, int precedingCount, int followingCount)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (precedingCount < 0 || followingCount < 0)
        {
            throw new StrataStorageException(
                "ST4343",
                $"Deslocamentos de moldura em MovingAverage devem ser >= 0 (preceding={precedingCount}, following={followingCount}).");
        }

        int n = values.Count;
        double[] prefixSum = new double[n + 1];
        int[] prefixCount = new int[n + 1];

        for (int i = 0; i < n; i++)
        {
            prefixSum[i + 1] = prefixSum[i];
            prefixCount[i + 1] = prefixCount[i];
            if (values[i].HasValue)
            {
                double val = values[i]!.Value;
                if (!double.IsFinite(val))
                {
                    throw new StrataStorageException("ST4344", $"Valor não finito '{val}' inválido em MovingAverage.");
                }
                prefixSum[i + 1] += val;
                prefixCount[i + 1]++;
            }
        }

        double?[] result = new double?[n];
        for (int i = 0; i < n; i++)
        {
            int start = System.Math.Max(0, i - precedingCount);
            int endExclusive = System.Math.Min(n, i + followingCount + 1);
            int frameCount = prefixCount[endExclusive] - prefixCount[start];
            result[i] = frameCount == 0 ? null : (prefixSum[endExclusive] - prefixSum[start]) / frameCount;
        }
        return result;
    }

    public static double?[] RunningSum(IReadOnlyList<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        double?[] result = new double?[values.Count];
        double acc = 0.0;
        bool hasSeenNonNull = false;

        for (int i = 0; i < values.Count; i++)
        {
            if (values[i].HasValue)
            {
                double val = values[i]!.Value;
                if (!double.IsFinite(val))
                {
                    throw new StrataStorageException("ST4344", $"Valor não finito '{val}' inválido em RunningSum.");
                }
                acc += val;
                hasSeenNonNull = true;
            }
            result[i] = hasSeenNonNull ? acc : null;
        }
        return result;
    }

    public static double?[] ZScores(IReadOnlyList<double?> values, bool sampleStdDev = true)
    {
        WelfordAccumulator stats = BuildAccumulator(values);
        double? mean = stats.Mean;
        double? stdDev = sampleStdDev ? stats.StdDevSample : stats.StdDevPopulation;
        double?[] result = new double?[values.Count];

        if (!mean.HasValue || !stdDev.HasValue || stdDev.Value == 0.0)
        {
            return result;
        }

        for (int i = 0; i < values.Count; i++)
        {
            if (values[i].HasValue)
            {
                result[i] = (values[i]!.Value - mean.Value) / stdDev.Value;
            }
        }
        return result;
    }

    private static WelfordAccumulator BuildAccumulator(IReadOnlyList<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        WelfordAccumulator acc = new();
        for (int i = 0; i < values.Count; i++)
        {
            acc.AddNullable(values[i]);
        }
        return acc;
    }

    private static List<double> ExtractSortedFiniteNonNulls(IReadOnlyList<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        List<double> list = new(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            if (!values[i].HasValue)
            {
                continue;
            }
            double val = values[i]!.Value;
            if (!double.IsFinite(val))
            {
                throw new StrataStorageException("ST4344", $"Valor não finito '{val}' inválido em cálculo de quantil.");
            }
            list.Add(val);
        }
        list.Sort();
        return list;
    }

    private static void ValidateQuantileFraction(double fraction)
    {
        if (!double.IsFinite(fraction) || fraction < 0.0 || fraction > 1.0)
        {
            throw new StrataStorageException("ST4341", $"Fração de percentil '{fraction}' deve estar no intervalo [0.0, 1.0].");
        }
    }

    private static void ValidateSortedPartition(IReadOnlyList<double> sortedValues)
    {
        ArgumentNullException.ThrowIfNull(sortedValues);
        for (int i = 0; i < sortedValues.Count; i++)
        {
            double val = sortedValues[i];
            if (double.IsNaN(val))
            {
                throw new StrataStorageException("ST4345", $"Valor NaN inválido na posição {i} da partição ordenada.");
            }
            if (i > 0 && val < sortedValues[i - 1])
            {
                throw new StrataStorageException("ST4345", "Valores da partição de janela devem estar ordenados de forma crescente.");
            }
        }
    }
}
