using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Sdk.Resilience;
using Xunit;

namespace Strata.Core.Tests.Sdk.Resilience;

public sealed class ClientResilienceTests
{
    [Fact]
    public async Task TransientRetryExecutor_RetriesTransientFailureAndSucceeds()
    {
        var recordedDelays = new List<TimeSpan>();
        var executor = new TransientRetryExecutor(
            new TransientRetryOptions
            {
                MaxRetries = 3,
                BaseDelay = TimeSpan.FromMilliseconds(20),
                MaxDelay = TimeSpan.FromMilliseconds(200),
                BackoffMultiplier = 2.0,
                JitterRatio = 0.0
            },
            delayFunc: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        int calls = 0;
        RetryExecutionResult<string> result = await executor.ExecuteWithDetailsAsync(_ =>
        {
            calls++;
            if (calls < 3)
            {
                throw new TimeoutException("database timed out");
            }

            return Task.FromResult("ok");
        });

        Assert.Equal("ok", result.Value);
        Assert.Equal(3, result.TotalAttempts);
        Assert.Equal(2, recordedDelays.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(20), recordedDelays[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(40), recordedDelays[1]);
        Assert.Equal(TimeSpan.FromMilliseconds(60), result.TotalDelay);
        Assert.Equal(3, result.AttemptHistory.Count);
        Assert.False(result.AttemptHistory[0].Succeeded);
        Assert.True(result.AttemptHistory[2].Succeeded);
    }

    [Fact]
    public async Task TransientRetryExecutor_DoesNotRetryNonTransientOrExhausted()
    {
        var executor = new TransientRetryExecutor(
            new TransientRetryOptions { MaxRetries = 2, BaseDelay = TimeSpan.Zero });

        int nonTransientCalls = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync<int>(_ =>
        {
            nonTransientCalls++;
            throw new ArgumentException("bad sql syntax");
        }));
        Assert.Equal(1, nonTransientCalls);

        int exhaustedCalls = 0;
        await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync<int>(_ =>
        {
            exhaustedCalls++;
            throw new IOException("connection reset");
        }));
        Assert.Equal(3, exhaustedCalls);
    }

    [Fact]
    public void TransientRetryExecutor_RespectsCallerCancellationAndInnerExceptions()
    {
        var executor = new TransientRetryExecutor(
            new TransientRetryOptions { MaxRetries = 2, BaseDelay = TimeSpan.FromMilliseconds(10), JitterRatio = 0.5 },
            jitterSample: () => 1.0);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(executor.ShouldRetry(new TimeoutException("timeout"), cts.Token));

        var wrapped = new InvalidOperationException("wrapper", new Exception("deadlock victim"));
        Assert.True(TransientRetryExecutor.DefaultIsTransient(wrapped));
        Assert.Equal(TimeSpan.FromMilliseconds(15), executor.ComputeBackoffDelay(0));
    }

    [Fact]
    public void CircuitBreakerDbGuard_TransitionsClosedOpenHalfOpenClosed()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var guard = new CircuitBreakerDbGuard(
            new CircuitBreakerOptions
            {
                FailureThreshold = 2,
                SuccessThreshold = 2,
                OpenDuration = TimeSpan.FromSeconds(10)
            },
            clock: () => now);

        Assert.Equal(CircuitState.Closed, guard.CurrentState);
        Assert.Throws<IOException>(() => guard.Execute<int>(() => throw new IOException("f1")));
        Assert.Throws<IOException>(() => guard.Execute<int>(() => throw new IOException("f2")));
        Assert.Equal(CircuitState.Open, guard.CurrentState);

        var openEx = Assert.Throws<CircuitBreakerOpenException>(() => guard.Execute(() => 1));
        Assert.Equal(TimeSpan.FromSeconds(10), openEx.RetryAfter);

        now = now.AddSeconds(11);
        Assert.Equal(CircuitState.HalfOpen, guard.CurrentState);
        Assert.Equal(42, guard.Execute(() => 42));
        Assert.Equal(CircuitState.HalfOpen, guard.CurrentState);
        Assert.Equal(7, guard.Execute(() => 7));
        Assert.Equal(CircuitState.Closed, guard.CurrentState);

        CircuitBreakerSnapshot snapshot = guard.GetSnapshot();
        Assert.Equal(1, snapshot.TotalRejected);
        Assert.Equal(3, snapshot.Transitions.Count);
    }

    [Fact]
    public void CircuitBreakerDbGuard_HalfOpenFailureReopensAndSupportsReset()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var guard = new CircuitBreakerDbGuard(
            new CircuitBreakerOptions
            {
                FailureThreshold = 5,
                MinimumThroughput = 4,
                FailureRateThreshold = 0.5,
                OpenDuration = TimeSpan.FromSeconds(5),
                ShouldCountException = ex => ex is not ArgumentException
            },
            clock: () => now);

        guard.RecordFailure(new ArgumentException("ignored"));
        Assert.Equal(CircuitState.Closed, guard.CurrentState);

        guard.RecordSuccess();
        guard.RecordSuccess();
        guard.RecordFailure(new TimeoutException("1"));
        guard.RecordFailure(new TimeoutException("2"));
        Assert.Equal(CircuitState.Open, guard.CurrentState);

        now = now.AddSeconds(6);
        Assert.Equal(CircuitState.HalfOpen, guard.CurrentState);
        guard.RecordFailure(new TimeoutException("probe failed"));
        Assert.Equal(CircuitState.Open, guard.CurrentState);

        guard.Reset();
        Assert.Equal(CircuitState.Closed, guard.CurrentState);
    }

    [Fact]
    public async Task CommandExecutionLogger_RedactsSecretsNormalizesAndSummarizes()
    {
        var emitted = new List<CommandExecutionEntry>();
        var logger = new CommandExecutionLogger(
            new CommandLoggerOptions
            {
                MaxRetainedEntries = 3,
                RedactParameterValues = false,
                MaxSqlLength = 32
            },
            sink: entry => emitted.Add(entry));

        var parameters = new Dictionary<string, object?>
        {
            ["@user"] = "alice",
            ["@password"] = "super-secret"
        };

        CommandExecutionEntry first = logger.LogSuccess("SELECT   *   FROM   users   WHERE  id = 1", TimeSpan.FromMilliseconds(10), 1, parameters);
        Assert.Equal("***REDACTED***", first.Parameters["@password"]);
        Assert.Equal("alice", first.Parameters["@user"]);
        Assert.EndsWith("...", first.NormalizedSql);
        Assert.Equal(32, first.NormalizedSql.Length);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            logger.ExecuteLoggedAsync<int>("DELETE FROM logs", _ => throw new InvalidOperationException("boom")));

        logger.LogSuccess("SELECT 1", TimeSpan.FromMilliseconds(30), 2);
        logger.LogSuccess("SELECT 2", TimeSpan.FromMilliseconds(100), 4);

        Assert.Equal(3, logger.EntryCount);
        Assert.Equal(4, emitted.Count);
        CommandLogSummary summary = logger.GetSummary();
        Assert.Equal(3, summary.TotalCommands);
        Assert.Equal(2, summary.SucceededCommands);
        Assert.Equal(1, summary.FailedCommands);
        Assert.Equal(6, summary.TotalRowsAffected);
        Assert.Equal(TimeSpan.FromMilliseconds(100), summary.MaxDuration);
        Assert.Single(logger.GetEntries(minLevel: CommandLogLevel.Error));
    }

    [Fact]
    public async Task SlowQueryWarningHook_GroupsFingerprintsCooldownAndAdvice()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var warnings = new List<SlowQueryWarning>();
        var hook = new SlowQueryWarningHook(
            new SlowQueryThresholds
            {
                WarningThreshold = TimeSpan.FromMilliseconds(50),
                CriticalThreshold = TimeSpan.FromMilliseconds(200),
                PerFingerprintCooldown = TimeSpan.FromSeconds(10),
                IgnorePatterns = ["pg_catalog"]
            },
            onWarning: w => warnings.Add(w),
            clock: () => now);

        Assert.Null(hook.Observe("SELECT 1", TimeSpan.FromMilliseconds(10)));
        Assert.Null(hook.Observe("SELECT * FROM pg_catalog.pg_tables", TimeSpan.FromMilliseconds(500)));

        SlowQueryWarning? first = hook.Observe("SELECT * FROM orders WHERE name LIKE '%foo%' ORDER BY id", TimeSpan.FromMilliseconds(250), "corr-1");
        Assert.NotNull(first);
        Assert.Equal(SlowQuerySeverity.Critical, first.Severity);
        Assert.Contains(first.Advice, static a => a.Contains("SELECT *"));
        Assert.Contains(first.Advice, static a => a.Contains("LIKE"));
        Assert.Contains(first.Advice, static a => a.Contains("LIMIT"));

        SlowQueryWarning? cooledDown = hook.Observe("SELECT * FROM orders WHERE name LIKE '%bar%' ORDER BY id", TimeSpan.FromMilliseconds(300));
        Assert.Null(cooledDown);

        now = now.AddSeconds(11);
        SlowQueryWarning? second = await hook.ExecuteAndMonitorAsync(
            "DELETE FROM sessions",
            async _ =>
            {
                await Task.Yield();
                return 0;
            });
        Assert.Null(second == null ? null : second.ToString());
        Assert.Single(hook.GetWarnings(SlowQuerySeverity.Critical));
        Assert.Equal(2, hook.GetTopSlowFingerprints(2).First().Count);
    }

    [Fact]
    public async Task ConnectionHealthValidator_ValidatesStringsProbesAndTimeouts()
    {
        Assert.Empty(ConnectionHealthValidator.ValidateConnectionString("Data Source=app.db;Timeout=30;Min Pool Size=1;Max Pool Size=10"));

        IReadOnlyList<string> badIssues = ConnectionHealthValidator.ValidateConnectionString("Timeout=-5;Min Pool Size=10;Max Pool Size=2;broken");
        Assert.Contains(badIssues, static i => i.Contains("Data Source"));
        Assert.Contains(badIssues, static i => i.Contains("positive integer"));
        Assert.Contains(badIssues, static i => i.Contains("Min Pool Size"));
        Assert.Contains(badIssues, static i => i.Contains("Malformed"));

        var validator = new ConnectionHealthValidator(new HealthCheckOptions
        {
            DegradedLatencyThreshold = TimeSpan.FromMilliseconds(100),
            UnhealthyLatencyThreshold = TimeSpan.FromMilliseconds(500),
            ValidationTimeout = TimeSpan.FromMilliseconds(50),
            RequireReadWrite = true,
            RequiredCapabilities = ["json", "transactions"],
            MaxConsecutiveFailuresBeforeUnhealthy = 2
        });

        ConnectionHealthReport healthy = validator.EvaluateProbe(
            new ConnectionProbeResult(true, "1.0", false, ["json", "transactions"]),
            TimeSpan.FromMilliseconds(20));
        Assert.Equal(HealthStatus.Healthy, healthy.Status);

        ConnectionHealthReport degraded = validator.EvaluateProbe(
            new ConnectionProbeResult(true, "1.0", true, ["json"]),
            TimeSpan.FromMilliseconds(120));
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(["transactions"], degraded.MissingCapabilities);

        ConnectionHealthReport timedOut = await validator.ValidateAsync(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new ConnectionProbeResult(true);
        });
        Assert.Equal(HealthStatus.Unhealthy, timedOut.Status);
        Assert.Equal(1, timedOut.ConsecutiveFailures);
        Assert.Contains("timed out", timedOut.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, validator.GetHistory().Count);
        validator.Reset();
        Assert.Null(validator.GetLatestReport());
    }
}
