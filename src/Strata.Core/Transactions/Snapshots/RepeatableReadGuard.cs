using System;
using System.Collections.Generic;

namespace Strata.Core.Transactions.Snapshots;

public enum ReadDriftStatus
{
    Unseen,
    Stable,
    NewerVersionVisible,
    ConcurrentModificationDetected
}

public sealed class RepeatableReadGuard
{
    private readonly Dictionary<string, long> _observedVersions = new(StringComparer.Ordinal);
    private readonly int _maxTrackedKeys;
    private ReadViewWaterline? _pinnedReadView;

    public RepeatableReadGuard(long transactionId, int maxTrackedKeys = 65536)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), transactionId, "Transaction ID must be strictly positive.");
        }

        if (maxTrackedKeys <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTrackedKeys), maxTrackedKeys, "Maximum tracked keys must be strictly positive.");
        }

        TransactionId = transactionId;
        _maxTrackedKeys = maxTrackedKeys;
    }

    public long TransactionId { get; }

    public int MaxTrackedKeys => _maxTrackedKeys;

    public bool HasSnapshot => _pinnedReadView is not null;

    public ReadViewWaterline? PinnedReadView => _pinnedReadView;

    public int TrackedKeyCount => _observedVersions.Count;

    public void PinSnapshot(ReadViewWaterline readView)
    {
        ArgumentNullException.ThrowIfNull(readView);

        if (readView.CreatorTxId != 0 && readView.CreatorTxId != TransactionId)
        {
            throw new ArgumentException(
                $"Read view creator {readView.CreatorTxId} does not match guard transaction {TransactionId}.",
                nameof(readView));
        }

        if (_pinnedReadView is not null)
        {
            if (_pinnedReadView.Equals(readView))
            {
                return;
            }

            throw new InvalidOperationException(
                $"Transaction {TransactionId} already has a pinned repeatable-read snapshot ({_pinnedReadView}).");
        }

        _pinnedReadView = readView;
    }

    public ReadViewWaterline RequireSnapshot()
    {
        if (_pinnedReadView is null)
        {
            throw new InvalidOperationException($"Transaction {TransactionId} does not have a pinned snapshot.");
        }

        return _pinnedReadView;
    }

    public void RecordRead(string resourceKey, long versionTxId)
    {
        ValidateResourceKey(resourceKey);

        if (versionTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(versionTxId), versionTxId, "Version transaction ID cannot be negative.");
        }

        ReadViewWaterline snapshot = RequireSnapshot();
        if (!snapshot.IsVisible(versionTxId))
        {
            throw new InvalidOperationException(
                $"Version {versionTxId} for resource '{resourceKey}' is not visible under pinned snapshot {snapshot.SnapshotSequence}.");
        }

        if (_observedVersions.TryGetValue(resourceKey, out long priorVersion))
        {
            if (priorVersion != versionTxId)
            {
                throw new InvalidOperationException(
                    $"Repeatable-read violation on '{resourceKey}': previously observed version {priorVersion}, attempted to record {versionTxId}.");
            }

            return;
        }

        if (_observedVersions.Count >= _maxTrackedKeys)
        {
            throw new InvalidOperationException(
                $"Repeatable-read guard for transaction {TransactionId} exceeded max tracked keys ({_maxTrackedKeys}).");
        }

        _observedVersions[resourceKey] = versionTxId;
    }

    public void ValidateWrite(string resourceKey, long currentHeadTxId)
    {
        ValidateResourceKey(resourceKey);

        if (currentHeadTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentHeadTxId), currentHeadTxId, "Current head transaction ID cannot be negative.");
        }

        ReadViewWaterline snapshot = RequireSnapshot();
        if (currentHeadTxId != 0 && currentHeadTxId != TransactionId && !snapshot.IsVisible(currentHeadTxId))
        {
            throw new InvalidOperationException(
                $"Write conflict on '{resourceKey}': head version {currentHeadTxId} was committed or modified outside transaction {TransactionId}'s snapshot.");
        }

        if (_observedVersions.TryGetValue(resourceKey, out long priorVersion) && priorVersion != currentHeadTxId)
        {
            throw new InvalidOperationException(
                $"Write conflict on '{resourceKey}': head version changed from observed {priorVersion} to {currentHeadTxId}.");
        }
    }

    public ReadDriftStatus EvaluateReadDrift(string resourceKey, long currentHeadTxId)
    {
        ValidateResourceKey(resourceKey);

        if (currentHeadTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentHeadTxId), currentHeadTxId, "Current head transaction ID cannot be negative.");
        }

        ReadViewWaterline snapshot = RequireSnapshot();
        bool isVisible = currentHeadTxId == 0 || currentHeadTxId == TransactionId || snapshot.IsVisible(currentHeadTxId);

        if (!_observedVersions.TryGetValue(resourceKey, out long priorVersion))
        {
            return isVisible ? ReadDriftStatus.Unseen : ReadDriftStatus.ConcurrentModificationDetected;
        }

        if (priorVersion == currentHeadTxId)
        {
            return ReadDriftStatus.Stable;
        }

        return isVisible ? ReadDriftStatus.NewerVersionVisible : ReadDriftStatus.ConcurrentModificationDetected;
    }

    public bool HasRead(string resourceKey)
    {
        ValidateResourceKey(resourceKey);
        return _observedVersions.ContainsKey(resourceKey);
    }

    public bool TryGetObservedVersion(string resourceKey, out long versionTxId)
    {
        ValidateResourceKey(resourceKey);
        return _observedVersions.TryGetValue(resourceKey, out versionTxId);
    }

    public void ClearReadSet()
    {
        _observedVersions.Clear();
    }

    public void Reset()
    {
        _observedVersions.Clear();
        _pinnedReadView = null;
    }

    private static void ValidateResourceKey(string resourceKey)
    {
        if (string.IsNullOrWhiteSpace(resourceKey))
        {
            throw new ArgumentException("Resource key cannot be null or whitespace.", nameof(resourceKey));
        }
    }
}
