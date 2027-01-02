using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.TimeSeries.Queries;
using Xunit;

namespace Strata.Core.Tests.TimeSeries.Queries;

public sealed class TsQueriesTests
{
    [Fact]
    public void TimeBucketGapFiller_AlignsPositiveAndNegativeTimestamps()
    {
        Assert.Equal(1000, TimeBucketGapFiller.AlignToBucket(1499, 1000));
        Assert.Equal(1000, TimeBucketGapFiller.AlignToBucket(1000, 1000));
        Assert.Equal(-1000, TimeBucketGapFiller.AlignToBucket(-1, 1000));
        Assert.Equal(200, TimeBucketGapFiller.AlignToBucket(650, 500, originMs: 200));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeBucketGapFiller.AlignToBucket(100, 0));
    }

    [Fact]
    public void TimeBucketGapFiller_FillsGapsAndComputesAggregations()
    {
        TimeBucketGapFiller filler = new();
        List<TimeBucketGapFiller.RawPoint> points = new()
        {
            new(100, 10.0),
            new(900, 20.0),
            new(3100, 30.0),
            new(5200, 99.0)
        };

        TimeBucketGapFiller.GapFillOptions options = new(
            RangeStartMs: 0,
            RangeEndMs: 4000,
            BucketWidthMs: 1000,
            Aggregation: TimeBucketGapFiller.AggregationMode.Average,
            Strategy: TimeBucketGapFiller.GapFillStrategy.Constant,
            ConstantFillValue: -1.0);

        TimeBucketGapFiller.GapFillResult result = filler.FillGaps(points, options);

        Assert.Equal(5, result.Buckets.Count);
        Assert.Equal(2, result.ObservedBucketCount);
        Assert.Equal(3, result.FilledBucketCount);
        Assert.Equal(1, result.OutOfRangePointCount);
        Assert.Equal(15.0, result.Buckets[0].Value);
        Assert.Equal(-1.0, result.Buckets[1].Value);
        Assert.True(result.Buckets[1].IsGapFilled);
        Assert.Equal(30.0, result.Buckets[3].Value);
        Assert.Equal(0.4, filler.ComputeBucketCoverage(result.Buckets), 6);

        IReadOnlyList<TimeBucketGapFiller.GapSpan> gaps = filler.FindGapRanges(result.Buckets);
        Assert.Equal(2, gaps.Count);
        Assert.Equal(new TimeBucketGapFiller.GapSpan(1000, 2000, 2), gaps[0]);
        Assert.Equal(new TimeBucketGapFiller.GapSpan(4000, 4000, 1), gaps[1]);
    }

    [Fact]
    public void TimeBucketGapFiller_RejectsInvalidOptionsAndNonFiniteValues()
    {
        TimeBucketGapFiller filler = new();
        List<TimeBucketGapFiller.RawPoint> points = new() { new(0, double.NaN) };
        TimeBucketGapFiller.GapFillOptions valid = new(0, 1000, 500);

        Assert.Throws<ArgumentException>(() => filler.FillGaps(points, valid));
        Assert.Throws<ArgumentException>(() =>
            filler.FillGaps(Array.Empty<TimeBucketGapFiller.RawPoint>(), new TimeBucketGapFiller.GapFillOptions(1000, 0, 500)));
        Assert.Throws<ArgumentException>(() =>
            filler.FillGaps(
                Array.Empty<TimeBucketGapFiller.RawPoint>(),
                new TimeBucketGapFiller.GapFillOptions(0, 1000, 500, Strategy: TimeBucketGapFiller.GapFillStrategy.Constant, ConstantFillValue: double.PositiveInfinity)));
    }

    [Fact]
    public void LastObservationCarryForward_CarriesAndExpiresCorrectly()
    {
        LastObservationCarryForward locf = new();
        List<LastObservationCarryForward.Sample> samples = new()
        {
            new(0, null),
            new(100, 42.0),
            new(200, null),
            new(350, null),
            new(500, null),
            new(600, 99.0)
        };

        LastObservationCarryForward.LocfResult result = locf.Apply(
            samples,
            new LastObservationCarryForward.LocfOptions(MaxCarryDistanceMs: 250));

        Assert.Equal(2, result.ObservedCount);
        Assert.Equal(2, result.CarriedCount);
        Assert.Equal(1, result.ExpiredCount);
        Assert.Null(result.Points[0].Value);
        Assert.Equal(42.0, result.Points[2].Value);
        Assert.True(result.Points[2].IsCarried);
        Assert.Equal(100, result.Points[2].StalenessMs);
        Assert.Equal(42.0, result.Points[3].Value);
        Assert.Null(result.Points[4].Value);
        Assert.Equal(2, locf.MaxConsecutiveCarries(result.Points));
    }

    [Fact]
    public void LastObservationCarryForward_PartitionsBySeriesAndValidatesOrder()
    {
        LastObservationCarryForward locf = new();
        List<LastObservationCarryForward.SeriesSample> entries = new()
        {
            new("cpu", 200, null),
            new("cpu", 100, 0.75),
            new("mem", 100, 512.0),
            new("mem", 200, null)
        };

        IReadOnlyDictionary<string, LastObservationCarryForward.LocfResult> grouped = locf.ApplyBySeries(
            entries,
            new LastObservationCarryForward.LocfOptions(SortByTimestamp: true));

        Assert.Equal(0.75, grouped["cpu"].Points[1].Value);
        Assert.Equal(512.0, grouped["mem"].Points[1].Value);

        List<LastObservationCarryForward.Sample> unsorted = new() { new(200, 1.0), new(100, 2.0) };
        Assert.Throws<ArgumentException>(() => locf.Apply(unsorted));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            locf.Apply(Array.Empty<LastObservationCarryForward.Sample>(), new LastObservationCarryForward.LocfOptions(MaxCarryDistanceMs: -5)));
    }

    [Fact]
    public void LinearInterpolateGap_InterpolatesAndHandlesMaxGapAndExtrapolation()
    {
        LinearInterpolateGap interpolator = new();
        List<LinearInterpolateGap.DataPoint> points = new()
        {
            new(0, null),
            new(100, 10.0),
            new(200, null),
            new(300, null),
            new(400, 40.0),
            new(500, null)
        };

        LinearInterpolateGap.InterpolationResult result = interpolator.Interpolate(
            points,
            new LinearInterpolateGap.InterpolationOptions(
                LeadingMode: LinearInterpolateGap.BoundaryMode.Linear,
                TrailingMode: LinearInterpolateGap.BoundaryMode.Clamp));

        Assert.Equal(2, result.ObservedCount);
        Assert.Equal(2, result.InterpolatedCount);
        Assert.Equal(2, result.ExtrapolatedCount);
        Assert.Equal(0, result.RemainingNullCount);
        Assert.Equal(0.0, result.Points[0].Value!.Value, 6);
        Assert.Equal(20.0, result.Points[2].Value!.Value, 6);
        Assert.Equal(30.0, result.Points[3].Value!.Value, 6);
        Assert.Equal(40.0, result.Points[5].Value!.Value, 6);

        LinearInterpolateGap.InterpolationResult limited = interpolator.Interpolate(
            points,
            new LinearInterpolateGap.InterpolationOptions(MaxGapDurationMs: 100));
        Assert.Null(limited.Points[2].Value);
        Assert.Null(limited.Points[3].Value);
    }

    [Fact]
    public void LinearInterpolateGap_EvaluatesResamplesAndComputesError()
    {
        LinearInterpolateGap interpolator = new();
        List<LinearInterpolateGap.DataPoint> observed = new()
        {
            new(0, 0.0),
            new(100, 10.0),
            new(200, 30.0)
        };

        Assert.Equal(5.0, interpolator.EvaluateAt(observed, 50)!.Value, 6);
        Assert.Equal(20.0, interpolator.EvaluateAt(observed, 150)!.Value, 6);
        Assert.Equal(0.1, interpolator.ComputeSegmentSlope(observed[0], observed[1]), 6);

        IReadOnlyList<LinearInterpolateGap.InterpolatedPoint> resampled = interpolator.ResampleUniform(observed, 0, 200, 50);
        Assert.Equal(5, resampled.Count);
        Assert.Equal(5.0, resampled[1].Value!.Value, 6);

        LinearInterpolateGap.ErrorMetrics error = interpolator.CalculateError(
            new[] { new LinearInterpolateGap.DataPoint(0, 0.0), new LinearInterpolateGap.DataPoint(50, 6.0) },
            new[]
            {
                new LinearInterpolateGap.InterpolatedPoint(0, 0.0, false, false),
                new LinearInterpolateGap.InterpolatedPoint(50, 5.0, true, false)
            });
        Assert.Equal(0.5, error.MeanAbsoluteError, 6);
        Assert.Equal(Math.Sqrt(0.5), error.RootMeanSquareError, 6);
        Assert.Throws<ArgumentException>(() => interpolator.ComputeSegmentSlope(observed[0], observed[0]));
    }

    [Fact]
    public void MovingAverageEvaluator_ComputesSmaEmaWmaTimeWindowAndBands()
    {
        MovingAverageEvaluator evaluator = new();
        double?[] values = new double?[] { 10.0, 20.0, 30.0, 40.0, 50.0 };

        IReadOnlyList<double?> sma = evaluator.EvaluateSma(values, windowSize: 3, minPeriods: 2);
        Assert.Null(sma[0]);
        Assert.Equal(15.0, sma[1]!.Value, 6);
        Assert.Equal(20.0, sma[2]!.Value, 6);
        Assert.Equal(40.0, sma[4]!.Value, 6);

        IReadOnlyList<double?> ema = evaluator.EvaluateEma(values, alpha: 0.5);
        Assert.Equal(10.0, ema[0]!.Value, 6);
        Assert.Equal(15.0, ema[1]!.Value, 6);
        Assert.Equal(22.5, ema[2]!.Value, 6);

        IReadOnlyList<double?> wma = evaluator.EvaluateLinearWma(values, windowSize: 3);
        Assert.Null(wma[1]);
        Assert.Equal((10.0 + 40.0 + 90.0) / 6.0, wma[2]!.Value, 6);

        List<MovingAverageEvaluator.TimedValue> timed = new()
        {
            new(0, 10.0),
            new(500, 20.0),
            new(1500, 40.0)
        };
        IReadOnlyList<double?> timeAvg = evaluator.EvaluateTimeWindow(timed, windowDurationMs: 1000);
        Assert.Equal(10.0, timeAvg[0]!.Value, 6);
        Assert.Equal(15.0, timeAvg[1]!.Value, 6);
        Assert.Equal(30.0, timeAvg[2]!.Value, 6);

        IReadOnlyList<MovingAverageEvaluator.BandPoint> bands = evaluator.EvaluateBands(values, windowSize: 3, multiplier: 2.0, minPeriods: 3);
        Assert.Null(bands[1].Mean);
        Assert.Equal(20.0, bands[2].Mean!.Value, 6);
        Assert.True(bands[2].Upper!.Value > bands[2].Mean!.Value);
        Assert.True(bands[2].Lower!.Value < bands[2].Mean!.Value);
    }

    [Fact]
    public void MovingAverageEvaluator_RejectsInvalidParameters()
    {
        MovingAverageEvaluator evaluator = new();
        double?[] values = new double?[] { 1.0, 2.0 };

        Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.EvaluateSma(values, windowSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.EvaluateSma(values, windowSize: 2, minPeriods: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.EvaluateEma(values, alpha: 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.EvaluateEmaBySpan(values, span: 0));
        Assert.Throws<ArgumentException>(() => evaluator.EvaluateSma(new double?[] { double.PositiveInfinity }, 1));
    }

    [Fact]
    public void RateDeltaCalculator_HandlesCounterResetsWrapAroundAndAcceleration()
    {
        RateDeltaCalculator calculator = new();
        List<RateDeltaCalculator.MetricPoint> counter = new()
        {
            new(0, 100.0),
            new(1000, 150.0),
            new(2000, 20.0),
            new(3000, 60.0)
        };

        IReadOnlyList<RateDeltaCalculator.RatePoint> rates = calculator.CalculateRates(
            counter,
            new RateDeltaCalculator.RateOptions(UnitScaleMs: 1000.0, ResetMode: RateDeltaCalculator.CounterResetMode.AssumeResetToZero));

        Assert.Null(rates[0].RatePerUnit);
        Assert.Equal(50.0, rates[1].RatePerUnit!.Value, 6);
        Assert.True(rates[2].ResetDetected);
        Assert.Equal(20.0, rates[2].RatePerUnit!.Value, 6);
        Assert.Equal(40.0, rates[3].RatePerUnit!.Value, 6);

        double increase = calculator.CalculateCounterIncrease(counter, RateDeltaCalculator.CounterResetMode.AssumeResetToZero);
        Assert.Equal(110.0, increase, 6);

        double wrapIncrease = calculator.CalculateCounterIncrease(
            new[] { new RateDeltaCalculator.MetricPoint(0, 90.0), new RateDeltaCalculator.MetricPoint(1000, 15.0) },
            RateDeltaCalculator.CounterResetMode.WrapAround,
            wrapAroundMaxValue: 100.0);
        Assert.Equal(25.0, wrapIncrease, 6);

        double? instant = calculator.CalculateInstantRate(counter, lookbackWindowMs: 2000);
        Assert.Equal(30.0, instant!.Value, 6);

        IReadOnlyList<double?> pct = calculator.CalculatePercentChanges(new[]
        {
            new RateDeltaCalculator.MetricPoint(0, 0.0),
            new RateDeltaCalculator.MetricPoint(1000, 50.0),
            new RateDeltaCalculator.MetricPoint(2000, 75.0)
        }, zeroDenominatorFallback: 0.0);
        Assert.Equal(0.0, pct[1]!.Value, 6);
        Assert.Equal(50.0, pct[2]!.Value, 6);

        IReadOnlyList<double?> accel = calculator.CalculateAcceleration(new[]
        {
            new RateDeltaCalculator.MetricPoint(0, 0.0),
            new RateDeltaCalculator.MetricPoint(1000, 10.0),
            new RateDeltaCalculator.MetricPoint(2000, 30.0)
        });
        Assert.Equal(10.0, accel[2]!.Value, 6);
    }

    [Fact]
    public void RateDeltaCalculator_RejectsInvalidInputs()
    {
        RateDeltaCalculator calculator = new();
        List<RateDeltaCalculator.MetricPoint> unordered = new() { new(1000, 5.0), new(500, 6.0) };

        Assert.Throws<ArgumentException>(() => calculator.CalculateDeltas(unordered));
        Assert.Throws<ArgumentException>(() =>
            calculator.CalculateDeltas(Array.Empty<RateDeltaCalculator.MetricPoint>(), RateDeltaCalculator.CounterResetMode.WrapAround));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            calculator.CalculateRates(Array.Empty<RateDeltaCalculator.MetricPoint>(), new RateDeltaCalculator.RateOptions(UnitScaleMs: 0.0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            calculator.CalculateInstantRate(Array.Empty<RateDeltaCalculator.MetricPoint>(), lookbackWindowMs: 0));
    }
}
