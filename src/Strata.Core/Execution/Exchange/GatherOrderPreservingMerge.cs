using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Execution.Exchange
{
    public sealed class GatherOrderPreservingMerge<T>
    {
        private readonly struct HeapNode
        {
            public HeapNode(T value, int streamId, long sequence)
            {
                Value = value;
                StreamId = streamId;
                Sequence = sequence;
            }

            public T Value { get; }
            public int StreamId { get; }
            public long Sequence { get; }
        }

        private readonly Queue<T>[] _streams;
        private readonly bool[] _streamCompleted;
        private readonly bool[] _streamInHeap;
        private readonly bool[] _hasLastPushed;
        private readonly T[] _lastPushed;
        private readonly List<HeapNode> _heap;
        private readonly IComparer<T> _comparer;
        private readonly bool _ascending;
        private readonly bool _deduplicate;
        private readonly bool _validateStreamOrder;
        private long _nextSequence;
        private long _totalEmitted;
        private long _totalDuplicatesSkipped;
        private bool _hasLastEmitted;
        private T _lastEmitted = default!;

        public GatherOrderPreservingMerge(
            int streamCount,
            IComparer<T>? comparer = null,
            bool ascending = true,
            bool deduplicate = false,
            bool validateStreamOrder = true)
        {
            if (streamCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(streamCount), "Stream count must be at least 1.");
            }

            _comparer = comparer ?? Comparer<T>.Default;
            _ascending = ascending;
            _deduplicate = deduplicate;
            _validateStreamOrder = validateStreamOrder;
            _streams = new Queue<T>[streamCount];
            _streamCompleted = new bool[streamCount];
            _streamInHeap = new bool[streamCount];
            _hasLastPushed = new bool[streamCount];
            _lastPushed = new T[streamCount];
            _heap = new List<HeapNode>(streamCount);

            for (int i = 0; i < streamCount; i++)
            {
                _streams[i] = new Queue<T>();
            }
        }

        public int StreamCount => _streams.Length;
        public long TotalEmitted => _totalEmitted;
        public long TotalDuplicatesSkipped => _totalDuplicatesSkipped;

        public int PendingBufferedCount
        {
            get
            {
                int total = _heap.Count;
                for (int i = 0; i < _streams.Length; i++)
                {
                    total += _streams[i].Count;
                }
                return total;
            }
        }

        public bool IsExhausted
        {
            get
            {
                for (int i = 0; i < _streams.Length; i++)
                {
                    if (!_streamCompleted[i] || _streams[i].Count > 0)
                    {
                        return false;
                    }
                }
                return _heap.Count == 0;
            }
        }

        public void PushItem(int streamId, T item)
        {
            ValidateStreamId(streamId);
            if (_streamCompleted[streamId])
            {
                throw new InvalidOperationException($"Cannot push items to completed stream {streamId}.");
            }

            if (_validateStreamOrder && _hasLastPushed[streamId])
            {
                int order = CompareValues(_lastPushed[streamId], item);
                if (order > 0)
                {
                    throw new InvalidOperationException($"Stream {streamId} received out-of-order item.");
                }
            }

            _lastPushed[streamId] = item;
            _hasLastPushed[streamId] = true;

            if (!_streamInHeap[streamId])
            {
                _streamInHeap[streamId] = true;
                HeapPush(new HeapNode(item, streamId, _nextSequence++));
            }
            else
            {
                _streams[streamId].Enqueue(item);
            }
        }

        public void PushBatch(int streamId, IEnumerable<T> items)
        {
            ArgumentNullException.ThrowIfNull(items);
            foreach (T item in items)
            {
                PushItem(streamId, item);
            }
        }

        public void CompleteStream(int streamId)
        {
            ValidateStreamId(streamId);
            _streamCompleted[streamId] = true;
        }

        public void CompleteAll()
        {
            for (int i = 0; i < _streams.Length; i++)
            {
                _streamCompleted[i] = true;
            }
        }

        public IReadOnlyList<int> GetBlockedStreamIds()
        {
            var blocked = new List<int>();
            for (int i = 0; i < _streams.Length; i++)
            {
                if (!_streamCompleted[i] && !_streamInHeap[i])
                {
                    blocked.Add(i);
                }
            }
            return blocked;
        }

        public bool PeekMinimum([MaybeNullWhen(false)] out T item)
        {
            if (!CanEmitNext() || _heap.Count == 0)
            {
                item = default;
                return false;
            }
            item = _heap[0].Value;
            return true;
        }

        public bool TryMergeNext([MaybeNullWhen(false)] out T item)
        {
            while (CanEmitNext() && _heap.Count > 0)
            {
                HeapNode min = HeapPop();
                int streamId = min.StreamId;
                if (_streams[streamId].Count > 0)
                {
                    T nextFromStream = _streams[streamId].Dequeue();
                    HeapPush(new HeapNode(nextFromStream, streamId, _nextSequence++));
                }
                else
                {
                    _streamInHeap[streamId] = false;
                }

                if (_deduplicate && _hasLastEmitted && _comparer.Compare(_lastEmitted, min.Value) == 0)
                {
                    _totalDuplicatesSkipped++;
                    continue;
                }

                _lastEmitted = min.Value;
                _hasLastEmitted = true;
                _totalEmitted++;
                item = min.Value;
                return true;
            }

            item = default;
            return false;
        }

        public IReadOnlyList<T> MergeAvailable()
        {
            var result = new List<T>();
            while (TryMergeNext(out T? item))
            {
                result.Add(item);
            }
            return result;
        }

        private bool CanEmitNext()
        {
            for (int i = 0; i < _streams.Length; i++)
            {
                if (!_streamCompleted[i] && !_streamInHeap[i])
                {
                    return false;
                }
            }
            return true;
        }

        private int CompareValues(T left, T right)
        {
            int cmp = _comparer.Compare(left, right);
            return _ascending ? cmp : -cmp;
        }

        private int CompareNodes(HeapNode left, HeapNode right)
        {
            int cmp = CompareValues(left.Value, right.Value);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = left.StreamId.CompareTo(right.StreamId);
            return cmp != 0 ? cmp : left.Sequence.CompareTo(right.Sequence);
        }

        private void HeapPush(HeapNode node)
        {
            _heap.Add(node);
            int child = _heap.Count - 1;
            while (child > 0)
            {
                int parent = (child - 1) >> 1;
                if (CompareNodes(_heap[child], _heap[parent]) >= 0)
                {
                    break;
                }
                (_heap[child], _heap[parent]) = (_heap[parent], _heap[child]);
                child = parent;
            }
        }

        private HeapNode HeapPop()
        {
            HeapNode root = _heap[0];
            int lastIndex = _heap.Count - 1;
            _heap[0] = _heap[lastIndex];
            _heap.RemoveAt(lastIndex);

            int parent = 0;
            while (true)
            {
                int left = (parent << 1) + 1;
                int right = left + 1;
                int smallest = parent;

                if (left < _heap.Count && CompareNodes(_heap[left], _heap[smallest]) < 0)
                {
                    smallest = left;
                }
                if (right < _heap.Count && CompareNodes(_heap[right], _heap[smallest]) < 0)
                {
                    smallest = right;
                }
                if (smallest == parent)
                {
                    break;
                }
                (_heap[parent], _heap[smallest]) = (_heap[smallest], _heap[parent]);
                parent = smallest;
            }

            return root;
        }

        private void ValidateStreamId(int streamId)
        {
            if (streamId < 0 || streamId >= _streams.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(streamId), $"Stream id {streamId} is out of range [0, {_streams.Length - 1}].");
            }
        }
    }
}
