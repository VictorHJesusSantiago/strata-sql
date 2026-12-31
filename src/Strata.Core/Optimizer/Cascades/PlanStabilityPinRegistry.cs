using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Cascades;

public enum PinStatus
{
    Active = 0,
    Disabled = 1,
    Expired = 2,
    InvalidatedSchemaMismatch = 3
}

public sealed record PinnedPlanEntry(
    string QuerySignature,
    string PlanHandle,
    double BaselineCost,
    int SchemaVersion,
    string Reason,
    string PinnedBy,
    DateTimeOffset PinnedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    PinStatus Status);

public sealed record PlanPinAuditEvent(
    string QuerySignature,
    string Action,
    string Detail,
    DateTimeOffset OccurredAtUtc);

public sealed record PinEvaluationResult(
    bool UsePinnedPlan,
    string SelectedPlanHandle,
    bool CostRegressionDetected,
    double CostDeltaRatio,
    string Message);

public sealed class PlanStabilityPinRegistry
{
    private readonly Dictionary<string, PinnedPlanEntry> _pins = new(StringComparer.Ordinal);
    private readonly List<PlanPinAuditEvent> _auditLog = new();
    private readonly double _regressionThresholdRatio;

    public PlanStabilityPinRegistry(double regressionThresholdRatio = 0.25)
    {
        if (regressionThresholdRatio < 0.0 || double.IsNaN(regressionThresholdRatio) || double.IsInfinity(regressionThresholdRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(regressionThresholdRatio));
        }

        _regressionThresholdRatio = regressionThresholdRatio;
    }

    public int PinCount => _pins.Count;
    public IReadOnlyList<PlanPinAuditEvent> AuditLog => _auditLog;

    public PinnedPlanEntry PinPlan(
        string querySignature,
        string planHandle,
        double baselineCost,
        int schemaVersion,
        string reason,
        string pinnedBy,
        DateTimeOffset nowUtc,
        DateTimeOffset? expiresAtUtc = null)
    {
        ValidateRequiredText(querySignature, nameof(querySignature));
        ValidateRequiredText(planHandle, nameof(planHandle));
        ValidateRequiredText(reason, nameof(reason));
        ValidateRequiredText(pinnedBy, nameof(pinnedBy));

        if (baselineCost < 0.0 || double.IsNaN(baselineCost) || double.IsInfinity(baselineCost))
        {
            throw new ArgumentOutOfRangeException(nameof(baselineCost));
        }

        if (schemaVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(schemaVersion));
        }

        if (expiresAtUtc.HasValue && expiresAtUtc.Value <= nowUtc)
        {
            throw new ArgumentException("Expiration timestamp must be strictly after current timestamp.", nameof(expiresAtUtc));
        }

        var entry = new PinnedPlanEntry(
            querySignature,
            planHandle,
            baselineCost,
            schemaVersion,
            reason,
            pinnedBy,
            nowUtc,
            expiresAtUtc,
            PinStatus.Active);

        _pins[querySignature] = entry;
        _auditLog.Add(new PlanPinAuditEvent(querySignature, "PIN", $"Pinned {planHandle} (schema v{schemaVersion})", nowUtc));
        return entry;
    }

    public bool TryGetActivePin(string querySignature, int currentSchemaVersion, DateTimeOffset nowUtc, out PinnedPlanEntry? activePin)
    {
        activePin = null;
        if (string.IsNullOrWhiteSpace(querySignature) || !_pins.TryGetValue(querySignature, out var entry))
        {
            return false;
        }

        if (entry.Status != PinStatus.Active)
        {
            return false;
        }

        if (entry.ExpiresAtUtc.HasValue && nowUtc >= entry.ExpiresAtUtc.Value)
        {
            _pins[querySignature] = entry with { Status = PinStatus.Expired };
            _auditLog.Add(new PlanPinAuditEvent(querySignature, "EXPIRE", $"Pin for {entry.PlanHandle} expired", nowUtc));
            return false;
        }

        if (entry.SchemaVersion != currentSchemaVersion)
        {
            _pins[querySignature] = entry with { Status = PinStatus.InvalidatedSchemaMismatch };
            _auditLog.Add(new PlanPinAuditEvent(
                querySignature,
                "INVALIDATE",
                $"Schema mismatch: pinned v{entry.SchemaVersion}, current v{currentSchemaVersion}",
                nowUtc));
            return false;
        }

        activePin = entry;
        return true;
    }

    public bool SetEnabled(string querySignature, bool enabled, DateTimeOffset nowUtc)
    {
        if (!_pins.TryGetValue(querySignature, out var entry))
        {
            return false;
        }

        if (entry.Status is PinStatus.Expired or PinStatus.InvalidatedSchemaMismatch)
        {
            return false;
        }

        var newStatus = enabled ? PinStatus.Active : PinStatus.Disabled;
        _pins[querySignature] = entry with { Status = newStatus };
        _auditLog.Add(new PlanPinAuditEvent(querySignature, enabled ? "ENABLE" : "DISABLE", $"Plan {entry.PlanHandle} set to {newStatus}", nowUtc));
        return true;
    }

    public bool Unpin(string querySignature, DateTimeOffset nowUtc)
    {
        if (!_pins.Remove(querySignature, out var removed))
        {
            return false;
        }

        _auditLog.Add(new PlanPinAuditEvent(querySignature, "UNPIN", $"Removed pin for {removed.PlanHandle}", nowUtc));
        return true;
    }

    public PinEvaluationResult EvaluateCandidate(
        string querySignature,
        string candidatePlanHandle,
        double candidateCost,
        int currentSchemaVersion,
        DateTimeOffset nowUtc)
    {
        ValidateRequiredText(candidatePlanHandle, nameof(candidatePlanHandle));
        if (candidateCost < 0.0 || double.IsNaN(candidateCost) || double.IsInfinity(candidateCost))
        {
            throw new ArgumentOutOfRangeException(nameof(candidateCost));
        }

        if (!TryGetActivePin(querySignature, currentSchemaVersion, nowUtc, out var pin) || pin is null)
        {
            return new PinEvaluationResult(false, candidatePlanHandle, false, 0.0, "No active pin; using optimizer candidate.");
        }

        var baseCost = Math.Max(1.0, pin.BaselineCost);
        var deltaRatio = (candidateCost - pin.BaselineCost) / baseCost;
        var isRegression = deltaRatio > _regressionThresholdRatio;
        if (isRegression)
        {
            _auditLog.Add(new PlanPinAuditEvent(
                querySignature,
                "REGRESSION_BLOCKED",
                $"Blocked {candidatePlanHandle} (cost {candidateCost:F2} vs baseline {pin.BaselineCost:F2})",
                nowUtc));
        }

        var message = isRegression
            ? "Candidate regressed beyond threshold; enforcing pinned plan."
            : "Enforcing active pinned plan.";
        return new PinEvaluationResult(true, pin.PlanHandle, isRegression, deltaRatio, message);
    }

    public IReadOnlyList<PinnedPlanEntry> ListPins(PinStatus? statusFilter = null)
    {
        var query = _pins.Values.AsEnumerable();
        if (statusFilter.HasValue)
        {
            query = query.Where(p => p.Status == statusFilter.Value);
        }

        return query.OrderBy(p => p.QuerySignature, StringComparer.Ordinal).ToArray();
    }

    private static void ValidateRequiredText(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value must not be null or whitespace.", paramName);
        }
    }
}
