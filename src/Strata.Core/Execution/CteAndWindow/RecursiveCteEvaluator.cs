using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Execution.CteAndWindow;

public sealed record RecursiveCteResult(
    string CteName,
    IReadOnlyList<object?[]> Rows,
    int Iterations,
    IReadOnlyList<int> RowsPerIteration,
    int DuplicatesRemoved,
    bool TerminatedByFixedPoint,
    bool CycleDetected);

public sealed class RecursiveCteRowComparer : IEqualityComparer<object?[]>
{
    public static RecursiveCteRowComparer Instance { get; } = new();

    public bool Equals(object?[]? x, object?[]? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null || x.Length != y.Length)
        {
            return false;
        }

        for (var i = 0; i < x.Length; i++)
        {
            if (!ValuesEqual(x[i], y[i]))
            {
                return false;
            }
        }

        return true;
    }

    public int GetHashCode(object?[] obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var hash = new HashCode();
        for (var i = 0; i < obj.Length; i++)
        {
            var value = obj[i];
            if (value is null)
            {
                hash.Add(0);
            }
            else if (value is string s)
            {
                hash.Add(StringComparer.Ordinal.GetHashCode(s));
            }
            else
            {
                hash.Add(value);
            }
        }

        return hash.ToHashCode();
    }

    private static bool ValuesEqual(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is string ls && right is string rs)
        {
            return string.Equals(ls, rs, StringComparison.Ordinal);
        }

        return Equals(left, right);
    }
}

public sealed class RecursiveCteEvaluator
{
    private readonly int _maxIterations;
    private readonly int _maxTotalRows;

    public RecursiveCteEvaluator(int maxIterations = 100, int maxTotalRows = 100_000)
    {
        if (maxIterations <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxIterations),
                "Max iterations must be positive.");
        }

        if (maxTotalRows <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTotalRows),
                "Max total rows must be positive.");
        }

        _maxIterations = maxIterations;
        _maxTotalRows = maxTotalRows;
    }

    public int MaxIterations => _maxIterations;
    public int MaxTotalRows => _maxTotalRows;

    public RecursiveCteResult Evaluate(
        string cteName,
        IReadOnlyList<object?[]> anchorRows,
        Func<IReadOnlyList<object?[]>, int, IReadOnlyList<object?[]>> recursiveStep,
        bool unionAll = false)
    {
        return EvaluateInternal(
            cteName,
            anchorRows,
            recursiveStep,
            unionAll,
            cycleColumnIndex: null,
            throwOnCycle: false);
    }

    public RecursiveCteResult EvaluateWithCycleCheck(
        string cteName,
        IReadOnlyList<object?[]> anchorRows,
        Func<IReadOnlyList<object?[]>, int, IReadOnlyList<object?[]>> recursiveStep,
        int cycleColumnIndex,
        bool unionAll = false,
        bool throwOnCycle = true)
    {
        if (cycleColumnIndex < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cycleColumnIndex),
                "Cycle column index must be non-negative.");
        }

        return EvaluateInternal(
            cteName,
            anchorRows,
            recursiveStep,
            unionAll,
            cycleColumnIndex,
            throwOnCycle);
    }

    private RecursiveCteResult EvaluateInternal(
        string cteName,
        IReadOnlyList<object?[]> anchorRows,
        Func<IReadOnlyList<object?[]>, int, IReadOnlyList<object?[]>> recursiveStep,
        bool unionAll,
        int? cycleColumnIndex,
        bool throwOnCycle)
    {
        if (string.IsNullOrWhiteSpace(cteName))
        {
            throw new ArgumentException("CTE name must not be empty.", nameof(cteName));
        }

        ArgumentNullException.ThrowIfNull(anchorRows);
        ArgumentNullException.ThrowIfNull(recursiveStep);

        var resultRows = new List<object?[]>();
        var workingTable = new List<object?[]>();
        var rowsPerIteration = new List<int>();
        var seenRows = unionAll ? null : new HashSet<object?[]>(RecursiveCteRowComparer.Instance);
        var seenCycleKeys = cycleColumnIndex.HasValue ? new HashSet<object>() : null;
        int duplicatesRemoved = 0;
        bool cycleDetected = false;

        if (anchorRows.Count == 0)
        {
            return new RecursiveCteResult(
                cteName,
                Array.Empty<object?[]>(),
                Iterations: 0,
                RowsPerIteration: Array.Empty<int>(),
                DuplicatesRemoved: 0,
                TerminatedByFixedPoint: true,
                CycleDetected: false);
        }

        int expectedWidth = anchorRows[0]?.Length ?? throw new InvalidOperationException(
            $"Anchor member of recursive CTE '{cteName}' returned a null row at index 0.");
        if (cycleColumnIndex.HasValue && cycleColumnIndex.Value >= expectedWidth)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cycleColumnIndex),
                $"Cycle column index {cycleColumnIndex.Value} exceeds column count {expectedWidth}.");
        }

        ValidateResultWidth(expectedWidth, anchorRows, $"{cteName} (anchor)");

        for (var i = 0; i < anchorRows.Count; i++)
        {
            var cloned = (object?[])anchorRows[i].Clone();
            if (seenRows is not null && !seenRows.Add(cloned))
            {
                duplicatesRemoved++;
                continue;
            }

            if (seenCycleKeys is not null && cycleColumnIndex.HasValue)
            {
                var key = cloned[cycleColumnIndex.Value];
                if (key is not null && !seenCycleKeys.Add(key))
                {
                    cycleDetected = true;
                }
            }

            EnsureRowLimit(cteName, resultRows.Count + 1);
            resultRows.Add(cloned);
            workingTable.Add(cloned);
        }

        rowsPerIteration.Add(workingTable.Count);
        int iterations = 0;
        bool fixedPoint = false;

        while (workingTable.Count > 0)
        {
            iterations++;
            if (iterations > _maxIterations)
            {
                throw new InvalidOperationException(
                    $"Recursive CTE '{cteName}' exceeded maximum recursion depth of {_maxIterations}.");
            }

            var snapshot = workingTable.Select(static r => (object?[])r.Clone()).ToArray();
            var produced = recursiveStep(snapshot, iterations) ?? Array.Empty<object?[]>();
            ValidateResultWidth(expectedWidth, produced, $"{cteName} (iteration {iterations})");

            var nextWorking = new List<object?[]>();
            for (var i = 0; i < produced.Count; i++)
            {
                var cloned = (object?[])produced[i].Clone();
                if (seenRows is not null && !seenRows.Add(cloned))
                {
                    duplicatesRemoved++;
                    continue;
                }

                if (seenCycleKeys is not null && cycleColumnIndex.HasValue)
                {
                    var key = cloned[cycleColumnIndex.Value];
                    if (key is not null && !seenCycleKeys.Add(key))
                    {
                        cycleDetected = true;
                        if (throwOnCycle)
                        {
                            throw new InvalidOperationException(
                                $"Cycle detected in recursive CTE '{cteName}' on key '{key}' at iteration {iterations}.");
                        }

                        continue;
                    }
                }

                EnsureRowLimit(cteName, resultRows.Count + 1);
                resultRows.Add(cloned);
                nextWorking.Add(cloned);
            }

            rowsPerIteration.Add(nextWorking.Count);
            workingTable = nextWorking;
            if (workingTable.Count == 0)
            {
                fixedPoint = true;
            }
        }

        return new RecursiveCteResult(
            cteName,
            resultRows,
            iterations,
            rowsPerIteration,
            duplicatesRemoved,
            fixedPoint,
            cycleDetected);
    }

    private void EnsureRowLimit(string cteName, int proposedCount)
    {
        if (proposedCount > _maxTotalRows)
        {
            throw new InvalidOperationException(
                $"Recursive CTE '{cteName}' exceeded maximum row limit of {_maxTotalRows}.");
        }
    }

    public static void ValidateResultWidth(
        int expectedColumns,
        IReadOnlyList<object?[]> rows,
        string stage)
    {
        ArgumentNullException.ThrowIfNull(rows);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i] ?? throw new InvalidOperationException(
                $"Recursive CTE stage '{stage}' returned a null row at index {i}.");
            if (row.Length != expectedColumns)
            {
                throw new InvalidOperationException(
                    $"Recursive CTE stage '{stage}' expects {expectedColumns} column(s), got {row.Length} at row {i}.");
            }
        }
    }
}
