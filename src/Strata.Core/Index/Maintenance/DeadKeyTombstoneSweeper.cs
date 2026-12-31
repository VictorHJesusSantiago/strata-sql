using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Maintenance
{
    public sealed record TombstoneEntry(
        int PageId,
        long Key,
        long DeletedAtTxId,
        string Reason);

    public sealed record SweepBatchResult(
        int PagesScanned,
        int TombstonesInspected,
        int TombstonesPurged,
        int TombstonesRetained,
        IReadOnlyList<TombstoneEntry> PurgedEntries,
        long FreedBytesEstimate);

    public sealed record PageBloatReport(
        int PageId,
        int LiveEntries,
        int DeadEntries,
        int ReclaimableEntries,
        double BloatRatio,
        bool NeedsCompaction);

    public sealed class DeadKeyTombstoneSweeper
    {
        private readonly Dictionary<int, Dictionary<long, TombstoneEntry>> _tombstonesByPage =
            new Dictionary<int, Dictionary<long, TombstoneEntry>>();
        private readonly Dictionary<int, int> _liveCounts = new Dictionary<int, int>();
        private readonly int _estimatedBytesPerEntry;
        private readonly double _compactionBloatThreshold;
        private readonly int _maxBatchSize;
        private long _totalPurgedAllTime;

        public DeadKeyTombstoneSweeper(
            int estimatedBytesPerEntry = 32,
            double compactionBloatThreshold = 0.25,
            int maxBatchSize = 100)
        {
            if (estimatedBytesPerEntry < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(estimatedBytesPerEntry), "Estimated bytes per entry must be positive.");
            }

            if (compactionBloatThreshold <= 0.0 || compactionBloatThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(compactionBloatThreshold), "Bloat threshold must be in (0, 1].");
            }

            if (maxBatchSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBatchSize), "Max batch size must be at least 1.");
            }

            _estimatedBytesPerEntry = estimatedBytesPerEntry;
            _compactionBloatThreshold = compactionBloatThreshold;
            _maxBatchSize = maxBatchSize;
        }

        public long TotalPurgedAllTime => _totalPurgedAllTime;

        public int TotalTombstones => _tombstonesByPage.Values.Sum(dict => dict.Count);

        public void RecordLiveCount(int pageId, int liveCount)
        {
            if (liveCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(liveCount), "Live count cannot be negative.");
            }

            _liveCounts[pageId] = liveCount;
        }

        public void RegisterTombstone(int pageId, long key, long deletedAtTxId, string reason = "DELETE")
        {
            if (deletedAtTxId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deletedAtTxId), "Transaction ID cannot be negative.");
            }

            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new ArgumentException("Reason must be non-empty.", nameof(reason));
            }

            if (!_tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap))
            {
                pageMap = new Dictionary<long, TombstoneEntry>();
                _tombstonesByPage[pageId] = pageMap;
            }

            pageMap[key] = new TombstoneEntry(pageId, key, deletedAtTxId, reason);
        }

        public bool ClearTombstone(int pageId, long key)
        {
            if (!_tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap))
            {
                return false;
            }

            bool removed = pageMap.Remove(key);
            if (pageMap.Count == 0)
            {
                _tombstonesByPage.Remove(pageId);
            }

            return removed;
        }

        public bool HasTombstone(int pageId, long key)
        {
            return _tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap) &&
                   pageMap.ContainsKey(key);
        }

        public int GetTombstoneCount(int pageId)
        {
            return _tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap)
                ? pageMap.Count
                : 0;
        }

        public IReadOnlyList<TombstoneEntry> GetReclaimableTombstones(long lowWatermarkTxId)
        {
            if (lowWatermarkTxId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lowWatermarkTxId), "Low watermark transaction ID cannot be negative.");
            }

            return _tombstonesByPage.Values
                .SelectMany(dict => dict.Values)
                .Where(entry => entry.DeletedAtTxId < lowWatermarkTxId)
                .OrderBy(entry => entry.DeletedAtTxId)
                .ThenBy(entry => entry.PageId)
                .ThenBy(entry => entry.Key)
                .ToList();
        }

        public SweepBatchResult SweepPage(int pageId, long lowWatermarkTxId, int? maxPurgeCount = null)
        {
            if (lowWatermarkTxId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lowWatermarkTxId), "Low watermark transaction ID cannot be negative.");
            }

            int limit = maxPurgeCount ?? _maxBatchSize;
            if (limit < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPurgeCount), "Max purge count must be at least 1.");
            }

            if (!_tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap))
            {
                return new SweepBatchResult(1, 0, 0, 0, Array.Empty<TombstoneEntry>(), 0);
            }

            int inspected = pageMap.Count;
            List<TombstoneEntry> toPurge = pageMap.Values
                .Where(entry => entry.DeletedAtTxId < lowWatermarkTxId)
                .OrderBy(entry => entry.DeletedAtTxId)
                .Take(limit)
                .ToList();

            foreach (TombstoneEntry entry in toPurge)
            {
                pageMap.Remove(entry.Key);
            }

            if (pageMap.Count == 0)
            {
                _tombstonesByPage.Remove(pageId);
            }

            int retained = inspected - toPurge.Count;
            _totalPurgedAllTime += toPurge.Count;
            long freedBytes = (long)toPurge.Count * _estimatedBytesPerEntry;

            return new SweepBatchResult(1, inspected, toPurge.Count, retained, toPurge, freedBytes);
        }

        public SweepBatchResult SweepAll(long lowWatermarkTxId)
        {
            if (lowWatermarkTxId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lowWatermarkTxId), "Low watermark transaction ID cannot be negative.");
            }

            List<int> prioritizedPages = _tombstonesByPage
                .OrderByDescending(kvp => kvp.Value.Values.Count(e => e.DeletedAtTxId < lowWatermarkTxId))
                .ThenBy(kvp => kvp.Key)
                .Select(kvp => kvp.Key)
                .ToList();

            int remainingBudget = _maxBatchSize;
            int inspected = 0;
            int pagesScanned = 0;
            List<TombstoneEntry> purged = new List<TombstoneEntry>();

            foreach (int pageId in prioritizedPages)
            {
                if (remainingBudget <= 0)
                {
                    break;
                }

                SweepBatchResult pageResult = SweepPage(pageId, lowWatermarkTxId, remainingBudget);
                pagesScanned += pageResult.PagesScanned;
                inspected += pageResult.TombstonesInspected;
                purged.AddRange(pageResult.PurgedEntries);
                remainingBudget -= pageResult.TombstonesPurged;
            }

            int totalRetained = TotalTombstones;
            long freedBytes = (long)purged.Count * _estimatedBytesPerEntry;

            return new SweepBatchResult(pagesScanned, inspected, purged.Count, totalRetained, purged, freedBytes);
        }

        public PageBloatReport AnalyzePageBloat(int pageId, long lowWatermarkTxId)
        {
            if (lowWatermarkTxId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lowWatermarkTxId), "Low watermark transaction ID cannot be negative.");
            }

            int live = _liveCounts.GetValueOrDefault(pageId, 0);
            int dead = 0;
            int reclaimable = 0;

            if (_tombstonesByPage.TryGetValue(pageId, out Dictionary<long, TombstoneEntry>? pageMap))
            {
                dead = pageMap.Count;
                reclaimable = pageMap.Values.Count(e => e.DeletedAtTxId < lowWatermarkTxId);
            }

            int total = live + dead;
            double ratio = total == 0 ? 0.0 : (double)dead / total;
            bool needsCompaction = ratio >= _compactionBloatThreshold && reclaimable > 0;

            return new PageBloatReport(pageId, live, dead, reclaimable, ratio, needsCompaction);
        }

        public IReadOnlyList<PageBloatReport> GetCompactionCandidates(long lowWatermarkTxId)
        {
            HashSet<int> pageIds = new HashSet<int>(_liveCounts.Keys);
            foreach (int pageId in _tombstonesByPage.Keys)
            {
                pageIds.Add(pageId);
            }

            return pageIds
                .Select(id => AnalyzePageBloat(id, lowWatermarkTxId))
                .Where(report => report.NeedsCompaction)
                .OrderByDescending(report => report.BloatRatio)
                .ThenBy(report => report.PageId)
                .ToList();
        }
    }
}
