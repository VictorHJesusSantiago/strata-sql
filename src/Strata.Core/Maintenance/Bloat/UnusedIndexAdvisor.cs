using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Bloat
{
    public enum IndexDropAction
    {
        Keep = 0,
        Monitor = 1,
        ConsiderDrop = 2,
        SafeDropCandidate = 3
    }

    public sealed record IndexUsageProfile(
        string IndexName,
        string TableName,
        long SizeBytes,
        long IndexScans,
        long TuplesRead,
        long TuplesFetched,
        long InsertUpdatesOnTable,
        int ObservationDays,
        bool IsPrimaryKey = false,
        bool IsUniqueConstraint = false,
        bool IsPartial = false,
        bool IsExpression = false,
        bool SupportsForeignKey = false,
        DateTimeOffset? LastScanUtc = null,
        int? DaysSinceLastScan = null);

    public sealed record IndexDropRecommendation(
        string IndexName,
        string TableName,
        IndexDropAction Action,
        double ConfidenceScore,
        double EstimatedWriteAmplificationRatio,
        long ReclaimableBytes,
        string Rationale);

    public sealed class UnusedIndexAdvisor
    {
        private readonly int _minObservationDays;
        private readonly double _lowScanPerDayThreshold;
        private readonly double _highWriteAmplificationRatio;
        private readonly long _minReclaimableBytes;
        private readonly int _staleScanDaysThreshold;

        public UnusedIndexAdvisor(
            int minObservationDays = 30,
            double lowScanPerDayThreshold = 0.25,
            double highWriteAmplificationRatio = 100.0,
            long minReclaimableBytes = 1_048_576,
            int staleScanDaysThreshold = 30)
        {
            if (minObservationDays < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minObservationDays), "Minimum observation days must be at least 1.");
            }

            if (lowScanPerDayThreshold < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(lowScanPerDayThreshold), "Low scan threshold must be non-negative.");
            }

            if (highWriteAmplificationRatio <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(highWriteAmplificationRatio), "Write amplification threshold must be positive.");
            }

            if (minReclaimableBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(minReclaimableBytes), "Minimum reclaimable bytes must be non-negative.");
            }

            if (staleScanDaysThreshold < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(staleScanDaysThreshold), "Stale scan days threshold must be at least 1.");
            }

            _minObservationDays = minObservationDays;
            _lowScanPerDayThreshold = lowScanPerDayThreshold;
            _highWriteAmplificationRatio = highWriteAmplificationRatio;
            _minReclaimableBytes = minReclaimableBytes;
            _staleScanDaysThreshold = staleScanDaysThreshold;
        }

        public IndexDropRecommendation Evaluate(IndexUsageProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ValidateProfile(profile);

            double writeAmplification = profile.InsertUpdatesOnTable / (double)Math.Max(1L, profile.IndexScans);
            double roundedAmp = Math.Round(writeAmplification, 2);

            if (profile.IsPrimaryKey || profile.IsUniqueConstraint || profile.SupportsForeignKey)
            {
                string reason = BuildProtectedReason(profile);
                return new IndexDropRecommendation(
                    profile.IndexName,
                    profile.TableName,
                    IndexDropAction.Keep,
                    1.0,
                    roundedAmp,
                    0,
                    reason);
            }

            if (profile.ObservationDays < _minObservationDays)
            {
                return new IndexDropRecommendation(
                    profile.IndexName,
                    profile.TableName,
                    IndexDropAction.Monitor,
                    0.35,
                    roundedAmp,
                    0,
                    $"Observation window ({profile.ObservationDays}d) is below minimum ({_minObservationDays}d).");
            }

            double scansPerDay = profile.IndexScans / (double)profile.ObservationDays;
            bool isStale = profile.DaysSinceLastScan.HasValue && profile.DaysSinceLastScan.Value >= _staleScanDaysThreshold;

            if (profile.IndexScans == 0)
            {
                double confidence = ComputeZeroScanConfidence(profile, writeAmplification);
                bool hasMaterialImpact = profile.SizeBytes >= _minReclaimableBytes || profile.InsertUpdatesOnTable > 0;
                IndexDropAction action = hasMaterialImpact ? IndexDropAction.SafeDropCandidate : IndexDropAction.ConsiderDrop;
                long reclaimable = action == IndexDropAction.SafeDropCandidate ? profile.SizeBytes : profile.SizeBytes;
                string rationale = hasMaterialImpact
                    ? $"Zero scans recorded over {profile.ObservationDays}d with {profile.InsertUpdatesOnTable} table writes."
                    : $"Zero scans recorded over {profile.ObservationDays}d; small footprint limits urgency.";

                return new IndexDropRecommendation(
                    profile.IndexName,
                    profile.TableName,
                    action,
                    confidence,
                    roundedAmp,
                    reclaimable,
                    rationale);
            }

            if (scansPerDay <= _lowScanPerDayThreshold && (writeAmplification >= _highWriteAmplificationRatio || isStale))
            {
                double confidence = ComputeLowScanConfidence(profile, scansPerDay, writeAmplification, isStale);
                string rationale = isStale
                    ? $"Low usage ({scansPerDay:F2} scans/day) and stale for {profile.DaysSinceLastScan}d."
                    : $"Low usage ({scansPerDay:F2} scans/day) with high write amplification ({roundedAmp:F1}x).";

                return new IndexDropRecommendation(
                    profile.IndexName,
                    profile.TableName,
                    IndexDropAction.ConsiderDrop,
                    confidence,
                    roundedAmp,
                    profile.SizeBytes,
                    rationale);
            }

            if (scansPerDay <= _lowScanPerDayThreshold)
            {
                return new IndexDropRecommendation(
                    profile.IndexName,
                    profile.TableName,
                    IndexDropAction.Monitor,
                    0.50,
                    roundedAmp,
                    0,
                    $"Infrequent usage ({scansPerDay:F2} scans/day); continue observing before removal.");
            }

            return new IndexDropRecommendation(
                profile.IndexName,
                profile.TableName,
                IndexDropAction.Keep,
                0.90,
                roundedAmp,
                0,
                $"Active index serving {scansPerDay:F2} scans/day.");
        }

        public IReadOnlyList<IndexDropRecommendation> EvaluateBatch(IEnumerable<IndexUsageProfile> profiles)
        {
            ArgumentNullException.ThrowIfNull(profiles);

            return profiles
                .Select(Evaluate)
                .OrderByDescending(static r => r.Action)
                .ThenByDescending(static r => r.ReclaimableBytes)
                .ThenBy(static r => r.IndexName, StringComparer.Ordinal)
                .ToList();
        }

        public long EstimateTotalReclaimableBytes(
            IEnumerable<IndexDropRecommendation> recommendations,
            bool includeConsiderDrop = true)
        {
            ArgumentNullException.ThrowIfNull(recommendations);

            long total = 0;
            foreach (IndexDropRecommendation rec in recommendations)
            {
                ArgumentNullException.ThrowIfNull(rec);
                bool eligible = rec.Action == IndexDropAction.SafeDropCandidate
                    || (includeConsiderDrop && rec.Action == IndexDropAction.ConsiderDrop);

                if (eligible)
                {
                    total = checked(total + rec.ReclaimableBytes);
                }
            }

            return total;
        }

        private double ComputeZeroScanConfidence(IndexUsageProfile profile, double writeAmplification)
        {
            double baseScore = 0.80;
            if (profile.ObservationDays >= _minObservationDays * 2)
            {
                baseScore += 0.10;
            }

            if (writeAmplification >= _highWriteAmplificationRatio)
            {
                baseScore += 0.05;
            }

            if (profile.IsPartial || profile.IsExpression)
            {
                baseScore -= 0.10;
            }

            return Math.Round(Math.Clamp(baseScore, 0.30, 0.99), 2);
        }

        private double ComputeLowScanConfidence(
            IndexUsageProfile profile,
            double scansPerDay,
            double writeAmplification,
            bool isStale)
        {
            double score = 0.55;
            if (_lowScanPerDayThreshold > 0.0)
            {
                score += 0.10 * (1.0 - Math.Min(1.0, scansPerDay / _lowScanPerDayThreshold));
            }

            if (writeAmplification >= _highWriteAmplificationRatio)
            {
                score += 0.10;
            }

            if (isStale)
            {
                score += 0.10;
            }

            if (profile.IsPartial || profile.IsExpression)
            {
                score -= 0.10;
            }

            return Math.Round(Math.Clamp(score, 0.25, 0.90), 2);
        }

        private static string BuildProtectedReason(IndexUsageProfile profile)
        {
            if (profile.IsPrimaryKey)
            {
                return "Protected: backs primary key constraint.";
            }

            if (profile.IsUniqueConstraint)
            {
                return "Protected: enforces unique constraint.";
            }

            return "Protected: supports foreign key constraint checks.";
        }

        private static void ValidateProfile(IndexUsageProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.IndexName) || string.IsNullOrWhiteSpace(profile.TableName))
            {
                throw new ArgumentException("Index name and table name must not be empty.", nameof(profile));
            }

            if (profile.SizeBytes < 0 || profile.IndexScans < 0 || profile.TuplesRead < 0
                || profile.TuplesFetched < 0 || profile.InsertUpdatesOnTable < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(profile), "Usage counters and size must be non-negative.");
            }

            if (profile.ObservationDays < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(profile), "Observation days must be non-negative.");
            }

            if (profile.DaysSinceLastScan.HasValue && profile.DaysSinceLastScan.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(profile), "Days since last scan must be non-negative.");
            }
        }
    }
}
