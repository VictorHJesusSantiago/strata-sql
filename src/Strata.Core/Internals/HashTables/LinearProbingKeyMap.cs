using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Internals.HashTables;

public sealed class LinearProbingKeyMap<TKey, TValue> where TKey : notnull
{
    private const byte StateEmpty = 0;
    private const byte StateOccupied = 1;
    private const byte StateTombstone = 2;

    private struct Slot
    {
        public TKey Key;
        public TValue Value;
        public int Hash;
        public byte State;
    }

    private Slot[] _slots;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly double _maxLoadFactor;
    private int _mask;
    private int _count;
    private int _tombstoneCount;
    private int _rehashCount;
    private long _totalProbes;
    private long _lookupCount;

    public LinearProbingKeyMap(
        int initialCapacity = 16,
        double maxLoadFactor = 0.70,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (initialCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialCapacity), "Initial capacity must be positive.");
        }

        if (maxLoadFactor <= 0.1 || maxLoadFactor > 0.90 || double.IsNaN(maxLoadFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(maxLoadFactor), "Max load factor must be in (0.1, 0.90].");
        }

        int capacity = NextPowerOfTwo(initialCapacity);
        _slots = new Slot[capacity];
        _mask = capacity - 1;
        _maxLoadFactor = maxLoadFactor;
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    public int Count => _count;
    public int Capacity => _slots.Length;
    public int TombstoneCount => _tombstoneCount;
    public int RehashCount => _rehashCount;
    public long TotalProbes => _totalProbes;
    public long LookupCount => _lookupCount;
    public double AverageProbesPerLookup => _lookupCount == 0 ? 0.0 : (double)_totalProbes / _lookupCount;

    public bool ContainsKey(TKey key) => TryGetValue(key, out _);

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        int hash = ComputeHash(key);
        int index = hash & _mask;
        _lookupCount++;

        while (true)
        {
            _totalProbes++;
            ref Slot slot = ref _slots[index];
            if (slot.State == StateEmpty)
            {
                value = default;
                return false;
            }

            if (slot.State == StateOccupied && slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                value = slot.Value;
                return true;
            }

            index = (index + 1) & _mask;
        }
    }

    public TValue? Put(TKey key, TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        EnsureCapacityForInsert();
        int hash = ComputeHash(key);
        int index = hash & _mask;
        int firstTombstone = -1;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (slot.State == StateEmpty)
            {
                int target = firstTombstone >= 0 ? firstTombstone : index;
                if (firstTombstone >= 0)
                {
                    _tombstoneCount--;
                }

                _slots[target] = new Slot { Key = key, Value = value, Hash = hash, State = StateOccupied };
                _count++;
                return default;
            }

            if (slot.State == StateOccupied && slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                TValue previous = slot.Value;
                slot.Value = value;
                return previous;
            }

            if (slot.State == StateTombstone && firstTombstone < 0)
            {
                firstTombstone = index;
            }

            index = (index + 1) & _mask;
        }
    }

    public bool TryAdd(TKey key, TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        EnsureCapacityForInsert();
        int hash = ComputeHash(key);
        int index = hash & _mask;
        int firstTombstone = -1;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (slot.State == StateEmpty)
            {
                int target = firstTombstone >= 0 ? firstTombstone : index;
                if (firstTombstone >= 0)
                {
                    _tombstoneCount--;
                }

                _slots[target] = new Slot { Key = key, Value = value, Hash = hash, State = StateOccupied };
                _count++;
                return true;
            }

            if (slot.State == StateOccupied && slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                return false;
            }

            if (slot.State == StateTombstone && firstTombstone < 0)
            {
                firstTombstone = index;
            }

            index = (index + 1) & _mask;
        }
    }

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (valueFactory is null)
        {
            throw new ArgumentNullException(nameof(valueFactory));
        }

        if (TryGetValue(key, out TValue? existing))
        {
            return existing;
        }

        TValue created = valueFactory(key);
        Put(key, created);
        return created;
    }

    public bool Remove(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        int hash = ComputeHash(key);
        int index = hash & _mask;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (slot.State == StateEmpty)
            {
                return false;
            }

            if (slot.State == StateOccupied && slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                slot = new Slot { State = StateTombstone };
                _count--;
                _tombstoneCount++;
                return true;
            }

            index = (index + 1) & _mask;
        }
    }

    public void Clear()
    {
        Array.Clear(_slots, 0, _slots.Length);
        _count = 0;
        _tombstoneCount = 0;
    }

    public void ResetStats()
    {
        _totalProbes = 0;
        _lookupCount = 0;
    }

    public void TrimExcess()
    {
        int needed = Math.Max(8, (int)Math.Ceiling(_count / _maxLoadFactor));
        int target = NextPowerOfTwo(needed);
        if (target < _slots.Length || _tombstoneCount > 0)
        {
            Rehash(target);
        }
    }

    public IEnumerable<KeyValuePair<TKey, TValue>> GetAllEntries()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == StateOccupied)
            {
                yield return new KeyValuePair<TKey, TValue>(_slots[i].Key, _slots[i].Value);
            }
        }
    }

    private void EnsureCapacityForInsert()
    {
        int threshold = Math.Max(1, (int)(_slots.Length * _maxLoadFactor));
        if (_count + _tombstoneCount + 1 <= threshold)
        {
            return;
        }

        int newCapacity = _count > threshold / 2 ? _slots.Length * 2 : _slots.Length;
        Rehash(newCapacity);
    }

    private void Rehash(int newCapacity)
    {
        Slot[] oldSlots = _slots;
        _slots = new Slot[newCapacity];
        _mask = newCapacity - 1;
        _count = 0;
        _tombstoneCount = 0;
        _rehashCount++;

        for (int i = 0; i < oldSlots.Length; i++)
        {
            if (oldSlots[i].State != StateOccupied)
            {
                continue;
            }

            int index = oldSlots[i].Hash & _mask;
            while (_slots[index].State == StateOccupied)
            {
                index = (index + 1) & _mask;
            }

            _slots[index] = oldSlots[i];
            _count++;
        }
    }

    private int ComputeHash(TKey key)
    {
        int h = _comparer.GetHashCode(key);
        return h ^ (h >>> 16);
    }

    private static int NextPowerOfTwo(int value)
    {
        int result = 4;
        while (result < value && result < (1 << 30))
        {
            result <<= 1;
        }

        return result;
    }
}
