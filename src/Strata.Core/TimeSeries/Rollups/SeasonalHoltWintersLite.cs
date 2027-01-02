using System;
using System.Collections.Generic;

namespace Strata.Core.TimeSeries.Rollups;

public enum SeasonalityMode
{
    Additive,
    Multiplicative
}

public sealed record ForecastPoint(
    int StepAhead,
    double Predicted,
    double LowerBound,
    double UpperBound);

public sealed record ForecastErrorMetrics(
    int SampleCount,
    double Mae,
    double Rmse,
    double MapePercent);

public sealed class SeasonalHoltWintersLite
{
    private readonly double _alpha;
    private readonly double _beta;
    private readonly double _gamma;
    private readonly int _seasonLength;
    private readonly SeasonalityMode _mode;
    private readonly double[] _seasonals;

    private bool _initialized;
    private double _level;
    private double _trend;
    private int _stepIndex;
    private int _errorCount;
    private double _absErrorSum;
    private double _sqErrorSum;
    private double _apeSum;
    private int _apeCount;

    public bool IsInitialized => _initialized;
    public int SeasonLength => _seasonLength;
    public SeasonalityMode Mode => _mode;
    public double Level => _level;
    public double Trend => _trend;
    public int ObservationsProcessed => _stepIndex;

    public SeasonalHoltWintersLite(
        int seasonLength,
        double alpha = 0.3,
        double beta = 0.1,
        double gamma = 0.2,
        SeasonalityMode mode = SeasonalityMode.Additive)
    {
        if (seasonLength < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(seasonLength), "Season length must be at least 2.");
        }

        ValidateSmoothingParameter(alpha, nameof(alpha));
        ValidateSmoothingParameter(beta, nameof(beta));
        ValidateSmoothingParameter(gamma, nameof(gamma));

        _seasonLength = seasonLength;
        _alpha = alpha;
        _beta = beta;
        _gamma = gamma;
        _mode = mode;
        _seasonals = new double[seasonLength];
    }

    public void Initialize(IReadOnlyList<double> initialValues)
    {
        ArgumentNullException.ThrowIfNull(initialValues);
        if (initialValues.Count < _seasonLength * 2)
        {
            throw new ArgumentException(
                $"At least {_seasonLength * 2} values (two full seasons) are required to initialize.",
                nameof(initialValues));
        }

        double sumFirstSeason = 0.0;
        double sumSecondSeason = 0.0;
        for (int i = 0; i < _seasonLength; i++)
        {
            double v1 = EnsureFinite(initialValues[i], nameof(initialValues));
            double v2 = EnsureFinite(initialValues[_seasonLength + i], nameof(initialValues));
            if (_mode == SeasonalityMode.Multiplicative && (v1 <= 0.0 || v2 <= 0.0))
            {
                throw new ArgumentException("Multiplicative seasonality requires strictly positive values.", nameof(initialValues));
            }
            sumFirstSeason += v1;
            sumSecondSeason += v2;
        }

        double avgFirst = sumFirstSeason / _seasonLength;
        double avgSecond = sumSecondSeason / _seasonLength;
        _level = avgFirst;
        _trend = (avgSecond - avgFirst) / _seasonLength;

        for (int i = 0; i < _seasonLength; i++)
        {
            _seasonals[i] = _mode == SeasonalityMode.Additive
                ? initialValues[i] - avgFirst
                : initialValues[i] / avgFirst;
        }

        _initialized = true;
        _stepIndex = 0;
        ResetErrorMetrics();

        for (int i = 0; i < initialValues.Count; i++)
        {
            Update(initialValues[i]);
        }
    }

    public double Update(double observed)
    {
        EnsureInitialized();
        EnsureFinite(observed, nameof(observed));
        if (_mode == SeasonalityMode.Multiplicative && observed <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(observed), "Multiplicative mode requires strictly positive observations.");
        }

        int sIdx = _stepIndex % _seasonLength;
        double prevSeasonal = _seasonals[sIdx];
        double prediction = ComputePrediction(1, prevSeasonal);

        double error = observed - prediction;
        _errorCount++;
        _absErrorSum += Math.Abs(error);
        _sqErrorSum += error * error;
        if (Math.Abs(observed) > 1e-12)
        {
            _apeSum += Math.Abs(error / observed) * 100.0;
            _apeCount++;
        }

        double prevLevel = _level;
        if (_mode == SeasonalityMode.Additive)
        {
            _level = _alpha * (observed - prevSeasonal) + (1.0 - _alpha) * (_level + _trend);
            _trend = _beta * (_level - prevLevel) + (1.0 - _beta) * _trend;
            _seasonals[sIdx] = _gamma * (observed - _level) + (1.0 - _gamma) * prevSeasonal;
        }
        else
        {
            double safeSeasonal = Math.Abs(prevSeasonal) < 1e-12 ? 1.0 : prevSeasonal;
            _level = _alpha * (observed / safeSeasonal) + (1.0 - _alpha) * (_level + _trend);
            _trend = _beta * (_level - prevLevel) + (1.0 - _beta) * _trend;
            double safeLevel = Math.Abs(_level) < 1e-12 ? 1.0 : _level;
            _seasonals[sIdx] = _gamma * (observed / safeLevel) + (1.0 - _gamma) * prevSeasonal;
        }

        _stepIndex++;
        return prediction;
    }

    public IReadOnlyList<ForecastPoint> Forecast(int horizon, double zMultiplier = 1.96)
    {
        EnsureInitialized();
        if (horizon <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(horizon), "Forecast horizon must be positive.");
        }
        if (zMultiplier < 0.0 || double.IsNaN(zMultiplier) || double.IsInfinity(zMultiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(zMultiplier), "Z multiplier must be non-negative and finite.");
        }

        double rmse = _errorCount == 0 ? 0.0 : Math.Sqrt(_sqErrorSum / _errorCount);
        ForecastPoint[] points = new ForecastPoint[horizon];
        for (int h = 1; h <= horizon; h++)
        {
            int sIdx = (_stepIndex + h - 1) % _seasonLength;
            double predicted = ComputePrediction(h, _seasonals[sIdx]);
            double margin = zMultiplier * rmse * Math.Sqrt(h);
            points[h - 1] = new ForecastPoint(h, predicted, predicted - margin, predicted + margin);
        }
        return points;
    }

    public ForecastErrorMetrics GetErrorMetrics()
    {
        if (_errorCount == 0)
        {
            return new ForecastErrorMetrics(0, 0.0, 0.0, 0.0);
        }

        double mae = _absErrorSum / _errorCount;
        double rmse = Math.Sqrt(_sqErrorSum / _errorCount);
        double mape = _apeCount == 0 ? 0.0 : _apeSum / _apeCount;
        return new ForecastErrorMetrics(_errorCount, mae, rmse, mape);
    }

    public void ResetErrorMetrics()
    {
        _errorCount = 0;
        _absErrorSum = 0.0;
        _sqErrorSum = 0.0;
        _apeSum = 0.0;
        _apeCount = 0;
    }

    private double ComputePrediction(int stepAhead, double seasonal)
    {
        double baseline = _level + stepAhead * _trend;
        return _mode == SeasonalityMode.Additive ? baseline + seasonal : baseline * seasonal;
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("Model must be initialized before updating or forecasting.");
        }
    }

    private static void ValidateSmoothingParameter(double value, string paramName)
    {
        if (double.IsNaN(value) || value <= 0.0 || value >= 1.0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Smoothing parameter must be strictly between 0 and 1.");
        }
    }

    private static double EnsureFinite(double value, string paramName)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentException("Value must be finite.", paramName);
        }
        return value;
    }
}
