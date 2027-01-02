using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Undo;

public readonly record struct UndoChainNode(
    long VersionId,
    long TxId,
    string RowKey,
    byte[] Payload,
    bool IsDelete,
    long PrevVersionId);

public readonly record struct CompactionReport(
    int OriginalLength,
    int CompactedLength,
    int DroppedVersions,
    int RetainedVersions,
    long BytesReclaimed);

public sealed record CompactionResult(
    IReadOnlyList<UndoChainNode> Chain,
    CompactionReport Report);

public sealed class LongUndoChainCompactor
{
    private readonly int _triggerThreshold;
    private readonly int _minRetainedVersions;

    public LongUndoChainCompactor(int triggerThreshold = 8, int minRetainedVersions = 2)
    {
        if (triggerThreshold < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(triggerThreshold), "Trigger threshold must be at least 2.");
        }

        if (minRetainedVersions < 1 || minRetainedVersions >= triggerThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minRetainedVersions),
                "Minimum retained versions must be positive and less than trigger threshold.");
        }

        _triggerThreshold = triggerThreshold;
        _minRetainedVersions = minRetainedVersions;
    }

    public int TriggerThreshold => _triggerThreshold;

    public int MinRetainedVersions => _minRetainedVersions;

    public bool ShouldCompact(IReadOnlyList<UndoChainNode> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count < _triggerThreshold)
        {
            return false;
        }

        ValidateChain(chain);
        return true;
    }

    public void ValidateChain(IReadOnlyList<UndoChainNode> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count == 0)
        {
            return;
        }

        string expectedKey = chain[0].RowKey;
        if (string.IsNullOrEmpty(expectedKey))
        {
            throw new ArgumentException("Undo chain row key must not be null or empty.", nameof(chain));
        }

        var seenIds = new HashSet<long>();
        for (int i = 0; i < chain.Count; i++)
        {
            UndoChainNode node = chain[i];
            if (node.Payload is null)
            {
                throw new ArgumentException($"Undo node {node.VersionId} has a null payload.", nameof(chain));
            }

            if (node.TxId <= 0)
            {
                throw new ArgumentException($"Undo node {node.VersionId} has a non-positive transaction ID.", nameof(chain));
            }

            if (!string.Equals(node.RowKey, expectedKey, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Undo chain mixes row keys '{expectedKey}' and '{node.RowKey}'.", nameof(chain));
            }

            if (!seenIds.Add(node.VersionId))
            {
                throw new InvalidOperationException($"Undo chain contains a cycle or duplicate version ID {node.VersionId}.");
            }

            if (i < chain.Count - 1)
            {
                long expectedPrev = chain[i + 1].VersionId;
                if (node.PrevVersionId != expectedPrev)
                {
                    throw new InvalidOperationException(
                        $"Broken undo chain link at version {node.VersionId}: expected prev {expectedPrev}, found {node.PrevVersionId}.");
                }
            }
            else if (node.PrevVersionId != -1)
            {
                throw new InvalidOperationException(
                    $"Tail undo node {node.VersionId} must terminate with PrevVersionId = -1.");
            }
        }
    }

    public CompactionResult Compact(
        IReadOnlyList<UndoChainNode> chain,
        IReadOnlyCollection<long> activeReadViewWatermarks)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(activeReadViewWatermarks);

        ValidateChain(chain);
        if (chain.Count == 0 || chain.Count <= _minRetainedVersions)
        {
            var noopReport = new CompactionReport(chain.Count, chain.Count, 0, chain.Count, 0);
            return new CompactionResult(chain.ToArray(), noopReport);
        }

        var pinnedIndices = new HashSet<int>();
        int guaranteedKeep = Math.Min(_minRetainedVersions, chain.Count);
        for (int i = 0; i < guaranteedKeep; i++)
        {
            pinnedIndices.Add(i);
        }

        long minWatermark = long.MaxValue;
        foreach (long watermark in activeReadViewWatermarks)
        {
            if (watermark < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(activeReadViewWatermarks), "Read-view watermark cannot be negative.");
            }

            if (watermark < minWatermark)
            {
                minWatermark = watermark;
            }

            int visibleIndex = FindFirstVisibleIndex(chain, watermark);
            if (visibleIndex >= 0)
            {
                pinnedIndices.Add(visibleIndex);
            }
        }

        if (activeReadViewWatermarks.Count > 0)
        {
            for (int i = 0; i < chain.Count; i++)
            {
                if (chain[i].TxId >= minWatermark)
                {
                    pinnedIndices.Add(i);
                }
            }
        }

        var retained = new List<UndoChainNode>(pinnedIndices.Count);
        long bytesReclaimed = 0;
        for (int i = 0; i < chain.Count; i++)
        {
            if (pinnedIndices.Contains(i))
            {
                retained.Add(chain[i]);
            }
            else
            {
                bytesReclaimed += chain[i].Payload.Length;
            }
        }

        var relinked = new UndoChainNode[retained.Count];
        for (int i = 0; i < retained.Count; i++)
        {
            long nextPrev = i < retained.Count - 1 ? retained[i + 1].VersionId : -1;
            relinked[i] = retained[i] with { PrevVersionId = nextPrev };
        }

        int dropped = chain.Count - relinked.Length;
        var report = new CompactionReport(chain.Count, relinked.Length, dropped, relinked.Length, bytesReclaimed);
        return new CompactionResult(relinked, report);
    }

    public (IReadOnlyDictionary<string, CompactionResult> Results, long TotalBytesReclaimed, int TotalDroppedVersions) CompactBatch(
        IReadOnlyDictionary<string, IReadOnlyList<UndoChainNode>> chainsByRow,
        IReadOnlyCollection<long> activeReadViewWatermarks)
    {
        ArgumentNullException.ThrowIfNull(chainsByRow);
        ArgumentNullException.ThrowIfNull(activeReadViewWatermarks);

        var results = new Dictionary<string, CompactionResult>(chainsByRow.Count, StringComparer.Ordinal);
        long totalBytes = 0;
        int totalDropped = 0;

        foreach (var pair in chainsByRow)
        {
            if (ShouldCompact(pair.Value))
            {
                CompactionResult compacted = Compact(pair.Value, activeReadViewWatermarks);
                results[pair.Key] = compacted;
                totalBytes += compacted.Report.BytesReclaimed;
                totalDropped += compacted.Report.DroppedVersions;
            }
            else
            {
                var skippedReport = new CompactionReport(pair.Value.Count, pair.Value.Count, 0, pair.Value.Count, 0);
                results[pair.Key] = new CompactionResult(pair.Value.ToArray(), skippedReport);
            }
        }

        return (results, totalBytes, totalDropped);
    }

    private static int FindFirstVisibleIndex(IReadOnlyList<UndoChainNode> chain, long watermarkTxId)
    {
        for (int i = 0; i < chain.Count; i++)
        {
            if (chain[i].TxId < watermarkTxId)
            {
                return i;
            }
        }

        return -1;
    }
}
