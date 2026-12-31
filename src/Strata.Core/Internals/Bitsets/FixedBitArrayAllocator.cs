using System;
using System.Buffers;
using System.Numerics;

namespace Strata.Core.Internals.Bitsets;

public sealed class FixedBitArrayAllocator : IDisposable
{
    private const int BitsPerWord = 64;

    private readonly int _slotCount;
    private readonly int _bitsPerSlot;
    private readonly int _wordsPerSlot;
    private readonly bool _useArrayPool;
    private readonly ulong[] _occupancyWords;
    private readonly ulong _lastOccupancyMask;

    private ulong[] _arena;
    private int _allocatedCount;
    private int _nextHintWord;
    private bool _disposed;

    public FixedBitArrayAllocator(int slotCount, int bitsPerSlot, bool useArrayPool = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitsPerSlot);

        _slotCount = slotCount;
        _bitsPerSlot = bitsPerSlot;
        _wordsPerSlot = (bitsPerSlot + BitsPerWord - 1) >> 6;
        _useArrayPool = useArrayPool;

        int totalArenaWords = checked(slotCount * _wordsPerSlot);
        if (useArrayPool)
        {
            _arena = ArrayPool<ulong>.Shared.Rent(totalArenaWords);
            Array.Clear(_arena, 0, totalArenaWords);
        }
        else
        {
            _arena = new ulong[totalArenaWords];
        }

        int occupancyWordCount = (slotCount + BitsPerWord - 1) >> 6;
        _occupancyWords = new ulong[occupancyWordCount];
        int tailBits = slotCount & 63;
        _lastOccupancyMask = tailBits == 0 ? ulong.MaxValue : (1UL << tailBits) - 1UL;
    }

    public int SlotCount => _slotCount;

    public int BitsPerSlot => _bitsPerSlot;

    public int WordsPerSlot => _wordsPerSlot;

    public int AllocatedCount => _allocatedCount;

    public int FreeCount => _slotCount - _allocatedCount;

    public bool IsDisposed => _disposed;

    public double ComputeUtilization()
    {
        return (double)_allocatedCount / _slotCount;
    }

    public int Allocate()
    {
        if (!TryAllocate(out int slotIndex))
        {
            throw new InvalidOperationException($"FixedBitArrayAllocator exhausted: all {_slotCount} slots are in use.");
        }

        return slotIndex;
    }

    public bool TryAllocate(out int slotIndex)
    {
        EnsureNotDisposed();
        if (_allocatedCount >= _slotCount)
        {
            slotIndex = -1;
            return false;
        }

        int wordCount = _occupancyWords.Length;
        for (int probe = 0; probe < wordCount; probe++)
        {
            int wordIndex = (_nextHintWord + probe) % wordCount;
            ulong validMask = wordIndex == wordCount - 1 ? _lastOccupancyMask : ulong.MaxValue;
            ulong freeBits = (~_occupancyWords[wordIndex]) & validMask;
            if (freeBits != 0UL)
            {
                int bitOffset = BitOperations.TrailingZeroCount(freeBits);
                _occupancyWords[wordIndex] |= 1UL << bitOffset;
                _allocatedCount++;
                _nextHintWord = wordIndex;
                slotIndex = (wordIndex << 6) + bitOffset;
                return true;
            }
        }

        slotIndex = -1;
        return false;
    }

    public void AllocateBatch(Span<int> slotIndices)
    {
        EnsureNotDisposed();
        if (slotIndices.Length > FreeCount)
        {
            throw new InvalidOperationException($"Cannot allocate {slotIndices.Length} slots; only {FreeCount} are free.");
        }

        int acquired = 0;
        try
        {
            for (int i = 0; i < slotIndices.Length; i++)
            {
                slotIndices[i] = Allocate();
                acquired++;
            }
        }
        catch
        {
            for (int i = 0; i < acquired; i++)
            {
                Free(slotIndices[i]);
            }

            throw;
        }
    }

    public void Free(int slotIndex)
    {
        EnsureNotDisposed();
        ValidateSlotIndex(slotIndex);

        int wordIndex = slotIndex >> 6;
        ulong mask = 1UL << (slotIndex & 63);
        if ((_occupancyWords[wordIndex] & mask) == 0UL)
        {
            throw new InvalidOperationException($"Slot {slotIndex} is not currently allocated.");
        }

        int arenaOffset = slotIndex * _wordsPerSlot;
        Array.Clear(_arena, arenaOffset, _wordsPerSlot);
        _occupancyWords[wordIndex] &= ~mask;
        _allocatedCount--;
        if (wordIndex < _nextHintWord)
        {
            _nextHintWord = wordIndex;
        }
    }

    public bool IsAllocated(int slotIndex)
    {
        EnsureNotDisposed();
        ValidateSlotIndex(slotIndex);
        return (_occupancyWords[slotIndex >> 6] & (1UL << (slotIndex & 63))) != 0UL;
    }

    public Span<ulong> GetWords(int slotIndex)
    {
        EnsureNotDisposed();
        EnsureSlotAllocated(slotIndex);
        return _arena.AsSpan(slotIndex * _wordsPerSlot, _wordsPerSlot);
    }

    public ReadOnlySpan<ulong> GetReadOnlyWords(int slotIndex)
    {
        EnsureNotDisposed();
        EnsureSlotAllocated(slotIndex);
        return _arena.AsSpan(slotIndex * _wordsPerSlot, _wordsPerSlot);
    }

    public void SetBit(int slotIndex, int bitIndex)
    {
        EnsureNotDisposed();
        EnsureSlotAllocated(slotIndex);
        ValidateBitIndex(bitIndex);
        int arenaOffset = slotIndex * _wordsPerSlot + (bitIndex >> 6);
        _arena[arenaOffset] |= 1UL << (bitIndex & 63);
    }

    public void ClearBit(int slotIndex, int bitIndex)
    {
        EnsureNotDisposed();
        EnsureSlotAllocated(slotIndex);
        ValidateBitIndex(bitIndex);
        int arenaOffset = slotIndex * _wordsPerSlot + (bitIndex >> 6);
        _arena[arenaOffset] &= ~(1UL << (bitIndex & 63));
    }

    public bool TestBit(int slotIndex, int bitIndex)
    {
        EnsureNotDisposed();
        EnsureSlotAllocated(slotIndex);
        ValidateBitIndex(bitIndex);
        int arenaOffset = slotIndex * _wordsPerSlot + (bitIndex >> 6);
        return (_arena[arenaOffset] & (1UL << (bitIndex & 63))) != 0UL;
    }

    public int FindLongestFreeRun()
    {
        EnsureNotDisposed();
        int longest = 0;
        int current = 0;
        for (int slot = 0; slot < _slotCount; slot++)
        {
            if ((_occupancyWords[slot >> 6] & (1UL << (slot & 63))) == 0UL)
            {
                current++;
                if (current > longest)
                {
                    longest = current;
                }
            }
            else
            {
                current = 0;
            }
        }

        return longest;
    }

    public void Reset()
    {
        EnsureNotDisposed();
        Array.Clear(_occupancyWords, 0, _occupancyWords.Length);
        Array.Clear(_arena, 0, _slotCount * _wordsPerSlot);
        _allocatedCount = 0;
        _nextHintWord = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_useArrayPool)
        {
            ArrayPool<ulong>.Shared.Return(_arena, clearArray: true);
        }

        _arena = Array.Empty<ulong>();
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void ValidateSlotIndex(int slotIndex)
    {
        if ((uint)slotIndex >= (uint)_slotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), slotIndex, $"Slot index must be in [0, {_slotCount}).");
        }
    }

    private void ValidateBitIndex(int bitIndex)
    {
        if ((uint)bitIndex >= (uint)_bitsPerSlot)
        {
            throw new ArgumentOutOfRangeException(nameof(bitIndex), bitIndex, $"Bit index must be in [0, {_bitsPerSlot}).");
        }
    }

    private void EnsureSlotAllocated(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        if ((_occupancyWords[slotIndex >> 6] & (1UL << (slotIndex & 63))) == 0UL)
        {
            throw new InvalidOperationException($"Slot {slotIndex} is not allocated.");
        }
    }
}
