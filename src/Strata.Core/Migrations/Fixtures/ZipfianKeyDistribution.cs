using System;
using System.Collections.Generic;

namespace Strata.Core.Migrations.Fixtures;

public sealed class ZipfianKeyDistribution
{
    private readonly int _itemCount;
    private readonly double _exponent;
    private readonly double _harmonicSum;
    private readonly double[] _cumulativeProbabilities;
    private ulong _state;

    public ZipfianKeyDistribution(int itemCount, double exponent = 0.99, ulong seed = 0x9E3779B97F4A7C15UL)
    {
        if (itemCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(itemCount), itemCount, "Item count must be at least 1.");
        }

        if (double.IsNaN(exponent) || double.IsInfinity(exponent) || exponent < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(exponent), exponent, "Exponent must be a finite non-negative number.");
        }

        _itemCount = itemCount;
        _exponent = exponent;
        _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        _cumulativeProbabilities = new double[itemCount];

        double sum = 0.0;
        for (int rank = 1; rank <= itemCount; rank++)
        {
            sum += exponent == 0.0 ? 1.0 : 1.0 / Math.Pow(rank, exponent);
            _cumulativeProbabilities[rank - 1] = sum;
        }

        _harmonicSum = sum;
        for (int i = 0; i < itemCount; i++)
        {
            _cumulativeProbabilities[i] /= _harmonicSum;
        }

        _cumulativeProbabilities[itemCount - 1] = 1.0;
    }

    public int ItemCount => _itemCount;

    public double Exponent => _exponent;

    public double HarmonicConstant => _harmonicSum;

    public double Probability(int rank)
    {
        ValidateRank(rank);
        double weight = _exponent == 0.0 ? 1.0 : 1.0 / Math.Pow(rank, _exponent);
        return weight / _harmonicSum;
    }

    public double CumulativeProbability(int rank)
    {
        ValidateRank(rank);
        return _cumulativeProbabilities[rank - 1];
    }

    public int NextRank()
    {
        double u = NextUniformUnit();
        return RankFromUniform(u);
    }

    public int NextIndex()
    {
        return NextRank() - 1;
    }

    public int RankFromUniform(double u)
    {
        if (double.IsNaN(u) || double.IsInfinity(u) || u < 0.0 || u > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(u), u, "Uniform sample must be in the range [0, 1].");
        }

        if (_itemCount == 1 || u <= _cumulativeProbabilities[0])
        {
            return 1;
        }

        int low = 0;
        int high = _itemCount - 1;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (_cumulativeProbabilities[mid] < u)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low + 1;
    }

    public int[] SampleIndices(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        int[] samples = new int[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = NextIndex();
        }

        return samples;
    }

    public int[] GenerateHistogram(int sampleCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);
        int[] histogram = new int[_itemCount];
        for (int i = 0; i < sampleCount; i++)
        {
            int index = NextIndex();
            histogram[index]++;
        }

        return histogram;
    }

    public double ComputeConcentration(int topK)
    {
        if (topK < 1 || topK > _itemCount)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be between 1 and ItemCount.");
        }

        return _cumulativeProbabilities[topK - 1];
    }

    public IReadOnlyList<double> GetProbabilityVector()
    {
        double[] probabilities = new double[_itemCount];
        probabilities[0] = _cumulativeProbabilities[0];
        for (int i = 1; i < _itemCount; i++)
        {
            probabilities[i] = _cumulativeProbabilities[i] - _cumulativeProbabilities[i - 1];
        }

        return probabilities;
    }

    public void Reset(ulong seed)
    {
        _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    }

    private void ValidateRank(int rank)
    {
        if (rank < 1 || rank > _itemCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rank), rank, $"Rank must be between 1 and {_itemCount}.");
        }
    }

    private double NextUniformUnit()
    {
        ulong z = (_state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }
}
