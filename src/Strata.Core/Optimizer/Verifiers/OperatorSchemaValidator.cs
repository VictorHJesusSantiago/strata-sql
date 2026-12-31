using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Verifiers
{
    public enum SchemaSeverity
    {
        Error,
        Warning
    }

    public sealed record SchemaColumnDef(string Name, string DataType, bool IsNullable = true);

    public sealed record SchemaViolation(
        string NodeId,
        string Code,
        SchemaSeverity Severity,
        string Message);

    public sealed record SchemaValidationResult(
        bool IsValid,
        IReadOnlyDictionary<string, IReadOnlyList<SchemaColumnDef>> ResolvedSchemas,
        IReadOnlyList<SchemaViolation> Violations);

    public sealed class OperatorSchemaValidator
    {
        public SchemaValidationResult Validate(
            VerifierPlanNode root,
            IReadOnlyDictionary<string, IReadOnlyList<SchemaColumnDef>> catalog)
        {
            ArgumentNullException.ThrowIfNull(root);
            ArgumentNullException.ThrowIfNull(catalog);

            var normalizedCatalog = new Dictionary<string, IReadOnlyList<SchemaColumnDef>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in catalog)
            {
                normalizedCatalog[kvp.Key] = kvp.Value;
            }

            var resolved = new Dictionary<string, IReadOnlyList<SchemaColumnDef>>(StringComparer.Ordinal);
            var violations = new List<SchemaViolation>();

            ValidateNode(root, normalizedCatalog, resolved, violations);
            bool isValid = violations.All(v => v.Severity != SchemaSeverity.Error);
            return new SchemaValidationResult(isValid, resolved, violations);
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateNode(
            VerifierPlanNode node,
            Dictionary<string, IReadOnlyList<SchemaColumnDef>> catalog,
            Dictionary<string, IReadOnlyList<SchemaColumnDef>> resolved,
            List<SchemaViolation> violations)
        {
            var childSchemas = new List<IReadOnlyList<SchemaColumnDef>>(node.Children.Count);
            foreach (VerifierPlanNode child in node.Children)
            {
                childSchemas.Add(ValidateNode(child, catalog, resolved, violations));
            }

            IReadOnlyList<SchemaColumnDef> output = node.Kind switch
            {
                PlanOpKind.Scan => ValidateScan(node, catalog, violations),
                PlanOpKind.Filter => ValidateFilter(node, childSchemas, violations),
                PlanOpKind.Project => ValidateProject(node, childSchemas, violations),
                PlanOpKind.Join => ValidateJoin(node, childSchemas, violations),
                PlanOpKind.Aggregate => ValidateAggregate(node, childSchemas, violations),
                PlanOpKind.Sort => ValidateSort(node, childSchemas, violations),
                PlanOpKind.Limit => ValidateLimit(node, childSchemas, violations),
                PlanOpKind.Union => ValidateUnion(node, childSchemas, violations),
                PlanOpKind.Distinct => ValidateDistinct(node, childSchemas, violations),
                _ => Array.Empty<SchemaColumnDef>()
            };

            resolved[node.NodeId] = output;
            return output;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateScan(
            VerifierPlanNode node,
            Dictionary<string, IReadOnlyList<SchemaColumnDef>> catalog,
            List<SchemaViolation> violations)
        {
            if (node.Children.Count != 0)
            {
                violations.Add(new SchemaViolation(node.NodeId, "ARITY_ERROR", SchemaSeverity.Error,
                    "Scan operator must have 0 children."));
            }

            string tableName = GetProperty(node, "table");
            if (string.IsNullOrWhiteSpace(tableName))
            {
                violations.Add(new SchemaViolation(node.NodeId, "MISSING_TABLE", SchemaSeverity.Error,
                    "Scan operator is missing required 'table' property."));
                return Array.Empty<SchemaColumnDef>();
            }

            if (!catalog.TryGetValue(tableName, out var schema))
            {
                violations.Add(new SchemaViolation(node.NodeId, "UNKNOWN_TABLE", SchemaSeverity.Error,
                    $"Table '{tableName}' not found in catalog."));
                return Array.Empty<SchemaColumnDef>();
            }

            return schema;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateFilter(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 1, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            IReadOnlyList<SchemaColumnDef> input = childSchemas[0];
            ValidateColumnListProperty(node, "columns", input, violations, "MISSING_FILTER_COLUMN");
            return input;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateProject(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 1, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            IReadOnlyList<SchemaColumnDef> input = childSchemas[0];
            if (node.OutputColumns is null || node.OutputColumns.Count == 0)
            {
                return input;
            }

            var lookup = BuildColumnLookup(input);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projected = new List<SchemaColumnDef>(node.OutputColumns.Count);

            foreach (string spec in node.OutputColumns)
            {
                string[] parts = spec.Split('=', 2, StringSplitOptions.TrimEntries);
                string sourceCol = parts.Length == 2 ? parts[1] : parts[0];
                string outputName = parts[0];

                if (!lookup.TryGetValue(sourceCol, out SchemaColumnDef? def))
                {
                    violations.Add(new SchemaViolation(node.NodeId, "MISSING_PROJECT_COLUMN", SchemaSeverity.Error,
                        $"Projected column '{sourceCol}' does not exist in child schema."));
                    continue;
                }

                if (!seenNames.Add(outputName))
                {
                    violations.Add(new SchemaViolation(node.NodeId, "DUPLICATE_OUTPUT_COLUMN", SchemaSeverity.Error,
                        $"Duplicate output column '{outputName}' in Project operator."));
                }

                projected.Add(def with { Name = outputName });
            }

            return projected;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateJoin(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 2, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            var leftLookup = BuildColumnLookup(childSchemas[0]);
            var rightLookup = BuildColumnLookup(childSchemas[1]);

            string leftKey = GetProperty(node, "leftKey");
            string rightKey = GetProperty(node, "rightKey");

            SchemaColumnDef? leftDef = null;
            SchemaColumnDef? rightDef = null;

            if (!string.IsNullOrWhiteSpace(leftKey) && !leftLookup.TryGetValue(leftKey, out leftDef))
            {
                violations.Add(new SchemaViolation(node.NodeId, "MISSING_JOIN_KEY", SchemaSeverity.Error,
                    $"Left join key '{leftKey}' not found in left child schema."));
            }
            if (!string.IsNullOrWhiteSpace(rightKey) && !rightLookup.TryGetValue(rightKey, out rightDef))
            {
                violations.Add(new SchemaViolation(node.NodeId, "MISSING_JOIN_KEY", SchemaSeverity.Error,
                    $"Right join key '{rightKey}' not found in right child schema."));
            }

            if (leftDef is not null && rightDef is not null && !AreTypesCompatible(leftDef.DataType, rightDef.DataType))
            {
                violations.Add(new SchemaViolation(node.NodeId, "JOIN_TYPE_MISMATCH", SchemaSeverity.Error,
                    $"Join key types are incompatible: '{leftDef.DataType}' vs '{rightDef.DataType}'."));
            }

            var combined = new List<SchemaColumnDef>(childSchemas[0].Count + childSchemas[1].Count);
            combined.AddRange(childSchemas[0]);
            foreach (SchemaColumnDef col in childSchemas[1])
            {
                if (leftLookup.ContainsKey(col.Name))
                {
                    violations.Add(new SchemaViolation(node.NodeId, "AMBIGUOUS_COLUMN", SchemaSeverity.Warning,
                        $"Column '{col.Name}' appears in both join inputs."));
                }
                combined.Add(col);
            }

            return combined;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateAggregate(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 1, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            IReadOnlyList<SchemaColumnDef> input = childSchemas[0];
            ValidateColumnListProperty(node, "groupBy", input, violations, "MISSING_GROUP_BY_COLUMN");
            ValidateColumnListProperty(node, "aggregates", input, violations, "MISSING_AGGREGATE_COLUMN");

            if (node.OutputColumns is not null && node.OutputColumns.Count > 0)
            {
                var lookup = BuildColumnLookup(input);
                return node.OutputColumns
                    .Select(c => lookup.TryGetValue(c, out var d) ? d : new SchemaColumnDef(c, "UNKNOWN", true))
                    .ToList();
            }

            return input;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateSort(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 1, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            ValidateColumnListProperty(node, "sortKeys", childSchemas[0], violations, "MISSING_SORT_KEY");
            return childSchemas[0];
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateLimit(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (!RequireExactArity(node, childSchemas.Count, 1, violations))
            {
                return Array.Empty<SchemaColumnDef>();
            }

            ValidateNonNegativeIntProperty(node, "limit", violations);
            ValidateNonNegativeIntProperty(node, "offset", violations);
            return childSchemas[0];
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateUnion(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            if (childSchemas.Count < 2)
            {
                violations.Add(new SchemaViolation(node.NodeId, "ARITY_ERROR", SchemaSeverity.Error,
                    "Union operator requires at least 2 children."));
                return childSchemas.Count == 1 ? childSchemas[0] : Array.Empty<SchemaColumnDef>();
            }

            IReadOnlyList<SchemaColumnDef> first = childSchemas[0];
            for (int branch = 1; branch < childSchemas.Count; branch++)
            {
                IReadOnlyList<SchemaColumnDef> current = childSchemas[branch];
                if (current.Count != first.Count)
                {
                    violations.Add(new SchemaViolation(node.NodeId, "UNION_ARITY_MISMATCH", SchemaSeverity.Error,
                        $"Union branch {branch} has {current.Count} columns; expected {first.Count}."));
                    continue;
                }

                for (int i = 0; i < first.Count; i++)
                {
                    if (!AreTypesCompatible(first[i].DataType, current[i].DataType))
                    {
                        violations.Add(new SchemaViolation(node.NodeId, "UNION_TYPE_MISMATCH", SchemaSeverity.Error,
                            $"Union branch {branch} column {i} type '{current[i].DataType}' incompatible with '{first[i].DataType}'."));
                    }
                }
            }

            return first;
        }

        private static IReadOnlyList<SchemaColumnDef> ValidateDistinct(
            VerifierPlanNode node,
            List<IReadOnlyList<SchemaColumnDef>> childSchemas,
            List<SchemaViolation> violations)
        {
            return RequireExactArity(node, childSchemas.Count, 1, violations)
                ? childSchemas[0]
                : Array.Empty<SchemaColumnDef>();
        }

        private static bool RequireExactArity(
            VerifierPlanNode node,
            int actual,
            int expected,
            List<SchemaViolation> violations)
        {
            if (actual != expected)
            {
                violations.Add(new SchemaViolation(node.NodeId, "ARITY_ERROR", SchemaSeverity.Error,
                    $"{node.Kind} operator requires {expected} child(ren), got {actual}."));
                return false;
            }
            return true;
        }

        private static void ValidateColumnListProperty(
            VerifierPlanNode node,
            string propName,
            IReadOnlyList<SchemaColumnDef> inputSchema,
            List<SchemaViolation> violations,
            string errorCode)
        {
            string raw = GetProperty(node, propName);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var lookup = BuildColumnLookup(inputSchema);
            foreach (string col in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!lookup.ContainsKey(col))
                {
                    violations.Add(new SchemaViolation(node.NodeId, errorCode, SchemaSeverity.Error,
                        $"Column '{col}' referenced in '{propName}' does not exist in child schema."));
                }
            }
        }

        private static void ValidateNonNegativeIntProperty(
            VerifierPlanNode node,
            string propName,
            List<SchemaViolation> violations)
        {
            string raw = GetProperty(node, propName);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }
            if (!long.TryParse(raw, out long value) || value < 0)
            {
                violations.Add(new SchemaViolation(node.NodeId, "INVALID_LIMIT_VALUE", SchemaSeverity.Error,
                    $"Property '{propName}' must be a non-negative integer; got '{raw}'."));
            }
        }

        private static Dictionary<string, SchemaColumnDef> BuildColumnLookup(IReadOnlyList<SchemaColumnDef> schema)
        {
            var dict = new Dictionary<string, SchemaColumnDef>(StringComparer.OrdinalIgnoreCase);
            foreach (SchemaColumnDef col in schema)
            {
                dict.TryAdd(col.Name, col);
            }
            return dict;
        }

        private static bool AreTypesCompatible(string leftType, string rightType)
        {
            if (string.Equals(leftType, rightType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string l = NormalizeTypeFamily(leftType);
            string r = NormalizeTypeFamily(rightType);
            return string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeTypeFamily(string typeName)
        {
            return typeName.ToUpperInvariant() switch
            {
                "INT" or "INT32" or "INT64" or "BIGINT" or "SMALLINT" or "INTEGER" => "NUMERIC",
                "FLOAT" or "DOUBLE" or "DECIMAL" or "NUMERIC" or "REAL" => "NUMERIC",
                "CHAR" or "VARCHAR" or "TEXT" or "STRING" or "NVARCHAR" => "STRING",
                _ => typeName.ToUpperInvariant()
            };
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
    }
}
