using System;
using System.Collections.Generic;

namespace Strata.Core.Internals.Arenas;

public sealed class StringInterningTable
{
    private const double LoadFactor = 0.7;

    private readonly StringComparison _comparison;
    private readonly int? _maxEntries;
    private int[] _buckets;
    private Entry[] _entries;
    private int _count;
    private long _hits;
    private long _misses;

    private struct Entry
    {
        public string Value;
        public int HashCode;
        public int Next;
        public int HitCount;
    }

    public StringInterningTable(
        int initialCapacity = 64,
        StringComparison comparison = StringComparison.Ordinal,
        int? maxEntries = null)
    {
        if (initialCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialCapacity), "Initial capacity must be positive.");
        }

        if (maxEntries.HasValue && maxEntries.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries must be positive.");
        }

        if (comparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Only Ordinal and OrdinalIgnoreCase comparisons are supported.",
                nameof(comparison));
        }

        _comparison = comparison;
        _maxEntries = maxEntries;

        int bucketCount = RoundUpToPowerOfTwo(initialCapacity);
        _buckets = new int[bucketCount];
        Array.Fill(_buckets, -1);
        _entries = new Entry[bucketCount];
    }

    public int Count => _count;

    public int Capacity => _buckets.Length;

    public int? MaxEntries => _maxEntries;

    public StringComparison Comparison => _comparison;

    public long Hits => _hits;

    public long Misses => _misses;

    public double HitRate
    {
        get
        {
            long total = _hits + _misses;
            return total == 0 ? 0.0 : (double)_hits / total;
        }
    }

    public string Intern(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return InternWithId(value, out _);
    }

    public string Intern(ReadOnlySpan<char> value)
    {
        return InternWithId(value, out _);
    }

    public string InternWithId(string value, out int id)
    {
        ArgumentNullException.ThrowIfNull(value);
        return InternCore(value.AsSpan(), value, out id);
    }

    public string InternWithId(ReadOnlySpan<char> value, out int id)
    {
        return InternCore(value, materialized: null, out id);
    }

    public bool TryIntern(ReadOnlySpan<char> value, out string interned, out int id)
    {
        int hash = ComputeHash(value);
        int bucketIndex = hash & (_buckets.Length - 1);

        int existingId = FindEntry(value, hash, bucketIndex);
        if (existingId >= 0)
        {
            _entries[existingId].HitCount++;
            _hits++;
            id = existingId;
            interned = _entries[existingId].Value;
            return true;
        }

        if (_maxEntries.HasValue && _count >= _maxEntries.Value)
        {
            interned = string.Empty;
            id = -1;
            return false;
        }

        interned = InsertEntry(value.ToString(), hash, bucketIndex, out id);
        return true;
    }

    public bool TryGetId(string value, out int id)
    {
        ArgumentNullException.ThrowIfNull(value);
        return TryGetId(value.AsSpan(), out id);
    }

    public bool TryGetId(ReadOnlySpan<char> value, out int id)
    {
        int hash = ComputeHash(value);
        int bucketIndex = hash & (_buckets.Length - 1);
        id = FindEntry(value, hash, bucketIndex);
        return id >= 0;
    }

    public bool Contains(string value)
    {
        return TryGetId(value, out _);
    }

    public bool Contains(ReadOnlySpan<char> value)
    {
        return TryGetId(value, out _);
    }

    public string GetById(int id)
    {
        if (id < 0 || id >= _count)
        {
            throw new ArgumentOutOfRangeException(nameof(id), $"Interned string id {id} is out of range [0, {_count}).");
        }

        return _entries[id].Value;
    }

    public IReadOnlyList<KeyValuePair<string, int>> GetMostFrequent(int topK)
    {
        if (topK < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK cannot be negative.");
        }

        if (topK == 0 || _count == 0)
        {
            return Array.Empty<KeyValuePair<string, int>>();
        }

        var snapshot = new List<KeyValuePair<string, int>>(_count);
        for (int i = 0; i < _count; i++)
        {
            snapshot.Add(new KeyValuePair<string, int>(_entries[i].Value, _entries[i].HitCount));
        }

        snapshot.Sort(static (left, right) =>
        {
            int byCount = right.Value.CompareTo(left.Value);
            return byCount != 0 ? byCount : string.CompareOrdinal(left.Key, right.Key);
        });

        int take = Math.Min(topK, snapshot.Count);
        if (take < snapshot.Count)
        {
            snapshot.RemoveRange(take, snapshot.Count - take);
        }

        return snapshot;
    }

    public void Clear()
    {
        Array.Fill(_buckets, -1);
        if (_count > 0)
        {
            Array.Clear(_entries, 0, _count);
        }

        _count = 0;
        _hits = 0;
        _misses = 0;
    }

    private string InternCore(ReadOnlySpan<char> span, string? materialized, out int id)
    {
        int hash = ComputeHash(span);
        int bucketIndex = hash & (_buckets.Length - 1);

        int existingId = FindEntry(span, hash, bucketIndex);
        if (existingId >= 0)
        {
            _entries[existingId].HitCount++;
            _hits++;
            id = existingId;
            return _entries[existingId].Value;
        }

        if (_maxEntries.HasValue && _count >= _maxEntries.Value)
        {
            throw new InvalidOperationException($"String interning table reached its limit of {_maxEntries.Value} entries.");
        }

        string value = materialized ?? span.ToString();
        return InsertEntry(value, hash, bucketIndex, out id);
    }

    private string InsertEntry(string value, int hash, int bucketIndex, out int id)
    {
        if (_count >= (int)(_buckets.Length * LoadFactor))
        {
            Resize(_buckets.Length * 2);
            bucketIndex = hash & (_buckets.Length - 1);
        }

        id = _count++;
        _entries[id] = new Entry
        {
            Value = value,
            HashCode = hash,
            Next = _buckets[bucketIndex],
            HitCount = 1,
        };
        _buckets[bucketIndex] = id;
        _misses++;
        return value;
    }

    private int FindEntry(ReadOnlySpan<char> span, int hash, int bucketIndex)
    {
        int index = _buckets[bucketIndex];
        while (index >= 0)
        {
            ref readonly Entry entry = ref _entries[index];
            if (entry.HashCode == hash && MemoryExtensions.Equals(span, entry.Value.AsSpan(), _comparison))
            {
                return index;
            }

            index = entry.Next;
        }

        return -1;
    }

    private void Resize(int newSize)
    {
        int[] newBuckets = new int[newSize];
        Array.Fill(newBuckets, -1);

        var newEntries = new Entry[newSize];
        Array.Copy(_entries, newEntries, _count);

        int mask = newSize - 1;
        for (int i = 0; i < _count; i++)
        {
            int bucketIndex = newEntries[i].HashCode & mask;
            newEntries[i].Next = newBuckets[bucketIndex];
            newBuckets[bucketIndex] = i;
        }

        _buckets = newBuckets;
        _entries = newEntries;
    }

    private int ComputeHash(ReadOnlySpan<char> value)
    {
        return string.GetHashCode(value, _comparison) & 0x7FFFFFFF;
    }

    private static int RoundUpToPowerOfTwo(int value)
    {
        int result = 1;
        while (result < value)
        {
            result <<= 1;
        }

        return result;
    }
}
