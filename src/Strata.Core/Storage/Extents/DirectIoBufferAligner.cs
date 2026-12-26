using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Strata.Core.Storage.Extents;

public readonly record struct AlignedTransferPlan(
    long RequestedOffset,
    int RequestedLength,
    long AlignedOffset,
    int AlignedLength,
    int LeadingPadBytes,
    int TrailingPadBytes,
    int SectorCount,
    bool RequiresBounceBuffer);

public sealed class AlignedIoBuffer : IDisposable
{
    private readonly byte[] _backing;
    private readonly int _startOffset;
    private readonly int _length;
    private readonly int _alignment;
    private GCHandle _pinHandle;
    private readonly ulong _alignedAddress;
    private bool _disposed;

    internal AlignedIoBuffer(int usableLength, int alignment, bool zeroInitialize)
    {
        _alignment = alignment;
        _length = usableLength;
        _backing = new byte[usableLength + alignment - 1];
        _pinHandle = GCHandle.Alloc(_backing, GCHandleType.Pinned);

        ulong rawAddress = unchecked((ulong)_pinHandle.AddrOfPinnedObject().ToInt64());
        ulong mask = (ulong)alignment - 1UL;
        _startOffset = (int)(((ulong)alignment - (rawAddress & mask)) & mask);
        _alignedAddress = rawAddress + (ulong)_startOffset;

        if (zeroInitialize)
        {
            _backing.AsSpan(_startOffset, _length).Clear();
        }
    }

    ~AlignedIoBuffer()
    {
        ReleasePin();
    }

    public int Alignment => _alignment;
    public int Length => _length;

    public ulong AlignedAddress
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _alignedAddress;
        }
    }

    public bool IsAddressAligned
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_alignedAddress & ((ulong)_alignment - 1UL)) == 0UL;
        }
    }

    public Span<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _backing.AsSpan(_startOffset, _length);
        }
    }

    public Memory<byte> Memory
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Memory<byte>(_backing, _startOffset, _length);
        }
    }

    public ArraySegment<byte> Segment
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new ArraySegment<byte>(_backing, _startOffset, _length);
        }
    }

    public void Clear()
    {
        Span.Clear();
    }

    public void Dispose()
    {
        ReleasePin();
        GC.SuppressFinalize(this);
    }

    private void ReleasePin()
    {
        if (_disposed)
        {
            return;
        }
        if (_pinHandle.IsAllocated)
        {
            _pinHandle.Free();
        }
        _disposed = true;
    }
}

public sealed class DirectIoBufferAligner
{
    public const int MinimumSectorSize = 512;
    public const int DefaultSectorSize = 4096;

    private readonly int _sectorSize;

    public DirectIoBufferAligner(int sectorSize = DefaultSectorSize)
    {
        if (sectorSize < MinimumSectorSize || !BitOperations.IsPow2(sectorSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(sectorSize),
                "Sector size must be a power of two >= 512.");
        }
        _sectorSize = sectorSize;
    }

    public int SectorSize => _sectorSize;

    public long AlignDown(long value)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Offset cannot be negative.");
        }
        long mask = _sectorSize - 1L;
        return value & ~mask;
    }

    public long AlignUp(long value)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Value cannot be negative.");
        }
        long mask = _sectorSize - 1L;
        if (value > long.MaxValue - mask)
        {
            throw new OverflowException("Aligned value overflows Int64.");
        }
        return (value + mask) & ~mask;
    }

    public int AlignLengthUp(int byteLength)
    {
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length cannot be negative.");
        }
        long aligned = AlignUp(byteLength);
        if (aligned > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Aligned length exceeds Int32 range.");
        }
        return (int)aligned;
    }

    public bool IsAlignedOffset(long fileOffset) => fileOffset >= 0 && (fileOffset & (_sectorSize - 1L)) == 0L;

    public bool IsAlignedLength(int byteLength) => byteLength >= 0 && (byteLength & (_sectorSize - 1)) == 0;

    public bool IsMemoryAligned(nint address)
    {
        ulong unsignedAddr = unchecked((ulong)address.ToInt64());
        return (unsignedAddr & ((ulong)_sectorSize - 1UL)) == 0UL;
    }

    public AlignedIoBuffer AllocateAlignedBuffer(int requestedBytes, bool zeroInitialize = true)
    {
        if (requestedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedBytes), "Buffer size must be positive.");
        }
        int alignedLength = AlignLengthUp(requestedBytes);
        return new AlignedIoBuffer(alignedLength, _sectorSize, zeroInitialize);
    }

    public AlignedTransferPlan PlanTransfer(long fileOffset, int byteLength)
    {
        if (fileOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileOffset), "File offset cannot be negative.");
        }
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length cannot be negative.");
        }
        if (byteLength == 0)
        {
            long zeroAligned = AlignDown(fileOffset);
            return new AlignedTransferPlan(fileOffset, 0, zeroAligned, 0, 0, 0, 0, false);
        }

        long alignedOffset = AlignDown(fileOffset);
        int leadingPad = (int)(fileOffset - alignedOffset);
        long alignedEnd = AlignUp(fileOffset + byteLength);
        long alignedSpan = alignedEnd - alignedOffset;
        if (alignedSpan > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Aligned transfer exceeds Int32 range.");
        }

        int alignedLength = (int)alignedSpan;
        int trailingPad = alignedLength - leadingPad - byteLength;
        int sectorCount = alignedLength / _sectorSize;
        bool requiresBounce = leadingPad > 0 || trailingPad > 0 || !IsAlignedLength(byteLength);

        return new AlignedTransferPlan(
            fileOffset,
            byteLength,
            alignedOffset,
            alignedLength,
            leadingPad,
            trailingPad,
            sectorCount,
            requiresBounce);
    }

    public IReadOnlyList<AlignedTransferPlan> SplitIntoAlignedChunks(
        long fileOffset,
        int totalBytes,
        int maxAlignedChunkBytes)
    {
        if (fileOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileOffset), "File offset cannot be negative.");
        }
        if (totalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), "Total bytes cannot be negative.");
        }
        if (maxAlignedChunkBytes < _sectorSize || !IsAlignedLength(maxAlignedChunkBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxAlignedChunkBytes),
                $"Chunk size must be a positive multiple of {_sectorSize}.");
        }
        if (totalBytes == 0)
        {
            return Array.Empty<AlignedTransferPlan>();
        }

        List<AlignedTransferPlan> chunks = new();
        long cursor = fileOffset;
        int remaining = totalBytes;
        while (remaining > 0)
        {
            int leading = (int)(cursor - AlignDown(cursor));
            int maxPayloadInChunk = maxAlignedChunkBytes - leading;
            int chunkPayload = Math.Min(remaining, maxPayloadInChunk);
            chunks.Add(PlanTransfer(cursor, chunkPayload));
            cursor += chunkPayload;
            remaining -= chunkPayload;
        }
        return chunks;
    }

    public int ReadAligned(Stream stream, long fileOffset, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("Stream must support seeking and reading.", nameof(stream));
        }

        AlignedTransferPlan plan = PlanTransfer(fileOffset, destination.Length);
        if (plan.RequestedLength == 0 || fileOffset >= stream.Length)
        {
            return 0;
        }

        using AlignedIoBuffer bounce = new(plan.AlignedLength, _sectorSize, zeroInitialize: true);
        stream.Seek(plan.AlignedOffset, SeekOrigin.Begin);
        int readFromStream = stream.ReadAtLeast(
            bounce.Span,
            bounce.Length,
            throwOnEndOfStream: false);

        int availableFromRequested = Math.Max(0, readFromStream - plan.LeadingPadBytes);
        int toCopy = Math.Min(destination.Length, availableFromRequested);
        if (toCopy > 0)
        {
            bounce.Span.Slice(plan.LeadingPadBytes, toCopy).CopyTo(destination);
        }
        return toCopy;
    }

    public void ReadExactAligned(Stream stream, long fileOffset, Span<byte> destination)
    {
        int read = ReadAligned(stream, fileOffset, destination);
        if (read < destination.Length)
        {
            throw new EndOfStreamException(
                $"Expected {destination.Length} bytes at offset {fileOffset}, read {read} bytes.");
        }
    }

    public void WriteAligned(Stream stream, long fileOffset, ReadOnlySpan<byte> source)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite || !stream.CanSeek)
        {
            throw new ArgumentException("Stream must support seeking and writing.", nameof(stream));
        }

        AlignedTransferPlan plan = PlanTransfer(fileOffset, source.Length);
        if (plan.RequestedLength == 0)
        {
            return;
        }

        using AlignedIoBuffer bounce = new(plan.AlignedLength, _sectorSize, zeroInitialize: true);
        long existingLength = stream.Length;

        if (plan.LeadingPadBytes > 0 && plan.AlignedOffset < existingLength)
        {
            if (!stream.CanRead)
            {
                throw new InvalidOperationException("Unaligned leading write requires a readable stream for RMW.");
            }
            stream.Seek(plan.AlignedOffset, SeekOrigin.Begin);
            stream.ReadAtLeast(bounce.Span[.._sectorSize], _sectorSize, throwOnEndOfStream: false);
        }

        if (plan.TrailingPadBytes > 0)
        {
            long lastSectorOffset = plan.AlignedOffset + plan.AlignedLength - _sectorSize;
            bool alreadyReadSingleSector = plan.LeadingPadBytes > 0 && lastSectorOffset == plan.AlignedOffset;
            if (!alreadyReadSingleSector && lastSectorOffset < existingLength)
            {
                if (!stream.CanRead)
                {
                    throw new InvalidOperationException("Unaligned trailing write requires a readable stream for RMW.");
                }
                stream.Seek(lastSectorOffset, SeekOrigin.Begin);
                stream.ReadAtLeast(
                    bounce.Span.Slice(plan.AlignedLength - _sectorSize, _sectorSize),
                    _sectorSize,
                    throwOnEndOfStream: false);
            }
        }

        source.CopyTo(bounce.Span.Slice(plan.LeadingPadBytes, source.Length));
        stream.Seek(plan.AlignedOffset, SeekOrigin.Begin);
        stream.Write(bounce.Span[..plan.AlignedLength]);
    }
}
