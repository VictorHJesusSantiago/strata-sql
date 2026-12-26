using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Wal.Pitr;

public enum PitrRecoveryTargetKind : byte
{
    LatestOnTimeline = 0,
    TargetLsn = 1,
    TargetTimestamp = 2,
    TargetTransactionId = 3,
    NamedRestorePoint = 4
}

public enum PitrPlanStepKind : byte
{
    RestoreBaseBackup = 0,
    ReplayWalSegment = 1,
    SwitchTimeline = 2,
    ApplyStopBoundary = 3,
    PromoteTimeline = 4
}

public sealed record PitrBaseBackup(
    string BackupId,
    int TimelineId,
    long StartLsn,
    long StopLsn,
    DateTimeOffset TakenAtUtc,
    long SizeBytes,
    bool IsVerified = true);

public sealed record PitrTimelineSwitch(
    int ParentTimelineId,
    int ChildTimelineId,
    long SwitchLsn,
    DateTimeOffset SwitchedAtUtc,
    string Reason = "");

public sealed record PitrRecoveryTarget
{
    private PitrRecoveryTarget(
        PitrRecoveryTargetKind kind,
        int? timelineId,
        long? targetLsn,
        DateTimeOffset? targetTimestampUtc,
        long? targetTransactionId,
        string? restorePointName,
        bool inclusive)
    {
        Kind = kind;
        TimelineId = timelineId;
        TargetLsn = targetLsn;
        TargetTimestampUtc = targetTimestampUtc;
        TargetTransactionId = targetTransactionId;
        RestorePointName = restorePointName;
        Inclusive = inclusive;
    }

    public PitrRecoveryTargetKind Kind { get; }
    public int? TimelineId { get; }
    public long? TargetLsn { get; }
    public DateTimeOffset? TargetTimestampUtc { get; }
    public long? TargetTransactionId { get; }
    public string? RestorePointName { get; }
    public bool Inclusive { get; }

    public static PitrRecoveryTarget ToLatest(int? timelineId = null)
    {
        ValidateOptionalTimeline(timelineId);
        return new PitrRecoveryTarget(
            PitrRecoveryTargetKind.LatestOnTimeline,
            timelineId,
            null,
            null,
            null,
            null,
            inclusive: true);
    }

    public static PitrRecoveryTarget ToLsn(long targetLsn, bool inclusive = true, int? timelineId = null)
    {
        if (targetLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetLsn), "Target LSN cannot be negative.");
        }
        ValidateOptionalTimeline(timelineId);

        return new PitrRecoveryTarget(
            PitrRecoveryTargetKind.TargetLsn,
            timelineId,
            targetLsn,
            null,
            null,
            null,
            inclusive);
    }

    public static PitrRecoveryTarget ToTimestamp(DateTimeOffset targetTimestampUtc, bool inclusive = true, int? timelineId = null)
    {
        ValidateOptionalTimeline(timelineId);
        return new PitrRecoveryTarget(
            PitrRecoveryTargetKind.TargetTimestamp,
            timelineId,
            null,
            targetTimestampUtc,
            null,
            null,
            inclusive);
    }

    public static PitrRecoveryTarget ToTransaction(long transactionId, bool inclusive = true, int? timelineId = null)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Target transaction ID must be positive.");
        }
        ValidateOptionalTimeline(timelineId);

        return new PitrRecoveryTarget(
            PitrRecoveryTargetKind.TargetTransactionId,
            timelineId,
            null,
            null,
            transactionId,
            null,
            inclusive);
    }

    public static PitrRecoveryTarget ToRestorePoint(string restorePointName, bool inclusive = true, int? timelineId = null)
    {
        if (string.IsNullOrWhiteSpace(restorePointName))
        {
            throw new ArgumentException("Restore point name cannot be empty.", nameof(restorePointName));
        }
        ValidateOptionalTimeline(timelineId);

        return new PitrRecoveryTarget(
            PitrRecoveryTargetKind.NamedRestorePoint,
            timelineId,
            null,
            null,
            null,
            restorePointName.Trim(),
            inclusive);
    }

    private static void ValidateOptionalTimeline(int? timelineId)
    {
        if (timelineId.HasValue && timelineId.Value < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1 when specified.");
        }
    }
}

public sealed record PitrPlanStep(
    int StepNumber,
    PitrPlanStepKind Kind,
    int TimelineId,
    long FromLsn,
    long ToLsn,
    string ResourceId,
    string Description);

public sealed record PitrRecoveryPlan(
    PitrBaseBackup SelectedBackup,
    PitrRecoveryTarget Target,
    int EffectiveTargetTimelineId,
    int PromotedTimelineId,
    IReadOnlyList<int> TimelinePath,
    IReadOnlyList<ArchivedWalSegment> ReplaySegments,
    IReadOnlyList<PitrPlanStep> Steps,
    long ConsistencyLsn,
    long? PlannedUpperLsn,
    long EstimatedReplayBytes);

/// <summary>
/// Builds verified Point-In-Time Recovery plans from base backups, timeline branch histories,
/// and archived WAL segments, resolving timeline ancestry and validating gap-free replay ranges.
/// </summary>
public sealed class PointInTimeRecoveryPlanner
{
    private readonly WalArchiveSegmentManager _archiveManager;
    private readonly Dictionary<string, PitrBaseBackup> _backups = new(StringComparer.Ordinal);
    private readonly Dictionary<int, PitrTimelineSwitch> _switchesByChild = new();

    public PointInTimeRecoveryPlanner(WalArchiveSegmentManager archiveManager)
    {
        _archiveManager = archiveManager ?? throw new ArgumentNullException(nameof(archiveManager));
    }

    public int BackupCount => _backups.Count;
    public int TimelineSwitchCount => _switchesByChild.Count;

    public void RegisterBaseBackup(PitrBaseBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (string.IsNullOrWhiteSpace(backup.BackupId))
        {
            throw new ArgumentException("Backup identifier cannot be empty.", nameof(backup));
        }
        if (backup.TimelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(backup), "Backup timeline ID must be at least 1.");
        }
        if (backup.StartLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(backup), "Backup start LSN cannot be negative.");
        }
        if (backup.StopLsn <= backup.StartLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(backup), "Backup stop LSN must exceed start LSN.");
        }
        if (backup.SizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(backup), "Backup size must be positive.");
        }
        if (_backups.ContainsKey(backup.BackupId))
        {
            throw new InvalidOperationException($"Base backup '{backup.BackupId}' is already registered.");
        }

        _backups.Add(backup.BackupId, backup);
    }

    public bool RemoveBaseBackup(string backupId)
    {
        if (string.IsNullOrWhiteSpace(backupId))
        {
            return false;
        }

        return _backups.Remove(backupId);
    }

    public IReadOnlyList<PitrBaseBackup> GetBaseBackups()
    {
        return _backups.Values.OrderBy(b => b.StopLsn).ThenBy(b => b.BackupId, StringComparer.Ordinal).ToArray();
    }

    public void RegisterTimelineSwitch(PitrTimelineSwitch timelineSwitch)
    {
        ArgumentNullException.ThrowIfNull(timelineSwitch);
        if (timelineSwitch.ParentTimelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineSwitch), "Parent timeline ID must be at least 1.");
        }
        if (timelineSwitch.ChildTimelineId <= timelineSwitch.ParentTimelineId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timelineSwitch),
                "Child timeline ID must be strictly greater than parent timeline ID.");
        }
        if (timelineSwitch.SwitchLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineSwitch), "Switch LSN must be positive.");
        }
        if (_switchesByChild.ContainsKey(timelineSwitch.ChildTimelineId))
        {
            throw new InvalidOperationException(
                $"Timeline {timelineSwitch.ChildTimelineId} already has a registered branch point.");
        }

        if (_switchesByChild.TryGetValue(timelineSwitch.ParentTimelineId, out PitrTimelineSwitch? parentBranch)
            && timelineSwitch.SwitchLsn < parentBranch.SwitchLsn)
        {
            throw new InvalidOperationException(
                $"Timeline {timelineSwitch.ChildTimelineId} cannot branch from timeline {timelineSwitch.ParentTimelineId} at LSN {timelineSwitch.SwitchLsn} before parent creation LSN {parentBranch.SwitchLsn}.");
        }

        _switchesByChild.Add(timelineSwitch.ChildTimelineId, timelineSwitch);
    }

    public bool TryResolveTimelinePath(int startTimelineId, int targetTimelineId, out IReadOnlyList<int> path)
    {
        if (startTimelineId < 1 || targetTimelineId < 1 || startTimelineId > targetTimelineId)
        {
            path = Array.Empty<int>();
            return false;
        }

        List<int> reversed = new() { targetTimelineId };
        int cursor = targetTimelineId;
        while (cursor != startTimelineId)
        {
            if (!_switchesByChild.TryGetValue(cursor, out PitrTimelineSwitch? branch))
            {
                path = Array.Empty<int>();
                return false;
            }

            cursor = branch.ParentTimelineId;
            reversed.Add(cursor);
            if (cursor < startTimelineId)
            {
                path = Array.Empty<int>();
                return false;
            }
        }

        reversed.Reverse();
        path = reversed.ToArray();
        return true;
    }

    public IReadOnlyList<int> ResolveTimelinePath(int startTimelineId, int targetTimelineId)
    {
        if (!TryResolveTimelinePath(startTimelineId, targetTimelineId, out IReadOnlyList<int> path))
        {
            throw new InvalidOperationException(
                $"No timeline ancestry path connects timeline {startTimelineId} to target timeline {targetTimelineId}.");
        }

        return path;
    }

    public int GetNextAvailableTimelineId()
    {
        int maxTimeline = 1;
        foreach (PitrBaseBackup backup in _backups.Values)
        {
            maxTimeline = Math.Max(maxTimeline, backup.TimelineId);
        }
        foreach (PitrTimelineSwitch branch in _switchesByChild.Values)
        {
            maxTimeline = Math.Max(maxTimeline, branch.ChildTimelineId);
        }

        return maxTimeline + 1;
    }

    public PitrRecoveryPlan BuildPlan(PitrRecoveryTarget target, string? preferredBackupId = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_backups.Count == 0)
        {
            throw new InvalidOperationException("Cannot plan PITR recovery without at least one registered base backup.");
        }

        int effectiveTargetTimeline = target.TimelineId ?? InferLatestTimelineId();
        PitrBaseBackup selectedBackup = SelectBaseBackup(target, effectiveTargetTimeline, preferredBackupId);
        IReadOnlyList<int> timelinePath = ResolveTimelinePath(selectedBackup.TimelineId, effectiveTargetTimeline);

        List<ArchivedWalSegment> replaySegments = new();
        List<PitrPlanStep> steps = new();
        int stepNo = 1;

        steps.Add(new PitrPlanStep(
            stepNo++,
            PitrPlanStepKind.RestoreBaseBackup,
            selectedBackup.TimelineId,
            selectedBackup.StartLsn,
            selectedBackup.StopLsn,
            selectedBackup.BackupId,
            $"Restore base backup '{selectedBackup.BackupId}' covering consistency range [{selectedBackup.StartLsn}, {selectedBackup.StopLsn})."));

        long? plannedUpperLsn = null;

        for (int i = 0; i < timelinePath.Count; i++)
        {
            int tl = timelinePath[i];
            long spanStart = i == 0
                ? selectedBackup.StartLsn
                : _switchesByChild[tl].SwitchLsn;

            if (i < timelinePath.Count - 1)
            {
                int nextTl = timelinePath[i + 1];
                PitrTimelineSwitch branch = _switchesByChild[nextTl];
                if (branch.SwitchLsn > spanStart)
                {
                    IReadOnlyList<ArchivedWalSegment> branchSegments = _archiveManager.GetContiguousRange(tl, spanStart, branch.SwitchLsn);
                    AppendReplaySteps(branchSegments, replaySegments, steps, ref stepNo);
                }

                steps.Add(new PitrPlanStep(
                    stepNo++,
                    PitrPlanStepKind.SwitchTimeline,
                    nextTl,
                    branch.SwitchLsn,
                    branch.SwitchLsn,
                    $"TLI-{nextTl}",
                    $"Switch replay from timeline {tl} to timeline {nextTl} at LSN {branch.SwitchLsn}."));
                continue;
            }

            IReadOnlyList<ArchivedWalSegment> targetSegments = ResolveTargetTimelineSegments(
                tl,
                spanStart,
                selectedBackup,
                target,
                out plannedUpperLsn);

            AppendReplaySteps(targetSegments, replaySegments, steps, ref stepNo);
        }

        long boundaryLsn = plannedUpperLsn ?? selectedBackup.StopLsn;
        steps.Add(new PitrPlanStep(
            stepNo++,
            PitrPlanStepKind.ApplyStopBoundary,
            effectiveTargetTimeline,
            selectedBackup.StopLsn,
            boundaryLsn,
            target.Kind.ToString(),
            DescribeTargetBoundary(target, boundaryLsn)));

        int promotedTimeline = GetNextAvailableTimelineId();
        steps.Add(new PitrPlanStep(
            stepNo,
            PitrPlanStepKind.PromoteTimeline,
            promotedTimeline,
            boundaryLsn,
            boundaryLsn,
            $"TLI-{promotedTimeline}",
            $"Promote recovered instance onto new timeline {promotedTimeline}."));

        long replayBytes = replaySegments.Sum(s => s.SizeBytes);
        return new PitrRecoveryPlan(
            selectedBackup,
            target,
            effectiveTargetTimeline,
            promotedTimeline,
            timelinePath,
            replaySegments,
            steps,
            selectedBackup.StopLsn,
            plannedUpperLsn,
            replayBytes);
    }

    private int InferLatestTimelineId()
    {
        return GetNextAvailableTimelineId() - 1;
    }

    private PitrBaseBackup SelectBaseBackup(
        PitrRecoveryTarget target,
        int effectiveTargetTimeline,
        string? preferredBackupId)
    {
        if (!string.IsNullOrWhiteSpace(preferredBackupId))
        {
            if (!_backups.TryGetValue(preferredBackupId, out PitrBaseBackup? preferred))
            {
                throw new KeyNotFoundException($"Base backup '{preferredBackupId}' was not found.");
            }
            if (!IsBackupEligible(preferred, target, effectiveTargetTimeline, out string rejectionReason))
            {
                throw new InvalidOperationException(rejectionReason);
            }

            return preferred;
        }

        List<PitrBaseBackup> eligible = new();
        foreach (PitrBaseBackup candidate in _backups.Values)
        {
            if (IsBackupEligible(candidate, target, effectiveTargetTimeline, out _))
            {
                eligible.Add(candidate);
            }
        }

        if (eligible.Count == 0)
        {
            throw new InvalidOperationException(
                $"No verified base backup can reach target {target.Kind} on timeline {effectiveTargetTimeline}.");
        }

        return eligible
            .OrderByDescending(b => b.StopLsn)
            .ThenByDescending(b => b.TakenAtUtc)
            .First();
    }

    private bool IsBackupEligible(
        PitrBaseBackup backup,
        PitrRecoveryTarget target,
        int effectiveTargetTimeline,
        out string reason)
    {
        if (!backup.IsVerified)
        {
            reason = $"Base backup '{backup.BackupId}' is not verified.";
            return false;
        }

        if (!TryResolveTimelinePath(backup.TimelineId, effectiveTargetTimeline, out IReadOnlyList<int> path))
        {
            reason = $"Base backup '{backup.BackupId}' on timeline {backup.TimelineId} cannot reach timeline {effectiveTargetTimeline}.";
            return false;
        }

        if (path.Count > 1)
        {
            PitrTimelineSwitch firstSwitch = _switchesByChild[path[1]];
            if (firstSwitch.SwitchLsn < backup.StopLsn)
            {
                reason = $"Base backup '{backup.BackupId}' ended at LSN {backup.StopLsn} after timeline {path[1]} branched at LSN {firstSwitch.SwitchLsn}.";
                return false;
            }
        }

        if (target.Kind == PitrRecoveryTargetKind.TargetLsn)
        {
            long targetLsn = target.TargetLsn!.Value;
            if (target.Inclusive && backup.StopLsn > targetLsn)
            {
                reason = $"Base backup '{backup.BackupId}' consistency LSN {backup.StopLsn} exceeds target LSN {targetLsn}.";
                return false;
            }
            if (!target.Inclusive && backup.StopLsn >= targetLsn)
            {
                reason = $"Base backup '{backup.BackupId}' consistency LSN {backup.StopLsn} is not strictly before exclusive target LSN {targetLsn}.";
                return false;
            }
        }

        if (target.Kind == PitrRecoveryTargetKind.TargetTimestamp
            && backup.TakenAtUtc > target.TargetTimestampUtc!.Value)
        {
            reason = $"Base backup '{backup.BackupId}' timestamp {backup.TakenAtUtc:O} is later than target {target.TargetTimestampUtc:O}.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private IReadOnlyList<ArchivedWalSegment> ResolveTargetTimelineSegments(
        int targetTimelineId,
        long spanStartLsn,
        PitrBaseBackup selectedBackup,
        PitrRecoveryTarget target,
        out long? plannedUpperLsn)
    {
        if (target.Kind == PitrRecoveryTargetKind.TargetLsn)
        {
            long requiredUpperExclusive = target.Inclusive
                ? target.TargetLsn!.Value + 1
                : target.TargetLsn!.Value;
            long minConsistencyUpper = selectedBackup.TimelineId == targetTimelineId
                ? Math.Max(requiredUpperExclusive, selectedBackup.StopLsn + 1)
                : requiredUpperExclusive;

            plannedUpperLsn = target.TargetLsn.Value;
            return _archiveManager.GetContiguousRange(targetTimelineId, spanStartLsn, minConsistencyUpper);
        }

        IReadOnlyList<ArchivedWalSegment> allOnTimeline = _archiveManager.GetTimelineSegments(targetTimelineId);
        List<ArchivedWalSegment> contiguousTail = new();
        long cursor = spanStartLsn;

        for (int i = 0; i < allOnTimeline.Count; i++)
        {
            ArchivedWalSegment seg = allOnTimeline[i];
            if (seg.EndLsn <= spanStartLsn)
            {
                continue;
            }
            if (seg.StartLsn > cursor)
            {
                throw new InvalidOperationException(
                    $"WAL archive gap detected on timeline {targetTimelineId} starting at LSN {cursor} before segment '{seg.SegmentName}'.");
            }
            if (seg.Status is ArchivedSegmentStatus.Corrupted or ArchivedSegmentStatus.Expired or ArchivedSegmentStatus.PendingArchive)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{seg.SegmentName}' on timeline {targetTimelineId} is unusable ({seg.Status}).");
            }

            contiguousTail.Add(seg);
            cursor = Math.Max(cursor, seg.EndLsn);

            bool pastConsistency = selectedBackup.TimelineId != targetTimelineId || cursor > selectedBackup.StopLsn;
            if (target.Kind == PitrRecoveryTargetKind.TargetTimestamp
                && pastConsistency
                && seg.CreatedAtUtc > target.TargetTimestampUtc!.Value)
            {
                break;
            }
        }

        long requiredConsistencyEnd = selectedBackup.TimelineId == targetTimelineId
            ? selectedBackup.StopLsn + 1
            : spanStartLsn;

        if (contiguousTail.Count == 0 || cursor < requiredConsistencyEnd)
        {
            throw new InvalidOperationException(
                $"Insufficient archived WAL on timeline {targetTimelineId} to reach consistency LSN {selectedBackup.StopLsn} from {spanStartLsn}.");
        }

        plannedUpperLsn = contiguousTail[contiguousTail.Count - 1].EndLsn;
        return contiguousTail;
    }

    private static void AppendReplaySteps(
        IReadOnlyList<ArchivedWalSegment> source,
        List<ArchivedWalSegment> replaySegments,
        List<PitrPlanStep> steps,
        ref int stepNo)
    {
        for (int i = 0; i < source.Count; i++)
        {
            ArchivedWalSegment seg = source[i];
            replaySegments.Add(seg);
            steps.Add(new PitrPlanStep(
                stepNo++,
                PitrPlanStepKind.ReplayWalSegment,
                seg.TimelineId,
                seg.StartLsn,
                seg.EndLsn,
                seg.SegmentName,
                $"Replay WAL segment '{seg.SegmentName}' over LSN [{seg.StartLsn}, {seg.EndLsn})."));
        }
    }

    private static string DescribeTargetBoundary(PitrRecoveryTarget target, long boundaryLsn)
    {
        string mode = target.Inclusive ? "inclusive" : "exclusive";
        return target.Kind switch
        {
            PitrRecoveryTargetKind.TargetLsn => $"Stop at LSN {target.TargetLsn} ({mode}).",
            PitrRecoveryTargetKind.TargetTimestamp => $"Stop at timestamp {target.TargetTimestampUtc:O} ({mode}).",
            PitrRecoveryTargetKind.TargetTransactionId => $"Stop at transaction {target.TargetTransactionId} ({mode}).",
            PitrRecoveryTargetKind.NamedRestorePoint => $"Stop at restore point '{target.RestorePointName}' ({mode}).",
            _ => $"Replay through latest contiguous LSN {boundaryLsn}."
        };
    }
}
