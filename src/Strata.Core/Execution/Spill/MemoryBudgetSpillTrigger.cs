using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Execution.Spill
{
    public enum SpillPressureLevel
    {
        Normal = 0,
        SpillRecommended = 1,
        Critical = 2
    }

    public sealed record SpillTriggerDecision(
        bool ShouldSpill,
        SpillPressureLevel PressureLevel,
        long CurrentUsedBytes,
        long ProjectedUsedBytes,
        long RecommendedReclaimBytes,
        double UtilizationRatio,
        IReadOnlyList<string> VictimOperatorIds);

    public sealed record MemoryBudgetSnapshot(
        long MaxBudgetBytes,
        long CurrentUsedBytes,
        long HighWatermarkBytes,
        long LowWatermarkBytes,
        SpillPressureLevel PressureLevel,
        int RegisteredOperatorCount,
        long TotalSpillTriggers);

    public sealed class MemoryBudgetSpillTrigger
    {
        private sealed class OperatorAccount
        {
            public string OperatorId { get; }
            public long ReservedBytes { get; set; }
            public bool IsSpillable { get; set; }
            public int Priority { get; set; }

            public OperatorAccount(string operatorId, bool isSpillable, int priority)
            {
                OperatorId = operatorId;
                IsSpillable = isSpillable;
                Priority = priority;
            }
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, OperatorAccount> _accounts = new Dictionary<string, OperatorAccount>(StringComparer.Ordinal);
        private readonly long _maxBudgetBytes;
        private readonly long _highWatermarkBytes;
        private readonly long _lowWatermarkBytes;
        private readonly long _criticalThresholdBytes;
        private long _currentUsedBytes;
        private long _totalSpillTriggers;
        private SpillPressureLevel _currentPressure = SpillPressureLevel.Normal;

        public MemoryBudgetSpillTrigger(
            long maxBudgetBytes,
            double highWatermarkRatio = 0.80,
            double lowWatermarkRatio = 0.60,
            double criticalWatermarkRatio = 0.95)
        {
            if (maxBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBudgetBytes), "Budget must be positive.");
            }
            if (lowWatermarkRatio <= 0.0 || lowWatermarkRatio >= highWatermarkRatio)
            {
                throw new ArgumentOutOfRangeException(nameof(lowWatermarkRatio), "Low watermark must be > 0 and < high watermark.");
            }
            if (highWatermarkRatio > criticalWatermarkRatio || criticalWatermarkRatio > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(criticalWatermarkRatio), "Critical watermark must be >= high watermark and <= 1.0.");
            }

            _maxBudgetBytes = maxBudgetBytes;
            _highWatermarkBytes = (long)Math.Ceiling(maxBudgetBytes * highWatermarkRatio);
            _lowWatermarkBytes = (long)Math.Floor(maxBudgetBytes * lowWatermarkRatio);
            _criticalThresholdBytes = (long)Math.Ceiling(maxBudgetBytes * criticalWatermarkRatio);
        }

        public long MaxBudgetBytes => _maxBudgetBytes;

        public void RegisterOperator(string operatorId, bool isSpillable = true, int priority = 0)
        {
            if (string.IsNullOrWhiteSpace(operatorId))
            {
                throw new ArgumentException("Operator ID cannot be empty.", nameof(operatorId));
            }

            lock (_sync)
            {
                if (_accounts.ContainsKey(operatorId))
                {
                    throw new InvalidOperationException($"Operator '{operatorId}' is already registered.");
                }

                _accounts[operatorId] = new OperatorAccount(operatorId, isSpillable, priority);
            }
        }

        public bool UnregisterOperator(string operatorId)
        {
            if (string.IsNullOrWhiteSpace(operatorId))
            {
                return false;
            }

            lock (_sync)
            {
                if (!_accounts.Remove(operatorId, out OperatorAccount? account))
                {
                    return false;
                }

                _currentUsedBytes = Math.Max(0, _currentUsedBytes - account.ReservedBytes);
                UpdatePressureLevelUnsafe();
                return true;
            }
        }

        public bool TryReserve(string operatorId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation bytes cannot be negative.");
            }

            lock (_sync)
            {
                OperatorAccount account = GetAccountUnsafe(operatorId);
                if (bytes > _maxBudgetBytes - _currentUsedBytes)
                {
                    return false;
                }

                account.ReservedBytes += bytes;
                _currentUsedBytes += bytes;
                UpdatePressureLevelUnsafe();
                return true;
            }
        }

        public SpillTriggerDecision ReserveOrTrigger(string operatorId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation bytes cannot be negative.");
            }

            lock (_sync)
            {
                OperatorAccount account = GetAccountUnsafe(operatorId);
                long projected = _currentUsedBytes + bytes;
                SpillPressureLevel projectedLevel = ComputePressureLevel(projected);
                bool mustSpill = projected >= _highWatermarkBytes ||
                                 (_currentPressure != SpillPressureLevel.Normal && projected > _lowWatermarkBytes);

                if (projected <= _maxBudgetBytes)
                {
                    account.ReservedBytes += bytes;
                    _currentUsedBytes = projected;
                    _currentPressure = projectedLevel;
                }

                long reclaimNeeded = mustSpill ? Math.Max(0, projected - _lowWatermarkBytes) : 0;
                IReadOnlyList<string> victims = mustSpill
                    ? SelectVictimsUnsafe(reclaimNeeded)
                    : Array.Empty<string>();

                if (mustSpill)
                {
                    _totalSpillTriggers++;
                }

                double ratio = (double)projected / _maxBudgetBytes;
                return new SpillTriggerDecision(
                    mustSpill,
                    projectedLevel,
                    _currentUsedBytes,
                    projected,
                    reclaimNeeded,
                    ratio,
                    victims);
            }
        }

        public void Release(string operatorId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Release bytes cannot be negative.");
            }

            lock (_sync)
            {
                OperatorAccount account = GetAccountUnsafe(operatorId);
                long released = Math.Min(account.ReservedBytes, bytes);
                account.ReservedBytes -= released;
                _currentUsedBytes = Math.Max(0, _currentUsedBytes - released);
                UpdatePressureLevelUnsafe();
            }
        }

        public long GetOperatorUsage(string operatorId)
        {
            lock (_sync)
            {
                return GetAccountUnsafe(operatorId).ReservedBytes;
            }
        }

        public IReadOnlyList<string> SelectSpillVictims(long bytesNeeded)
        {
            if (bytesNeeded < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytesNeeded), "Bytes needed cannot be negative.");
            }

            lock (_sync)
            {
                return SelectVictimsUnsafe(bytesNeeded);
            }
        }

        public MemoryBudgetSnapshot GetSnapshot()
        {
            lock (_sync)
            {
                return new MemoryBudgetSnapshot(
                    _maxBudgetBytes,
                    _currentUsedBytes,
                    _highWatermarkBytes,
                    _lowWatermarkBytes,
                    _currentPressure,
                    _accounts.Count,
                    _totalSpillTriggers);
            }
        }

        private IReadOnlyList<string> SelectVictimsUnsafe(long bytesNeeded)
        {
            if (bytesNeeded == 0)
            {
                return Array.Empty<string>();
            }

            var candidates = _accounts.Values
                .Where(a => a.IsSpillable && a.ReservedBytes > 0)
                .OrderByDescending(a => a.ReservedBytes)
                .ThenBy(a => a.Priority)
                .ThenBy(a => a.OperatorId, StringComparer.Ordinal);

            var selected = new List<string>();
            long accumulated = 0;
            foreach (OperatorAccount candidate in candidates)
            {
                selected.Add(candidate.OperatorId);
                accumulated += candidate.ReservedBytes;
                if (accumulated >= bytesNeeded)
                {
                    break;
                }
            }

            return selected;
        }

        private SpillPressureLevel ComputePressureLevel(long usedBytes)
        {
            if (usedBytes >= _criticalThresholdBytes)
            {
                return SpillPressureLevel.Critical;
            }
            if (usedBytes >= _highWatermarkBytes)
            {
                return SpillPressureLevel.SpillRecommended;
            }
            if (_currentPressure != SpillPressureLevel.Normal && usedBytes > _lowWatermarkBytes)
            {
                return SpillPressureLevel.SpillRecommended;
            }

            return SpillPressureLevel.Normal;
        }

        private void UpdatePressureLevelUnsafe()
        {
            _currentPressure = ComputePressureLevel(_currentUsedBytes);
        }

        private OperatorAccount GetAccountUnsafe(string operatorId)
        {
            if (string.IsNullOrWhiteSpace(operatorId))
            {
                throw new ArgumentException("Operator ID cannot be empty.", nameof(operatorId));
            }
            if (!_accounts.TryGetValue(operatorId, out OperatorAccount? account))
            {
                throw new KeyNotFoundException($"Operator '{operatorId}' is not registered.");
            }

            return account;
        }
    }
}
