using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Bloat
{
    public enum TableBloatSeverity
    {
        Healthy = 0,
        Notice = 1,
        Warning = 2,
        Critical = 3
    }

    public sealed record TableStorageSample(
        string TableName,
        long LiveTuples,
        long DeadTuples,
        int AverageTupleBytes,
        int TupleHeaderBytes,
        int PageSizeBytes,
        int PageHeaderBytes,
        long PhysicalPages,
        int FillFactorPercent = 100,
        int AlignmentBytes = 8,
        bool HasNullBitmap = true);

    public sealed record TableBloatEstimate(
        string TableName,
        long PhysicalBytes,
        long IdealBytes,
        long WastedBytes,
        double BloatRatio,
        double DeadTupleRatio,
        long IdealPages,
        long WastedPages,
        TableBloatSeverity Severity,
        string RecommendedAction);

    public sealed class TableBloatEstimator
    {
        private const int ItemPointerBytes = 4;

        private readonly double _noticeThreshold;
        private readonly double _warningThreshold;
        private readonly double _criticalThreshold;
        private readonly double _deadTupleVacuumThreshold;

        public TableBloatEstimator(
            double noticeThreshold = 0.15,
            double warningThreshold = 0.30,
            double criticalThreshold = 0.50,
            double deadTupleVacuumThreshold = 0.20)
        {
            if (noticeThreshold <= 0.0 || noticeThreshold >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(noticeThreshold), "Notice threshold must be between 0 and 1.");
            }

            if (warningThreshold <= noticeThreshold || warningThreshold >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warningThreshold), "Warning threshold must be greater than notice and less than 1.");
            }

            if (criticalThreshold <= warningThreshold || criticalThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(criticalThreshold), "Critical threshold must be greater than warning and at most 1.");
            }

            if (deadTupleVacuumThreshold <= 0.0 || deadTupleVacuumThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(deadTupleVacuumThreshold), "Dead tuple threshold must be in (0, 1].");
            }

            _noticeThreshold = noticeThreshold;
            _warningThreshold = warningThreshold;
            _criticalThreshold = criticalThreshold;
            _deadTupleVacuumThreshold = deadTupleVacuumThreshold;
        }

        public TableBloatEstimate Estimate(TableStorageSample sample)
        {
            ArgumentNullException.ThrowIfNull(sample);
            ValidateSample(sample);

            int alignedHeader = AlignUp(sample.TupleHeaderBytes + (sample.HasNullBitmap ? 4 : 0), sample.AlignmentBytes);
            int alignedTupleBody = AlignUp(sample.AverageTupleBytes, sample.AlignmentBytes);
            int bytesPerTuple = alignedHeader + alignedTupleBody + ItemPointerBytes;

            int rawUsableBytes = sample.PageSizeBytes - sample.PageHeaderBytes;
            int fillFactorUsable = (int)Math.Floor(rawUsableBytes * (sample.FillFactorPercent / 100.0));
            int usablePageBytes = Math.Max(fillFactorUsable, 0);

            if (bytesPerTuple > usablePageBytes)
            {
                throw new InvalidOperationException(
                    $"Tuple size ({bytesPerTuple} bytes) exceeds usable page space ({usablePageBytes} bytes) for table '{sample.TableName}'.");
            }

            int tuplesPerPage = Math.Max(1, usablePageBytes / bytesPerTuple);
            long idealPages = sample.LiveTuples == 0
                ? 0
                : (sample.LiveTuples + tuplesPerPage - 1) / tuplesPerPage;

            long physicalBytes = checked(sample.PhysicalPages * sample.PageSizeBytes);
            long idealBytes = checked(idealPages * sample.PageSizeBytes);
            long wastedBytes = Math.Max(0L, physicalBytes - idealBytes);
            long wastedPages = Math.Max(0L, sample.PhysicalPages - idealPages);

            double bloatRatio = physicalBytes == 0
                ? 0.0
                : Math.Clamp((double)wastedBytes / physicalBytes, 0.0, 1.0);

            long totalTuples = checked(sample.LiveTuples + sample.DeadTuples);
            double deadTupleRatio = totalTuples == 0
                ? 0.0
                : Math.Clamp((double)sample.DeadTuples / totalTuples, 0.0, 1.0);

            TableBloatSeverity severity = ClassifySeverity(bloatRatio, deadTupleRatio, sample.PhysicalPages);
            string action = RecommendAction(severity, deadTupleRatio, wastedPages);

            return new TableBloatEstimate(
                sample.TableName,
                physicalBytes,
                idealBytes,
                wastedBytes,
                Math.Round(bloatRatio, 4),
                Math.Round(deadTupleRatio, 4),
                idealPages,
                wastedPages,
                severity,
                action);
        }

        public IReadOnlyList<TableBloatEstimate> EstimateBatch(IEnumerable<TableStorageSample> samples)
        {
            ArgumentNullException.ThrowIfNull(samples);

            List<TableBloatEstimate> results = new List<TableBloatEstimate>();
            foreach (TableStorageSample sample in samples)
            {
                results.Add(Estimate(sample));
            }

            return results
                .OrderByDescending(static e => e.WastedBytes)
                .ThenByDescending(static e => e.BloatRatio)
                .ThenBy(static e => e.TableName, StringComparer.Ordinal)
                .ToList();
        }

        public long SummarizeWastedBytes(
            IEnumerable<TableBloatEstimate> estimates,
            TableBloatSeverity minimumSeverity = TableBloatSeverity.Notice)
        {
            ArgumentNullException.ThrowIfNull(estimates);

            long total = 0;
            foreach (TableBloatEstimate estimate in estimates)
            {
                ArgumentNullException.ThrowIfNull(estimate);
                if (estimate.Severity >= minimumSeverity)
                {
                    total = checked(total + estimate.WastedBytes);
                }
            }

            return total;
        }

        private TableBloatSeverity ClassifySeverity(double bloatRatio, double deadTupleRatio, long physicalPages)
        {
            if (physicalPages == 0)
            {
                return TableBloatSeverity.Healthy;
            }

            if (bloatRatio >= _criticalThreshold)
            {
                return TableBloatSeverity.Critical;
            }

            if (bloatRatio >= _warningThreshold || deadTupleRatio >= _deadTupleVacuumThreshold * 2.0)
            {
                return TableBloatSeverity.Warning;
            }

            if (bloatRatio >= _noticeThreshold || deadTupleRatio >= _deadTupleVacuumThreshold)
            {
                return TableBloatSeverity.Notice;
            }

            return TableBloatSeverity.Healthy;
        }

        private string RecommendAction(TableBloatSeverity severity, double deadTupleRatio, long wastedPages)
        {
            if (severity == TableBloatSeverity.Healthy || wastedPages == 0)
            {
                return "None";
            }

            if (severity == TableBloatSeverity.Critical)
            {
                return deadTupleRatio >= _deadTupleVacuumThreshold ? "VacuumAndOnlineRepack" : "RewriteOnline";
            }

            if (severity == TableBloatSeverity.Warning)
            {
                return deadTupleRatio >= _deadTupleVacuumThreshold ? "VacuumAnalyze" : "VacuumFullOrRepack";
            }

            return "Vacuum";
        }

        private static void ValidateSample(TableStorageSample sample)
        {
            if (string.IsNullOrWhiteSpace(sample.TableName))
            {
                throw new ArgumentException("Table name must not be empty.", nameof(sample));
            }

            if (sample.LiveTuples < 0 || sample.DeadTuples < 0 || sample.PhysicalPages < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sample), "Tuple counts and physical pages must be non-negative.");
            }

            if (sample.AverageTupleBytes <= 0 || sample.TupleHeaderBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sample), "Tuple bytes must be positive and header bytes non-negative.");
            }

            if (sample.PageSizeBytes < 512 || sample.PageHeaderBytes < 0 || sample.PageHeaderBytes >= sample.PageSizeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(sample), "Invalid page size or page header bytes.");
            }

            if (sample.FillFactorPercent < 10 || sample.FillFactorPercent > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(sample), "Fill factor must be between 10 and 100.");
            }

            if (!IsPowerOfTwo(sample.AlignmentBytes))
            {
                throw new ArgumentOutOfRangeException(nameof(sample), "Alignment bytes must be a positive power of two.");
            }
        }

        private static bool IsPowerOfTwo(int value) => value > 0 && (value & (value - 1)) == 0;

        private static int AlignUp(int value, int alignment)
        {
            int mask = alignment - 1;
            return (value + mask) & ~mask;
        }
    }
}
