using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Transactions.Sync;

public sealed class StripedLockTable : IDisposable
{
    private const int MaxStripeCount = 1 << 16;

    private readonly ReaderWriterLockSlim[] _stripes;
    private readonly long[] _stripeReadCounts;
    private readonly long[] _stripeWriteCounts;
    private readonly int _stripeMask;

    private long _totalReadAcquisitions;
    private long _totalWriteAcquisitions;
    private long _totalContendedAttempts;
    private long _totalTimeouts;
    private int _disposed;

    public StripedLockTable(int requestedStripeCount = 64)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedStripeCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestedStripeCount, MaxStripeCount);

        int powerOfTwo = RoundUpToPowerOfTwo(requestedStripeCount);
        _stripes = new ReaderWriterLockSlim[powerOfTwo];
        _stripeReadCounts = new long[powerOfTwo];
        _stripeWriteCounts = new long[powerOfTwo];
        _stripeMask = powerOfTwo - 1;

        for (int i = 0; i < powerOfTwo; i++)
        {
            _stripes[i] = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
        }
    }

    public int StripeCount => _stripes.Length;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public long TotalReadAcquisitions => Interlocked.Read(ref _totalReadAcquisitions);

    public long TotalWriteAcquisitions => Interlocked.Read(ref _totalWriteAcquisitions);

    public long TotalContendedAttempts => Interlocked.Read(ref _totalContendedAttempts);

    public long TotalTimeouts => Interlocked.Read(ref _totalTimeouts);

    public int GetStripeIndex(long key)
    {
        ulong mixed = MixHash((ulong)key);
        return (int)(mixed & (ulong)_stripeMask);
    }

    public int GetStripeIndex(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < key.Length; i++)
        {
            hash ^= key[i];
            hash *= 1099511628211UL;
        }

        return (int)(MixHash(hash) & (ulong)_stripeMask);
    }

    public int GetStripeIndex<T>(T key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return GetStripeIndex((long)key.GetHashCode());
    }

    public long GetStripeReadCount(int stripeIndex)
    {
        ValidateStripeIndex(stripeIndex);
        return Interlocked.Read(ref _stripeReadCounts[stripeIndex]);
    }

    public long GetStripeWriteCount(int stripeIndex)
    {
        ValidateStripeIndex(stripeIndex);
        return Interlocked.Read(ref _stripeWriteCounts[stripeIndex]);
    }

    public IDisposable AcquireRead(long key)
    {
        ThrowIfDisposed();
        int index = GetStripeIndex(key);
        ReaderWriterLockSlim stripe = _stripes[index];

        if (!stripe.TryEnterReadLock(0))
        {
            Interlocked.Increment(ref _totalContendedAttempts);
            stripe.EnterReadLock();
        }

        Interlocked.Increment(ref _totalReadAcquisitions);
        Interlocked.Increment(ref _stripeReadCounts[index]);
        return new SingleStripeGuard(stripe, isWrite: false);
    }

    public IDisposable AcquireWrite(long key)
    {
        ThrowIfDisposed();
        int index = GetStripeIndex(key);
        ReaderWriterLockSlim stripe = _stripes[index];

        if (!stripe.TryEnterWriteLock(0))
        {
            Interlocked.Increment(ref _totalContendedAttempts);
            stripe.EnterWriteLock();
        }

        Interlocked.Increment(ref _totalWriteAcquisitions);
        Interlocked.Increment(ref _stripeWriteCounts[index]);
        return new SingleStripeGuard(stripe, isWrite: true);
    }

    public IDisposable? TryAcquireRead(long key, TimeSpan timeout)
    {
        ThrowIfDisposed();
        ValidateTimeout(timeout);
        int index = GetStripeIndex(key);
        ReaderWriterLockSlim stripe = _stripes[index];

        if (!stripe.TryEnterReadLock(timeout))
        {
            Interlocked.Increment(ref _totalContendedAttempts);
            Interlocked.Increment(ref _totalTimeouts);
            return null;
        }

        Interlocked.Increment(ref _totalReadAcquisitions);
        Interlocked.Increment(ref _stripeReadCounts[index]);
        return new SingleStripeGuard(stripe, isWrite: false);
    }

    public IDisposable? TryAcquireWrite(long key, TimeSpan timeout)
    {
        ThrowIfDisposed();
        ValidateTimeout(timeout);
        int index = GetStripeIndex(key);
        ReaderWriterLockSlim stripe = _stripes[index];

        if (!stripe.TryEnterWriteLock(timeout))
        {
            Interlocked.Increment(ref _totalContendedAttempts);
            Interlocked.Increment(ref _totalTimeouts);
            return null;
        }

        Interlocked.Increment(ref _totalWriteAcquisitions);
        Interlocked.Increment(ref _stripeWriteCounts[index]);
        return new SingleStripeGuard(stripe, isWrite: true);
    }

    public IDisposable AcquireManyWrite(ReadOnlySpan<long> keys)
    {
        ThrowIfDisposed();
        int[] orderedStripes = CollectUniqueSortedStripes(keys);
        var acquired = new List<ReaderWriterLockSlim>(orderedStripes.Length);
        try
        {
            for (int i = 0; i < orderedStripes.Length; i++)
            {
                int index = orderedStripes[i];
                ReaderWriterLockSlim stripe = _stripes[index];
                if (!stripe.TryEnterWriteLock(0))
                {
                    Interlocked.Increment(ref _totalContendedAttempts);
                    stripe.EnterWriteLock();
                }

                acquired.Add(stripe);
                Interlocked.Increment(ref _totalWriteAcquisitions);
                Interlocked.Increment(ref _stripeWriteCounts[index]);
            }

            return new MultiStripeGuard(acquired, isWrite: true);
        }
        catch
        {
            ReleaseListReverse(acquired, isWrite: true);
            throw;
        }
    }

    public IDisposable AcquireManyRead(ReadOnlySpan<long> keys)
    {
        ThrowIfDisposed();
        int[] orderedStripes = CollectUniqueSortedStripes(keys);
        var acquired = new List<ReaderWriterLockSlim>(orderedStripes.Length);
        try
        {
            for (int i = 0; i < orderedStripes.Length; i++)
            {
                int index = orderedStripes[i];
                ReaderWriterLockSlim stripe = _stripes[index];
                if (!stripe.TryEnterReadLock(0))
                {
                    Interlocked.Increment(ref _totalContendedAttempts);
                    stripe.EnterReadLock();
                }

                acquired.Add(stripe);
                Interlocked.Increment(ref _totalReadAcquisitions);
                Interlocked.Increment(ref _stripeReadCounts[index]);
            }

            return new MultiStripeGuard(acquired, isWrite: false);
        }
        catch
        {
            ReleaseListReverse(acquired, isWrite: false);
            throw;
        }
    }

    public IDisposable? TryAcquireManyWrite(ReadOnlySpan<long> keys, TimeSpan timeout)
    {
        ThrowIfDisposed();
        ValidateTimeout(timeout);
        int[] orderedStripes = CollectUniqueSortedStripes(keys);
        var acquired = new List<ReaderWriterLockSlim>(orderedStripes.Length);

        for (int i = 0; i < orderedStripes.Length; i++)
        {
            int index = orderedStripes[i];
            ReaderWriterLockSlim stripe = _stripes[index];
            if (!stripe.TryEnterWriteLock(timeout))
            {
                Interlocked.Increment(ref _totalContendedAttempts);
                Interlocked.Increment(ref _totalTimeouts);
                ReleaseListReverse(acquired, isWrite: true);
                return null;
            }

            acquired.Add(stripe);
            Interlocked.Increment(ref _totalWriteAcquisitions);
            Interlocked.Increment(ref _stripeWriteCounts[index]);
        }

        return new MultiStripeGuard(acquired, isWrite: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < _stripes.Length; i++)
        {
            _stripes[i].Dispose();
        }
    }

    private int[] CollectUniqueSortedStripes(ReadOnlySpan<long> keys)
    {
        if (keys.IsEmpty)
        {
            return Array.Empty<int>();
        }

        var unique = new SortedSet<int>();
        for (int i = 0; i < keys.Length; i++)
        {
            unique.Add(GetStripeIndex(keys[i]));
        }

        int[] result = new int[unique.Count];
        unique.CopyTo(result);
        return result;
    }

    private static void ReleaseListReverse(List<ReaderWriterLockSlim> stripes, bool isWrite)
    {
        for (int i = stripes.Count - 1; i >= 0; i--)
        {
            if (isWrite)
            {
                stripes[i].ExitWriteLock();
            }
            else
            {
                stripes[i].ExitReadLock();
            }
        }
    }

    private static int RoundUpToPowerOfTwo(int value)
    {
        int power = 1;
        while (power < value)
        {
            power <<= 1;
        }

        return power;
    }

    private static ulong MixHash(ulong value)
    {
        value ^= value >> 33;
        value *= 0xff51afd7ed558ccdUL;
        value ^= value >> 33;
        value *= 0xc4ceb9fe1a85ec53UL;
        value ^= value >> 33;
        return value;
    }

    private void ValidateStripeIndex(int stripeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stripeIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(stripeIndex, _stripes.Length);
    }

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or infinite.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private sealed class SingleStripeGuard : IDisposable
    {
        private ReaderWriterLockSlim? _stripe;
        private readonly bool _isWrite;

        public SingleStripeGuard(ReaderWriterLockSlim stripe, bool isWrite)
        {
            _stripe = stripe;
            _isWrite = isWrite;
        }

        public void Dispose()
        {
            ReaderWriterLockSlim? stripe = Interlocked.Exchange(ref _stripe, null);
            if (stripe is null)
            {
                return;
            }

            if (_isWrite)
            {
                stripe.ExitWriteLock();
            }
            else
            {
                stripe.ExitReadLock();
            }
        }
    }

    private sealed class MultiStripeGuard : IDisposable
    {
        private List<ReaderWriterLockSlim>? _stripes;
        private readonly bool _isWrite;

        public MultiStripeGuard(List<ReaderWriterLockSlim> stripes, bool isWrite)
        {
            _stripes = stripes;
            _isWrite = isWrite;
        }

        public void Dispose()
        {
            List<ReaderWriterLockSlim>? stripes = Interlocked.Exchange(ref _stripes, null);
            if (stripes is null)
            {
                return;
            }

            ReleaseListReverse(stripes, _isWrite);
        }
    }
}
