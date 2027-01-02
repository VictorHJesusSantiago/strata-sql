using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Telemetry;

public enum SaturationSeverity
{
    Normal = 0,
    Warning = 1,
    Critical = 2,
    Emergency = 3
}

public enum ResourceKind
{
    Cpu = 0,
    Memory = 1,
    StorageIops = 2,
    ConnectionPool = 3,
    QueryQueueDepth = 4,
    TempDisk = 5
}

public sealed record SaturationThreshold(
    ResourceKind Resource,
    double WarningRatio,
    double CriticalRatio,
    double EmergencyRatio,
    int ConsecutiveBreachesRequired = 1)
{
    public void Validate()
    {
        if (double.IsNaN(WarningRatio) || WarningRatio < 0.0 || WarningRatio >= CriticalRatio)
        {
            throw new ArgumentOutOfRangeException(nameof(WarningRatio), WarningRatio, "Warning ratio must be >= 0 and < CriticalRatio.");
        }

        if (double.IsNaN(CriticalRatio) || CriticalRatio >= EmergencyRatio)
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalRatio), CriticalRatio, "Critical ratio must be < EmergencyRatio.");
        }

        if (double.IsNaN(EmergencyRatio) || EmergencyRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(EmergencyRatio), EmergencyRatio, "Emergency ratio must be <= 1.0.");
        }

        if (ConsecutiveBreachesRequired < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ConsecutiveBreachesRequired), ConsecutiveBreachesRequired, "Consecutive breaches required must be at least 1.");
        }
    }
}

public sealed record SaturationAlertEvent(
    string TenantId,
    ResourceKind Resource,
    SaturationSeverity Severity,
    SaturationSeverity PreviousSeverity,
    double ObservedRatio,
    int ConsecutiveBreaches,
    DateTimeOffset ObservedAtUtc,
    string Message);

public sealed record ActiveAlertState(
    string TenantId,
    ResourceKind Resource,
    SaturationSeverity CurrentSeverity,
    double LastObservedRatio,
    int ConsecutiveBreaches,
    DateTimeOffset FirstTriggeredUtc,
    DateTimeOffset LastUpdatedUtc,
    bool IsAcknowledged);

public sealed class ResourceSaturationAlert
{
    private readonly record struct AlertKey(string TenantId, ResourceKind Resource);

    private sealed class MutableAlertState
    {
        public SaturationSeverity ActiveSeverity = SaturationSeverity.Normal;
        public SaturationSeverity PendingSeverity = SaturationSeverity.Normal;
        public int PendingCount;
        public int ConsecutiveBreaches;
        public double LastObservedRatio;
        public DateTimeOffset FirstTriggeredUtc;
        public DateTimeOffset LastUpdatedUtc;
        public bool IsAcknowledged;
    }

    private readonly object _sync = new();
    private readonly Dictionary<ResourceKind, SaturationThreshold> _thresholds = new();
    private readonly Dictionary<AlertKey, MutableAlertState> _states = new();
    private readonly List<SaturationAlertEvent> _history = new();

    public void RegisterThreshold(SaturationThreshold threshold)
    {
        ArgumentNullException.ThrowIfNull(threshold);
        threshold.Validate();

        lock (_sync)
        {
            _thresholds[threshold.Resource] = threshold;
        }
    }

    public static SaturationSeverity ComputeSeverity(SaturationThreshold threshold, double ratio)
    {
        ArgumentNullException.ThrowIfNull(threshold);
        if (double.IsNaN(ratio) || double.IsInfinity(ratio) || ratio < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ratio), ratio, "Observed ratio must be finite and non-negative.");
        }

        if (ratio >= threshold.EmergencyRatio)
        {
            return SaturationSeverity.Emergency;
        }

        if (ratio >= threshold.CriticalRatio)
        {
            return SaturationSeverity.Critical;
        }

        if (ratio >= threshold.WarningRatio)
        {
            return SaturationSeverity.Warning;
        }

        return SaturationSeverity.Normal;
    }

    public SaturationAlertEvent? Evaluate(
        string tenantId,
        ResourceKind resource,
        double currentRatio,
        DateTimeOffset observedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        DateTimeOffset utc = observedAtUtc.ToUniversalTime();

        lock (_sync)
        {
            if (!_thresholds.TryGetValue(resource, out SaturationThreshold? threshold))
            {
                throw new InvalidOperationException($"No saturation threshold is registered for resource '{resource}'.");
            }

            SaturationSeverity observedSeverity = ComputeSeverity(threshold, currentRatio);
            AlertKey key = new(tenantId, resource);
            if (!_states.TryGetValue(key, out MutableAlertState? state))
            {
                state = new MutableAlertState();
                _states[key] = state;
            }

            state.LastObservedRatio = currentRatio;
            state.LastUpdatedUtc = utc;

            if (observedSeverity == SaturationSeverity.Normal)
            {
                state.ConsecutiveBreaches = 0;
                state.PendingSeverity = SaturationSeverity.Normal;
                state.PendingCount = 0;

                if (state.ActiveSeverity != SaturationSeverity.Normal)
                {
                    SaturationSeverity previous = state.ActiveSeverity;
                    state.ActiveSeverity = SaturationSeverity.Normal;
                    state.IsAcknowledged = false;
                    SaturationAlertEvent recovery = new(
                        tenantId,
                        resource,
                        SaturationSeverity.Normal,
                        previous,
                        currentRatio,
                        0,
                        utc,
                        $"Tenant '{tenantId}' recovered on {resource} from {previous} ({currentRatio:P1}).");
                    _history.Add(recovery);
                    return recovery;
                }

                return null;
            }

            state.ConsecutiveBreaches++;
            if (state.PendingSeverity == observedSeverity)
            {
                state.PendingCount++;
            }
            else
            {
                state.PendingSeverity = observedSeverity;
                state.PendingCount = 1;
            }

            if (observedSeverity != state.ActiveSeverity &&
                state.PendingCount >= threshold.ConsecutiveBreachesRequired)
            {
                SaturationSeverity previous = state.ActiveSeverity;
                state.ActiveSeverity = observedSeverity;
                state.IsAcknowledged = false;
                if (previous == SaturationSeverity.Normal)
                {
                    state.FirstTriggeredUtc = utc;
                }

                string verb = observedSeverity > previous ? "escalated" : "de-escalated";
                SaturationAlertEvent alert = new(
                    tenantId,
                    resource,
                    observedSeverity,
                    previous,
                    currentRatio,
                    state.ConsecutiveBreaches,
                    utc,
                    $"Tenant '{tenantId}' {verb} on {resource} from {previous} to {observedSeverity} ({currentRatio:P1}).");
                _history.Add(alert);
                return alert;
            }

            return null;
        }
    }

    public bool Acknowledge(string tenantId, ResourceKind resource)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        lock (_sync)
        {
            AlertKey key = new(tenantId, resource);
            if (!_states.TryGetValue(key, out MutableAlertState? state) ||
                state.ActiveSeverity == SaturationSeverity.Normal)
            {
                return false;
            }

            state.IsAcknowledged = true;
            return true;
        }
    }

    public IReadOnlyList<ActiveAlertState> GetActiveAlerts(
        string? tenantId = null,
        SaturationSeverity? minimumSeverity = null)
    {
        SaturationSeverity floor = minimumSeverity ?? SaturationSeverity.Warning;
        lock (_sync)
        {
            return _states
                .Where(pair => pair.Value.ActiveSeverity >= floor &&
                               (tenantId is null || string.Equals(pair.Key.TenantId, tenantId, StringComparison.Ordinal)))
                .Select(pair => new ActiveAlertState(
                    pair.Key.TenantId,
                    pair.Key.Resource,
                    pair.Value.ActiveSeverity,
                    pair.Value.LastObservedRatio,
                    pair.Value.ConsecutiveBreaches,
                    pair.Value.FirstTriggeredUtc,
                    pair.Value.LastUpdatedUtc,
                    pair.Value.IsAcknowledged))
                .OrderByDescending(alert => alert.CurrentSeverity)
                .ThenByDescending(alert => alert.LastObservedRatio)
                .ThenBy(alert => alert.TenantId, StringComparer.Ordinal)
                .ToList();
        }
    }

    public IReadOnlyList<SaturationAlertEvent> GetAlertHistory(string tenantId, int maxCount = 50)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), maxCount, "Max count must be positive.");
        }

        lock (_sync)
        {
            return _history
                .Where(evt => string.Equals(evt.TenantId, tenantId, StringComparison.Ordinal))
                .TakeLast(maxCount)
                .ToList();
        }
    }

    public bool ClearTenant(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        lock (_sync)
        {
            List<AlertKey> keysToRemove = _states.Keys
                .Where(k => string.Equals(k.TenantId, tenantId, StringComparison.Ordinal))
                .ToList();

            foreach (AlertKey key in keysToRemove)
            {
                _states.Remove(key);
            }

            return keysToRemove.Count > 0;
        }
    }
}
