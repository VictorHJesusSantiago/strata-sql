using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Storage.Quota;

public enum QuotaDecision
{
    Allowed,
    AllowedSoftLimitExceeded,
    DeniedHardLimitExceeded
}

public readonly record struct TablespaceQuotaSnapshot(
    string Tablespace,
    long UsedBytes,
    long ReservedBytes,
    long SoftLimitBytes,
    long HardLimitBytes,
    double UtilizationRatio);

public readonly record struct QuotaReservation(
    Guid Id,
    string Tablespace,
    long Bytes,
    DateTimeOffset ExpiresAtUtc);

public sealed class TablespaceQuotaTracker
{
    private sealed class TablespaceState
    {
        public string Name { get; }
        public long SoftLimitBytes { get; set; }
        public long HardLimitBytes { get; set; }
        public long UsedBytes { get; set; }
        public long ReservedBytes { get; set; }

        public TablespaceState(string name, long softLimitBytes, long hardLimitBytes, long initialUsedBytes)
        {
            Name = name;
            SoftLimitBytes = softLimitBytes;
            HardLimitBytes = hardLimitBytes;
            UsedBytes = initialUsedBytes;
        }

        public TablespaceQuotaSnapshot ToSnapshot()
        {
            double ratio = HardLimitBytes == 0 ? 1.0 : (double)(UsedBytes + ReservedBytes) / HardLimitBytes;
            return new TablespaceQuotaSnapshot(Name, UsedBytes, ReservedBytes, SoftLimitBytes, HardLimitBytes, ratio);
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TablespaceState> _tablespaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, QuotaReservation> _reservations = new();

    public long TotalUsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _tablespaces.Values.Sum(s => s.UsedBytes);
            }
        }
    }

    public long TotalHardLimitBytes
    {
        get
        {
            lock (_gate)
            {
                return _tablespaces.Values.Sum(s => s.HardLimitBytes);
            }
        }
    }

    public void RegisterTablespace(string tablespace, long softLimitBytes, long hardLimitBytes, long initialUsedBytes = 0)
    {
        ValidateName(tablespace);
        ValidateLimits(softLimitBytes, hardLimitBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(initialUsedBytes);
        if (initialUsedBytes > hardLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(initialUsedBytes), "Initial used bytes cannot exceed hard limit.");
        }

        lock (_gate)
        {
            if (_tablespaces.ContainsKey(tablespace))
            {
                throw new InvalidOperationException($"Tablespace '{tablespace}' is already registered.");
            }

            _tablespaces[tablespace] = new TablespaceState(tablespace, softLimitBytes, hardLimitBytes, initialUsedBytes);
        }
    }

    public void UpdateLimits(string tablespace, long softLimitBytes, long hardLimitBytes)
    {
        ValidateName(tablespace);
        ValidateLimits(softLimitBytes, hardLimitBytes);

        lock (_gate)
        {
            TablespaceState state = GetStateOrThrow(tablespace);
            state.SoftLimitBytes = softLimitBytes;
            state.HardLimitBytes = hardLimitBytes;
        }
    }

    public bool TryAllocate(string tablespace, long bytes, out QuotaDecision decision)
    {
        ValidateName(tablespace);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_gate)
        {
            TablespaceState state = GetStateOrThrow(tablespace);
            long projected = checked(state.UsedBytes + state.ReservedBytes + bytes);
            if (projected > state.HardLimitBytes)
            {
                decision = QuotaDecision.DeniedHardLimitExceeded;
                return false;
            }

            state.UsedBytes += bytes;
            decision = state.UsedBytes + state.ReservedBytes > state.SoftLimitBytes
                ? QuotaDecision.AllowedSoftLimitExceeded
                : QuotaDecision.Allowed;
            return true;
        }
    }

    public QuotaDecision Allocate(string tablespace, long bytes)
    {
        if (!TryAllocate(tablespace, bytes, out QuotaDecision decision))
        {
            throw new InvalidOperationException(
                $"Allocation of {bytes} bytes in tablespace '{tablespace}' exceeds hard quota limit.");
        }

        return decision;
    }

    public void Release(string tablespace, long bytes)
    {
        ValidateName(tablespace);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_gate)
        {
            TablespaceState state = GetStateOrThrow(tablespace);
            if (bytes > state.UsedBytes)
            {
                throw new InvalidOperationException(
                    $"Cannot release {bytes} bytes from tablespace '{tablespace}'; only {state.UsedBytes} bytes are used.");
            }

            state.UsedBytes -= bytes;
        }
    }

    public QuotaReservation Reserve(string tablespace, long bytes, TimeSpan ttl, DateTimeOffset nowUtc)
    {
        ValidateName(tablespace);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Reservation TTL must be positive.");
        }

        lock (_gate)
        {
            TablespaceState state = GetStateOrThrow(tablespace);
            long projected = checked(state.UsedBytes + state.ReservedBytes + bytes);
            if (projected > state.HardLimitBytes)
            {
                throw new InvalidOperationException(
                    $"Reservation of {bytes} bytes in tablespace '{tablespace}' exceeds hard quota limit.");
            }

            var reservation = new QuotaReservation(Guid.NewGuid(), state.Name, bytes, nowUtc.Add(ttl));
            state.ReservedBytes += bytes;
            _reservations[reservation.Id] = reservation;
            return reservation;
        }
    }

    public void CommitReservation(Guid reservationId)
    {
        lock (_gate)
        {
            if (!_reservations.Remove(reservationId, out QuotaReservation reservation))
            {
                throw new KeyNotFoundException($"Reservation '{reservationId}' was not found.");
            }

            TablespaceState state = GetStateOrThrow(reservation.Tablespace);
            state.ReservedBytes -= reservation.Bytes;
            state.UsedBytes += reservation.Bytes;
        }
    }

    public bool CancelReservation(Guid reservationId)
    {
        lock (_gate)
        {
            if (!_reservations.Remove(reservationId, out QuotaReservation reservation))
            {
                return false;
            }

            TablespaceState state = GetStateOrThrow(reservation.Tablespace);
            state.ReservedBytes -= reservation.Bytes;
            return true;
        }
    }

    public int PruneExpiredReservations(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            List<Guid>? expiredIds = null;
            foreach (KeyValuePair<Guid, QuotaReservation> pair in _reservations)
            {
                if (pair.Value.ExpiresAtUtc <= nowUtc)
                {
                    expiredIds ??= new List<Guid>();
                    expiredIds.Add(pair.Key);
                }
            }

            if (expiredIds is null)
            {
                return 0;
            }

            foreach (Guid id in expiredIds)
            {
                QuotaReservation reservation = _reservations[id];
                _reservations.Remove(id);
                if (_tablespaces.TryGetValue(reservation.Tablespace, out TablespaceState? state))
                {
                    state.ReservedBytes -= reservation.Bytes;
                }
            }

            return expiredIds.Count;
        }
    }

    public TablespaceQuotaSnapshot GetSnapshot(string tablespace)
    {
        ValidateName(tablespace);
        lock (_gate)
        {
            return GetStateOrThrow(tablespace).ToSnapshot();
        }
    }

    public IReadOnlyList<TablespaceQuotaSnapshot> GetAllSnapshots()
    {
        lock (_gate)
        {
            return _tablespaces.Values
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(s => s.ToSnapshot())
                .ToArray();
        }
    }

    public IReadOnlyList<TablespaceQuotaSnapshot> GetTablespacesExceedingSoftLimit()
    {
        lock (_gate)
        {
            return _tablespaces.Values
                .Where(s => s.UsedBytes + s.ReservedBytes > s.SoftLimitBytes)
                .OrderByDescending(s => s.HardLimitBytes == 0 ? 1.0 : (double)(s.UsedBytes + s.ReservedBytes) / s.HardLimitBytes)
                .Select(s => s.ToSnapshot())
                .ToArray();
        }
    }

    private TablespaceState GetStateOrThrow(string tablespace)
    {
        if (!_tablespaces.TryGetValue(tablespace, out TablespaceState? state))
        {
            throw new KeyNotFoundException($"Tablespace '{tablespace}' is not registered.");
        }

        return state;
    }

    private static void ValidateName(string tablespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tablespace);
    }

    private static void ValidateLimits(long softLimitBytes, long hardLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(softLimitBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(hardLimitBytes);
        if (softLimitBytes > hardLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(softLimitBytes), "Soft limit cannot exceed hard limit.");
        }
    }
}
