using System;
using System.Collections.Generic;

namespace Strata.Core.Programmability.Udf;

public sealed record AggregateDefinition<TState, TResult>(
    string Name,
    Func<TState> Initialize,
    Func<TState, object?, TState> Accumulate,
    Func<TState, TState, TState> Merge,
    Func<TState, TResult> Finalize,
    Func<TState, object?, TState>? Retract = null,
    bool IgnoreNulls = true);

public sealed record NumericSummaryState(
    long Count,
    double Sum,
    double SumOfSquares,
    double Min,
    double Max);

public sealed record NumericSummaryResult(
    long Count,
    double Mean,
    double Variance,
    double Min,
    double Max);

public sealed class AggregateStateReducer<TState, TResult>
{
    private readonly AggregateDefinition<TState, TResult> _definition;

    public AggregateStateReducer(AggregateDefinition<TState, TResult> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentNullException.ThrowIfNull(definition.Initialize);
        ArgumentNullException.ThrowIfNull(definition.Accumulate);
        ArgumentNullException.ThrowIfNull(definition.Merge);
        ArgumentNullException.ThrowIfNull(definition.Finalize);

        _definition = definition;
    }

    public string Name => _definition.Name;

    public bool SupportsRetraction => _definition.Retract is not null;

    public TResult ReduceAll(IEnumerable<object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        TState state = _definition.Initialize();
        foreach (object? value in values)
        {
            if (_definition.IgnoreNulls && value is null)
            {
                continue;
            }
            state = _definition.Accumulate(state, value);
        }

        return _definition.Finalize(state);
    }

    public TResult ReducePartitioned(IEnumerable<IEnumerable<object?>> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        TState combined = _definition.Initialize();
        bool hasAnyPartition = false;

        foreach (IEnumerable<object?> partition in partitions)
        {
            ArgumentNullException.ThrowIfNull(partition);
            TState local = _definition.Initialize();
            foreach (object? value in partition)
            {
                if (_definition.IgnoreNulls && value is null)
                {
                    continue;
                }
                local = _definition.Accumulate(local, value);
            }

            combined = hasAnyPartition ? _definition.Merge(combined, local) : local;
            hasAnyPartition = true;
        }

        return _definition.Finalize(combined);
    }

    public IReadOnlyDictionary<TKey, TResult> ReduceByGroup<TKey>(
        IEnumerable<KeyValuePair<TKey, object?>> rows,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);

        var states = new Dictionary<TKey, TState>(comparer);
        foreach (KeyValuePair<TKey, object?> row in rows)
        {
            if (!states.TryGetValue(row.Key, out TState? current))
            {
                current = _definition.Initialize();
            }

            if (!_definition.IgnoreNulls || row.Value is not null)
            {
                current = _definition.Accumulate(current, row.Value);
            }

            states[row.Key] = current;
        }

        var results = new Dictionary<TKey, TResult>(states.Count, comparer);
        foreach (KeyValuePair<TKey, TState> pair in states)
        {
            results[pair.Key] = _definition.Finalize(pair.Value);
        }

        return results;
    }

    public IReadOnlyList<TResult> ComputeSlidingWindow(IReadOnlyList<object?> values, int windowSize)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (windowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        var outputs = new List<TResult>(values.Count);
        if (values.Count == 0)
        {
            return outputs;
        }

        if (_definition.Retract is not null)
        {
            TState state = _definition.Initialize();
            for (int i = 0; i < values.Count; i++)
            {
                object? incoming = values[i];
                if (!_definition.IgnoreNulls || incoming is not null)
                {
                    state = _definition.Accumulate(state, incoming);
                }

                if (i >= windowSize)
                {
                    object? outgoing = values[i - windowSize];
                    if (!_definition.IgnoreNulls || outgoing is not null)
                    {
                        state = _definition.Retract(state, outgoing);
                    }
                }

                outputs.Add(_definition.Finalize(state));
            }

            return outputs;
        }

        for (int end = 0; end < values.Count; end++)
        {
            int start = Math.Max(0, end - windowSize + 1);
            TState sliceState = _definition.Initialize();
            for (int j = start; j <= end; j++)
            {
                object? item = values[j];
                if (!_definition.IgnoreNulls || item is not null)
                {
                    sliceState = _definition.Accumulate(sliceState, item);
                }
            }
            outputs.Add(_definition.Finalize(sliceState));
        }

        return outputs;
    }

    public TResult CombineStates(IEnumerable<TState> states)
    {
        ArgumentNullException.ThrowIfNull(states);

        TState accumulator = _definition.Initialize();
        bool hasAny = false;

        foreach (TState state in states)
        {
            accumulator = hasAny ? _definition.Merge(accumulator, state) : state;
            hasAny = true;
        }

        return _definition.Finalize(accumulator);
    }

    public TResult FinalizeState(TState state) => _definition.Finalize(state);
}

public static class AggregateStateReducer
{
    public static AggregateStateReducer<NumericSummaryState, NumericSummaryResult> CreateNumericSummary(
        string name = "SUMMARY_STATS")
    {
        var def = new AggregateDefinition<NumericSummaryState, NumericSummaryResult>(
            Name: name,
            Initialize: () => new NumericSummaryState(0, 0.0, 0.0, double.PositiveInfinity, double.NegativeInfinity),
            Accumulate: (state, raw) =>
            {
                double v = Convert.ToDouble(raw);
                return new NumericSummaryState(
                    Count: state.Count + 1,
                    Sum: state.Sum + v,
                    SumOfSquares: state.SumOfSquares + (v * v),
                    Min: Math.Min(state.Min, v),
                    Max: Math.Max(state.Max, v));
            },
            Merge: (left, right) =>
            {
                if (left.Count == 0)
                {
                    return right;
                }
                if (right.Count == 0)
                {
                    return left;
                }
                return new NumericSummaryState(
                    Count: left.Count + right.Count,
                    Sum: left.Sum + right.Sum,
                    SumOfSquares: left.SumOfSquares + right.SumOfSquares,
                    Min: Math.Min(left.Min, right.Min),
                    Max: Math.Max(left.Max, right.Max));
            },
            Finalize: state =>
            {
                if (state.Count == 0)
                {
                    return new NumericSummaryResult(0, double.NaN, double.NaN, double.NaN, double.NaN);
                }

                double mean = state.Sum / state.Count;
                double rawVariance = (state.SumOfSquares / state.Count) - (mean * mean);
                return new NumericSummaryResult(
                    Count: state.Count,
                    Mean: mean,
                    Variance: Math.Max(0.0, rawVariance),
                    Min: state.Min,
                    Max: state.Max);
            },
            Retract: (state, raw) =>
            {
                double v = Convert.ToDouble(raw);
                long nextCount = state.Count - 1;
                if (nextCount <= 0)
                {
                    return new NumericSummaryState(0, 0.0, 0.0, double.PositiveInfinity, double.NegativeInfinity);
                }
                return new NumericSummaryState(
                    Count: nextCount,
                    Sum: state.Sum - v,
                    SumOfSquares: Math.Max(0.0, state.SumOfSquares - (v * v)),
                    Min: state.Min,
                    Max: state.Max);
            });

        return new AggregateStateReducer<NumericSummaryState, NumericSummaryResult>(def);
    }
}
