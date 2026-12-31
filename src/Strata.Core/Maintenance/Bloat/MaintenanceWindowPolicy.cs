using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Bloat
{
    public enum MaintenanceTaskKind
    {
        VacuumAnalyze = 0,
        IndexAudit = 1,
        IndexRebuildOnline = 2,
        TableRepack = 3,
        DropUnusedIndex = 4
    }

    public sealed record MaintenanceWindowSlot(
        string Name,
        IReadOnlySet<DayOfWeek> AllowedDays,
        TimeOnly StartTimeUtc,
        TimeOnly EndTimeUtc,
        int MaxConcurrentJobs,
        double MaxIoBudgetMbPerSec,
        bool AllowsLockingOperations);

    public sealed record MaintenanceJobRequest(
        string JobId,
        string ObjectName,
        MaintenanceTaskKind TaskKind,
        DateTimeOffset RequestedUtc,
        TimeSpan EstimatedDuration,
        double EstimatedIoMbPerSec,
        bool RequiresExclusiveLock,
        int Priority = 1,
        bool IsEmergency = false);

    public sealed record MaintenanceDecision(
        string JobId,
        bool Approved,
        string Reason,
        string? MatchedWindowName,
        DateTimeOffset? NextEligibleUtc,
        double EffectiveIoAllocationMbPerSec);

    public sealed class MaintenanceWindowPolicy
    {
        private readonly List<MaintenanceWindowSlot> _windows;
        private readonly double _emergencyIoCapMbPerSec;

        public MaintenanceWindowPolicy(
            IEnumerable<MaintenanceWindowSlot> windows,
            double emergencyIoCapMbPerSec = 250.0)
        {
            ArgumentNullException.ThrowIfNull(windows);

            if (emergencyIoCapMbPerSec <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(emergencyIoCapMbPerSec), "Emergency IO cap must be positive.");
            }

            List<MaintenanceWindowSlot> list = windows.ToList();
            if (list.Count == 0)
            {
                throw new ArgumentException("At least one maintenance window slot is required.", nameof(windows));
            }

            foreach (MaintenanceWindowSlot slot in list)
            {
                ValidateSlot(slot);
            }

            _windows = list;
            _emergencyIoCapMbPerSec = emergencyIoCapMbPerSec;
        }

        public MaintenanceDecision Evaluate(
            MaintenanceJobRequest request,
            int currentActiveJobs = 0,
            double currentIoUsageMbPerSec = 0.0)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateRequest(request, currentActiveJobs, currentIoUsageMbPerSec);

            DateTimeOffset utc = request.RequestedUtc.ToUniversalTime();
            List<MaintenanceWindowSlot> matching = FindActiveWindows(utc);

            if (request.IsEmergency)
            {
                double allowedIo = Math.Min(request.EstimatedIoMbPerSec, _emergencyIoCapMbPerSec);
                string windowName = matching.Count > 0 ? matching[0].Name : "EMERGENCY_OVERRIDE";
                return new MaintenanceDecision(
                    request.JobId,
                    true,
                    "Approved under emergency maintenance override.",
                    windowName,
                    null,
                    allowedIo);
            }

            if (matching.Count == 0)
            {
                DateTimeOffset? next = FindNextEligibleUtc(utc, request.RequiresExclusiveLock, request.EstimatedDuration);
                return new MaintenanceDecision(
                    request.JobId,
                    false,
                    "Outside all configured maintenance windows.",
                    null,
                    next,
                    0.0);
            }

            string rejectionReason = "No matching window satisfied policy constraints.";
            foreach (MaintenanceWindowSlot slot in matching)
            {
                if (request.RequiresExclusiveLock && !slot.AllowsLockingOperations)
                {
                    rejectionReason = $"Window '{slot.Name}' does not allow exclusive-lock operations.";
                    continue;
                }

                if (currentActiveJobs >= slot.MaxConcurrentJobs)
                {
                    rejectionReason = $"Window '{slot.Name}' concurrency limit ({slot.MaxConcurrentJobs}) reached.";
                    continue;
                }

                double remainingIo = slot.MaxIoBudgetMbPerSec - currentIoUsageMbPerSec;
                if (request.EstimatedIoMbPerSec > remainingIo)
                {
                    rejectionReason = $"Window '{slot.Name}' lacks IO budget ({remainingIo:F1} MB/s available, {request.EstimatedIoMbPerSec:F1} MB/s requested).";
                    continue;
                }

                TimeSpan remainingWindowTime = GetRemainingDuration(slot, utc);
                if (request.EstimatedDuration > remainingWindowTime)
                {
                    rejectionReason = $"Job duration ({request.EstimatedDuration}) exceeds remaining window time ({remainingWindowTime}) in '{slot.Name}'.";
                    continue;
                }

                return new MaintenanceDecision(
                    request.JobId,
                    true,
                    $"Approved within window '{slot.Name}'.",
                    slot.Name,
                    null,
                    request.EstimatedIoMbPerSec);
            }

            DateTimeOffset? nextEligible = FindNextEligibleUtc(utc.AddMinutes(1), request.RequiresExclusiveLock, request.EstimatedDuration);
            return new MaintenanceDecision(request.JobId, false, rejectionReason, null, nextEligible, 0.0);
        }

        public IReadOnlyList<MaintenanceDecision> PlanSchedule(
            IEnumerable<MaintenanceJobRequest> requests,
            int initialActiveJobs = 0,
            double initialIoUsageMbPerSec = 0.0)
        {
            ArgumentNullException.ThrowIfNull(requests);

            List<MaintenanceJobRequest> ordered = requests
                .OrderByDescending(static r => r.IsEmergency)
                .ThenByDescending(static r => r.Priority)
                .ThenBy(static r => r.RequestedUtc)
                .ThenBy(static r => r.JobId, StringComparer.Ordinal)
                .ToList();

            int activeJobs = initialActiveJobs;
            double ioUsage = initialIoUsageMbPerSec;
            List<MaintenanceDecision> decisions = new List<MaintenanceDecision>(ordered.Count);

            foreach (MaintenanceJobRequest request in ordered)
            {
                MaintenanceDecision decision = Evaluate(request, activeJobs, ioUsage);
                decisions.Add(decision);
                if (decision.Approved)
                {
                    activeJobs++;
                    ioUsage += decision.EffectiveIoAllocationMbPerSec;
                }
            }

            return decisions;
        }

        private List<MaintenanceWindowSlot> FindActiveWindows(DateTimeOffset utc)
        {
            List<MaintenanceWindowSlot> active = new List<MaintenanceWindowSlot>();
            foreach (MaintenanceWindowSlot slot in _windows)
            {
                if (IsInsideWindow(slot, utc))
                {
                    active.Add(slot);
                }
            }

            return active;
        }

        private static bool IsInsideWindow(MaintenanceWindowSlot slot, DateTimeOffset utc)
        {
            TimeOnly time = TimeOnly.FromDateTime(utc.UtcDateTime);
            DayOfWeek day = utc.DayOfWeek;

            if (slot.StartTimeUtc < slot.EndTimeUtc)
            {
                return slot.AllowedDays.Contains(day) && time >= slot.StartTimeUtc && time < slot.EndTimeUtc;
            }

            if (time >= slot.StartTimeUtc)
            {
                return slot.AllowedDays.Contains(day);
            }

            if (time < slot.EndTimeUtc)
            {
                DayOfWeek previousDay = (DayOfWeek)(((int)day + 6) % 7);
                return slot.AllowedDays.Contains(previousDay);
            }

            return false;
        }

        private static TimeSpan GetRemainingDuration(MaintenanceWindowSlot slot, DateTimeOffset utc)
        {
            DateTime endDate = utc.UtcDateTime.Date.Add(slot.EndTimeUtc.ToTimeSpan());
            if (slot.StartTimeUtc > slot.EndTimeUtc && TimeOnly.FromDateTime(utc.UtcDateTime) >= slot.StartTimeUtc)
            {
                endDate = endDate.AddDays(1);
            }

            return endDate - utc.UtcDateTime;
        }

        private DateTimeOffset? FindNextEligibleUtc(
            DateTimeOffset fromUtc,
            bool requiresLock,
            TimeSpan estimatedDuration)
        {
            DateTime startDate = fromUtc.UtcDateTime.Date;
            DateTimeOffset? earliest = null;

            for (int dayOffset = 0; dayOffset <= 14; dayOffset++)
            {
                DateTime date = startDate.AddDays(dayOffset);
                foreach (MaintenanceWindowSlot slot in _windows)
                {
                    if (requiresLock && !slot.AllowsLockingOperations)
                    {
                        continue;
                    }

                    if (!slot.AllowedDays.Contains(date.DayOfWeek))
                    {
                        continue;
                    }

                    DateTimeOffset windowStart = new DateTimeOffset(date.Add(slot.StartTimeUtc.ToTimeSpan()), TimeSpan.Zero);
                    TimeSpan windowLength = slot.StartTimeUtc < slot.EndTimeUtc
                        ? slot.EndTimeUtc.ToTimeSpan() - slot.StartTimeUtc.ToTimeSpan()
                        : TimeSpan.FromDays(1) - slot.StartTimeUtc.ToTimeSpan() + slot.EndTimeUtc.ToTimeSpan();

                    if (estimatedDuration > windowLength || windowStart < fromUtc)
                    {
                        continue;
                    }

                    if (earliest is null || windowStart < earliest.Value)
                    {
                        earliest = windowStart;
                    }
                }

                if (earliest.HasValue)
                {
                    return earliest;
                }
            }

            return null;
        }

        private static void ValidateSlot(MaintenanceWindowSlot slot)
        {
            ArgumentNullException.ThrowIfNull(slot);
            if (string.IsNullOrWhiteSpace(slot.Name))
            {
                throw new ArgumentException("Window slot name must not be empty.", nameof(slot));
            }

            if (slot.AllowedDays is null || slot.AllowedDays.Count == 0)
            {
                throw new ArgumentException("Window slot must allow at least one day of the week.", nameof(slot));
            }

            if (slot.StartTimeUtc == slot.EndTimeUtc)
            {
                throw new ArgumentException("Window slot start and end time must differ.", nameof(slot));
            }

            if (slot.MaxConcurrentJobs < 1 || slot.MaxIoBudgetMbPerSec <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(slot), "Concurrency and IO budget must be positive.");
            }
        }

        private static void ValidateRequest(
            MaintenanceJobRequest request,
            int currentActiveJobs,
            double currentIoUsageMbPerSec)
        {
            if (string.IsNullOrWhiteSpace(request.JobId) || string.IsNullOrWhiteSpace(request.ObjectName))
            {
                throw new ArgumentException("JobId and ObjectName must not be empty.", nameof(request));
            }

            if (request.EstimatedDuration <= TimeSpan.Zero || request.EstimatedIoMbPerSec <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Estimated duration and IO must be positive.");
            }

            if (currentActiveJobs < 0 || currentIoUsageMbPerSec < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(currentActiveJobs), "Current active jobs and IO usage must be non-negative.");
            }
        }
    }
}
