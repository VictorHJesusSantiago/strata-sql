using System;
using System.Collections.Generic;

namespace Strata.Core.Internals.Sorting;

public sealed class TournamentTreeKWayHeap<T>
{
    private const int EmptySentinel = -1;

    private readonly IReadOnlyList<T>[] _runs;
    private readonly int[] _positions;
    private readonly bool[] _exhausted;
    private readonly int[] _losers;
    private readonly IComparer<T> _comparer;
    private int _winner;

    public TournamentTreeKWayHeap(IReadOnlyList<IReadOnlyList<T>> runs, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(runs);

        _comparer = comparer ?? Comparer<T>.Default;
        _runs = new IReadOnlyList<T>[runs.Count];
        for (int i = 0; i < runs.Count; i++)
        {
            IReadOnlyList<T>? run = runs[i];
            if (run is null)
            {
                throw new ArgumentException($"Run at index {i} is null.", nameof(runs));
            }

            _runs[i] = run;
        }

        _positions = new int[_runs.Length];
        _exhausted = new bool[_runs.Length];
        _losers = new int[_runs.Length];

        Reset();
    }

    public int RunCount => _runs.Length;

    public int ActiveRunCount { get; private set; }

    public long TotalConsumed { get; private set; }

    public bool HasNext => _winner != EmptySentinel;

    public void Reset()
    {
        ActiveRunCount = 0;
        TotalConsumed = 0;

        for (int i = 0; i < _runs.Length; i++)
        {
            _positions[i] = 0;
            bool isEmpty = _runs[i].Count == 0;
            _exhausted[i] = isEmpty;
            if (!isEmpty)
            {
                ActiveRunCount++;
            }

            _losers[i] = EmptySentinel;
        }

        BuildTree();
    }

    public T Peek()
    {
        if (!HasNext)
        {
            throw new InvalidOperationException("Tournament tree is exhausted.");
        }

        return _runs[_winner][_positions[_winner]];
    }

    public T Pop()
    {
        if (!HasNext)
        {
            throw new InvalidOperationException("Tournament tree is exhausted.");
        }

        int runIndex = _winner;
        int pos = _positions[runIndex];
        T value = _runs[runIndex][pos];

        pos++;
        _positions[runIndex] = pos;
        TotalConsumed++;

        if (pos >= _runs[runIndex].Count)
        {
            _exhausted[runIndex] = true;
            ActiveRunCount--;
        }

        ReplayFromLeaf(runIndex);
        return value;
    }

    public List<T> DrainAll()
    {
        List<T> output = new();
        DrainTo(output);
        return output;
    }

    public void DrainTo(ICollection<T> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        while (HasNext)
        {
            destination.Add(Pop());
        }
    }

    public List<T> DrainLimit(int maxItems)
    {
        if (maxItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems), maxItems, "Limit cannot be negative.");
        }

        List<T> output = new(maxItems);
        while (output.Count < maxItems && HasNext)
        {
            output.Add(Pop());
        }

        return output;
    }

    public int CompareCurrentRuns(int leftRun, int rightRun)
    {
        bool leftEmpty = leftRun == EmptySentinel || _exhausted[leftRun];
        bool rightEmpty = rightRun == EmptySentinel || _exhausted[rightRun];

        if (leftEmpty && rightEmpty)
        {
            return 0;
        }

        if (leftEmpty)
        {
            return 1;
        }

        if (rightEmpty)
        {
            return -1;
        }

        T leftVal = _runs[leftRun][_positions[leftRun]];
        T rightVal = _runs[rightRun][_positions[rightRun]];
        int cmp = _comparer.Compare(leftVal, rightVal);
        if (cmp != 0)
        {
            return cmp;
        }

        return leftRun.CompareTo(rightRun);
    }

    private void BuildTree()
    {
        int k = _runs.Length;
        if (k == 0 || ActiveRunCount == 0)
        {
            _winner = EmptySentinel;
            return;
        }

        if (k == 1)
        {
            _winner = _exhausted[0] ? EmptySentinel : 0;
            return;
        }

        int[] winners = new int[k];
        int firstNonEmpty = EmptySentinel;
        for (int i = 0; i < k; i++)
        {
            if (!_exhausted[i])
            {
                firstNonEmpty = i;
                break;
            }
        }

        for (int i = 0; i < k; i++)
        {
            _losers[i] = EmptySentinel;
            winners[i] = EmptySentinel;
        }

        _winner = firstNonEmpty;
        for (int i = k - 1; i >= 0; i--)
        {
            int contender = i;
            int node = (i + k) >> 1;

            while (node > 0)
            {
                int existing = _losers[node];
                if (existing == EmptySentinel)
                {
                    _losers[node] = contender;
                    contender = EmptySentinel;
                    break;
                }

                if (CompareCurrentRuns(contender, existing) > 0)
                {
                    _losers[node] = contender;
                    contender = existing;
                }

                node >>= 1;
            }

            if (contender != EmptySentinel)
            {
                winners[0] = contender;
            }
        }

        _winner = winners[0] == EmptySentinel ? firstNonEmpty : winners[0];
    }

    private void ReplayFromLeaf(int runIndex)
    {
        int k = _runs.Length;
        if (ActiveRunCount == 0)
        {
            _winner = EmptySentinel;
            return;
        }

        if (k == 1)
        {
            _winner = _exhausted[0] ? EmptySentinel : 0;
            return;
        }

        int contender = _exhausted[runIndex] ? EmptySentinel : runIndex;
        int node = (runIndex + k) >> 1;

        while (node > 0)
        {
            int challenger = _losers[node];
            if (CompareCurrentRuns(contender, challenger) > 0)
            {
                _losers[node] = contender;
                contender = challenger;
            }

            node >>= 1;
        }

        _winner = contender;
    }
}
