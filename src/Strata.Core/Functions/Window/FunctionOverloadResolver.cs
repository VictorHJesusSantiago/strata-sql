using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Window;

public enum OverloadMatchKind
{
    Exact = 0,
    DefaultedOptional = 1,
    ImplicitCoercion = 2,
    VariadicMatch = 3
}

public sealed record OverloadResolutionResult(
    ScalarFunctionSignature SelectedSignature,
    OverloadMatchKind MatchKind,
    IReadOnlyList<SqlTypeKind> EffectiveParameterTypes,
    IReadOnlyList<CoercionDecision> ArgumentDecisions,
    int ExactMatches,
    int TotalCost);

public sealed record RejectedOverloadCandidate(
    ScalarFunctionSignature Signature,
    string Reason);

public sealed record RankedOverloadCandidate(
    ScalarFunctionSignature Signature,
    OverloadResolutionResult Resolution,
    int NonVariadicBonus,
    int ExactArityBonus,
    int CoercionCount,
    int SameCategoryMatches,
    int PreferredTypeMatches);

public sealed record OverloadAnalysisReport(
    string FunctionName,
    IReadOnlyList<SqlTypeKind> ArgumentTypes,
    IReadOnlyList<RankedOverloadCandidate> ViableCandidates,
    IReadOnlyList<RejectedOverloadCandidate> RejectedCandidates,
    bool IsUnambiguous,
    bool IsAmbiguous);

/// <summary>
/// Resolves SQL scalar function overloads using exact type matches, optional/variadic parameter
/// expansion, TypeCoercionMatrix implicit conversion costs, preferred category tie-breaking,
/// and ambiguity diagnostics.
/// </summary>
public sealed class FunctionOverloadResolver
{
    private readonly TypeCoercionMatrix _coercionMatrix;

    public FunctionOverloadResolver(TypeCoercionMatrix? coercionMatrix = null)
    {
        _coercionMatrix = coercionMatrix ?? new TypeCoercionMatrix();
    }

    public TypeCoercionMatrix CoercionMatrix => _coercionMatrix;

    public OverloadResolutionResult Resolve(
        string functionName,
        IReadOnlyList<ScalarFunctionSignature> candidates,
        IReadOnlyList<SqlTypeKind> argumentTypes,
        CoercionContext maxCoercionContext = CoercionContext.Implicit)
    {
        OverloadAnalysisReport report = AnalyzeCandidates(functionName, candidates, argumentTypes, maxCoercionContext);
        if (report.ViableCandidates.Count == 0)
        {
            string actual = argumentTypes.Count == 0 ? "()" : $"({string.Join(", ", argumentTypes)})";
            string available = candidates.Count == 0
                ? "none"
                : string.Join("; ", candidates.Select(c => c.FormatSignature()));
            throw new StrataStorageException(
                "ST5120",
                $"No matching overload for function '{functionName}{actual}'. Available signatures: [{available}].");
        }

        if (report.IsAmbiguous)
        {
            RankedOverloadCandidate top = report.ViableCandidates[0];
            List<string> tied = new();
            foreach (RankedOverloadCandidate cand in report.ViableCandidates)
            {
                if (CompareRank(cand, top) == 0)
                {
                    tied.Add(cand.Signature.FormatSignature());
                }
            }

            string actual = $"({string.Join(", ", argumentTypes)})";
            throw new StrataStorageException(
                "ST5121",
                $"Ambiguous overload call for function '{functionName}{actual}'. Tied candidates: [{string.Join("; ", tied)}].");
        }

        return report.ViableCandidates[0].Resolution;
    }

    public bool TryResolve(
        string functionName,
        IReadOnlyList<ScalarFunctionSignature> candidates,
        IReadOnlyList<SqlTypeKind> argumentTypes,
        [NotNullWhen(true)] out OverloadResolutionResult? result,
        CoercionContext maxCoercionContext = CoercionContext.Implicit)
    {
        OverloadAnalysisReport report = AnalyzeCandidates(functionName, candidates, argumentTypes, maxCoercionContext);
        if (report.IsUnambiguous)
        {
            result = report.ViableCandidates[0].Resolution;
            return true;
        }

        result = null;
        return false;
    }

    public OverloadAnalysisReport AnalyzeCandidates(
        string functionName,
        IReadOnlyList<ScalarFunctionSignature> candidates,
        IReadOnlyList<SqlTypeKind> argumentTypes,
        CoercionContext maxCoercionContext = CoercionContext.Implicit)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST5122", "Function name for overload resolution cannot be empty.");
        }
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(argumentTypes);

        List<RankedOverloadCandidate> viable = new();
        List<RejectedOverloadCandidate> rejected = new();

        foreach (ScalarFunctionSignature candidate in candidates)
        {
            if (EvaluateCandidate(candidate, argumentTypes, maxCoercionContext, out RankedOverloadCandidate? ranked, out string? reason))
            {
                viable.Add(ranked);
            }
            else
            {
                rejected.Add(new RejectedOverloadCandidate(candidate, reason ?? "Incompatible overload."));
            }
        }

        viable.Sort((a, b) => CompareRank(b, a));

        bool isAmbiguous = viable.Count > 1 && CompareRank(viable[0], viable[1]) == 0;
        bool isUnambiguous = viable.Count == 1 || (viable.Count > 1 && !isAmbiguous);

        return new OverloadAnalysisReport(
            functionName.Trim(),
            argumentTypes.ToArray(),
            viable,
            rejected,
            isUnambiguous,
            isAmbiguous);
    }

    private bool EvaluateCandidate(
        ScalarFunctionSignature signature,
        IReadOnlyList<SqlTypeKind> argumentTypes,
        CoercionContext maxCoercionContext,
        [NotNullWhen(true)] out RankedOverloadCandidate? ranked,
        out string? rejectionReason)
    {
        ranked = null;
        rejectionReason = null;

        if (!signature.MatchesArity(argumentTypes.Count))
        {
            string maxText = signature.HasVariadicTail ? "unbounded" : signature.MaxArity.ToString();
            rejectionReason = $"Arity mismatch: expected [{signature.MinArity}..{maxText}], got {argumentTypes.Count}.";
            return false;
        }

        SqlTypeKind[] effectiveParams = ExpandEffectiveParameterTypes(signature, argumentTypes.Count);
        CoercionDecision[] decisions = new CoercionDecision[argumentTypes.Count];
        int exactMatches = 0;
        int coercionCount = 0;
        int totalCost = 0;
        int sameCategoryMatches = 0;
        int preferredMatches = 0;

        for (int i = 0; i < argumentTypes.Count; i++)
        {
            SqlTypeKind source = argumentTypes[i];
            int paramIdx = i < signature.Parameters.Count ? i : signature.Parameters.Count - 1;
            ScalarParameterSpec paramSpec = signature.Parameters[paramIdx];
            SqlTypeKind target = effectiveParams[i];
            CoercionDecision decision = paramSpec.AllowAnyType
                ? new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Lossless, 5, "ANY parameter match.")
                : _coercionMatrix.GetRule(source, target);
            if (!decision.IsAllowedIn(maxCoercionContext))
            {
                rejectionReason = $"Argument #{i + 1} ({source}) cannot coerce to {target} in {maxCoercionContext} context.";
                return false;
            }

            decisions[i] = decision;
            if (paramSpec.AllowAnyType)
            {
                coercionCount++;
                totalCost += 5;
                continue;
            }
            if (source == target && source != SqlTypeKind.Null)
            {
                exactMatches++;
                sameCategoryMatches++;
                continue;
            }

            coercionCount++;
            totalCost += decision.ImplicitCost;
            if (source == SqlTypeKind.Null)
            {
                if (IsPreferredNullTarget(target))
                {
                    preferredMatches++;
                }
            }
            else if (GetTypeCategory(source) == GetTypeCategory(target))
            {
                sameCategoryMatches++;
                if (IsPreferredType(target))
                {
                    preferredMatches++;
                }
            }
        }

        bool isVariadic = signature.HasVariadicTail;
        bool exactArity = signature.Parameters.Count == argumentTypes.Count;
        OverloadMatchKind matchKind = DetermineMatchKind(isVariadic, exactArity, coercionCount);

        OverloadResolutionResult resolution = new(
            signature,
            matchKind,
            effectiveParams,
            decisions,
            exactMatches,
            totalCost);

        ranked = new RankedOverloadCandidate(
            signature,
            resolution,
            NonVariadicBonus: isVariadic ? 0 : 1,
            ExactArityBonus: exactArity ? 1 : 0,
            CoercionCount: coercionCount,
            SameCategoryMatches: sameCategoryMatches,
            PreferredTypeMatches: preferredMatches);

        return true;
    }

    private static SqlTypeKind[] ExpandEffectiveParameterTypes(ScalarFunctionSignature signature, int argCount)
    {
        if (argCount == 0)
        {
            return Array.Empty<SqlTypeKind>();
        }

        SqlTypeKind[] result = new SqlTypeKind[argCount];
        IReadOnlyList<ScalarParameterSpec> parameters = signature.Parameters;
        for (int i = 0; i < argCount; i++)
        {
            int idx = i < parameters.Count ? i : parameters.Count - 1;
            result[i] = parameters[idx].Type;
        }
        return result;
    }

    private static OverloadMatchKind DetermineMatchKind(bool isVariadic, bool exactArity, int coercionCount)
    {
        if (isVariadic)
        {
            return OverloadMatchKind.VariadicMatch;
        }
        if (coercionCount > 0)
        {
            return OverloadMatchKind.ImplicitCoercion;
        }
        return exactArity ? OverloadMatchKind.Exact : OverloadMatchKind.DefaultedOptional;
    }

    private static int CompareRank(RankedOverloadCandidate left, RankedOverloadCandidate right)
    {
        int cmp = left.Resolution.ExactMatches.CompareTo(right.Resolution.ExactMatches);
        if (cmp != 0) return cmp;

        cmp = left.NonVariadicBonus.CompareTo(right.NonVariadicBonus);
        if (cmp != 0) return cmp;

        cmp = left.ExactArityBonus.CompareTo(right.ExactArityBonus);
        if (cmp != 0) return cmp;

        cmp = (-left.CoercionCount).CompareTo(-right.CoercionCount);
        if (cmp != 0) return cmp;

        cmp = (-left.Resolution.TotalCost).CompareTo(-right.Resolution.TotalCost);
        if (cmp != 0) return cmp;

        cmp = left.SameCategoryMatches.CompareTo(right.SameCategoryMatches);
        if (cmp != 0) return cmp;

        return left.PreferredTypeMatches.CompareTo(right.PreferredTypeMatches);
    }

    private static string GetTypeCategory(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Int32 or SqlTypeKind.Int64 or SqlTypeKind.Decimal128 or SqlTypeKind.Float64 => "Numeric",
        SqlTypeKind.Date or SqlTypeKind.Time or SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz => "DateTime",
        SqlTypeKind.Interval => "Timespan",
        SqlTypeKind.Text or SqlTypeKind.Enum => "String",
        SqlTypeKind.Boolean => "Boolean",
        SqlTypeKind.Blob => "Binary",
        SqlTypeKind.BitString => "BitString",
        SqlTypeKind.Uuid => "Uuid",
        SqlTypeKind.Jsonb => "Json",
        _ => "Unknown"
    };

    private static bool IsPreferredType(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Float64 or SqlTypeKind.Text or SqlTypeKind.Boolean or SqlTypeKind.TimestampTz or SqlTypeKind.Interval => true,
        _ => false
    };

    private static bool IsPreferredNullTarget(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Text or SqlTypeKind.Float64 or SqlTypeKind.TimestampTz or SqlTypeKind.Boolean => true,
        _ => false
    };
}
