using System;

namespace Strata.Core.Buffer.Flush;

public enum IoWorkloadClass : byte
{
    ForegroundRead = 0,
    CheckpointFlush = 1,
    BackgroundFlush = 2,
    PrefetchRead = 3
}

public sealed record IoThrottleDecision(
    bool Allowed,
    int GrantedBytes,
    int GrantedOps,
    long WaitMs,
    double EffectiveBytesPerSec,
    double EffectiveIops);

public sealed record IoThrottleStats(
    double CurrentBytesPerSec,
    double CurrentIops,
    double AvailableByteTokens,
    double AvailableIopsTokens,
    double EwmaLatencyMicros,
    long AllowedOps,
    long ThrottledOps,
    long TotalBytesGranted,
    int ScaleDownEvents,
    int ScaleUpEvents,
    double ManualThrottleFactor);

public sealed class IoThrottleController
{
    private readonly double _minBytesPerSec;
    private readonly double _baseBytesPerSec;
    private readonly double _maxBytesPerSec;
    private readonly double _burstBytes;
    private readonly double _minIops;
    private readonly double _baseIops;
    private readonly double _maxIops;
    private readonly double _burstIops;
    private readonly double _backgroundReserveRatio;
    private readonly long _targetLatencyMicros;
    private readonly long _criticalLatencyMicros;

    private double _currentBytesPerSec;
    private double _currentIops;
    private double _manualFactor = 1.0;
    private double _byteTokens;
    private double _iopsTokens;
    private long _lastRefillMs;
    private bool _clockInitialized;
    private double _ewmaLatencyMicros;
    private bool _hasLatencySample;

    private long _allowedOps;
    private long _throttledOps;
    private long _totalBytesGranted;
    private int _scaleDownEvents;
    private int _scaleUpEvents;

    public IoThrottleController(
        double baseBytesPerSec = 64.0 * 1024.0 * 1024.0,
        double minBytesPerSec = 4.0 * 1024.0 * 1024.0,
        double maxBytesPerSec = 256.0 * 1024.0 * 1024.0,
        double burstBytes = 16.0 * 1024.0 * 1024.0,
        double baseIops = 2000.0,
        double minIops = 200.0,
        double maxIops = 8000.0,
        double burstIops = 500.0,
        double backgroundReserveRatio = 0.15,
        long targetLatencyMicros = 2_000,
        long criticalLatencyMicros = 10_000)
    {
        ValidatePositiveFinite(minBytesPerSec, nameof(minBytesPerSec));
        ValidatePositiveFinite(baseBytesPerSec, nameof(baseBytesPerSec));
        ValidatePositiveFinite(maxBytesPerSec, nameof(maxBytesPerSec));
        ValidatePositiveFinite(burstBytes, nameof(burstBytes));
        ValidatePositiveFinite(minIops, nameof(minIops));
        ValidatePositiveFinite(baseIops, nameof(baseIops));
        ValidatePositiveFinite(maxIops, nameof(maxIops));
        ValidatePositiveFinite(burstIops, nameof(burstIops));

        if (minBytesPerSec > baseBytesPerSec || baseBytesPerSec > maxBytesPerSec)
        {
            throw new ArgumentOutOfRangeException(
                nameof(baseBytesPerSec),
                "Bytes/sec limits must satisfy min <= base <= max.");
        }
        if (minIops > baseIops || baseIops > maxIops)
        {
            throw new ArgumentOutOfRangeException(
                nameof(baseIops),
                "IOPS limits must satisfy min <= base <= max.");
        }
        if (!double.IsFinite(backgroundReserveRatio)
            || backgroundReserveRatio < 0.0
            || backgroundReserveRatio > 0.90)
        {
            throw new ArgumentOutOfRangeException(
                nameof(backgroundReserveRatio),
                "Background reserve ratio must be in [0, 0.90].");
        }
        if (targetLatencyMicros < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetLatencyMicros),
                "Target latency must be positive.");
        }
        if (criticalLatencyMicros < targetLatencyMicros)
        {
            throw new ArgumentOutOfRangeException(
                nameof(criticalLatencyMicros),
                "Critical latency must be >= target latency.");
        }

        _minBytesPerSec = minBytesPerSec;
        _baseBytesPerSec = baseBytesPerSec;
        _maxBytesPerSec = maxBytesPerSec;
        _burstBytes = burstBytes;
        _minIops = minIops;
        _baseIops = baseIops;
        _maxIops = maxIops;
        _burstIops = burstIops;
        _backgroundReserveRatio = backgroundReserveRatio;
        _targetLatencyMicros = targetLatencyMicros;
        _criticalLatencyMicros = criticalLatencyMicros;

        _currentBytesPerSec = baseBytesPerSec;
        _currentIops = baseIops;
        _byteTokens = burstBytes;
        _iopsTokens = burstIops;
    }

    public double CurrentBytesPerSec => _currentBytesPerSec * _manualFactor;
    public double CurrentIops => _currentIops * _manualFactor;
    public double BurstBytes => _burstBytes;
    public double BurstIops => _burstIops;
    public double BackgroundReserveRatio => _backgroundReserveRatio;

    public IoThrottleDecision TryAcquire(
        IoWorkloadClass workload,
        int bytesRequested,
        int ioOpsRequested,
        long currentTimeMs)
    {
        if (bytesRequested < 0 || bytesRequested > _burstBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bytesRequested),
                $"Requested bytes must be in [0..{_burstBytes}].");
        }
        if (ioOpsRequested < 1 || ioOpsRequested > _burstIops)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ioOpsRequested),
                $"Requested ops must be in [1..{_burstIops}].");
        }
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Timestamp cannot be negative.");
        }

        RefillTokens(currentTimeMs);

        double effectiveBytesPerSec = _currentBytesPerSec * _manualFactor;
        double effectiveIops = _currentIops * _manualFactor;
        (double byteFloor, double iopsFloor) = GetReserveFloor(workload);

        double usableBytes = Math.Max(0.0, _byteTokens - byteFloor);
        double usableIops = Math.Max(0.0, _iopsTokens - iopsFloor);

        if (usableBytes >= bytesRequested && usableIops >= ioOpsRequested)
        {
            _byteTokens -= bytesRequested;
            _iopsTokens -= ioOpsRequested;
            _allowedOps += 1;
            _totalBytesGranted += bytesRequested;
            return new IoThrottleDecision(
                true,
                bytesRequested,
                ioOpsRequested,
                0L,
                effectiveBytesPerSec,
                effectiveIops);
        }

        double byteDeficit = Math.Max(0.0, (byteFloor + bytesRequested) - _byteTokens);
        double iopsDeficit = Math.Max(0.0, (iopsFloor + ioOpsRequested) - _iopsTokens);
        long waitBytesMs = byteDeficit <= 0.0
            ? 0L
            : (long)Math.Ceiling((byteDeficit / effectiveBytesPerSec) * 1000.0);
        long waitIopsMs = iopsDeficit <= 0.0
            ? 0L
            : (long)Math.Ceiling((iopsDeficit / effectiveIops) * 1000.0);
        long waitMs = Math.Max(1L, Math.Max(waitBytesMs, waitIopsMs));

        _throttledOps += 1;
        return new IoThrottleDecision(
            false,
            0,
            0,
            waitMs,
            effectiveBytesPerSec,
            effectiveIops);
    }

    public int AcquireUpTo(
        IoWorkloadClass workload,
        int maxUnits,
        int bytesPerUnit,
        long currentTimeMs)
    {
        if (maxUnits < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUnits), "Max units cannot be negative.");
        }
        if (bytesPerUnit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerUnit), "Bytes per unit must be positive.");
        }
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Timestamp cannot be negative.");
        }

        RefillTokens(currentTimeMs);
        if (maxUnits == 0)
        {
            return 0;
        }

        (double byteFloor, double iopsFloor) = GetReserveFloor(workload);
        double usableBytes = Math.Max(0.0, _byteTokens - byteFloor);
        double usableIops = Math.Max(0.0, _iopsTokens - iopsFloor);

        int maxByBytes = (int)Math.Floor(usableBytes / bytesPerUnit);
        int maxByIops = (int)Math.Floor(usableIops);
        int grantedUnits = Math.Min(maxUnits, Math.Min(maxByBytes, maxByIops));

        if (grantedUnits <= 0)
        {
            _throttledOps += 1;
            return 0;
        }

        long grantedBytes = (long)grantedUnits * bytesPerUnit;
        _byteTokens -= grantedBytes;
        _iopsTokens -= grantedUnits;
        _allowedOps += 1;
        _totalBytesGranted += grantedBytes;
        return grantedUnits;
    }

    public void RecordObservedLatency(long latencyMicros, long currentTimeMs)
    {
        if (latencyMicros < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMicros), "Latency cannot be negative.");
        }
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Timestamp cannot be negative.");
        }

        RefillTokens(currentTimeMs);

        const double alpha = 0.25;
        _ewmaLatencyMicros = _hasLatencySample
            ? (alpha * latencyMicros) + ((1.0 - alpha) * _ewmaLatencyMicros)
            : latencyMicros;
        _hasLatencySample = true;

        if (_ewmaLatencyMicros > _criticalLatencyMicros)
        {
            ScaleDownRates(multiplier: 0.50);
        }
        else if (_ewmaLatencyMicros > _targetLatencyMicros)
        {
            ScaleDownRates(multiplier: 0.80);
        }
        else if (_ewmaLatencyMicros <= _targetLatencyMicros * 0.70)
        {
            bool grew = _currentBytesPerSec < _maxBytesPerSec || _currentIops < _maxIops;
            _currentBytesPerSec = Math.Min(
                _maxBytesPerSec,
                _currentBytesPerSec + ((_maxBytesPerSec - _minBytesPerSec) * 0.05));
            _currentIops = Math.Min(
                _maxIops,
                _currentIops + ((_maxIops - _minIops) * 0.05));
            if (grew)
            {
                _scaleUpEvents += 1;
            }
        }
    }

    public void SetManualThrottleFactor(double factor)
    {
        if (!double.IsFinite(factor) || factor < 0.05 || factor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), "Manual throttle factor must be in [0.05, 1.0].");
        }
        _manualFactor = factor;
    }

    public void ResetToBaseline(long currentTimeMs)
    {
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Timestamp cannot be negative.");
        }

        _currentBytesPerSec = _baseBytesPerSec;
        _currentIops = _baseIops;
        _manualFactor = 1.0;
        _byteTokens = _burstBytes;
        _iopsTokens = _burstIops;
        _lastRefillMs = currentTimeMs;
        _clockInitialized = true;
        _ewmaLatencyMicros = 0.0;
        _hasLatencySample = false;
    }

    public IoThrottleStats GetStats(long currentTimeMs)
    {
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Timestamp cannot be negative.");
        }
        RefillTokens(currentTimeMs);
        return new IoThrottleStats(
            _currentBytesPerSec * _manualFactor,
            _currentIops * _manualFactor,
            _byteTokens,
            _iopsTokens,
            _ewmaLatencyMicros,
            _allowedOps,
            _throttledOps,
            _totalBytesGranted,
            _scaleDownEvents,
            _scaleUpEvents,
            _manualFactor);
    }

    private void RefillTokens(long currentTimeMs)
    {
        if (!_clockInitialized)
        {
            _lastRefillMs = currentTimeMs;
            _clockInitialized = true;
            return;
        }
        if (currentTimeMs < _lastRefillMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(currentTimeMs),
                "Clock timestamp cannot move backward.");
        }

        long elapsedMs = currentTimeMs - _lastRefillMs;
        if (elapsedMs == 0)
        {
            return;
        }

        double elapsedSec = elapsedMs / 1000.0;
        _byteTokens = Math.Min(
            _burstBytes,
            _byteTokens + (elapsedSec * _currentBytesPerSec * _manualFactor));
        _iopsTokens = Math.Min(
            _burstIops,
            _iopsTokens + (elapsedSec * _currentIops * _manualFactor));
        _lastRefillMs = currentTimeMs;
    }

    private (double ByteFloor, double IopsFloor) GetReserveFloor(IoWorkloadClass workload)
    {
        if (workload == IoWorkloadClass.BackgroundFlush || workload == IoWorkloadClass.PrefetchRead)
        {
            return (_burstBytes * _backgroundReserveRatio, _burstIops * _backgroundReserveRatio);
        }
        return (0.0, 0.0);
    }

    private void ScaleDownRates(double multiplier)
    {
        double nextBytes = Math.Max(_minBytesPerSec, _currentBytesPerSec * multiplier);
        double nextIops = Math.Max(_minIops, _currentIops * multiplier);
        bool changed = nextBytes < _currentBytesPerSec || nextIops < _currentIops;
        _currentBytesPerSec = nextBytes;
        _currentIops = nextIops;
        if (changed)
        {
            _scaleDownEvents += 1;
        }
    }

    private static void ValidatePositiveFinite(double value, string paramName)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Rate or capacity value must be finite and positive.");
        }
    }
}
