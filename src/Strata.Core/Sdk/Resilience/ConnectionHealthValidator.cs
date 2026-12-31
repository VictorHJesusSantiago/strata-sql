using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Sdk.Resilience;

public enum HealthStatus
{
    Healthy = 0,
    Degraded = 1,
    Unhealthy = 2
}

public sealed class HealthCheckOptions
{
    public TimeSpan DegradedLatencyThreshold { get; init; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan UnhealthyLatencyThreshold { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ValidationTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public IReadOnlyList<string> RequiredCapabilities { get; init; } = Array.Empty<string>();

    public bool RequireReadWrite { get; init; }

    public int MaxConsecutiveFailuresBeforeUnhealthy { get; init; } = 3;

    public int MaxHistoryEntries { get; init; } = 100;

    public void Validate()
    {
        if (DegradedLatencyThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DegradedLatencyThreshold), "DegradedLatencyThreshold must be positive.");
        }

        if (UnhealthyLatencyThreshold < DegradedLatencyThreshold)
        {
            throw new ArgumentOutOfRangeException(nameof(UnhealthyLatencyThreshold), "UnhealthyLatencyThreshold must be >= DegradedLatencyThreshold.");
        }

        if (ValidationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ValidationTimeout), "ValidationTimeout must be positive.");
        }

        if (MaxConsecutiveFailuresBeforeUnhealthy <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConsecutiveFailuresBeforeUnhealthy), "MaxConsecutiveFailuresBeforeUnhealthy must be positive.");
        }

        if (MaxHistoryEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxHistoryEntries), "MaxHistoryEntries must be positive.");
        }
    }
}

public sealed record ConnectionProbeResult(
    bool Success,
    string? ServerVersion = null,
    bool IsReadOnly = false,
    IReadOnlyCollection<string>? Capabilities = null,
    string? ErrorMessage = null);

public sealed record ConnectionHealthReport(
    HealthStatus Status,
    TimeSpan Latency,
    DateTimeOffset CheckedAtUtc,
    bool IsReadOnly,
    string? ServerVersion,
    IReadOnlyList<string> MissingCapabilities,
    string Message,
    string? FailureReason,
    int ConsecutiveFailures);

public sealed class ConnectionHealthValidator
{
    private static readonly string[] TargetKeys = ["data source", "host", "server", "path"];

    private readonly object _gate = new();
    private readonly HealthCheckOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Queue<ConnectionHealthReport> _history = new();

    private int _consecutiveFailures;
    private ConnectionHealthReport? _latestReport;

    public ConnectionHealthValidator(
        HealthCheckOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new HealthCheckOptions();
        _options.Validate();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public ConnectionHealthReport? GetLatestReport()
    {
        lock (_gate)
        {
            return _latestReport;
        }
    }

    public IReadOnlyList<ConnectionHealthReport> GetHistory()
    {
        lock (_gate)
        {
            return _history.ToList();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _latestReport = null;
            _history.Clear();
        }
    }

    public static IReadOnlyList<string> ValidateConnectionString(string? connectionString)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            issues.Add("Connection string cannot be empty.");
            return issues;
        }

        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] segments = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            int separatorIndex = segment.IndexOf('=');
            if (separatorIndex <= 0)
            {
                issues.Add($"Malformed segment '{segment}': expected key=value.");
                continue;
            }

            string key = segment[..separatorIndex].Trim();
            string value = segment[(separatorIndex + 1)..].Trim().Trim('"');
            if (string.IsNullOrEmpty(value))
            {
                issues.Add($"Parameter '{key}' has an empty value.");
                continue;
            }

            pairs[key] = value;
        }

        bool hasTarget = TargetKeys.Any(pairs.ContainsKey);
        if (!hasTarget)
        {
            issues.Add("Connection string must specify one of: Data Source, Host, Server, or Path.");
        }

        ValidatePositiveInt(pairs, "timeout", issues);
        ValidatePositiveInt(pairs, "command timeout", issues);

        int? minPool = ParseNonNegativeInt(pairs, "min pool size", issues);
        int? maxPool = ParseNonNegativeInt(pairs, "max pool size", issues);
        if (minPool.HasValue && maxPool.HasValue && minPool.Value > maxPool.Value)
        {
            issues.Add("Min Pool Size cannot exceed Max Pool Size.");
        }

        return issues;
    }

    public ConnectionHealthReport EvaluateProbe(ConnectionProbeResult probe, TimeSpan latency)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (latency < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(latency), "Latency cannot be negative.");
        }

        DateTimeOffset now = _clock();
        if (!probe.Success)
        {
            return RecordReport(
                HealthStatus.Unhealthy,
                latency,
                now,
                probe.IsReadOnly,
                probe.ServerVersion,
                Array.Empty<string>(),
                "Connection probe failed.",
                probe.ErrorMessage ?? "Unknown probe failure.",
                isFailure: true);
        }

        var availableCapabilities = new HashSet<string>(
            probe.Capabilities ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        List<string> missingCapabilities = _options.RequiredCapabilities
            .Where(cap => !availableCapabilities.Contains(cap))
            .ToList();

        if (latency >= _options.UnhealthyLatencyThreshold)
        {
            return RecordReport(
                HealthStatus.Unhealthy,
                latency,
                now,
                probe.IsReadOnly,
                probe.ServerVersion,
                missingCapabilities,
                $"Latency {latency.TotalMilliseconds:F0} ms exceeded unhealthy threshold.",
                "Unhealthy latency.",
                isFailure: true);
        }

        var degradationReasons = new List<string>();
        if (_options.RequireReadWrite && probe.IsReadOnly)
        {
            degradationReasons.Add("connection is read-only");
        }

        if (missingCapabilities.Count > 0)
        {
            degradationReasons.Add($"missing capabilities ({string.Join(", ", missingCapabilities)})");
        }

        if (latency >= _options.DegradedLatencyThreshold)
        {
            degradationReasons.Add($"high latency ({latency.TotalMilliseconds:F0} ms)");
        }

        if (degradationReasons.Count > 0)
        {
            return RecordReport(
                HealthStatus.Degraded,
                latency,
                now,
                probe.IsReadOnly,
                probe.ServerVersion,
                missingCapabilities,
                $"Connection degraded: {string.Join("; ", degradationReasons)}.",
                null,
                isFailure: false);
        }

        return RecordReport(
            HealthStatus.Healthy,
            latency,
            now,
            probe.IsReadOnly,
            probe.ServerVersion,
            Array.Empty<string>(),
            "Connection is healthy.",
            null,
            isFailure: false);
    }

    public async Task<ConnectionHealthReport> ValidateAsync(
        Func<CancellationToken, Task<ConnectionProbeResult>> probeFunc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probeFunc);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.ValidationTimeout);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            ConnectionProbeResult probe = await probeFunc(timeoutCts.Token).ConfigureAwait(false);
            stopwatch.Stop();
            return EvaluateProbe(probe, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return EvaluateProbe(
                new ConnectionProbeResult(false, ErrorMessage: $"Health check timed out after {_options.ValidationTimeout.TotalMilliseconds:F0} ms."),
                stopwatch.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return EvaluateProbe(
                new ConnectionProbeResult(false, ErrorMessage: $"{ex.GetType().Name}: {ex.Message}"),
                stopwatch.Elapsed);
        }
    }

    private ConnectionHealthReport RecordReport(
        HealthStatus status,
        TimeSpan latency,
        DateTimeOffset checkedAtUtc,
        bool isReadOnly,
        string? serverVersion,
        IReadOnlyList<string> missingCapabilities,
        string message,
        string? failureReason,
        bool isFailure)
    {
        lock (_gate)
        {
            _consecutiveFailures = isFailure ? _consecutiveFailures + 1 : 0;
            HealthStatus effectiveStatus = _consecutiveFailures >= _options.MaxConsecutiveFailuresBeforeUnhealthy
                ? HealthStatus.Unhealthy
                : status;

            var report = new ConnectionHealthReport(
                effectiveStatus,
                latency,
                checkedAtUtc,
                isReadOnly,
                serverVersion,
                missingCapabilities,
                message,
                failureReason,
                _consecutiveFailures);

            _latestReport = report;
            _history.Enqueue(report);
            while (_history.Count > _options.MaxHistoryEntries)
            {
                _history.Dequeue();
            }

            return report;
        }
    }

    private static void ValidatePositiveInt(Dictionary<string, string> pairs, string key, List<string> issues)
    {
        if (!pairs.TryGetValue(key, out string? raw))
        {
            return;
        }

        if (!int.TryParse(raw, out int value) || value <= 0)
        {
            issues.Add($"Parameter '{key}' must be a positive integer.");
        }
    }

    private static int? ParseNonNegativeInt(Dictionary<string, string> pairs, string key, List<string> issues)
    {
        if (!pairs.TryGetValue(key, out string? raw))
        {
            return null;
        }

        if (!int.TryParse(raw, out int value) || value < 0)
        {
            issues.Add($"Parameter '{key}' must be a non-negative integer.");
            return null;
        }

        return value;
    }
}
