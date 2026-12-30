using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Benchmarks
{
    public sealed record MemoryRegionRecord(
        string Name,
        long AllocatedBytes,
        long UsedBytes,
        long BudgetBytes,
        int ItemCount);

    public sealed record MemoryAuditFinding(
        string Severity,
        string RegionName,
        string Message,
        double UtilizationRatio);

    public sealed record MemorySnapshot(
        DateTimeOffset CapturedAtUtc,
        long TotalAllocatedBytes,
        long TotalUsedBytes,
        long TotalBudgetBytes,
        long GcHeapBytes,
        long GcFragmentedBytes,
        IReadOnlyList<MemoryRegionRecord> Regions);

    public sealed record MemoryAuditReport(
        MemorySnapshot Snapshot,
        IReadOnlyList<MemoryAuditFinding> Findings,
        bool IsWithinBudget,
        double OverallUtilizationRatio,
        long OverheadBytes,
        double WasteRatio);

    public sealed class MemoryFootprintAuditor
    {
        private readonly Dictionary<string, MemoryRegionRecord> _regions =
            new Dictionary<string, MemoryRegionRecord>(StringComparer.OrdinalIgnoreCase);

        public int RegionCount => _regions.Count;

        public void RegisterRegion(string name, long budgetBytes)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Region name cannot be empty or whitespace.", nameof(name));
            }

            if (budgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(budgetBytes), "Region budget must be strictly positive.");
            }

            _regions[name] = new MemoryRegionRecord(name, 0, 0, budgetBytes, 0);
        }

        public void RecordUsage(string name, long allocatedBytes, long usedBytes, int itemCount = 0)
        {
            if (!_regions.TryGetValue(name, out MemoryRegionRecord? existing))
            {
                throw new KeyNotFoundException($"Memory region '{name}' is not registered.");
            }

            if (allocatedBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(allocatedBytes), "Allocated bytes cannot be negative.");
            }

            if (usedBytes < 0 || usedBytes > allocatedBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(usedBytes), "Used bytes must be between 0 and allocated bytes.");
            }

            if (itemCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(itemCount), "Item count cannot be negative.");
            }

            _regions[name] = existing with
            {
                AllocatedBytes = allocatedBytes,
                UsedBytes = usedBytes,
                ItemCount = itemCount
            };
        }

        public bool RemoveRegion(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            return _regions.Remove(name);
        }

        public MemorySnapshot CaptureSnapshot()
        {
            List<MemoryRegionRecord> ordered = _regions.Values
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            long totalAllocated = ordered.Sum(r => r.AllocatedBytes);
            long totalUsed = ordered.Sum(r => r.UsedBytes);
            long totalBudget = ordered.Sum(r => r.BudgetBytes);

            GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
            return new MemorySnapshot(
                CapturedAtUtc: DateTimeOffset.UtcNow,
                TotalAllocatedBytes: totalAllocated,
                TotalUsedBytes: totalUsed,
                TotalBudgetBytes: totalBudget,
                GcHeapBytes: gcInfo.HeapSizeBytes,
                GcFragmentedBytes: gcInfo.FragmentedBytes,
                Regions: ordered);
        }

        public MemoryAuditReport Audit(
            MemorySnapshot snapshot,
            double warningThreshold = 0.85,
            double wasteThreshold = 0.30)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (warningThreshold <= 0.0 || warningThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warningThreshold), "Warning threshold must be in (0, 1].");
            }

            if (wasteThreshold < 0.0 || wasteThreshold >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(wasteThreshold), "Waste threshold must be in [0, 1).");
            }

            List<MemoryAuditFinding> findings = new List<MemoryAuditFinding>();
            bool withinBudget = true;

            foreach (MemoryRegionRecord region in snapshot.Regions)
            {
                double utilization = region.BudgetBytes > 0 ? (double)region.AllocatedBytes / region.BudgetBytes : 0.0;
                if (region.AllocatedBytes > region.BudgetBytes)
                {
                    withinBudget = false;
                    findings.Add(new MemoryAuditFinding(
                        "ERROR",
                        region.Name,
                        $"Allocated {region.AllocatedBytes} bytes exceeds budget {region.BudgetBytes} bytes.",
                        utilization));
                }
                else if (utilization >= warningThreshold)
                {
                    findings.Add(new MemoryAuditFinding(
                        "WARN",
                        region.Name,
                        $"Region utilization {utilization:P1} exceeds warning threshold {warningThreshold:P0}.",
                        utilization));
                }

                if (region.AllocatedBytes > 0)
                {
                    double regionWaste = (double)(region.AllocatedBytes - region.UsedBytes) / region.AllocatedBytes;
                    if (regionWaste >= wasteThreshold)
                    {
                        findings.Add(new MemoryAuditFinding(
                            "WARN",
                            region.Name,
                            $"Internal slack/fragmentation ratio {regionWaste:P1} exceeds threshold {wasteThreshold:P0}.",
                            utilization));
                    }
                }
            }

            double overallUtilization = snapshot.TotalBudgetBytes > 0
                ? (double)snapshot.TotalAllocatedBytes / snapshot.TotalBudgetBytes
                : 0.0;
            long overhead = Math.Max(0L, snapshot.TotalAllocatedBytes - snapshot.TotalUsedBytes);
            double wasteRatio = snapshot.TotalAllocatedBytes > 0
                ? (double)overhead / snapshot.TotalAllocatedBytes
                : 0.0;

            return new MemoryAuditReport(snapshot, findings, withinBudget, overallUtilization, overhead, wasteRatio);
        }

        public IReadOnlyList<MemoryAuditFinding> CompareSnapshots(
            MemorySnapshot baseline,
            MemorySnapshot current,
            double growthThreshold = 0.25)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(current);
            if (growthThreshold <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(growthThreshold), "Growth threshold must be positive.");
            }

            Dictionary<string, MemoryRegionRecord> baseMap = baseline.Regions
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            List<MemoryAuditFinding> regressions = new List<MemoryAuditFinding>();

            foreach (MemoryRegionRecord curr in current.Regions)
            {
                if (!baseMap.TryGetValue(curr.Name, out MemoryRegionRecord? prev) || prev.AllocatedBytes == 0)
                {
                    continue;
                }

                double growth = (double)(curr.AllocatedBytes - prev.AllocatedBytes) / prev.AllocatedBytes;
                if (growth >= growthThreshold)
                {
                    double util = curr.BudgetBytes > 0 ? (double)curr.AllocatedBytes / curr.BudgetBytes : 0.0;
                    regressions.Add(new MemoryAuditFinding(
                        "WARN",
                        curr.Name,
                        $"Memory grew by {growth:P1} from {prev.AllocatedBytes} to {curr.AllocatedBytes} bytes.",
                        util));
                }
            }

            return regressions;
        }

        public string FormatReport(MemoryAuditReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Memory Audit Report ({report.Snapshot.CapturedAtUtc:O})");
            sb.AppendLine($"Total Allocated: {report.Snapshot.TotalAllocatedBytes} / {report.Snapshot.TotalBudgetBytes} bytes ({report.OverallUtilizationRatio:P1})");
            sb.AppendLine($"Total Used: {report.Snapshot.TotalUsedBytes} bytes | Overhead: {report.OverheadBytes} bytes ({report.WasteRatio:P1})");
            sb.AppendLine($"Status: {(report.IsWithinBudget ? "WITHIN_BUDGET" : "OVER_BUDGET")} | Findings: {report.Findings.Count}");

            foreach (MemoryRegionRecord region in report.Snapshot.Regions)
            {
                sb.AppendLine($"  - {region.Name}: alloc={region.AllocatedBytes}, used={region.UsedBytes}, budget={region.BudgetBytes}, items={region.ItemCount}");
            }

            foreach (MemoryAuditFinding finding in report.Findings)
            {
                sb.AppendLine($"  [{finding.Severity}] {finding.RegionName}: {finding.Message}");
            }

            return sb.ToString();
        }
    }
}
