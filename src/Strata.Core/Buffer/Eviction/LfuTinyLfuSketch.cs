using System;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Eviction;

public readonly record struct TinyLfuAdmissionDecision(
    bool ShouldAdmit,
    long CandidateKey,
    long VictimKey,
    int CandidateFrequency,
    int VictimFrequency);

public sealed record TinyLfuSketchStats(
    int Width,
    int Depth,
    int SampleLimit,
    int CurrentSampleCount,
    bool UseDoorkeeper,
    long TotalIncrements,
    long AgingResets,
    long AdmissionsAccepted,
    long AdmissionsRejected,
    double ActiveCounterRatio,
    double DoorkeeperFillRatio);

/// <summary>
/// Sketch de frequência W-TinyLFU com Count-Min Sketch de 4 bits compactado em ulong,
/// filtro Doorkeeper Bloom para proteção contra acessos únicos e envelhecimento por halving periódico.
/// </summary>
public sealed class LfuTinyLfuSketch
{
    public const int MaxCounterValue = 15;
    private const ulong HalfNibbleMask = 0x7777777777777777UL;

    private static readonly ulong[] RowSeeds =
    {
        0x9E3779B97F4A7C15UL,
        0xC2B2AE3D27D4EB4FUL,
        0x165667B19E3779F9UL,
        0x85EBCA77C2B2AE63UL,
        0x27D4EB2F165667C5UL,
        0x94D049BB133111EBUL,
        0xBF58476D1CE4E5B9UL,
        0xD6E8FEB86659FD93UL
    };

    private readonly int _width;
    private readonly int _widthMask;
    private readonly int _depth;
    private readonly int _sampleLimit;
    private readonly bool _useDoorkeeper;
    private readonly ulong[] _table;
    private readonly int _doorkeeperBits;
    private readonly int _doorkeeperMask;
    private readonly ulong[] _doorkeeper;

    private int _sampleCount;
    private long _totalIncrements;
    private long _agingResets;
    private long _admissionsAccepted;
    private long _admissionsRejected;

    public LfuTinyLfuSketch(
        int expectedCapacity,
        int depth = 4,
        int sampleMultiplier = 10,
        bool useDoorkeeper = true)
    {
        if (expectedCapacity < 1 || expectedCapacity > (1 << 24))
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedCapacity),
                "Expected capacity must be in [1..16777216].");
        }
        if (depth < 1 || depth > RowSeeds.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(depth),
                $"Depth must be in [1..{RowSeeds.Length}].");
        }
        if (sampleMultiplier < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleMultiplier), "Sample multiplier must be positive.");
        }

        _width = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, expectedCapacity));
        _widthMask = _width - 1;
        _depth = depth;
        _sampleLimit = (int)Math.Min(int.MaxValue, (long)_width * sampleMultiplier);
        _useDoorkeeper = useDoorkeeper;

        int totalCounters = _width * _depth;
        _table = new ulong[(totalCounters + 15) / 16];

        if (useDoorkeeper)
        {
            _doorkeeperBits = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(64, _width * 4));
            _doorkeeperMask = _doorkeeperBits - 1;
            _doorkeeper = new ulong[_doorkeeperBits / 64];
        }
        else
        {
            _doorkeeperBits = 0;
            _doorkeeperMask = 0;
            _doorkeeper = Array.Empty<ulong>();
        }
    }

    public int Width => _width;
    public int Depth => _depth;
    public int SampleLimit => _sampleLimit;
    public int CurrentSampleCount => _sampleCount;
    public bool UseDoorkeeper => _useDoorkeeper;

    public int Increment(long key)
    {
        _totalIncrements += 1;
        ulong baseHash = Mix64((ulong)key);

        bool shouldIncrementSketch = !_useDoorkeeper || TryAddToDoorkeeper(baseHash);
        if (shouldIncrementSketch)
        {
            for (int row = 0; row < _depth; row++)
            {
                int col = ComputeColumn(baseHash, row);
                IncrementCounter(row * _width + col);
            }
        }

        _sampleCount += 1;
        if (_sampleCount >= _sampleLimit)
        {
            ApplyAgingHalving();
        }

        return EstimateFrequency(key);
    }

    public void IncrementBatch(ReadOnlySpan<long> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            Increment(keys[i]);
        }
    }

    public int EstimateFrequency(long key)
    {
        ulong baseHash = Mix64((ulong)key);
        int minCount = int.MaxValue;
        for (int row = 0; row < _depth; row++)
        {
            int col = ComputeColumn(baseHash, row);
            int val = ReadCounter(row * _width + col);
            if (val < minCount)
            {
                minCount = val;
            }
        }

        if (_useDoorkeeper && MightContainInDoorkeeper(baseHash))
        {
            return minCount + 1;
        }
        return minCount;
    }

    public bool ShouldAdmit(long candidateKey, long victimKey, int minAdmissionFrequency = 0)
    {
        return EvaluateAdmission(candidateKey, victimKey, minAdmissionFrequency).ShouldAdmit;
    }

    public TinyLfuAdmissionDecision EvaluateAdmission(
        long candidateKey,
        long victimKey,
        int minAdmissionFrequency = 0)
    {
        if (minAdmissionFrequency < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minAdmissionFrequency),
                "Minimum admission frequency cannot be negative.");
        }

        int candFreq = EstimateFrequency(candidateKey);
        int victimFreq = EstimateFrequency(victimKey);
        bool admit = candFreq >= minAdmissionFrequency && candFreq > victimFreq;

        if (admit)
        {
            _admissionsAccepted += 1;
        }
        else
        {
            _admissionsRejected += 1;
        }

        return new TinyLfuAdmissionDecision(admit, candidateKey, victimKey, candFreq, victimFreq);
    }

    public long SelectLowestFrequencyVictim(ReadOnlySpan<long> candidateVictims)
    {
        if (!TrySelectLowestFrequencyVictim(candidateVictims, out long victimKey, out _))
        {
            throw new StrataStorageException("ST1330", "Cannot select TinyLFU victim from an empty candidate span.");
        }
        return victimKey;
    }

    public bool TrySelectLowestFrequencyVictim(
        ReadOnlySpan<long> candidateVictims,
        out long victimKey,
        out int estimatedFrequency)
    {
        if (candidateVictims.IsEmpty)
        {
            victimKey = 0;
            estimatedFrequency = 0;
            return false;
        }

        long bestKey = candidateVictims[0];
        int bestFreq = EstimateFrequency(bestKey);
        for (int i = 1; i < candidateVictims.Length; i++)
        {
            long candidate = candidateVictims[i];
            int freq = EstimateFrequency(candidate);
            if (freq < bestFreq)
            {
                bestFreq = freq;
                bestKey = candidate;
                if (bestFreq == 0)
                {
                    break;
                }
            }
        }

        victimKey = bestKey;
        estimatedFrequency = bestFreq;
        return true;
    }

    public void ForceAging()
    {
        ApplyAgingHalving();
    }

    public void Clear()
    {
        Array.Clear(_table);
        if (_useDoorkeeper)
        {
            Array.Clear(_doorkeeper);
        }
        _sampleCount = 0;
        _totalIncrements = 0;
        _agingResets = 0;
        _admissionsAccepted = 0;
        _admissionsRejected = 0;
    }

    public TinyLfuSketchStats GetStats()
    {
        int totalCounters = _width * _depth;
        int activeCounters = 0;
        for (int idx = 0; idx < totalCounters; idx++)
        {
            if (ReadCounter(idx) > 0)
            {
                activeCounters += 1;
            }
        }

        double doorkeeperFill = 0.0;
        if (_useDoorkeeper && _doorkeeperBits > 0)
        {
            int setBits = 0;
            for (int i = 0; i < _doorkeeper.Length; i++)
            {
                setBits += BitOperations.PopCount(_doorkeeper[i]);
            }
            doorkeeperFill = (double)setBits / _doorkeeperBits;
        }

        return new TinyLfuSketchStats(
            _width,
            _depth,
            _sampleLimit,
            _sampleCount,
            _useDoorkeeper,
            _totalIncrements,
            _agingResets,
            _admissionsAccepted,
            _admissionsRejected,
            (double)activeCounters / totalCounters,
            doorkeeperFill);
    }

    private void ApplyAgingHalving()
    {
        for (int i = 0; i < _table.Length; i++)
        {
            _table[i] = (_table[i] >> 1) & HalfNibbleMask;
        }
        if (_useDoorkeeper)
        {
            Array.Clear(_doorkeeper);
        }
        _sampleCount >>= 1;
        _agingResets += 1;
    }

    private int ComputeColumn(ulong baseHash, int row)
    {
        ulong mixed = Mix64(baseHash ^ RowSeeds[row]);
        return (int)(mixed & (uint)_widthMask);
    }

    private int ReadCounter(int flatIndex)
    {
        int wordIdx = flatIndex >> 4;
        int shift = (flatIndex & 15) << 2;
        return (int)((_table[wordIdx] >> shift) & 0xFUL);
    }

    private void IncrementCounter(int flatIndex)
    {
        int wordIdx = flatIndex >> 4;
        int shift = (flatIndex & 15) << 2;
        ulong current = (_table[wordIdx] >> shift) & 0xFUL;
        if (current < MaxCounterValue)
        {
            _table[wordIdx] += 1UL << shift;
        }
    }

    private bool MightContainInDoorkeeper(ulong baseHash)
    {
        int bit1 = (int)(baseHash & (uint)_doorkeeperMask);
        int bit2 = (int)((baseHash >> 32) & (uint)_doorkeeperMask);
        return IsBitSet(bit1) && IsBitSet(bit2);
    }

    private bool TryAddToDoorkeeper(ulong baseHash)
    {
        int bit1 = (int)(baseHash & (uint)_doorkeeperMask);
        int bit2 = (int)((baseHash >> 32) & (uint)_doorkeeperMask);
        bool bothPresent = IsBitSet(bit1) && IsBitSet(bit2);
        SetBit(bit1);
        SetBit(bit2);
        return bothPresent;
    }

    private bool IsBitSet(int bitIndex)
    {
        return ((_doorkeeper[bitIndex >> 6] >> (bitIndex & 63)) & 1UL) != 0UL;
    }

    private void SetBit(int bitIndex)
    {
        _doorkeeper[bitIndex >> 6] |= 1UL << (bitIndex & 63);
    }

    private static ulong Mix64(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }
}
