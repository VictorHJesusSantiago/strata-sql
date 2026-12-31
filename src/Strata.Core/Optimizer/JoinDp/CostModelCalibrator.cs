using System;
using System.Collections.Generic;

namespace Strata.Core.Optimizer.JoinDp;

public sealed record CostObservation(
    double RowsProcessed,
    double PagesRead,
    double MemoryBytesUsed,
    double ActualElapsedMs);

public sealed record CalibratedCostCoefficients(
    double StartupCostMs,
    double CpuRowCostMs,
    double IoPageCostMs,
    double MemoryByteCostMs,
    double RSquared,
    double MeanAbsoluteErrorMs,
    int SampleCount);

public sealed class CostModelCalibrator
{
    private const int FeatureCount = 4;
    private readonly double _ridgeLambda;
    private readonly int _minSamples;

    public CostModelCalibrator(double ridgeLambda = 1e-6, int minSamples = 4)
    {
        if (ridgeLambda < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ridgeLambda), "Ridge penalty must be non-negative.");
        }

        if (minSamples < FeatureCount)
        {
            throw new ArgumentOutOfRangeException(nameof(minSamples), $"Minimum samples must be at least {FeatureCount}.");
        }

        _ridgeLambda = ridgeLambda;
        _minSamples = minSamples;
    }

    public CalibratedCostCoefficients Calibrate(IReadOnlyList<CostObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count < _minSamples)
        {
            throw new ArgumentException($"At least {_minSamples} observations are required for calibration.", nameof(observations));
        }

        ValidateObservations(observations);

        double[] scales = ComputeFeatureScales(observations);
        var xtx = new double[FeatureCount, FeatureCount];
        var xty = new double[FeatureCount];

        foreach (CostObservation obs in observations)
        {
            double[] features =
            [
                1.0,
                obs.RowsProcessed / scales[1],
                obs.PagesRead / scales[2],
                obs.MemoryBytesUsed / scales[3]
            ];

            for (int i = 0; i < FeatureCount; i++)
            {
                xty[i] += features[i] * obs.ActualElapsedMs;
                for (int j = 0; j < FeatureCount; j++)
                {
                    xtx[i, j] += features[i] * features[j];
                }
            }
        }

        for (int i = 1; i < FeatureCount; i++)
        {
            xtx[i, i] += _ridgeLambda;
        }

        double[] scaledBeta = SolveLinearSystem(xtx, xty);
        double startup = Math.Max(0.0, scaledBeta[0]);
        double cpuCost = Math.Max(0.0, scaledBeta[1] / scales[1]);
        double ioCost = Math.Max(0.0, scaledBeta[2] / scales[2]);
        double memCost = Math.Max(0.0, scaledBeta[3] / scales[3]);

        (double rSquared, double mae) = ComputeFitMetrics(observations, startup, cpuCost, ioCost, memCost);

        return new CalibratedCostCoefficients(
            StartupCostMs: startup,
            CpuRowCostMs: cpuCost,
            IoPageCostMs: ioCost,
            MemoryByteCostMs: memCost,
            RSquared: rSquared,
            MeanAbsoluteErrorMs: mae,
            SampleCount: observations.Count);
    }

    public double PredictCostMs(
        CalibratedCostCoefficients coefficients,
        double rowsProcessed,
        double pagesRead,
        double memoryBytesUsed)
    {
        ArgumentNullException.ThrowIfNull(coefficients);
        if (rowsProcessed < 0.0 || pagesRead < 0.0 || memoryBytesUsed < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowsProcessed), "Input feature values must be non-negative.");
        }

        return coefficients.StartupCostMs
            + (coefficients.CpuRowCostMs * rowsProcessed)
            + (coefficients.IoPageCostMs * pagesRead)
            + (coefficients.MemoryByteCostMs * memoryBytesUsed);
    }

    public double ComputeMeanAbsolutePercentageError(
        CalibratedCostCoefficients coefficients,
        IReadOnlyList<CostObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(coefficients);
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count == 0)
        {
            throw new ArgumentException("Observations cannot be empty.", nameof(observations));
        }

        double totalPct = 0.0;
        int validCount = 0;
        foreach (CostObservation obs in observations)
        {
            if (obs.ActualElapsedMs <= 0.0)
            {
                continue;
            }

            double predicted = PredictCostMs(coefficients, obs.RowsProcessed, obs.PagesRead, obs.MemoryBytesUsed);
            totalPct += Math.Abs(obs.ActualElapsedMs - predicted) / obs.ActualElapsedMs;
            validCount++;
        }

        return validCount == 0 ? 0.0 : (totalPct / validCount) * 100.0;
    }

    public IReadOnlyList<CostObservation> FilterOutliersByResidual(
        CalibratedCostCoefficients coefficients,
        IReadOnlyList<CostObservation> observations,
        double maxZScore = 3.0)
    {
        ArgumentNullException.ThrowIfNull(coefficients);
        ArgumentNullException.ThrowIfNull(observations);
        if (maxZScore <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxZScore), "Max Z-score must be positive.");
        }

        if (observations.Count == 0)
        {
            return Array.Empty<CostObservation>();
        }

        var residuals = new double[observations.Count];
        double sum = 0.0;
        for (int i = 0; i < observations.Count; i++)
        {
            CostObservation obs = observations[i];
            double predicted = PredictCostMs(coefficients, obs.RowsProcessed, obs.PagesRead, obs.MemoryBytesUsed);
            residuals[i] = obs.ActualElapsedMs - predicted;
            sum += residuals[i];
        }

        double mean = sum / observations.Count;
        double variance = 0.0;
        for (int i = 0; i < residuals.Length; i++)
        {
            double diff = residuals[i] - mean;
            variance += diff * diff;
        }

        double stdDev = Math.Sqrt(variance / observations.Count);
        if (stdDev <= 1e-12)
        {
            return new List<CostObservation>(observations);
        }

        var filtered = new List<CostObservation>(observations.Count);
        for (int i = 0; i < observations.Count; i++)
        {
            double z = Math.Abs(residuals[i] - mean) / stdDev;
            if (z <= maxZScore)
            {
                filtered.Add(observations[i]);
            }
        }

        return filtered;
    }

    private static void ValidateObservations(IReadOnlyList<CostObservation> observations)
    {
        foreach (CostObservation obs in observations)
        {
            if (obs is null ||
                obs.RowsProcessed < 0.0 ||
                obs.PagesRead < 0.0 ||
                obs.MemoryBytesUsed < 0.0 ||
                obs.ActualElapsedMs < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(observations), "All observation values must be non-negative.");
            }
        }
    }

    private static double[] ComputeFeatureScales(IReadOnlyList<CostObservation> observations)
    {
        double maxRows = 1.0;
        double maxPages = 1.0;
        double maxMem = 1.0;

        foreach (CostObservation obs in observations)
        {
            maxRows = Math.Max(maxRows, obs.RowsProcessed);
            maxPages = Math.Max(maxPages, obs.PagesRead);
            maxMem = Math.Max(maxMem, obs.MemoryBytesUsed);
        }

        return [1.0, maxRows, maxPages, maxMem];
    }

    private static double[] SolveLinearSystem(double[,] a, double[] b)
    {
        int n = b.Length;
        var mat = (double[,])a.Clone();
        var rhs = (double[])b.Clone();

        for (int col = 0; col < n; col++)
        {
            int pivotRow = col;
            double maxAbs = Math.Abs(mat[col, col]);
            for (int row = col + 1; row < n; row++)
            {
                double val = Math.Abs(mat[row, col]);
                if (val > maxAbs)
                {
                    maxAbs = val;
                    pivotRow = row;
                }
            }

            if (maxAbs < 1e-12)
            {
                throw new InvalidOperationException("Observation matrix is singular or ill-conditioned.");
            }

            if (pivotRow != col)
            {
                for (int k = col; k < n; k++)
                {
                    (mat[col, k], mat[pivotRow, k]) = (mat[pivotRow, k], mat[col, k]);
                }

                (rhs[col], rhs[pivotRow]) = (rhs[pivotRow], rhs[col]);
            }

            double pivot = mat[col, col];
            for (int row = col + 1; row < n; row++)
            {
                double factor = mat[row, col] / pivot;
                for (int k = col; k < n; k++)
                {
                    mat[row, k] -= factor * mat[col, k];
                }

                rhs[row] -= factor * rhs[col];
            }
        }

        var x = new double[n];
        for (int row = n - 1; row >= 0; row--)
        {
            double sum = rhs[row];
            for (int k = row + 1; k < n; k++)
            {
                sum -= mat[row, k] * x[k];
            }

            x[row] = sum / mat[row, row];
        }

        return x;
    }

    private static (double RSquared, double Mae) ComputeFitMetrics(
        IReadOnlyList<CostObservation> observations,
        double startup,
        double cpuCost,
        double ioCost,
        double memCost)
    {
        double meanY = 0.0;
        foreach (CostObservation obs in observations)
        {
            meanY += obs.ActualElapsedMs;
        }

        meanY /= observations.Count;

        double ssTot = 0.0;
        double ssRes = 0.0;
        double absErr = 0.0;

        foreach (CostObservation obs in observations)
        {
            double predicted = startup
                + (cpuCost * obs.RowsProcessed)
                + (ioCost * obs.PagesRead)
                + (memCost * obs.MemoryBytesUsed);
            double error = obs.ActualElapsedMs - predicted;
            double totalDiff = obs.ActualElapsedMs - meanY;
            ssRes += error * error;
            ssTot += totalDiff * totalDiff;
            absErr += Math.Abs(error);
        }

        double rSquared = ssTot <= 1e-12 ? 1.0 : Math.Clamp(1.0 - (ssRes / ssTot), 0.0, 1.0);
        return (rSquared, absErr / observations.Count);
    }
}
