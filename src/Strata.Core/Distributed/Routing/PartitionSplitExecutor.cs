using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Routing;

public enum SplitPhase
{
    Planned,
    Preparing,
    CopyingData,
    CatchingUp,
    Switching,
    Completed,
    RolledBack,
    Failed
}

public sealed record PartitionKeyRange(string StartKey, string? EndKey)
{
    public bool IsValid => EndKey is null || string.Compare(StartKey, EndKey, StringComparison.Ordinal) < 0;

    public bool Contains(string key)
    {
        if (string.Compare(key, StartKey, StringComparison.Ordinal) < 0)
        {
            return false;
        }
        return EndKey is null || string.Compare(key, EndKey, StringComparison.Ordinal) < 0;
    }

    public bool ContainsStrictlyInside(string key)
    {
        if (string.Compare(key, StartKey, StringComparison.Ordinal) <= 0)
        {
            return false;
        }
        return EndKey is null || string.Compare(key, EndKey, StringComparison.Ordinal) < 0;
    }
}

public sealed record SplitResultBatch(
    IReadOnlyList<KeyValuePair<string, byte[]>> LeftRows,
    IReadOnlyList<KeyValuePair<string, byte[]>> RightRows);

public sealed record SplitOperationSnapshot(
    string OperationId,
    string TableName,
    string SourceShardId,
    string LeftShardId,
    string RightShardId,
    PartitionKeyRange SourceRange,
    string SplitKey,
    SplitPhase Phase,
    long EstimatedRows,
    long CopiedRows,
    long CaughtUpRows,
    long? NewEpoch,
    string? FailureReason);

public sealed class PartitionSplitExecutor
{
    private sealed class SplitOperation
    {
        public required string OperationId { get; init; }
        public required string TableName { get; init; }
        public required string SourceShardId { get; init; }
        public required string LeftShardId { get; init; }
        public required string RightShardId { get; init; }
        public required PartitionKeyRange SourceRange { get; init; }
        public required string SplitKey { get; init; }
        public required long EstimatedRows { get; init; }
        public SplitPhase Phase { get; set; } = SplitPhase.Planned;
        public long CopiedRows { get; set; }
        public long CaughtUpRows { get; set; }
        public long? NewEpoch { get; set; }
        public string? FailureReason { get; set; }

        public bool IsTerminal => Phase is SplitPhase.Completed or SplitPhase.RolledBack or SplitPhase.Failed;
    }

    private readonly Dictionary<string, SplitOperation> _operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activeSourceToOp = new(StringComparer.Ordinal);

    public string ChooseSplitKey(IReadOnlyList<string> sampleKeys, PartitionKeyRange range)
    {
        ArgumentNullException.ThrowIfNull(sampleKeys);
        ArgumentNullException.ThrowIfNull(range);
        if (!range.IsValid)
        {
            throw new ArgumentException("Source partition range is invalid.", nameof(range));
        }

        List<string> interior = sampleKeys
            .Where(k => k is not null && range.ContainsStrictlyInside(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        if (interior.Count == 0)
        {
            throw new InvalidOperationException("No distinct interior sample key exists to split the range.");
        }

        return interior[interior.Count / 2];
    }

    public SplitOperationSnapshot PlanSplit(
        string operationId,
        string tableName,
        string sourceShardId,
        string leftShardId,
        string rightShardId,
        PartitionKeyRange sourceRange,
        string splitKey,
        long estimatedRows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceShardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leftShardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rightShardId);
        ArgumentNullException.ThrowIfNull(sourceRange);
        ArgumentNullException.ThrowIfNull(splitKey);

        if (_operations.ContainsKey(operationId))
        {
            throw new InvalidOperationException($"Split operation '{operationId}' already exists.");
        }
        if (_activeSourceToOp.ContainsKey(sourceShardId))
        {
            throw new InvalidOperationException($"Source shard '{sourceShardId}' already has an active split.");
        }
        if (estimatedRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated row count cannot be negative.");
        }
        if (!sourceRange.IsValid || !sourceRange.ContainsStrictlyInside(splitKey))
        {
            throw new ArgumentException(
                $"Split key '{splitKey}' must lie strictly inside [{sourceRange.StartKey}, {sourceRange.EndKey ?? "INF"}).",
                nameof(splitKey));
        }
        if (string.Equals(leftShardId, rightShardId, StringComparison.Ordinal) ||
            string.Equals(leftShardId, sourceShardId, StringComparison.Ordinal) ||
            string.Equals(rightShardId, sourceShardId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Source, left, and right shard IDs must all be distinct.");
        }

        SplitOperation op = new()
        {
            OperationId = operationId,
            TableName = tableName,
            SourceShardId = sourceShardId,
            LeftShardId = leftShardId,
            RightShardId = rightShardId,
            SourceRange = sourceRange,
            SplitKey = splitKey,
            EstimatedRows = estimatedRows
        };

        _operations[operationId] = op;
        _activeSourceToOp[sourceShardId] = operationId;
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot BeginCopy(string operationId)
    {
        SplitOperation op = GetRequired(operationId);
        EnsurePhase(op, SplitPhase.Planned);
        op.Phase = SplitPhase.Preparing;
        op.Phase = SplitPhase.CopyingData;
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot RecordCopyProgress(string operationId, long copiedRowsDelta)
    {
        SplitOperation op = GetRequired(operationId);
        EnsurePhase(op, SplitPhase.CopyingData);
        if (copiedRowsDelta < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copiedRowsDelta), "Copy delta cannot be negative.");
        }
        op.CopiedRows += copiedRowsDelta;
        return ToSnapshot(op);
    }

    public SplitResultBatch PartitionRows(
        string operationId,
        IReadOnlyList<KeyValuePair<string, byte[]>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        SplitOperation op = GetRequired(operationId);
        if (op.Phase is not (SplitPhase.CopyingData or SplitPhase.CatchingUp))
        {
            throw new InvalidOperationException(
                $"Cannot partition rows during phase '{op.Phase}' for operation '{operationId}'.");
        }

        List<KeyValuePair<string, byte[]>> left = new();
        List<KeyValuePair<string, byte[]>> right = new();

        foreach (KeyValuePair<string, byte[]> row in rows)
        {
            if (!op.SourceRange.Contains(row.Key))
            {
                throw new InvalidOperationException(
                    $"Key '{row.Key}' does not belong to source range [{op.SourceRange.StartKey}, {op.SourceRange.EndKey ?? "INF"}).");
            }

            if (string.Compare(row.Key, op.SplitKey, StringComparison.Ordinal) < 0)
            {
                left.Add(row);
            }
            else
            {
                right.Add(row);
            }
        }

        return new SplitResultBatch(left, right);
    }

    public SplitOperationSnapshot BeginCatchUp(string operationId)
    {
        SplitOperation op = GetRequired(operationId);
        EnsurePhase(op, SplitPhase.CopyingData);
        op.Phase = SplitPhase.CatchingUp;
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot RecordCatchUpDelta(string operationId, long deltaRows)
    {
        SplitOperation op = GetRequired(operationId);
        EnsurePhase(op, SplitPhase.CatchingUp);
        if (deltaRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaRows), "Catch-up delta cannot be negative.");
        }
        op.CaughtUpRows += deltaRows;
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot CommitSwitch(string operationId, long currentEpoch)
    {
        SplitOperation op = GetRequired(operationId);
        EnsurePhase(op, SplitPhase.CatchingUp);
        if (currentEpoch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentEpoch), "Epoch cannot be negative.");
        }

        op.Phase = SplitPhase.Switching;
        op.NewEpoch = currentEpoch + 1;
        op.Phase = SplitPhase.Completed;
        _activeSourceToOp.Remove(op.SourceShardId);
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot Rollback(string operationId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        SplitOperation op = GetRequired(operationId);
        if (op.Phase == SplitPhase.Completed)
        {
            throw new InvalidOperationException($"Cannot rollback completed split operation '{operationId}'.");
        }
        if (op.Phase == SplitPhase.RolledBack)
        {
            return ToSnapshot(op);
        }

        op.Phase = SplitPhase.RolledBack;
        op.FailureReason = reason;
        _activeSourceToOp.Remove(op.SourceShardId);
        return ToSnapshot(op);
    }

    public SplitOperationSnapshot GetOperation(string operationId) => ToSnapshot(GetRequired(operationId));

    public IReadOnlyList<SplitOperationSnapshot> GetActiveSplits()
    {
        return _operations.Values
            .Where(op => !op.IsTerminal)
            .Select(ToSnapshot)
            .OrderBy(op => op.OperationId, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<SplitOperationSnapshot> GetHistory()
    {
        return _operations.Values
            .Where(op => op.IsTerminal)
            .Select(ToSnapshot)
            .OrderBy(op => op.OperationId, StringComparer.Ordinal)
            .ToList();
    }

    private SplitOperation GetRequired(string operationId)
    {
        if (!_operations.TryGetValue(operationId, out SplitOperation? op))
        {
            throw new KeyNotFoundException($"Split operation '{operationId}' not found.");
        }
        return op;
    }

    private static void EnsurePhase(SplitOperation op, SplitPhase expected)
    {
        if (op.Phase != expected)
        {
            throw new InvalidOperationException(
                $"Operation '{op.OperationId}' must be in phase '{expected}', but is in '{op.Phase}'.");
        }
    }

    private static SplitOperationSnapshot ToSnapshot(SplitOperation op) => new(
        op.OperationId,
        op.TableName,
        op.SourceShardId,
        op.LeftShardId,
        op.RightShardId,
        op.SourceRange,
        op.SplitKey,
        op.Phase,
        op.EstimatedRows,
        op.CopiedRows,
        op.CaughtUpRows,
        op.NewEpoch,
        op.FailureReason);
}
