using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.Observability.Metrics;

public enum HealthStatus
{
    Healthy,
    Degraded,
    Unhealthy
}

public enum ProbeKind
{
    Liveness,
    Readiness
}

public sealed record ProbeCheckResult(
    string Name,
    ProbeKind Kind,
    HealthStatus Status,
    TimeSpan Duration,
    string Message,
    bool Critical,
    IReadOnlyDictionary<string, string> Metadata);

public sealed record ProbeReport(
    HealthStatus OverallStatus,
    DateTimeOffset EvaluatedUtc,
    TimeSpan TotalDuration,
    IReadOnlyList<ProbeCheckResult> Results)
{
    public bool IsHealthy => OverallStatus == HealthStatus.Healthy;

    public bool IsLive => OverallStatus != HealthStatus.Unhealthy;

    public bool IsReady => OverallStatus != HealthStatus.Unhealthy;
}

public sealed class HealthReadinessProbe
{
    private readonly object _sync = new();
    private readonly Dictionary<string, RegisteredCheck> _checks = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _cacheTtl;
    private readonly int _failureThreshold;
    private readonly int _recoveryThreshold;

    public HealthReadinessProbe(
        TimeSpan? cacheTtl = null,
        int failureThreshold = 1,
        int recoveryThreshold = 1,
        Func<DateTimeOffset>? clock = null)
    {
        if (cacheTtl.HasValue && cacheTtl.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheTtl), "Cache TTL cannot be negative.");
        }

        if (failureThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(failureThreshold), "Failure threshold must be at least 1.");
        }

        if (recoveryThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(recoveryThreshold), "Recovery threshold must be at least 1.");
        }

        _cacheTtl = cacheTtl ?? TimeSpan.Zero;
        _failureThreshold = failureThreshold;
        _recoveryThreshold = recoveryThreshold;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void RegisterCheck(
        string name,
        ProbeKind kind,
        Func<ProbeCheckResult> check,
        bool critical = true)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Probe check name cannot be null or whitespace.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(check);

        lock (_sync)
        {
            if (_checks.ContainsKey(name))
            {
                throw new InvalidOperationException($"Probe check '{name}' is already registered.");
            }

            _checks[name] = new RegisteredCheck(name, kind, check, critical);
        }
    }

    public bool UnregisterCheck(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        lock (_sync)
        {
            return _checks.Remove(name);
        }
    }

    public ProbeReport Evaluate(ProbeKind? kindFilter = null, bool bypassCache = false)
    {
        DateTimeOffset now = _clock();
        Stopwatch totalWatch = Stopwatch.StartNew();
        List<ProbeCheckResult> results = new();

        lock (_sync)
        {
            foreach (RegisteredCheck entry in _checks.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                if (kindFilter.HasValue && entry.Kind != kindFilter.Value)
                {
                    continue;
                }

                if (!bypassCache &&
                    entry.LastResult is not null &&
                    _cacheTtl > TimeSpan.Zero &&
                    now - entry.LastEvaluatedUtc < _cacheTtl)
                {
                    results.Add(entry.LastResult);
                    continue;
                }

                ProbeCheckResult raw = ExecuteCheckSafely(entry);
                ProbeCheckResult effective = ApplyHysteresis(entry, raw);
                entry.LastResult = effective;
                entry.LastEvaluatedUtc = now;
                results.Add(effective);
            }
        }

        totalWatch.Stop();
        HealthStatus overall = AggregateStatus(results);
        return new ProbeReport(overall, now, totalWatch.Elapsed, results);
    }

    public ProbeReport EvaluateLiveness(bool bypassCache = false) =>
        Evaluate(ProbeKind.Liveness, bypassCache);

    public ProbeReport EvaluateReadiness(bool bypassCache = false) =>
        Evaluate(ProbeKind.Readiness, bypassCache);

    public static ProbeCheckResult Ok(
        string name,
        ProbeKind kind,
        string message = "ok",
        bool critical = true,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            name,
            kind,
            HealthStatus.Healthy,
            TimeSpan.Zero,
            message,
            critical,
            CopyMetadata(metadata));

    public static ProbeCheckResult Degraded(
        string name,
        ProbeKind kind,
        string message,
        bool critical = true,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            name,
            kind,
            HealthStatus.Degraded,
            TimeSpan.Zero,
            message,
            critical,
            CopyMetadata(metadata));

    public static ProbeCheckResult Unhealthy(
        string name,
        ProbeKind kind,
        string message,
        bool critical = true,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            name,
            kind,
            HealthStatus.Unhealthy,
            TimeSpan.Zero,
            message,
            critical,
            CopyMetadata(metadata));

    private static ProbeCheckResult ExecuteCheckSafely(RegisteredCheck entry)
    {
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            ProbeCheckResult result = entry.Callback();
            watch.Stop();
            return new ProbeCheckResult(
                entry.Name,
                entry.Kind,
                result.Status,
                result.Duration > TimeSpan.Zero ? result.Duration : watch.Elapsed,
                result.Message,
                entry.Critical,
                CopyMetadata(result.Metadata));
        }
        catch (Exception ex)
        {
            watch.Stop();
            Dictionary<string, string> meta = new(StringComparer.Ordinal)
            {
                ["exception_type"] = ex.GetType().Name
            };
            return new ProbeCheckResult(
                entry.Name,
                entry.Kind,
                HealthStatus.Unhealthy,
                watch.Elapsed,
                ex.Message,
                entry.Critical,
                meta);
        }
    }

    private ProbeCheckResult ApplyHysteresis(RegisteredCheck entry, ProbeCheckResult raw)
    {
        if (raw.Status == HealthStatus.Unhealthy)
        {
            entry.ConsecutiveFailures++;
            entry.ConsecutiveSuccesses = 0;

            if (entry.EffectiveStatus != HealthStatus.Unhealthy && entry.ConsecutiveFailures < _failureThreshold)
            {
                return raw with
                {
                    Status = HealthStatus.Degraded,
                    Message = $"{raw.Message} (failure {entry.ConsecutiveFailures}/{_failureThreshold})"
                };
            }

            entry.EffectiveStatus = HealthStatus.Unhealthy;
            return raw;
        }

        if (raw.Status == HealthStatus.Healthy)
        {
            entry.ConsecutiveSuccesses++;
            entry.ConsecutiveFailures = 0;

            if (entry.EffectiveStatus == HealthStatus.Unhealthy && entry.ConsecutiveSuccesses < _recoveryThreshold)
            {
                return raw with
                {
                    Status = HealthStatus.Degraded,
                    Message = $"{raw.Message} (recovery {entry.ConsecutiveSuccesses}/{_recoveryThreshold})"
                };
            }

            entry.EffectiveStatus = HealthStatus.Healthy;
            return raw;
        }

        entry.ConsecutiveFailures = 0;
        entry.ConsecutiveSuccesses = 0;
        entry.EffectiveStatus = HealthStatus.Degraded;
        return raw;
    }

    private static HealthStatus AggregateStatus(IReadOnlyList<ProbeCheckResult> results)
    {
        bool hasDegraded = false;
        foreach (ProbeCheckResult result in results)
        {
            if (result.Status == HealthStatus.Unhealthy)
            {
                if (result.Critical)
                {
                    return HealthStatus.Unhealthy;
                }

                hasDegraded = true;
            }
            else if (result.Status == HealthStatus.Degraded)
            {
                hasDegraded = true;
            }
        }

        return hasDegraded ? HealthStatus.Degraded : HealthStatus.Healthy;
    }

    private static IReadOnlyDictionary<string, string> CopyMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return new Dictionary<string, string>(metadata, StringComparer.Ordinal);
    }

    private sealed class RegisteredCheck
    {
        public RegisteredCheck(string name, ProbeKind kind, Func<ProbeCheckResult> callback, bool critical)
        {
            Name = name;
            Kind = kind;
            Callback = callback;
            Critical = critical;
            EffectiveStatus = HealthStatus.Healthy;
        }

        public string Name { get; }

        public ProbeKind Kind { get; }

        public Func<ProbeCheckResult> Callback { get; }

        public bool Critical { get; }

        public HealthStatus EffectiveStatus { get; set; }

        public int ConsecutiveFailures { get; set; }

        public int ConsecutiveSuccesses { get; set; }

        public ProbeCheckResult? LastResult { get; set; }

        public DateTimeOffset LastEvaluatedUtc { get; set; }
    }
}
