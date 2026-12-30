using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Exporters
{
    public sealed record MermaidPlanNode(
        string Id,
        string Operator,
        double EstimatedCost,
        double EstimatedRows,
        double? ActualRows = null,
        double? ActualTimeMs = null,
        string? Detail = null,
        IReadOnlyList<MermaidPlanNode>? Children = null);

    public sealed record MermaidExportOptions(
        string Direction = "TD",
        bool IncludeMetrics = true,
        bool HighlightBottlenecks = true,
        double BottleneckCostFraction = 0.25,
        bool WrapInFence = false);

    public sealed class SqlPlanMermaidExporter
    {
        private static readonly HashSet<string> ValidDirections = new(StringComparer.OrdinalIgnoreCase)
        {
            "TD", "TB", "LR", "RL", "BT"
        };

        public string Export(MermaidPlanNode root, MermaidExportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(root);
            var opts = options ?? new MermaidExportOptions();
            ValidateOptions(opts);
            ValidateTree(root);

            var totalCost = CalculateTotalCost(root);
            var bottlenecks = opts.HighlightBottlenecks
                ? FindBottlenecks(root, opts.BottleneckCostFraction)
                : new HashSet<string>(StringComparer.Ordinal);

            var sb = new StringBuilder();
            if (opts.WrapInFence)
            {
                sb.AppendLine("```mermaid");
            }

            sb.Append("flowchart ").AppendLine(opts.Direction.ToUpperInvariant());

            if (opts.HighlightBottlenecks && bottlenecks.Count > 0)
            {
                sb.AppendLine("    classDef bottleneck fill:#ffe5e5,stroke:#c62828,stroke-width:2px,color:#600;");
            }

            var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var bottleneckAliases = new List<string>();
            RenderNode(root, sb, opts, totalCost, bottlenecks, idMap, bottleneckAliases);

            if (opts.HighlightBottlenecks && bottleneckAliases.Count > 0)
            {
                sb.Append("    class ")
                  .Append(string.Join(",", bottleneckAliases))
                  .AppendLine(" bottleneck;");
            }

            if (opts.WrapInFence)
            {
                sb.Append("```");
            }

            return sb.ToString().TrimEnd();
        }

        public double CalculateTotalCost(MermaidPlanNode root)
        {
            ArgumentNullException.ThrowIfNull(root);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            return SumCostRecursive(root, visited);
        }

        public HashSet<string> FindBottlenecks(MermaidPlanNode root, double thresholdFraction)
        {
            ArgumentNullException.ThrowIfNull(root);
            if (double.IsNaN(thresholdFraction) || thresholdFraction <= 0.0 || thresholdFraction > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(thresholdFraction),
                    thresholdFraction,
                    "Threshold fraction must be greater than 0 and at most 1.");
            }

            var totalCost = CalculateTotalCost(root);
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (totalCost <= 0.0)
            {
                return result;
            }

            CollectBottlenecks(root, totalCost, thresholdFraction, result);
            return result;
        }

        public static string SanitizeId(string rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                throw new ArgumentException("Node ID cannot be null or whitespace.", nameof(rawId));
            }

            var sb = new StringBuilder(rawId.Length + 2);
            foreach (var ch in rawId.Trim())
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
            }

            if (char.IsDigit(sb[0]))
            {
                sb.Insert(0, 'n');
            }

            return sb.ToString();
        }

        public static string EscapeLabel(string rawLabel)
        {
            if (string.IsNullOrEmpty(rawLabel))
            {
                return string.Empty;
            }

            return rawLabel
                .Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("\"", "&quot;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal)
                .Replace("|", "&#124;", StringComparison.Ordinal)
                .Replace("\r\n", "<br/>", StringComparison.Ordinal)
                .Replace("\n", "<br/>", StringComparison.Ordinal)
                .Replace("\r", "<br/>", StringComparison.Ordinal);
        }

        private static void ValidateOptions(MermaidExportOptions opts)
        {
            if (string.IsNullOrWhiteSpace(opts.Direction) || !ValidDirections.Contains(opts.Direction))
            {
                throw new ArgumentException(
                    $"Invalid Mermaid direction '{opts.Direction}'. Expected one of: TD, TB, LR, RL, BT.",
                    nameof(opts));
            }

            if (double.IsNaN(opts.BottleneckCostFraction)
                || opts.BottleneckCostFraction <= 0.0
                || opts.BottleneckCostFraction > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(opts),
                    opts.BottleneckCostFraction,
                    "BottleneckCostFraction must be within (0, 1].");
            }
        }

        private static void ValidateTree(MermaidPlanNode root)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ValidateNodeRecursive(root, seen);
        }

        private static void ValidateNodeRecursive(MermaidPlanNode node, HashSet<string> seen)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                throw new ArgumentException("Plan node ID must not be empty.");
            }

            if (string.IsNullOrWhiteSpace(node.Operator))
            {
                throw new ArgumentException($"Plan node '{node.Id}' must have an operator name.");
            }

            if (double.IsNaN(node.EstimatedCost) || node.EstimatedCost < 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(node),
                    node.EstimatedCost,
                    $"EstimatedCost for node '{node.Id}' cannot be negative or NaN.");
            }

            if (double.IsNaN(node.EstimatedRows) || node.EstimatedRows < 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(node),
                    node.EstimatedRows,
                    $"EstimatedRows for node '{node.Id}' cannot be negative or NaN.");
            }

            if (!seen.Add(node.Id))
            {
                throw new InvalidOperationException(
                    $"Duplicate node ID or cycle detected at node '{node.Id}'.");
            }

            if (node.Children is null)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                ArgumentNullException.ThrowIfNull(child);
                ValidateNodeRecursive(child, seen);
            }
        }

        private static double SumCostRecursive(MermaidPlanNode node, HashSet<string> visited)
        {
            if (!visited.Add(node.Id))
            {
                throw new InvalidOperationException($"Cycle detected at node '{node.Id}'.");
            }

            var sum = node.EstimatedCost;
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    sum += SumCostRecursive(child, visited);
                }
            }

            return sum;
        }

        private static void CollectBottlenecks(
            MermaidPlanNode node,
            double totalCost,
            double thresholdFraction,
            HashSet<string> result)
        {
            if (node.EstimatedCost / totalCost >= thresholdFraction)
            {
                result.Add(node.Id);
            }

            if (node.Children is null)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                CollectBottlenecks(child, totalCost, thresholdFraction, result);
            }
        }

        private static string RenderNode(
            MermaidPlanNode node,
            StringBuilder sb,
            MermaidExportOptions opts,
            double totalCost,
            HashSet<string> bottlenecks,
            Dictionary<string, string> idMap,
            List<string> bottleneckAliases)
        {
            var alias = GetUniqueAlias(node.Id, idMap);
            var label = BuildNodeLabel(node, opts, totalCost);
            var (openDelim, closeDelim) = SelectShape(node.Operator);

            sb.Append("    ")
              .Append(alias)
              .Append(openDelim)
              .Append('"')
              .Append(label)
              .Append('"')
              .Append(closeDelim)
              .AppendLine();

            if (bottlenecks.Contains(node.Id))
            {
                bottleneckAliases.Add(alias);
            }

            if (node.Children is null)
            {
                return alias;
            }

            foreach (var child in node.Children)
            {
                var childAlias = RenderNode(child, sb, opts, totalCost, bottlenecks, idMap, bottleneckAliases);
                var edgeLabel = BuildEdgeLabel(child, opts);
                sb.Append("    ")
                  .Append(alias)
                  .Append(" -->|\"")
                  .Append(edgeLabel)
                  .Append("\"| ")
                  .AppendLine(childAlias);
            }

            return alias;
        }

        private static string GetUniqueAlias(string id, Dictionary<string, string> idMap)
        {
            if (idMap.TryGetValue(id, out var existing))
            {
                return existing;
            }

            var baseAlias = SanitizeId(id);
            var candidate = baseAlias;
            var suffix = 1;
            var used = idMap.Values.ToHashSet(StringComparer.Ordinal);
            while (used.Contains(candidate))
            {
                candidate = $"{baseAlias}_{suffix}";
                suffix++;
            }

            idMap[id] = candidate;
            return candidate;
        }

        private static string BuildNodeLabel(MermaidPlanNode node, MermaidExportOptions opts, double totalCost)
        {
            var sb = new StringBuilder();
            sb.Append(EscapeLabel(node.Operator));

            if (!string.IsNullOrWhiteSpace(node.Detail))
            {
                sb.Append("<br/>").Append(EscapeLabel(node.Detail));
            }

            if (opts.IncludeMetrics)
            {
                var pct = totalCost > 0.0 ? (node.EstimatedCost / totalCost) * 100.0 : 0.0;
                sb.Append("<br/>cost=")
                  .Append(node.EstimatedCost.ToString("F2", CultureInfo.InvariantCulture))
                  .Append(" (")
                  .Append(pct.ToString("F1", CultureInfo.InvariantCulture))
                  .Append("%)");

                if (node.ActualTimeMs.HasValue)
                {
                    sb.Append(" | time=")
                      .Append(node.ActualTimeMs.Value.ToString("F2", CultureInfo.InvariantCulture))
                      .Append("ms");
                }
            }

            return sb.ToString();
        }

        private static string BuildEdgeLabel(MermaidPlanNode child, MermaidExportOptions opts)
        {
            if (!opts.IncludeMetrics)
            {
                return "rows";
            }

            var est = child.EstimatedRows.ToString("F0", CultureInfo.InvariantCulture);
            if (child.ActualRows.HasValue)
            {
                var act = child.ActualRows.Value.ToString("F0", CultureInfo.InvariantCulture);
                return $"est={est} / act={act}";
            }

            return $"est={est} rows";
        }

        private static (string Open, string Close) SelectShape(string op)
        {
            if (op.Contains("Scan", StringComparison.OrdinalIgnoreCase))
            {
                return ("[(", ")]");
            }

            if (op.Contains("Join", StringComparison.OrdinalIgnoreCase))
            {
                return ("{{", "}}");
            }

            if (op.Contains("Sort", StringComparison.OrdinalIgnoreCase)
                || op.Contains("Aggregate", StringComparison.OrdinalIgnoreCase)
                || op.Contains("Group", StringComparison.OrdinalIgnoreCase))
            {
                return ("[[", "]]");
            }

            return ("(", ")");
        }
    }
}
