using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.Vectorized
{
    public enum SpillState
    {
        InMemory,
        Spilling,
        FullySpilled
    }

    public readonly record struct SpillPartitionInfo(
        int PartitionId,
        long InMemoryBytes,
        long SpilledBytes,
        int SpillGeneration,
        bool IsSpilled);

    public readonly record struct SpillDecision(
        bool ShouldSpill,
        int TargetPartitionId,
        long BytesToEvict,
        string Reason);

    public sealed class PipelineBreakerSpillCtrl
    {
        private sealed class PartitionEntry
        {
            public int PartitionId { get; }
            public long InMemoryBytes { get; set; }
            public long SpilledBytes { get; set; }
            public int SpillGeneration { get; set; }
            public Queue<byte[]> SpillChunks { get; } = new();

            public PartitionEntry(int partitionId)
            {
                PartitionId = partitionId;
            }
        }

        private readonly Dictionary<int, PartitionEntry> _partitions = new();
        private readonly long _highWatermarkBytes;
        private readonly long _lowWatermarkBytes;

        public long MemoryBudgetBytes { get; }
        public double HighWatermarkRatio { get; }
        public double LowWatermarkRatio { get; }
        public long CurrentMemoryBytes { get; private set; }
        public long ActiveSpilledBytes { get; private set; }
        public long TotalSpilledBytes { get; private set; }
        public long PeakMemoryBytes { get; private set; }
        public int SpillCount { get; private set; }
        public int ReloadCount { get; private set; }

        public SpillState State
        {
            get
            {
                if (ActiveSpilledBytes == 0)
                {
                    return SpillState.InMemory;
                }

                return CurrentMemoryBytes == 0 ? SpillState.FullySpilled : SpillState.Spilling;
            }
        }

        public PipelineBreakerSpillCtrl(
            long memoryBudgetBytes,
            double highWatermarkRatio = 0.85,
            double lowWatermarkRatio = 0.60)
        {
            if (memoryBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(memoryBudgetBytes), "Memory budget must be positive.");
            }

            if (lowWatermarkRatio <= 0.0 || lowWatermarkRatio >= highWatermarkRatio || highWatermarkRatio > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(lowWatermarkRatio),
                    "Watermarks must satisfy 0 < lowWatermarkRatio < highWatermarkRatio <= 1.0.");
            }

            MemoryBudgetBytes = memoryBudgetBytes;
            HighWatermarkRatio = highWatermarkRatio;
            LowWatermarkRatio = lowWatermarkRatio;
            _highWatermarkBytes = (long)Math.Ceiling(memoryBudgetBytes * highWatermarkRatio);
            _lowWatermarkBytes = (long)Math.Floor(memoryBudgetBytes * lowWatermarkRatio);
        }

        public void RegisterPartition(int partitionId)
        {
            if (_partitions.ContainsKey(partitionId))
            {
                throw new ArgumentException($"Partition {partitionId} is already registered.", nameof(partitionId));
            }

            _partitions[partitionId] = new PartitionEntry(partitionId);
        }

        public void RecordAllocation(int partitionId, long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), "Allocation bytes cannot be negative.");
            }

            PartitionEntry entry = GetPartitionEntry(partitionId);
            entry.InMemoryBytes += bytes;
            CurrentMemoryBytes += bytes;
            if (CurrentMemoryBytes > PeakMemoryBytes)
            {
                PeakMemoryBytes = CurrentMemoryBytes;
            }
        }

        public SpillDecision EvaluateSpillNeed()
        {
            if (CurrentMemoryBytes < _highWatermarkBytes)
            {
                return new SpillDecision(false, -1, 0L, "Below high watermark.");
            }

            PartitionEntry? victim = null;
            foreach (PartitionEntry entry in _partitions.Values)
            {
                if (entry.InMemoryBytes <= 0)
                {
                    continue;
                }

                if (victim is null || entry.InMemoryBytes > victim.InMemoryBytes ||
                    (entry.InMemoryBytes == victim.InMemoryBytes && entry.PartitionId < victim.PartitionId))
                {
                    victim = entry;
                }
            }

            if (victim is null)
            {
                return new SpillDecision(false, -1, 0L, "No in-memory partition available to spill.");
            }

            long excess = Math.Max(0L, CurrentMemoryBytes - _lowWatermarkBytes);
            long bytesToEvict = Math.Min(victim.InMemoryBytes, excess);
            return new SpillDecision(
                true,
                victim.PartitionId,
                bytesToEvict,
                $"Memory {CurrentMemoryBytes} >= high watermark {_highWatermarkBytes}.");
        }

        public void SpillPartition(int partitionId, ReadOnlyMemory<byte> serializedData)
        {
            if (serializedData.IsEmpty)
            {
                throw new ArgumentException("Spill payload cannot be empty.", nameof(serializedData));
            }

            PartitionEntry entry = GetPartitionEntry(partitionId);
            long bytes = serializedData.Length;
            long released = Math.Min(entry.InMemoryBytes, bytes);

            entry.InMemoryBytes -= released;
            CurrentMemoryBytes -= released;
            entry.SpilledBytes += bytes;
            entry.SpillGeneration++;
            entry.SpillChunks.Enqueue(serializedData.ToArray());

            ActiveSpilledBytes += bytes;
            TotalSpilledBytes += bytes;
            SpillCount++;
        }

        public bool TryReloadPartition(int partitionId, out byte[]? data)
        {
            PartitionEntry entry = GetPartitionEntry(partitionId);
            if (entry.SpillChunks.Count == 0)
            {
                data = null;
                return false;
            }

            byte[] chunk = entry.SpillChunks.Dequeue();
            long bytes = chunk.Length;
            entry.SpilledBytes -= bytes;
            ActiveSpilledBytes -= bytes;
            entry.InMemoryBytes += bytes;
            CurrentMemoryBytes += bytes;
            if (CurrentMemoryBytes > PeakMemoryBytes)
            {
                PeakMemoryBytes = CurrentMemoryBytes;
            }

            ReloadCount++;
            data = chunk;
            return true;
        }

        public void ReleasePartition(int partitionId)
        {
            PartitionEntry entry = GetPartitionEntry(partitionId);
            CurrentMemoryBytes -= entry.InMemoryBytes;
            ActiveSpilledBytes -= entry.SpilledBytes;
            entry.InMemoryBytes = 0;
            entry.SpilledBytes = 0;
            entry.SpillChunks.Clear();
            _partitions.Remove(partitionId);
        }

        public SpillPartitionInfo GetPartitionInfo(int partitionId)
        {
            PartitionEntry entry = GetPartitionEntry(partitionId);
            return new SpillPartitionInfo(
                entry.PartitionId,
                entry.InMemoryBytes,
                entry.SpilledBytes,
                entry.SpillGeneration,
                entry.SpillChunks.Count > 0);
        }

        public void Reset()
        {
            _partitions.Clear();
            CurrentMemoryBytes = 0;
            ActiveSpilledBytes = 0;
            TotalSpilledBytes = 0;
            PeakMemoryBytes = 0;
            SpillCount = 0;
            ReloadCount = 0;
        }

        private PartitionEntry GetPartitionEntry(int partitionId)
        {
            if (!_partitions.TryGetValue(partitionId, out PartitionEntry? entry))
            {
                throw new KeyNotFoundException($"Partition {partitionId} is not registered.");
            }

            return entry;
        }
    }
}
