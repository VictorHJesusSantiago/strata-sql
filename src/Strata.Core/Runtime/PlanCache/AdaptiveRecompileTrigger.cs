using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.PlanCache;

public sealed record ExecutionSample(
    long EstimatedRows,
    long ActualRows,
    double DurationMs,
    bool SpilledToDisk,
    long MemoryUsedBytes,
    DateTimeOffset TimestampUtc);

public sealed record RecompilePolicy(
    int WindowSize = 12,
    int MinSamplesBeforeTrigger = 4,
    double RowEstimateErrorThreshold = 8.0,
    double LatencyRegressionFactor = 3.0,
    int ConsecutiveBreachesRequired = 2,
    int CooldownSamples = 5,
    int MaxRecompilesPerPlan = 4,
    double SpillRateThreshold = 0.5)
{
    public void Validate()
    {
        if (WindowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(WindowSize), "WindowSize must be positive.");
        }

        if (MinSamplesBeforeTrigger <= 0 || MinSamplesBeforeTrigger > WindowSize)
        {
            throw new ArgumentOutOfRangeException(nameof(MinSamplesBeforeTrigger), "MinSamplesBeforeTrigger must be between 1 and WindowSize.");
        }

        if (RowEstimateErrorThreshold <= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(RowEstimateErrorThreshold), "RowEstimateErrorThreshold must exceed 1.0.");
        }

        if (LatencyRegressionFactor <= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(LatencyRegressionFactor), "LatencyRegressionFactor must exceed 1.0.");
        }

        if (ConsecutiveBreachesRequired <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ConsecutiveBreachesRequired), "ConsecutiveBreachesRequired must be positive.");
        }

        if (CooldownSamples < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CooldownSamples), "CooldownSamples cannot be negative.");
        }

        if (MaxRecompilesPerPlan <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRecompilesPerPlan), "MaxRecompilesPerPlan must be positive.");
        }

        if (SpillRateThreshold <= 0.0 || SpillRateThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(SpillRateThreshold), "SpillRateThreshold must be in (0, 1].");
        }
    }
}

public sealed record RecompileDecision(
    bool ShouldRecompile,
    string Reason,
    double Confidence,
    double QErrorMedian,
    double LatencyRatio,
    double SpillRate,
    int RemainingCooldown);

public sealed record PlanHealthSnapshot(
    string PlanKey,
    int SampleCount,
    int TotalRecompiles,
    int RemainingCooldown,
    int ConsecutiveBreaches,
    double BaselineDurationMs,
    RecompileDecision? LastDecision);

public sealed class AdaptiveRecompileTrigger
{
    private sealed class PlanTelemetryState
    {
        public Queue<ExecutionSample> Window { get; } = new Queue<ExecutionSample>();
        public double? BaselineDurationMs { get; set; }
        public int ConsecutiveBreaches { get; set; }
        public int RemainingCooldown { get; set; }
        public int TotalRecompiles { get; set; }
        public RecompileDecision? LastDecision { get; set; }
    }

    private readonly object _sync = new object();
    private readonly Dictionary<string, PlanTelemetryState> _states = new Dictionary<string, PlanTelemetryState>(StringComparer.Ordinal);
    private readonly RecompilePolicy _policy;

    public AdaptiveRecompileTrigger(RecompilePolicy? policy = null)
    {
        _policy = policy ?? new RecompilePolicy();
        _policy.Validate();
    }

    public RecompilePolicy Policy => _policy;

    public RecompileDecision RecordExecution(string planKey, ExecutionSample sample)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            throw new ArgumentException("Plan key must not be null or whitespace.", nameof(planKey));
        }

        if (sample is null)
        {
            throw new ArgumentNullException(nameof(sample));
        }

        if (sample.EstimatedRows < 0 || sample.ActualRows < 0 || sample.DurationMs < 0.0 || sample.MemoryUsedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Execution sample metrics cannot be negative.");
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(planKey, out PlanTelemetryState? state))
            {
                state = new PlanTelemetryState();
                _states[planKey] = state;
            }

            state.Window.Enqueue(sample);
            while (state.Window.Count > _policy.WindowSize)
            {
                state.Window.Dequeue();
            }

            if (state.RemainingCooldown > 0)
            {
                state.RemainingCooldown--;
                RecompileDecision cooling = new RecompileDecision(false, "Cooldown active", 0.0, 1.0, 1.0, 0.0, state.RemainingCooldown);
                state.LastDecision = cooling;
                return cooling;
            }

            if (state.Window.Count < _policy.MinSamplesBeforeTrigger)
            {
                RecompileDecision warming = new RecompileDecision(false, "Insufficient samples", 0.0, 1.0, 1.0, 0.0, 0);
                state.LastDecision = warming;
                return warming;
            }

            if (state.BaselineDurationMs is null)
            {
                state.BaselineDurationMs = Math.Max(0.1, ComputeMedian(state.Window.Select(static s => s.DurationMs).ToArray()));
            }

            double qErrorMedian = ComputeMedian(state.Window.Select(ComputeQError).ToArray());
            double currentDurationMedian = ComputeMedian(state.Window.Select(static s => s.DurationMs).ToArray());
            double latencyRatio = currentDurationMedian / state.BaselineDurationMs.Value;
            double spillRate = (double)state.Window.Count(static s => s.SpilledToDisk) / state.Window.Count;

            string? breachReason = EvaluateBreach(qErrorMedian, latencyRatio, spillRate, out double confidence);
            if (breachReason is null)
            {
                state.ConsecutiveBreaches = 0;
                RecompileDecision ok = new RecompileDecision(false, "Healthy", 0.0, qErrorMedian, latencyRatio, spillRate, 0);
                state.LastDecision = ok;
                return ok;
            }

            if (state.TotalRecompiles >= _policy.MaxRecompilesPerPlan)
            {
                RecompileDecision capped = new RecompileDecision(false, "Max recompiles reached", confidence, qErrorMedian, latencyRatio, spillRate, 0);
                state.LastDecision = capped;
                return capped;
            }

            state.ConsecutiveBreaches++;
            if (state.ConsecutiveBreaches < _policy.ConsecutiveBreachesRequired)
            {
                RecompileDecision pending = new RecompileDecision(false, $"Pending breach: {breachReason}", confidence, qErrorMedian, latencyRatio, spillRate, 0);
                state.LastDecision = pending;
                return pending;
            }

            state.TotalRecompiles++;
            state.ConsecutiveBreaches = 0;
            state.RemainingCooldown = _policy.CooldownSamples;
            RecompileDecision trigger = new RecompileDecision(true, breachReason, confidence, qErrorMedian, latencyRatio, spillRate, state.RemainingCooldown);
            state.LastDecision = trigger;
            return trigger;
        }
    }

    public void MarkRecompiled(string planKey, double? newBaselineDurationMs = null)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            throw new ArgumentException("Plan key must not be null or whitespace.", nameof(planKey));
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(planKey, out PlanTelemetryState? state))
            {
                return;
            }

            state.Window.Clear();
            state.ConsecutiveBreaches = 0;
            state.BaselineDurationMs = newBaselineDurationMs.HasValue
                ? Math.Max(0.1, newBaselineDurationMs.Value)
                : null;
        }
    }

    public PlanHealthSnapshot? GetPlanHealthSnapshot(string planKey)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(planKey, out PlanTelemetryState? state))
            {
                return null;
            }

            return new PlanHealthSnapshot(
                planKey,
                state.Window.Count,
                state.TotalRecompiles,
                state.RemainingCooldown,
                state.ConsecutiveBreaches,
                state.BaselineDurationMs ?? 0.0,
                state.LastDecision);
        }
    }

    public bool ResetPlan(string planKey)
    {
        lock (_sync)
        {
            return _states.Remove(planKey);
        }
    }

    private string? EvaluateBreach(double qErrorMedian, double latencyRatio, double spillRate, out double confidence)
    {
        List<string> reasons = new List<string>();
        double maxConfidence = 0.0;

        if (qErrorMedian >= _policy.RowEstimateErrorThreshold)
        {
            reasons.Add($"Q-error {qErrorMedian:F2}x");
            maxConfidence = Math.Max(maxConfidence, Math.Min(1.0, qErrorMedian / (_policy.RowEstimateErrorThreshold * 2.0)));
        }

        if (latencyRatio >= _policy.LatencyRegressionFactor)
        {
            reasons.Add($"Latency {latencyRatio:F2}x");
            maxConfidence = Math.Max(maxConfidence, Math.Min(1.0, latencyRatio / (_policy.LatencyRegressionFactor * 2.0)));
        }

        if (spillRate >= _policy.SpillRateThreshold)
        {
            reasons.Add($"Spill rate {spillRate:P0}");
            maxConfidence = Math.Max(maxConfidence, Math.Min(1.0, spillRate));
        }

        confidence = maxConfidence;
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    private static double ComputeQError(ExecutionSample sample)
    {
        long max = Math.Max(sample.EstimatedRows, sample.ActualRows);
        long min = Math.Max(1L, Math.Min(sample.EstimatedRows, sample.ActualRows));
        return max == 0 ? 1.0 : (double)max / min;
    }

    private static double ComputeMedian(double[] values)
    {
        Array.Sort(values);
        int mid = values.Length / 2;
        return values.Length % 2 == 0
            ? (values[mid - 1] + values[mid]) / 2.0
            : values[mid];
    }
}
