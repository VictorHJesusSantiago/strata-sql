using System;
using System.Diagnostics;
using System.Threading;

namespace Strata.Core.Transactions.Sync;

public readonly record struct TicketLockSnapshot(
    long NextTicket,
    long NowServing,
    long WaitingCount,
    bool IsHeld,
    long TotalAcquisitions,
    long TotalReleases,
    long TotalSpinIterations,
    long MaxObservedWaitDepth,
    double AverageSpinIterations);

public sealed class TicketSpinLockCounter
{
    private long _nextTicket;
    private long _nowServing;
    private long _totalAcquisitions;
    private long _totalReleases;
    private long _totalSpinIterations;
    private long _maxObservedWaitDepth;

    public long NextTicket => Volatile.Read(ref _nextTicket);

    public long NowServing => Volatile.Read(ref _nowServing);

    public long WaitingCount
    {
        get
        {
            long diff = Volatile.Read(ref _nextTicket) - Volatile.Read(ref _nowServing);
            return diff > 0 ? diff : 0;
        }
    }

    public bool IsHeld => Volatile.Read(ref _nextTicket) > Volatile.Read(ref _nowServing);

    public long TotalAcquisitions => Interlocked.Read(ref _totalAcquisitions);

    public long TotalReleases => Interlocked.Read(ref _totalReleases);

    public long TotalSpinIterations => Interlocked.Read(ref _totalSpinIterations);

    public long MaxObservedWaitDepth => Interlocked.Read(ref _maxObservedWaitDepth);

    public double AverageSpinIterations
    {
        get
        {
            long acquisitions = Interlocked.Read(ref _totalAcquisitions);
            if (acquisitions == 0)
            {
                return 0.0;
            }

            return (double)Interlocked.Read(ref _totalSpinIterations) / acquisitions;
        }
    }

    public TicketLease Acquire()
    {
        long myTicket = Interlocked.Increment(ref _nextTicket) - 1;
        long serving = Volatile.Read(ref _nowServing);
        long waitDepth = myTicket - serving;
        if (waitDepth > 0)
        {
            UpdateMaxWaitDepth(waitDepth);
        }

        long spins = 0;
        var spinner = new SpinWait();
        while (Volatile.Read(ref _nowServing) != myTicket)
        {
            spins++;
            spinner.SpinOnce();
        }

        if (spins > 0)
        {
            Interlocked.Add(ref _totalSpinIterations, spins);
        }

        Interlocked.Increment(ref _totalAcquisitions);
        return new TicketLease(this, myTicket);
    }

    public bool TryAcquire(out TicketLease? lease)
    {
        long serving = Volatile.Read(ref _nowServing);
        if (Interlocked.CompareExchange(ref _nextTicket, serving + 1, serving) == serving)
        {
            Interlocked.Increment(ref _totalAcquisitions);
            lease = new TicketLease(this, serving);
            return true;
        }

        lease = null;
        return false;
    }

    public bool TryAcquire(TimeSpan timeout, out TicketLease? lease)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or infinite.");
        }

        if (timeout == TimeSpan.Zero)
        {
            return TryAcquire(out lease);
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        long spins = 0;
        var spinner = new SpinWait();

        while (true)
        {
            long serving = Volatile.Read(ref _nowServing);
            if (Interlocked.CompareExchange(ref _nextTicket, serving + 1, serving) == serving)
            {
                if (spins > 0)
                {
                    Interlocked.Add(ref _totalSpinIterations, spins);
                }

                Interlocked.Increment(ref _totalAcquisitions);
                lease = new TicketLease(this, serving);
                return true;
            }

            if (timeout != Timeout.InfiniteTimeSpan &&
                Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
            {
                if (spins > 0)
                {
                    Interlocked.Add(ref _totalSpinIterations, spins);
                }

                lease = null;
                return false;
            }

            spins++;
            spinner.SpinOnce();
        }
    }

    public void Release(long ticket)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticket);
        long serving = Volatile.Read(ref _nowServing);
        if (serving != ticket)
        {
            throw new InvalidOperationException(
                $"Cannot release ticket {ticket}; currently serving ticket {serving}.");
        }

        long nextTicket = Volatile.Read(ref _nextTicket);
        if (ticket >= nextTicket)
        {
            throw new InvalidOperationException(
                $"Ticket {ticket} has not been issued (next ticket is {nextTicket}).");
        }

        Interlocked.Increment(ref _totalReleases);
        Volatile.Write(ref _nowServing, ticket + 1);
    }

    public TicketLockSnapshot GetSnapshot()
    {
        long next = Volatile.Read(ref _nextTicket);
        long serving = Volatile.Read(ref _nowServing);
        long waiting = next > serving ? next - serving : 0;
        long acquisitions = Interlocked.Read(ref _totalAcquisitions);
        long spins = Interlocked.Read(ref _totalSpinIterations);
        double averageSpins = acquisitions == 0 ? 0.0 : (double)spins / acquisitions;

        return new TicketLockSnapshot(
            NextTicket: next,
            NowServing: serving,
            WaitingCount: waiting,
            IsHeld: waiting > 0,
            TotalAcquisitions: acquisitions,
            TotalReleases: Interlocked.Read(ref _totalReleases),
            TotalSpinIterations: spins,
            MaxObservedWaitDepth: Interlocked.Read(ref _maxObservedWaitDepth),
            AverageSpinIterations: averageSpins);
    }

    public void ResetTelemetry()
    {
        Interlocked.Exchange(ref _totalAcquisitions, 0);
        Interlocked.Exchange(ref _totalReleases, 0);
        Interlocked.Exchange(ref _totalSpinIterations, 0);
        Interlocked.Exchange(ref _maxObservedWaitDepth, 0);
    }

    private void UpdateMaxWaitDepth(long observed)
    {
        long current = Volatile.Read(ref _maxObservedWaitDepth);
        while (observed > current)
        {
            long previous = Interlocked.CompareExchange(ref _maxObservedWaitDepth, observed, current);
            if (previous == current)
            {
                break;
            }

            current = previous;
        }
    }

    public sealed class TicketLease : IDisposable
    {
        private TicketSpinLockCounter? _owner;
        public long Ticket { get; }

        internal TicketLease(TicketSpinLockCounter owner, long ticket)
        {
            _owner = owner;
            Ticket = ticket;
        }

        public bool IsReleased => Volatile.Read(ref _owner) is null;

        public void Dispose()
        {
            TicketSpinLockCounter? owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(Ticket);
        }
    }
}
