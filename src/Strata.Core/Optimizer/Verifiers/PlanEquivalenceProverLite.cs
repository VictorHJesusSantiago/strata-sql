using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Verifiers
{
    public enum PlanOpKind
    {
        Scan,
        Filter,
        Project,
        Join,
        Aggregate,
        Sort,
        Limit,
        Union,
        Distinct
    }

    public enum EquivalenceProofStatus
    {
        Equivalent,
        NotEquivalent,
        Unknown
    }

    public enum EquivalenceRule
    {
        CommuteInnerJoin,
        CombineFilters,
        CommuteUnion,
        IdempotentDistinct,
        CollapseDuplicateSort,
        EliminateRedundantProject,
        PushFilterPastProject
    }

    public sealed record VerifierPlanNode(
        string NodeId,
        PlanOpKind Kind,
        IReadOnlyList<VerifierPlanNode> Children,
        IReadOnlyDictionary<string, string>? Properties = null,
        IReadOnlyList<string>? OutputColumns = null);

    public sealed record EquivalenceProofResult(
        EquivalenceProofStatus Status,
        IReadOnlyList<EquivalenceRule> AppliedRules,
        string? MismatchPath,
        string? MismatchReason,
        string CanonicalLeft,
        string CanonicalRight);

    public sealed class PlanEquivalenceProverLite
    {
        private readonly int _maxRewriteIterations;
        private readonly int _maxDepth;

        public PlanEquivalenceProverLite(int maxRewriteIterations = 16, int maxDepth = 64)
        {
            if (maxRewriteIterations <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRewriteIterations), "Must be positive.");
            }
            if (maxDepth <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDepth), "Must be positive.");
            }
            _maxRewriteIterations = maxRewriteIterations;
            _maxDepth = maxDepth;
        }

        public EquivalenceProofResult Prove(VerifierPlanNode left, VerifierPlanNode right)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            if (MeasureDepth(left) > _maxDepth || MeasureDepth(right) > _maxDepth)
            {
                return new EquivalenceProofResult(
                    EquivalenceProofStatus.Unknown,
                    Array.Empty<EquivalenceRule>(),
                    "root",
                    $"Plan depth exceeds configured limit ({_maxDepth}).",
                    string.Empty,
                    string.Empty);
            }

            var applied = new HashSet<EquivalenceRule>();
            VerifierPlanNode normLeft = NormalizeToFixpoint(left, applied);
            VerifierPlanNode normRight = NormalizeToFixpoint(right, applied);

            string sigLeft = ComputeSignature(normLeft);
            string sigRight = ComputeSignature(normRight);
            var orderedRules = applied.OrderBy(r => r).ToList();

            if (string.Equals(sigLeft, sigRight, StringComparison.Ordinal))
            {
                return new EquivalenceProofResult(
                    EquivalenceProofStatus.Equivalent,
                    orderedRules,
                    null,
                    null,
                    sigLeft,
                    sigRight);
            }

            (string path, string reason) = FindFirstMismatch(normLeft, normRight, "root");
            return new EquivalenceProofResult(
                EquivalenceProofStatus.NotEquivalent,
                orderedRules,
                path,
                reason,
                sigLeft,
                sigRight);
        }

        private VerifierPlanNode NormalizeToFixpoint(VerifierPlanNode node, HashSet<EquivalenceRule> applied)
        {
            VerifierPlanNode current = node;
            string previousSig = ComputeSignature(current);

            for (int i = 0; i < _maxRewriteIterations; i++)
            {
                current = RewriteNode(current, applied);
                string nextSig = ComputeSignature(current);
                if (string.Equals(previousSig, nextSig, StringComparison.Ordinal))
                {
                    break;
                }
                previousSig = nextSig;
            }

            return current;
        }

        private VerifierPlanNode RewriteNode(VerifierPlanNode node, HashSet<EquivalenceRule> applied)
        {
            var rewrittenChildren = new List<VerifierPlanNode>(node.Children.Count);
            foreach (VerifierPlanNode child in node.Children)
            {
                rewrittenChildren.Add(RewriteNode(child, applied));
            }

            var updated = node with { Children = rewrittenChildren };

            if (updated.Kind == PlanOpKind.Distinct && updated.Children.Count == 1 &&
                updated.Children[0].Kind == PlanOpKind.Distinct)
            {
                applied.Add(EquivalenceRule.IdempotentDistinct);
                return updated.Children[0];
            }

            if (updated.Kind == PlanOpKind.Sort && updated.Children.Count == 1 &&
                updated.Children[0].Kind == PlanOpKind.Sort)
            {
                string outerKeys = GetProperty(updated, "sortKeys");
                string innerKeys = GetProperty(updated.Children[0], "sortKeys");
                if (string.Equals(outerKeys, innerKeys, StringComparison.OrdinalIgnoreCase))
                {
                    applied.Add(EquivalenceRule.CollapseDuplicateSort);
                    return updated.Children[0];
                }
            }

            if (updated.Kind == PlanOpKind.Project && updated.Children.Count == 1 &&
                IsPassThroughProject(updated, updated.Children[0]))
            {
                applied.Add(EquivalenceRule.EliminateRedundantProject);
                return updated.Children[0];
            }

            if (updated.Kind == PlanOpKind.Filter && updated.Children.Count == 1 &&
                updated.Children[0].Kind == PlanOpKind.Filter)
            {
                applied.Add(EquivalenceRule.CombineFilters);
                string merged = MergePredicates(
                    GetProperty(updated, "predicate"),
                    GetProperty(updated.Children[0], "predicate"));
                var props = CopyProperties(updated);
                props["predicate"] = merged;
                return updated with { Children = updated.Children[0].Children, Properties = props };
            }

            if (updated.Kind == PlanOpKind.Filter && updated.Children.Count == 1)
            {
                string normalizedPred = CanonicalizePredicate(GetProperty(updated, "predicate"));
                if (!string.Equals(normalizedPred, GetProperty(updated, "predicate"), StringComparison.Ordinal))
                {
                    var props = CopyProperties(updated);
                    props["predicate"] = normalizedPred;
                    updated = updated with { Properties = props };
                }

                if (updated.Children[0].Kind == PlanOpKind.Project &&
                    CanPushFilterPastProject(updated, updated.Children[0]))
                {
                    applied.Add(EquivalenceRule.PushFilterPastProject);
                    VerifierPlanNode project = updated.Children[0];
                    VerifierPlanNode pushedFilter = updated with { Children = project.Children };
                    return project with { Children = new[] { pushedFilter } };
                }
            }

            if (updated.Kind == PlanOpKind.Join && updated.Children.Count == 2 && IsInnerJoin(updated))
            {
                string leftSig = ComputeSignature(updated.Children[0]);
                string rightSig = ComputeSignature(updated.Children[1]);
                if (string.Compare(leftSig, rightSig, StringComparison.Ordinal) > 0)
                {
                    applied.Add(EquivalenceRule.CommuteInnerJoin);
                    var props = CopyProperties(updated);
                    if (props.TryGetValue("leftKey", out string? lk) && props.TryGetValue("rightKey", out string? rk))
                    {
                        props["leftKey"] = rk;
                        props["rightKey"] = lk;
                    }
                    return updated with
                    {
                        Children = new[] { updated.Children[1], updated.Children[0] },
                        Properties = props
                    };
                }
            }

            if (updated.Kind == PlanOpKind.Union && updated.Children.Count >= 2 && !IsUnionAll(updated))
            {
                var sorted = updated.Children
                    .OrderBy(ComputeSignature, StringComparer.Ordinal)
                    .ToList();
                bool reordered = false;
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (!ReferenceEquals(sorted[i], updated.Children[i]))
                    {
                        reordered = true;
                        break;
                    }
                }
                if (reordered)
                {
                    applied.Add(EquivalenceRule.CommuteUnion);
                    return updated with { Children = sorted };
                }
            }

            return updated;
        }

        private static bool IsInnerJoin(VerifierPlanNode node)
        {
            string joinType = GetProperty(node, "joinType");
            return string.IsNullOrEmpty(joinType) ||
                   string.Equals(joinType, "INNER", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnionAll(VerifierPlanNode node)
        {
            return string.Equals(GetProperty(node, "all"), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPassThroughProject(VerifierPlanNode project, VerifierPlanNode child)
        {
            if (project.OutputColumns is null || child.OutputColumns is null)
            {
                return false;
            }
            if (project.OutputColumns.Count != child.OutputColumns.Count)
            {
                return false;
            }
            for (int i = 0; i < project.OutputColumns.Count; i++)
            {
                if (!string.Equals(project.OutputColumns[i], child.OutputColumns[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CanPushFilterPastProject(VerifierPlanNode filter, VerifierPlanNode project)
        {
            if (project.OutputColumns is null || project.Children.Count != 1)
            {
                return false;
            }
            IReadOnlyList<string>? grandChildCols = project.Children[0].OutputColumns;
            if (grandChildCols is null)
            {
                return false;
            }
            var available = new HashSet<string>(grandChildCols, StringComparer.OrdinalIgnoreCase);
            string referenced = GetProperty(filter, "columns");
            if (string.IsNullOrWhiteSpace(referenced))
            {
                return false;
            }
            foreach (string col in referenced.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!available.Contains(col))
                {
                    return false;
                }
            }
            return true;
        }

        private static string MergePredicates(string a, string b)
        {
            var terms = new List<string>();
            terms.AddRange(SplitConjuncts(a));
            terms.AddRange(SplitConjuncts(b));
            return string.Join(" AND ", terms.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        }

        private static string CanonicalizePredicate(string predicate)
        {
            var terms = SplitConjuncts(predicate);
            if (terms.Count == 0)
            {
                return string.Empty;
            }
            return string.Join(" AND ", terms.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        }

        private static List<string> SplitConjuncts(string predicate)
        {
            if (string.IsNullOrWhiteSpace(predicate))
            {
                return new List<string>();
            }
            return predicate
                .Split(new[] { " AND ", " and " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }

        private static Dictionary<string, string> CopyProperties(VerifierPlanNode node)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (node.Properties is not null)
            {
                foreach (var kvp in node.Properties)
                {
                    dict[kvp.Key] = kvp.Value;
                }
            }
            return dict;
        }

        private static string GetProperty(VerifierPlanNode node, string key)
        {
            if (node.Properties is null)
            {
                return string.Empty;
            }
            foreach (var kvp in node.Properties)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value;
                }
            }
            return string.Empty;
        }

        private static string ComputeSignature(VerifierPlanNode node)
        {
            string props = node.Properties is null || node.Properties.Count == 0
                ? string.Empty
                : string.Join(";", node.Properties
                    .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(k => $"{k.Key.ToLowerInvariant()}={k.Value}"));
            string cols = node.OutputColumns is null || node.OutputColumns.Count == 0
                ? string.Empty
                : string.Join(",", node.OutputColumns.Select(c => c.ToLowerInvariant()));
            string children = string.Join("|", node.Children.Select(ComputeSignature));
            return $"{node.Kind}({props})[{cols}]{{{children}}}";
        }

        private static (string Path, string Reason) FindFirstMismatch(
            VerifierPlanNode left,
            VerifierPlanNode right,
            string path)
        {
            if (left.Kind != right.Kind)
            {
                return (path, $"Operator kind mismatch: {left.Kind} vs {right.Kind}.");
            }
            if (left.Children.Count != right.Children.Count)
            {
                return (path, $"Child count mismatch: {left.Children.Count} vs {right.Children.Count}.");
            }
            for (int i = 0; i < left.Children.Count; i++)
            {
                string childSigLeft = ComputeSignature(left.Children[i]);
                string childSigRight = ComputeSignature(right.Children[i]);
                if (!string.Equals(childSigLeft, childSigRight, StringComparison.Ordinal))
                {
                    return FindFirstMismatch(left.Children[i], right.Children[i], $"{path}.child[{i}]");
                }
            }
            return (path, $"Operator properties or output columns differ on {left.Kind}.");
        }

        private static int MeasureDepth(VerifierPlanNode node)
        {
            if (node.Children.Count == 0)
            {
                return 1;
            }
            int maxChild = 0;
            foreach (VerifierPlanNode child in node.Children)
            {
                int depth = MeasureDepth(child);
                if (depth > maxChild)
                {
                    maxChild = depth;
                }
            }
            return maxChild + 1;
        }
    }
}
