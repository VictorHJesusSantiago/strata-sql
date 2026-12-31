using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Core.Graph.Pattern;

public enum RelationshipDirection
{
    Outgoing,
    Incoming,
    Undirected
}

public sealed record PatternNode(string Alias, string? Label);

public sealed record PatternRelationship(
    string? Alias,
    string? Label,
    RelationshipDirection Direction,
    int MinHops = 1,
    int MaxHops = 1);

public sealed record PropertyPredicate(string Alias, string Property, string Operator, string Value);

public sealed record ParsedMatchQuery(
    IReadOnlyList<PatternNode> Nodes,
    IReadOnlyList<PatternRelationship> Relationships,
    IReadOnlyList<PropertyPredicate> Predicates,
    IReadOnlyList<string> ReturnAliases);

public sealed class CypherMatchTranslatorLite
{
    private static readonly Regex ClauseRegex = new(
        @"^\s*MATCH\s+(?<pattern>.+?)(?:\s+WHERE\s+(?<where>.+?))?(?:\s+RETURN\s+(?<return>.+?))?\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NodeRegex = new(
        @"^\s*(?<alias>[A-Za-z_][A-Za-z0-9_]*)?(?:\s*:\s*(?<label>[A-Za-z_][A-Za-z0-9_]*))?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex RelBodyRegex = new(
        @"^\s*(?<alias>[A-Za-z_][A-Za-z0-9_]*)?(?:\s*:\s*(?<label>[A-Za-z_][A-Za-z0-9_]*))?(?:\s*\*\s*(?<min>\d+)?(?:\.\.(?<max>\d+))?)?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex PredicateRegex = new(
        @"^\s*(?<alias>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>[A-Za-z_][A-Za-z0-9_]*)\s*(?<op>=|<>|!=|<=|>=|<|>)\s*(?<val>'[^']*'|\d+(?:\.\d+)?)\s*$",
        RegexOptions.Compiled);

    public ParsedMatchQuery Parse(string cypher)
    {
        if (string.IsNullOrWhiteSpace(cypher))
        {
            throw new FormatException("Cypher query cannot be empty.");
        }

        var match = ClauseRegex.Match(cypher);
        if (!match.Success)
        {
            throw new FormatException("Query must start with a valid MATCH clause.");
        }

        var patternText = match.Groups["pattern"].Value.Trim();
        var (nodes, relationships) = ParsePatternChain(patternText);

        var predicates = new List<PropertyPredicate>();
        if (match.Groups["where"].Success)
        {
            predicates.AddRange(ParsePredicates(match.Groups["where"].Value));
        }

        var returnAliases = new List<string>();
        if (match.Groups["return"].Success)
        {
            returnAliases.AddRange(ParseReturnAliases(match.Groups["return"].Value));
        }

        return new ParsedMatchQuery(nodes, relationships, predicates, returnAliases);
    }

    public string ToSqlQuery(
        ParsedMatchQuery query,
        string nodeTable = "graph_nodes",
        string edgeTable = "graph_edges")
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Nodes.Count == 0)
        {
            throw new ArgumentException("Query must contain at least one pattern node.", nameof(query));
        }

        var hasVarLength = query.Relationships.Any(r => r.MinHops != 1 || r.MaxHops != 1);
        if (hasVarLength)
        {
            if (query.Relationships.Count != 1 || query.Nodes.Count != 2)
            {
                throw new NotSupportedException("Variable-length SQL translation supports a single relationship pattern.");
            }

            return BuildRecursiveSql(query, nodeTable, edgeTable);
        }

        var sb = new StringBuilder();
        var projections = query.ReturnAliases.Count > 0
            ? string.Join(", ", query.ReturnAliases.Select(a => $"{a}.id AS {a}_id"))
            : string.Join(", ", query.Nodes.Select(n => $"{n.Alias}.id AS {n.Alias}_id"));

        sb.Append("SELECT ").Append(projections).Append(' ');
        sb.Append("FROM ").Append(nodeTable).Append(" AS ").Append(query.Nodes[0].Alias);

        for (var i = 0; i < query.Relationships.Count; i++)
        {
            var rel = query.Relationships[i];
            var left = query.Nodes[i];
            var right = query.Nodes[i + 1];
            var edgeAlias = rel.Alias ?? $"e{i}";

            sb.Append(" INNER JOIN ").Append(edgeTable).Append(" AS ").Append(edgeAlias).Append(" ON ");
            sb.Append(rel.Direction switch
            {
                RelationshipDirection.Outgoing => $"{edgeAlias}.source_id = {left.Alias}.id",
                RelationshipDirection.Incoming => $"{edgeAlias}.target_id = {left.Alias}.id",
                _ => $"({edgeAlias}.source_id = {left.Alias}.id OR {edgeAlias}.target_id = {left.Alias}.id)"
            });

            if (rel.Label is not null)
            {
                sb.Append($" AND {edgeAlias}.label = '{EscapeSql(rel.Label)}'");
            }

            sb.Append(" INNER JOIN ").Append(nodeTable).Append(" AS ").Append(right.Alias).Append(" ON ");
            sb.Append(rel.Direction switch
            {
                RelationshipDirection.Outgoing => $"{right.Alias}.id = {edgeAlias}.target_id",
                RelationshipDirection.Incoming => $"{right.Alias}.id = {edgeAlias}.source_id",
                _ => $"{right.Alias}.id = CASE WHEN {edgeAlias}.source_id = {left.Alias}.id THEN {edgeAlias}.target_id ELSE {edgeAlias}.source_id END"
            });
        }

        var conditions = BuildWhereConditions(query);
        if (conditions.Count > 0)
        {
            sb.Append(" WHERE ").Append(string.Join(" AND ", conditions));
        }

        return sb.Append(';').ToString();
    }

    private static string BuildRecursiveSql(ParsedMatchQuery query, string nodeTable, string edgeTable)
    {
        var start = query.Nodes[0];
        var end = query.Nodes[1];
        var rel = query.Relationships[0];
        var edgeLabelFilter = rel.Label is null ? string.Empty : $" AND e.label = '{EscapeSql(rel.Label)}'";
        var stepJoin = rel.Direction switch
        {
            RelationshipDirection.Outgoing => "e.source_id = p.end_id",
            RelationshipDirection.Incoming => "e.target_id = p.end_id",
            _ => "(e.source_id = p.end_id OR e.target_id = p.end_id)"
        };
        var nextNode = rel.Direction switch
        {
            RelationshipDirection.Outgoing => "e.target_id",
            RelationshipDirection.Incoming => "e.source_id",
            _ => "CASE WHEN e.source_id = p.end_id THEN e.target_id ELSE e.source_id END"
        };

        var sb = new StringBuilder();
        sb.Append("WITH RECURSIVE path_cte AS (");
        sb.Append($"SELECT {start.Alias}.id AS start_id, {start.Alias}.id AS end_id, 0 AS depth FROM {nodeTable} AS {start.Alias}");
        if (start.Label is not null)
        {
            sb.Append($" WHERE {start.Alias}.label = '{EscapeSql(start.Label)}'");
        }

        sb.Append($" UNION ALL SELECT p.start_id, {nextNode} AS end_id, p.depth + 1 ");
        sb.Append($"FROM path_cte p INNER JOIN {edgeTable} e ON {stepJoin}{edgeLabelFilter} ");
        sb.Append($"WHERE p.depth < {rel.MaxHops}) ");
        sb.Append($"SELECT p.start_id AS {start.Alias}_id, p.end_id AS {end.Alias}_id, p.depth ");
        sb.Append($"FROM path_cte p INNER JOIN {nodeTable} AS {end.Alias} ON {end.Alias}.id = p.end_id ");
        sb.Append($"WHERE p.depth >= {rel.MinHops}");
        if (end.Label is not null)
        {
            sb.Append($" AND {end.Alias}.label = '{EscapeSql(end.Label)}'");
        }

        foreach (var pred in query.Predicates)
        {
            var col = string.Equals(pred.Alias, start.Alias, StringComparison.Ordinal) ? "p.start_id" : $"{pred.Alias}.{pred.Property}";
            sb.Append($" AND {col} {pred.Operator} {FormatSqlLiteral(pred.Value)}");
        }

        return sb.Append(';').ToString();
    }

    private static (List<PatternNode> Nodes, List<PatternRelationship> Rels) ParsePatternChain(string patternText)
    {
        var nodes = new List<PatternNode>();
        var rels = new List<PatternRelationship>();
        var pos = 0;

        while (pos < patternText.Length)
        {
            SkipSpaces(patternText, ref pos);
            if (pos >= patternText.Length || patternText[pos] != '(')
            {
                throw new FormatException($"Expected '(' at position {pos} in MATCH pattern.");
            }

            var closeParen = patternText.IndexOf(')', pos + 1);
            if (closeParen < 0)
            {
                throw new FormatException("Unbalanced parenthesis in MATCH pattern.");
            }

            var nodeContent = patternText.Substring(pos + 1, closeParen - pos - 1);
            nodes.Add(ParseNode(nodeContent, nodes.Count));
            pos = closeParen + 1;
            SkipSpaces(patternText, ref pos);
            if (pos >= patternText.Length)
            {
                break;
            }

            var incoming = false;
            if (patternText[pos] == '<')
            {
                incoming = true;
                pos++;
            }

            if (pos >= patternText.Length || patternText[pos] != '-')
            {
                throw new FormatException($"Expected '-' at position {pos} in relationship pattern.");
            }

            pos++;
            string? relBody = null;
            if (pos < patternText.Length && patternText[pos] == '[')
            {
                var closeBracket = patternText.IndexOf(']', pos + 1);
                if (closeBracket < 0)
                {
                    throw new FormatException("Unbalanced bracket in relationship pattern.");
                }

                relBody = patternText.Substring(pos + 1, closeBracket - pos - 1);
                pos = closeBracket + 1;
            }

            if (pos >= patternText.Length || patternText[pos] != '-')
            {
                throw new FormatException($"Expected closing '-' at position {pos} in relationship pattern.");
            }

            pos++;
            var outgoing = false;
            if (pos < patternText.Length && patternText[pos] == '>')
            {
                outgoing = true;
                pos++;
            }

            if (incoming && outgoing)
            {
                throw new FormatException("Bidirectional arrows '<-[...]->' are not supported.");
            }

            var direction = incoming
                ? RelationshipDirection.Incoming
                : outgoing ? RelationshipDirection.Outgoing : RelationshipDirection.Undirected;

            rels.Add(ParseRelationship(relBody, direction));
        }

        if (nodes.Count != rels.Count + 1)
        {
            throw new FormatException("MATCH pattern must end with a node.");
        }

        return (nodes, rels);
    }

    private static PatternNode ParseNode(string content, int index)
    {
        var m = NodeRegex.Match(content);
        if (!m.Success)
        {
            throw new FormatException($"Invalid node pattern '({content})'.");
        }

        var alias = m.Groups["alias"].Success ? m.Groups["alias"].Value : $"n{index}";
        var label = m.Groups["label"].Success ? m.Groups["label"].Value : null;
        return new PatternNode(alias, label);
    }

    private static PatternRelationship ParseRelationship(string? body, RelationshipDirection direction)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new PatternRelationship(null, null, direction);
        }

        var m = RelBodyRegex.Match(body);
        if (!m.Success)
        {
            throw new FormatException($"Invalid relationship pattern '[{body}]'.");
        }

        var minHops = 1;
        var maxHops = 1;
        if (body.Contains('*', StringComparison.Ordinal))
        {
            minHops = m.Groups["min"].Success ? int.Parse(m.Groups["min"].Value) : 1;
            maxHops = m.Groups["max"].Success ? int.Parse(m.Groups["max"].Value) : minHops;
            if (minHops < 0 || maxHops < minHops)
            {
                throw new FormatException($"Invalid hop bounds in relationship pattern '[{body}]'.");
            }
        }

        var alias = m.Groups["alias"].Success ? m.Groups["alias"].Value : null;
        var label = m.Groups["label"].Success ? m.Groups["label"].Value : null;
        return new PatternRelationship(alias, label, direction, minHops, maxHops);
    }

    private static IEnumerable<PropertyPredicate> ParsePredicates(string whereClause)
    {
        var parts = whereClause.Split(new[] { " AND ", " and " }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var m = PredicateRegex.Match(part);
            if (!m.Success)
            {
                throw new FormatException($"Invalid WHERE predicate '{part.Trim()}'.");
            }

            var rawValue = m.Groups["val"].Value;
            var cleaned = rawValue.StartsWith('\'') && rawValue.EndsWith('\'')
                ? rawValue.Substring(1, rawValue.Length - 2)
                : rawValue;

            yield return new PropertyPredicate(
                m.Groups["alias"].Value,
                m.Groups["prop"].Value,
                m.Groups["op"].Value,
                cleaned);
        }
    }

    private static IEnumerable<string> ParseReturnAliases(string returnClause)
    {
        foreach (var token in returnClause.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim();
            if (!Regex.IsMatch(trimmed, @"^[A-Za-z_][A-Za-z0-9_]*$"))
            {
                throw new FormatException($"Invalid RETURN alias '{trimmed}'.");
            }

            yield return trimmed;
        }
    }

    private static List<string> BuildWhereConditions(ParsedMatchQuery query)
    {
        var conditions = new List<string>();
        foreach (var node in query.Nodes)
        {
            if (node.Label is not null)
            {
                conditions.Add($"{node.Alias}.label = '{EscapeSql(node.Label)}'");
            }
        }

        foreach (var pred in query.Predicates)
        {
            conditions.Add($"{pred.Alias}.{pred.Property} {pred.Operator} {FormatSqlLiteral(pred.Value)}");
        }

        return conditions;
    }

    private static string FormatSqlLiteral(string value)
    {
        return double.TryParse(value, out _) ? value : $"'{EscapeSql(value)}'";
    }

    private static string EscapeSql(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static void SkipSpaces(string text, ref int pos)
    {
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
        {
            pos++;
        }
    }
}
