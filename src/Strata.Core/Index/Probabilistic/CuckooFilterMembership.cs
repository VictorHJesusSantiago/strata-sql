using System;
using System.Text;

namespace Strata.Core.Index.Probabilistic;

public sealed class CuckooFilterMembership
{
    private const ushort EmptySlot = 0;

    private readonly ushort[] _slots;
    private readonly int _bucketCount;
    private readonly int _bucketMask;
    private readonly int _slotsPerBucket;
    private readonly int _maxKicks;
    private ulong _rngState;
    private int _count;
    private long _kickCount;
    private bool _hasPendingVictim;
    private int _victimBucket;
    private ushort _victimFingerprint;

    public CuckooFilterMembership(
        int minCapacity,
        int slotsPerBucket = 4,
        int maxKicks = 500,
        ulong seed = 0xA5A5F0F012345678UL)
    {
        if (minCapacity < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(minCapacity), "Minimum capacity must be at least 4.");
        }

        if (slotsPerBucket < 1 || slotsPerBucket > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(slotsPerBucket), "Slots per bucket must be between 1 and 16.");
        }

        if (maxKicks < 1 || maxKicks > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKicks), "Max kicks must be between 1 and 10000.");
        }

        int requiredBuckets = (int)Math.Ceiling(minCapacity / (double)slotsPerBucket);
        _bucketCount = NextPowerOfTwo(Math.Max(2, requiredBuckets));
        _bucketMask = _bucketCount - 1;
        _slotsPerBucket = slotsPerBucket;
        _maxKicks = maxKicks;
        _rngState = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        _slots = new ushort[_bucketCount * _slotsPerBucket];
    }

    public int BucketCount => _bucketCount;

    public int SlotsPerBucket => _slotsPerBucket;

    public int TotalSlots => _slots.Length;

    public int Count => _count;

    public long KickCount => _kickCount;

    public bool HasPendingVictim => _hasPendingVictim;

    public double LoadFactor => (double)_count / _slots.Length;

    public bool TryAdd(ReadOnlySpan<byte> key)
    {
        if (_hasPendingVictim)
        {
            return false;
        }

        ushort fingerprint = ComputeFingerprint(key);
        int i1 = ComputePrimaryBucket(key);
        int i2 = ComputeAlternateBucket(i1, fingerprint);

        if (TryInsertIntoBucket(i1, fingerprint) || TryInsertIntoBucket(i2, fingerprint))
        {
            _count++;
            return true;
        }

        int currentBucket = (NextRandom() & 1UL) == 0 ? i1 : i2;
        ushort currentFingerprint = fingerprint;

        for (int kick = 0; kick < _maxKicks; kick++)
        {
            int victimSlot = (int)(NextRandom() % (ulong)_slotsPerBucket);
            int flatIndex = (currentBucket * _slotsPerBucket) + victimSlot;
            ushort evicted = _slots[flatIndex];
            _slots[flatIndex] = currentFingerprint;
            currentFingerprint = evicted;
            currentBucket = ComputeAlternateBucket(currentBucket, currentFingerprint);
            _kickCount++;

            if (TryInsertIntoBucket(currentBucket, currentFingerprint))
            {
                _count++;
                return true;
            }
        }

        _hasPendingVictim = true;
        _victimBucket = currentBucket;
        _victimFingerprint = currentFingerprint;
        _count++;
        return false;
    }

    public bool TryAdd(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TryAdd(Encoding.UTF8.GetBytes(key));
    }

    public void Add(string key)
    {
        if (!TryAdd(key))
        {
            throw new InvalidOperationException("Cuckoo filter is full and could not relocate an entry.");
        }
    }

    public bool MayContain(ReadOnlySpan<byte> key)
    {
        ushort fingerprint = ComputeFingerprint(key);
        int i1 = ComputePrimaryBucket(key);
        int i2 = ComputeAlternateBucket(i1, fingerprint);

        if (BucketContains(i1, fingerprint) || BucketContains(i2, fingerprint))
        {
            return true;
        }

        return _hasPendingVictim
            && _victimFingerprint == fingerprint
            && (_victimBucket == i1 || _victimBucket == i2);
    }

    public bool MayContain(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return MayContain(Encoding.UTF8.GetBytes(key));
    }

    public bool Remove(ReadOnlySpan<byte> key)
    {
        ushort fingerprint = ComputeFingerprint(key);
        int i1 = ComputePrimaryBucket(key);
        int i2 = ComputeAlternateBucket(i1, fingerprint);

        if (TryDeleteFromBucket(i1, fingerprint) || TryDeleteFromBucket(i2, fingerprint))
        {
            _count--;
            TryFlushPendingVictim();
            return true;
        }

        if (_hasPendingVictim
            && _victimFingerprint == fingerprint
            && (_victimBucket == i1 || _victimBucket == i2))
        {
            _hasPendingVictim = false;
            _victimBucket = 0;
            _victimFingerprint = EmptySlot;
            _count--;
            return true;
        }

        return false;
    }

    public bool Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Remove(Encoding.UTF8.GetBytes(key));
    }

    public void Clear()
    {
        Array.Clear(_slots, 0, _slots.Length);
        _count = 0;
        _kickCount = 0;
        _hasPendingVictim = false;
        _victimBucket = 0;
        _victimFingerprint = EmptySlot;
    }

    private void TryFlushPendingVictim()
    {
        if (!_hasPendingVictim)
        {
            return;
        }

        int alt = ComputeAlternateBucket(_victimBucket, _victimFingerprint);
        if (TryInsertIntoBucket(_victimBucket, _victimFingerprint) || TryInsertIntoBucket(alt, _victimFingerprint))
        {
            _hasPendingVictim = false;
            _victimBucket = 0;
            _victimFingerprint = EmptySlot;
        }
    }

    private bool TryInsertIntoBucket(int bucket, ushort fingerprint)
    {
        int start = bucket * _slotsPerBucket;
        int end = start + _slotsPerBucket;
        for (int i = start; i < end; i++)
        {
            if (_slots[i] == EmptySlot)
            {
                _slots[i] = fingerprint;
                return true;
            }
        }

        return false;
    }

    private bool BucketContains(int bucket, ushort fingerprint)
    {
        int start = bucket * _slotsPerBucket;
        int end = start + _slotsPerBucket;
        for (int i = start; i < end; i++)
        {
            if (_slots[i] == fingerprint)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryDeleteFromBucket(int bucket, ushort fingerprint)
    {
        int start = bucket * _slotsPerBucket;
        int end = start + _slotsPerBucket;
        for (int i = start; i < end; i++)
        {
            if (_slots[i] == fingerprint)
            {
                _slots[i] = EmptySlot;
                return true;
            }
        }

        return false;
    }

    private int ComputePrimaryBucket(ReadOnlySpan<byte> key)
    {
        ulong hash = Fnv1a64(key);
        return (int)(hash & (ulong)_bucketMask);
    }

    private int ComputeAlternateBucket(int bucket, ushort fingerprint)
    {
        ulong fpHash = unchecked((ulong)fingerprint * 0x5BD1E9955BD1E995UL);
        fpHash ^= fpHash >> 33;
        return (bucket ^ (int)(fpHash & (ulong)_bucketMask)) & _bucketMask;
    }

    private static ushort ComputeFingerprint(ReadOnlySpan<byte> key)
    {
        ulong hash = Fnv1a64(key);
        hash ^= hash >> 32;
        hash = unchecked(hash * 0xBF58476D1CE4E5B9UL);
        ushort fp = (ushort)(hash >> 48);
        return fp == EmptySlot ? (ushort)1 : fp;
    }

    private static ulong Fnv1a64(ReadOnlySpan<byte> data)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offset;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash = unchecked(hash * prime);
        }

        return hash;
    }

    private ulong NextRandom()
    {
        ulong x = _rngState;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        _rngState = x;
        return x;
    }

    private static int NextPowerOfTwo(int value)
    {
        int power = 1;
        while (power < value)
        {
            power <<= 1;
        }

        return power;
    }
}
