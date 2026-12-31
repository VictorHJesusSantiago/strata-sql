using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Bloat
{
    public enum IndexHealthStatus
    {
        Balanced = 0,
        Deep = 1,
        Skewed = 2,
        Degraded = 3
    }

    public sealed record IndexTreeSnapshot(
        string IndexName,
        string TableName,
        int TreeDepth,
        long LeafPages,
        long InternalPages,
        long EmptyLeafPages,
        double AverageLeafDensityPercent,
        double MinLeafDensityPercent,
        double MaxLeafDensityPercent,
        long KeyCount,
        int AverageKeyBytes,
        int PageSizeBytes,
        bool IsUnique = false);

    public sealed record IndexAuditReport(
        string IndexName,
        string TableName,
        int TreeDepth,
        int ExpectedMaxDepth,
        int FanOutEstimate,
        double LeafToInternalRatio,
        double EmptyLeafRatio,
        double DensitySpreadPercent,
        double ImbalanceScore,
        IndexHealthStatus Status,
        IReadOnlyList<string> Findings);

    public sealed class IndexDepthBalanceAuditor
    {
        private const int ChildPointerBytes = 8;

        private readonly int _maxHealthyDepth;
        private readonly double _minHealthyLeafDensity;
        private readonly double _maxDensitySpread;
        private readonly double _maxEmptyLeafRatio;
        private readonly int _pageHeaderBytes;

        public IndexDepthBalanceAuditor(
            int maxHealthyDepth = 4,
            double minHealthyLeafDensity = 65.0,
            double maxDensitySpread = 35.0,
            double maxEmptyLeafRatio = 0.05,
            int pageHeaderBytes = 64)
        {
            if (maxHealthyDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxHealthyDepth), "Maximum healthy depth must be at least 1.");
            }

            if (minHealthyLeafDensity <= 0.0 || minHealthyLeafDensity > 100.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minHealthyLeafDensity), "Minimum healthy leaf density must be in (0, 100].");
            }

            if (maxDensitySpread < 0.0 || maxDensitySpread > 100.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDensitySpread), "Maximum density spread must be in [0, 100].");
            }

            if (maxEmptyLeafRatio < 0.0 || maxEmptyLeafRatio > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEmptyLeafRatio), "Maximum empty leaf ratio must be in [0, 1].");
            }

            if (pageHeaderBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(pageHeaderBytes), "Page header bytes must be non-negative.");
            }

            _maxHealthyDepth = maxHealthyDepth;
            _minHealthyLeafDensity = minHealthyLeafDensity;
            _maxDensitySpread = maxDensitySpread;
            _maxEmptyLeafRatio = maxEmptyLeafRatio;
            _pageHeaderBytes = pageHeaderBytes;
        }

        public IndexAuditReport Audit(IndexTreeSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ValidateSnapshot(snapshot);

            int usablePageBytes = snapshot.PageSizeBytes - _pageHeaderBytes;
            int entrySize = snapshot.AverageKeyBytes + ChildPointerBytes;
            int fanOut = Math.Max(2, usablePageBytes / entrySize);
            int expectedMaxDepth = ComputeExpectedMaxDepth(snapshot.KeyCount, fanOut);

            double leafToInternalRatio = snapshot.InternalPages == 0
                ? snapshot.LeafPages
                : (double)snapshot.LeafPages / snapshot.InternalPages;

            double emptyLeafRatio = snapshot.LeafPages == 0
                ? 0.0
                : (double)snapshot.EmptyLeafPages / snapshot.LeafPages;

            double densitySpread = snapshot.MaxLeafDensityPercent - snapshot.MinLeafDensityPercent;
            List<string> findings = new List<string>();

            double depthExcessScore = ComputeDepthPenalty(snapshot.TreeDepth, expectedMaxDepth, findings);
            double densityDeficitScore = ComputeDensityPenalty(snapshot.AverageLeafDensityPercent, findings);
            double spreadScore = ComputeSpreadPenalty(densitySpread, findings);
            double emptyLeafScore = ComputeEmptyLeafPenalty(emptyLeafRatio, findings);

            if (snapshot.IsUnique && snapshot.AverageLeafDensityPercent < _minHealthyLeafDensity * 0.8)
            {
                findings.Add("Unique index shows significant under-fill likely caused by delete churn.");
            }

            double imbalanceScore = Math.Clamp(
                Math.Round(depthExcessScore + densityDeficitScore + spreadScore + emptyLeafScore, 2),
                0.0,
                100.0);

            IndexHealthStatus status = ClassifyStatus(
                snapshot.TreeDepth,
                expectedMaxDepth,
                densitySpread,
                emptyLeafRatio,
                snapshot.AverageLeafDensityPercent,
                imbalanceScore);

            return new IndexAuditReport(
                snapshot.IndexName,
                snapshot.TableName,
                snapshot.TreeDepth,
                expectedMaxDepth,
                fanOut,
                Math.Round(leafToInternalRatio, 2),
                Math.Round(emptyLeafRatio, 4),
                Math.Round(densitySpread, 2),
                imbalanceScore,
                status,
                findings);
        }

        public IReadOnlyList<IndexAuditReport> AuditAll(IEnumerable<IndexTreeSnapshot> snapshots)
        {
            ArgumentNullException.ThrowIfNull(snapshots);

            return snapshots
                .Select(Audit)
                .OrderByDescending(static r => r.ImbalanceScore)
                .ThenBy(static r => r.IndexName, StringComparer.Ordinal)
                .ToList();
        }

        public IReadOnlyList<IndexAuditReport> FilterByStatus(
            IEnumerable<IndexAuditReport> reports,
            IndexHealthStatus minimumStatus)
        {
            ArgumentNullException.ThrowIfNull(reports);

            return reports
                .Where(r => r.Status >= minimumStatus)
                .OrderByDescending(static r => r.Status)
                .ThenByDescending(static r => r.ImbalanceScore)
                .ToList();
        }

        private int ComputeExpectedMaxDepth(long keyCount, int fanOut)
        {
            if (keyCount <= fanOut)
            {
                return 1;
            }

            double depth = Math.Ceiling(Math.Log(keyCount, fanOut));
            return Math.Max(1, (int)depth);
        }

        private double ComputeDepthPenalty(int actualDepth, int expectedMaxDepth, List<string> findings)
        {
            int excess = Math.Max(0, actualDepth - Math.Max(expectedMaxDepth, 1));
            if (actualDepth > _maxHealthyDepth)
            {
                findings.Add($"Tree depth {actualDepth} exceeds healthy ceiling {_maxHealthyDepth}.");
            }
            else if (excess > 0)
            {
                findings.Add($"Tree depth {actualDepth} exceeds expected maximum {expectedMaxDepth} by {excess} level(s).");
            }

            double overCeiling = Math.Max(0, actualDepth - _maxHealthyDepth) * 12.0;
            return Math.Min(35.0, (excess * 14.0) + overCeiling);
        }

        private double ComputeDensityPenalty(double avgDensity, List<string> findings)
        {
            if (avgDensity >= _minHealthyLeafDensity)
            {
                return 0.0;
            }

            double deficit = _minHealthyLeafDensity - avgDensity;
            findings.Add($"Average leaf density {avgDensity:F1}% is below target {_minHealthyLeafDensity:F1}%.");
            return Math.Min(35.0, (deficit / _minHealthyLeafDensity) * 35.0);
        }

        private double ComputeSpreadPenalty(double densitySpread, List<string> findings)
        {
            if (densitySpread <= _maxDensitySpread)
            {
                return 0.0;
            }

            findings.Add($"Leaf density spread {densitySpread:F1}% exceeds threshold {_maxDensitySpread:F1}%, indicating key skew.");
            return Math.Min(20.0, ((densitySpread - _maxDensitySpread) / (100.0 - _maxDensitySpread + 1e-6)) * 20.0);
        }

        private double ComputeEmptyLeafPenalty(double emptyLeafRatio, List<string> findings)
        {
            if (emptyLeafRatio <= _maxEmptyLeafRatio)
            {
                return 0.0;
            }

            findings.Add($"Empty leaf page ratio {emptyLeafRatio:P1} exceeds threshold {_maxEmptyLeafRatio:P1}.");
            return Math.Min(20.0, (emptyLeafRatio / Math.Max(_maxEmptyLeafRatio * 4.0, 0.2)) * 20.0);
        }

        private IndexHealthStatus ClassifyStatus(
            int treeDepth,
            int expectedMaxDepth,
            double densitySpread,
            double emptyLeafRatio,
            double avgDensity,
            double imbalanceScore)
        {
            if (imbalanceScore >= 55.0 || (avgDensity < _minHealthyLeafDensity * 0.6 && emptyLeafRatio > _maxEmptyLeafRatio * 2.0))
            {
                return IndexHealthStatus.Degraded;
            }

            if (densitySpread > _maxDensitySpread || emptyLeafRatio > _maxEmptyLeafRatio)
            {
                return IndexHealthStatus.Skewed;
            }

            if (treeDepth > _maxHealthyDepth || treeDepth > expectedMaxDepth)
            {
                return IndexHealthStatus.Deep;
            }

            return IndexHealthStatus.Balanced;
        }

        private void ValidateSnapshot(IndexTreeSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(snapshot.IndexName) || string.IsNullOrWhiteSpace(snapshot.TableName))
            {
                throw new ArgumentException("Index name and table name must not be empty.", nameof(snapshot));
            }

            if (snapshot.TreeDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Tree depth must be at least 1.");
            }

            if (snapshot.LeafPages < 0 || snapshot.InternalPages < 0 || snapshot.EmptyLeafPages < 0 || snapshot.KeyCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Page and key counts must be non-negative.");
            }

            if (snapshot.EmptyLeafPages > snapshot.LeafPages)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Empty leaf pages cannot exceed total leaf pages.");
            }

            if (snapshot.AverageKeyBytes <= 0 || snapshot.PageSizeBytes <= _pageHeaderBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Key bytes must be positive and page size must exceed header size.");
            }

            bool densitiesValid = snapshot.MinLeafDensityPercent >= 0.0
                && snapshot.MaxLeafDensityPercent <= 100.0
                && snapshot.MinLeafDensityPercent <= snapshot.AverageLeafDensityPercent
                && snapshot.AverageLeafDensityPercent <= snapshot.MaxLeafDensityPercent;

            if (!densitiesValid)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Leaf densities must satisfy 0 <= min <= avg <= max <= 100.");
            }
        }
    }
}
