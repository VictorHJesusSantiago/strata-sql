using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

namespace Strata.Core.Transactions.Optimistic;

public enum LongTxAlertSeverity : byte
{
    Healthy = 0,
    Info = 1,
    Warning = 2,
    Critical = 3,
    Emergency = 4
}

[Flags]
public enum LongTxAlertReasons
{
    None = 0,
    ExceededAgeWarning = 1 << 0,
    ExceededAgeCritical = 1 << 1,
    ExceededAgeEmergency = 1 << 2,
    IdleWithOpenSnapshot = 1 << 3,
    PinningMvccHorizon = 1 << 4,
    ExcessiveCommitLag = 1 << 5,
    LargeWriteSetFootprint = 1 << 6,
    HoldingLocksWhileIdle = 1 << 7
}

public enum DiagnosticActionRecommendation : byte
{
    None = 0,
    Monitor = 1,
    WarnClient = 2,
    CancelActiveStatement = 3,
    TerminateIdleSession = 4,
    ForceRollbackAndReclaim = 5
}

public sealed record ActiveTxDiagnosticSample(
    long TransactionId,
    string SessionTag,
    long SnapshotStartTimestamp,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset LastActivityUtc,
    bool IsReadOnly,
    bool IsCurrentlyExecuting,
    int ReadSetSize,
    int WriteSetSize,
    int HeldLockCount,
    string? CurrentStatementSummary = null);

public sealed record TxDiagnosticThresholds
{
    public TxDiagnosticThresholds(
        TimeSpan? warningAge = null,
        TimeSpan? criticalAge = null,
        TimeSpan? emergencyAge = null,
        TimeSpan? idleSnapshotWarningAge = null,
        long commitLagWarningThreshold = 1_000,
        long commitLagCriticalThreshold = 10_000,
        int largeWriteSetThreshold = 1_000,
        TimeSpan? alertCooldown = null)
    {
        TimeSpan warn = warningAge ?? TimeSpan.FromSeconds(30);
        TimeSpan crit = criticalAge ?? TimeSpan.FromMinutes(2);
        TimeSpan emer = emergencyAge ?? TimeSpan.FromMinutes(10);
        TimeSpan idle = idleSnapshotWarningAge ?? TimeSpan.FromSeconds(15);
        TimeSpan cooldown = alertCooldown ?? TimeSpan.Zero;

        if (warn <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(warningAge), "WarningAge must be positive.");
        }
        if (crit < warn)
        {
            throw new ArgumentOutOfRangeException(nameof(criticalAge), "CriticalAge must be >= WarningAge.");
        }
        if (emer < crit)
        {
            throw new ArgumentOutOfRangeException(nameof(emergencyAge), "EmergencyAge must be >= CriticalAge.");
        }
        if (idle <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(idleSnapshotWarningAge),
                "IdleSnapshotWarningAge must be positive.");
        }
        if (commitLagWarningThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(commitLagWarningThreshold),
                "CommitLagWarningThreshold must be >= 1.");
        }
        if (commitLagCriticalThreshold < commitLagWarningThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(commitLagCriticalThreshold),
                "CommitLagCriticalThreshold must be >= CommitLagWarningThreshold.");
        }
        if (largeWriteSetThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(largeWriteSetThreshold),
                "LargeWriteSetThreshold must be >= 1.");
        }
        if (cooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(alertCooldown), "AlertCooldown cannot be negative.");
        }

        WarningAge = warn;
        CriticalAge = crit;
        EmergencyAge = emer;
        IdleSnapshotWarningAge = idle;
        CommitLagWarningThreshold = commitLagWarningThreshold;
        CommitLagCriticalThreshold = commitLagCriticalThreshold;
        LargeWriteSetThreshold = largeWriteSetThreshold;
        AlertCooldown = cooldown;
    }

    public TimeSpan WarningAge { get; }
    public TimeSpan CriticalAge { get; }
    public TimeSpan EmergencyAge { get; }
    public TimeSpan IdleSnapshotWarningAge { get; }
    public long CommitLagWarningThreshold { get; }
    public long CommitLagCriticalThreshold { get; }
    public int LargeWriteSetThreshold { get; }
    public TimeSpan AlertCooldown { get; }
}

public sealed record LongTxAlertRecord(
    long AlertId,
    long TransactionId,
    string SessionTag,
    LongTxAlertSeverity Severity,
    LongTxAlertReasons Reasons,
    DiagnosticActionRecommendation Recommendation,
    int ImpactScore,
    TimeSpan Age,
    TimeSpan IdleDuration,
    long SnapshotLagCommits,
    bool IsHorizonBlocker,
    long EstimatedPinnedVersions,
    DateTimeOffset EmittedAtUtc,
    bool IsEscalation,
    bool IsAcknowledged,
    string? AcknowledgmentNote);

public sealed record LongTxResolutionRecord(
    long TransactionId,
    LongTxAlertSeverity PeakSeverity,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset ResolvedAtUtc,
    TimeSpan TotalDuration,
    bool WasAcknowledged);

public sealed record LongTxEvaluationReport(
    DateTimeOffset EvaluatedAtUtc,
    int ActiveTransactionCount,
    long GlobalCommitTimestamp,
    long? OldestPinnedSnapshotTimestamp,
    long? OldestActiveTransactionId,
    TimeSpan MaxActiveAge,
    int WarningCount,
    int CriticalCount,
    int EmergencyCount,
    long TotalEstimatedPinnedVersions,
    IReadOnlyList<LongTxAlertRecord> NewlyEmittedAlerts,
    IReadOnlyList<LongTxAlertRecord> ActiveAlerts,
    IReadOnlyList<LongTxResolutionRecord> NewlyResolved);

/// <summary>
/// Diagnostic analyzer and alert deduplicator for long-running transactions that pin
/// MVCC/OCC reclamation horizons, hold locks while idle, or accumulate excessive write-sets.
/// </summary>
public sealed class LongTxDiagnosticAlert
{
    private sealed class ActiveAlertState
    {
        public ActiveAlertState(LongTxAlertRecord current, DateTimeOffset openedAtUtc)
        {
            Current = current;
            PeakSeverity = current.Severity;
            OpenedAtUtc = openedAtUtc;
            LastEmittedAtUtc = current.EmittedAtUtc;
        }

        public LongTxAlertRecord Current { get; set; }
        public LongTxAlertSeverity PeakSeverity { get; set; }
        public DateTimeOffset OpenedAtUtc { get; }
        public DateTimeOffset LastEmittedAtUtc { get; set; }
        public bool IsAcknowledged { get; set; }
        public string? AcknowledgmentNote { get; set; }
    }

    private readonly object _sync = new();
    private readonly TxDiagnosticThresholds _thresholds;
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _maxResolutionHistory;

    private readonly Dictionary<long, ActiveAlertState> _activeAlertStates = new();
    private readonly Queue<LongTxResolutionRecord> _resolutionHistory = new();
    private long _nextAlertId = 1;

    public LongTxDiagnosticAlert(
        TxDiagnosticThresholds? thresholds = null,
        Func<DateTimeOffset>? clock = null,
        int maxResolutionHistory = 256)
    {
        if (maxResolutionHistory < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxResolutionHistory),
                "Maximum resolution history must be >= 1.");
        }

        _thresholds = thresholds ?? new TxDiagnosticThresholds();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxResolutionHistory = maxResolutionHistory;
    }

    public TxDiagnosticThresholds Thresholds => _thresholds;

    public LongTxEvaluationReport Evaluate(
        IReadOnlyList<ActiveTxDiagnosticSample> activeTransactions,
        long globalLatestCommitTimestamp,
        long totalDeadVersionsPendingVacuum = 0)
    {
        ArgumentNullException.ThrowIfNull(activeTransactions);
        if (globalLatestCommitTimestamp < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(globalLatestCommitTimestamp),
                "Global commit timestamp cannot be negative.");
        }
        if (totalDeadVersionsPendingVacuum < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalDeadVersionsPendingVacuum),
                "Pending dead versions cannot be negative.");
        }

        ValidateSamples(activeTransactions, globalLatestCommitTimestamp);

        lock (_sync)
        {
            DateTimeOffset now = _clock();
            long? oldestSnapshotTs = activeTransactions.Count == 0
                ? null
                : activeTransactions.Min(static s => s.SnapshotStartTimestamp);

            long? oldestTxId = null;
            DateTimeOffset earliestOpen = DateTimeOffset.MaxValue;
            TimeSpan maxActiveAge = TimeSpan.Zero;
            long totalBlockerLag = 0;

            foreach (ActiveTxDiagnosticSample sample in activeTransactions)
            {
                TimeSpan age = NonNegative(now - sample.OpenedAtUtc);
                if (age > maxActiveAge)
                {
                    maxActiveAge = age;
                }
                if (sample.OpenedAtUtc < earliestOpen || (sample.OpenedAtUtc == earliestOpen && (!oldestTxId.HasValue || sample.TransactionId < oldestTxId.Value)))
                {
                    earliestOpen = sample.OpenedAtUtc;
                    oldestTxId = sample.TransactionId;
                }
                if (oldestSnapshotTs.HasValue && sample.SnapshotStartTimestamp == oldestSnapshotTs.Value)
                {
                    totalBlockerLag += Math.Max(1L, globalLatestCommitTimestamp - sample.SnapshotStartTimestamp);
                }
            }

            HashSet<long> seenIds = new(activeTransactions.Count);
            List<LongTxAlertRecord> newlyEmitted = new();
            List<LongTxAlertRecord> activeAlerts = new();
            List<LongTxResolutionRecord> newlyResolved = new();
            long totalPinnedReported = 0;
            int warningCount = 0;
            int criticalCount = 0;
            int emergencyCount = 0;

            foreach (ActiveTxDiagnosticSample sample in activeTransactions)
            {
                seenIds.Add(sample.TransactionId);
                TimeSpan age = NonNegative(now - sample.OpenedAtUtc);
                TimeSpan idleDuration = sample.IsCurrentlyExecuting ? TimeSpan.Zero : NonNegative(now - sample.LastActivityUtc);
                long snapshotLag = Math.Max(0L, globalLatestCommitTimestamp - sample.SnapshotStartTimestamp);
                bool isHorizonBlocker = oldestSnapshotTs.HasValue
                    && sample.SnapshotStartTimestamp == oldestSnapshotTs.Value
                    && snapshotLag > 0;

                long pinnedVersions = 0;
                if (isHorizonBlocker && totalDeadVersionsPendingVacuum > 0 && totalBlockerLag > 0)
                {
                    long weight = Math.Max(1L, snapshotLag);
                    pinnedVersions = (long)Math.Round(totalDeadVersionsPendingVacuum * ((double)weight / totalBlockerLag));
                    totalPinnedReported += pinnedVersions;
                }

                LongTxAlertReasons reasons = EvaluateReasons(sample, age, idleDuration, snapshotLag, isHorizonBlocker);
                int impactScore = ComputeImpactScore(sample, age, idleDuration, snapshotLag, isHorizonBlocker, reasons);
                LongTxAlertSeverity severity = ClassifySeverity(sample, age, snapshotLag, isHorizonBlocker, reasons, impactScore);

                if (severity == LongTxAlertSeverity.Healthy)
                {
                    if (ResolveIfPresentUnsafe(sample.TransactionId, now, out LongTxResolutionRecord? resolvedOnHeal))
                    {
                        newlyResolved.Add(resolvedOnHeal);
                    }
                    continue;
                }

                DiagnosticActionRecommendation recommendation = RecommendAction(severity, sample);
                bool shouldEmit = false;
                bool isEscalation = false;

                if (!_activeAlertStates.TryGetValue(sample.TransactionId, out ActiveAlertState? state))
                {
                    LongTxAlertRecord created = new(
                        _nextAlertId++,
                        sample.TransactionId,
                        sample.SessionTag.Trim(),
                        severity,
                        reasons,
                        recommendation,
                        impactScore,
                        age,
                        idleDuration,
                        snapshotLag,
                        isHorizonBlocker,
                        pinnedVersions,
                        now,
                        IsEscalation: false,
                        IsAcknowledged: false,
                        AcknowledgmentNote: null);
                    state = new ActiveAlertState(created, sample.OpenedAtUtc);
                    _activeAlertStates[sample.TransactionId] = state;
                    shouldEmit = true;
                }
                else
                {
                    if (severity > state.Current.Severity)
                    {
                        isEscalation = true;
                        shouldEmit = true;
                        state.IsAcknowledged = false;
                        state.AcknowledgmentNote = null;
                    }
                    else if (!state.IsAcknowledged && (now - state.LastEmittedAtUtc) >= _thresholds.AlertCooldown)
                    {
                        shouldEmit = true;
                    }

                    if (severity > state.PeakSeverity)
                    {
                        state.PeakSeverity = severity;
                    }

                    long alertId = shouldEmit ? _nextAlertId++ : state.Current.AlertId;
                    DateTimeOffset emittedAt = shouldEmit ? now : state.Current.EmittedAtUtc;
                    LongTxAlertRecord updated = new(
                        alertId,
                        sample.TransactionId,
                        sample.SessionTag.Trim(),
                        severity,
                        reasons,
                        recommendation,
                        impactScore,
                        age,
                        idleDuration,
                        snapshotLag,
                        isHorizonBlocker,
                        pinnedVersions,
                        emittedAt,
                        isEscalation,
                        state.IsAcknowledged,
                        state.AcknowledgmentNote);
                    state.Current = updated;
                    if (shouldEmit)
                    {
                        state.LastEmittedAtUtc = now;
                    }
                }

                if (shouldEmit)
                {
                    newlyEmitted.Add(state.Current);
                }
                activeAlerts.Add(state.Current);

                switch (severity)
                {
                    case LongTxAlertSeverity.Warning:
                        warningCount += 1;
                        break;
                    case LongTxAlertSeverity.Critical:
                        criticalCount += 1;
                        break;
                    case LongTxAlertSeverity.Emergency:
                        emergencyCount += 1;
                        break;
                }
            }

            List<long> staleKeys = _activeAlertStates.Keys.Where(id => !seenIds.Contains(id)).ToList();
            foreach (long missingId in staleKeys)
            {
                if (ResolveIfPresentUnsafe(missingId, now, out LongTxResolutionRecord? resolved))
                {
                    newlyResolved.Add(resolved);
                }
            }

            activeAlerts.Sort(CompareAlertsByPriority);
            newlyEmitted.Sort(CompareAlertsByPriority);

            return new LongTxEvaluationReport(
                now,
                activeTransactions.Count,
                globalLatestCommitTimestamp,
                oldestSnapshotTs,
                oldestTxId,
                maxActiveAge,
                warningCount,
                criticalCount,
                emergencyCount,
                totalPinnedReported,
                newlyEmitted,
                activeAlerts,
                newlyResolved);
        }
    }

    public bool AcknowledgeAlert(long txId, string operatorNote)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }
        if (string.IsNullOrWhiteSpace(operatorNote))
        {
            throw new ArgumentException("Acknowledgment note cannot be empty.", nameof(operatorNote));
        }

        lock (_sync)
        {
            if (!_activeAlertStates.TryGetValue(txId, out ActiveAlertState? state))
            {
                return false;
            }

            state.IsAcknowledged = true;
            state.AcknowledgmentNote = operatorNote.Trim();
            state.Current = state.Current with
            {
                IsAcknowledged = true,
                AcknowledgmentNote = state.AcknowledgmentNote
            };
            return true;
        }
    }

    public bool TryGetActiveAlert(long txId, [NotNullWhen(true)] out LongTxAlertRecord? alert)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        lock (_sync)
        {
            if (_activeAlertStates.TryGetValue(txId, out ActiveAlertState? state))
            {
                alert = state.Current;
                return true;
            }
            alert = null;
            return false;
        }
    }

    public IReadOnlyList<LongTxAlertRecord> GetTopOffenders(int maxCount = 10)
    {
        if (maxCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be >= 1.");
        }

        lock (_sync)
        {
            return _activeAlertStates.Values
                .Select(static s => s.Current)
                .OrderByDescending(static a => a.Severity)
                .ThenByDescending(static a => a.ImpactScore)
                .ThenByDescending(static a => a.Age)
                .Take(maxCount)
                .ToList();
        }
    }

    public IReadOnlyList<LongTxResolutionRecord> GetResolutionHistory()
    {
        lock (_sync)
        {
            return _resolutionHistory.ToArray();
        }
    }

    public static string FormatReport(LongTxEvaluationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine($"=== Long-Transaction Diagnostic Report ({report.EvaluatedAtUtc:O}) ===");
        sb.AppendLine(
            $"Active={report.ActiveTransactionCount} | CommitTip={report.GlobalCommitTimestamp} | OldestSnapshot={(report.OldestPinnedSnapshotTimestamp?.ToString() ?? "none")} | Warn={report.WarningCount} Crit={report.CriticalCount} Emer={report.EmergencyCount}");
        foreach (LongTxAlertRecord alert in report.ActiveAlerts)
        {
            sb.AppendLine(
                $"  [{alert.Severity}] T{alert.TransactionId} ({alert.SessionTag}) Score={alert.ImpactScore} Age={alert.Age.TotalSeconds:F1}s Lag={alert.SnapshotLagCommits} Blocker={alert.IsHorizonBlocker} Action={alert.Recommendation} Reasons={alert.Reasons}");
        }
        return sb.ToString().TrimEnd();
    }

    private LongTxAlertReasons EvaluateReasons(
        ActiveTxDiagnosticSample sample,
        TimeSpan age,
        TimeSpan idleDuration,
        long snapshotLag,
        bool isHorizonBlocker)
    {
        LongTxAlertReasons reasons = LongTxAlertReasons.None;

        if (age >= _thresholds.EmergencyAge)
        {
            reasons |= LongTxAlertReasons.ExceededAgeEmergency | LongTxAlertReasons.ExceededAgeCritical | LongTxAlertReasons.ExceededAgeWarning;
        }
        else if (age >= _thresholds.CriticalAge)
        {
            reasons |= LongTxAlertReasons.ExceededAgeCritical | LongTxAlertReasons.ExceededAgeWarning;
        }
        else if (age >= _thresholds.WarningAge)
        {
            reasons |= LongTxAlertReasons.ExceededAgeWarning;
        }

        if (!sample.IsCurrentlyExecuting && idleDuration >= _thresholds.IdleSnapshotWarningAge)
        {
            reasons |= LongTxAlertReasons.IdleWithOpenSnapshot;
            if (sample.HeldLockCount > 0)
            {
                reasons |= LongTxAlertReasons.HoldingLocksWhileIdle;
            }
        }

        if (isHorizonBlocker && snapshotLag >= _thresholds.CommitLagWarningThreshold)
        {
            reasons |= LongTxAlertReasons.PinningMvccHorizon;
        }
        if (snapshotLag >= _thresholds.CommitLagWarningThreshold)
        {
            reasons |= LongTxAlertReasons.ExcessiveCommitLag;
        }
        if (sample.WriteSetSize >= _thresholds.LargeWriteSetThreshold)
        {
            reasons |= LongTxAlertReasons.LargeWriteSetFootprint;
        }

        return reasons;
    }

    private int ComputeImpactScore(
        ActiveTxDiagnosticSample sample,
        TimeSpan age,
        TimeSpan idleDuration,
        long snapshotLag,
        bool isHorizonBlocker,
        LongTxAlertReasons reasons)
    {
        double ageRatio = Math.Min(1.0, age.TotalMilliseconds / _thresholds.EmergencyAge.TotalMilliseconds);
        int score = (int)Math.Round(ageRatio * 40.0);

        if ((reasons & LongTxAlertReasons.IdleWithOpenSnapshot) != 0)
        {
            double idleRatio = Math.Min(1.0, idleDuration.TotalMilliseconds / (_thresholds.IdleSnapshotWarningAge.TotalMilliseconds * 4.0));
            score += 10 + (int)Math.Round(idleRatio * 10.0);
        }

        if ((reasons & LongTxAlertReasons.HoldingLocksWhileIdle) != 0)
        {
            score += 10;
        }

        if (isHorizonBlocker && snapshotLag > 0)
        {
            double lagRatio = Math.Min(1.0, (double)snapshotLag / _thresholds.CommitLagCriticalThreshold);
            score += 10 + (int)Math.Round(lagRatio * 15.0);
        }
        else if (snapshotLag >= _thresholds.CommitLagWarningThreshold)
        {
            score += 8;
        }

        if (sample.WriteSetSize >= _thresholds.LargeWriteSetThreshold)
        {
            double writeRatio = Math.Min(1.0, (double)sample.WriteSetSize / (_thresholds.LargeWriteSetThreshold * 4.0));
            score += 7 + (int)Math.Round(writeRatio * 8.0);
        }

        return Math.Clamp(score, 0, 100);
    }

    private LongTxAlertSeverity ClassifySeverity(
        ActiveTxDiagnosticSample sample,
        TimeSpan age,
        long snapshotLag,
        bool isHorizonBlocker,
        LongTxAlertReasons reasons,
        int impactScore)
    {
        if ((reasons & LongTxAlertReasons.ExceededAgeEmergency) != 0 || (impactScore >= 85 && isHorizonBlocker))
        {
            return LongTxAlertSeverity.Emergency;
        }
        if ((reasons & LongTxAlertReasons.ExceededAgeCritical) != 0
            || snapshotLag >= _thresholds.CommitLagCriticalThreshold
            || ((reasons & LongTxAlertReasons.HoldingLocksWhileIdle) != 0 && age >= _thresholds.WarningAge)
            || impactScore >= 65)
        {
            return LongTxAlertSeverity.Critical;
        }
        if (reasons != LongTxAlertReasons.None || impactScore >= 35)
        {
            return LongTxAlertSeverity.Warning;
        }
        if ((isHorizonBlocker && snapshotLag > 0 && age.TotalMilliseconds >= _thresholds.WarningAge.TotalMilliseconds * 0.5)
            || (sample.HeldLockCount > 0 && age.TotalMilliseconds >= _thresholds.WarningAge.TotalMilliseconds * 0.5))
        {
            return LongTxAlertSeverity.Info;
        }
        return LongTxAlertSeverity.Healthy;
    }

    private static DiagnosticActionRecommendation RecommendAction(
        LongTxAlertSeverity severity,
        ActiveTxDiagnosticSample sample)
    {
        return severity switch
        {
            LongTxAlertSeverity.Emergency => DiagnosticActionRecommendation.ForceRollbackAndReclaim,
            LongTxAlertSeverity.Critical => sample.IsCurrentlyExecuting
                ? DiagnosticActionRecommendation.CancelActiveStatement
                : DiagnosticActionRecommendation.TerminateIdleSession,
            LongTxAlertSeverity.Warning => DiagnosticActionRecommendation.WarnClient,
            LongTxAlertSeverity.Info => DiagnosticActionRecommendation.Monitor,
            _ => DiagnosticActionRecommendation.None
        };
    }

    private bool ResolveIfPresentUnsafe(
        long txId,
        DateTimeOffset resolvedAtUtc,
        [NotNullWhen(true)] out LongTxResolutionRecord? resolved)
    {
        if (!_activeAlertStates.Remove(txId, out ActiveAlertState? state))
        {
            resolved = null;
            return false;
        }

        resolved = new LongTxResolutionRecord(
            txId,
            state.PeakSeverity,
            state.OpenedAtUtc,
            resolvedAtUtc,
            NonNegative(resolvedAtUtc - state.OpenedAtUtc),
            state.IsAcknowledged);
        _resolutionHistory.Enqueue(resolved);
        while (_resolutionHistory.Count > _maxResolutionHistory)
        {
            _resolutionHistory.Dequeue();
        }
        return true;
    }

    private static void ValidateSamples(IReadOnlyList<ActiveTxDiagnosticSample> samples, long globalCommitTs)
    {
        HashSet<long> seen = new(samples.Count);
        foreach (ActiveTxDiagnosticSample s in samples)
        {
            ArgumentNullException.ThrowIfNull(s);
            if (s.TransactionId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(samples), "TransactionId must be positive.");
            }
            if (!seen.Add(s.TransactionId))
            {
                throw new ArgumentException($"Duplicate TransactionId {s.TransactionId} in diagnostic sample.", nameof(samples));
            }
            if (string.IsNullOrWhiteSpace(s.SessionTag))
            {
                throw new ArgumentException($"SessionTag cannot be empty for T{s.TransactionId}.", nameof(samples));
            }
            if (s.SnapshotStartTimestamp < 0 || s.SnapshotStartTimestamp > globalCommitTs)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(samples),
                    $"SnapshotStartTimestamp ({s.SnapshotStartTimestamp}) out of [0..{globalCommitTs}].");
            }
            if (s.LastActivityUtc < s.OpenedAtUtc)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(samples),
                    $"LastActivityUtc cannot precede OpenedAtUtc for T{s.TransactionId}.");
            }
            if (s.ReadSetSize < 0 || s.WriteSetSize < 0 || s.HeldLockCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(samples), "ReadSetSize, WriteSetSize, and HeldLockCount cannot be negative.");
            }
        }
    }

    private static int CompareAlertsByPriority(LongTxAlertRecord left, LongTxAlertRecord right)
    {
        int sevCmp = right.Severity.CompareTo(left.Severity);
        if (sevCmp != 0)
        {
            return sevCmp;
        }
        int scoreCmp = right.ImpactScore.CompareTo(left.ImpactScore);
        if (scoreCmp != 0)
        {
            return scoreCmp;
        }
        return right.Age.CompareTo(left.Age);
    }

    private static TimeSpan NonNegative(TimeSpan span) => span < TimeSpan.Zero ? TimeSpan.Zero : span;
}
