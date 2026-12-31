using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Execution.Spill
{
    public enum ReclaimableOperatorState
    {
        Idle = 0,
        Running = 1,
        Spilling = 2,
        Spilled = 3,
        Completed = 4,
        Disposed = 5
    }

    public sealed record SpillArtifactInfo(string FilePath, long SizeBytes, DateTimeOffset RecordedUtc);

    public sealed record ReclaimableOperatorMetrics(
        string OperatorId,
        ReclaimableOperatorState State,
        long ReservedBytes,
        long PeakReservedBytes,
        long TotalBytesSpilled,
        int SpillCount,
        int ActiveArtifactCount,
        DateTimeOffset? LastSpillUtc);

    public abstract class ReclaimableOperatorBase : IDisposable
    {
        private readonly object _sync = new object();
        private readonly MemoryBudgetSpillTrigger? _budgetTrigger;
        private readonly List<SpillArtifactInfo> _artifacts = new List<SpillArtifactInfo>();
        private ReclaimableOperatorState _state = ReclaimableOperatorState.Idle;
        private long _reservedBytes;
        private long _peakReservedBytes;
        private long _totalBytesSpilled;
        private int _spillCount;
        private DateTimeOffset? _lastSpillUtc;
        private bool _isSpilling;

        protected ReclaimableOperatorBase(
            string operatorId,
            MemoryBudgetSpillTrigger? budgetTrigger = null,
            bool isSpillable = true,
            int spillPriority = 0)
        {
            if (string.IsNullOrWhiteSpace(operatorId))
            {
                throw new ArgumentException("Operator ID cannot be empty.", nameof(operatorId));
            }

            OperatorId = operatorId;
            _budgetTrigger = budgetTrigger;
            if (_budgetTrigger != null)
            {
                _budgetTrigger.RegisterOperator(OperatorId, isSpillable, spillPriority);
            }
        }

        public string OperatorId { get; }

        public ReclaimableOperatorState State
        {
            get
            {
                lock (_sync)
                {
                    return _state;
                }
            }
        }

        public long ReclaimableBytes
        {
            get
            {
                lock (_sync)
                {
                    if (_state == ReclaimableOperatorState.Disposed || _state == ReclaimableOperatorState.Completed)
                    {
                        return 0;
                    }
                }

                return Math.Max(0, EstimateReclaimableBytes());
            }
        }

        protected void MarkRunning()
        {
            lock (_sync)
            {
                ThrowIfDisposedOrCompletedUnsafe();
                if (_state == ReclaimableOperatorState.Idle || _state == ReclaimableOperatorState.Spilled)
                {
                    TransitionStateUnsafe(ReclaimableOperatorState.Running);
                }
            }
        }

        protected void ReserveMemory(long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Bytes cannot be negative.");
            }

            lock (_sync)
            {
                ThrowIfDisposedOrCompletedUnsafe();
                if (_budgetTrigger != null)
                {
                    _budgetTrigger.ReserveOrTrigger(OperatorId, bytes);
                }

                _reservedBytes += bytes;
                if (_reservedBytes > _peakReservedBytes)
                {
                    _peakReservedBytes = _reservedBytes;
                }
            }
        }

        protected void ReleaseMemory(long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Bytes cannot be negative.");
            }

            lock (_sync)
            {
                long actual = Math.Min(_reservedBytes, bytes);
                _reservedBytes -= actual;
                if (_budgetTrigger != null && actual > 0)
                {
                    _budgetTrigger.Release(OperatorId, actual);
                }
            }
        }

        public long TryReclaimMemory(long targetBytes)
        {
            if (targetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetBytes), "Target bytes must be positive.");
            }

            ReclaimableOperatorState previousState;
            lock (_sync)
            {
                if (_state == ReclaimableOperatorState.Disposed || _state == ReclaimableOperatorState.Completed)
                {
                    return 0;
                }

                if (_isSpilling)
                {
                    return 0;
                }

                _isSpilling = true;
                previousState = _state;
                TransitionStateUnsafe(ReclaimableOperatorState.Spilling);
            }

            long freed = 0;
            bool succeeded = false;
            try
            {
                freed = Math.Max(0, SpillCore(targetBytes));
                succeeded = true;
                return freed;
            }
            finally
            {
                lock (_sync)
                {
                    _isSpilling = false;
                    if (succeeded && freed > 0)
                    {
                        _spillCount++;
                        _totalBytesSpilled += freed;
                        _lastSpillUtc = DateTimeOffset.UtcNow;
                        long actualReleased = Math.Min(_reservedBytes, freed);
                        _reservedBytes -= actualReleased;
                        if (_budgetTrigger != null && actualReleased > 0)
                        {
                            _budgetTrigger.Release(OperatorId, actualReleased);
                        }

                        if (_state == ReclaimableOperatorState.Spilling)
                        {
                            TransitionStateUnsafe(ReclaimableOperatorState.Spilled);
                        }
                    }
                    else if (_state == ReclaimableOperatorState.Spilling)
                    {
                        TransitionStateUnsafe(previousState);
                    }
                }
            }
        }

        protected void RegisterSpillArtifact(string filePath, long sizeBytes)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path cannot be empty.", nameof(filePath));
            }
            if (sizeBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Artifact size cannot be negative.");
            }

            lock (_sync)
            {
                _artifacts.Add(new SpillArtifactInfo(filePath, sizeBytes, DateTimeOffset.UtcNow));
            }
        }

        public IReadOnlyList<SpillArtifactInfo> GetSpillArtifacts()
        {
            lock (_sync)
            {
                return _artifacts.ToList();
            }
        }

        public void Complete()
        {
            lock (_sync)
            {
                if (_state == ReclaimableOperatorState.Disposed || _state == ReclaimableOperatorState.Completed)
                {
                    return;
                }

                TransitionStateUnsafe(ReclaimableOperatorState.Completed);
                if (_reservedBytes > 0)
                {
                    long pending = _reservedBytes;
                    _reservedBytes = 0;
                    _budgetTrigger?.Release(OperatorId, pending);
                }
            }
        }

        public ReclaimableOperatorMetrics GetMetrics()
        {
            lock (_sync)
            {
                return new ReclaimableOperatorMetrics(
                    OperatorId,
                    _state,
                    _reservedBytes,
                    _peakReservedBytes,
                    _totalBytesSpilled,
                    _spillCount,
                    _artifacts.Count,
                    _lastSpillUtc);
            }
        }

        protected int CleanupSpillArtifacts()
        {
            List<SpillArtifactInfo> toDelete;
            lock (_sync)
            {
                toDelete = _artifacts.ToList();
                _artifacts.Clear();
            }

            int deleted = 0;
            foreach (SpillArtifactInfo artifact in toDelete)
            {
                try
                {
                    if (File.Exists(artifact.FilePath))
                    {
                        File.Delete(artifact.FilePath);
                        deleted++;
                    }
                }
                catch (IOException)
                {
                    // Ignore transient cleanup failures.
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore permission errors during teardown.
                }
            }

            return deleted;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }

            bool shouldCleanup;
            lock (_sync)
            {
                if (_state == ReclaimableOperatorState.Disposed)
                {
                    return;
                }

                shouldCleanup = true;
                TransitionStateUnsafe(ReclaimableOperatorState.Disposed);
                if (_reservedBytes > 0)
                {
                    long pending = _reservedBytes;
                    _reservedBytes = 0;
                    _budgetTrigger?.Release(OperatorId, pending);
                }

                _budgetTrigger?.UnregisterOperator(OperatorId);
            }

            if (shouldCleanup)
            {
                CleanupSpillArtifacts();
            }
        }

        protected abstract long SpillCore(long targetBytesToReclaim);

        protected abstract long EstimateReclaimableBytes();

        protected virtual void OnSpillStateChanged(ReclaimableOperatorState previous, ReclaimableOperatorState current)
        {
        }

        private void TransitionStateUnsafe(ReclaimableOperatorState next)
        {
            if (_state == next)
            {
                return;
            }

            ReclaimableOperatorState previous = _state;
            _state = next;
            OnSpillStateChanged(previous, next);
        }

        private void ThrowIfDisposedOrCompletedUnsafe()
        {
            if (_state == ReclaimableOperatorState.Disposed)
            {
                throw new ObjectDisposedException(OperatorId);
            }
            if (_state == ReclaimableOperatorState.Completed)
            {
                throw new InvalidOperationException($"Operator '{OperatorId}' has already completed.");
            }
        }
    }
}
