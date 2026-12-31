using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Routing;

public enum ShardHealthState
{
    Healthy,
    Degraded,
    Suspect,
    Unreachable,
    Draining
}

public sealed record HeartbeatPolicy(
    long SuspectTimeoutMs = 5_000,
    long UnreachableTimeoutMs = 15_000,
    int MaxConsecutiveFailures = 3,
    int RecoverySuccessThreshold = 2,
    double DegradedRttThresholdMs = 250.0,
    long DegradedLagMs = 2_000,
    double EwmaAlpha = 0.25,
    int MaxIntervalHistory = 32);

public sealed record HeartbeatSample(
    string ShardId,
    long TimestampMs,
    double RttMs,
    bool IsSuccess,
    long ReplicationLagMs = 0,
    int QueueDepth = 0);

public sealed record ShardHealthStatus(
    string ShardId,
    ShardHealthState State,
    long LastHeartbeatMs,
    long LastSuccessMs,
    int ConsecutiveFailures,
    int ConsecutiveSuccesses,
    double EwmaRttMs,
    double SuspicionPhi,
    long ReplicationLagMs,
    int QueueDepth);

public sealed record ClusterHealthSummary(
    int TotalShards,
    int HealthyCount,
    int DegradedCount,
    int SuspectCount,
    int UnreachableCount,
    int DrainingCount,
    double AverageEwmaRttMs);

public sealed class ShardHealthHeartbeat
{
    private sealed class ShardTracker
    {
        public required string ShardId { get; init; }
        public ShardHealthState State { get; set; } = ShardHealthState.Healthy;
        public long LastHeartbeatMs { get; set; }
        public long LastSuccessMs { get; set; }
        public int ConsecutiveFailures { get; set; }
        public int ConsecutiveSuccesses { get; set; }
        public double EwmaRttMs { get; set; }
        public bool HasRttSample { get; set; }
        public double SuspicionPhi { get; set; }
        public long ReplicationLagMs { get; set; }
        public int QueueDepth { get; set; }
        public Queue<double> IntervalsMs { get; } = new();
    }

    private readonly HeartbeatPolicy _policy;
    private readonly Dictionary<string, ShardTracker> _shards = new(StringComparer.Ordinal);

    public ShardHealthHeartbeat(HeartbeatPolicy? policy = null)
    {
        _policy = policy ?? new HeartbeatPolicy();
        ValidatePolicy(_policy);
    }

    public int ShardCount => _shards.Count;

    public void RegisterShard(string shardId, long initialTimestampMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        if (_shards.ContainsKey(shardId))
        {
            throw new InvalidOperationException($"Shard '{shardId}' is already registered.");
        }

        _shards[shardId] = new ShardTracker
        {
            ShardId = shardId,
            LastHeartbeatMs = initialTimestampMs,
            LastSuccessMs = initialTimestampMs,
            State = ShardHealthState.Healthy
        };
    }

    public bool UnregisterShard(string shardId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        return _shards.Remove(shardId);
    }

    public ShardHealthStatus RecordHeartbeat(HeartbeatSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (!_shards.TryGetValue(sample.ShardId, out ShardTracker? tracker))
        {
            throw new KeyNotFoundException($"Shard '{sample.ShardId}' is not registered.");
        }
        if (sample.RttMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "RTT cannot be negative.");
        }
        if (sample.ReplicationLagMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Replication lag cannot be negative.");
        }

        if (sample.TimestampMs < tracker.LastHeartbeatMs)
        {
            return ToStatus(tracker);
        }

        long deltaMs = sample.TimestampMs - tracker.LastHeartbeatMs;
        tracker.LastHeartbeatMs = sample.TimestampMs;
        tracker.ReplicationLagMs = sample.ReplicationLagMs;
        tracker.QueueDepth = sample.QueueDepth;

        if (sample.IsSuccess)
        {
            if (deltaMs > 0)
            {
                tracker.IntervalsMs.Enqueue(deltaMs);
                while (tracker.IntervalsMs.Count > _policy.MaxIntervalHistory)
                {
                    tracker.IntervalsMs.Dequeue();
                }
            }

            tracker.LastSuccessMs = sample.TimestampMs;
            tracker.ConsecutiveFailures = 0;
            tracker.ConsecutiveSuccesses++;
            tracker.SuspicionPhi = 0.0;
            tracker.EwmaRttMs = tracker.HasRttSample
                ? (_policy.EwmaAlpha * sample.RttMs) + ((1.0 - _policy.EwmaAlpha) * tracker.EwmaRttMs)
                : sample.RttMs;
            tracker.HasRttSample = true;

            if (tracker.State != ShardHealthState.Draining)
            {
                bool isDegraded = tracker.EwmaRttMs > _policy.DegradedRttThresholdMs ||
                                  tracker.ReplicationLagMs > _policy.DegradedLagMs;
                if (tracker.State is ShardHealthState.Unreachable or ShardHealthState.Suspect)
                {
                    if (tracker.ConsecutiveSuccesses >= _policy.RecoverySuccessThreshold)
                    {
                        tracker.State = isDegraded ? ShardHealthState.Degraded : ShardHealthState.Healthy;
                    }
                    else
                    {
                        tracker.State = ShardHealthState.Suspect;
                    }
                }
                else
                {
                    tracker.State = isDegraded ? ShardHealthState.Degraded : ShardHealthState.Healthy;
                }
            }
        }
        else
        {
            tracker.ConsecutiveSuccesses = 0;
            tracker.ConsecutiveFailures++;
            if (tracker.State != ShardHealthState.Draining)
            {
                tracker.State = tracker.ConsecutiveFailures >= _policy.MaxConsecutiveFailures
                    ? ShardHealthState.Unreachable
                    : ShardHealthState.Suspect;
            }
        }

        return ToStatus(tracker);
    }

    public IReadOnlyList<ShardHealthStatus> EvaluateCluster(long nowMs)
    {
        List<ShardHealthStatus> results = new(_shards.Count);
        foreach (ShardTracker tracker in _shards.Values.OrderBy(s => s.ShardId, StringComparer.Ordinal))
        {
            if (tracker.State != ShardHealthState.Draining)
            {
                long silenceMs = Math.Max(0, nowMs - tracker.LastSuccessMs);
                tracker.SuspicionPhi = ComputeSuspicionPhi(tracker, silenceMs);

                if (silenceMs >= _policy.UnreachableTimeoutMs)
                {
                    tracker.State = ShardHealthState.Unreachable;
                }
                else if (silenceMs >= _policy.SuspectTimeoutMs && tracker.State != ShardHealthState.Unreachable)
                {
                    tracker.State = ShardHealthState.Suspect;
                }
            }

            results.Add(ToStatus(tracker));
        }

        return results;
    }

    public ShardHealthStatus BeginDrain(string shardId, long nowMs)
    {
        if (!_shards.TryGetValue(shardId, out ShardTracker? tracker))
        {
            throw new KeyNotFoundException($"Shard '{shardId}' is not registered.");
        }
        tracker.State = ShardHealthState.Draining;
        tracker.LastHeartbeatMs = Math.Max(tracker.LastHeartbeatMs, nowMs);
        return ToStatus(tracker);
    }

    public bool IsRoutable(string shardId, bool allowDegraded = true)
    {
        if (!_shards.TryGetValue(shardId, out ShardTracker? tracker))
        {
            return false;
        }
        return tracker.State == ShardHealthState.Healthy ||
               (allowDegraded && tracker.State == ShardHealthState.Degraded);
    }

    public IReadOnlyList<string> GetHealthyShards(bool includeDegraded = true)
    {
        return _shards.Values
            .Where(s => s.State == ShardHealthState.Healthy || (includeDegraded && s.State == ShardHealthState.Degraded))
            .Select(s => s.ShardId)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    public ShardHealthStatus GetStatus(string shardId)
    {
        if (!_shards.TryGetValue(shardId, out ShardTracker? tracker))
        {
            throw new KeyNotFoundException($"Shard '{shardId}' is not registered.");
        }
        return ToStatus(tracker);
    }

    public ClusterHealthSummary GetClusterSummary()
    {
        int healthy = 0, degraded = 0, suspect = 0, unreachable = 0, draining = 0;
        double rttSum = 0.0;
        int rttCount = 0;

        foreach (ShardTracker tracker in _shards.Values)
        {
            switch (tracker.State)
            {
                case ShardHealthState.Healthy: healthy++; break;
                case ShardHealthState.Degraded: degraded++; break;
                case ShardHealthState.Suspect: suspect++; break;
                case ShardHealthState.Unreachable: unreachable++; break;
                case ShardHealthState.Draining: draining++; break;
            }
            if (tracker.HasRttSample)
            {
                rttSum += tracker.EwmaRttMs;
                rttCount++;
            }
        }

        double avgRtt = rttCount > 0 ? rttSum / rttCount : 0.0;
        return new ClusterHealthSummary(_shards.Count, healthy, degraded, suspect, unreachable, draining, avgRtt);
    }

    private double ComputeSuspicionPhi(ShardTracker tracker, long silenceMs)
    {
        if (silenceMs <= 0)
        {
            return 0.0;
        }

        double meanMs = tracker.IntervalsMs.Count >= 3
            ? tracker.IntervalsMs.Average()
            : _policy.SuspectTimeoutMs / 2.0;
        double clampedMean = Math.Max(1.0, meanMs);
        double ratio = silenceMs / clampedMean;
        return Math.Round(Math.Log10(1.0 + Math.Pow(ratio, 2.0)), 4);
    }

    private static ShardHealthStatus ToStatus(ShardTracker t) => new(
        t.ShardId,
        t.State,
        t.LastHeartbeatMs,
        t.LastSuccessMs,
        t.ConsecutiveFailures,
        t.ConsecutiveSuccesses,
        t.EwmaRttMs,
        t.SuspicionPhi,
        t.ReplicationLagMs,
        t.QueueDepth);

    private static void ValidatePolicy(HeartbeatPolicy policy)
    {
        if (policy.SuspectTimeoutMs <= 0 || policy.UnreachableTimeoutMs <= policy.SuspectTimeoutMs)
        {
            throw new ArgumentException("UnreachableTimeoutMs must be greater than SuspectTimeoutMs and both must be positive.");
        }
        if (policy.MaxConsecutiveFailures <= 0 || policy.RecoverySuccessThreshold <= 0)
        {
            throw new ArgumentException("Failure and recovery thresholds must be positive.");
        }
        if (policy.EwmaAlpha is <= 0.0 or > 1.0)
        {
            throw new ArgumentException("EwmaAlpha must be in (0, 1].");
        }
    }
}
