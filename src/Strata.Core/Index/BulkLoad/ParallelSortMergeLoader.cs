using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Strata.Core.Index.BulkLoad;

public enum MergeDuplicateStrategy
{
    KeepAll,
    KeepFirst,
    KeepLast,
    Reject
}

public sealed record ParallelSortMergeOptions(
    int RunSize = 4096,
    int MaxDegreeOfParallelism = 0,
    MergeDuplicateStrategy DuplicateStrategy = MergeDuplicateStrategy.KeepAll,
    int BTreeOrder = 32,
    double FillFactor = 0.85);

public sealed record SortMergeStats(
    int TotalInputEntries,
    int OutputEntries,
    int RunsCreated,
    int DuplicatesResolved,
    int MergeLevels);

public sealed class ParallelSortMergeLoader<TKey, TValue>
{
    private readonly ParallelSortMergeOptions _options;
    private readonly IComparer<TKey> _comparer;

    public ParallelSortMergeLoader(
        ParallelSortMergeOptions? options = null,
        IComparer<TKey>? comparer = null)
    {
        _options = options ?? new ParallelSortMergeOptions();
        ValidateOptions(_options);
        _comparer = comparer ?? Comparer<TKey>.Default;
    }

    public ParallelSortMergeOptions Options => _options;

    public (IReadOnlyList<KeyValuePair<TKey, TValue>> Sorted, SortMergeStats Stats) SortAndMerge(
        IEnumerable<KeyValuePair<TKey, TValue>> entries,
        BulkIndexProgressTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        tracker?.EnterPhase(BulkLoadPhase.Reading);
        List<List<IndexedEntry>> runs = PartitionIntoRuns(entries, out int totalInput, tracker);

        if (runs.Count == 0)
        {
            return (Array.Empty<KeyValuePair<TKey, TValue>>(), new SortMergeStats(0, 0, 0, 0, 0));
        }

        tracker?.SetTotals(totalInput, runs.Count);
        tracker?.EnterPhase(BulkLoadPhase.Sorting);
        SortRunsInParallel(runs, tracker);

        tracker?.EnterPhase(BulkLoadPhase.Merging);
        List<KeyValuePair<TKey, TValue>> merged = MergeIndexedRuns(runs, out int duplicatesResolved);
        int mergeLevels = runs.Count <= 1 ? 0 : (int)Math.Ceiling(Math.Log(runs.Count, 2));

        SortMergeStats stats = new(totalInput, merged.Count, runs.Count, duplicatesResolved, mergeLevels);
        return (merged, stats);
    }

    public (BulkBTree<TKey, TValue> Tree, SortMergeStats Stats) BuildIndex(
        IEnumerable<KeyValuePair<TKey, TValue>> entries,
        BulkIndexProgressTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        (IReadOnlyList<KeyValuePair<TKey, TValue>> sorted, SortMergeStats stats) = SortAndMerge(entries, tracker);

        tracker?.EnterPhase(BulkLoadPhase.BuildingTree);
        bool allowDuplicates = _options.DuplicateStrategy == MergeDuplicateStrategy.KeepAll;
        BottomUpBTreeLoader<TKey, TValue> loader = new(
            _options.BTreeOrder,
            _options.FillFactor,
            _comparer,
            allowDuplicates);

        BulkBTree<TKey, TValue> tree = loader.Load(sorted);
        tracker?.ReportProgress(sorted.Count);
        return (tree, stats);
    }

    public IReadOnlyList<KeyValuePair<TKey, TValue>> MergeSortedRuns(
        IReadOnlyList<IReadOnlyList<KeyValuePair<TKey, TValue>>> runs,
        out int duplicatesResolved)
    {
        ArgumentNullException.ThrowIfNull(runs);

        List<List<IndexedEntry>> indexedRuns = new(runs.Count);
        long globalSequence = 0;

        for (int r = 0; r < runs.Count; r++)
        {
            IReadOnlyList<KeyValuePair<TKey, TValue>> run = runs[r];
            List<IndexedEntry> copy = new(run.Count);
            for (int i = 0; i < run.Count; i++)
            {
                copy.Add(new IndexedEntry(run[i].Key, run[i].Value, globalSequence++));
            }

            indexedRuns.Add(copy);
        }

        return MergeIndexedRuns(indexedRuns, out duplicatesResolved);
    }

    private List<List<IndexedEntry>> PartitionIntoRuns(
        IEnumerable<KeyValuePair<TKey, TValue>> entries,
        out int totalInput,
        BulkIndexProgressTracker? tracker)
    {
        List<List<IndexedEntry>> runs = new();
        List<IndexedEntry> current = new(_options.RunSize);
        long sequence = 0;
        totalInput = 0;

        foreach (KeyValuePair<TKey, TValue> entry in entries)
        {
            current.Add(new IndexedEntry(entry.Key, entry.Value, sequence++));
            totalInput += 1;

            if (current.Count >= _options.RunSize)
            {
                runs.Add(current);
                current = new List<IndexedEntry>(_options.RunSize);
            }
        }

        if (current.Count > 0)
        {
            runs.Add(current);
        }

        tracker?.ReportProgress(totalInput);
        return runs;
    }

    private void SortRunsInParallel(List<List<IndexedEntry>> runs, BulkIndexProgressTracker? tracker)
    {
        IndexedEntryComparer entryComparer = new(_comparer);
        ParallelOptions parallelOptions = new();
        if (_options.MaxDegreeOfParallelism > 0)
        {
            parallelOptions.MaxDegreeOfParallelism = _options.MaxDegreeOfParallelism;
        }

        Parallel.For(0, runs.Count, parallelOptions, runIndex =>
        {
            runs[runIndex].Sort(entryComparer);
            tracker?.ReportRunCompleted();
        });
    }

    private List<KeyValuePair<TKey, TValue>> MergeIndexedRuns(
        List<List<IndexedEntry>> runs,
        out int duplicatesResolved)
    {
        PriorityQueue<RunCursor, IndexedEntry> queue = new(
            runs.Count,
            new IndexedEntryComparer(_comparer));

        int estimatedTotal = 0;
        for (int r = 0; r < runs.Count; r++)
        {
            if (runs[r].Count > 0)
            {
                estimatedTotal += runs[r].Count;
                queue.Enqueue(new RunCursor(r, 0), runs[r][0]);
            }
        }

        List<KeyValuePair<TKey, TValue>> output = new(estimatedTotal);
        duplicatesResolved = 0;
        bool hasPending = false;
        TKey? pendingKey = default;
        TValue? pendingValue = default;

        while (queue.TryDequeue(out RunCursor cursor, out IndexedEntry current))
        {
            int nextIndex = cursor.ItemIndex + 1;
            List<IndexedEntry> run = runs[cursor.RunIndex];
            if (nextIndex < run.Count)
            {
                queue.Enqueue(new RunCursor(cursor.RunIndex, nextIndex), run[nextIndex]);
            }

            if (!hasPending)
            {
                hasPending = true;
                pendingKey = current.Key;
                pendingValue = current.Value;
                continue;
            }

            int cmp = _comparer.Compare(pendingKey, current.Key);
            if (cmp == 0)
            {
                switch (_options.DuplicateStrategy)
                {
                    case MergeDuplicateStrategy.KeepAll:
                        output.Add(new KeyValuePair<TKey, TValue>(pendingKey!, pendingValue!));
                        pendingKey = current.Key;
                        pendingValue = current.Value;
                        break;
                    case MergeDuplicateStrategy.KeepFirst:
                        duplicatesResolved += 1;
                        break;
                    case MergeDuplicateStrategy.KeepLast:
                        duplicatesResolved += 1;
                        pendingKey = current.Key;
                        pendingValue = current.Value;
                        break;
                    case MergeDuplicateStrategy.Reject:
                        throw new InvalidOperationException("Duplicate key encountered during sort-merge.");
                }
            }
            else
            {
                output.Add(new KeyValuePair<TKey, TValue>(pendingKey!, pendingValue!));
                pendingKey = current.Key;
                pendingValue = current.Value;
            }
        }

        if (hasPending)
        {
            output.Add(new KeyValuePair<TKey, TValue>(pendingKey!, pendingValue!));
        }

        return output;
    }

    private static void ValidateOptions(ParallelSortMergeOptions options)
    {
        if (options.RunSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Run size must be at least 1.");
        }

        if (options.MaxDegreeOfParallelism < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDegreeOfParallelism cannot be negative.");
        }

        if (options.BTreeOrder < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "B+-tree order must be at least 4.");
        }

        if (options.FillFactor < 0.5 || options.FillFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Fill factor must be within [0.5, 1.0].");
        }
    }

    private readonly record struct IndexedEntry(TKey Key, TValue Value, long Sequence);
    private readonly record struct RunCursor(int RunIndex, int ItemIndex);

    private sealed class IndexedEntryComparer : IComparer<IndexedEntry>
    {
        private readonly IComparer<TKey> _keyComparer;

        public IndexedEntryComparer(IComparer<TKey> keyComparer)
        {
            _keyComparer = keyComparer;
        }

        public int Compare(IndexedEntry x, IndexedEntry y)
        {
            int keyCmp = _keyComparer.Compare(x.Key, y.Key);
            return keyCmp != 0 ? keyCmp : x.Sequence.CompareTo(y.Sequence);
        }
    }
}
