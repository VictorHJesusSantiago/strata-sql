using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Runtime.Memory;

public sealed record SlabClassStats(int SlabSize, int CachedCount, int ActiveCount, long Hits, long Misses);

public sealed record SlabAllocatorSnapshot(
    long TotalCachedBytes,
    long MaxTotalCachedBytes,
    int ActiveOversizedCount,
    long TotalOversizedBytes,
    long TotalRents,
    long TotalReturns,
    IReadOnlyList<SlabClassStats> Classes);

public sealed class SlabLease : IDisposable
{
    private readonly TempBufferSlabAllocator _owner;
    private readonly int _classIndex;
    private byte[]? _buffer;
    private int _released;

    internal SlabLease(TempBufferSlabAllocator owner, byte[] buffer, int classIndex, int requestedLength)
    {
        _owner = owner;
        _buffer = buffer;
        _classIndex = classIndex;
        RequestedLength = requestedLength;
        Capacity = buffer.Length;
    }

    public int RequestedLength { get; }
    public int Capacity { get; }
    public bool IsOversized => _classIndex < 0;
    public bool IsDisposed => Volatile.Read(ref _released) != 0;

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(SlabLease));
    public Span<byte> AsSpan() => Buffer.AsSpan(0, RequestedLength);
    public Memory<byte> AsMemory() => Buffer.AsMemory(0, RequestedLength);

    internal int ClassIndex => _classIndex;
    internal byte[]? DetachBuffer() => Interlocked.Exchange(ref _buffer, null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _owner.ReturnInternal(this);
    }
}

public sealed class TempBufferSlabAllocator
{
    private sealed class SlabBucket
    {
        public SlabBucket(int slabSize) => SlabSize = slabSize;
        public int SlabSize { get; }
        public Stack<byte[]> Free { get; } = new();
        public int ActiveCount { get; set; }
        public long Hits { get; set; }
        public long Misses { get; set; }
    }

    private readonly object _gate = new();
    private readonly SlabBucket[] _buckets;
    private readonly int _minSlabSize;
    private readonly int _maxSlabSize;
    private readonly int _maxCachedPerClass;
    private readonly long _maxTotalCachedBytes;
    private long _totalCachedBytes;
    private int _activeOversizedCount;
    private long _totalOversizedBytes;
    private long _totalRents;
    private long _totalReturns;

    public TempBufferSlabAllocator(
        int minSlabSize = 256,
        int maxSlabSize = 1024 * 1024,
        int maxCachedPerClass = 64,
        long maxTotalCachedBytes = 32L * 1024 * 1024)
    {
        if (!IsPowerOfTwo(minSlabSize))
            throw new ArgumentOutOfRangeException(nameof(minSlabSize), "Min slab size must be a positive power of two.");
        if (!IsPowerOfTwo(maxSlabSize) || maxSlabSize < minSlabSize)
            throw new ArgumentOutOfRangeException(nameof(maxSlabSize), "Max slab size must be a power of two >= min slab size.");
        if (maxCachedPerClass < 0)
            throw new ArgumentOutOfRangeException(nameof(maxCachedPerClass), "Max cached per class cannot be negative.");
        if (maxTotalCachedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxTotalCachedBytes), "Max total cached bytes cannot be negative.");

        _minSlabSize = minSlabSize;
        _maxSlabSize = maxSlabSize;
        _maxCachedPerClass = maxCachedPerClass;
        _maxTotalCachedBytes = maxTotalCachedBytes;

        List<SlabBucket> list = new();
        for (int size = minSlabSize; size <= maxSlabSize; size <<= 1)
        {
            list.Add(new SlabBucket(size));
            if (size == maxSlabSize)
                break;
        }
        _buckets = list.ToArray();
    }

    public int MinSlabSize => _minSlabSize;
    public int MaxSlabSize => _maxSlabSize;
    public long TotalCachedBytes { get { lock (_gate) return _totalCachedBytes; } }

    public SlabLease Rent(int minSizeBytes, bool clearOnRent = false)
    {
        if (minSizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(minSizeBytes), "Requested buffer size must be positive.");

        int classIndex = FindBucketIndex(minSizeBytes);
        byte[] buffer;
        lock (_gate)
        {
            _totalRents++;
            if (classIndex < 0)
            {
                _activeOversizedCount++;
                _totalOversizedBytes += minSizeBytes;
                buffer = new byte[minSizeBytes];
            }
            else
            {
                SlabBucket bucket = _buckets[classIndex];
                bucket.ActiveCount++;
                if (bucket.Free.Count > 0)
                {
                    buffer = bucket.Free.Pop();
                    _totalCachedBytes -= bucket.SlabSize;
                    bucket.Hits++;
                }
                else
                {
                    bucket.Misses++;
                    buffer = new byte[bucket.SlabSize];
                }
            }
        }

        if (clearOnRent)
            Array.Clear(buffer, 0, minSizeBytes);

        return new SlabLease(this, buffer, classIndex, minSizeBytes);
    }

    public void Return(SlabLease lease)
    {
        if (lease is null)
            throw new ArgumentNullException(nameof(lease));
        lease.Dispose();
    }

    internal void ReturnInternal(SlabLease lease)
    {
        byte[]? buffer = lease.DetachBuffer();
        if (buffer is null)
            return;

        lock (_gate)
        {
            _totalReturns++;
            if (lease.ClassIndex < 0)
            {
                if (_activeOversizedCount > 0)
                    _activeOversizedCount--;
                _totalOversizedBytes = Math.Max(0, _totalOversizedBytes - buffer.Length);
                return;
            }

            SlabBucket bucket = _buckets[lease.ClassIndex];
            if (bucket.ActiveCount > 0)
                bucket.ActiveCount--;

            if (bucket.Free.Count < _maxCachedPerClass && _totalCachedBytes + bucket.SlabSize <= _maxTotalCachedBytes)
            {
                bucket.Free.Push(buffer);
                _totalCachedBytes += bucket.SlabSize;
            }
            else if (bucket.Free.Count < _maxCachedPerClass && bucket.SlabSize <= _maxTotalCachedBytes)
            {
                EvictLargestLocked(_totalCachedBytes + bucket.SlabSize - _maxTotalCachedBytes);
                if (_totalCachedBytes + bucket.SlabSize <= _maxTotalCachedBytes)
                {
                    bucket.Free.Push(buffer);
                    _totalCachedBytes += bucket.SlabSize;
                }
            }
        }
    }

    public long ClearCache() => Trim(0);

    public long Trim(long targetTotalCachedBytes)
    {
        if (targetTotalCachedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(targetTotalCachedBytes), "Target bytes cannot be negative.");

        lock (_gate)
        {
            if (_totalCachedBytes <= targetTotalCachedBytes)
                return 0;
            return EvictLargestLocked(_totalCachedBytes - targetTotalCachedBytes);
        }
    }

    public SlabAllocatorSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            SlabClassStats[] stats = new SlabClassStats[_buckets.Length];
            for (int i = 0; i < _buckets.Length; i++)
            {
                SlabBucket b = _buckets[i];
                stats[i] = new SlabClassStats(b.SlabSize, b.Free.Count, b.ActiveCount, b.Hits, b.Misses);
            }

            return new SlabAllocatorSnapshot(
                _totalCachedBytes,
                _maxTotalCachedBytes,
                _activeOversizedCount,
                _totalOversizedBytes,
                _totalRents,
                _totalReturns,
                stats);
        }
    }

    private int FindBucketIndex(int sizeBytes)
    {
        if (sizeBytes > _maxSlabSize)
            return -1;
        for (int i = 0; i < _buckets.Length; i++)
        {
            if (_buckets[i].SlabSize >= sizeBytes)
                return i;
        }
        return -1;
    }

    private long EvictLargestLocked(long bytesToEvict)
    {
        long evicted = 0;
        for (int i = _buckets.Length - 1; i >= 0 && evicted < bytesToEvict; i--)
        {
            SlabBucket bucket = _buckets[i];
            while (bucket.Free.Count > 0 && evicted < bytesToEvict)
            {
                bucket.Free.Pop();
                _totalCachedBytes -= bucket.SlabSize;
                evicted += bucket.SlabSize;
            }
        }
        return evicted;
    }

    private static bool IsPowerOfTwo(int value) => value > 0 && (value & (value - 1)) == 0;
}
