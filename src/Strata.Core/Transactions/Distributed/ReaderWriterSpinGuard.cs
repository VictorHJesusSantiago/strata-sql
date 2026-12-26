using System;
using System.Diagnostics;
using System.Threading;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Distributed;

public enum SpinGuardMode : byte
{
    Shared = 1,
    Exclusive = 2
}

public sealed record SpinGuardSnapshot(
    int ActiveReaders,
    bool IsWriterActive,
    int WaitingWriters,
    bool IsUpgradeReserved,
    long? ExclusiveOwnerId,
    long TotalSharedAcquisitions,
    long TotalExclusiveAcquisitions,
    long TotalUpgrades,
    long TotalDowngrades,
    long TotalSpinCycles,
    long TotalYields,
    long TotalTimeouts);

public sealed class SpinGuardLease : IDisposable
{
    private readonly ReaderWriterSpinGuard _guard;
    private readonly long _ownerId;
    private SpinGuardMode _mode;
    private int _disposed;

    internal SpinGuardLease(ReaderWriterSpinGuard guard, SpinGuardMode mode, long ownerId)
    {
        _guard = guard;
        _mode = mode;
        _ownerId = ownerId;
    }

    public SpinGuardMode Mode => _mode;
    public long OwnerId => _ownerId;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool TryUpgradeToExclusive()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_mode == SpinGuardMode.Exclusive)
        {
            return true;
        }
        if (_guard.TryUpgradeSharedToExclusive(_ownerId))
        {
            _mode = SpinGuardMode.Exclusive;
            return true;
        }
        return false;
    }

    public void DowngradeToShared()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_mode == SpinGuardMode.Shared)
        {
            return;
        }
        _guard.DowngradeExclusiveToShared(_ownerId);
        _mode = SpinGuardMode.Shared;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_mode == SpinGuardMode.Shared)
        {
            _guard.ReleaseShared();
        }
        else
        {
            _guard.ReleaseExclusive(_ownerId);
        }
    }
}

/// <summary>
/// Atomic reader-writer spin guard for short-lived page and B-Tree node latches,
/// supporting writer preference, single-reader S-to-X upgrade reservation, X-to-S downgrade,
/// self-deadlock detection, and adaptive spin-to-yield backoff.
/// </summary>
public sealed class ReaderWriterSpinGuard
{
    private const long ReaderMask = 0x0000_0000_3FFF_FFFFL;
    private const long WriterActiveBit = 1L << 30;
    private const long UpgradeReservedBit = 1L << 31;
    private const int WriterWaitingShift = 32;
    private const long WriterWaitingUnit = 1L << WriterWaitingShift;
    private const long WriterWaitingMask = 0x7FFF_FFFFL << WriterWaitingShift;

    private readonly int _spinBudgetBeforeYield;
    private readonly bool _writerPreference;
    private long _state;
    private long _exclusiveOwnerId;
    private long _totalSharedAcquisitions;
    private long _totalExclusiveAcquisitions;
    private long _totalUpgrades;
    private long _totalDowngrades;
    private long _totalSpinCycles;
    private long _totalYields;
    private long _totalTimeouts;

    public ReaderWriterSpinGuard(int spinBudgetBeforeYield = 64, bool writerPreference = true)
    {
        if (spinBudgetBeforeYield < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(spinBudgetBeforeYield),
                "Spin budget before yield must be at least 1.");
        }
        _spinBudgetBeforeYield = spinBudgetBeforeYield;
        _writerPreference = writerPreference;
    }

    public int SpinBudgetBeforeYield => _spinBudgetBeforeYield;
    public bool WriterPreference => _writerPreference;
    public int ActiveReaderCount => (int)(Volatile.Read(ref _state) & ReaderMask);
    public bool IsWriterActive => (Volatile.Read(ref _state) & WriterActiveBit) != 0;
    public int WaitingWriterCount => (int)((Volatile.Read(ref _state) & WriterWaitingMask) >> WriterWaitingShift);
    public bool IsUpgradeReserved => (Volatile.Read(ref _state) & UpgradeReservedBit) != 0;

    public long? CurrentExclusiveOwnerId
    {
        get
        {
            long owner = Volatile.Read(ref _exclusiveOwnerId);
            return owner == 0 ? null : owner;
        }
    }

    public bool TryAcquireShared()
    {
        long state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & (WriterActiveBit | UpgradeReservedBit)) != 0)
            {
                return false;
            }
            if (_writerPreference && (state & WriterWaitingMask) != 0)
            {
                return false;
            }
            if ((state & ReaderMask) == ReaderMask)
            {
                throw new StrataStorageException("ST8210", "Shared reader capacity exceeded on spin guard.");
            }
            long next = state + 1;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                Interlocked.Increment(ref _totalSharedAcquisitions);
                return true;
            }
            state = prev;
        }
    }

    public bool AcquireShared(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ValidateTimeout(timeout);
        if (TryAcquireShared())
        {
            return true;
        }
        if (timeout == TimeSpan.Zero)
        {
            Interlocked.Increment(ref _totalTimeouts);
            return false;
        }

        SpinWait spinner = new();
        long startStamp = Stopwatch.GetTimestamp();
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        long spins = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquireShared())
            {
                if (spins > 0)
                {
                    Interlocked.Add(ref _totalSpinCycles, spins);
                }
                return true;
            }
            if (!infinite && Stopwatch.GetElapsedTime(startStamp) >= timeout)
            {
                if (spins > 0)
                {
                    Interlocked.Add(ref _totalSpinCycles, spins);
                }
                Interlocked.Increment(ref _totalTimeouts);
                return false;
            }
            AdvanceSpin(ref spinner, ref spins);
        }
    }

    public void AcquireSharedOrThrow(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!AcquireShared(timeout, cancellationToken))
        {
            throw new StrataStorageException("ST8214", "Timed out acquiring shared spin guard.");
        }
    }

    public void ReleaseShared()
    {
        long state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & ReaderMask) <= 0)
            {
                throw new StrataStorageException(
                    "ST8211",
                    "Cannot release shared spin guard because no shared readers are active.");
            }
            long next = state - 1;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                return;
            }
            state = prev;
        }
    }

    public bool TryAcquireExclusive()
    {
        return TryAcquireExclusive(Environment.CurrentManagedThreadId);
    }

    public bool TryAcquireExclusive(long ownerId)
    {
        ValidateOwnerId(ownerId);
        long state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & WriterActiveBit) != 0 && Volatile.Read(ref _exclusiveOwnerId) == ownerId)
            {
                throw new StrataStorageException(
                    "ST8212",
                    $"Self-deadlock detected: owner {ownerId} already holds exclusive spin guard.");
            }
            if ((state & (WriterActiveBit | ReaderMask | UpgradeReservedBit)) != 0)
            {
                return false;
            }
            long next = state | WriterActiveBit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                Volatile.Write(ref _exclusiveOwnerId, ownerId);
                Interlocked.Increment(ref _totalExclusiveAcquisitions);
                return true;
            }
            state = prev;
        }
    }

    public bool AcquireExclusive(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return AcquireExclusive(Environment.CurrentManagedThreadId, timeout, cancellationToken);
    }

    public bool AcquireExclusive(long ownerId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ValidateOwnerId(ownerId);
        ValidateTimeout(timeout);

        if (TryAcquireExclusive(ownerId))
        {
            return true;
        }
        if (timeout == TimeSpan.Zero)
        {
            Interlocked.Increment(ref _totalTimeouts);
            return false;
        }

        IncrementWaitingWriters();
        bool waitingRegistered = true;
        SpinWait spinner = new();
        long startStamp = Stopwatch.GetTimestamp();
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        long spins = 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long state = Volatile.Read(ref _state);
                if ((state & WriterActiveBit) != 0 && Volatile.Read(ref _exclusiveOwnerId) == ownerId)
                {
                    throw new StrataStorageException(
                        "ST8212",
                        $"Self-deadlock detected: owner {ownerId} already holds exclusive spin guard.");
                }

                if ((state & (WriterActiveBit | ReaderMask | UpgradeReservedBit)) == 0)
                {
                    long next = (state - WriterWaitingUnit) | WriterActiveBit;
                    long prev = Interlocked.CompareExchange(ref _state, next, state);
                    if (prev == state)
                    {
                        waitingRegistered = false;
                        Volatile.Write(ref _exclusiveOwnerId, ownerId);
                        Interlocked.Increment(ref _totalExclusiveAcquisitions);
                        if (spins > 0)
                        {
                            Interlocked.Add(ref _totalSpinCycles, spins);
                        }
                        return true;
                    }
                    continue;
                }

                if (!infinite && Stopwatch.GetElapsedTime(startStamp) >= timeout)
                {
                    if (spins > 0)
                    {
                        Interlocked.Add(ref _totalSpinCycles, spins);
                    }
                    Interlocked.Increment(ref _totalTimeouts);
                    return false;
                }
                AdvanceSpin(ref spinner, ref spins);
            }
        }
        finally
        {
            if (waitingRegistered)
            {
                DecrementWaitingWriters();
            }
        }
    }

    public void AcquireExclusiveOrThrow(long ownerId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!AcquireExclusive(ownerId, timeout, cancellationToken))
        {
            throw new StrataStorageException(
                "ST8214",
                $"Timed out acquiring exclusive spin guard for owner {ownerId}.");
        }
    }

    public void ReleaseExclusive()
    {
        ReleaseExclusive(Environment.CurrentManagedThreadId);
    }

    public void ReleaseExclusive(long ownerId)
    {
        ValidateOwnerId(ownerId);
        long state = Volatile.Read(ref _state);
        if ((state & WriterActiveBit) == 0)
        {
            throw new StrataStorageException(
                "ST8211",
                "Cannot release exclusive spin guard because no writer currently holds it.");
        }
        long currentOwner = Volatile.Read(ref _exclusiveOwnerId);
        if (currentOwner != ownerId)
        {
            throw new StrataStorageException(
                "ST8211",
                $"Owner {ownerId} cannot release exclusive spin guard held by owner {currentOwner}.");
        }

        Volatile.Write(ref _exclusiveOwnerId, 0);
        while (true)
        {
            long next = state & ~WriterActiveBit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                return;
            }
            state = prev;
        }
    }

    public bool TryUpgradeSharedToExclusive()
    {
        return TryUpgradeSharedToExclusive(Environment.CurrentManagedThreadId);
    }

    public bool TryUpgradeSharedToExclusive(long ownerId)
    {
        ValidateOwnerId(ownerId);
        long state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & WriterActiveBit) != 0 || (state & ReaderMask) == 0)
            {
                throw new StrataStorageException(
                    "ST8213",
                    "Upgrade from shared to exclusive requires an active shared latch.");
            }
            if ((state & UpgradeReservedBit) != 0 || (state & ReaderMask) != 1)
            {
                return false;
            }
            long next = (state - 1) | WriterActiveBit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                Volatile.Write(ref _exclusiveOwnerId, ownerId);
                Interlocked.Increment(ref _totalUpgrades);
                return true;
            }
            state = prev;
        }
    }

    public bool UpgradeSharedToExclusive(long ownerId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ValidateOwnerId(ownerId);
        ValidateTimeout(timeout);

        long state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & WriterActiveBit) != 0 || (state & ReaderMask) == 0)
            {
                throw new StrataStorageException(
                    "ST8213",
                    "Upgrade from shared to exclusive requires an active shared latch.");
            }
            if ((state & UpgradeReservedBit) != 0)
            {
                throw new StrataStorageException(
                    "ST8213",
                    "Concurrent shared-to-exclusive upgrade conflict detected.");
            }
            if ((state & ReaderMask) == 1)
            {
                long fastNext = (state - 1) | WriterActiveBit;
                long fastPrev = Interlocked.CompareExchange(ref _state, fastNext, state);
                if (fastPrev == state)
                {
                    Volatile.Write(ref _exclusiveOwnerId, ownerId);
                    Interlocked.Increment(ref _totalUpgrades);
                    return true;
                }
                state = fastPrev;
                continue;
            }
            if (timeout == TimeSpan.Zero)
            {
                Interlocked.Increment(ref _totalTimeouts);
                return false;
            }
            long reserveNext = state | UpgradeReservedBit;
            long prev = Interlocked.CompareExchange(ref _state, reserveNext, state);
            if (prev == state)
            {
                break;
            }
            state = prev;
        }

        bool reserved = true;
        SpinWait spinner = new();
        long startStamp = Stopwatch.GetTimestamp();
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        long spins = 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                state = Volatile.Read(ref _state);
                if ((state & ReaderMask) == 1)
                {
                    long next = ((state - 1) & ~UpgradeReservedBit) | WriterActiveBit;
                    long prev = Interlocked.CompareExchange(ref _state, next, state);
                    if (prev == state)
                    {
                        reserved = false;
                        Volatile.Write(ref _exclusiveOwnerId, ownerId);
                        Interlocked.Increment(ref _totalUpgrades);
                        if (spins > 0)
                        {
                            Interlocked.Add(ref _totalSpinCycles, spins);
                        }
                        return true;
                    }
                    continue;
                }
                if (!infinite && Stopwatch.GetElapsedTime(startStamp) >= timeout)
                {
                    if (spins > 0)
                    {
                        Interlocked.Add(ref _totalSpinCycles, spins);
                    }
                    Interlocked.Increment(ref _totalTimeouts);
                    return false;
                }
                AdvanceSpin(ref spinner, ref spins);
            }
        }
        finally
        {
            if (reserved)
            {
                ClearUpgradeReserved();
            }
        }
    }

    public void DowngradeExclusiveToShared()
    {
        DowngradeExclusiveToShared(Environment.CurrentManagedThreadId);
    }

    public void DowngradeExclusiveToShared(long ownerId)
    {
        ValidateOwnerId(ownerId);
        long state = Volatile.Read(ref _state);
        if ((state & WriterActiveBit) == 0)
        {
            throw new StrataStorageException(
                "ST8211",
                "Cannot downgrade exclusive spin guard because no writer currently holds it.");
        }
        long currentOwner = Volatile.Read(ref _exclusiveOwnerId);
        if (currentOwner != ownerId)
        {
            throw new StrataStorageException(
                "ST8211",
                $"Owner {ownerId} cannot downgrade exclusive spin guard held by owner {currentOwner}.");
        }

        Volatile.Write(ref _exclusiveOwnerId, 0);
        while (true)
        {
            long next = (state & ~WriterActiveBit) + 1;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                Interlocked.Increment(ref _totalDowngrades);
                return;
            }
            state = prev;
        }
    }

    public SpinGuardLease EnterShared(TimeSpan? timeout = null, long? ownerId = null, CancellationToken cancellationToken = default)
    {
        long resolvedOwner = ownerId ?? Environment.CurrentManagedThreadId;
        ValidateOwnerId(resolvedOwner);
        AcquireSharedOrThrow(timeout ?? Timeout.InfiniteTimeSpan, cancellationToken);
        return new SpinGuardLease(this, SpinGuardMode.Shared, resolvedOwner);
    }

    public SpinGuardLease EnterExclusive(TimeSpan? timeout = null, long? ownerId = null, CancellationToken cancellationToken = default)
    {
        long resolvedOwner = ownerId ?? Environment.CurrentManagedThreadId;
        ValidateOwnerId(resolvedOwner);
        AcquireExclusiveOrThrow(resolvedOwner, timeout ?? Timeout.InfiniteTimeSpan, cancellationToken);
        return new SpinGuardLease(this, SpinGuardMode.Exclusive, resolvedOwner);
    }

    public SpinGuardSnapshot GetSnapshot()
    {
        long state = Volatile.Read(ref _state);
        long owner = Volatile.Read(ref _exclusiveOwnerId);
        return new SpinGuardSnapshot(
            ActiveReaders: (int)(state & ReaderMask),
            IsWriterActive: (state & WriterActiveBit) != 0,
            WaitingWriters: (int)((state & WriterWaitingMask) >> WriterWaitingShift),
            IsUpgradeReserved: (state & UpgradeReservedBit) != 0,
            ExclusiveOwnerId: owner == 0 ? null : owner,
            TotalSharedAcquisitions: Interlocked.Read(ref _totalSharedAcquisitions),
            TotalExclusiveAcquisitions: Interlocked.Read(ref _totalExclusiveAcquisitions),
            TotalUpgrades: Interlocked.Read(ref _totalUpgrades),
            TotalDowngrades: Interlocked.Read(ref _totalDowngrades),
            TotalSpinCycles: Interlocked.Read(ref _totalSpinCycles),
            TotalYields: Interlocked.Read(ref _totalYields),
            TotalTimeouts: Interlocked.Read(ref _totalTimeouts));
    }

    private void AdvanceSpin(ref SpinWait spinner, ref long spins)
    {
        spins += 1;
        if (spinner.Count < _spinBudgetBeforeYield)
        {
            spinner.SpinOnce();
        }
        else
        {
            Interlocked.Increment(ref _totalYields);
            Thread.Yield();
            spinner.Reset();
        }
    }

    private void IncrementWaitingWriters()
    {
        long state = Volatile.Read(ref _state);
        while (true)
        {
            long waiting = (state & WriterWaitingMask) >> WriterWaitingShift;
            if (waiting >= int.MaxValue)
            {
                throw new StrataStorageException("ST8215", "Maximum waiting writer count exceeded on spin guard.");
            }
            long next = state + WriterWaitingUnit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                return;
            }
            state = prev;
        }
    }

    private void DecrementWaitingWriters()
    {
        long state = Volatile.Read(ref _state);
        while ((state & WriterWaitingMask) != 0)
        {
            long next = state - WriterWaitingUnit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                return;
            }
            state = prev;
        }
    }

    private void ClearUpgradeReserved()
    {
        long state = Volatile.Read(ref _state);
        while ((state & UpgradeReservedBit) != 0)
        {
            long next = state & ~UpgradeReservedBit;
            long prev = Interlocked.CompareExchange(ref _state, next, state);
            if (prev == state)
            {
                return;
            }
            state = prev;
        }
    }

    private static void ValidateOwnerId(long ownerId)
    {
        if (ownerId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ownerId),
                $"Owner id must be positive (received {ownerId}).");
        }
    }

    private static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot be negative.");
        }
    }
}
