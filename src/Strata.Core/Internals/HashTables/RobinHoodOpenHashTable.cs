using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Internals.HashTables;

public readonly record struct RobinHoodProbeStats(
    int Count,
    int Capacity,
    int MaxProbeDistance,
    double AverageProbeDistance);

public sealed class RobinHoodOpenHashTable<TKey, TValue> where TKey : notnull
{
    private struct Slot
    {
        public TKey Key;
        public TValue Value;
        public uint Hash;
        public int ProbeDistance;
        public bool Occupied;
    }

    private Slot[] _slots;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly double _maxLoadFactor;
    private int _mask;
    private int _count;
    private int _maxCountBeforeResize;
    private int _resizeCount;

    public RobinHoodOpenHashTable(
        int initialCapacity = 16,
        double maxLoadFactor = 0.75,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (initialCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialCapacity), "Initial capacity must be positive.");
        }

        if (maxLoadFactor <= 0.1 || maxLoadFactor > 0.95 || double.IsNaN(maxLoadFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(maxLoadFactor), "Max load factor must be in (0.1, 0.95].");
        }

        int capacity = NextPowerOfTwo(initialCapacity);
        _slots = new Slot[capacity];
        _mask = capacity - 1;
        _maxLoadFactor = maxLoadFactor;
        _maxCountBeforeResize = Math.Max(1, (int)(capacity * _maxLoadFactor));
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    public int Count => _count;
    public int Capacity => _slots.Length;
    public int ResizeCount => _resizeCount;
    public double LoadFactor => (double)_count / _slots.Length;

    public TValue this[TKey key]
    {
        get
        {
            if (!TryGetValue(key, out TValue? value))
            {
                throw new KeyNotFoundException($"Key '{key}' was not found in the Robin Hood hash table.");
            }

            return value;
        }
        set => Set(key, value);
    }

    public bool ContainsKey(TKey key) => TryGetValue(key, out _);

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        uint hash = ComputeHash(key);
        int index = (int)(hash & (uint)_mask);
        int distance = 0;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (!slot.Occupied || distance > slot.ProbeDistance)
            {
                value = default;
                return false;
            }

            if (slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                value = slot.Value;
                return true;
            }

            index = (index + 1) & _mask;
            distance++;
        }
    }

    public bool TryAdd(TKey key, TValue value) => InsertInternal(key, value, overwriteExisting: false);

    public bool Set(TKey key, TValue value) => InsertInternal(key, value, overwriteExisting: true);

    public bool Remove(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        uint hash = ComputeHash(key);
        int index = (int)(hash & (uint)_mask);
        int distance = 0;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (!slot.Occupied || distance > slot.ProbeDistance)
            {
                return false;
            }

            if (slot.Hash == hash && _comparer.Equals(slot.Key, key))
            {
                break;
            }

            index = (index + 1) & _mask;
            distance++;
        }

        int current = index;
        int next = (current + 1) & _mask;

        while (_slots[next].Occupied && _slots[next].ProbeDistance > 0)
        {
            _slots[current] = _slots[next];
            _slots[current].ProbeDistance--;
            current = next;
            next = (current + 1) & _mask;
        }

        _slots[current] = default;
        _count--;
        return true;
    }

    public void Clear()
    {
        Array.Clear(_slots, 0, _slots.Length);
        _count = 0;
    }

    public RobinHoodProbeStats GetProbeStats()
    {
        if (_count == 0)
        {
            return new RobinHoodProbeStats(0, _slots.Length, 0, 0.0);
        }

        int maxPsl = 0;
        long totalPsl = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Occupied)
            {
                continue;
            }

            int psl = _slots[i].ProbeDistance;
            if (psl > maxPsl)
            {
                maxPsl = psl;
            }

            totalPsl += psl;
        }

        return new RobinHoodProbeStats(_count, _slots.Length, maxPsl, (double)totalPsl / _count);
    }

    public IEnumerable<KeyValuePair<TKey, TValue>> EnumerateEntries()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Occupied)
            {
                yield return new KeyValuePair<TKey, TValue>(_slots[i].Key, _slots[i].Value);
            }
        }
    }

    private bool InsertInternal(TKey key, TValue value, bool overwriteExisting)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (_count >= _maxCountBeforeResize && !ContainsKey(key))
        {
            Resize(_slots.Length * 2);
        }

        Slot incoming = new Slot
        {
            Key = key,
            Value = value,
            Hash = ComputeHash(key),
            ProbeDistance = 0,
            Occupied = true
        };

        int index = (int)(incoming.Hash & (uint)_mask);
        bool insertedNew = true;

        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (!slot.Occupied)
            {
                slot = incoming;
                if (insertedNew)
                {
                    _count++;
                }

                return insertedNew;
            }

            if (insertedNew && slot.Hash == incoming.Hash && _comparer.Equals(slot.Key, incoming.Key))
            {
                if (overwriteExisting)
                {
                    slot.Value = incoming.Value;
                }

                return false;
            }

            if (slot.ProbeDistance < incoming.ProbeDistance)
            {
                Slot displaced = slot;
                slot = incoming;
                incoming = displaced;
            }

            index = (index + 1) & _mask;
            incoming.ProbeDistance++;
        }
    }

    private void Resize(int newCapacity)
    {
        Slot[] oldSlots = _slots;
        _slots = new Slot[newCapacity];
        _mask = newCapacity - 1;
        _maxCountBeforeResize = Math.Max(1, (int)(newCapacity * _maxLoadFactor));
        _count = 0;
        _resizeCount++;

        for (int i = 0; i < oldSlots.Length; i++)
        {
            if (oldSlots[i].Occupied)
            {
                ReinsertWithoutCheck(oldSlots[i].Key, oldSlots[i].Value, oldSlots[i].Hash);
            }
        }
    }

    private void ReinsertWithoutCheck(TKey key, TValue value, uint hash)
    {
        Slot incoming = new Slot
        {
            Key = key,
            Value = value,
            Hash = hash,
            ProbeDistance = 0,
            Occupied = true
        };

        int index = (int)(hash & (uint)_mask);
        while (true)
        {
            ref Slot slot = ref _slots[index];
            if (!slot.Occupied)
            {
                slot = incoming;
                _count++;
                return;
            }

            if (slot.ProbeDistance < incoming.ProbeDistance)
            {
                Slot displaced = slot;
                slot = incoming;
                incoming = displaced;
            }

            index = (index + 1) & _mask;
            incoming.ProbeDistance++;
        }
    }

    private uint ComputeHash(TKey key)
    {
        uint h = (uint)_comparer.GetHashCode(key);
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        return h;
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
