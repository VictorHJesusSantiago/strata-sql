using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.JoinStrategies;

public sealed record BroadcastJoinOptions(
    int MaxBuildRows = 100_000,
    long MaxEstimatedBuildBytes = 32L * 1024L * 1024L,
    bool EmitUnmatchedProbe = false,
    bool EmitUnmatchedBuild = false,
    bool MatchNullKeys = false)
{
    public void Validate()
    {
        if (MaxBuildRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBuildRows), "MaxBuildRows must be positive.");
        }

        if (MaxEstimatedBuildBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEstimatedBuildBytes), "MaxEstimatedBuildBytes must be positive.");
        }
    }
}

public sealed record BroadcastJoinStats(
    int BuildRows,
    long EstimatedBuildBytes,
    int ProbeRows,
    int MatchedRows,
    int UnmatchedProbeRows,
    int UnmatchedBuildRows,
    int PartitionsServed,
    double PartitionSkewRatio);

public sealed class BroadcastSmallTableJoin<TKey, TBuild, TProbe>
    where TKey : notnull
{
    private readonly BroadcastJoinOptions _options;
    private readonly Func<TBuild, TKey?> _buildKeySelector;
    private readonly Func<TProbe, TKey?> _probeKeySelector;
    private readonly IEqualityComparer<TKey> _keyComparer;
    private readonly Dictionary<TKey, List<int>> _hashTable;
    private readonly List<int> _nullKeyIndices = [];
    private readonly List<TBuild> _buildRows = [];
    private readonly List<bool> _buildMatched = [];

    private bool _isBuilt;
    private long _estimatedBuildBytes;
    private int _probeRows;
    private int _matchedRows;
    private int _unmatchedProbeRows;
    private int _partitionsServed;
    private int _maxPartitionRows;
    private int _minPartitionRows = int.MaxValue;

    public BroadcastSmallTableJoin(
        Func<TBuild, TKey?> buildKeySelector,
        Func<TProbe, TKey?> probeKeySelector,
        BroadcastJoinOptions? options = null,
        IEqualityComparer<TKey>? keyComparer = null)
    {
        _buildKeySelector = buildKeySelector ?? throw new ArgumentNullException(nameof(buildKeySelector));
        _probeKeySelector = probeKeySelector ?? throw new ArgumentNullException(nameof(probeKeySelector));
        _options = options ?? new BroadcastJoinOptions();
        _options.Validate();
        _keyComparer = keyComparer ?? EqualityComparer<TKey>.Default;
        _hashTable = new Dictionary<TKey, List<int>>(_keyComparer);
    }

    public bool IsBuilt => _isBuilt;

    public int BuildRowCount => _buildRows.Count;

    public BroadcastJoinOptions Options => _options;

    public bool CanBroadcast(int rowCount, long estimatedBytes)
    {
        if (rowCount < 0 || estimatedBytes < 0)
        {
            return false;
        }

        return rowCount <= _options.MaxBuildRows && estimatedBytes <= _options.MaxEstimatedBuildBytes;
    }

    public void Build(IEnumerable<TBuild> buildRows, Func<TBuild, long>? byteSizer = null)
    {
        ArgumentNullException.ThrowIfNull(buildRows);
        Reset();

        long runningBytes = 0;
        foreach (TBuild row in buildRows)
        {
            int nextIndex = _buildRows.Count;
            if (nextIndex + 1 > _options.MaxBuildRows)
            {
                throw new InvalidOperationException(
                    $"Build relation exceeds MaxBuildRows ({_options.MaxBuildRows}).");
            }

            long rowBytes = byteSizer is not null ? Math.Max(0, byteSizer(row)) : 64;
            if (runningBytes + rowBytes > _options.MaxEstimatedBuildBytes)
            {
                throw new InvalidOperationException(
                    $"Build relation exceeds MaxEstimatedBuildBytes ({_options.MaxEstimatedBuildBytes}).");
            }

            runningBytes += rowBytes;
            _buildRows.Add(row);
            _buildMatched.Add(false);

            TKey? key = _buildKeySelector(row);
            if (key is null)
            {
                if (_options.MatchNullKeys)
                {
                    _nullKeyIndices.Add(nextIndex);
                }
                continue;
            }

            if (!_hashTable.TryGetValue(key, out List<int>? bucket))
            {
                bucket = [];
                _hashTable[key] = bucket;
            }

            bucket.Add(nextIndex);
        }

        _estimatedBuildBytes = runningBytes;
        _isBuilt = true;
    }

    public List<TResult> ProbePartition<TResult>(
        IEnumerable<TProbe> probeRows,
        Func<TProbe?, TBuild?, TResult> projector)
    {
        ArgumentNullException.ThrowIfNull(probeRows);
        ArgumentNullException.ThrowIfNull(projector);
        EnsureBuilt();

        var output = new List<TResult>();
        int partitionCount = 0;

        foreach (TProbe probe in probeRows)
        {
            partitionCount++;
            _probeRows++;
            TKey? key = _probeKeySelector(probe);
            List<int>? matches = LookupIndices(key);

            if (matches is not null && matches.Count > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    int buildIndex = matches[i];
                    _buildMatched[buildIndex] = true;
                    _matchedRows++;
                    output.Add(projector(probe, _buildRows[buildIndex]));
                }
            }
            else if (_options.EmitUnmatchedProbe)
            {
                _unmatchedProbeRows++;
                output.Add(projector(probe, default));
            }
        }

        _partitionsServed++;
        _maxPartitionRows = Math.Max(_maxPartitionRows, partitionCount);
        _minPartitionRows = Math.Min(_minPartitionRows, partitionCount);
        return output;
    }

    public List<TResult> ProbeAllPartitions<TResult>(
        IEnumerable<IEnumerable<TProbe>> partitions,
        Func<TProbe?, TBuild?, TResult> projector)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentNullException.ThrowIfNull(projector);
        EnsureBuilt();

        var results = new List<TResult>();
        foreach (IEnumerable<TProbe> partition in partitions)
        {
            List<TResult> partResult = ProbePartition(partition, projector);
            results.AddRange(partResult);
        }

        if (_options.EmitUnmatchedBuild)
        {
            foreach (TBuild unmatched in GetUnmatchedBuildRows())
            {
                results.Add(projector(default, unmatched));
            }
        }

        return results;
    }

    public List<TBuild> GetUnmatchedBuildRows()
    {
        EnsureBuilt();
        var unmatched = new List<TBuild>();
        for (int i = 0; i < _buildRows.Count; i++)
        {
            if (!_buildMatched[i])
            {
                unmatched.Add(_buildRows[i]);
            }
        }

        return unmatched;
    }

    public BroadcastJoinStats GetStats()
    {
        int unmatchedBuild = 0;
        for (int i = 0; i < _buildMatched.Count; i++)
        {
            if (!_buildMatched[i])
            {
                unmatchedBuild++;
            }
        }

        double skewRatio = _partitionsServed == 0
            ? 0.0
            : _minPartitionRows <= 0
                ? _maxPartitionRows
                : (double)_maxPartitionRows / _minPartitionRows;

        return new BroadcastJoinStats(
            _buildRows.Count,
            _estimatedBuildBytes,
            _probeRows,
            _matchedRows,
            _unmatchedProbeRows,
            unmatchedBuild,
            _partitionsServed,
            skewRatio);
    }

    public void Reset()
    {
        _hashTable.Clear();
        _nullKeyIndices.Clear();
        _buildRows.Clear();
        _buildMatched.Clear();
        _isBuilt = false;
        _estimatedBuildBytes = 0;
        _probeRows = 0;
        _matchedRows = 0;
        _unmatchedProbeRows = 0;
        _partitionsServed = 0;
        _maxPartitionRows = 0;
        _minPartitionRows = int.MaxValue;
    }

    private List<int>? LookupIndices(TKey? key)
    {
        if (key is null)
        {
            return _options.MatchNullKeys && _nullKeyIndices.Count > 0 ? _nullKeyIndices : null;
        }

        return _hashTable.TryGetValue(key, out List<int>? indices) ? indices : null;
    }

    private void EnsureBuilt()
    {
        if (!_isBuilt)
        {
            throw new InvalidOperationException("Broadcast table must be built before probing.");
        }
    }
}
