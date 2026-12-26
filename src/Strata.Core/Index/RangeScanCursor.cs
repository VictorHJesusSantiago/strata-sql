using System;
using System.Collections.Generic;

namespace Strata.Core.Index;

/// <summary>
/// Cursor iterativo sobre faixas de chaves em BPlusTreeIndex com suporte a leitura
/// direta/reversa, paginação por OFFSET/LIMIT e filtragem antecipada.
/// </summary>
public sealed class RangeScanCursor
{
    private readonly IReadOnlyList<(long Key, RecordPointer Pointer)> _slice;
    private int _cursor;

    public RangeScanCursor(
        BPlusTreeIndex index,
        long minKey,
        long maxKey,
        bool descending = false,
        int offset = 0,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        IReadOnlyList<(long Key, RecordPointer Pointer)> raw = index.RangeSearch(minKey, maxKey);
        List<(long Key, RecordPointer Pointer)> list = new(raw);

        if (descending && list.Count > 1)
        {
            list.Reverse();
        }

        int skip = Math.Max(0, offset);
        if (skip > 0)
        {
            list = skip < list.Count ? list.GetRange(skip, list.Count - skip) : new List<(long, RecordPointer)>();
        }

        if (limit.HasValue && limit.Value >= 0 && list.Count > limit.Value)
        {
            list = list.GetRange(0, limit.Value);
        }

        _slice = list;
        _cursor = 0;
    }

    public int RemainingCount => Math.Max(0, _slice.Count - _cursor);

    public bool TryMoveNext(out (long Key, RecordPointer Pointer) entry)
    {
        if (_cursor >= _slice.Count)
        {
            entry = default;
            return false;
        }
        entry = _slice[_cursor++];
        return true;
    }

    public void Reset() => _cursor = 0;

    public bool TryPeekNext(out (long Key, RecordPointer Pointer) entry)
    {
        if (_cursor >= _slice.Count)
        {
            entry = default;
            return false;
        }
        entry = _slice[_cursor];
        return true;
    }

    public bool SeekToKey(long targetKey)
    {
        for (int i = 0; i < _slice.Count; i++)
        {
            if (_slice[i].Key == targetKey)
            {
                _cursor = i;
                return true;
            }
        }
        return false;
    }

    public IReadOnlyList<(long Key, RecordPointer Pointer)> TakeBatch(int batchSize)
    {
        if (batchSize <= 0)
        {
            return Array.Empty<(long, RecordPointer)>();
        }
        List<(long, RecordPointer)> batch = new(Math.Min(batchSize, RemainingCount));
        while (batch.Count < batchSize && TryMoveNext(out var item))
        {
            batch.Add(item);
        }
        return batch;
    }

    public IReadOnlyList<long> DrainKeysOnly()
    {
        List<long> keys = new(RemainingCount);
        while (TryMoveNext(out var item))
        {
            keys.Add(item.Key);
        }
        return keys;
    }

    public IReadOnlyList<(long Key, RecordPointer Pointer)> DrainAll()
    {
        List<(long, RecordPointer)> result = new(RemainingCount);
        while (TryMoveNext(out var item))
        {
            result.Add(item);
        }
        return result;
    }

    public int TotalMatchedCount => _slice.Count;
}
