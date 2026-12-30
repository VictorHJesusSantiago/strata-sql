using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Strata.Cli.Exporters
{
    public sealed record JsonPlanNode(
        string Id,
        string Operator,
        double EstimatedCost,
        long EstimatedRows,
        long? ActualRows = null,
        double? ActualTimeMs = null,
        IReadOnlyDictionary<string, string>? Properties = null,
        IReadOnlyList<JsonPlanNode>? Children = null);

    public sealed record JsonPlanVisualizationOptions(
        bool PrettyPrint = true,
        bool IncludeSummary = true,
        bool IncludeCostShare = true,
        int MaxDepth = 64);

    public sealed record JsonPlanMetrics(
        int TotalNodes,
        int MaxDepth,
        double TotalEstimatedCost,
        double TotalActualTimeMs,
        string HighestCostNodeId,
        string? SlowestNodeId,
        double MaxRowEstimationErrorRatio,
        IReadOnlyDictionary<string, int> OperatorCounts);

    public sealed record JsonPlanFlatEntry(
        string Id,
        string? ParentId,
        int Depth,
        string Operator,
        double EstimatedCost,
        double CostSharePercent,
        long EstimatedRows,
        long? ActualRows);

    public sealed class SqlPlanJsonVisualizer
    {
        public string ExportToJson(JsonPlanNode root, JsonPlanVisualizationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(root);
            var opts = options ?? new JsonPlanVisualizationOptions();
            if (opts.MaxDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(options), opts.MaxDepth, "MaxDepth must be at least 1.");
            }

            var metrics = ComputeMetrics(root, opts.MaxDepth);

            using var stream = new MemoryStream();
            var writerOptions = new JsonWriterOptions { Indented = opts.PrettyPrint };
            using (var writer = new Utf8JsonWriter(stream, writerOptions))
            {
                writer.WriteStartObject();
                if (opts.IncludeSummary)
                {
                    WriteSummary(writer, metrics);
                }

                writer.WritePropertyName("plan");
                WriteNode(writer, root, opts, metrics.TotalEstimatedCost, depth: 0);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        public JsonPlanMetrics ComputeMetrics(JsonPlanNode root, int maxDepth = 64)
        {
            ArgumentNullException.ThrowIfNull(root);
            if (maxDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, "maxDepth must be at least 1.");
            }

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var opCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var state = new MetricsAccumulator(root.Id);

            WalkMetrics(root, depth: 0, maxDepth, seenIds, opCounts, state);

            var orderedCounts = opCounts
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);

            return new JsonPlanMetrics(
                TotalNodes: state.TotalNodes,
                MaxDepth: state.MaxDepth,
                TotalEstimatedCost: state.TotalEstimatedCost,
                TotalActualTimeMs: state.TotalActualTimeMs,
                HighestCostNodeId: state.HighestCostNodeId,
                SlowestNodeId: state.SlowestNodeId,
                MaxRowEstimationErrorRatio: state.MaxRowErrorRatio,
                OperatorCounts: orderedCounts);
        }

        public IReadOnlyList<JsonPlanFlatEntry> Flatten(JsonPlanNode root, int maxDepth = 64)
        {
            ArgumentNullException.ThrowIfNull(root);
            var metrics = ComputeMetrics(root, maxDepth);
            var entries = new List<JsonPlanFlatEntry>(metrics.TotalNodes);
            FlattenRecursive(root, parentId: null, depth: 0, metrics.TotalEstimatedCost, entries);
            return entries;
        }

        private static void WriteSummary(Utf8JsonWriter writer, JsonPlanMetrics metrics)
        {
            writer.WriteStartObject("summary");
            writer.WriteNumber("totalNodes", metrics.TotalNodes);
            writer.WriteNumber("maxDepth", metrics.MaxDepth);
            writer.WriteNumber("totalEstimatedCost", Math.Round(metrics.TotalEstimatedCost, 4));
            writer.WriteNumber("totalActualTimeMs", Math.Round(metrics.TotalActualTimeMs, 4));
            writer.WriteString("highestCostNodeId", metrics.HighestCostNodeId);
            if (metrics.SlowestNodeId is not null)
            {
                writer.WriteString("slowestNodeId", metrics.SlowestNodeId);
            }
            else
            {
                writer.WriteNull("slowestNodeId");
            }

            writer.WriteNumber("maxRowEstimationErrorRatio", Math.Round(metrics.MaxRowEstimationErrorRatio, 4));
            writer.WriteStartObject("operatorCounts");
            foreach (var kvp in metrics.OperatorCounts)
            {
                writer.WriteNumber(kvp.Key, kvp.Value);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        private static void WriteNode(
            Utf8JsonWriter writer,
            JsonPlanNode node,
            JsonPlanVisualizationOptions opts,
            double totalCost,
            int depth)
        {
            writer.WriteStartObject();
            writer.WriteString("id", node.Id);
            writer.WriteString("operator", node.Operator);
            writer.WriteNumber("depth", depth);
            writer.WriteNumber("estimatedCost", Math.Round(node.EstimatedCost, 4));

            if (opts.IncludeCostShare)
            {
                var share = totalCost > 0.0 ? (node.EstimatedCost / totalCost) * 100.0 : 0.0;
                writer.WriteNumber("costSharePercent", Math.Round(share, 2));
            }

            writer.WriteNumber("estimatedRows", node.EstimatedRows);
            if (node.ActualRows.HasValue)
            {
                writer.WriteNumber("actualRows", node.ActualRows.Value);
            }

            if (node.ActualTimeMs.HasValue)
            {
                writer.WriteNumber("actualTimeMs", Math.Round(node.ActualTimeMs.Value, 4));
            }

            if (node.Properties is { Count: > 0 })
            {
                writer.WriteStartObject("properties");
                foreach (var kvp in node.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(kvp.Key, kvp.Value);
                }

                writer.WriteEndObject();
            }

            writer.WriteStartArray("children");
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    WriteNode(writer, child, opts, totalCost, depth + 1);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        private static void WalkMetrics(
            JsonPlanNode node,
            int depth,
            int maxDepth,
            HashSet<string> seenIds,
            Dictionary<string, int> opCounts,
            MetricsAccumulator state)
        {
            if (depth >= maxDepth)
            {
                throw new InvalidOperationException(
                    $"Plan depth exceeds configured limit of {maxDepth} at node '{node.Id}'.");
            }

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

            if (node.EstimatedRows < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(node),
                    node.EstimatedRows,
                    $"EstimatedRows for node '{node.Id}' cannot be negative.");
            }

            if (node.ActualRows is < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(node),
                    node.ActualRows,
                    $"ActualRows for node '{node.Id}' cannot be negative.");
            }

            if (node.ActualTimeMs is < 0.0 || (node.ActualTimeMs.HasValue && double.IsNaN(node.ActualTimeMs.Value)))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(node),
                    node.ActualTimeMs,
                    $"ActualTimeMs for node '{node.Id}' cannot be negative or NaN.");
            }

            if (!seenIds.Add(node.Id))
            {
                throw new InvalidOperationException($"Duplicate node ID or cycle detected at '{node.Id}'.");
            }

            state.TotalNodes++;
            state.MaxDepth = Math.Max(state.MaxDepth, depth);
            state.TotalEstimatedCost += node.EstimatedCost;

            if (node.EstimatedCost > state.HighestCost)
            {
                state.HighestCost = node.EstimatedCost;
                state.HighestCostNodeId = node.Id;
            }

            if (node.ActualTimeMs.HasValue)
            {
                state.TotalActualTimeMs += node.ActualTimeMs.Value;
                if (state.SlowestNodeId is null || node.ActualTimeMs.Value > state.SlowestTimeMs)
                {
                    state.SlowestTimeMs = node.ActualTimeMs.Value;
                    state.SlowestNodeId = node.Id;
                }
            }

            if (node.ActualRows.HasValue && node.EstimatedRows > 0 && node.ActualRows.Value > 0)
            {
                var est = (double)node.EstimatedRows;
                var act = (double)node.ActualRows.Value;
                var ratio = Math.Max(est / act, act / est);
                state.MaxRowErrorRatio = Math.Max(state.MaxRowErrorRatio, ratio);
            }

            opCounts[node.Operator] = opCounts.TryGetValue(node.Operator, out var count) ? count + 1 : 1;

            if (node.Children is null)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                ArgumentNullException.ThrowIfNull(child);
                WalkMetrics(child, depth + 1, maxDepth, seenIds, opCounts, state);
            }
        }

        private static void FlattenRecursive(
            JsonPlanNode node,
            string? parentId,
            int depth,
            double totalCost,
            List<JsonPlanFlatEntry> entries)
        {
            var share = totalCost > 0.0 ? Math.Round((node.EstimatedCost / totalCost) * 100.0, 2) : 0.0;
            entries.Add(new JsonPlanFlatEntry(
                node.Id,
                parentId,
                depth,
                node.Operator,
                node.EstimatedCost,
                share,
                node.EstimatedRows,
                node.ActualRows));

            if (node.Children is null)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                FlattenRecursive(child, node.Id, depth + 1, totalCost, entries);
            }
        }

        private sealed class MetricsAccumulator(string initialHighestCostNodeId)
        {
            public int TotalNodes { get; set; }
            public int MaxDepth { get; set; }
            public double TotalEstimatedCost { get; set; }
            public double TotalActualTimeMs { get; set; }
            public double HighestCost { get; set; } = -1.0;
            public string HighestCostNodeId { get; set; } = initialHighestCostNodeId;
            public double SlowestTimeMs { get; set; } = -1.0;
            public string? SlowestNodeId { get; set; }
            public double MaxRowErrorRatio { get; set; } = 1.0;
        }
    }
}
