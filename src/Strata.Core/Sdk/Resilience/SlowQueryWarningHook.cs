using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Sdk.Resilience;

public enum SlowQuerySeverity
{
    Warning = 0,
    Critical = 1
}

public sealed class SlowQueryThresholds
{
    public TimeSpan WarningThreshold { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan CriticalThreshold { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan PerFingerprintCooldown { get; init; } = TimeSpan.Zero;

    public int MaxWarningsRetained { get; init; } = 200;

    public IReadOnlyList<string> IgnorePatterns { get; init; } = Array.Empty<string>();

    public void Validate()
    {
        if (WarningThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(WarningThreshold), "WarningThreshold must be positive.");
        }

        if (CriticalThreshold < WarningThreshold)
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalThreshold), "CriticalThreshold must be >= WarningThreshold.");
        }

        if (PerFingerprintCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(PerFingerprintCooldown), "PerFingerprintCooldown cannot be negative.");
        }

        if (MaxWarningsRetained <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxWarningsRetained), "MaxWarningsRetained must be positive.");
        }
    }
}

public sealed record SlowQueryWarning(
    string Fingerprint,
    string CommandText,
    TimeSpan Elapsed,
    TimeSpan ThresholdExceeded,
    SlowQuerySeverity Severity,
    int OccurrenceCount,
    DateTimeOffset OccurredAtUtc,
    string? CorrelationId,
    IReadOnlyList<string> Advice);

public sealed record SlowFingerprintStat(
    string Fingerprint,
    int Count,
    TimeSpan MaxElapsed,
    TimeSpan TotalElapsed);

public sealed partial class SlowQueryWarningHook
{
    private readonly object _gate = new();
    private readonly SlowQueryThresholds _thresholds;
    private readonly Action<SlowQueryWarning>? _onWarning;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Queue<SlowQueryWarning> _warnings = new();
    private readonly Dictionary<string, FingerprintState> _fingerprintStates = new(StringComparer.OrdinalIgnoreCase);

    public SlowQueryWarningHook(
        SlowQueryThresholds? thresholds = null,
        Action<SlowQueryWarning>? onWarning = null,
        Func<DateTimeOffset>? clock = null)
    {
        _thresholds = thresholds ?? new SlowQueryThresholds();
        _thresholds.Validate();
        _onWarning = onWarning;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public SlowQueryWarning? Observe(
        string commandText,
        TimeSpan elapsed,
        string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        if (elapsed < _thresholds.WarningThreshold)
        {
            return null;
        }

        foreach (string pattern in _thresholds.IgnorePatterns)
        {
            if (!string.IsNullOrEmpty(pattern) &&
                commandText.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        string fingerprint = ComputeFingerprint(commandText);
        DateTimeOffset now = _clock();
        SlowQuerySeverity severity = elapsed >= _thresholds.CriticalThreshold
            ? SlowQuerySeverity.Critical
            : SlowQuerySeverity.Warning;
        TimeSpan exceeded = severity == SlowQuerySeverity.Critical
            ? _thresholds.CriticalThreshold
            : _thresholds.WarningThreshold;

        SlowQueryWarning warning;
        lock (_gate)
        {
            if (!_fingerprintStates.TryGetValue(fingerprint, out FingerprintState? state))
            {
                state = new FingerprintState();
                _fingerprintStates[fingerprint] = state;
            }

            state.Count++;
            state.TotalElapsed += elapsed;
            if (elapsed > state.MaxElapsed)
            {
                state.MaxElapsed = elapsed;
            }

            if (_thresholds.PerFingerprintCooldown > TimeSpan.Zero &&
                state.LastEmittedUtc.HasValue &&
                now - state.LastEmittedUtc.Value < _thresholds.PerFingerprintCooldown)
            {
                return null;
            }

            state.LastEmittedUtc = now;
            warning = new SlowQueryWarning(
                fingerprint,
                commandText.Trim(),
                elapsed,
                exceeded,
                severity,
                state.Count,
                now,
                correlationId,
                GenerateAdvice(commandText));

            _warnings.Enqueue(warning);
            while (_warnings.Count > _thresholds.MaxWarningsRetained)
            {
                _warnings.Dequeue();
            }
        }

        _onWarning?.Invoke(warning);
        return warning;
    }

    public T ExecuteAndMonitor<T>(
        string commandText,
        Func<T> operation,
        string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(operation);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return operation();
        }
        finally
        {
            stopwatch.Stop();
            Observe(commandText, stopwatch.Elapsed, correlationId);
        }
    }

    public async Task<T> ExecuteAndMonitorAsync<T>(
        string commandText,
        Func<CancellationToken, Task<T>> operation,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(operation);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            Observe(commandText, stopwatch.Elapsed, correlationId);
        }
    }

    public IReadOnlyList<SlowQueryWarning> GetWarnings(SlowQuerySeverity? minSeverity = null)
    {
        lock (_gate)
        {
            IEnumerable<SlowQueryWarning> query = _warnings;
            if (minSeverity.HasValue)
            {
                query = query.Where(w => w.Severity >= minSeverity.Value);
            }

            return query.ToList();
        }
    }

    public IReadOnlyList<SlowFingerprintStat> GetTopSlowFingerprints(int count)
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive.");
        }

        lock (_gate)
        {
            return _fingerprintStates
                .OrderByDescending(static kv => kv.Value.MaxElapsed)
                .ThenByDescending(static kv => kv.Value.Count)
                .Take(count)
                .Select(static kv => new SlowFingerprintStat(
                    kv.Key,
                    kv.Value.Count,
                    kv.Value.MaxElapsed,
                    kv.Value.TotalElapsed))
                .ToList();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _warnings.Clear();
            _fingerprintStates.Clear();
        }
    }

    public static string ComputeFingerprint(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        string scrubbed = StringLiteralRegex().Replace(sql, "?");
        scrubbed = NumericLiteralRegex().Replace(scrubbed, "?");
        scrubbed = WhitespaceRegex().Replace(scrubbed.Trim(), " ");
        return scrubbed.ToLowerInvariant();
    }

    public static IReadOnlyList<string> GenerateAdvice(string sql)
    {
        var advice = new List<string>();
        string normalized = WhitespaceRegex().Replace(sql.Trim(), " ");

        if (SelectStarRegex().IsMatch(normalized))
        {
            advice.Add("Avoid SELECT *; project only required columns.");
        }

        if (LeadingWildcardLikeRegex().IsMatch(normalized))
        {
            advice.Add("Leading wildcard in LIKE prevents standard index seeks.");
        }

        bool isWrite = normalized.StartsWith("UPDATE ", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase);
        if (isWrite && !normalized.Contains(" WHERE ", StringComparison.OrdinalIgnoreCase))
        {
            advice.Add("UPDATE/DELETE without WHERE scans the entire table.");
        }

        if (normalized.Contains(" ORDER BY ", StringComparison.OrdinalIgnoreCase)
            && !normalized.Contains(" LIMIT ", StringComparison.OrdinalIgnoreCase))
        {
            advice.Add("Consider adding LIMIT with ORDER BY to bound sort work.");
        }

        if (advice.Count == 0)
        {
            advice.Add("Review query execution plan and supporting indexes.");
        }

        return advice;
    }

    private sealed class FingerprintState
    {
        public int Count { get; set; }

        public TimeSpan MaxElapsed { get; set; }

        public TimeSpan TotalElapsed { get; set; }

        public DateTimeOffset? LastEmittedUtc { get; set; }
    }

    [GeneratedRegex(@"'(?:''|[^'])*'")]
    private static partial Regex StringLiteralRegex();

    [GeneratedRegex(@"\b\d+(?:\.\d+)?\b")]
    private static partial Regex NumericLiteralRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^\s*SELECT\s+\*\s+FROM\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelectStarRegex();

    [GeneratedRegex(@"\bLIKE\s+'%", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingWildcardLikeRegex();
}
