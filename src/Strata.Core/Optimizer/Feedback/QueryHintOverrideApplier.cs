using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Optimizer.Feedback;

public enum OptimizerHintKind
{
    MaxDop,
    ForceOrder,
    HashJoin,
    MergeJoin,
    LoopJoin,
    OptimizeForUnknown,
    Recompile,
    UseIndex,
    IgnoreIndex,
    MemoryGrantCapMb,
    CostThresholdOverride,
    RowGoal
}

public sealed record OptimizerHint(
    OptimizerHintKind Kind,
    string? TargetOperator = null,
    string? Value = null,
    int Priority = 0);

public sealed record HintConflict(
    string Code,
    OptimizerHint First,
    OptimizerHint Second,
    string Reason);

public sealed record PlanOperatorSettings(
    string OperatorId,
    string? JoinAlgorithm,
    string? ForcedIndex,
    IReadOnlyCollection<string> IgnoredIndexes,
    int? MaxDop,
    long? RowGoal,
    bool ForceOrder,
    bool Recompile,
    bool OptimizeForUnknown,
    double? MemoryGrantCapMb,
    double? CostThreshold);

public sealed record HintApplicationResult(
    PlanOperatorSettings Settings,
    IReadOnlyList<OptimizerHint> AppliedHints,
    IReadOnlyList<OptimizerHint> IgnoredHints,
    IReadOnlyList<HintConflict> Conflicts);

public sealed class QueryHintOverrideApplier
{
    private readonly bool _strictMode;

    public QueryHintOverrideApplier(bool strictMode = false)
    {
        _strictMode = strictMode;
    }

    public HintApplicationResult ApplyHints(string operatorId, IReadOnlyList<OptimizerHint> hints)
    {
        if (string.IsNullOrWhiteSpace(operatorId))
        {
            throw new ArgumentException("Operator id cannot be null or whitespace.", nameof(operatorId));
        }

        ArgumentNullException.ThrowIfNull(hints);

        var applied = new List<OptimizerHint>();
        var ignored = new List<OptimizerHint>();
        var conflicts = new List<HintConflict>();

        var relevant = hints
            .Where(h => string.IsNullOrWhiteSpace(h.TargetOperator)
                || string.Equals(h.TargetOperator, operatorId, StringComparison.OrdinalIgnoreCase))
            .Select((hint, index) => (Hint: hint, Index: index))
            .OrderByDescending(x => x.Hint.Priority)
            .ThenByDescending(x => x.Index)
            .ToList();

        string? joinAlgorithm = null;
        OptimizerHint? joinHint = null;
        string? forcedIndex = null;
        OptimizerHint? forcedIndexHint = null;
        var ignoredIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? maxDop = null;
        OptimizerHint? maxDopHint = null;
        long? rowGoal = null;
        OptimizerHint? rowGoalHint = null;
        bool forceOrder = false;
        bool recompile = false;
        OptimizerHint? recompileHint = null;
        bool optimizeForUnknown = false;
        OptimizerHint? optimizeForUnknownHint = null;
        double? memoryGrantCapMb = null;
        OptimizerHint? memoryGrantHint = null;
        double? costThreshold = null;
        OptimizerHint? costThresholdHint = null;

        foreach (var entry in relevant)
        {
            var hint = entry.Hint;
            if (!IsValidHint(hint, out var invalidReason))
            {
                if (_strictMode)
                {
                    throw new InvalidOperationException($"Invalid hint {hint.Kind}: {invalidReason}");
                }

                ignored.Add(hint);
                continue;
            }

            switch (hint.Kind)
            {
                case OptimizerHintKind.HashJoin:
                case OptimizerHintKind.MergeJoin:
                case OptimizerHintKind.LoopJoin:
                    if (joinHint is not null)
                    {
                        conflicts.Add(new HintConflict("JOIN_METHOD_CONFLICT", joinHint, hint,
                            $"Multiple join method hints target '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        joinHint = hint;
                        joinAlgorithm = hint.Kind.ToString();
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.UseIndex:
                    if (forcedIndexHint is not null)
                    {
                        conflicts.Add(new HintConflict("INDEX_FORCE_CONFLICT", forcedIndexHint, hint,
                            $"Multiple USE INDEX hints target '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else if (ignoredIndexes.Contains(hint.Value!))
                    {
                        conflicts.Add(new HintConflict("INDEX_USE_IGNORE_CONFLICT", hint, hint,
                            $"Index '{hint.Value}' is both used and ignored on '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        forcedIndexHint = hint;
                        forcedIndex = hint.Value!;
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.IgnoreIndex:
                    if (forcedIndex is not null && string.Equals(forcedIndex, hint.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new HintConflict("INDEX_USE_IGNORE_CONFLICT", forcedIndexHint!, hint,
                            $"Index '{hint.Value}' cannot be ignored because it was forced on '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        ignoredIndexes.Add(hint.Value!);
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.MaxDop:
                    if (maxDopHint is not null)
                    {
                        conflicts.Add(new HintConflict("MAXDOP_CONFLICT", maxDopHint, hint,
                            $"Conflicting MAXDOP values for '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        maxDopHint = hint;
                        maxDop = int.Parse(hint.Value!);
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.RowGoal:
                    if (rowGoalHint is not null)
                    {
                        conflicts.Add(new HintConflict("ROWGOAL_CONFLICT", rowGoalHint, hint,
                            $"Conflicting ROWGOAL values for '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        rowGoalHint = hint;
                        rowGoal = long.Parse(hint.Value!);
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.ForceOrder:
                    forceOrder = true;
                    applied.Add(hint);
                    break;

                case OptimizerHintKind.Recompile:
                    if (optimizeForUnknownHint is not null)
                    {
                        conflicts.Add(new HintConflict("RECOMPILE_UNKNOWN_CONFLICT", optimizeForUnknownHint, hint,
                            "OPTIMIZE FOR UNKNOWN and RECOMPILE conflict on parameter sniffing strategy."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        recompile = true;
                        recompileHint = hint;
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.OptimizeForUnknown:
                    if (recompileHint is not null)
                    {
                        conflicts.Add(new HintConflict("RECOMPILE_UNKNOWN_CONFLICT", recompileHint, hint,
                            "RECOMPILE and OPTIMIZE FOR UNKNOWN conflict on parameter sniffing strategy."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        optimizeForUnknown = true;
                        optimizeForUnknownHint = hint;
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.MemoryGrantCapMb:
                    if (memoryGrantHint is not null)
                    {
                        conflicts.Add(new HintConflict("MEMORY_CAP_CONFLICT", memoryGrantHint, hint,
                            $"Multiple memory grant caps target '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        memoryGrantHint = hint;
                        memoryGrantCapMb = double.Parse(hint.Value!);
                        applied.Add(hint);
                    }
                    break;

                case OptimizerHintKind.CostThresholdOverride:
                    if (costThresholdHint is not null)
                    {
                        conflicts.Add(new HintConflict("COST_THRESHOLD_CONFLICT", costThresholdHint, hint,
                            $"Multiple cost threshold overrides target '{operatorId}'."));
                        ignored.Add(hint);
                    }
                    else
                    {
                        costThresholdHint = hint;
                        costThreshold = double.Parse(hint.Value!);
                        applied.Add(hint);
                    }
                    break;
            }
        }

        if (_strictMode && conflicts.Count > 0)
        {
            throw new InvalidOperationException($"Hint conflict detected: {conflicts[0].Code} - {conflicts[0].Reason}");
        }

        var settings = new PlanOperatorSettings(
            operatorId,
            joinAlgorithm,
            forcedIndex,
            ignoredIndexes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            maxDop,
            rowGoal,
            forceOrder,
            recompile,
            optimizeForUnknown,
            memoryGrantCapMb,
            costThreshold);

        return new HintApplicationResult(settings, applied, ignored, conflicts);
    }

    public IReadOnlyList<OptimizerHint> MergeHintSets(
        IReadOnlyList<OptimizerHint> globalDefaults,
        IReadOnlyList<OptimizerHint> queryOverrides)
    {
        ArgumentNullException.ThrowIfNull(globalDefaults);
        ArgumentNullException.ThrowIfNull(queryOverrides);

        var merged = new List<OptimizerHint>(globalDefaults.Count + queryOverrides.Count);
        foreach (var hint in globalDefaults)
        {
            merged.Add(hint with { Priority = hint.Priority });
        }

        foreach (var hint in queryOverrides)
        {
            merged.Add(hint with { Priority = hint.Priority + 100 });
        }

        return merged;
    }

    public string FormatDiagnostics(HintApplicationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var sb = new StringBuilder();
        sb.AppendLine($"Operator: {result.Settings.OperatorId}");
        sb.AppendLine($"Applied: {result.AppliedHints.Count}, Ignored: {result.IgnoredHints.Count}, Conflicts: {result.Conflicts.Count}");
        foreach (var conflict in result.Conflicts)
        {
            sb.AppendLine($"  [{conflict.Code}] {conflict.Reason}");
        }

        return sb.ToString().TrimEnd();
    }

    private static bool IsValidHint(OptimizerHint hint, out string reason)
    {
        reason = string.Empty;
        switch (hint.Kind)
        {
            case OptimizerHintKind.MaxDop:
                if (!int.TryParse(hint.Value, out var dop) || dop <= 0)
                {
                    reason = "MAXDOP must be a positive integer.";
                    return false;
                }
                return true;

            case OptimizerHintKind.RowGoal:
                if (!long.TryParse(hint.Value, out var goal) || goal <= 0)
                {
                    reason = "ROWGOAL must be a positive integer.";
                    return false;
                }
                return true;

            case OptimizerHintKind.UseIndex:
            case OptimizerHintKind.IgnoreIndex:
                if (string.IsNullOrWhiteSpace(hint.Value))
                {
                    reason = "Index name must not be empty.";
                    return false;
                }
                return true;

            case OptimizerHintKind.MemoryGrantCapMb:
                if (!double.TryParse(hint.Value, out var cap) || double.IsNaN(cap) || cap <= 0)
                {
                    reason = "MemoryGrantCapMb must be a positive number.";
                    return false;
                }
                return true;

            case OptimizerHintKind.CostThresholdOverride:
                if (!double.TryParse(hint.Value, out var threshold) || double.IsNaN(threshold) || threshold <= 0)
                {
                    reason = "CostThresholdOverride must be a positive number.";
                    return false;
                }
                return true;

            default:
                return true;
        }
    }
}
