using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Cascades;

public enum DistributionKind
{
    Any = 0,
    Singleton = 1,
    HashPartitioned = 2,
    Broadcast = 3,
    RoundRobin = 4
}

public enum EnforcerKind
{
    Sort = 0,
    HashExchange = 1,
    BroadcastExchange = 2,
    Gather = 3,
    HashDistinct = 4
}

public sealed record SortColumnSpec(string ColumnName, bool Descending = false, bool NullsFirst = false)
{
    public bool Matches(SortColumnSpec other)
    {
        return string.Equals(ColumnName, other.ColumnName, StringComparison.OrdinalIgnoreCase) &&
               Descending == other.Descending &&
               NullsFirst == other.NullsFirst;
    }
}

public sealed record PhysicalPropertySpec(
    IReadOnlyList<SortColumnSpec> SortOrder,
    DistributionKind Distribution = DistributionKind.Any,
    IReadOnlyList<string>? PartitionKeys = null,
    bool RequireUnique = false)
{
    public static PhysicalPropertySpec Empty { get; } = new(Array.Empty<SortColumnSpec>(), DistributionKind.Any, null, false);

    public IReadOnlyList<string> EffectivePartitionKeys => PartitionKeys ?? Array.Empty<string>();

    public string ToPropertyKey()
    {
        var sort = SortOrder.Count == 0
            ? "none"
            : string.Join(",", SortOrder.Select(s => $"{s.ColumnName}:{(s.Descending ? "D" : "A")}:{(s.NullsFirst ? "NF" : "NL")}"));
        var parts = EffectivePartitionKeys.Count == 0
            ? "none"
            : string.Join(",", EffectivePartitionKeys.Select(k => k.ToLowerInvariant()));
        var unique = RequireUnique ? "U" : "NU";
        return $"sort=({sort})|dist={Distribution}|part=({parts})|{unique}";
    }
}

public sealed record EnforcerStep(EnforcerKind Kind, string Description, double AddedCost);

public sealed record EnforcementResult(
    bool AlreadySatisfied,
    IReadOnlyList<EnforcerStep> Enforcers,
    double TotalEnforcerCost,
    PhysicalPropertySpec ResultingProperties);

public sealed record CandidatePhysicalPlan(
    string PlanId,
    double BaseCost,
    double EstimatedRows,
    int TupleWidthBytes,
    PhysicalPropertySpec DeliveredProperties);

public sealed class PhysicalPropertyEnforcer
{
    private readonly double _sortCostFactor;
    private readonly double _networkCostPerByte;
    private readonly double _hashDistinctFactor;

    public PhysicalPropertyEnforcer(
        double sortCostFactor = 0.015,
        double networkCostPerByte = 0.002,
        double hashDistinctFactor = 0.01)
    {
        if (sortCostFactor < 0.0 || double.IsNaN(sortCostFactor) || double.IsInfinity(sortCostFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(sortCostFactor));
        }

        if (networkCostPerByte < 0.0 || double.IsNaN(networkCostPerByte) || double.IsInfinity(networkCostPerByte))
        {
            throw new ArgumentOutOfRangeException(nameof(networkCostPerByte));
        }

        if (hashDistinctFactor < 0.0 || double.IsNaN(hashDistinctFactor) || double.IsInfinity(hashDistinctFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(hashDistinctFactor));
        }

        _sortCostFactor = sortCostFactor;
        _networkCostPerByte = networkCostPerByte;
        _hashDistinctFactor = hashDistinctFactor;
    }

    public bool Satisfies(PhysicalPropertySpec delivered, PhysicalPropertySpec required)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(required);

        if (!CanAvoidSort(delivered.SortOrder, required.SortOrder))
        {
            return false;
        }

        if (!CanAvoidExchange(delivered, required))
        {
            return false;
        }

        if (required.RequireUnique && !delivered.RequireUnique)
        {
            return false;
        }

        return true;
    }

    public bool CanAvoidSort(IReadOnlyList<SortColumnSpec> deliveredOrder, IReadOnlyList<SortColumnSpec> requiredOrder)
    {
        ArgumentNullException.ThrowIfNull(deliveredOrder);
        ArgumentNullException.ThrowIfNull(requiredOrder);

        if (requiredOrder.Count == 0)
        {
            return true;
        }

        if (deliveredOrder.Count < requiredOrder.Count)
        {
            return false;
        }

        for (var i = 0; i < requiredOrder.Count; i++)
        {
            if (!deliveredOrder[i].Matches(requiredOrder[i]))
            {
                return false;
            }
        }

        return true;
    }

    public bool CanAvoidExchange(PhysicalPropertySpec delivered, PhysicalPropertySpec required)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(required);

        if (required.Distribution == DistributionKind.Any)
        {
            return true;
        }

        if (required.Distribution != delivered.Distribution)
        {
            return false;
        }

        if (required.Distribution == DistributionKind.HashPartitioned)
        {
            var reqKeys = required.EffectivePartitionKeys;
            var delKeys = delivered.EffectivePartitionKeys;
            if (reqKeys.Count != delKeys.Count)
            {
                return false;
            }

            for (var i = 0; i < reqKeys.Count; i++)
            {
                if (!string.Equals(reqKeys[i], delKeys[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public EnforcementResult Enforce(
        PhysicalPropertySpec delivered,
        PhysicalPropertySpec required,
        double estimatedRows,
        int tupleWidthBytes)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ArgumentNullException.ThrowIfNull(required);

        if (double.IsNaN(estimatedRows) || double.IsInfinity(estimatedRows) || estimatedRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows));
        }

        if (tupleWidthBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tupleWidthBytes));
        }

        if (Satisfies(delivered, required))
        {
            return new EnforcementResult(true, Array.Empty<EnforcerStep>(), 0.0, delivered);
        }

        var steps = new List<EnforcerStep>();
        var totalCost = 0.0;
        var currentSort = delivered.SortOrder;
        var currentDist = delivered.Distribution;
        var currentKeys = delivered.PartitionKeys;
        var currentUnique = delivered.RequireUnique;

        if (!CanAvoidExchange(delivered, required))
        {
            var dataBytes = estimatedRows * tupleWidthBytes;
            switch (required.Distribution)
            {
                case DistributionKind.Singleton:
                    var gatherCost = dataBytes * _networkCostPerByte * 0.85;
                    steps.Add(new EnforcerStep(EnforcerKind.Gather, "Gather to single node", gatherCost));
                    totalCost += gatherCost;
                    currentSort = Array.Empty<SortColumnSpec>();
                    currentDist = DistributionKind.Singleton;
                    currentKeys = Array.Empty<string>();
                    break;
                case DistributionKind.HashPartitioned:
                    var hashCost = dataBytes * _networkCostPerByte * 1.15;
                    var keyLabel = string.Join(",", required.EffectivePartitionKeys);
                    steps.Add(new EnforcerStep(EnforcerKind.HashExchange, $"HashExchange({keyLabel})", hashCost));
                    totalCost += hashCost;
                    currentSort = Array.Empty<SortColumnSpec>();
                    currentDist = DistributionKind.HashPartitioned;
                    currentKeys = required.EffectivePartitionKeys.ToArray();
                    break;
                case DistributionKind.Broadcast:
                    var broadcastCost = dataBytes * _networkCostPerByte * 2.0;
                    steps.Add(new EnforcerStep(EnforcerKind.BroadcastExchange, "BroadcastExchange", broadcastCost));
                    totalCost += broadcastCost;
                    currentDist = DistributionKind.Broadcast;
                    currentKeys = Array.Empty<string>();
                    break;
                default:
                    currentDist = required.Distribution;
                    break;
            }
        }

        if (required.RequireUnique && !currentUnique)
        {
            var distinctCost = Math.Max(0.0, estimatedRows) * _hashDistinctFactor;
            steps.Add(new EnforcerStep(EnforcerKind.HashDistinct, "HashDistinct for uniqueness", distinctCost));
            totalCost += distinctCost;
            currentUnique = true;
        }

        if (!CanAvoidSort(currentSort, required.SortOrder))
        {
            var rows = Math.Max(1.0, estimatedRows);
            var sortCost = estimatedRows == 0.0 ? 0.0 : rows * Math.Log2(rows + 1.0) * _sortCostFactor;
            var orderDesc = string.Join(",", required.SortOrder.Select(s => s.ColumnName));
            steps.Add(new EnforcerStep(EnforcerKind.Sort, $"Sort({orderDesc})", sortCost));
            totalCost += sortCost;
            currentSort = required.SortOrder.ToArray();
        }

        var resulting = new PhysicalPropertySpec(currentSort, currentDist, currentKeys, currentUnique);
        return new EnforcementResult(false, steps, totalCost, resulting);
    }

    public (CandidatePhysicalPlan Plan, EnforcementResult Enforcement, double TotalCost) SelectCheapestCompliantPlan(
        IReadOnlyList<CandidatePhysicalPlan> candidates,
        PhysicalPropertySpec required)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(required);

        if (candidates.Count == 0)
        {
            throw new ArgumentException("At least one candidate physical plan is required.", nameof(candidates));
        }

        CandidatePhysicalPlan? bestPlan = null;
        EnforcementResult? bestEnforcement = null;
        var bestTotal = double.PositiveInfinity;

        foreach (var candidate in candidates)
        {
            var enforcement = Enforce(
                candidate.DeliveredProperties,
                required,
                candidate.EstimatedRows,
                candidate.TupleWidthBytes);
            var total = candidate.BaseCost + enforcement.TotalEnforcerCost;
            if (bestPlan is null || total < bestTotal)
            {
                bestPlan = candidate;
                bestEnforcement = enforcement;
                bestTotal = total;
            }
        }

        return (bestPlan!, bestEnforcement!, bestTotal);
    }
}
