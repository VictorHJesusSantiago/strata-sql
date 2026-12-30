using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Exporters
{
    public sealed record ErdColumn(
        string Name,
        string DataType,
        bool IsPrimaryKey = false,
        bool IsForeignKey = false,
        bool IsNullable = true,
        bool IsUnique = false);

    public sealed record ErdTable(
        string Name,
        string? Schema,
        IReadOnlyList<ErdColumn> Columns);

    public sealed record ErdRelationship(
        string FromTable,
        string FromColumn,
        string ToTable,
        string ToColumn,
        string Cardinality = "N:1",
        bool IsIdentifying = false,
        string? Label = null);

    public sealed record ErdDotOptions(
        string GraphName = "SchemaERD",
        string RankDirection = "LR",
        bool ShowDataTypes = true,
        bool GroupBySchema = true,
        bool HighlightOrphanTables = true,
        string FontName = "Helvetica");

    public sealed class SchemaErdDotGenerator
    {
        private static readonly HashSet<string> ValidDirections = new(StringComparer.OrdinalIgnoreCase)
        {
            "LR", "RL", "TB", "BT"
        };

        private static readonly HashSet<string> ValidCardinalities = new(StringComparer.OrdinalIgnoreCase)
        {
            "1:1", "1:N", "N:1", "N:M"
        };

        public string Generate(
            IReadOnlyList<ErdTable> tables,
            IReadOnlyList<ErdRelationship> relationships,
            ErdDotOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(tables);
            ArgumentNullException.ThrowIfNull(relationships);

            var opts = options ?? new ErdDotOptions();
            ValidateOptions(opts);

            var tableLookup = BuildAndValidateTableLookup(tables);
            ValidateRelationships(relationships, tableLookup);

            var orphans = opts.HighlightOrphanTables
                ? FindOrphanTables(tables, relationships)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            sb.Append("digraph ").Append(EscapeDotId(opts.GraphName)).AppendLine(" {");
            sb.Append("    graph [rankdir=").Append(opts.RankDirection.ToUpperInvariant())
              .Append(", fontname=\"").Append(opts.FontName).AppendLine("\", splines=ortho];");
            sb.Append("    node [shape=plaintext, fontname=\"").Append(opts.FontName).AppendLine("\"];");
            sb.Append("    edge [fontname=\"").Append(opts.FontName).AppendLine("\", fontsize=10];");
            sb.AppendLine();

            if (opts.GroupBySchema)
            {
                var groups = tables
                    .GroupBy(t => string.IsNullOrWhiteSpace(t.Schema) ? "default" : t.Schema.Trim(), StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

                var clusterIndex = 0;
                foreach (var group in groups)
                {
                    sb.Append("    subgraph cluster_").Append(clusterIndex).AppendLine(" {");
                    sb.Append("        label=\"").Append(EscapeDotString(group.Key)).AppendLine("\";");
                    sb.AppendLine("        style=rounded; color=\"#90a4ae\";");

                    foreach (var table in group.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var key = GetTableKey(table);
                        RenderTableNode(sb, table, opts, orphans.Contains(key), indent: "        ");
                    }

                    sb.AppendLine("    }");
                    clusterIndex++;
                }
            }
            else
            {
                foreach (var table in tables.OrderBy(t => GetTableKey(t), StringComparer.OrdinalIgnoreCase))
                {
                    RenderTableNode(sb, table, opts, orphans.Contains(GetTableKey(table)), indent: "    ");
                }
            }

            if (relationships.Count > 0)
            {
                sb.AppendLine();
                foreach (var rel in relationships)
                {
                    RenderRelationship(sb, rel, tableLookup);
                }
            }

            sb.Append('}');
            return sb.ToString();
        }

        public HashSet<string> FindOrphanTables(
            IReadOnlyList<ErdTable> tables,
            IReadOnlyList<ErdRelationship> relationships)
        {
            ArgumentNullException.ThrowIfNull(tables);
            ArgumentNullException.ThrowIfNull(relationships);

            var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rel in relationships)
            {
                connected.Add(rel.FromTable.Trim());
                connected.Add(rel.ToTable.Trim());
            }

            var orphans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
            {
                var key = GetTableKey(table);
                if (!connected.Contains(key) && !connected.Contains(table.Name.Trim()))
                {
                    orphans.Add(key);
                }
            }

            return orphans;
        }

        public static string EscapeHtml(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value
                .Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal)
                .Replace("\"", "&quot;", StringComparison.Ordinal);
        }

        public static string EscapeDotId(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                throw new ArgumentException("Identifier cannot be null or whitespace.", nameof(identifier));
            }

            return $"\"{EscapeDotString(identifier.Trim())}\"";
        }

        private static void ValidateOptions(ErdDotOptions opts)
        {
            if (string.IsNullOrWhiteSpace(opts.GraphName))
            {
                throw new ArgumentException("GraphName cannot be null or whitespace.", nameof(opts));
            }

            if (string.IsNullOrWhiteSpace(opts.RankDirection) || !ValidDirections.Contains(opts.RankDirection))
            {
                throw new ArgumentException(
                    $"Invalid RankDirection '{opts.RankDirection}'. Expected one of: LR, RL, TB, BT.",
                    nameof(opts));
            }

            if (string.IsNullOrWhiteSpace(opts.FontName))
            {
                throw new ArgumentException("FontName cannot be null or whitespace.", nameof(opts));
            }
        }

        private static Dictionary<string, ErdTable> BuildAndValidateTableLookup(IReadOnlyList<ErdTable> tables)
        {
            if (tables.Count == 0)
            {
                throw new ArgumentException("At least one table is required to generate an ERD.", nameof(tables));
            }

            var lookup = new Dictionary<string, ErdTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
            {
                ArgumentNullException.ThrowIfNull(table);
                if (string.IsNullOrWhiteSpace(table.Name))
                {
                    throw new ArgumentException("Table name cannot be empty.");
                }

                var key = GetTableKey(table);
                if (!lookup.TryAdd(key, table))
                {
                    throw new InvalidOperationException($"Duplicate table definition '{key}'.");
                }

                var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var col in table.Columns)
                {
                    ArgumentNullException.ThrowIfNull(col);
                    if (string.IsNullOrWhiteSpace(col.Name))
                    {
                        throw new ArgumentException($"Column name in table '{key}' cannot be empty.");
                    }

                    if (!colNames.Add(col.Name.Trim()))
                    {
                        throw new InvalidOperationException($"Duplicate column '{col.Name}' in table '{key}'.");
                    }
                }
            }

            return lookup;
        }

        private static void ValidateRelationships(
            IReadOnlyList<ErdRelationship> relationships,
            Dictionary<string, ErdTable> lookup)
        {
            foreach (var rel in relationships)
            {
                ArgumentNullException.ThrowIfNull(rel);
                if (!ValidCardinalities.Contains(rel.Cardinality))
                {
                    throw new ArgumentException(
                        $"Invalid relationship cardinality '{rel.Cardinality}'. Expected one of: 1:1, 1:N, N:1, N:M.");
                }

                var fromTable = ResolveTable(rel.FromTable, lookup);
                var toTable = ResolveTable(rel.ToTable, lookup);

                if (!fromTable.Columns.Any(c => string.Equals(c.Name, rel.FromColumn, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Relationship source column '{rel.FromTable}.{rel.FromColumn}' does not exist.");
                }

                if (!toTable.Columns.Any(c => string.Equals(c.Name, rel.ToColumn, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Relationship target column '{rel.ToTable}.{rel.ToColumn}' does not exist.");
                }
            }
        }

        private static ErdTable ResolveTable(string name, Dictionary<string, ErdTable> lookup)
        {
            if (lookup.TryGetValue(name.Trim(), out var exact))
            {
                return exact;
            }

            var byShortName = lookup.Values
                .Where(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (byShortName.Count == 1)
            {
                return byShortName[0];
            }

            throw new InvalidOperationException($"Relationship references unknown or ambiguous table '{name}'.");
        }

        private static void RenderTableNode(
            StringBuilder sb,
            ErdTable table,
            ErdDotOptions opts,
            bool isOrphan,
            string indent)
        {
            var tableKey = GetTableKey(table);
            var headerBg = isOrphan ? "#fff3e0" : "#1565c0";
            var headerFg = isOrphan ? "#e65100" : "#ffffff";

            sb.Append(indent).Append(EscapeDotId(tableKey)).AppendLine(" [label=<");
            sb.Append(indent).AppendLine("    <TABLE BORDER=\"1\" CELLBORDER=\"0\" CELLSPACING=\"0\" CELLPADDING=\"4\">");
            sb.Append(indent).Append("        <TR><TD COLSPAN=\"3\" BGCOLOR=\"").Append(headerBg)
              .Append("\"><FONT COLOR=\"").Append(headerFg).Append("\"><B>")
              .Append(EscapeHtml(tableKey)).AppendLine("</B></FONT></TD></TR>");

            foreach (var col in table.Columns)
            {
                var badges = BuildBadges(col);
                var nullableMark = col.IsNullable ? "?" : string.Empty;
                var port = EscapeHtml(col.Name);

                sb.Append(indent).Append("        <TR>")
                  .Append("<TD ALIGN=\"LEFT\"><B>").Append(EscapeHtml(badges)).Append("</B></TD>")
                  .Append("<TD ALIGN=\"LEFT\" PORT=\"").Append(port).Append("\">").Append(EscapeHtml(col.Name)).Append("</TD>");

                if (opts.ShowDataTypes)
                {
                    sb.Append("<TD ALIGN=\"RIGHT\"><FONT COLOR=\"#546e7a\">")
                      .Append(EscapeHtml(col.DataType)).Append(nullableMark).Append("</FONT></TD>");
                }
                else
                {
                    sb.Append("<TD></TD>");
                }

                sb.AppendLine("</TR>");
            }

            sb.Append(indent).AppendLine("    </TABLE>");
            sb.Append(indent).AppendLine(">];");
        }

        private static void RenderRelationship(
            StringBuilder sb,
            ErdRelationship rel,
            Dictionary<string, ErdTable> lookup)
        {
            var fromKey = GetTableKey(ResolveTable(rel.FromTable, lookup));
            var toKey = GetTableKey(ResolveTable(rel.ToTable, lookup));
            var (arrowTail, arrowHead) = GetArrows(rel.Cardinality);
            var style = rel.IsIdentifying ? "solid" : "dashed";
            var label = string.IsNullOrWhiteSpace(rel.Label) ? rel.Cardinality : $"{rel.Label} ({rel.Cardinality})";

            sb.Append("    ")
              .Append(EscapeDotId(fromKey)).Append(':').Append(EscapeDotId(rel.FromColumn))
              .Append(" -> ")
              .Append(EscapeDotId(toKey)).Append(':').Append(EscapeDotId(rel.ToColumn))
              .Append(" [dir=both, arrowtail=").Append(arrowTail)
              .Append(", arrowhead=").Append(arrowHead)
              .Append(", style=").Append(style)
              .Append(", label=\"").Append(EscapeDotString(label)).AppendLine("\"];");
        }

        private static (string Tail, string Head) GetArrows(string cardinality) => cardinality.ToUpperInvariant() switch
        {
            "1:1" => ("tee", "tee"),
            "1:N" => ("tee", "crow"),
            "N:1" => ("crow", "tee"),
            "N:M" => ("crow", "crow"),
            _ => ("none", "normal")
        };

        private static string BuildBadges(ErdColumn col)
        {
            var parts = new List<string>(3);
            if (col.IsPrimaryKey) parts.Add("PK");
            if (col.IsForeignKey) parts.Add("FK");
            if (col.IsUnique && !col.IsPrimaryKey) parts.Add("UQ");
            return string.Join(",", parts);
        }

        private static string GetTableKey(ErdTable table)
        {
            return string.IsNullOrWhiteSpace(table.Schema)
                ? table.Name.Trim()
                : $"{table.Schema.Trim()}.{table.Name.Trim()}";
        }

        private static string EscapeDotString(string value)
        {
            return value
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);
        }
    }
}
