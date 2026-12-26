using System;
using System.Collections.Generic;
using System.Numerics;
using System.Security.Cryptography;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Math;

public readonly record struct PrngStateSnapshot(
    ulong S0,
    ulong S1,
    ulong S2,
    ulong S3,
    bool HasSpareNormal,
    double SpareNormal);

/// <summary>
/// Motor PRNG de sessão SQL baseado em xoshiro256** com inicialização SplitMix64 / entropia
/// criptográfica, implementando SETSEED([-1, 1]), RANDOM(), RANDOM(min, max),
/// RANDOM_NORMAL(mean, stddev), amostragem ponderada e reservoir sampling (Algorithm R).
/// </summary>
public sealed class RandomAndSeedFunctions
{
    private const double Inv53Scale = 1.0 / (1UL << 53);
    private const int MaxBatchCount = 1_000_000;
    private const int MaxByteBufferSize = 16_777_216;

    private readonly object _sync = new();
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;
    private bool _hasSpareNormal;
    private double _spareNormal;
    private bool _isExplicitlySeeded;

    public RandomAndSeedFunctions()
    {
        InitializeFromCryptoEntropy();
    }

    public RandomAndSeedFunctions(double sqlSeed)
    {
        SetSeed(sqlSeed);
    }

    public RandomAndSeedFunctions(long seed)
    {
        SetSeedInt64(seed);
    }

    public bool IsExplicitlySeeded
    {
        get
        {
            lock (_sync)
            {
                return _isExplicitlySeeded;
            }
        }
    }

    public void SetSeed(double seed)
    {
        if (double.IsNaN(seed) || double.IsInfinity(seed) || seed < -1.0 || seed > 1.0)
        {
            throw new StrataStorageException(
                "ST4320",
                $"Semente de SETSEED() deve estar no intervalo [-1.0, 1.0] (recebido '{seed}').");
        }

        double canonical = seed == 0.0 ? 0.0 : seed;
        ulong bits = BitConverter.DoubleToUInt64Bits(canonical);
        ulong mixed = bits ^ 0x9E37_79B9_7F4A_7C15UL;

        lock (_sync)
        {
            InitializeFromSplitMix64(mixed);
            _hasSpareNormal = false;
            _spareNormal = 0.0;
            _isExplicitlySeeded = true;
        }
    }

    public double? SetSeedNullable(double? seed)
    {
        if (!seed.HasValue)
        {
            return null;
        }
        SetSeed(seed.Value);
        return 0.0;
    }

    public void SetSeedInt64(long seed)
    {
        lock (_sync)
        {
            InitializeFromSplitMix64(unchecked((ulong)seed));
            _hasSpareNormal = false;
            _spareNormal = 0.0;
            _isExplicitlySeeded = true;
        }
    }

    public void ResetToCryptoEntropy()
    {
        lock (_sync)
        {
            InitializeFromCryptoEntropy();
            _hasSpareNormal = false;
            _spareNormal = 0.0;
            _isExplicitlySeeded = false;
        }
    }

    public PrngStateSnapshot CaptureState()
    {
        lock (_sync)
        {
            return new PrngStateSnapshot(_s0, _s1, _s2, _s3, _hasSpareNormal, _spareNormal);
        }
    }

    public void RestoreState(PrngStateSnapshot snapshot)
    {
        if (snapshot.S0 == 0UL && snapshot.S1 == 0UL && snapshot.S2 == 0UL && snapshot.S3 == 0UL)
        {
            throw new StrataStorageException("ST4323", "Estado interno xoshiro256** inválido (todos os bits zero).");
        }
        if (snapshot.HasSpareNormal && (double.IsNaN(snapshot.SpareNormal) || double.IsInfinity(snapshot.SpareNormal)))
        {
            throw new StrataStorageException("ST4323", "Valor normal em cache inválido no snapshot do PRNG.");
        }

        lock (_sync)
        {
            _s0 = snapshot.S0;
            _s1 = snapshot.S1;
            _s2 = snapshot.S2;
            _s3 = snapshot.S3;
            _hasSpareNormal = snapshot.HasSpareNormal;
            _spareNormal = snapshot.SpareNormal;
        }
    }

    public ulong NextUInt64()
    {
        lock (_sync)
        {
            return NextUInt64Locked();
        }
    }

    public double NextDouble()
    {
        ulong bits = NextUInt64();
        return (bits >> 11) * Inv53Scale;
    }

    public double NextDouble(double minInclusive, double maxExclusive)
    {
        if (!double.IsFinite(minInclusive) || !double.IsFinite(maxExclusive) || minInclusive >= maxExclusive)
        {
            throw new StrataStorageException(
                "ST4321",
                $"Intervalo inválido em RANDOM(min, max): [{minInclusive}, {maxExclusive}).");
        }

        double u = NextDouble();
        double diff = maxExclusive - minInclusive;
        double scaled;
        if (double.IsFinite(diff))
        {
            scaled = minInclusive + (u * diff);
        }
        else
        {
            double halfMin = minInclusive * 0.5;
            double halfMax = maxExclusive * 0.5;
            scaled = (halfMin + (u * (halfMax - halfMin))) * 2.0;
        }
        return scaled >= maxExclusive ? minInclusive : scaled;
    }

    public double? NextDoubleNullable(double? minInclusive, double? maxExclusive)
    {
        if (!minInclusive.HasValue || !maxExclusive.HasValue)
        {
            return null;
        }
        return NextDouble(minInclusive.Value, maxExclusive.Value);
    }

    public long NextInt64(long minInclusive, long maxInclusive)
    {
        if (minInclusive > maxInclusive)
        {
            throw new StrataStorageException(
                "ST4321",
                $"Intervalo inteiro inválido em RANDOM(min, max): [{minInclusive}, {maxInclusive}].");
        }
        if (minInclusive == maxInclusive)
        {
            return minInclusive;
        }

        ulong span = unchecked((ulong)maxInclusive - (ulong)minInclusive);
        if (span == ulong.MaxValue)
        {
            return unchecked((long)NextUInt64());
        }

        ulong range = span + 1UL;
        ulong limit = ulong.MaxValue - (ulong.MaxValue % range);
        ulong sample;
        lock (_sync)
        {
            do
            {
                sample = NextUInt64Locked();
            } while (sample >= limit);
        }

        return unchecked((long)((ulong)minInclusive + (sample % range)));
    }

    public long? NextInt64Nullable(long? minInclusive, long? maxInclusive)
    {
        if (!minInclusive.HasValue || !maxInclusive.HasValue)
        {
            return null;
        }
        return NextInt64(minInclusive.Value, maxInclusive.Value);
    }

    public double NextNormal(double mean = 0.0, double standardDeviation = 1.0)
    {
        if (!double.IsFinite(mean) || !double.IsFinite(standardDeviation) || standardDeviation < 0.0)
        {
            throw new StrataStorageException(
                "ST4322",
                $"Parâmetros inválidos para RANDOM_NORMAL(mean={mean}, stddev={standardDeviation}).");
        }
        if (standardDeviation == 0.0)
        {
            return mean;
        }

        double z;
        lock (_sync)
        {
            if (_hasSpareNormal)
            {
                z = _spareNormal;
                _hasSpareNormal = false;
                _spareNormal = 0.0;
            }
            else
            {
                double u1 = 1.0 - ((NextUInt64Locked() >> 11) * Inv53Scale);
                double u2 = ((NextUInt64Locked() >> 11) * Inv53Scale) * (2.0 * System.Math.PI);
                double magnitude = System.Math.Sqrt(-2.0 * System.Math.Log(u1));
                z = magnitude * System.Math.Cos(u2);
                _spareNormal = magnitude * System.Math.Sin(u2);
                _hasSpareNormal = true;
            }
        }

        return mean + (standardDeviation * z);
    }

    public byte[] NextBytes(int length)
    {
        if (length < 0 || length > MaxByteBufferSize)
        {
            throw new StrataStorageException("ST4324", $"Tamanho de buffer aleatório fora dos limites [0, {MaxByteBufferSize}]: {length}.");
        }

        byte[] result = new byte[length];
        if (length == 0)
        {
            return result;
        }

        lock (_sync)
        {
            int offset = 0;
            Span<byte> wordBytes = stackalloc byte[8];
            while (offset < length)
            {
                ulong word = NextUInt64Locked();
                BitConverter.TryWriteBytes(wordBytes, word);
                int toCopy = System.Math.Min(8, length - offset);
                wordBytes.Slice(0, toCopy).CopyTo(result.AsSpan(offset, toCopy));
                offset += toCopy;
            }
        }
        return result;
    }

    public double[] NextDoubleBatch(int count)
    {
        if (count < 0 || count > MaxBatchCount)
        {
            throw new StrataStorageException("ST4324", $"Quantidade em lote fora dos limites [0, {MaxBatchCount}]: {count}.");
        }

        double[] batch = new double[count];
        lock (_sync)
        {
            for (int i = 0; i < count; i++)
            {
                batch[i] = (NextUInt64Locked() >> 11) * Inv53Scale;
            }
        }
        return batch;
    }

    public int NextWeightedIndex(IReadOnlyList<double> weights)
    {
        ArgumentNullException.ThrowIfNull(weights);
        if (weights.Count == 0)
        {
            throw new StrataStorageException("ST4325", "Lista de pesos não pode ser vazia em amostragem ponderada.");
        }

        double[] cumulative = new double[weights.Count];
        double total = 0.0;
        for (int i = 0; i < weights.Count; i++)
        {
            double w = weights[i];
            if (!double.IsFinite(w) || w < 0.0)
            {
                throw new StrataStorageException("ST4325", $"Peso inválido na posição {i}: '{w}'.");
            }
            total += w;
            cumulative[i] = total;
        }

        if (total <= 0.0 || !double.IsFinite(total))
        {
            throw new StrataStorageException("ST4325", "Soma total dos pesos deve ser finita e estritamente positiva.");
        }

        double target = NextDouble() * total;
        int lo = 0;
        int hi = cumulative.Length - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (cumulative[mid] <= target)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    public IReadOnlyList<T> ReservoirSample<T>(IEnumerable<T> source, int sampleSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (sampleSize < 0)
        {
            throw new StrataStorageException("ST4324", $"Tamanho da amostra reservatório não pode ser negativo: {sampleSize}.");
        }
        if (sampleSize == 0)
        {
            return Array.Empty<T>();
        }

        List<T> reservoir = new(sampleSize);
        long seen = 0;
        foreach (T item in source)
        {
            if (seen < sampleSize)
            {
                reservoir.Add(item);
            }
            else
            {
                long replaceIndex = NextInt64(0L, seen);
                if (replaceIndex < sampleSize)
                {
                    reservoir[(int)replaceIndex] = item;
                }
            }
            seen++;
        }

        return reservoir;
    }

    private void InitializeFromCryptoEntropy()
    {
        Span<byte> seedBytes = stackalloc byte[32];
        do
        {
            RandomNumberGenerator.Fill(seedBytes);
            _s0 = BitConverter.ToUInt64(seedBytes.Slice(0, 8));
            _s1 = BitConverter.ToUInt64(seedBytes.Slice(8, 8));
            _s2 = BitConverter.ToUInt64(seedBytes.Slice(16, 8));
            _s3 = BitConverter.ToUInt64(seedBytes.Slice(24, 8));
        } while (_s0 == 0UL && _s1 == 0UL && _s2 == 0UL && _s3 == 0UL);
    }

    private void InitializeFromSplitMix64(ulong state)
    {
        ulong z = state;
        _s0 = SplitMixNext(ref z);
        _s1 = SplitMixNext(ref z);
        _s2 = SplitMixNext(ref z);
        _s3 = SplitMixNext(ref z);
        if (_s0 == 0UL && _s1 == 0UL && _s2 == 0UL && _s3 == 0UL)
        {
            _s0 = 0x9E37_79B9_7F4A_7C15UL;
        }
    }

    private static ulong SplitMixNext(ref ulong state)
    {
        state += 0x9E37_79B9_7F4A_7C15UL;
        ulong z = state;
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return z ^ (z >> 31);
    }

    private ulong NextUInt64Locked()
    {
        ulong result = BitOperations.RotateLeft(_s1 * 5UL, 7) * 9UL;
        ulong t = _s1 << 17;

        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;

        _s2 ^= t;
        _s3 = BitOperations.RotateLeft(_s3, 45);
        return result;
    }
}
