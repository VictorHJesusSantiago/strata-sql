using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Session
{
    public enum MemoryPressureLevel
    {
        Normal,
        Elevated,
        Critical
    }

    public sealed class StatementMemoryLimitException : InvalidOperationException
    {
        public StatementMemoryLimitException(
            string statementId,
            long requestedBytes,
            long usedBytes,
            long limitBytes,
            bool isGlobalLimit)
            : base(isGlobalLimit
                ? $"Global memory quota exceeded for statement '{statementId}': requested {requestedBytes} bytes, used {usedBytes}/{limitBytes} bytes."
                : $"Statement '{statementId}' memory quota exceeded: requested {requestedBytes} bytes, used {usedBytes}/{limitBytes} bytes.")
        {
            StatementId = statementId;
            RequestedBytes = requestedBytes;
            UsedBytes = usedBytes;
            LimitBytes = limitBytes;
            IsGlobalLimit = isGlobalLimit;
        }

        public string SqlState => "53200";
        public string StatementId { get; }
        public long RequestedBytes { get; }
        public long UsedBytes { get; }
        public long LimitBytes { get; }
        public bool IsGlobalLimit { get; }
    }

    public sealed record MemoryUsageSnapshot(
        string StatementId,
        long UsedBytes,
        long PeakBytes,
        long LimitBytes,
        long RemainingBytes,
        double UtilizationRatio,
        MemoryPressureLevel Pressure,
        bool ShouldSpillToDisk,
        int ActiveReservations);

    public sealed class MemoryReservation : IDisposable
    {
        private readonly StatementMemoryQuotaGuard _owner;
        private long _bytes;
        private bool _released;

        internal MemoryReservation(
            StatementMemoryQuotaGuard owner,
            long reservationId,
            string statementId,
            string operatorName,
            long bytes)
        {
            _owner = owner;
            ReservationId = reservationId;
            StatementId = statementId;
            OperatorName = operatorName;
            _bytes = bytes;
        }

        public long ReservationId { get; }
        public string StatementId { get; }
        public string OperatorName { get; }
        public long Bytes => _bytes;
        public bool IsReleased => _released;

        public void Resize(long newBytes)
        {
            if (newBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(newBytes), "Reservation size cannot be negative.");
            }

            _owner.ResizeReservation(this, newBytes);
        }

        internal void SetBytesInternal(long newBytes)
        {
            _bytes = newBytes;
        }

        internal void MarkReleasedInternal()
        {
            _released = true;
            _bytes = 0;
        }

        public void Dispose()
        {
            _owner.ReleaseReservation(this);
        }
    }

    public sealed class StatementMemoryQuotaGuard
    {
        private sealed class StatementBudget
        {
            public StatementBudget(string statementId, long limitBytes)
            {
                StatementId = statementId;
                LimitBytes = limitBytes;
            }

            public string StatementId { get; }
            public long LimitBytes { get; }
            public long UsedBytes { get; set; }
            public long PeakBytes { get; set; }
            public Dictionary<long, MemoryReservation> Reservations { get; } = new();
        }

        private readonly object _sync = new();
        private readonly Dictionary<string, StatementBudget> _statements = new(StringComparer.Ordinal);
        private long _nextReservationId;
        private long _globalUsedBytes;
        private long _globalPeakBytes;
        private long _totalAllocations;
        private long _totalRejections;

        public StatementMemoryQuotaGuard(
            long globalLimitBytes,
            long defaultStatementLimitBytes,
            double elevatedThreshold = 0.70,
            double spillThreshold = 0.85,
            double criticalThreshold = 0.95)
        {
            if (globalLimitBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(globalLimitBytes), "Global memory limit must be positive.");
            }

            if (defaultStatementLimitBytes <= 0 || defaultStatementLimitBytes > globalLimitBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(defaultStatementLimitBytes),
                    "Default statement limit must be positive and not exceed the global limit.");
            }

            if (elevatedThreshold <= 0 || elevatedThreshold >= spillThreshold || spillThreshold >= criticalThreshold || criticalThreshold > 1.0)
            {
                throw new ArgumentException("Thresholds must satisfy 0 < elevated < spill < critical <= 1.");
            }

            GlobalLimitBytes = globalLimitBytes;
            DefaultStatementLimitBytes = defaultStatementLimitBytes;
            ElevatedThreshold = elevatedThreshold;
            SpillThreshold = spillThreshold;
            CriticalThreshold = criticalThreshold;
        }

        public long GlobalLimitBytes { get; }
        public long DefaultStatementLimitBytes { get; }
        public double ElevatedThreshold { get; }
        public double SpillThreshold { get; }
        public double CriticalThreshold { get; }

        public long GlobalUsedBytes
        {
            get { lock (_sync) { return _globalUsedBytes; } }
        }

        public long GlobalPeakBytes
        {
            get { lock (_sync) { return _globalPeakBytes; } }
        }

        public long TotalAllocations
        {
            get { lock (_sync) { return _totalAllocations; } }
        }

        public long TotalRejections
        {
            get { lock (_sync) { return _totalRejections; } }
        }

        public void RegisterStatement(string statementId, long? customLimitBytes = null)
        {
            ValidateStatementId(statementId);
            var limit = customLimitBytes ?? DefaultStatementLimitBytes;
            if (limit <= 0 || limit > GlobalLimitBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(customLimitBytes),
                    "Statement limit must be positive and not exceed the global limit.");
            }

            lock (_sync)
            {
                if (_statements.ContainsKey(statementId))
                {
                    throw new InvalidOperationException($"Statement '{statementId}' is already registered.");
                }

                _statements[statementId] = new StatementBudget(statementId, limit);
            }
        }

        public MemoryReservation Reserve(string statementId, string operatorName, long bytes)
        {
            ValidateStatementId(statementId);
            if (string.IsNullOrWhiteSpace(operatorName))
            {
                throw new ArgumentException("Operator name cannot be empty.", nameof(operatorName));
            }

            if (bytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Requested bytes must be positive.");
            }

            lock (_sync)
            {
                var budget = GetOrCreateBudget(statementId);
                EnsureWithinLimits(budget, bytes);

                var id = ++_nextReservationId;
                var reservation = new MemoryReservation(this, id, statementId, operatorName.Trim(), bytes);
                budget.UsedBytes += bytes;
                if (budget.UsedBytes > budget.PeakBytes)
                {
                    budget.PeakBytes = budget.UsedBytes;
                }

                budget.Reservations[id] = reservation;
                _globalUsedBytes += bytes;
                if (_globalUsedBytes > _globalPeakBytes)
                {
                    _globalPeakBytes = _globalUsedBytes;
                }

                _totalAllocations++;
                return reservation;
            }
        }

        public bool TryReserve(string statementId, string operatorName, long bytes, out MemoryReservation? reservation)
        {
            ValidateStatementId(statementId);
            if (string.IsNullOrWhiteSpace(operatorName))
            {
                throw new ArgumentException("Operator name cannot be empty.", nameof(operatorName));
            }

            if (bytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Requested bytes must be positive.");
            }

            lock (_sync)
            {
                var budget = GetOrCreateBudget(statementId);
                if (budget.UsedBytes + bytes > budget.LimitBytes || _globalUsedBytes + bytes > GlobalLimitBytes)
                {
                    _totalRejections++;
                    reservation = null;
                    return false;
                }

                var id = ++_nextReservationId;
                reservation = new MemoryReservation(this, id, statementId, operatorName.Trim(), bytes);
                budget.UsedBytes += bytes;
                if (budget.UsedBytes > budget.PeakBytes)
                {
                    budget.PeakBytes = budget.UsedBytes;
                }

                budget.Reservations[id] = reservation;
                _globalUsedBytes += bytes;
                if (_globalUsedBytes > _globalPeakBytes)
                {
                    _globalPeakBytes = _globalUsedBytes;
                }

                _totalAllocations++;
                return true;
            }
        }

        public bool ShouldSpill(string statementId)
        {
            ValidateStatementId(statementId);
            lock (_sync)
            {
                if (!_statements.TryGetValue(statementId, out var budget))
                {
                    return false;
                }

                var ratio = (double)budget.UsedBytes / budget.LimitBytes;
                var globalRatio = (double)_globalUsedBytes / GlobalLimitBytes;
                return ratio >= SpillThreshold || globalRatio >= SpillThreshold;
            }
        }

        public long ReleaseStatement(string statementId)
        {
            ValidateStatementId(statementId);
            lock (_sync)
            {
                if (!_statements.TryGetValue(statementId, out var budget))
                {
                    return 0;
                }

                var leakedBytes = budget.UsedBytes;
                foreach (var reservation in budget.Reservations.Values)
                {
                    reservation.MarkReleasedInternal();
                }

                budget.Reservations.Clear();
                budget.UsedBytes = 0;
                _globalUsedBytes = Math.Max(0, _globalUsedBytes - leakedBytes);
                _statements.Remove(statementId);
                return leakedBytes;
            }
        }

        public MemoryUsageSnapshot GetStatementSnapshot(string statementId)
        {
            ValidateStatementId(statementId);
            lock (_sync)
            {
                if (!_statements.TryGetValue(statementId, out var budget))
                {
                    return new MemoryUsageSnapshot(
                        statementId, 0, 0, DefaultStatementLimitBytes, DefaultStatementLimitBytes,
                        0.0, MemoryPressureLevel.Normal, false, 0);
                }

                return BuildSnapshot(budget);
            }
        }

        public MemoryUsageSnapshot GetGlobalSnapshot()
        {
            lock (_sync)
            {
                var ratio = (double)_globalUsedBytes / GlobalLimitBytes;
                var activeReservations = _statements.Values.Sum(b => b.Reservations.Count);
                return new MemoryUsageSnapshot(
                    "__global__",
                    _globalUsedBytes,
                    _globalPeakBytes,
                    GlobalLimitBytes,
                    Math.Max(0, GlobalLimitBytes - _globalUsedBytes),
                    ratio,
                    ClassifyPressure(ratio),
                    ratio >= SpillThreshold,
                    activeReservations);
            }
        }

        public IReadOnlyList<MemoryUsageSnapshot> GetTopConsumers(int maxCount)
        {
            if (maxCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCount), "Max count must be positive.");
            }

            lock (_sync)
            {
                return _statements.Values
                    .OrderByDescending(b => b.UsedBytes)
                    .ThenBy(b => b.StatementId, StringComparer.Ordinal)
                    .Take(maxCount)
                    .Select(BuildSnapshot)
                    .ToArray();
            }
        }

        internal void ResizeReservation(MemoryReservation reservation, long newBytes)
        {
            lock (_sync)
            {
                if (reservation.IsReleased)
                {
                    throw new ObjectDisposedException(nameof(MemoryReservation), "Cannot resize a released memory reservation.");
                }

                var budget = GetOrCreateBudget(reservation.StatementId);
                var delta = newBytes - reservation.Bytes;
                if (delta == 0)
                {
                    return;
                }

                if (delta > 0)
                {
                    EnsureWithinLimits(budget, delta);
                    budget.UsedBytes += delta;
                    _globalUsedBytes += delta;
                    if (budget.UsedBytes > budget.PeakBytes)
                    {
                        budget.PeakBytes = budget.UsedBytes;
                    }

                    if (_globalUsedBytes > _globalPeakBytes)
                    {
                        _globalPeakBytes = _globalUsedBytes;
                    }
                }
                else
                {
                    var release = -delta;
                    budget.UsedBytes = Math.Max(0, budget.UsedBytes - release);
                    _globalUsedBytes = Math.Max(0, _globalUsedBytes - release);
                }

                reservation.SetBytesInternal(newBytes);
            }
        }

        internal void ReleaseReservation(MemoryReservation reservation)
        {
            lock (_sync)
            {
                if (reservation.IsReleased)
                {
                    return;
                }

                var bytes = reservation.Bytes;
                if (_statements.TryGetValue(reservation.StatementId, out var budget))
                {
                    budget.Reservations.Remove(reservation.ReservationId);
                    budget.UsedBytes = Math.Max(0, budget.UsedBytes - bytes);
                }

                _globalUsedBytes = Math.Max(0, _globalUsedBytes - bytes);
                reservation.MarkReleasedInternal();
            }
        }

        private StatementBudget GetOrCreateBudget(string statementId)
        {
            if (!_statements.TryGetValue(statementId, out var budget))
            {
                budget = new StatementBudget(statementId, DefaultStatementLimitBytes);
                _statements[statementId] = budget;
            }

            return budget;
        }

        private void EnsureWithinLimits(StatementBudget budget, long additionalBytes)
        {
            if (budget.UsedBytes + additionalBytes > budget.LimitBytes)
            {
                _totalRejections++;
                throw new StatementMemoryLimitException(
                    budget.StatementId, additionalBytes, budget.UsedBytes, budget.LimitBytes, isGlobalLimit: false);
            }

            if (_globalUsedBytes + additionalBytes > GlobalLimitBytes)
            {
                _totalRejections++;
                throw new StatementMemoryLimitException(
                    budget.StatementId, additionalBytes, _globalUsedBytes, GlobalLimitBytes, isGlobalLimit: true);
            }
        }

        private MemoryUsageSnapshot BuildSnapshot(StatementBudget budget)
        {
            var ratio = (double)budget.UsedBytes / budget.LimitBytes;
            return new MemoryUsageSnapshot(
                budget.StatementId,
                budget.UsedBytes,
                budget.PeakBytes,
                budget.LimitBytes,
                Math.Max(0, budget.LimitBytes - budget.UsedBytes),
                ratio,
                ClassifyPressure(ratio),
                ratio >= SpillThreshold,
                budget.Reservations.Count);
        }

        private MemoryPressureLevel ClassifyPressure(double ratio)
        {
            if (ratio >= CriticalThreshold)
            {
                return MemoryPressureLevel.Critical;
            }

            if (ratio >= ElevatedThreshold)
            {
                return MemoryPressureLevel.Elevated;
            }

            return MemoryPressureLevel.Normal;
        }

        private static void ValidateStatementId(string statementId)
        {
            if (string.IsNullOrWhiteSpace(statementId))
            {
                throw new ArgumentException("Statement id cannot be empty.", nameof(statementId));
            }
        }
    }
}
