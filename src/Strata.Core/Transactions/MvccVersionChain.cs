using System;
using System.Collections.Generic;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Transactions;

public sealed record MvccVersion(
    long Key,
    long Xmin,
    long? Xmax,
    DbValue[] Payload);

/// <summary>
/// Cadeia de versões multiversão (MVCC) por chave para isolamento Snapshot:
/// cada transação enxerga apenas versões confirmadas antes de seu início ou suas próprias escritas.
/// </summary>
public sealed class MvccVersionChain
{
    private readonly Dictionary<long, List<MvccVersion>> _versionsByKey = new();
    private readonly HashSet<long> _committedTxIds = new();
    private readonly HashSet<long> _abortedTxIds = new();

    public void MarkCommitted(long txId)
    {
        _abortedTxIds.Remove(txId);
        _committedTxIds.Add(txId);
    }

    public void MarkAborted(long txId)
    {
        _committedTxIds.Remove(txId);
        _abortedTxIds.Add(txId);
    }

    public void InsertVersion(long key, long creatorTxId, DbValue[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!_versionsByKey.TryGetValue(key, out List<MvccVersion>? chain))
        {
            chain = new List<MvccVersion>();
            _versionsByKey[key] = chain;
        }
        chain.Add(new MvccVersion(key, creatorTxId, null, row));
    }

    public bool DeleteLatestVisible(long key, long deletingTxId)
    {
        if (!_versionsByKey.TryGetValue(key, out List<MvccVersion>? chain))
        {
            return false;
        }

        for (int i = chain.Count - 1; i >= 0; i--)
        {
            MvccVersion v = chain[i];
            if (IsVisibleTo(v, deletingTxId))
            {
                if (v.Xmax.HasValue && v.Xmax.Value != deletingTxId && !_abortedTxIds.Contains(v.Xmax.Value))
                {
                    throw new StrataStorageException("ST1402", $"Conflito de escrita-escrita MVCC na chave {key}.");
                }
                chain[i] = v with { Xmax = deletingTxId };
                return true;
            }
        }
        return false;
    }

    public DbValue[]? ReadVisible(long key, long readerTxId)
    {
        if (!_versionsByKey.TryGetValue(key, out List<MvccVersion>? chain))
        {
            return null;
        }
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            if (IsVisibleTo(chain[i], readerTxId))
            {
                return chain[i].Payload;
            }
        }
        return null;
    }

    public int VacuumDeadVersions(long oldestActiveTxId)
    {
        int removed = 0;
        foreach (List<MvccVersion> chain in _versionsByKey.Values)
        {
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                MvccVersion v = chain[i];
                bool abortedCreator = _abortedTxIds.Contains(v.Xmin);
                bool deadDeleted = v.Xmax.HasValue && _committedTxIds.Contains(v.Xmax.Value) && v.Xmax.Value < oldestActiveTxId;
                if (abortedCreator || deadDeleted)
                {
                    chain.RemoveAt(i);
                    removed += 1;
                }
            }
        }
        return removed;
    }

    private bool IsVisibleTo(MvccVersion v, long readerTxId)
    {
        if (_abortedTxIds.Contains(v.Xmin))
        {
            return false;
        }
        bool createdVisible = v.Xmin == readerTxId || (_committedTxIds.Contains(v.Xmin) && v.Xmin < readerTxId);
        if (!createdVisible)
        {
            return false;
        }
        if (!v.Xmax.HasValue)
        {
            return true;
        }
        if (_abortedTxIds.Contains(v.Xmax.Value))
        {
            return true;
        }
        if (v.Xmax.Value == readerTxId)
        {
            return false;
        }
        return !(_committedTxIds.Contains(v.Xmax.Value) && v.Xmax.Value < readerTxId);
    }
}
