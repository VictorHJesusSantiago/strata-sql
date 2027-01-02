using System;
using System.Collections.Generic;

namespace Strata.Core.Transactions.Snapshots;

public sealed class ActiveTxSnapshotArray : IEquatable<ActiveTxSnapshotArray>
{
    private readonly long[] _txIds;

    public static ActiveTxSnapshotArray Empty { get; } = new(Array.Empty<long>(), true);

    public ActiveTxSnapshotArray(IEnumerable<long> activeTransactionIds)
    {
        ArgumentNullException.ThrowIfNull(activeTransactionIds);

        var collected = new List<long>();
        foreach (long txId in activeTransactionIds)
        {
            if (txId <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(activeTransactionIds),
                    txId,
                    "Active transaction IDs must be strictly positive.");
            }

            collected.Add(txId);
        }

        if (collected.Count == 0)
        {
            _txIds = Array.Empty<long>();
            return;
        }

        collected.Sort();
        int uniqueCount = 1;
        for (int i = 1; i < collected.Count; i++)
        {
            if (collected[i] != collected[uniqueCount - 1])
            {
                collected[uniqueCount++] = collected[i];
            }
        }

        _txIds = new long[uniqueCount];
        collected.CopyTo(0, _txIds, 0, uniqueCount);
    }

    private ActiveTxSnapshotArray(long[] sortedUniqueTxIds, bool trusted)
    {
        if (!trusted)
        {
            throw new ArgumentException("Untrusted internal array construction.", nameof(trusted));
        }

        _txIds = sortedUniqueTxIds;
    }

    public int Count => _txIds.Length;

    public bool IsEmpty => _txIds.Length == 0;

    public long MinTxId => _txIds.Length == 0 ? 0 : _txIds[0];

    public long MaxTxId => _txIds.Length == 0 ? 0 : _txIds[^1];

    public long this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_txIds.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, "Index is out of snapshot bounds.");
            }

            return _txIds[index];
        }
    }

    public bool Contains(long txId)
    {
        if (_txIds.Length == 0 || txId < _txIds[0] || txId > _txIds[^1])
        {
            return false;
        }

        return Array.BinarySearch(_txIds, txId) >= 0;
    }

    public int CountBelow(long upperExclusive)
    {
        if (_txIds.Length == 0 || upperExclusive <= _txIds[0])
        {
            return 0;
        }

        if (upperExclusive > _txIds[^1])
        {
            return _txIds.Length;
        }

        int index = Array.BinarySearch(_txIds, upperExclusive);
        return index >= 0 ? index : ~index;
    }

    public int CountAtOrAbove(long lowerInclusive)
    {
        return _txIds.Length - CountBelow(lowerInclusive);
    }

    public void CopyTo(Span<long> destination)
    {
        if (destination.Length < _txIds.Length)
        {
            throw new ArgumentException("Destination span is smaller than snapshot length.", nameof(destination));
        }

        _txIds.AsSpan().CopyTo(destination);
    }

    public ReadOnlySpan<long> AsReadOnlySpan()
    {
        return _txIds.AsSpan();
    }

    public long[] ToArray()
    {
        if (_txIds.Length == 0)
        {
            return Array.Empty<long>();
        }

        var copy = new long[_txIds.Length];
        Array.Copy(_txIds, copy, _txIds.Length);
        return copy;
    }

    public ActiveTxSnapshotArray Intersect(ActiveTxSnapshotArray other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (_txIds.Length == 0 || other._txIds.Length == 0)
        {
            return Empty;
        }

        var result = new List<long>(Math.Min(_txIds.Length, other._txIds.Length));
        int i = 0;
        int j = 0;
        while (i < _txIds.Length && j < other._txIds.Length)
        {
            long left = _txIds[i];
            long right = other._txIds[j];
            if (left == right)
            {
                result.Add(left);
                i++;
                j++;
            }
            else if (left < right)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return result.Count == 0 ? Empty : new ActiveTxSnapshotArray(result.ToArray(), true);
    }

    public ActiveTxSnapshotArray Except(ActiveTxSnapshotArray other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (_txIds.Length == 0)
        {
            return Empty;
        }

        if (other._txIds.Length == 0)
        {
            return this;
        }

        var result = new List<long>(_txIds.Length);
        int i = 0;
        int j = 0;
        while (i < _txIds.Length && j < other._txIds.Length)
        {
            long left = _txIds[i];
            long right = other._txIds[j];
            if (left == right)
            {
                i++;
                j++;
            }
            else if (left < right)
            {
                result.Add(left);
                i++;
            }
            else
            {
                j++;
            }
        }

        while (i < _txIds.Length)
        {
            result.Add(_txIds[i++]);
        }

        return result.Count == 0 ? Empty : new ActiveTxSnapshotArray(result.ToArray(), true);
    }

    public ActiveTxSnapshotArray Union(ActiveTxSnapshotArray other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (_txIds.Length == 0)
        {
            return other;
        }

        if (other._txIds.Length == 0)
        {
            return this;
        }

        var result = new List<long>(_txIds.Length + other._txIds.Length);
        int i = 0;
        int j = 0;
        while (i < _txIds.Length && j < other._txIds.Length)
        {
            long left = _txIds[i];
            long right = other._txIds[j];
            if (left == right)
            {
                result.Add(left);
                i++;
                j++;
            }
            else if (left < right)
            {
                result.Add(left);
                i++;
            }
            else
            {
                result.Add(right);
                j++;
            }
        }

        while (i < _txIds.Length)
        {
            result.Add(_txIds[i++]);
        }

        while (j < other._txIds.Length)
        {
            result.Add(other._txIds[j++]);
        }

        return new ActiveTxSnapshotArray(result.ToArray(), true);
    }

    public bool Equals(ActiveTxSnapshotArray? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || _txIds.Length != other._txIds.Length)
        {
            return false;
        }

        return _txIds.AsSpan().SequenceEqual(other._txIds.AsSpan());
    }

    public override bool Equals(object? obj)
    {
        return obj is ActiveTxSnapshotArray other && Equals(other);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        for (int i = 0; i < _txIds.Length; i++)
        {
            hash.Add(_txIds[i]);
        }

        return hash.ToHashCode();
    }

    public override string ToString()
    {
        return $"[{string.Join(",", _txIds)}]";
    }
}
