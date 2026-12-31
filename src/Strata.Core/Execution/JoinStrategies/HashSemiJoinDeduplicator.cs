using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.JoinStrategies;

public enum SemiJoinMode
{
    Semi,
    Anti,
    NullAwareAnti
}

public sealed record SemiJoinStats(
    int BuildRows,
    int BuildNullKeys,
    int BuildDistinctKeys,
    int ProbeRows,
    int EmittedRows,
    int DeduplicatedProbeRows,
    int SuppressedByNullAwareAnti);

public sealed class HashSemiJoinDeduplicator<TKey, TRow>
    where TKey : notnull
{
    private readonly IEqualityComparer<TKey> _keyComparer;
    private readonly HashSet<TKey> _buildKeys;

    private int _buildRows;
    private int _buildNullKeys;
    private int _probeRows;
    private int _emittedRows;
    private int _deduplicatedProbeRows;
    private int _suppressedByNullAwareAnti;

    public HashSemiJoinDeduplicator(IEqualityComparer<TKey>? keyComparer = null)
    {
        _keyComparer = keyComparer ?? EqualityComparer<TKey>.Default;
        _buildKeys = new HashSet<TKey>(_keyComparer);
    }

    public bool HasBuildNullKeys => _buildNullKeys > 0;

    public int DistinctBuildKeyCount => _buildKeys.Count;

    public void Build(IEnumerable<TKey?> buildKeys)
    {
        ArgumentNullException.ThrowIfNull(buildKeys);
        Reset();

        foreach (TKey? key in buildKeys)
        {
            TryAddBuildKey(key);
        }
    }

    public bool TryAddBuildKey(TKey? key)
    {
        _buildRows++;
        if (key is null)
        {
            _buildNullKeys++;
            return false;
        }

        return _buildKeys.Add(key);
    }

    public bool ContainsMatch(TKey? key)
    {
        if (key is null)
        {
            return false;
        }

        return _buildKeys.Contains(key);
    }

    public List<TRow> Execute(
        IEnumerable<TRow> probeRows,
        Func<TRow, TKey?> keySelector,
        SemiJoinMode mode,
        bool deduplicateProbe = false)
    {
        ArgumentNullException.ThrowIfNull(probeRows);
        ArgumentNullException.ThrowIfNull(keySelector);
        ValidateMode(mode);

        var output = new List<TRow>();
        HashSet<TKey>? seenProbeKeys = deduplicateProbe ? new HashSet<TKey>(_keyComparer) : null;
        bool seenNullProbeKey = false;

        foreach (TRow row in probeRows)
        {
            _probeRows++;
            TKey? key = keySelector(row);

            if (deduplicateProbe)
            {
                if (key is null)
                {
                    if (seenNullProbeKey)
                    {
                        _deduplicatedProbeRows++;
                        continue;
                    }
                    seenNullProbeKey = true;
                }
                else if (seenProbeKeys is not null && !seenProbeKeys.Add(key))
                {
                    _deduplicatedProbeRows++;
                    continue;
                }
            }

            bool emit = EvaluatePredicate(key, mode);
            if (emit)
            {
                _emittedRows++;
                output.Add(row);
            }
        }

        return output;
    }

    public List<TKey?> FilterMatchingKeys(
        IEnumerable<TKey?> probeKeys,
        SemiJoinMode mode,
        bool deduplicateProbe = false)
    {
        ArgumentNullException.ThrowIfNull(probeKeys);
        ValidateMode(mode);

        var result = new List<TKey?>();
        HashSet<TKey>? seenKeys = deduplicateProbe ? new HashSet<TKey>(_keyComparer) : null;
        bool seenNull = false;

        foreach (TKey? key in probeKeys)
        {
            _probeRows++;
            if (deduplicateProbe)
            {
                if (key is null)
                {
                    if (seenNull)
                    {
                        _deduplicatedProbeRows++;
                        continue;
                    }
                    seenNull = true;
                }
                else if (seenKeys is not null && !seenKeys.Add(key))
                {
                    _deduplicatedProbeRows++;
                    continue;
                }
            }

            if (EvaluatePredicate(key, mode))
            {
                _emittedRows++;
                result.Add(key);
            }
        }

        return result;
    }

    public SemiJoinStats GetStats()
    {
        return new SemiJoinStats(
            _buildRows,
            _buildNullKeys,
            _buildKeys.Count,
            _probeRows,
            _emittedRows,
            _deduplicatedProbeRows,
            _suppressedByNullAwareAnti);
    }

    public void Reset()
    {
        _buildKeys.Clear();
        _buildRows = 0;
        _buildNullKeys = 0;
        _probeRows = 0;
        _emittedRows = 0;
        _deduplicatedProbeRows = 0;
        _suppressedByNullAwareAnti = 0;
    }

    private bool EvaluatePredicate(TKey? key, SemiJoinMode mode)
    {
        return mode switch
        {
            SemiJoinMode.Semi => key is not null && _buildKeys.Contains(key),
            SemiJoinMode.Anti => key is null || !_buildKeys.Contains(key),
            SemiJoinMode.NullAwareAnti => EvaluateNullAwareAnti(key),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported semi-join mode.")
        };
    }

    private bool EvaluateNullAwareAnti(TKey? key)
    {
        if (key is null)
        {
            _suppressedByNullAwareAnti++;
            return false;
        }

        if (_buildNullKeys > 0)
        {
            _suppressedByNullAwareAnti++;
            return false;
        }

        return !_buildKeys.Contains(key);
    }

    private static void ValidateMode(SemiJoinMode mode)
    {
        if (mode is not (SemiJoinMode.Semi or SemiJoinMode.Anti or SemiJoinMode.NullAwareAnti))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported semi-join mode.");
        }
    }
}
