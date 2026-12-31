using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Strata.Core.Internals.Arenas;

public readonly record struct PoolStats(
    long Hits,
    long Misses,
    long Returns,
    long DroppedReturns,
    long OversizedAllocations,
    int RetainedArrays,
    long RetainedElements);

public sealed class PooledArrayRecycler<T> : IDisposable
{
    private readonly int _minBucketSize;
    private readonly int _maxBucketSize;
    private readonly int _maxArraysPerBucket;
    private readonly bool _clearOnReturn;
    private readonly int _minBucketShift;
    private readonly Stack<T[]>[] _buckets;

    private long _hits;
    private long _misses;
    private long _returns;
    private long _droppedReturns;
    private long _oversizedAllocations;
    private int _retainedArrays;
    private long _retainedElements;
    private bool _disposed;

    public PooledArrayRecycler(
        int minBucketSize = 16,
        int maxBucketSize = 1 << 20,
        int maxArraysPerBucket = 16,
        bool clearOnReturn = false)
    {
        if (!IsPowerOfTwo(minBucketSize))
        {
            throw new ArgumentOutOfRangeException(nameof(minBucketSize), "Min bucket size must be a positive power of two.");
        }

        if (!IsPowerOfTwo(maxBucketSize) || maxBucketSize < minBucketSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBucketSize),
                "Max bucket size must be a power of two greater than or equal to min bucket size.");
        }

        if (maxArraysPerBucket <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxArraysPerBucket), "Max arrays per bucket must be positive.");
        }

        _minBucketSize = minBucketSize;
        _maxBucketSize = maxBucketSize;
        _maxArraysPerBucket = maxArraysPerBucket;
        _clearOnReturn = clearOnReturn;
        _minBucketShift = TrailingZeroCount(minBucketSize);

        int maxBucketShift = TrailingZeroCount(maxBucketSize);
        int bucketCount = (maxBucketShift - _minBucketShift) + 1;
        _buckets = new Stack<T[]>[bucketCount];
        for (int i = 0; i < bucketCount; i++)
        {
            _buckets[i] = new Stack<T[]>(Math.Min(maxArraysPerBucket, 8));
        }
    }

    public int MinBucketSize => _minBucketSize;

    public int MaxBucketSize => _maxBucketSize;

    public int MaxArraysPerBucket => _maxArraysPerBucket;

    public int BucketCount => _buckets.Length;

    public bool IsDisposed => _disposed;

    public T[] Rent(int minimumLength)
    {
        ThrowIfDisposed();

        if (minimumLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumLength), "Minimum length cannot be negative.");
        }

        if (minimumLength == 0)
        {
            return Array.Empty<T>();
        }

        if (minimumLength > _maxBucketSize)
        {
            _oversizedAllocations++;
            return new T[minimumLength];
        }

        int bucketSize = RoundUpBucketSize(minimumLength);
        int bucketIndex = GetBucketIndex(bucketSize);
        Stack<T[]> bucket = _buckets[bucketIndex];

        if (bucket.Count > 0)
        {
            T[] recycled = bucket.Pop();
            _retainedArrays--;
            _retainedElements -= recycled.Length;
            _hits++;
            return recycled;
        }

        _misses++;
        return new T[bucketSize];
    }

    public Lease RentScoped(int minimumLength)
    {
        T[] array = Rent(minimumLength);
        return new Lease(this, array, minimumLength);
    }

    public void Return(T[] array, bool? clearArray = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(array);

        if (array.Length == 0)
        {
            return;
        }

        if (array.Length < _minBucketSize || array.Length > _maxBucketSize || !IsPowerOfTwo(array.Length))
        {
            _droppedReturns++;
            return;
        }

        int bucketIndex = GetBucketIndex(array.Length);
        Stack<T[]> bucket = _buckets[bucketIndex];

        if (bucket.Count >= _maxArraysPerBucket)
        {
            _droppedReturns++;
            return;
        }

        bool shouldClear = clearArray ?? _clearOnReturn;
        if (shouldClear || RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(array, 0, array.Length);
        }

        bucket.Push(array);
        _retainedArrays++;
        _retainedElements += array.Length;
        _returns++;
    }

    public int Trim(int maxRetainedPerBucket)
    {
        ThrowIfDisposed();

        if (maxRetainedPerBucket < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedPerBucket), "Max retained per bucket cannot be negative.");
        }

        int removed = 0;
        for (int i = 0; i < _buckets.Length; i++)
        {
            Stack<T[]> bucket = _buckets[i];
            while (bucket.Count > maxRetainedPerBucket)
            {
                T[] dropped = bucket.Pop();
                _retainedArrays--;
                _retainedElements -= dropped.Length;
                removed++;
            }
        }

        return removed;
    }

    public void Clear()
    {
        ThrowIfDisposed();
        ClearCore();
    }

    public PoolStats GetStats()
    {
        return new PoolStats(
            _hits,
            _misses,
            _returns,
            _droppedReturns,
            _oversizedAllocations,
            _retainedArrays,
            _retainedElements);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearCore();
    }

    private void ClearCore()
    {
        for (int i = 0; i < _buckets.Length; i++)
        {
            _buckets[i].Clear();
        }

        _retainedArrays = 0;
        _retainedElements = 0;
    }

    private int RoundUpBucketSize(int minimumLength)
    {
        int size = _minBucketSize;
        while (size < minimumLength)
        {
            size <<= 1;
        }

        return size;
    }

    private int GetBucketIndex(int bucketSize)
    {
        return TrailingZeroCount(bucketSize) - _minBucketShift;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static bool IsPowerOfTwo(int value)
    {
        return value > 0 && (value & (value - 1)) == 0;
    }

    private static int TrailingZeroCount(int value)
    {
        int count = 0;
        while ((value & 1) == 0)
        {
            value >>= 1;
            count++;
        }

        return count;
    }

    public readonly struct Lease : IDisposable
    {
        private readonly PooledArrayRecycler<T>? _pool;
        private readonly T[] _array;
        private readonly int _requestedLength;

        internal Lease(PooledArrayRecycler<T> pool, T[] array, int requestedLength)
        {
            _pool = pool;
            _array = array;
            _requestedLength = requestedLength;
        }

        public T[] Array => _array;

        public int RequestedLength => _requestedLength;

        public Span<T> Span => _array.AsSpan(0, _requestedLength);

        public void Dispose()
        {
            if (_pool is { IsDisposed: false } && _array.Length > 0)
            {
                _pool.Return(_array);
            }
        }
    }
}
