using System;

namespace Strata.Core.Buffer;

/// <summary>
/// Política de substituição Clock (Segunda Chance) O(1) amortizada para seleção
/// de frames vítimas no Buffer Pool sem alocações na via quente.
/// </summary>
public sealed class ClockReplacer
{
    private readonly bool[] _pinned;
    private readonly bool[] _refBits;
    private readonly bool[] _occupied;
    private int _hand;

    public ClockReplacer(int frameCount)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "Número de frames deve ser positivo.");
        }
        _pinned = new bool[frameCount];
        _refBits = new bool[frameCount];
        _occupied = new bool[frameCount];
    }

    public int Capacity => _occupied.Length;

    public int EvictableCount
    {
        get
        {
            int c = 0;
            for (int i = 0; i < _occupied.Length; i++)
            {
                if (_occupied[i] && !_pinned[i])
                {
                    c += 1;
                }
            }
            return c;
        }
    }

    public void RecordAccess(int frameId)
    {
        ValidateFrameId(frameId);
        _occupied[frameId] = true;
        _refBits[frameId] = true;
    }

    public void Pin(int frameId)
    {
        ValidateFrameId(frameId);
        _occupied[frameId] = true;
        _pinned[frameId] = true;
        _refBits[frameId] = true;
    }

    public void Unpin(int frameId)
    {
        ValidateFrameId(frameId);
        _pinned[frameId] = false;
    }

    public void Remove(int frameId)
    {
        ValidateFrameId(frameId);
        _occupied[frameId] = false;
        _pinned[frameId] = false;
        _refBits[frameId] = false;
    }

    public bool TryPickVictim(out int victimFrameId)
    {
        int n = _occupied.Length;
        for (int pass = 0; pass < n * 2; pass++)
        {
            int candidate = _hand;
            _hand = (_hand + 1) % n;

            if (!_occupied[candidate] || _pinned[candidate])
            {
                continue;
            }
            if (_refBits[candidate])
            {
                _refBits[candidate] = false;
                continue;
            }

            _occupied[candidate] = false;
            victimFrameId = candidate;
            return true;
        }

        victimFrameId = -1;
        return false;
    }

    private void ValidateFrameId(int frameId)
    {
        if (frameId < 0 || frameId >= _occupied.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), $"Frame {frameId} fora dos limites [0..{_occupied.Length - 1}].");
        }
    }

    public bool IsPinned(int frameId)
    {
        ValidateFrameId(frameId);
        return _occupied[frameId] && _pinned[frameId];
    }

    public bool IsOccupied(int frameId)
    {
        ValidateFrameId(frameId);
        return _occupied[frameId];
    }

    public void ResetAll()
    {
        Array.Fill(_pinned, false);
        Array.Fill(_refBits, false);
        Array.Fill(_occupied, false);
        _hand = 0;
    }
}
