using System;
using System.Collections.Generic;

namespace Strata.Core.Columnar.Exec
{
    public sealed class VectorizedTopNCollector<TKey, TValue>
    {
        private readonly KeyValuePair<TKey, TValue>[] _heap;
        private readonly IComparer<TKey> _comparer;
        private readonly bool _isDescending;
        private int _count;

        public VectorizedTopNCollector(int capacity, bool descending = false, IComparer<TKey>? comparer = null)
        {
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Top-N capacity must be greater than zero.");
            }

            Capacity = capacity;
            _isDescending = descending;
            _comparer = comparer ?? Comparer<TKey>.Default;
            _heap = new KeyValuePair<TKey, TValue>[capacity];
        }

        public int Capacity { get; }

        public int Count => _count;

        public bool IsDescending => _isDescending;

        public IComparer<TKey> Comparer => _comparer;

        public bool Offer(TKey key, TValue value)
        {
            if (_count < Capacity)
            {
                _heap[_count] = new KeyValuePair<TKey, TValue>(key, value);
                SiftUp(_count);
                _count++;
                return true;
            }

            if (ShouldReplaceRoot(key))
            {
                _heap[0] = new KeyValuePair<TKey, TValue>(key, value);
                SiftDown(0);
                return true;
            }

            return false;
        }

        public int OfferBatch(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values)
        {
            if (keys.Length != values.Length)
            {
                throw new ArgumentException("Keys and values spans must have equal lengths.");
            }

            int accepted = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                if (Offer(keys[i], values[i]))
                {
                    accepted++;
                }
            }

            return accepted;
        }

        public int OfferBatchMasked(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, SelectionVectorMask mask)
        {
            ArgumentNullException.ThrowIfNull(mask);
            if (keys.Length != values.Length || keys.Length != mask.RowCount)
            {
                throw new ArgumentException("Keys, values, and mask must have equal lengths.");
            }

            int accepted = 0;
            ReadOnlySpan<int> indices = mask.GetSelectedIndices();
            for (int i = 0; i < indices.Length; i++)
            {
                int row = indices[i];
                if (Offer(keys[row], values[row]))
                {
                    accepted++;
                }
            }

            return accepted;
        }

        public bool TryPeekBoundary(out TKey key, out TValue value)
        {
            if (_count == 0)
            {
                key = default!;
                value = default!;
                return false;
            }

            key = _heap[0].Key;
            value = _heap[0].Value;
            return true;
        }

        public int MergeFrom(VectorizedTopNCollector<TKey, TValue> other)
        {
            ArgumentNullException.ThrowIfNull(other);
            int accepted = 0;
            for (int i = 0; i < other._count; i++)
            {
                if (Offer(other._heap[i].Key, other._heap[i].Value))
                {
                    accepted++;
                }
            }

            return accepted;
        }

        public List<KeyValuePair<TKey, TValue>> SnapshotSorted()
        {
            List<KeyValuePair<TKey, TValue>> items = new List<KeyValuePair<TKey, TValue>>(_count);
            for (int i = 0; i < _count; i++)
            {
                items.Add(_heap[i]);
            }

            items.Sort((a, b) =>
            {
                int cmp = _comparer.Compare(a.Key, b.Key);
                return _isDescending ? -cmp : cmp;
            });

            return items;
        }

        public List<KeyValuePair<TKey, TValue>> DrainSorted()
        {
            List<KeyValuePair<TKey, TValue>> sorted = SnapshotSorted();
            Clear();
            return sorted;
        }

        public void Clear()
        {
            Array.Clear(_heap, 0, _count);
            _count = 0;
        }

        private bool ShouldReplaceRoot(TKey candidate)
        {
            int cmp = _comparer.Compare(candidate, _heap[0].Key);
            return _isDescending ? cmp > 0 : cmp < 0;
        }

        private bool IsWorseThan(TKey left, TKey right)
        {
            int cmp = _comparer.Compare(left, right);
            return _isDescending ? cmp < 0 : cmp > 0;
        }

        private void SiftUp(int index)
        {
            while (index > 0)
            {
                int parent = (index - 1) >> 1;
                if (!IsWorseThan(_heap[index].Key, _heap[parent].Key))
                {
                    break;
                }

                Swap(index, parent);
                index = parent;
            }
        }

        private void SiftDown(int index)
        {
            while (true)
            {
                int left = (index << 1) + 1;
                int right = left + 1;
                int worst = index;

                if (left < _count && IsWorseThan(_heap[left].Key, _heap[worst].Key))
                {
                    worst = left;
                }

                if (right < _count && IsWorseThan(_heap[right].Key, _heap[worst].Key))
                {
                    worst = right;
                }

                if (worst == index)
                {
                    break;
                }

                Swap(index, worst);
                index = worst;
            }
        }

        private void Swap(int i, int j)
        {
            KeyValuePair<TKey, TValue> tmp = _heap[i];
            _heap[i] = _heap[j];
            _heap[j] = tmp;
        }
    }

    public static class TopNHelper
    {
        public static int[] SelectTopIndices(
            ReadOnlySpan<double> keys,
            int limit,
            bool descending = false,
            SelectionVectorMask? mask = null)
        {
            if (limit <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be greater than zero.");
            }

            if (keys.Length == 0)
            {
                return Array.Empty<int>();
            }

            VectorizedTopNCollector<double, int> collector = new VectorizedTopNCollector<double, int>(limit, descending);
            if (mask is not null)
            {
                if (mask.RowCount != keys.Length)
                {
                    throw new ArgumentException("Mask row count must match keys length.", nameof(mask));
                }

                ReadOnlySpan<int> indices = mask.GetSelectedIndices();
                for (int i = 0; i < indices.Length; i++)
                {
                    int row = indices[i];
                    if (!double.IsNaN(keys[row]))
                    {
                        collector.Offer(keys[row], row);
                    }
                }
            }
            else
            {
                for (int row = 0; row < keys.Length; row++)
                {
                    if (!double.IsNaN(keys[row]))
                    {
                        collector.Offer(keys[row], row);
                    }
                }
            }

            List<KeyValuePair<double, int>> sorted = collector.DrainSorted();
            int[] result = new int[sorted.Count];
            for (int i = 0; i < sorted.Count; i++)
            {
                result[i] = sorted[i].Value;
            }

            return result;
        }
    }
}
