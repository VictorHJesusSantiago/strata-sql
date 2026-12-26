using System;

namespace Strata.Core.Buffer.Flush;

public enum WatermarkZone : byte
{
    Normal = 0,
    Low = 1,
    High = 2,
    Critical = 3
}

public sealed record WatermarkEvaluation(
    WatermarkZone Zone,
    int DirtyFrames,
    int TotalFrames,
    double DirtyRatio,
    long OldestDirtyLsn,
    long CurrentWalLsn,
    long LsnLag,
    double DirtyRatePagesPerTick,
    double FlushRatePagesPerTick,
    int RecommendedFlushPages,
    bool RequiresForegroundThrottle,
    bool RequiresUrgentCheckpoint);

public sealed class DirtyPageWatermarkController
{
    private readonly int _totalFrames;
    private double _lowRatio;
    private double _highRatio;
    private double _criticalRatio;
    private readonly double _hysteresisBand;
    private readonly long _maxWalLsnLag;
    private readonly double _ewmaAlpha;

    private WatermarkZone _currentZone = WatermarkZone.Normal;
    private double _dirtyRateEwma;
    private double _flushRateEwma;
    private bool _hasRateSample;
    private double _peakDirtyRatio;
    private long _evaluationCount;
    private long _zoneTransitionCount;

    public DirtyPageWatermarkController(
        int totalFrames,
        double lowRatio = 0.25,
        double highRatio = 0.60,
        double criticalRatio = 0.85,
        double hysteresisBand = 0.05,
        long maxWalLsnLag = 10_000,
        double ewmaAlpha = 0.30)
    {
        if (totalFrames < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(totalFrames), "Total frames must be positive.");
        }
        if (maxWalLsnLag < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWalLsnLag), "Max WAL LSN lag must be positive.");
        }
        if (!double.IsFinite(ewmaAlpha) || ewmaAlpha <= 0.0 || ewmaAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ewmaAlpha), "EWMA alpha must be in (0, 1].");
        }

        ValidateRatios(lowRatio, highRatio, criticalRatio, hysteresisBand);

        _totalFrames = totalFrames;
        _lowRatio = lowRatio;
        _highRatio = highRatio;
        _criticalRatio = criticalRatio;
        _hysteresisBand = hysteresisBand;
        _maxWalLsnLag = maxWalLsnLag;
        _ewmaAlpha = ewmaAlpha;
    }

    public int TotalFrames => _totalFrames;
    public double LowRatio => _lowRatio;
    public double HighRatio => _highRatio;
    public double CriticalRatio => _criticalRatio;
    public double HysteresisBand => _hysteresisBand;
    public long MaxWalLsnLag => _maxWalLsnLag;
    public double EwmaAlpha => _ewmaAlpha;
    public WatermarkZone CurrentZone => _currentZone;
    public double DirtyRateEwma => _dirtyRateEwma;
    public double FlushRateEwma => _flushRateEwma;
    public double PeakDirtyRatio => _peakDirtyRatio;
    public long EvaluationCount => _evaluationCount;
    public long ZoneTransitionCount => _zoneTransitionCount;
    public int LowFrameThreshold => (int)Math.Ceiling(_totalFrames * _lowRatio);
    public int HighFrameThreshold => (int)Math.Ceiling(_totalFrames * _highRatio);
    public int CriticalFrameThreshold => (int)Math.Ceiling(_totalFrames * _criticalRatio);

    public void UpdateWatermarks(double lowRatio, double highRatio, double criticalRatio)
    {
        ValidateRatios(lowRatio, highRatio, criticalRatio, _hysteresisBand);
        _lowRatio = lowRatio;
        _highRatio = highRatio;
        _criticalRatio = criticalRatio;
    }

    public WatermarkEvaluation Evaluate(
        int dirtyFrames,
        long currentWalLsn,
        long oldestDirtyLsn,
        double elapsedTicks = 1.0,
        int newlyDirtiedPages = 0,
        int flushedPages = 0)
    {
        if (dirtyFrames < 0 || dirtyFrames > _totalFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dirtyFrames),
                $"Dirty frames must be in [0..{_totalFrames}].");
        }
        if (currentWalLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentWalLsn), "Current WAL LSN cannot be negative.");
        }
        if (oldestDirtyLsn < 0 || oldestDirtyLsn > currentWalLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(oldestDirtyLsn),
                "Oldest dirty LSN must be in [0..currentWalLsn].");
        }
        if (!double.IsFinite(elapsedTicks) || elapsedTicks <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(elapsedTicks), "Elapsed ticks must be positive and finite.");
        }
        if (newlyDirtiedPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newlyDirtiedPages), "Newly dirtied pages cannot be negative.");
        }
        if (flushedPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flushedPages), "Flushed pages cannot be negative.");
        }

        double instDirtyRate = newlyDirtiedPages / elapsedTicks;
        double instFlushRate = flushedPages / elapsedTicks;
        if (!_hasRateSample)
        {
            _dirtyRateEwma = instDirtyRate;
            _flushRateEwma = instFlushRate;
            _hasRateSample = true;
        }
        else
        {
            _dirtyRateEwma = (_ewmaAlpha * instDirtyRate) + ((1.0 - _ewmaAlpha) * _dirtyRateEwma);
            _flushRateEwma = (_ewmaAlpha * instFlushRate) + ((1.0 - _ewmaAlpha) * _flushRateEwma);
        }

        double dirtyRatio = (double)dirtyFrames / _totalFrames;
        _evaluationCount += 1;
        if (dirtyRatio > _peakDirtyRatio)
        {
            _peakDirtyRatio = dirtyRatio;
        }

        WatermarkZone nextZone = ResolveZoneWithHysteresis(dirtyRatio);
        if (nextZone != _currentZone)
        {
            _zoneTransitionCount += 1;
            _currentZone = nextZone;
        }

        long lsnLag = dirtyFrames == 0 ? 0L : currentWalLsn - oldestDirtyLsn;
        double walPressure = Math.Clamp((double)lsnLag / _maxWalLsnLag, 0.0, 2.0);
        int recommendedFlush = ComputeRecommendedFlushPages(dirtyFrames, dirtyRatio, walPressure, nextZone);
        bool requiresThrottle = nextZone == WatermarkZone.Critical || walPressure >= 1.25;
        bool requiresCheckpoint = lsnLag >= _maxWalLsnLag;

        return new WatermarkEvaluation(
            nextZone,
            dirtyFrames,
            _totalFrames,
            dirtyRatio,
            oldestDirtyLsn,
            currentWalLsn,
            lsnLag,
            _dirtyRateEwma,
            _flushRateEwma,
            recommendedFlush,
            requiresThrottle,
            requiresCheckpoint);
    }

    public int ComputeTargetPagesToClean(int dirtyFrames, double targetDirtyRatio)
    {
        if (dirtyFrames < 0 || dirtyFrames > _totalFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dirtyFrames),
                $"Dirty frames must be in [0..{_totalFrames}].");
        }
        if (!double.IsFinite(targetDirtyRatio) || targetDirtyRatio < 0.0 || targetDirtyRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetDirtyRatio), "Target ratio must be in [0, 1].");
        }

        int allowedDirty = (int)Math.Floor(_totalFrames * targetDirtyRatio);
        return Math.Max(0, dirtyFrames - allowedDirty);
    }

    public bool ShouldStallForegroundWriter(int dirtyFrames, long currentWalLsn, long oldestDirtyLsn)
    {
        if (dirtyFrames < 0 || dirtyFrames > _totalFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dirtyFrames),
                $"Dirty frames must be in [0..{_totalFrames}].");
        }
        if (currentWalLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentWalLsn), "Current WAL LSN cannot be negative.");
        }
        if (oldestDirtyLsn < 0 || oldestDirtyLsn > currentWalLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(oldestDirtyLsn),
                "Oldest dirty LSN must be in [0..currentWalLsn].");
        }

        if (dirtyFrames == 0)
        {
            return false;
        }
        if (dirtyFrames >= CriticalFrameThreshold)
        {
            return true;
        }
        long lag = currentWalLsn - oldestDirtyLsn;
        return lag >= (long)Math.Ceiling(_maxWalLsnLag * 1.25);
    }

    public void ResetTelemetry()
    {
        _currentZone = WatermarkZone.Normal;
        _dirtyRateEwma = 0.0;
        _flushRateEwma = 0.0;
        _hasRateSample = false;
        _peakDirtyRatio = 0.0;
        _evaluationCount = 0;
        _zoneTransitionCount = 0;
    }

    private WatermarkZone ResolveZoneWithHysteresis(double dirtyRatio)
    {
        if (dirtyRatio >= _criticalRatio)
        {
            return WatermarkZone.Critical;
        }

        double criticalExit = _criticalRatio - _hysteresisBand;
        if (_currentZone == WatermarkZone.Critical && dirtyRatio >= criticalExit)
        {
            return WatermarkZone.Critical;
        }

        if (dirtyRatio >= _highRatio)
        {
            return WatermarkZone.High;
        }

        double highExit = _highRatio - _hysteresisBand;
        if ((_currentZone == WatermarkZone.High || _currentZone == WatermarkZone.Critical)
            && dirtyRatio >= highExit)
        {
            return WatermarkZone.High;
        }

        if (dirtyRatio >= _lowRatio)
        {
            return WatermarkZone.Low;
        }

        double lowExit = _lowRatio - _hysteresisBand;
        if (_currentZone != WatermarkZone.Normal && dirtyRatio >= lowExit)
        {
            return WatermarkZone.Low;
        }

        return WatermarkZone.Normal;
    }

    private int ComputeRecommendedFlushPages(
        int dirtyFrames,
        double dirtyRatio,
        double walPressure,
        WatermarkZone zone)
    {
        if (dirtyFrames == 0)
        {
            return 0;
        }

        double netDirtyRate = Math.Max(0.0, _dirtyRateEwma - _flushRateEwma);
        int planned = 0;

        if (zone == WatermarkZone.Normal)
        {
            if (walPressure >= 0.70)
            {
                planned = Math.Max(1, (int)Math.Ceiling(dirtyFrames * 0.15 * walPressure));
            }
        }
        else if (zone == WatermarkZone.Low)
        {
            double lowFloor = Math.Max(0.0, _lowRatio - _hysteresisBand);
            double span = Math.Max(1e-6, _highRatio - lowFloor);
            double ramp = Math.Clamp((dirtyRatio - lowFloor) / span, 0.10, 1.0);
            int surplus = Math.Max(1, dirtyFrames - (int)Math.Floor(_totalFrames * lowFloor));
            planned = Math.Max(1, (int)Math.Ceiling((surplus * ramp) + netDirtyRate));
        }
        else if (zone == WatermarkZone.High)
        {
            double highFloor = Math.Max(0.0, _highRatio - _hysteresisBand);
            double span = Math.Max(1e-6, _criticalRatio - highFloor);
            double ramp = Math.Clamp((dirtyRatio - highFloor) / span, 0.0, 1.0);
            int surplus = Math.Max(1, dirtyFrames - LowFrameThreshold);
            planned = Math.Max(1, (int)Math.Ceiling((surplus * (0.50 + (0.50 * ramp))) + (netDirtyRate * 1.25)));
        }
        else
        {
            int targetLow = LowFrameThreshold / 2;
            int surplus = Math.Max(1, dirtyFrames - targetLow);
            planned = Math.Max(1, surplus + (int)Math.Ceiling(netDirtyRate * 1.50));
        }

        if (walPressure >= 1.0)
        {
            int walBoost = (int)Math.Ceiling(dirtyFrames * Math.Min(1.0, walPressure * 0.40));
            planned = Math.Max(planned, walBoost);
        }

        return Math.Clamp(planned, 0, dirtyFrames);
    }

    private static void ValidateRatios(
        double lowRatio,
        double highRatio,
        double criticalRatio,
        double hysteresisBand)
    {
        if (!double.IsFinite(lowRatio) || lowRatio <= 0.0 || lowRatio >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lowRatio), "Low watermark ratio must be in (0, 1).");
        }
        if (!double.IsFinite(highRatio) || highRatio <= lowRatio || highRatio >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(highRatio), "High watermark ratio must be in (lowRatio, 1).");
        }
        if (!double.IsFinite(criticalRatio) || criticalRatio <= highRatio || criticalRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(criticalRatio),
                "Critical watermark ratio must be in (highRatio, 1].");
        }
        if (!double.IsFinite(hysteresisBand)
            || hysteresisBand < 0.0
            || hysteresisBand > lowRatio
            || (highRatio - hysteresisBand) <= lowRatio
            || (criticalRatio - hysteresisBand) <= highRatio)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hysteresisBand),
                "Hysteresis band must be non-negative and must not overlap adjacent watermark zones.");
        }
    }
}
