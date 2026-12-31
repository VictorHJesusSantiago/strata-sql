using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Internals.Sorting;

public sealed class TopKBoundedPriorityHeap<T>
{
    private readonly T[] _heap;
    private readonly IComparer<T> _comparer;
    private readonly bool _keepSmallest;
    private int _count;

    public TopKBoundedPriorityHeap(int capacity, bool keepSmallest = true, IComparer<T>? comparer = null)
    {
        if (capacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity cannot be negative.");
        }

        Capacity = capacity;
        _keepSmallest = keepSmallest;
        _comparer = comparer ?? Comparer<T>.Default;
        _heap = capacity == 0 ? Array.Empty<T>() : new T[capacity];
    }

    public int Capacity { get; }

    public int Count => _count;

    public bool IsFull => _count == Capacity;

    public bool KeepSmallest => _keepSmallest;

    public long AcceptedCount { get; private set; }

    public long RejectedCount { get; private set; }

    public bool Offer(T item)
    {
        if (Capacity == 0)
        {
            RejectedCount++;
            return false;
        }

        if (_count < Capacity)
        {
            _heap[_count] = item;
            SiftUp(_count);
            _count++;
            AcceptedCount++;
            return true;
        }

        if (IsStrictlyBetter(item, _heap[0]))
        {
            _heap[0] = item;
            SiftDown(0);
            AcceptedCount++;
            return true;
        }

        RejectedCount++;
        return false;
    }

    public int OfferRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        int accepted = 0;
        foreach (T item in items)
        {
            if (Offer(item))
            {
                accepted++;
            }
        }

        return accepted;
    }

    public bool TryPeekBoundary([MaybeNullWhen(false)] out T boundary)
    {
        if (_count == 0)
        {
            boundary = default;
            return false;
        }

        boundary = _heap[0];
        return true;
    }

    public T PeekBoundary()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("Bounded priority heap is empty.");
        }

        return _heap[0];
    }

    public List<T> SnapshotSorted()
    {
        List<T> copy = new(_count);
        for (int i = 0; i < _count; i++)
        {
            copy.Add(_heap[i]);
        }

        copy.Sort((a, b) => _keepSmallest ? _comparer.Compare(a, b) : _comparer.Compare(b, a));
        return copy;
    }

    public List<T> DrainSorted()
    {
        List<T> result = SnapshotSorted();
        Clear();
        return result;
    }

    public void Clear()
    {
        if (_count > 0)
        {
            Array.Clear(_heap, 0, _count);
            _count = 0;
        }

        AcceptedCount = 0;
        RejectedCount = 0;
    }

    private bool IsStrictlyBetter(T candidate, T incumbent)
    {
        int cmp = _comparer.Compare(candidate, incumbent);
        return _keepSmallest ? cmp < 0 : cmp > 0;
    }

    private bool ShouldFloatAbove(T child, T parent)
    {
        int cmp = _comparer.Compare(child, parent);
        return _keepSmallest ? cmp > 0 : cmp < 0;
    }

    private void SiftUp(int index)
    {
        T value = _heap[index];
        while (index > 0)
        {
            int parent = (index - 1) >> 1;
            if (!ShouldFloatAbove(value, _heap[parent]))
            {
                break;
            }

            _heap[index] = _heap[parent];
            index = parent;
        }

        _heap[index] = value;
    }

    private void SiftDown(int index)
    {
        T value = _heap[index];
        int half = _count >> 1;

        while (index < half)
        {
            int child = (index << 1) + 1;
            T chosen = _heap[child];
            int right = child + 1;

            if (right < _count && ShouldFloatAbove(_heap[right], chosen))
            {
                child = right;
                chosen = _heap[right];
            }

            if (!ShouldFloatAbove(chosen, value))
            {
                break;
            }

            _heap[index] = chosen;
            index = child;
        }

        _heap[index] = value;
    }
}
