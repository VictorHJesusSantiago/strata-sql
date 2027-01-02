using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Verification.StorageSuite;

public sealed record FreeSpaceChurnConfig(
    int PageCount,
    int Operations,
    int CompactionThreshold = 512,
    int Seed = 404);

public sealed record FreeSpaceChurnReport(
    int TrackedPages,
    int SearchHits,
    int SearchMisses,
    int CompactionCandidatesFound,
    int BestFitViolations,
    int BucketViolations,
    int SummaryViolations,
    long FinalEstimatedFreeBytes,
    bool Passed,
    IReadOnlyList<string> Diagnostics);

public sealed class FreeSpaceChurnProbe
{
    public static void ValidateConfig(FreeSpaceChurnConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.PageCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "PageCount must be positive.");
        }
        if (config.Operations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Operations cannot be negative.");
        }
        if (config.CompactionThreshold < 0 || config.CompactionThreshold > PageManager.PageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "CompactionThreshold must be within page size.");
        }
    }

    public FreeSpaceChurnReport Run(FreeSpaceChurnConfig config)
    {
        ValidateConfig(config);
        Random rng = new(config.Seed);
        FreeSpaceMap fsm = new();
        Dictionary<int, int> shadowFreeBytes = new();
        List<string> diagnostics = new();

        int hits = 0;
        int misses = 0;
        int bestFitViolations = 0;
        int bucketViolations = 0;
        int summaryViolations = 0;

        for (int p = 0; p < config.PageCount; p++)
        {
            int initialFree = rng.Next(0, PageManager.PageSize + 1);
            PageId pid = new(p);
            fsm.UpdatePage(pid, initialFree);
            shadowFreeBytes[p] = initialFree;
        }

        for (int op = 0; op < config.Operations; op++)
        {
            int mode = op % 3;
            if (mode == 0)
            {
                int pageIdx = rng.Next(config.PageCount);
                int newFree = rng.Next(0, PageManager.PageSize + 1);
                PageId pid = new(pageIdx);
                fsm.UpdatePage(pid, newFree);
                shadowFreeBytes[pageIdx] = newFree;

                FreeSpaceBucket expectedBucket = FreeSpaceMap.Classify(newFree);
                FreeSpaceBucket actualBucket = fsm.GetBucket(pid);
                if (actualBucket != expectedBucket)
                {
                    bucketViolations++;
                    diagnostics.Add($"Bucket mismatch on page {pid}: expected {expectedBucket}, got {actualBucket}.");
                }
            }
            else if (mode == 1)
            {
                int needed = rng.Next(1, PageManager.PageSize + 1);
                PageId chosen = fsm.FindPageWithFreeSpace(needed);
                int expectedBest = FindShadowBestFit(shadowFreeBytes, needed);

                if (chosen.IsValid)
                {
                    hits++;
                    int chosenFree = shadowFreeBytes[chosen.Value];
                    if (chosenFree < needed || (expectedBest >= 0 && chosenFree > shadowFreeBytes[expectedBest]))
                    {
                        bestFitViolations++;
                        diagnostics.Add($"Best-fit violation for {needed}B: chosen={chosen} ({chosenFree}B), best={expectedBest}.");
                    }
                }
                else
                {
                    misses++;
                    if (expectedBest >= 0)
                    {
                        bestFitViolations++;
                        diagnostics.Add($"Missed available page {expectedBest} for requirement {needed}B.");
                    }
                }
            }
            else
            {
                PageId[] order = BuildCandidateOrder(rng, config.PageCount, count: Math.Min(5, config.PageCount));
                int needed = rng.Next(64, PageManager.PageSize / 2 + 1);
                PageId chosen = fsm.FindPageWithFreeSpace(needed, order);
                PageId expected = FindFirstFitInOrder(shadowFreeBytes, order, needed);
                if (chosen != expected)
                {
                    bestFitViolations++;
                    diagnostics.Add($"Candidate-order mismatch for {needed}B: expected {expected}, got {chosen}.");
                }
            }
        }

        IReadOnlyList<PageId> candidates = fsm.FindCompactionCandidates(config.CompactionThreshold);
        foreach (PageId pid in candidates)
        {
            int free = fsm.GetFreeBytes(pid);
            if (free < config.CompactionThreshold || free >= PageManager.PageSize - 128)
            {
                summaryViolations++;
                diagnostics.Add($"Compaction candidate {pid} out of bounds with {free}B free.");
            }
        }

        FreeSpaceSummary summary = fsm.Summarize();
        long shadowTotal = 0;
        foreach (int bytes in shadowFreeBytes.Values)
        {
            shadowTotal += bytes;
        }
        if (summary.TrackedPages != shadowFreeBytes.Count || summary.EstimatedFreeBytes != shadowTotal)
        {
            summaryViolations++;
            diagnostics.Add($"Summary mismatch: pages={summary.TrackedPages}/{shadowFreeBytes.Count}, free={summary.EstimatedFreeBytes}/{shadowTotal}.");
        }

        bool passed = bestFitViolations == 0 && bucketViolations == 0 && summaryViolations == 0;
        return new FreeSpaceChurnReport(
            summary.TrackedPages,
            hits,
            misses,
            candidates.Count,
            bestFitViolations,
            bucketViolations,
            summaryViolations,
            summary.EstimatedFreeBytes,
            passed,
            diagnostics);
    }

    private static int FindShadowBestFit(Dictionary<int, int> map, int requiredBytes)
    {
        int bestPage = -1;
        int bestFree = int.MaxValue;
        foreach (KeyValuePair<int, int> kv in map)
        {
            if (kv.Value >= requiredBytes && kv.Value < bestFree)
            {
                bestFree = kv.Value;
                bestPage = kv.Key;
            }
        }
        return bestPage;
    }

    private static PageId FindFirstFitInOrder(Dictionary<int, int> map, PageId[] order, int requiredBytes)
    {
        foreach (PageId pid in order)
        {
            if (map.TryGetValue(pid.Value, out int free) && free >= requiredBytes)
            {
                return pid;
            }
        }
        return PageId.Invalid;
    }

    private static PageId[] BuildCandidateOrder(Random rng, int pageCount, int count)
    {
        PageId[] result = new PageId[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = new PageId(rng.Next(pageCount));
        }
        return result;
    }
}
