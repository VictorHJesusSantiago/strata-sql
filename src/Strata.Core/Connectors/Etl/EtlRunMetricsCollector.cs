using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace Strata.Core.Connectors.Etl;

public enum StageStatus
{
    Running,
    Succeeded,
    Failed,
    Skipped
}

public sealed record EtlStageSnapshot(
    string StageName,
    StageStatus Status,
    long RowsRead,
    long RowsWritten,
    long RowsRejected,
    long ErrorCount,
    TimeSpan Elapsed,
    double ThroughputRowsPerSec,
    double ErrorRate,
    double P50LatencyMs,
    double P95LatencyMs,
    double P99LatencyMs,
    string? FailureReason);

public sealed record EtlRunSnapshot(
    string RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset CapturedAt,
    TimeSpan TotalElapsed,
    StageStatus OverallStatus,
    long TotalRowsRead,
    long TotalRowsWritten,
    long TotalRowsRejected,
    long TotalErrors,
    IReadOnlyList<EtlStageSnapshot> Stages,
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyDictionary<string, double> Gauges);

public sealed class EtlRunMetricsCollector
{
    private sealed class StageState
    {
        public required string Name { get; init; }
        public StageStatus Status { get; set; } = StageStatus.Running;
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public long RowsRead { get; set; }
        public long RowsWritten { get; set; }
        public long RowsRejected { get; set; }
        public long ErrorCount { get; set; }
        public string? FailureReason { get; set; }
        public double[] LatencyBuffer { get; }
        public int LatencyWriteIndex { get; set; }
        public int LatencyCount { get; set; }

        public StageState(int maxSamples)
        {
            LatencyBuffer = new double[maxSamples];
        }

        public void AddLatency(double latencyMs)
        {
            LatencyBuffer[LatencyWriteIndex] = latencyMs;
            LatencyWriteIndex = (LatencyWriteIndex + 1) % LatencyBuffer.Length;
            if (LatencyCount < LatencyBuffer.Length)
            {
                LatencyCount++;
            }
        }
    }

    public sealed class StageScope : IDisposable
    {
        private readonly EtlRunMetricsCollector _owner;
        private readonly string _stageName;
        private int _disposed;

        internal StageScope(EtlRunMetricsCollector owner, string stageName)
        {
            _owner = owner;
            _stageName = stageName;
        }

        public StageScope RecordRows(long read = 0, long written = 0, long rejected = 0)
        {
            _owner.RecordStageRows(_stageName, read, written, rejected);
            return this;
        }

        public StageScope RecordLatencyMs(double latencyMs)
        {
            _owner.RecordStageLatency(_stageName, latencyMs);
            return this;
        }

        public StageScope RecordError(string? reason = null)
        {
            _owner.RecordStageError(_stageName, reason);
            return this;
        }

        public void Fail(string reason)
        {
            _owner.CompleteStage(_stageName, StageStatus.Failed, reason);
            Interlocked.Exchange(ref _disposed, 1);
        }

        public void Skip(string reason)
        {
            _owner.CompleteStage(_stageName, StageStatus.Skipped, reason);
            Interlocked.Exchange(ref _disposed, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.CompleteStage(_stageName, StageStatus.Succeeded, null);
            }
        }
    }

    private readonly Lock _lock = new();
    private readonly string _runId;
    private readonly int _maxLatencySamplesPerStage;
    private readonly DateTimeOffset _startedAt;
    private readonly Stopwatch _runWatch;
    private readonly Dictionary<string, StageState> _stages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _stageOrder = new();
    private readonly Dictionary<string, long> _counters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _gauges = new(StringComparer.OrdinalIgnoreCase);

    public EtlRunMetricsCollector(string runId, int maxLatencySamplesPerStage = 512)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("RunId must be non-empty.", nameof(runId));
        }

        if (maxLatencySamplesPerStage <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLatencySamplesPerStage), "Must be positive.");
        }

        _runId = runId;
        _maxLatencySamplesPerStage = maxLatencySamplesPerStage;
        _startedAt = DateTimeOffset.UtcNow;
        _runWatch = Stopwatch.StartNew();
    }

    public StageScope BeginStage(string stageName)
    {
        if (string.IsNullOrWhiteSpace(stageName))
        {
            throw new ArgumentException("StageName must be non-empty.", nameof(stageName));
        }

        lock (_lock)
        {
            if (_stages.ContainsKey(stageName))
            {
                throw new InvalidOperationException($"Stage '{stageName}' has already been recorded for run '{_runId}'.");
            }

            _stages[stageName] = new StageState(_maxLatencySamplesPerStage) { Name = stageName };
            _stageOrder.Add(stageName);
        }

        return new StageScope(this, stageName);
    }

    public void IncrementCounter(string name, long delta = 1)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Counter name must be non-empty.", nameof(name));
        }

        lock (_lock)
        {
            _counters.TryGetValue(name, out long current);
            _counters[name] = current + delta;
        }
    }

    public void SetGauge(string name, double value)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Gauge name must be non-empty.", nameof(name));
        }

        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Gauge value must be finite.");
        }

        lock (_lock)
        {
            _gauges[name] = value;
        }
    }

    public EtlRunSnapshot BuildSnapshot()
    {
        lock (_lock)
        {
            var stageSnapshots = new List<EtlStageSnapshot>(_stageOrder.Count);
            long totalRead = 0;
            long totalWritten = 0;
            long totalRejected = 0;
            long totalErrors = 0;
            bool anyFailed = false;
            bool anyRunning = false;

            for (int i = 0; i < _stageOrder.Count; i++)
            {
                StageState state = _stages[_stageOrder[i]];
                TimeSpan elapsed = state.Watch.Elapsed;
                double seconds = Math.Max(elapsed.TotalSeconds, 0.0001);
                double throughput = state.RowsWritten / seconds;
                double errorRate = state.RowsRead == 0 ? 0d : (double)state.ErrorCount / state.RowsRead;

                var (p50, p95, p99) = ComputePercentiles(state.LatencyBuffer, state.LatencyCount);

                stageSnapshots.Add(new EtlStageSnapshot(
                    state.Name,
                    state.Status,
                    state.RowsRead,
                    state.RowsWritten,
                    state.RowsRejected,
                    state.ErrorCount,
                    elapsed,
                    throughput,
                    errorRate,
                    p50,
                    p95,
                    p99,
                    state.FailureReason));

                totalRead += state.RowsRead;
                totalWritten += state.RowsWritten;
                totalRejected += state.RowsRejected;
                totalErrors += state.ErrorCount;

                if (state.Status == StageStatus.Failed)
                {
                    anyFailed = true;
                }
                else if (state.Status == StageStatus.Running)
                {
                    anyRunning = true;
                }
            }

            StageStatus overall = anyFailed
                ? StageStatus.Failed
                : anyRunning
                    ? StageStatus.Running
                    : StageStatus.Succeeded;

            return new EtlRunSnapshot(
                _runId,
                _startedAt,
                DateTimeOffset.UtcNow,
                _runWatch.Elapsed,
                overall,
                totalRead,
                totalWritten,
                totalRejected,
                totalErrors,
                stageSnapshots,
                new Dictionary<string, long>(_counters, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, double>(_gauges, StringComparer.OrdinalIgnoreCase));
        }
    }

    public string FormatReport()
    {
        EtlRunSnapshot snap = BuildSnapshot();
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ETL Run '{snap.RunId}' [{snap.OverallStatus}] elapsed={snap.TotalElapsed.TotalMilliseconds:F1}ms read={snap.TotalRowsRead} written={snap.TotalRowsWritten} rejected={snap.TotalRowsRejected} errors={snap.TotalErrors}"));

        for (int i = 0; i < snap.Stages.Count; i++)
        {
            EtlStageSnapshot st = snap.Stages[i];
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  - {st.StageName} [{st.Status}] read={st.RowsRead} written={st.RowsWritten} rejected={st.RowsRejected} errors={st.ErrorCount} p50={st.P50LatencyMs:F2}ms p95={st.P95LatencyMs:F2}ms p99={st.P99LatencyMs:F2}ms"));
        }

        return sb.ToString();
    }

    private void RecordStageRows(string stageName, long read, long written, long rejected)
    {
        if (read < 0 || written < 0 || rejected < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(read), "Row counts cannot be negative.");
        }

        lock (_lock)
        {
            StageState state = _stages[stageName];
            state.RowsRead += read;
            state.RowsWritten += written;
            state.RowsRejected += rejected;
        }
    }

    private void RecordStageLatency(string stageName, double latencyMs)
    {
        if (latencyMs < 0 || double.IsNaN(latencyMs) || double.IsInfinity(latencyMs))
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMs), latencyMs, "Latency must be finite and non-negative.");
        }

        lock (_lock)
        {
            _stages[stageName].AddLatency(latencyMs);
        }
    }

    private void RecordStageError(string stageName, string? reason)
    {
        lock (_lock)
        {
            StageState state = _stages[stageName];
            state.ErrorCount++;
            if (reason is not null)
            {
                state.FailureReason = reason;
            }
        }
    }

    private void CompleteStage(string stageName, StageStatus status, string? reason)
    {
        lock (_lock)
        {
            StageState state = _stages[stageName];
            if (state.Status != StageStatus.Running)
            {
                return;
            }

            state.Watch.Stop();
            state.Status = status;
            if (reason is not null)
            {
                state.FailureReason = reason;
            }
        }
    }

    private static (double P50, double P95, double P99) ComputePercentiles(double[] buffer, int count)
    {
        if (count == 0)
        {
            return (0d, 0d, 0d);
        }

        var copy = new double[count];
        Array.Copy(buffer, copy, count);
        Array.Sort(copy);
        return (NearestRank(copy, 0.50), NearestRank(copy, 0.95), NearestRank(copy, 0.99));
    }

    private static double NearestRank(double[] sorted, double percentile)
    {
        int index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        index = Math.Clamp(index, 0, sorted.Length - 1);
        return sorted[index];
    }
}
