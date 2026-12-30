using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Sketches
{
    public readonly record struct TDigestCentroid(double Mean, double Weight);

    public sealed class TDigestQuantileEstimator
    {
        public const double DefaultCompression = 100.0;
        public const double MinCompression = 10.0;

        private readonly List<TDigestCentroid> _centroids;
        private readonly List<TDigestCentroid> _buffer;
        private readonly int _maxBufferSize;
        private double _totalWeight;
        private double _bufferWeight;
        private double _min;
        private double _max;

        public TDigestQuantileEstimator(double compression = DefaultCompression)
        {
            if (!double.IsFinite(compression) || compression < MinCompression)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(compression),
                    compression,
                    $"Compression must be a finite number >= {MinCompression}.");
            }

            Compression = compression;
            _maxBufferSize = Math.Max(64, (int)Math.Ceiling(compression * 5.0));
            _centroids = new List<TDigestCentroid>();
            _buffer = new List<TDigestCentroid>(_maxBufferSize);
            _min = double.PositiveInfinity;
            _max = double.NegativeInfinity;
        }

        public double Compression { get; }

        public double TotalWeight => _totalWeight + _bufferWeight;

        public double Min => IsEmpty ? double.NaN : _min;

        public double Max => IsEmpty ? double.NaN : _max;

        public int CentroidCount => _centroids.Count;

        public bool IsEmpty => TotalWeight <= 0.0;

        public void Add(double value, double weight = 1.0)
        {
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be finite.");
            }

            if (!double.IsFinite(weight) || weight <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(weight), weight, "Weight must be finite and positive.");
            }

            _buffer.Add(new TDigestCentroid(value, weight));
            _bufferWeight += weight;

            if (value < _min)
            {
                _min = value;
            }

            if (value > _max)
            {
                _max = value;
            }

            if (_buffer.Count >= _maxBufferSize)
            {
                Compress();
            }
        }

        public void AddRange(IEnumerable<double> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            foreach (double value in values)
            {
                Add(value);
            }
        }

        public void Compress()
        {
            if (_buffer.Count == 0 && _centroids.Count <= 1)
            {
                return;
            }

            List<TDigestCentroid> combined = new List<TDigestCentroid>(_centroids.Count + _buffer.Count);
            combined.AddRange(_centroids);
            combined.AddRange(_buffer);
            combined.Sort((a, b) => a.Mean.CompareTo(b.Mean));

            _totalWeight += _bufferWeight;
            _buffer.Clear();
            _bufferWeight = 0.0;
            _centroids.Clear();

            if (combined.Count == 0)
            {
                return;
            }

            double cumulative = 0.0;
            TDigestCentroid current = combined[0];
            double limit = ScaleInverse(Scale(0.0) + 1.0) * _totalWeight;

            for (int i = 1; i < combined.Count; i++)
            {
                TDigestCentroid next = combined[i];
                double proposedWeight = current.Weight + next.Weight;

                if (cumulative + proposedWeight <= limit)
                {
                    double newMean = current.Mean + ((next.Mean - current.Mean) * (next.Weight / proposedWeight));
                    current = new TDigestCentroid(newMean, proposedWeight);
                }
                else
                {
                    _centroids.Add(current);
                    cumulative += current.Weight;
                    double q = Math.Clamp(cumulative / _totalWeight, 0.0, 1.0);
                    limit = ScaleInverse(Scale(q) + 1.0) * _totalWeight;
                    current = next;
                }
            }

            _centroids.Add(current);
        }

        public double Quantile(double q)
        {
            if (!double.IsFinite(q) || q < 0.0 || q > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(q), q, "Quantile must be between 0 and 1 inclusive.");
            }

            EnsureNotEmpty();
            Compress();

            if (_centroids.Count == 1)
            {
                return _centroids[0].Mean;
            }

            if (q == 0.0)
            {
                return _min;
            }

            if (q == 1.0)
            {
                return _max;
            }

            double target = q * _totalWeight;
            if (target < _centroids[0].Weight / 2.0)
            {
                double frac = target / (_centroids[0].Weight / 2.0);
                return _min + (frac * (_centroids[0].Mean - _min));
            }

            double cumulative = _centroids[0].Weight / 2.0;
            for (int i = 0; i < _centroids.Count - 1; i++)
            {
                TDigestCentroid left = _centroids[i];
                TDigestCentroid right = _centroids[i + 1];
                double delta = (left.Weight + right.Weight) / 2.0;

                if (target <= cumulative + delta)
                {
                    double frac = delta == 0.0 ? 0.5 : (target - cumulative) / delta;
                    return left.Mean + (frac * (right.Mean - left.Mean));
                }

                cumulative += delta;
            }

            TDigestCentroid last = _centroids[^1];
            double tailSpan = last.Weight / 2.0;
            double tailFrac = tailSpan == 0.0 ? 1.0 : Math.Clamp((target - cumulative) / tailSpan, 0.0, 1.0);
            return last.Mean + (tailFrac * (_max - last.Mean));
        }

        public double Cdf(double value)
        {
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be finite.");
            }

            EnsureNotEmpty();
            Compress();

            if (value <= _min)
            {
                return 0.0;
            }

            if (value >= _max)
            {
                return 1.0;
            }

            if (_centroids.Count == 1)
            {
                return value < _centroids[0].Mean ? 0.0 : 1.0;
            }

            TDigestCentroid first = _centroids[0];
            if (value < first.Mean)
            {
                double span = first.Mean - _min;
                double frac = span == 0.0 ? 1.0 : (value - _min) / span;
                return Math.Clamp((frac * (first.Weight / 2.0)) / _totalWeight, 0.0, 1.0);
            }

            double cumulative = first.Weight / 2.0;
            for (int i = 0; i < _centroids.Count - 1; i++)
            {
                TDigestCentroid left = _centroids[i];
                TDigestCentroid right = _centroids[i + 1];
                double delta = (left.Weight + right.Weight) / 2.0;

                if (value <= right.Mean)
                {
                    double span = right.Mean - left.Mean;
                    double frac = span == 0.0 ? 0.5 : (value - left.Mean) / span;
                    return Math.Clamp((cumulative + (frac * delta)) / _totalWeight, 0.0, 1.0);
                }

                cumulative += delta;
            }

            TDigestCentroid last = _centroids[^1];
            double tailSpan = _max - last.Mean;
            double tailFrac = tailSpan == 0.0 ? 1.0 : (value - last.Mean) / tailSpan;
            return Math.Clamp((cumulative + (tailFrac * (last.Weight / 2.0))) / _totalWeight, 0.0, 1.0);
        }

        public double TrimmedMean(double lowerQuantile, double upperQuantile)
        {
            if (!double.IsFinite(lowerQuantile) || !double.IsFinite(upperQuantile) ||
                lowerQuantile < 0.0 || upperQuantile > 1.0 || lowerQuantile >= upperQuantile)
            {
                throw new ArgumentException("Quantile bounds must satisfy 0 <= lower < upper <= 1.");
            }

            EnsureNotEmpty();
            Compress();

            double lowVal = Quantile(lowerQuantile);
            double highVal = Quantile(upperQuantile);
            double weightedSum = 0.0;
            double weightSum = 0.0;

            for (int i = 0; i < _centroids.Count; i++)
            {
                TDigestCentroid c = _centroids[i];
                if (c.Mean >= lowVal && c.Mean <= highVal)
                {
                    weightedSum += c.Mean * c.Weight;
                    weightSum += c.Weight;
                }
            }

            return weightSum > 0.0 ? weightedSum / weightSum : (lowVal + highVal) / 2.0;
        }

        public void Merge(TDigestQuantileEstimator other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.IsEmpty)
            {
                return;
            }

            other.Compress();
            for (int i = 0; i < other._centroids.Count; i++)
            {
                TDigestCentroid c = other._centroids[i];
                _buffer.Add(c);
                _bufferWeight += c.Weight;
            }

            if (other._min < _min)
            {
                _min = other._min;
            }

            if (other._max > _max)
            {
                _max = other._max;
            }

            Compress();
        }

        public IReadOnlyList<TDigestCentroid> GetCentroids()
        {
            Compress();
            return _centroids.ToArray();
        }

        public void Reset()
        {
            _centroids.Clear();
            _buffer.Clear();
            _totalWeight = 0.0;
            _bufferWeight = 0.0;
            _min = double.PositiveInfinity;
            _max = double.NegativeInfinity;
        }

        public TDigestQuantileEstimator Clone()
        {
            Compress();
            TDigestQuantileEstimator copy = new TDigestQuantileEstimator(Compression);
            copy._centroids.AddRange(_centroids);
            copy._totalWeight = _totalWeight;
            copy._min = _min;
            copy._max = _max;
            return copy;
        }

        private double Scale(double q)
        {
            double clamped = Math.Clamp(q, 0.0, 1.0);
            return (Compression / (2.0 * Math.PI)) * Math.Asin((2.0 * clamped) - 1.0);
        }

        private double ScaleInverse(double k)
        {
            double scaled = k * ((2.0 * Math.PI) / Compression);
            if (scaled >= Math.PI / 2.0)
            {
                return 1.0;
            }

            if (scaled <= -Math.PI / 2.0)
            {
                return 0.0;
            }

            return (Math.Sin(scaled) + 1.0) / 2.0;
        }

        private void EnsureNotEmpty()
        {
            if (IsEmpty)
            {
                throw new InvalidOperationException("Cannot query an empty t-digest estimator.");
            }
        }
    }
}
