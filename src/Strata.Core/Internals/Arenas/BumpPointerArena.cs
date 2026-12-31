using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Internals.Arenas;

public readonly record struct ArenaCheckpoint(int ChunkIndex, int Offset, long BytesAllocated);

public sealed class BumpPointerArena : IDisposable
{
    private readonly List<byte[]> _chunks = new();
    private readonly int _defaultChunkSize;
    private readonly long? _maxTotalBytes;
    private int _currentChunkIndex;
    private int _currentOffset;
    private long _bytesAllocated;
    private long _bytesCommitted;
    private bool _disposed;

    public BumpPointerArena(int defaultChunkSize = 65536, long? maxTotalBytes = null)
    {
        if (defaultChunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultChunkSize), "Default chunk size must be positive.");
        }

        if (maxTotalBytes.HasValue && maxTotalBytes.Value < defaultChunkSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTotalBytes),
                "Max total bytes must be greater than or equal to the default chunk size.");
        }

        _defaultChunkSize = defaultChunkSize;
        _maxTotalBytes = maxTotalBytes;
        AllocateChunk(_defaultChunkSize);
    }

    public int DefaultChunkSize => _defaultChunkSize;

    public long? MaxTotalBytes => _maxTotalBytes;

    public long BytesAllocated => _bytesAllocated;

    public long BytesCommitted => _bytesCommitted;

    public int ChunkCount => _chunks.Count;

    public bool IsDisposed => _disposed;

    public int ActiveChunkRemaining
    {
        get
        {
            ThrowIfDisposed();
            return _chunks[_currentChunkIndex].Length - _currentOffset;
        }
    }

    public Span<byte> Allocate(int byteCount, int alignment = 8)
    {
        return AllocateMemory(byteCount, alignment).Span;
    }

    public Span<byte> AllocateZeroed(int byteCount, int alignment = 8)
    {
        Span<byte> slice = Allocate(byteCount, alignment);
        slice.Clear();
        return slice;
    }

    public Memory<byte> AllocateMemory(int byteCount, int alignment = 8)
    {
        ThrowIfDisposed();
        ValidateAllocationArgs(byteCount, alignment);

        if (byteCount == 0)
        {
            return Memory<byte>.Empty;
        }

        byte[] chunk = _chunks[_currentChunkIndex];
        int alignedOffset = AlignUp(_currentOffset, alignment);

        if (alignedOffset <= chunk.Length && byteCount <= chunk.Length - alignedOffset)
        {
            _currentOffset = alignedOffset + byteCount;
            _bytesAllocated += byteCount;
            return chunk.AsMemory(alignedOffset, byteCount);
        }

        while (_currentChunkIndex + 1 < _chunks.Count)
        {
            _currentChunkIndex++;
            _currentOffset = 0;
            chunk = _chunks[_currentChunkIndex];
            alignedOffset = AlignUp(0, alignment);

            if (byteCount <= chunk.Length - alignedOffset)
            {
                _currentOffset = alignedOffset + byteCount;
                _bytesAllocated += byteCount;
                return chunk.AsMemory(alignedOffset, byteCount);
            }
        }

        int requiredSize = checked(byteCount + alignment - 1);
        int nextChunkSize = Math.Max(_defaultChunkSize, requiredSize);
        chunk = AllocateChunk(nextChunkSize);
        _currentChunkIndex = _chunks.Count - 1;
        _currentOffset = byteCount;
        _bytesAllocated += byteCount;
        return chunk.AsMemory(0, byteCount);
    }

    public ReadOnlySpan<byte> CopyOf(ReadOnlySpan<byte> source, int alignment = 1)
    {
        if (source.IsEmpty)
        {
            ThrowIfDisposed();
            ValidateAlignment(alignment);
            return ReadOnlySpan<byte>.Empty;
        }

        Span<byte> target = Allocate(source.Length, alignment);
        source.CopyTo(target);
        return target;
    }

    public ReadOnlySpan<byte> CopyUtf8(string value)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        Span<byte> target = Allocate(byteCount, alignment: 1);
        Encoding.UTF8.GetBytes(value.AsSpan(), target);
        return target;
    }

    public ArenaCheckpoint Save()
    {
        ThrowIfDisposed();
        return new ArenaCheckpoint(_currentChunkIndex, _currentOffset, _bytesAllocated);
    }

    public void Restore(ArenaCheckpoint checkpoint)
    {
        ThrowIfDisposed();

        if (checkpoint.ChunkIndex < 0 || checkpoint.ChunkIndex >= _chunks.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint chunk index is out of range.");
        }

        byte[] targetChunk = _chunks[checkpoint.ChunkIndex];
        if (checkpoint.Offset < 0 || checkpoint.Offset > targetChunk.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint offset is out of range.");
        }

        _currentChunkIndex = checkpoint.ChunkIndex;
        _currentOffset = checkpoint.Offset;
        _bytesAllocated = checkpoint.BytesAllocated;
    }

    public ArenaScope CreateScope()
    {
        return new ArenaScope(this, Save());
    }

    public void Reset(bool retainExtraChunks = false)
    {
        ThrowIfDisposed();

        if (!retainExtraChunks && _chunks.Count > 1)
        {
            long keptBytes = _chunks[0].Length;
            _chunks.RemoveRange(1, _chunks.Count - 1);
            _bytesCommitted = keptBytes;
        }

        _currentChunkIndex = 0;
        _currentOffset = 0;
        _bytesAllocated = 0;
    }

    public int TrimExcess()
    {
        ThrowIfDisposed();

        int removedCount = _chunks.Count - (_currentChunkIndex + 1);
        if (removedCount <= 0)
        {
            return 0;
        }

        for (int i = _currentChunkIndex + 1; i < _chunks.Count; i++)
        {
            _bytesCommitted -= _chunks[i].Length;
        }

        _chunks.RemoveRange(_currentChunkIndex + 1, removedCount);
        return removedCount;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _chunks.Clear();
        _currentChunkIndex = 0;
        _currentOffset = 0;
        _bytesAllocated = 0;
        _bytesCommitted = 0;
    }

    private byte[] AllocateChunk(int size)
    {
        if (_maxTotalBytes.HasValue && _bytesCommitted + size > _maxTotalBytes.Value)
        {
            throw new InvalidOperationException(
                $"Arena memory limit exceeded: committed {_bytesCommitted}, requested {size}, limit {_maxTotalBytes.Value}.");
        }

        byte[] chunk = new byte[size];
        _chunks.Add(chunk);
        _bytesCommitted += size;
        return chunk;
    }

    private static int AlignUp(int offset, int alignment)
    {
        int mask = alignment - 1;
        return (offset + mask) & ~mask;
    }

    private static void ValidateAllocationArgs(int byteCount, int alignment)
    {
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Byte count cannot be negative.");
        }

        ValidateAlignment(alignment);
    }

    private static void ValidateAlignment(int alignment)
    {
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public readonly struct ArenaScope : IDisposable
    {
        private readonly BumpPointerArena? _arena;
        private readonly ArenaCheckpoint _checkpoint;

        internal ArenaScope(BumpPointerArena arena, ArenaCheckpoint checkpoint)
        {
            _arena = arena;
            _checkpoint = checkpoint;
        }

        public void Dispose()
        {
            if (_arena is { IsDisposed: false })
            {
                _arena.Restore(_checkpoint);
            }
        }
    }
}
