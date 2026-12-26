using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Replication;

public enum ReplicationHealthState : byte
{
    Healthy = 0,
    WarningLag = 1,
    CriticalLag = 2,
    Stalled = 3,
    Disconnected = 4
}

public sealed record LagThresholds(
    long WarningLagLsn = 1_000,
    long CriticalLagLsn = 10_000,
    long WarningReplayLagMs = 1_000,
    long CriticalReplayLagMs = 5_000,
    long StaleHeartbeatTimeoutMs = 10_000,
    long MaxFailoverDataLossLsn = 500);

public sealed record StandbyLagMetrics(
    string StandbyName,
    ReplicationHealthState Health,
    long PrimaryLsn,
    long ReceivedLsn,
    long FlushedLsn,
    long AppliedLsn,
    long WriteLagLsn,
    long FlushLagLsn,
    long ReplayLagLsn,
    long ByteLag,
    long WriteLagMs,
    long FlushLagMs,
    long ReplayLagMs,
    double ApplyRateLsnPerSec,
    double? EstimatedCatchupMs,
    long StaleAgeMs);

public sealed record FailoverCandidateRank(
    int Rank,
    string StandbyName,
    ReplicationHealthState Health,
    long AppliedLsn,
    long FlushedLsn,
    long PotentialDataLossLsn,
    long ReplayLagMs,
    bool EligibleForAutoFailover);

public sealed record ClusterReplicationSummary(
    long PrimaryLsn,
    long PrimaryBytes,
    double PrimaryWriteRateLsnPerSec,
    int TotalStandbys,
    int HealthyStandbys,
    int DegradedStandbys,
    int DisconnectedStandbys,
    long MaxReplayLagLsn,
    long MaxReplayLagMs,
    IReadOnlyList<StandbyLagMetrics> Standbys);

/// <summary>
/// Monitors primary-to-standby replication lag across LSN, byte, and interpolated time dimensions,
/// estimates catch-up ETA via EWMA rates, classifies standby health, and ranks failover candidates.
/// </summary>
public sealed class ReplicationLagMonitor
{
    private readonly record struct PrimarySample(long Lsn, long Bytes, long TimestampMs);

    private sealed class StandbyMonitorState
    {
        public StandbyMonitorState(string standbyName, long timestampMs)
        {
            StandbyName = standbyName;
            LastSampleTimestampMs = timestampMs;
        }

        public string StandbyName { get; }
        public long ReceivedLsn { get; set; }
        public long FlushedLsn { get; set; }
        public long AppliedLsn { get; set; }
        public long ReceivedBytes { get; set; }
        public long LastSampleTimestampMs { get; set; }
        public double ApplyRateLsnPerSec { get; set; }
        public int ConsecutiveZeroProgressSamples { get; set; }
    }

    private readonly int _maxPrimaryHistory;
    private readonly double _ewmaAlpha;
    private readonly List<PrimarySample> _primaryHistory = new();
    private readonly Dictionary<string, StandbyMonitorState> _standbys = new(StringComparer.Ordinal);
    private LagThresholds _thresholds;
    private long _primaryLsn;
    private long _primaryBytes;
    private long _lastPrimaryTimestampMs;
    private double _primaryWriteRateLsnPerSec;

    public ReplicationLagMonitor(
        LagThresholds? thresholds = null,
        double ewmaAlpha = 0.35,
        int maxPrimaryHistory = 4096)
    {
        if (!double.IsFinite(ewmaAlpha) || ewmaAlpha <= 0.0 || ewmaAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ewmaAlpha), "EWMA alpha must be in (0, 1].");
        }
        if (maxPrimaryHistory < 16 || maxPrimaryHistory > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPrimaryHistory), "Max primary history must be between 16 and 100,000.");
        }

        _thresholds = ValidateThresholds(thresholds ?? new LagThresholds());
        _ewmaAlpha = ewmaAlpha;
        _maxPrimaryHistory = maxPrimaryHistory;
    }

    public LagThresholds Thresholds => _thresholds;
    public long PrimaryLsn => _primaryLsn;
    public long PrimaryBytes => _primaryBytes;
    public double PrimaryWriteRateLsnPerSec => _primaryWriteRateLsnPerSec;
    public int StandbyCount => _standbys.Count;

    public void UpdateThresholds(LagThresholds newThresholds)
    {
        _thresholds = ValidateThresholds(newThresholds);
    }

    public void RecordPrimaryProgress(long primaryLsn, long primaryBytes, long timestampMs)
    {
        if (primaryLsn < 0 || primaryBytes < 0 || timestampMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(primaryLsn), "Primary progress metrics cannot be negative.");
        }
        if (primaryLsn < _primaryLsn)
        {
            throw new StrataStorageException(
                "ST7442",
                $"Primary LSN regression: {primaryLsn} < {_primaryLsn}.");
        }
        if (primaryBytes < _primaryBytes)
        {
            throw new StrataStorageException(
                "ST7442",
                $"Primary byte offset regression: {primaryBytes} < {_primaryBytes}.");
        }
        if (timestampMs < _lastPrimaryTimestampMs)
        {
            throw new StrataStorageException(
                "ST7442",
                $"Primary timestamp regression: {timestampMs} < {_lastPrimaryTimestampMs}.");
        }

        if (_primaryHistory.Count > 0 && timestampMs > _lastPrimaryTimestampMs)
        {
            long dtMs = timestampMs - _lastPrimaryTimestampMs;
            double instantRate = ((primaryLsn - _primaryLsn) * 1000.0) / dtMs;
            _primaryWriteRateLsnPerSec = _primaryWriteRateLsnPerSec <= 0.0 && _primaryHistory.Count == 1
                ? instantRate
                : (_ewmaAlpha * instantRate) + ((1.0 - _ewmaAlpha) * _primaryWriteRateLsnPerSec);
        }

        _primaryLsn = primaryLsn;
        _primaryBytes = primaryBytes;
        _lastPrimaryTimestampMs = timestampMs;

        if (_primaryHistory.Count > 0 && _primaryHistory[_primaryHistory.Count - 1].Lsn == primaryLsn)
        {
            _primaryHistory[_primaryHistory.Count - 1] = new PrimarySample(primaryLsn, primaryBytes, timestampMs);
        }
        else
        {
            _primaryHistory.Add(new PrimarySample(primaryLsn, primaryBytes, timestampMs));
            if (_primaryHistory.Count > _maxPrimaryHistory)
            {
                _primaryHistory.RemoveAt(0);
            }
        }
    }

    public StandbyLagMetrics RecordStandbyProgress(
        string standbyName,
        long receivedLsn,
        long flushedLsn,
        long appliedLsn,
        long receivedBytes,
        long sampleTimestampMs)
    {
        if (string.IsNullOrWhiteSpace(standbyName))
        {
            throw new ArgumentException("Standby name cannot be empty.", nameof(standbyName));
        }
        if (receivedLsn < 0 || flushedLsn < 0 || appliedLsn < 0 || receivedBytes < 0 || sampleTimestampMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(receivedLsn), "Standby metrics cannot be negative.");
        }
        if (appliedLsn > flushedLsn || flushedLsn > receivedLsn)
        {
            throw new StrataStorageException(
                "ST7441",
                $"Invalid standby lag watermarks: applied ({appliedLsn}) <= flushed ({flushedLsn}) <= received ({receivedLsn}) required.");
        }

        string normalized = standbyName.Trim();
        if (!_standbys.TryGetValue(normalized, out StandbyMonitorState? state))
        {
            state = new StandbyMonitorState(normalized, sampleTimestampMs);
            _standbys.Add(normalized, state);
        }
        else
        {
            if (receivedLsn < state.ReceivedLsn || flushedLsn < state.FlushedLsn || appliedLsn < state.AppliedLsn)
            {
                throw new StrataStorageException(
                    "ST7442",
                    $"Standby '{normalized}' LSN regression detected.");
            }
            if (sampleTimestampMs < state.LastSampleTimestampMs)
            {
                throw new StrataStorageException(
                    "ST7442",
                    $"Standby '{normalized}' sample timestamp regression: {sampleTimestampMs} < {state.LastSampleTimestampMs}.");
            }

            long dtMs = sampleTimestampMs - state.LastSampleTimestampMs;
            long deltaApplied = appliedLsn - state.AppliedLsn;
            if (dtMs > 0)
            {
                double instantApplyRate = (deltaApplied * 1000.0) / dtMs;
                state.ApplyRateLsnPerSec = state.ApplyRateLsnPerSec <= 0.0 && deltaApplied > 0
                    ? instantApplyRate
                    : (_ewmaAlpha * instantApplyRate) + ((1.0 - _ewmaAlpha) * state.ApplyRateLsnPerSec);
            }

            if (deltaApplied == 0 && appliedLsn < _primaryLsn)
            {
                state.ConsecutiveZeroProgressSamples++;
            }
            else
            {
                state.ConsecutiveZeroProgressSamples = 0;
            }
        }

        state.ReceivedLsn = receivedLsn;
        state.FlushedLsn = flushedLsn;
        state.AppliedLsn = appliedLsn;
        state.ReceivedBytes = receivedBytes;
        state.LastSampleTimestampMs = sampleTimestampMs;

        return ComputeMetrics(state, Math.Max(sampleTimestampMs, _lastPrimaryTimestampMs));
    }

    public bool TryGetStandbyMetrics(
        string standbyName,
        long currentTimestampMs,
        [NotNullWhen(true)] out StandbyLagMetrics? metrics)
    {
        if (currentTimestampMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimestampMs), "Current timestamp cannot be negative.");
        }

        metrics = null;
        if (string.IsNullOrWhiteSpace(standbyName))
        {
            return false;
        }
        if (!_standbys.TryGetValue(standbyName.Trim(), out StandbyMonitorState? state))
        {
            return false;
        }

        metrics = ComputeMetrics(state, currentTimestampMs);
        return true;
    }

    public StandbyLagMetrics GetStandbyMetricsOrThrow(string standbyName, long currentTimestampMs)
    {
        if (!TryGetStandbyMetrics(standbyName, currentTimestampMs, out StandbyLagMetrics? metrics))
        {
            throw new StrataStorageException("ST7443", $"Standby '{standbyName}' is not registered in lag monitor.");
        }
        return metrics;
    }

    public IReadOnlyList<FailoverCandidateRank> RankFailoverCandidates(long currentTimestampMs)
    {
        if (currentTimestampMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimestampMs), "Current timestamp cannot be negative.");
        }

        List<StandbyLagMetrics> evaluated = _standbys.Values
            .Select(s => ComputeMetrics(s, currentTimestampMs))
            .OrderByDescending(static m => m.Health != ReplicationHealthState.Disconnected)
            .ThenByDescending(static m => m.AppliedLsn)
            .ThenByDescending(static m => m.FlushedLsn)
            .ThenBy(static m => m.ReplayLagMs)
            .ThenBy(static m => m.StandbyName, StringComparer.Ordinal)
            .ToList();

        List<FailoverCandidateRank> ranked = new(evaluated.Count);
        for (int i = 0; i < evaluated.Count; i++)
        {
            StandbyLagMetrics m = evaluated[i];
            long potentialDataLoss = m.FlushLagLsn;
            bool eligible = m.Health != ReplicationHealthState.Disconnected
                && potentialDataLoss <= _thresholds.MaxFailoverDataLossLsn;

            ranked.Add(new FailoverCandidateRank(
                i + 1,
                m.StandbyName,
                m.Health,
                m.AppliedLsn,
                m.FlushedLsn,
                potentialDataLoss,
                m.ReplayLagMs,
                eligible));
        }

        return ranked;
    }

    public ClusterReplicationSummary GetClusterSummary(long currentTimestampMs)
    {
        if (currentTimestampMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimestampMs), "Current timestamp cannot be negative.");
        }

        List<StandbyLagMetrics> snapshots = _standbys.Values
            .OrderBy(static s => s.StandbyName, StringComparer.Ordinal)
            .Select(s => ComputeMetrics(s, currentTimestampMs))
            .ToList();

        int healthy = 0;
        int degraded = 0;
        int disconnected = 0;
        long maxLagLsn = 0;
        long maxLagMs = 0;

        foreach (StandbyLagMetrics item in snapshots)
        {
            if (item.Health == ReplicationHealthState.Healthy)
            {
                healthy++;
            }
            else if (item.Health == ReplicationHealthState.Disconnected)
            {
                disconnected++;
            }
            else
            {
                degraded++;
            }

            if (item.ReplayLagLsn > maxLagLsn)
            {
                maxLagLsn = item.ReplayLagLsn;
            }
            if (item.ReplayLagMs > maxLagMs)
            {
                maxLagMs = item.ReplayLagMs;
            }
        }

        return new ClusterReplicationSummary(
            _primaryLsn,
            _primaryBytes,
            _primaryWriteRateLsnPerSec,
            snapshots.Count,
            healthy,
            degraded,
            disconnected,
            maxLagLsn,
            maxLagMs,
            snapshots);
    }

    public bool RemoveStandby(string standbyName)
    {
        if (string.IsNullOrWhiteSpace(standbyName))
        {
            return false;
        }
        return _standbys.Remove(standbyName.Trim());
    }

    private StandbyLagMetrics ComputeMetrics(StandbyMonitorState state, long referenceTimestampMs)
    {
        long effectiveTimeMs = Math.Max(referenceTimestampMs, state.LastSampleTimestampMs);
        long writeLagLsn = Math.Max(0L, _primaryLsn - state.ReceivedLsn);
        long flushLagLsn = Math.Max(0L, _primaryLsn - state.FlushedLsn);
        long replayLagLsn = Math.Max(0L, _primaryLsn - state.AppliedLsn);
        long byteLag = Math.Max(0L, _primaryBytes - state.ReceivedBytes);

        long writeLagMs = ComputeTimeLagMs(state.ReceivedLsn, effectiveTimeMs);
        long flushLagMs = ComputeTimeLagMs(state.FlushedLsn, effectiveTimeMs);
        long replayLagMs = ComputeTimeLagMs(state.AppliedLsn, effectiveTimeMs);
        long staleAgeMs = Math.Max(0L, referenceTimestampMs - state.LastSampleTimestampMs);

        double? catchupMs = null;
        if (replayLagLsn == 0)
        {
            catchupMs = 0.0;
        }
        else
        {
            double netRate = state.ApplyRateLsnPerSec - _primaryWriteRateLsnPerSec;
            if (netRate > 1e-6)
            {
                catchupMs = (replayLagLsn / netRate) * 1000.0;
            }
        }

        ReplicationHealthState health = ClassifyHealth(state, replayLagLsn, replayLagMs, staleAgeMs);
        return new StandbyLagMetrics(
            state.StandbyName,
            health,
            _primaryLsn,
            state.ReceivedLsn,
            state.FlushedLsn,
            state.AppliedLsn,
            writeLagLsn,
            flushLagLsn,
            replayLagLsn,
            byteLag,
            writeLagMs,
            flushLagMs,
            replayLagMs,
            state.ApplyRateLsnPerSec,
            catchupMs,
            staleAgeMs);
    }

    private long ComputeTimeLagMs(long watermarkLsn, long referenceTimestampMs)
    {
        if (watermarkLsn >= _primaryLsn || _primaryHistory.Count == 0)
        {
            return 0L;
        }

        int low = 0;
        int high = _primaryHistory.Count - 1;
        int firstAheadIndex = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (_primaryHistory[mid].Lsn > watermarkLsn)
            {
                firstAheadIndex = mid;
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        if (firstAheadIndex < 0)
        {
            return 0L;
        }

        long aheadTimestamp = _primaryHistory[firstAheadIndex].TimestampMs;
        return Math.Max(0L, referenceTimestampMs - aheadTimestamp);
    }

    private ReplicationHealthState ClassifyHealth(
        StandbyMonitorState state,
        long replayLagLsn,
        long replayLagMs,
        long staleAgeMs)
    {
        if (staleAgeMs >= _thresholds.StaleHeartbeatTimeoutMs)
        {
            return ReplicationHealthState.Disconnected;
        }
        if (state.ConsecutiveZeroProgressSamples >= 3 && replayLagLsn > 0)
        {
            return ReplicationHealthState.Stalled;
        }
        if (replayLagLsn >= _thresholds.CriticalLagLsn || replayLagMs >= _thresholds.CriticalReplayLagMs)
        {
            return ReplicationHealthState.CriticalLag;
        }
        if (replayLagLsn >= _thresholds.WarningLagLsn || replayLagMs >= _thresholds.WarningReplayLagMs)
        {
            return ReplicationHealthState.WarningLag;
        }
        return ReplicationHealthState.Healthy;
    }

    private static LagThresholds ValidateThresholds(LagThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        if (thresholds.WarningLagLsn <= 0 || thresholds.CriticalLagLsn < thresholds.WarningLagLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "LSN lag thresholds are invalid.");
        }
        if (thresholds.WarningReplayLagMs <= 0 || thresholds.CriticalReplayLagMs < thresholds.WarningReplayLagMs)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "Replay time lag thresholds are invalid.");
        }
        if (thresholds.StaleHeartbeatTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "Stale heartbeat timeout must be positive.");
        }
        if (thresholds.MaxFailoverDataLossLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "Max failover data loss LSN cannot be negative.");
        }
        return thresholds;
    }
}
