using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Algebraic;

public enum SortDirection
{
    Ascending,
    Descending
}

public enum NullsOrder
{
    NullsFirst,
    NullsLast
}

public sealed record SortKeySpec(
    string Column,
    SortDirection Direction = SortDirection.Ascending,
    NullsOrder Nulls = NullsOrder.NullsLast);

public sealed record FunctionalDependency(
    IReadOnlyList<string> Determinant,
    IReadOnlyList<string> Dependent);

public sealed record SortEliminationResult(
    bool IsEliminated,
    IReadOnlyList<SortKeySpec> MinimizedRequiredKeys,
    IReadOnlyList<SortKeySpec> EliminatedKeys,
    string Reason);

public sealed class RedundantSortEliminator
{
    public SortEliminationResult Evaluate(
        IReadOnlyList<SortKeySpec> inputOrder,
        IReadOnlyList<SortKeySpec> requiredOrder,
        IReadOnlySet<string>? constantColumns = null,
        IReadOnlyList<FunctionalDependency>? functionalDependencies = null,
        IReadOnlyList<(string Left, string Right)>? equivalences = null)
    {
        ArgumentNullException.ThrowIfNull(inputOrder);
        ArgumentNullException.ThrowIfNull(requiredOrder);

        ValidateKeys(inputOrder, nameof(inputOrder));
        ValidateKeys(requiredOrder, nameof(requiredOrder));

        var constants = BuildIgnoreCaseSet(constantColumns);
        var equivMap = BuildEquivalenceClasses(equivalences);
        var fds = functionalDependencies ?? Array.Empty<FunctionalDependency>();

        var eliminated = new List<SortKeySpec>();
        var minimized = MinimizeRequiredKeys(requiredOrder, constants, fds, equivMap, eliminated);

        if (minimized.Count == 0)
        {
            return new SortEliminationResult(
                true,
                minimized,
                eliminated,
                "All required sort keys are empty, constant, duplicate, or functionally determined.");
        }

        if (IsPrefixSatisfied(inputOrder, minimized, constants, equivMap))
        {
            return new SortEliminationResult(
                true,
                Array.Empty<SortKeySpec>(),
                eliminated.Concat(minimized).ToList(),
                "Input ordering already satisfies all required sort keys.");
        }

        return new SortEliminationResult(
            false,
            minimized,
            eliminated,
            "Sort is required because input ordering does not satisfy the minimized key list.");
    }

    public IReadOnlyList<SortKeySpec> MergeConsecutiveSorts(
        IReadOnlyList<SortKeySpec> innerSort,
        IReadOnlyList<SortKeySpec> outerSort,
        IReadOnlySet<string>? constantColumns = null)
    {
        ArgumentNullException.ThrowIfNull(innerSort);
        ArgumentNullException.ThrowIfNull(outerSort);

        SortEliminationResult check = Evaluate(innerSort, outerSort, constantColumns);
        return check.IsEliminated ? innerSort : outerSort;
    }

    private static List<SortKeySpec> MinimizeRequiredKeys(
        IReadOnlyList<SortKeySpec> requiredOrder,
        HashSet<string> constants,
        IReadOnlyList<FunctionalDependency> fds,
        Dictionary<string, string> equivMap,
        List<SortKeySpec> eliminated)
    {
        var minimized = new List<SortKeySpec>();
        var determined = new HashSet<string>(constants, StringComparer.OrdinalIgnoreCase);

        foreach (SortKeySpec key in requiredOrder)
        {
            string canonical = ResolveCanonical(key.Column, equivMap);

            if (constants.Contains(key.Column) || constants.Contains(canonical))
            {
                eliminated.Add(key);
                continue;
            }

            if (determined.Contains(key.Column) || determined.Contains(canonical))
            {
                eliminated.Add(key);
                continue;
            }

            minimized.Add(key);
            determined.Add(key.Column);
            determined.Add(canonical);
            ExpandClosure(determined, fds, equivMap);
        }

        return minimized;
    }

    private static bool IsPrefixSatisfied(
        IReadOnlyList<SortKeySpec> inputOrder,
        IReadOnlyList<SortKeySpec> requiredOrder,
        HashSet<string> constants,
        Dictionary<string, string> equivMap)
    {
        int inputIndex = 0;

        foreach (SortKeySpec req in requiredOrder)
        {
            string reqCanonical = ResolveCanonical(req.Column, equivMap);
            while (inputIndex < inputOrder.Count)
            {
                string inputCol = inputOrder[inputIndex].Column;
                if (constants.Contains(inputCol) || constants.Contains(ResolveCanonical(inputCol, equivMap)))
                {
                    inputIndex++;
                    continue;
                }

                break;
            }

            if (inputIndex >= inputOrder.Count)
            {
                return false;
            }

            SortKeySpec inp = inputOrder[inputIndex];
            string inpCanonical = ResolveCanonical(inp.Column, equivMap);
            bool colMatch = string.Equals(inpCanonical, reqCanonical, StringComparison.OrdinalIgnoreCase);
            bool dirMatch = inp.Direction == req.Direction && inp.Nulls == req.Nulls;

            if (!colMatch || !dirMatch)
            {
                return false;
            }

            inputIndex++;
        }

        return true;
    }

    private static void ExpandClosure(
        HashSet<string> determined,
        IReadOnlyList<FunctionalDependency> fds,
        Dictionary<string, string> equivMap)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (FunctionalDependency fd in fds)
            {
                bool allDeterminantsPresent = fd.Determinant.Count > 0 && fd.Determinant.All(d =>
                    determined.Contains(d) || determined.Contains(ResolveCanonical(d, equivMap)));

                if (!allDeterminantsPresent)
                {
                    continue;
                }

                foreach (string dep in fd.Dependent)
                {
                    string depCanonical = ResolveCanonical(dep, equivMap);
                    if (determined.Add(dep))
                    {
                        changed = true;
                    }

                    if (determined.Add(depCanonical))
                    {
                        changed = true;
                    }
                }
            }
        }
    }

    private static Dictionary<string, string> BuildEquivalenceClasses(
        IReadOnlyList<(string Left, string Right)>? equivalences)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (equivalences is null)
        {
            return map;
        }

        foreach ((string left, string right) in equivalences)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                continue;
            }

            string rootLeft = ResolveCanonical(left, map);
            string rootRight = ResolveCanonical(right, map);
            if (!string.Equals(rootLeft, rootRight, StringComparison.OrdinalIgnoreCase))
            {
                map[rootRight] = rootLeft;
            }
        }

        return map;
    }

    private static string ResolveCanonical(string column, Dictionary<string, string> map)
    {
        string current = column;
        while (map.TryGetValue(current, out string? next) && !string.Equals(next, current, StringComparison.OrdinalIgnoreCase))
        {
            current = next;
        }

        return current;
    }

    private static HashSet<string> BuildIgnoreCaseSet(IReadOnlySet<string>? source)
    {
        return source is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(source, StringComparer.OrdinalIgnoreCase);
    }

    private static void ValidateKeys(IReadOnlyList<SortKeySpec> keys, string paramName)
    {
        foreach (SortKeySpec key in keys)
        {
            if (string.IsNullOrWhiteSpace(key.Column))
            {
                throw new ArgumentException("Sort key column name cannot be null or whitespace.", paramName);
            }
        }
    }
}
