using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Distributed;

public enum HeuristicResolutionPolicy : byte
{
    ManualOnly = 1,
    AutoAbortAfterTimeout = 2,
    AutoCommitAfterTimeout = 3,
    ImpactAwareAbort = 4
}

public enum HeuristicDecisionKind : byte
{
    Commit = 1,
    Abort = 2
}

public enum HeuristicRecommendationAction : byte
{
    Wait = 1,
    RecommendAbort = 2,
    RecommendCommit = 3,
    EscalateManual = 4
}

public enum HeuristicReconciliationOutcome : byte
{
    CleanCoordinatorResolution = 1,
    MatchedHeuristic = 2,
    HeuristicMismatchConflict = 3
}

public sealed record HeuristicPolicyConfig(
    HeuristicResolutionPolicy Policy,
    TimeSpan GracePeriod,
    TimeSpan HardTimeout,
    int BlockedWaitersThreshold = 2,
    int HeldLocksThreshold = 8);

public sealed record InDoubtCandidateAssessment(
    string GlobalTxId,
    string CoordinatorId,
    TimeSpan InDoubtAge,
    int HeldLockCount,
    int BlockedWaiterCount,
    double UrgencyScore,
    HeuristicRecommendationAction RecommendedAction,
    string Rationale);

public sealed record HeuristicResolutionAuditEntry(
    string GlobalTxId,
    HeuristicDecisionKind Decision,
    bool IsAutomatic,
    string Reason,
    DateTimeOffset ResolvedAtUtc,
    ParticipantTxPhase ResultingPhase);

public sealed record HeuristicConflictRecord(
    string GlobalTxId,
    HeuristicDecisionKind HeuristicDecision,
    TwoPhaseCommitDecision CoordinatorDecision,
    DateTimeOffset DetectedAtUtc,
    bool IsAcknowledged,
    string? RemediationNotes,
    DateTimeOffset? AcknowledgedAtUtc);

public sealed record HeuristicReconciliationResult(
    string GlobalTxId,
    HeuristicReconciliationOutcome Outcome,
    HeuristicConflictRecord? Conflict);

public sealed record HeuristicResolverMetrics(
    long TotalEvaluations,
    long TotalAutoResolutions,
    long TotalManualResolutions,
    long TotalMatchedReconciliations,
    long TotalMismatchConflicts,
    int PendingUnacknowledgedConflicts);

/// <summary>
/// Resolves in-doubt 2PC prepared transactions under configurable heuristic policies
/// or manual operator intervention, records an audit trail, and reconciles delayed
/// coordinator decisions while flagging heuristic-mismatch hazards.
/// </summary>
public sealed class HeuristicTxResolver
{
    private readonly object _sync = new();
    private readonly HeuristicPolicyConfig _config;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<HeuristicResolutionAuditEntry> _auditTrail = new();
    private readonly Dictionary<string, HeuristicConflictRecord> _conflicts = new(StringComparer.Ordinal);
    private long _totalEvaluations;
    private long _totalAutoResolutions;
    private long _totalManualResolutions;
    private long _totalMatchedReconciliations;
    private long _totalMismatchConflicts;

    public HeuristicTxResolver(HeuristicPolicyConfig? policyConfig = null, Func<DateTimeOffset>? clock = null)
    {
        HeuristicPolicyConfig resolved = policyConfig ?? new HeuristicPolicyConfig(
            HeuristicResolutionPolicy.AutoAbortAfterTimeout,
            GracePeriod: TimeSpan.FromSeconds(15),
            HardTimeout: TimeSpan.FromSeconds(60));
        ValidateConfig(resolved);
        _config = resolved;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public HeuristicPolicyConfig PolicyConfig => _config;

    public IReadOnlyList<InDoubtCandidateAssessment> AssessInDoubtTransactions(
        PreparedTxParticipantLog participantLog,
        IReadOnlyDictionary<string, int>? blockedWaitersByGlobalTx = null)
    {
        ArgumentNullException.ThrowIfNull(participantLog);
        IReadOnlyList<PreparedParticipantEntry> inDoubt = participantLog.GetInDoubtTransactions();

        lock (_sync)
        {
            _totalEvaluations += 1;
            DateTimeOffset now = _clock();
            List<InDoubtCandidateAssessment> assessments = new(inDoubt.Count);

            foreach (PreparedParticipantEntry entry in inDoubt)
            {
                TimeSpan age = now > entry.PreparedAtUtc ? now - entry.PreparedAtUtc : TimeSpan.Zero;
                int waiters = 0;
                if (blockedWaitersByGlobalTx is not null
                    && blockedWaitersByGlobalTx.TryGetValue(entry.GlobalTxId, out int count))
                {
                    waiters = Math.Max(0, count);
                }

                int lockCount = entry.LockResources.Count;
                double ageFactor = age.TotalSeconds / Math.Max(1.0, _config.HardTimeout.TotalSeconds);
                double urgency = (ageFactor * 50.0) + (waiters * 15.0) + (lockCount * 2.5);
                (HeuristicRecommendationAction action, string rationale) = DetermineAction(age, waiters, lockCount);

                assessments.Add(new InDoubtCandidateAssessment(
                    entry.GlobalTxId,
                    entry.CoordinatorId,
                    age,
                    lockCount,
                    waiters,
                    Math.Round(urgency, 2),
                    action,
                    rationale));
            }

            return assessments
                .OrderByDescending(static a => a.UrgencyScore)
                .ThenBy(static a => a.GlobalTxId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public IReadOnlyList<HeuristicResolutionAuditEntry> ApplyPolicyResolutions(
        PreparedTxParticipantLog participantLog,
        IReadOnlyDictionary<string, int>? blockedWaitersByGlobalTx = null)
    {
        ArgumentNullException.ThrowIfNull(participantLog);
        IReadOnlyList<InDoubtCandidateAssessment> assessments = AssessInDoubtTransactions(
            participantLog,
            blockedWaitersByGlobalTx);

        List<HeuristicResolutionAuditEntry> applied = new();
        foreach (InDoubtCandidateAssessment assessment in assessments)
        {
            bool? commitDecision = assessment.RecommendedAction switch
            {
                HeuristicRecommendationAction.RecommendCommit => true,
                HeuristicRecommendationAction.RecommendAbort => false,
                _ => null
            };
            if (!commitDecision.HasValue)
            {
                continue;
            }

            PreparedParticipantEntry updated = participantLog.LogHeuristicDecision(
                assessment.GlobalTxId,
                commitDecision.Value);
            HeuristicDecisionKind kind = commitDecision.Value
                ? HeuristicDecisionKind.Commit
                : HeuristicDecisionKind.Abort;

            lock (_sync)
            {
                HeuristicResolutionAuditEntry audit = new(
                    assessment.GlobalTxId,
                    kind,
                    IsAutomatic: true,
                    assessment.Rationale,
                    _clock(),
                    updated.Phase);
                _auditTrail.Add(audit);
                _totalAutoResolutions += 1;
                applied.Add(audit);
            }
        }

        return applied;
    }

    public HeuristicResolutionAuditEntry ResolveManually(
        PreparedTxParticipantLog participantLog,
        string globalTxId,
        HeuristicDecisionKind decision,
        string operatorReason)
    {
        ArgumentNullException.ThrowIfNull(participantLog);
        if (string.IsNullOrWhiteSpace(globalTxId))
        {
            throw new StrataStorageException("ST8241", "Global transaction id cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(operatorReason))
        {
            throw new StrataStorageException("ST8241", "Operator reason is required for manual heuristic resolution.");
        }
        if (!Enum.IsDefined(decision))
        {
            throw new ArgumentOutOfRangeException(nameof(decision), $"Invalid heuristic decision: {decision}.");
        }

        PreparedParticipantEntry existing = participantLog.GetEntryOrThrow(globalTxId);
        if (existing.Phase != ParticipantTxPhase.Prepared)
        {
            throw new StrataStorageException(
                "ST8243",
                $"Transaction '{existing.GlobalTxId}' is in phase {existing.Phase} and cannot be manually resolved.");
        }

        PreparedParticipantEntry updated = participantLog.LogHeuristicDecision(
            existing.GlobalTxId,
            commitDecision: decision == HeuristicDecisionKind.Commit);

        lock (_sync)
        {
            HeuristicResolutionAuditEntry audit = new(
                existing.GlobalTxId,
                decision,
                IsAutomatic: false,
                operatorReason.Trim(),
                _clock(),
                updated.Phase);
            _auditTrail.Add(audit);
            _totalManualResolutions += 1;
            return audit;
        }
    }

    public HeuristicReconciliationResult ReconcileWithCoordinator(
        string globalTxId,
        TwoPhaseCommitDecision coordinatorDecision,
        PreparedTxParticipantLog participantLog)
    {
        ArgumentNullException.ThrowIfNull(participantLog);
        if (string.IsNullOrWhiteSpace(globalTxId))
        {
            throw new StrataStorageException("ST8241", "Global transaction id cannot be empty.");
        }
        if (coordinatorDecision != TwoPhaseCommitDecision.Commit && coordinatorDecision != TwoPhaseCommitDecision.Abort)
        {
            throw new StrataStorageException(
                "ST8245",
                $"Coordinator decision must be Commit or Abort for reconciliation (received {coordinatorDecision}).");
        }

        string normalizedTxId = globalTxId.Trim();
        PreparedParticipantEntry entry = participantLog.GetEntryOrThrow(normalizedTxId);

        if (entry.Phase == ParticipantTxPhase.Prepared)
        {
            if (coordinatorDecision == TwoPhaseCommitDecision.Commit)
            {
                _ = participantLog.LogCommit(normalizedTxId);
            }
            else
            {
                _ = participantLog.LogAbort(normalizedTxId);
            }
            return new HeuristicReconciliationResult(
                normalizedTxId,
                HeuristicReconciliationOutcome.CleanCoordinatorResolution,
                Conflict: null);
        }

        HeuristicDecisionKind localOutcome = entry.Phase switch
        {
            ParticipantTxPhase.Committed or ParticipantTxPhase.HeuristicCommitted => HeuristicDecisionKind.Commit,
            ParticipantTxPhase.Aborted or ParticipantTxPhase.HeuristicAborted => HeuristicDecisionKind.Abort,
            _ => throw new StrataStorageException("ST8243", $"Unexpected participant phase {entry.Phase}.")
        };

        bool matches = (localOutcome == HeuristicDecisionKind.Commit && coordinatorDecision == TwoPhaseCommitDecision.Commit)
            || (localOutcome == HeuristicDecisionKind.Abort && coordinatorDecision == TwoPhaseCommitDecision.Abort);

        bool wasHeuristic = entry.Phase == ParticipantTxPhase.HeuristicCommitted
            || entry.Phase == ParticipantTxPhase.HeuristicAborted;

        lock (_sync)
        {
            if (matches)
            {
                if (wasHeuristic)
                {
                    _totalMatchedReconciliations += 1;
                    return new HeuristicReconciliationResult(
                        normalizedTxId,
                        HeuristicReconciliationOutcome.MatchedHeuristic,
                        Conflict: null);
                }
                return new HeuristicReconciliationResult(
                    normalizedTxId,
                    HeuristicReconciliationOutcome.CleanCoordinatorResolution,
                    Conflict: null);
            }

            if (!_conflicts.TryGetValue(normalizedTxId, out HeuristicConflictRecord? conflict))
            {
                conflict = new HeuristicConflictRecord(
                    normalizedTxId,
                    localOutcome,
                    coordinatorDecision,
                    _clock(),
                    IsAcknowledged: false,
                    RemediationNotes: null,
                    AcknowledgedAtUtc: null);
                _conflicts[normalizedTxId] = conflict;
                _totalMismatchConflicts += 1;
            }

            return new HeuristicReconciliationResult(
                normalizedTxId,
                HeuristicReconciliationOutcome.HeuristicMismatchConflict,
                conflict);
        }
    }

    public HeuristicReconciliationResult ReconcileWithCoordinatorOrThrow(
        string globalTxId,
        TwoPhaseCommitDecision coordinatorDecision,
        PreparedTxParticipantLog participantLog)
    {
        HeuristicReconciliationResult result = ReconcileWithCoordinator(
            globalTxId,
            coordinatorDecision,
            participantLog);
        if (result.Outcome == HeuristicReconciliationOutcome.HeuristicMismatchConflict && result.Conflict is not null)
        {
            throw new StrataStorageException(
                "ST8244",
                $"Heuristic mismatch for '{result.GlobalTxId}': local heuristic={result.Conflict.HeuristicDecision}, coordinator={result.Conflict.CoordinatorDecision}.");
        }
        return result;
    }

    public HeuristicConflictRecord AcknowledgeConflict(string globalTxId, string remediationNotes)
    {
        if (string.IsNullOrWhiteSpace(globalTxId))
        {
            throw new StrataStorageException("ST8241", "Global transaction id cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(remediationNotes))
        {
            throw new StrataStorageException("ST8246", "Remediation notes are required to acknowledge a heuristic conflict.");
        }

        string key = globalTxId.Trim();
        lock (_sync)
        {
            if (!_conflicts.TryGetValue(key, out HeuristicConflictRecord? existing))
            {
                throw new StrataStorageException("ST8242", $"No heuristic conflict recorded for transaction '{key}'.");
            }
            if (existing.IsAcknowledged)
            {
                throw new StrataStorageException("ST8246", $"Heuristic conflict for '{key}' is already acknowledged.");
            }

            HeuristicConflictRecord updated = existing with
            {
                IsAcknowledged = true,
                RemediationNotes = remediationNotes.Trim(),
                AcknowledgedAtUtc = _clock()
            };
            _conflicts[key] = updated;
            return updated;
        }
    }

    public IReadOnlyList<HeuristicConflictRecord> GetPendingConflicts()
    {
        lock (_sync)
        {
            return _conflicts.Values.Where(static c => !c.IsAcknowledged).ToArray();
        }
    }

    public IReadOnlyList<HeuristicConflictRecord> GetAllConflicts()
    {
        lock (_sync)
        {
            return _conflicts.Values.ToArray();
        }
    }

    public IReadOnlyList<HeuristicResolutionAuditEntry> GetAuditTrail()
    {
        lock (_sync)
        {
            return _auditTrail.ToArray();
        }
    }

    public HeuristicResolverMetrics GetMetrics()
    {
        lock (_sync)
        {
            int pending = _conflicts.Values.Count(static c => !c.IsAcknowledged);
            return new HeuristicResolverMetrics(
                _totalEvaluations,
                _totalAutoResolutions,
                _totalManualResolutions,
                _totalMatchedReconciliations,
                _totalMismatchConflicts,
                pending);
        }
    }

    private (HeuristicRecommendationAction Action, string Rationale) DetermineAction(
        TimeSpan age,
        int blockedWaiters,
        int heldLocks)
    {
        switch (_config.Policy)
        {
            case HeuristicResolutionPolicy.ManualOnly:
                if (age >= _config.HardTimeout)
                {
                    return (
                        HeuristicRecommendationAction.EscalateManual,
                        $"In-doubt age {age.TotalSeconds:F1}s exceeded hard timeout under ManualOnly policy.");
                }
                return (HeuristicRecommendationAction.Wait, "Awaiting coordinator under ManualOnly policy.");

            case HeuristicResolutionPolicy.AutoAbortAfterTimeout:
                if (age >= _config.HardTimeout)
                {
                    return (
                        HeuristicRecommendationAction.RecommendAbort,
                        $"In-doubt age {age.TotalSeconds:F1}s exceeded hard timeout; presumed heuristic abort.");
                }
                return (HeuristicRecommendationAction.Wait, "Within hard timeout grace window.");

            case HeuristicResolutionPolicy.AutoCommitAfterTimeout:
                if (age >= _config.HardTimeout)
                {
                    return (
                        HeuristicRecommendationAction.RecommendCommit,
                        $"In-doubt age {age.TotalSeconds:F1}s exceeded hard timeout; heuristic commit policy triggered.");
                }
                return (HeuristicRecommendationAction.Wait, "Within hard timeout grace window.");

            case HeuristicResolutionPolicy.ImpactAwareAbort:
                if (age >= _config.HardTimeout)
                {
                    return (
                        HeuristicRecommendationAction.RecommendAbort,
                        $"In-doubt age {age.TotalSeconds:F1}s exceeded hard timeout under ImpactAwareAbort.");
                }
                if (age >= _config.GracePeriod
                    && (blockedWaiters >= _config.BlockedWaitersThreshold || heldLocks >= _config.HeldLocksThreshold))
                {
                    return (
                        HeuristicRecommendationAction.RecommendAbort,
                        $"Grace period elapsed with high contention (waiters={blockedWaiters}, locks={heldLocks}).");
                }
                return (HeuristicRecommendationAction.Wait, "Low contention within hard timeout window.");

            default:
                throw new ArgumentOutOfRangeException(nameof(_config.Policy), $"Unknown heuristic policy: {_config.Policy}.");
        }
    }

    private static void ValidateConfig(HeuristicPolicyConfig config)
    {
        if (!Enum.IsDefined(config.Policy))
        {
            throw new ArgumentOutOfRangeException(nameof(config), $"Invalid heuristic policy: {config.Policy}.");
        }
        if (config.GracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "GracePeriod cannot be negative.");
        }
        if (config.HardTimeout <= TimeSpan.Zero || config.HardTimeout < config.GracePeriod)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "HardTimeout must be positive and >= GracePeriod.");
        }
        if (config.BlockedWaitersThreshold < 1 || config.HeldLocksThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Contention thresholds must be >= 1.");
        }
    }
}
