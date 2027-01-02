using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Storage.Quota;

public enum WatermarkLevel
{
    Normal,
    Warning,
    High,
    Critical
}

public sealed record WatermarkThresholds(
    double WarningRatio,
    double HighRatio,
    double CriticalRatio,
    double HysteresisMargin = 0.03);

public sealed record WatermarkNotification(
    string Scope,
    WatermarkLevel PreviousLevel,
    WatermarkLevel NewLevel,
    double UtilizationRatio,
    long UsedBytes,
    long CapacityBytes,
    DateTimeOffset TimestampUtc,
    bool IsRecovery,
    string Message);

public sealed class StorageWatermarkNotifier
{
    private sealed class ScopeState
    {
        public WatermarkLevel Level { get; set; } = WatermarkLevel.Normal;
        public DateTimeOffset? LastNotifiedUtc { get; set; }
        public bool Acknowledged { get; set; }
        public List<WatermarkNotification> History { get; } = new();
    }

    private readonly Lock _gate = new();
    private readonly WatermarkThresholds _thresholds;
    private readonly TimeSpan _cooldown;
    private readonly Action<WatermarkNotification>? _onNotify;
    private readonly Dictionary<string, ScopeState> _scopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WatermarkNotification> _allNotifications = new();

    public WatermarkThresholds Thresholds => _thresholds;
    public TimeSpan Cooldown => _cooldown;

    public StorageWatermarkNotifier(
        WatermarkThresholds thresholds,
        TimeSpan cooldown,
        Action<WatermarkNotification>? onNotify = null)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        ValidateThresholds(thresholds);
        if (cooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldown), "Cooldown cannot be negative.");
        }

        _thresholds = thresholds;
        _cooldown = cooldown;
        _onNotify = onNotify;
    }

    public WatermarkNotification? Evaluate(string scope, long usedBytes, long capacityBytes, DateTimeOffset timestampUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(usedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);

        double ratio = (double)usedBytes / capacityBytes;
        WatermarkNotification? emitted = null;

        lock (_gate)
        {
            if (!_scopes.TryGetValue(scope, out ScopeState? state))
            {
                state = new ScopeState();
                _scopes[scope] = state;
            }

            WatermarkLevel previous = state.Level;
            WatermarkLevel next = ComputeNextLevel(previous, ratio);
            if (next == previous)
            {
                return null;
            }

            bool isEscalation = next > previous;
            if (!isEscalation && state.LastNotifiedUtc.HasValue && (timestampUtc - state.LastNotifiedUtc.Value) < _cooldown)
            {
                return null;
            }

            state.Level = next;
            state.LastNotifiedUtc = timestampUtc;
            if (isEscalation)
            {
                state.Acknowledged = false;
            }

            bool isRecovery = !isEscalation;
            string verb = isRecovery ? "recovered" : "escalated";
            string message = $"Scope '{scope}' {verb} from {previous} to {next} ({ratio:P1} used: {usedBytes}/{capacityBytes} bytes).";
            emitted = new WatermarkNotification(
                scope,
                previous,
                next,
                ratio,
                usedBytes,
                capacityBytes,
                timestampUtc,
                isRecovery,
                message);
            state.History.Add(emitted);
            _allNotifications.Add(emitted);
        }

        _onNotify?.Invoke(emitted);
        return emitted;
    }

    public WatermarkLevel GetCurrentLevel(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            return _scopes.TryGetValue(scope, out ScopeState? state) ? state.Level : WatermarkLevel.Normal;
        }
    }

    public IReadOnlyList<WatermarkNotification> GetHistory(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            return _scopes.TryGetValue(scope, out ScopeState? state)
                ? state.History.ToArray()
                : Array.Empty<WatermarkNotification>();
        }
    }

    public IReadOnlyList<WatermarkNotification> GetAllNotifications(int maxCount = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCount);
        lock (_gate)
        {
            int skip = Math.Max(0, _allNotifications.Count - maxCount);
            return _allNotifications.Skip(skip).ToArray();
        }
    }

    public bool Acknowledge(string scope, DateTimeOffset timestampUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            if (!_scopes.TryGetValue(scope, out ScopeState? state))
            {
                return false;
            }

            state.Acknowledged = true;
            state.LastNotifiedUtc = timestampUtc;
            return true;
        }
    }

    public bool IsAcknowledged(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            return _scopes.TryGetValue(scope, out ScopeState? state) && state.Acknowledged;
        }
    }

    public void ResetScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            _scopes.Remove(scope);
        }
    }

    private WatermarkLevel ComputeNextLevel(WatermarkLevel current, double ratio)
    {
        double margin = _thresholds.HysteresisMargin;
        double effectiveCritical = current >= WatermarkLevel.Critical ? _thresholds.CriticalRatio - margin : _thresholds.CriticalRatio;
        double effectiveHigh = current >= WatermarkLevel.High ? _thresholds.HighRatio - margin : _thresholds.HighRatio;
        double effectiveWarning = current >= WatermarkLevel.Warning ? _thresholds.WarningRatio - margin : _thresholds.WarningRatio;

        if (ratio >= effectiveCritical)
        {
            return WatermarkLevel.Critical;
        }

        if (ratio >= effectiveHigh)
        {
            return WatermarkLevel.High;
        }

        if (ratio >= effectiveWarning)
        {
            return WatermarkLevel.Warning;
        }

        return WatermarkLevel.Normal;
    }

    private static void ValidateThresholds(WatermarkThresholds thresholds)
    {
        if (thresholds.WarningRatio <= 0.0 ||
            thresholds.WarningRatio >= thresholds.HighRatio ||
            thresholds.HighRatio >= thresholds.CriticalRatio ||
            thresholds.CriticalRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(thresholds),
                "Thresholds must satisfy 0 < Warning < High < Critical <= 1.0.");
        }

        if (thresholds.HysteresisMargin < 0.0 || thresholds.HysteresisMargin >= thresholds.WarningRatio)
        {
            throw new ArgumentOutOfRangeException(
                nameof(thresholds),
                "Hysteresis margin must be non-negative and less than WarningRatio.");
        }
    }
}
