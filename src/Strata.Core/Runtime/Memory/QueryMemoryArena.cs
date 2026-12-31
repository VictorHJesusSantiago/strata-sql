using System;
using System.Collections.Generic;

namespace Strata.Core.Runtime.Memory;

public readonly record struct ArenaCheckpoint(int Generation, int BlockIndex, int BlockOffset, long UsedBytes, int LargeBlockCount);

public readonly struct ArenaSlice
{
    private readonly byte[]? _buffer;

    internal ArenaSlice(byte[] buffer, int offset, int length)
    {
        _buffer = buffer;
        Offset = offset;
        Length = length;
    }

    public byte[] Buffer => _buffer ?? Array.Empty<byte>();
    public int Offset { get; }
    public int Length { get; }
    public bool IsEmpty => Length == 0;

    public Span<byte> AsSpan() => _buffer is null ? Span<byte>.Empty : _buffer.AsSpan(Offset, Length);
    public Memory<byte> AsMemory() => _buffer is null ? Memory<byte>.Empty : _buffer.AsMemory(Offset, Length);
}

public sealed class ArenaAllocationException : InvalidOperationException
{
    public ArenaAllocationException(string message, long requestedBytes, long currentUsedBytes, long hardLimitBytes)
        : base(message)
    {
        RequestedBytes = requestedBytes;
        CurrentUsedBytes = currentUsedBytes;
        HardLimitBytes = hardLimitBytes;
    }

    public long RequestedBytes { get; }
    public long CurrentUsedBytes { get; }
    public long HardLimitBytes { get; }
}

public sealed class QueryMemoryArena : IDisposable
{
    private sealed class Block
    {
        public Block(int size) => Data = new byte[size];
        public byte[] Data { get; }
        public int Offset { get; set; }
        public int Remaining => Data.Length - Offset;
    }

    private readonly List<Block> _blocks = new();
    private readonly List<byte[]> _largeBlocks = new();
    private readonly int _initialBlockSize;
    private readonly int _maxBlockSize;
    private int _currentBlockIndex;
    private bool _disposed;

    public QueryMemoryArena(
        string queryId,
        int initialBlockSize = 4096,
        int maxBlockSize = 1024 * 1024,
        long hardLimitBytes = 64L * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(queryId))
            throw new ArgumentException("Query ID must not be empty.", nameof(queryId));
        if (initialBlockSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(initialBlockSize), "Initial block size must be positive.");
        if (maxBlockSize < initialBlockSize)
            throw new ArgumentOutOfRangeException(nameof(maxBlockSize), "Max block size must be >= initial block size.");
        if (hardLimitBytes < initialBlockSize)
            throw new ArgumentOutOfRangeException(nameof(hardLimitBytes), "Hard limit must be >= initial block size.");

        QueryId = queryId;
        _initialBlockSize = initialBlockSize;
        _maxBlockSize = maxBlockSize;
        HardLimitBytes = hardLimitBytes;
        _blocks.Add(new Block(initialBlockSize));
        ReservedBytes = initialBlockSize;
    }

    public string QueryId { get; }
    public long HardLimitBytes { get; }
    public long UsedBytes { get; private set; }
    public long ReservedBytes { get; private set; }
    public long PeakUsedBytes { get; private set; }
    public int BlockCount => _blocks.Count;
    public int LargeBlockCount => _largeBlocks.Count;
    public int AllocationCount { get; private set; }
    public int Generation { get; private set; }
    public bool IsDisposed => _disposed;

    public ArenaSlice Allocate(int sizeBytes, int alignment = 8)
    {
        ThrowIfDisposed();
        ValidateAlignment(alignment);
        if (sizeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Allocation size cannot be negative.");
        if (sizeBytes == 0)
            return new ArenaSlice(Array.Empty<byte>(), 0, 0);

        if (sizeBytes > _maxBlockSize)
            return AllocateLarge(sizeBytes);

        Block block = _blocks[_currentBlockIndex];
        int alignedOffset = AlignUp(block.Offset, alignment);
        if (alignedOffset > block.Data.Length || block.Data.Length - alignedOffset < sizeBytes)
        {
            block = MoveToNextBlock(sizeBytes, alignment);
            alignedOffset = AlignUp(block.Offset, alignment);
        }

        int padding = alignedOffset - block.Offset;
        long delta = (long)padding + sizeBytes;
        EnsureWithinHardLimit(delta);

        block.Offset = alignedOffset + sizeBytes;
        UsedBytes += delta;
        UpdatePeak();
        AllocationCount++;
        return new ArenaSlice(block.Data, alignedOffset, sizeBytes);
    }

    public ArenaSlice AllocateZeroed(int sizeBytes, int alignment = 8)
    {
        ArenaSlice slice = Allocate(sizeBytes, alignment);
        slice.AsSpan().Clear();
        return slice;
    }

    public ArenaSlice AllocateCopy(ReadOnlySpan<byte> source, int alignment = 8)
    {
        ArenaSlice slice = Allocate(source.Length, alignment);
        source.CopyTo(slice.AsSpan());
        return slice;
    }

    public ArenaCheckpoint SaveCheckpoint()
    {
        ThrowIfDisposed();
        Block current = _blocks[_currentBlockIndex];
        return new ArenaCheckpoint(Generation, _currentBlockIndex, current.Offset, UsedBytes, _largeBlocks.Count);
    }

    public void Rollback(ArenaCheckpoint checkpoint)
    {
        ThrowIfDisposed();
        if (checkpoint.Generation != Generation)
            throw new InvalidOperationException("Checkpoint is stale and does not match the current arena generation.");
        if (checkpoint.BlockIndex < 0 || checkpoint.BlockIndex > _currentBlockIndex)
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint block index is invalid.");
        if (checkpoint.BlockOffset < 0 || checkpoint.BlockOffset > _blocks[checkpoint.BlockIndex].Data.Length)
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint block offset is invalid.");
        if (checkpoint.LargeBlockCount < 0 || checkpoint.LargeBlockCount > _largeBlocks.Count)
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint large block count is invalid.");
        if (checkpoint.BlockIndex == _currentBlockIndex && checkpoint.BlockOffset > _blocks[_currentBlockIndex].Offset)
            throw new InvalidOperationException("Checkpoint cannot roll forward past the current offset.");

        for (int i = checkpoint.BlockIndex + 1; i <= _currentBlockIndex; i++)
            _blocks[i].Offset = 0;

        while (_largeBlocks.Count > checkpoint.LargeBlockCount)
        {
            int last = _largeBlocks.Count - 1;
            ReservedBytes -= _largeBlocks[last].Length;
            _largeBlocks.RemoveAt(last);
        }

        _currentBlockIndex = checkpoint.BlockIndex;
        _blocks[_currentBlockIndex].Offset = checkpoint.BlockOffset;
        UsedBytes = checkpoint.UsedBytes;
    }

    public void Reset(bool releaseExtraBlocks = false)
    {
        ThrowIfDisposed();
        Generation++;
        foreach (Block block in _blocks)
            block.Offset = 0;

        foreach (byte[] large in _largeBlocks)
            ReservedBytes -= large.Length;
        _largeBlocks.Clear();

        _currentBlockIndex = 0;
        UsedBytes = 0;

        if (releaseExtraBlocks)
            TrimExcessBlocks();
    }

    public int TrimExcessBlocks()
    {
        ThrowIfDisposed();
        int removed = 0;
        while (_blocks.Count - 1 > _currentBlockIndex)
        {
            int last = _blocks.Count - 1;
            ReservedBytes -= _blocks[last].Data.Length;
            _blocks.RemoveAt(last);
            removed++;
        }
        return removed;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _blocks.Clear();
        _largeBlocks.Clear();
        UsedBytes = 0;
        ReservedBytes = 0;
    }

    private ArenaSlice AllocateLarge(int sizeBytes)
    {
        EnsureWithinHardLimit(sizeBytes);
        byte[] buffer = new byte[sizeBytes];
        _largeBlocks.Add(buffer);
        ReservedBytes += sizeBytes;
        UsedBytes += sizeBytes;
        UpdatePeak();
        AllocationCount++;
        return new ArenaSlice(buffer, 0, sizeBytes);
    }

    private Block MoveToNextBlock(int sizeBytes, int alignment)
    {
        if (_currentBlockIndex + 1 < _blocks.Count)
        {
            Block existing = _blocks[_currentBlockIndex + 1];
            int existingAligned = AlignUp(0, alignment);
            if (existing.Data.Length - existingAligned >= sizeBytes)
            {
                _currentBlockIndex++;
                existing.Offset = 0;
                return existing;
            }
        }

        int prevSize = _blocks[_currentBlockIndex].Data.Length;
        long grownSize = Math.Min((long)prevSize * 2, _maxBlockSize);
        int needed = checked(sizeBytes + alignment - 1);
        int nextSize = (int)Math.Min(_maxBlockSize, Math.Max(grownSize, needed));
        if (nextSize < sizeBytes)
            nextSize = sizeBytes;

        Block next = new(nextSize);
        _blocks.Insert(_currentBlockIndex + 1, next);
        _currentBlockIndex++;
        ReservedBytes += nextSize;
        return next;
    }

    private void EnsureWithinHardLimit(long additionalBytes)
    {
        if (UsedBytes + additionalBytes > HardLimitBytes)
        {
            throw new ArenaAllocationException(
                $"Arena '{QueryId}' exceeded hard limit of {HardLimitBytes} bytes.",
                additionalBytes,
                UsedBytes,
                HardLimitBytes);
        }
    }

    private void UpdatePeak()
    {
        if (UsedBytes > PeakUsedBytes)
            PeakUsedBytes = UsedBytes;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(QueryMemoryArena));
    }

    private static void ValidateAlignment(int alignment)
    {
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
    }

    private static int AlignUp(int offset, int alignment)
    {
        int mask = alignment - 1;
        return (offset + mask) & ~mask;
    }
}
