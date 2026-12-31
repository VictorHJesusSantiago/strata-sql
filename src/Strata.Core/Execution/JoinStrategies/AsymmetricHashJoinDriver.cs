using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.JoinStrategies;

public enum AsymmetricJoinState
{
    Initialized,
    BuildingLeft,
    SwappedToRightBuild,
    Spilled,
    Completed
}

public sealed record AsymmetricHashJoinOptions(
    int MaxBuildRowsBeforeSwap = 1_024,
    long MaxBuildMemoryBytes = 16L * 1024L * 1024L,
    int SpillPartitionCount = 8,
    bool AllowRoleSwap = true,
    bool MatchNullKeys = false)
{
    public void Validate()
    {
        if (MaxBuildRowsBeforeSwap <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBuildRowsBeforeSwap), "Must be positive.");
        }

        if (MaxBuildMemoryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBuildMemoryBytes), "Must be positive.");
        }

        if (SpillPartitionCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(SpillPartitionCount), "Must be at least 2.");
        }
    }
}

public sealed record AsymmetricHashJoinStats(
    AsymmetricJoinState State,
    int LeftIngested,
    int RightIngested,
    int MatchedPairs,
    int RoleSwaps,
    int SpillPartitionsUsed,
    int SpilledRows,
    long PeakEstimatedBytes);

public sealed class AsymmetricHashJoinDriver<TKey, TLeft, TRight>
    where TKey : notnull
{
    private readonly Func<TLeft, TKey?> _leftKeySelector;
    private readonly Func<TRight, TKey?> _rightKeySelector;
    private readonly AsymmetricHashJoinOptions _options;
    private readonly IEqualityComparer<TKey> _comparer;

    private readonly Dictionary<TKey, List<TLeft>> _leftTable;
    private readonly Dictionary<TKey, List<TRight>> _rightTable;
    private readonly List<TLeft> _leftBuffer = [];
    private readonly List<TRight> _rightBuffer = [];
    private readonly List<TLeft> _nullLeftRows = [];
    private readonly List<TRight> _nullRightRows = [];

    private AsymmetricJoinState _state = AsymmetricJoinState.Initialized;
    private int _leftIngested;
    private int _rightIngested;
    private int _matchedPairs;
    private int _roleSwaps;
    private int _spillPartitionsUsed;
    private int _spilledRows;
    private long _peakBytes;

    public AsymmetricHashJoinDriver(
        Func<TLeft, TKey?> leftKeySelector,
        Func<TRight, TKey?> rightKeySelector,
        AsymmetricHashJoinOptions? options = null,
        IEqualityComparer<TKey>? comparer = null)
    {
        _leftKeySelector = leftKeySelector ?? throw new ArgumentNullException(nameof(leftKeySelector));
        _rightKeySelector = rightKeySelector ?? throw new ArgumentNullException(nameof(rightKeySelector));
        _options = options ?? new AsymmetricHashJoinOptions();
        _options.Validate();
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _leftTable = new Dictionary<TKey, List<TLeft>>(_comparer);
        _rightTable = new Dictionary<TKey, List<TRight>>(_comparer);
    }

    public AsymmetricJoinState State => _state;

    public List<(TLeft Left, TRight Right)> Execute(
        IEnumerable<TLeft> leftRows,
        IEnumerable<TRight> rightRows,
        Func<TLeft, long>? leftByteSizer = null,
        Func<TRight, long>? rightByteSizer = null)
    {
        ArgumentNullException.ThrowIfNull(leftRows);
        ArgumentNullException.ThrowIfNull(rightRows);

        Reset();
        _state = AsymmetricJoinState.BuildingLeft;

        long estimatedBytes = 0;
        foreach (TLeft left in leftRows)
        {
            _leftIngested++;
            _leftBuffer.Add(left);
            estimatedBytes += leftByteSizer is not null ? Math.Max(0, leftByteSizer(left)) : 64;
            _peakBytes = Math.Max(_peakBytes, estimatedBytes);
        }

        foreach (TRight right in rightRows)
        {
            _rightIngested++;
            _rightBuffer.Add(right);
            estimatedBytes += rightByteSizer is not null ? Math.Max(0, rightByteSizer(right)) : 64;
            _peakBytes = Math.Max(_peakBytes, estimatedBytes);
        }

        bool exceedsSwapThreshold = _leftBuffer.Count > _options.MaxBuildRowsBeforeSwap;
        bool exceedsMemoryBudget = estimatedBytes > _options.MaxBuildMemoryBytes;

        List<(TLeft Left, TRight Right)> output;
        if (exceedsMemoryBudget)
        {
            output = ExecuteGraceSpillJoin();
        }
        else if (_options.AllowRoleSwap && exceedsSwapThreshold && _rightBuffer.Count < _leftBuffer.Count)
        {
            _roleSwaps++;
            _state = AsymmetricJoinState.SwappedToRightBuild;
            output = ExecuteRightBuildJoin();
        }
        else
        {
            _state = AsymmetricJoinState.BuildingLeft;
            output = ExecuteLeftBuildJoin();
        }

        _state = AsymmetricJoinState.Completed;
        return output;
    }

    public int ComputePartition(TKey key, int partitionCount)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (partitionCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be positive.");
        }

        int rawHash = _comparer.GetHashCode(key);
        uint mixed = unchecked((uint)rawHash * 2654435761u);
        return (int)(mixed % (uint)partitionCount);
    }

    public AsymmetricHashJoinStats GetStats()
    {
        return new AsymmetricHashJoinStats(
            _state,
            _leftIngested,
            _rightIngested,
            _matchedPairs,
            _roleSwaps,
            _spillPartitionsUsed,
            _spilledRows,
            _peakBytes);
    }

    public void Reset()
    {
        _leftTable.Clear();
        _rightTable.Clear();
        _leftBuffer.Clear();
        _rightBuffer.Clear();
        _nullLeftRows.Clear();
        _nullRightRows.Clear();
        _state = AsymmetricJoinState.Initialized;
        _leftIngested = 0;
        _rightIngested = 0;
        _matchedPairs = 0;
        _roleSwaps = 0;
        _spillPartitionsUsed = 0;
        _spilledRows = 0;
        _peakBytes = 0;
    }

    private List<(TLeft Left, TRight Right)> ExecuteLeftBuildJoin()
    {
        IndexLeft(_leftBuffer);
        var matches = new List<(TLeft Left, TRight Right)>();

        for (int i = 0; i < _rightBuffer.Count; i++)
        {
            TRight right = _rightBuffer[i];
            TKey? key = _rightKeySelector(right);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    for (int n = 0; n < _nullLeftRows.Count; n++)
                    {
                        _matchedPairs++;
                        matches.Add((_nullLeftRows[n], right));
                    }
                }
                continue;
            }

            if (_leftTable.TryGetValue(key, out List<TLeft>? bucket))
            {
                for (int b = 0; b < bucket.Count; b++)
                {
                    _matchedPairs++;
                    matches.Add((bucket[b], right));
                }
            }
        }

        return matches;
    }

    private List<(TLeft Left, TRight Right)> ExecuteRightBuildJoin()
    {
        IndexRight(_rightBuffer);
        var matches = new List<(TLeft Left, TRight Right)>();

        for (int i = 0; i < _leftBuffer.Count; i++)
        {
            TLeft left = _leftBuffer[i];
            TKey? key = _leftKeySelector(left);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    for (int n = 0; n < _nullRightRows.Count; n++)
                    {
                        _matchedPairs++;
                        matches.Add((left, _nullRightRows[n]));
                    }
                }
                continue;
            }

            if (_rightTable.TryGetValue(key, out List<TRight>? bucket))
            {
                for (int b = 0; b < bucket.Count; b++)
                {
                    _matchedPairs++;
                    matches.Add((left, bucket[b]));
                }
            }
        }

        return matches;
    }

    private List<(TLeft Left, TRight Right)> ExecuteGraceSpillJoin()
    {
        _state = AsymmetricJoinState.Spilled;
        int partitions = _options.SpillPartitionCount;
        var leftPartitions = new List<TLeft>[partitions];
        var rightPartitions = new List<TRight>[partitions];
        for (int p = 0; p < partitions; p++)
        {
            leftPartitions[p] = [];
            rightPartitions[p] = [];
        }

        for (int i = 0; i < _leftBuffer.Count; i++)
        {
            TKey? key = _leftKeySelector(_leftBuffer[i]);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    _nullLeftRows.Add(_leftBuffer[i]);
                }
                continue;
            }

            leftPartitions[ComputePartition(key, partitions)].Add(_leftBuffer[i]);
            _spilledRows++;
        }

        for (int i = 0; i < _rightBuffer.Count; i++)
        {
            TKey? key = _rightKeySelector(_rightBuffer[i]);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    _nullRightRows.Add(_rightBuffer[i]);
                }
                continue;
            }

            rightPartitions[ComputePartition(key, partitions)].Add(_rightBuffer[i]);
            _spilledRows++;
        }

        var matches = new List<(TLeft Left, TRight Right)>();
        for (int p = 0; p < partitions; p++)
        {
            if (leftPartitions[p].Count == 0 || rightPartitions[p].Count == 0)
            {
                continue;
            }

            _spillPartitionsUsed++;
            _leftTable.Clear();
            foreach (TLeft left in leftPartitions[p])
            {
                TKey? key = _leftKeySelector(left);
                if (key is not null)
                {
                    AddToBucket(_leftTable, key, left);
                }
            }

            foreach (TRight right in rightPartitions[p])
            {
                TKey? key = _rightKeySelector(right);
                if (key is not null && _leftTable.TryGetValue(key, out List<TLeft>? bucket))
                {
                    for (int b = 0; b < bucket.Count; b++)
                    {
                        _matchedPairs++;
                        matches.Add((bucket[b], right));
                    }
                }
            }
        }

        if (_options.MatchNullKeys)
        {
            for (int i = 0; i < _nullLeftRows.Count; i++)
            {
                for (int j = 0; j < _nullRightRows.Count; j++)
                {
                    _matchedPairs++;
                    matches.Add((_nullLeftRows[i], _nullRightRows[j]));
                }
            }
        }

        return matches;
    }

    private void IndexLeft(List<TLeft> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            TKey? key = _leftKeySelector(rows[i]);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    _nullLeftRows.Add(rows[i]);
                }
                continue;
            }

            AddToBucket(_leftTable, key, rows[i]);
        }
    }

    private void IndexRight(List<TRight> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            TKey? key = _rightKeySelector(rows[i]);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    _nullRightRows.Add(rows[i]);
                }
                continue;
            }

            AddToBucket(_rightTable, key, rows[i]);
        }
    }

    private static void AddToBucket<TRow>(Dictionary<TKey, List<TRow>> table, TKey key, TRow row)
    {
        if (!table.TryGetValue(key, out List<TRow>? bucket))
        {
            bucket = [];
            table[key] = bucket;
        }

        bucket.Add(row);
    }
}
