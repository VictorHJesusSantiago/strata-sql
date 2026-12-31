using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Strata.Core.Internals.HashTables;

public sealed class SwissTableProbeLite<TKey, TValue> where TKey : notnull
{
    public const int GroupSize = 8;
    private const byte EmptyCtrl = 0x80;
    private const byte DeletedCtrl = 0xFE;
    private const ulong Repeat01 = 0x0101_0101_0101_0101UL;
    private const ulong Repeat80 = 0x8080_8080_8080_8080UL;

    private struct Entry
    {
        public TKey Key;
        public TValue Value;
    }

    private ulong[] _controlGroups;
    private Entry[] _entries;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly double _maxLoadFactor;
    private int _groupMask;
    private int _count;
    private int _tombstoneCount;
    private int _growthLeft;

    public SwissTableProbeLite(
        int initialCapacity = 16,
        double maxLoadFactor = 0.875,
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

        int capacity = NormalizeCapacity(initialCapacity);
        int groupCount = capacity / GroupSize;
        _controlGroups = new ulong[groupCount];
        Array.Fill(_controlGroups, Repeat80);
        _entries = new Entry[capacity];
        _groupMask = groupCount - 1;
        _maxLoadFactor = maxLoadFactor;
        _growthLeft = ComputeMaxLoad(capacity);
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    public int Count => _count;
    public int Capacity => _entries.Length;
    public int GroupCount => _controlGroups.Length;
    public int TombstoneCount => _tombstoneCount;
    public int GrowthLeft => _growthLeft;

    public bool ContainsKey(TKey key) => TryGetValue(key, out _);

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        ulong hash = ComputeHash(key);
        byte h2 = ExtractH2(hash);
        int groupIndex = (int)((hash >> 7) & (uint)_groupMask);

        while (true)
        {
            ulong ctrl = _controlGroups[groupIndex];
            uint matchMask = MatchByte(ctrl, h2);
            while (matchMask != 0)
            {
                int lane = BitOperations.TrailingZeroCount(matchMask);
                int slotIndex = (groupIndex * GroupSize) + lane;
                if (_comparer.Equals(_entries[slotIndex].Key, key))
                {
                    value = _entries[slotIndex].Value;
                    return true;
                }

                matchMask &= matchMask - 1;
            }

            if (MatchByte(ctrl, EmptyCtrl) != 0)
            {
                value = default;
                return false;
            }

            groupIndex = (groupIndex + 1) & _groupMask;
        }
    }

    public bool Insert(TKey key, TValue value) => InsertInternal(key, value, overwriteExisting: true);

    public bool TryAdd(TKey key, TValue value) => InsertInternal(key, value, overwriteExisting: false);

    public bool Remove(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        ulong hash = ComputeHash(key);
        byte h2 = ExtractH2(hash);
        int groupIndex = (int)((hash >> 7) & (uint)_groupMask);

        while (true)
        {
            ulong ctrl = _controlGroups[groupIndex];
            uint matchMask = MatchByte(ctrl, h2);
            while (matchMask != 0)
            {
                int lane = BitOperations.TrailingZeroCount(matchMask);
                int slotIndex = (groupIndex * GroupSize) + lane;
                if (_comparer.Equals(_entries[slotIndex].Key, key))
                {
                    bool hasEmptyInGroup = MatchByte(ctrl, EmptyCtrl) != 0;
                    SetControlByte(groupIndex, lane, hasEmptyInGroup ? EmptyCtrl : DeletedCtrl);
                    _entries[slotIndex] = default;
                    _count--;
                    if (hasEmptyInGroup)
                    {
                        _growthLeft++;
                    }
                    else
                    {
                        _tombstoneCount++;
                    }

                    return true;
                }

                matchMask &= matchMask - 1;
            }

            if (MatchByte(ctrl, EmptyCtrl) != 0)
            {
                return false;
            }

            groupIndex = (groupIndex + 1) & _groupMask;
        }
    }

    public void Clear()
    {
        Array.Fill(_controlGroups, Repeat80);
        Array.Clear(_entries, 0, _entries.Length);
        _count = 0;
        _tombstoneCount = 0;
        _growthLeft = ComputeMaxLoad(_entries.Length);
    }

    public IEnumerable<KeyValuePair<TKey, TValue>> GetEntries()
    {
        for (int g = 0; g < _controlGroups.Length; g++)
        {
            ulong ctrl = _controlGroups[g];
            for (int lane = 0; lane < GroupSize; lane++)
            {
                byte tag = (byte)(ctrl >> (lane * 8));
                if ((tag & 0x80) == 0)
                {
                    int slotIndex = (g * GroupSize) + lane;
                    yield return new KeyValuePair<TKey, TValue>(_entries[slotIndex].Key, _entries[slotIndex].Value);
                }
            }
        }
    }

    private bool InsertInternal(TKey key, TValue value, bool overwriteExisting)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (_growthLeft == 0)
        {
            int maxLoad = ComputeMaxLoad(_entries.Length);
            int targetCapacity = _count > maxLoad / 2 ? _entries.Length * 2 : _entries.Length;
            Rehash(targetCapacity);
        }

        ulong hash = ComputeHash(key);
        byte h2 = ExtractH2(hash);
        int groupIndex = (int)((hash >> 7) & (uint)_groupMask);
        int firstDeletedGroup = -1;
        int firstDeletedLane = -1;

        while (true)
        {
            ulong ctrl = _controlGroups[groupIndex];
            uint matchMask = MatchByte(ctrl, h2);
            while (matchMask != 0)
            {
                int lane = BitOperations.TrailingZeroCount(matchMask);
                int slotIndex = (groupIndex * GroupSize) + lane;
                if (_comparer.Equals(_entries[slotIndex].Key, key))
                {
                    if (overwriteExisting)
                    {
                        _entries[slotIndex].Value = value;
                    }

                    return false;
                }

                matchMask &= matchMask - 1;
            }

            if (firstDeletedGroup < 0)
            {
                uint deletedMask = MatchByte(ctrl, DeletedCtrl);
                if (deletedMask != 0)
                {
                    firstDeletedGroup = groupIndex;
                    firstDeletedLane = BitOperations.TrailingZeroCount(deletedMask);
                }
            }

            uint emptyMask = MatchByte(ctrl, EmptyCtrl);
            if (emptyMask != 0)
            {
                int targetGroup;
                int targetLane;
                if (firstDeletedGroup >= 0)
                {
                    targetGroup = firstDeletedGroup;
                    targetLane = firstDeletedLane;
                    _tombstoneCount--;
                }
                else
                {
                    targetGroup = groupIndex;
                    targetLane = BitOperations.TrailingZeroCount(emptyMask);
                    _growthLeft--;
                }

                int targetSlot = (targetGroup * GroupSize) + targetLane;
                SetControlByte(targetGroup, targetLane, h2);
                _entries[targetSlot] = new Entry { Key = key, Value = value };
                _count++;
                return true;
            }

            groupIndex = (groupIndex + 1) & _groupMask;
        }
    }

    public void Rehash(int newCapacity)
    {
        if (newCapacity < _count)
        {
            throw new ArgumentOutOfRangeException(nameof(newCapacity), "New capacity cannot be smaller than Count.");
        }

        int normalized = NormalizeCapacity(Math.Max(GroupSize, newCapacity));
        ulong[] oldControls = _controlGroups;
        Entry[] oldEntries = _entries;

        int newGroups = normalized / GroupSize;
        _controlGroups = new ulong[newGroups];
        Array.Fill(_controlGroups, Repeat80);
        _entries = new Entry[normalized];
        _groupMask = newGroups - 1;
        _count = 0;
        _tombstoneCount = 0;
        _growthLeft = ComputeMaxLoad(normalized);

        for (int g = 0; g < oldControls.Length; g++)
        {
            ulong ctrl = oldControls[g];
            for (int lane = 0; lane < GroupSize; lane++)
            {
                byte tag = (byte)(ctrl >> (lane * 8));
                if ((tag & 0x80) == 0)
                {
                    Entry e = oldEntries[(g * GroupSize) + lane];
                    InsertInternal(e.Key, e.Value, overwriteExisting: true);
                }
            }
        }
    }

    private void SetControlByte(int groupIndex, int lane, byte value)
    {
        int shift = lane * 8;
        ulong clearMask = ~(0xFFUL << shift);
        _controlGroups[groupIndex] = (_controlGroups[groupIndex] & clearMask) | ((ulong)value << shift);
    }

    private static uint MatchByte(ulong group, byte needle)
    {
        ulong pattern = needle * Repeat01;
        ulong xored = group ^ pattern;
        ulong hasZero = (xored - Repeat01) & ~xored & Repeat80;
        uint mask = 0;
        for (int lane = 0; lane < GroupSize; lane++)
        {
            if (((hasZero >> (lane * 8)) & 0x80UL) != 0)
            {
                mask |= 1u << lane;
            }
        }

        return mask;
    }

    private int ComputeMaxLoad(int capacity) => Math.Max(1, (int)(capacity * _maxLoadFactor));

    private static byte ExtractH2(ulong hash) => (byte)(hash & 0x7FUL);

    private ulong ComputeHash(TKey key)
    {
        ulong h = (uint)_comparer.GetHashCode(key);
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return h;
    }

    private static int NormalizeCapacity(int requested)
    {
        int groups = 1;
        int minGroups = (requested + GroupSize - 1) / GroupSize;
        while (groups < minGroups && groups < (1 << 26))
        {
            groups <<= 1;
        }

        return groups * GroupSize;
    }
}
