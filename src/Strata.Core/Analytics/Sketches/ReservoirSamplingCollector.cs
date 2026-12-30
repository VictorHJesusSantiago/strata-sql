using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Sketches
{
    public sealed class ReservoirSamplingCollector<T>
    {
        private readonly T[] _reservoir;
        private readonly double[] _keys;
        private readonly Random _random;
        private int _count;
        private long _totalSeen;
        private bool? _isWeighted;
        private double _skipWeight;
        private long _nextIndex;

        public ReservoirSamplingCollector(int capacity, int? seed = null)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");
            }

            Capacity = capacity;
            _reservoir = new T[capacity];
            _keys = new double[capacity];
            _random = seed.HasValue ? new Random(seed.Value) : new Random();
            _skipWeight = Math.Exp(Math.Log(NextPositiveUnit()) / capacity);
            _nextIndex = capacity + ComputeGeometricSkip(_skipWeight);
        }

        public int Capacity { get; }

        public long TotalSeen => _totalSeen;

        public int SampleCount => _count;

        public bool IsFull => _count == Capacity;

        public bool IsWeighted => _isWeighted == true;

        public void Add(T item)
        {
            if (_isWeighted == true)
            {
                throw new InvalidOperationException(
                    "Cannot mix unweighted Add with weighted AddWeighted on the same collector.");
            }

            _isWeighted = false;
            _totalSeen++;

            if (_count < Capacity)
            {
                _reservoir[_count] = item;
                _count++;
                return;
            }

            if (_totalSeen - 1 == _nextIndex)
            {
                int slot = _random.Next(Capacity);
                _reservoir[slot] = item;
                _skipWeight *= Math.Exp(Math.Log(NextPositiveUnit()) / Capacity);
                _nextIndex += ComputeGeometricSkip(_skipWeight);
            }
        }

        public void AddRange(IEnumerable<T> items)
        {
            ArgumentNullException.ThrowIfNull(items);
            foreach (T item in items)
            {
                Add(item);
            }
        }

        public void AddWeighted(T item, double weight)
        {
            if (_isWeighted == false)
            {
                throw new InvalidOperationException(
                    "Cannot mix weighted AddWeighted with unweighted Add on the same collector.");
            }

            if (!double.IsFinite(weight) || weight <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(weight),
                    weight,
                    "Weight must be a finite positive number.");
            }

            _isWeighted = true;
            _totalSeen++;
            double key = Math.Log(NextPositiveUnit()) / weight;

            if (_count < Capacity)
            {
                _reservoir[_count] = item;
                _keys[_count] = key;
                _count++;
                return;
            }

            int minIndex = FindMinKeyIndex();
            if (key > _keys[minIndex])
            {
                _reservoir[minIndex] = item;
                _keys[minIndex] = key;
            }
        }

        public IReadOnlyList<T> GetSample()
        {
            return ToArray();
        }

        public T[] ToArray()
        {
            T[] result = new T[_count];
            Array.Copy(_reservoir, 0, result, 0, _count);
            return result;
        }

        public IReadOnlyList<T> GetShuffledSample()
        {
            T[] shuffled = ToArray();
            for (int i = shuffled.Length - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }

            return shuffled;
        }

        public void Merge(ReservoirSamplingCollector<T> other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other._count == 0)
            {
                return;
            }

            if (_isWeighted.HasValue && other._isWeighted.HasValue && _isWeighted != other._isWeighted)
            {
                throw new InvalidOperationException("Cannot merge weighted and unweighted reservoir collectors.");
            }

            if (other._isWeighted == true)
            {
                MergeWeighted(other);
                return;
            }

            MergeUnweighted(other);
        }

        public double InclusionProbability()
        {
            if (_totalSeen == 0 || IsWeighted)
            {
                return 0.0;
            }

            return Math.Min(1.0, (double)Capacity / _totalSeen);
        }

        public void Reset()
        {
            Array.Clear(_reservoir, 0, _count);
            Array.Clear(_keys, 0, _count);
            _count = 0;
            _totalSeen = 0;
            _isWeighted = null;
            _skipWeight = Math.Exp(Math.Log(NextPositiveUnit()) / Capacity);
            _nextIndex = Capacity + ComputeGeometricSkip(_skipWeight);
        }

        private void MergeUnweighted(ReservoirSamplingCollector<T> other)
        {
            _isWeighted = false;
            long combinedTotal = _totalSeen + other._totalSeen;
            int targetCount = (int)Math.Min(Capacity, combinedTotal);
            T[] merged = new T[targetCount];

            long leftRemaining = _totalSeen;
            long rightRemaining = other._totalSeen;
            int leftIdx = 0;
            int rightIdx = 0;

            for (int i = 0; i < targetCount; i++)
            {
                long totalRemaining = leftRemaining + rightRemaining;
                bool pickLeft = false;

                if (leftIdx < _count && rightIdx < other._count)
                {
                    double pLeft = (double)leftRemaining / totalRemaining;
                    pickLeft = _random.NextDouble() < pLeft;
                }
                else if (leftIdx < _count)
                {
                    pickLeft = true;
                }

                if (pickLeft)
                {
                    merged[i] = _reservoir[leftIdx++];
                    leftRemaining = Math.Max(0, leftRemaining - 1);
                }
                else
                {
                    merged[i] = other._reservoir[rightIdx++];
                    rightRemaining = Math.Max(0, rightRemaining - 1);
                }
            }

            Array.Clear(_reservoir, 0, _reservoir.Length);
            Array.Copy(merged, 0, _reservoir, 0, targetCount);
            _count = targetCount;
            _totalSeen = combinedTotal;
            _skipWeight = Math.Exp(Math.Log(NextPositiveUnit()) / Capacity);
            _nextIndex = Math.Max(_totalSeen, Capacity) + ComputeGeometricSkip(_skipWeight);
        }

        private void MergeWeighted(ReservoirSamplingCollector<T> other)
        {
            _isWeighted = true;
            for (int i = 0; i < other._count; i++)
            {
                if (_count < Capacity)
                {
                    _reservoir[_count] = other._reservoir[i];
                    _keys[_count] = other._keys[i];
                    _count++;
                }
                else
                {
                    int minIndex = FindMinKeyIndex();
                    if (other._keys[i] > _keys[minIndex])
                    {
                        _reservoir[minIndex] = other._reservoir[i];
                        _keys[minIndex] = other._keys[i];
                    }
                }
            }

            _totalSeen += other._totalSeen;
        }

        private int FindMinKeyIndex()
        {
            int minIndex = 0;
            double minKey = _keys[0];
            for (int i = 1; i < _count; i++)
            {
                if (_keys[i] < minKey)
                {
                    minKey = _keys[i];
                    minIndex = i;
                }
            }

            return minIndex;
        }

        private long ComputeGeometricSkip(double w)
        {
            double u = NextPositiveUnit();
            double denom = Math.Log(1.0 - w);
            if (denom >= 0.0 || double.IsNaN(denom))
            {
                return 1L;
            }

            return (long)Math.Floor(Math.Log(u) / denom) + 1L;
        }

        private double NextPositiveUnit()
        {
            double value = _random.NextDouble();
            return value <= 0.0 ? double.Epsilon : value;
        }
    }
}
