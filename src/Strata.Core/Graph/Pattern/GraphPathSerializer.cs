using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Graph.Pattern;

public sealed class GraphPathSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public string ToJson(MatchedPath path)
    {
        ValidatePath(path);
        var dto = new PathDto(
            path.NodeIds.ToArray(),
            path.Edges.Select(e => new EdgeDto(
                e.EdgeId,
                e.SourceId,
                e.TargetId,
                e.Label,
                e.Properties?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal))).ToArray());

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public MatchedPath FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new FormatException("JSON path payload cannot be empty.");
        }

        PathDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<PathDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid JSON path payload: {ex.Message}", ex);
        }

        if (dto is null || dto.Nodes is null || dto.Edges is null)
        {
            throw new FormatException("JSON path payload is missing required 'nodes' or 'edges' fields.");
        }

        var edges = dto.Edges
            .Select(e => new IndexedEdge(
                e.EdgeId ?? throw new FormatException("Edge is missing edgeId."),
                e.SourceId ?? throw new FormatException("Edge is missing sourceId."),
                e.TargetId ?? throw new FormatException("Edge is missing targetId."),
                e.Label ?? throw new FormatException("Edge is missing label."),
                e.Properties))
            .ToArray();

        var path = new MatchedPath(dto.Nodes, edges);
        ValidatePath(path);
        return path;
    }

    public string ToWireFormat(MatchedPath path)
    {
        ValidatePath(path);
        var parts = new List<string>(path.NodeIds.Count + path.Edges.Count)
        {
            $"N:{EscapeToken(path.NodeIds[0])}"
        };

        for (var i = 0; i < path.Edges.Count; i++)
        {
            var e = path.Edges[i];
            parts.Add($"E:{EscapeToken(e.EdgeId)}:{EscapeToken(e.SourceId)}:{EscapeToken(e.TargetId)}:{EscapeToken(e.Label)}");
            parts.Add($"N:{EscapeToken(path.NodeIds[i + 1])}");
        }

        return string.Join('|', parts);
    }

    public MatchedPath FromWireFormat(string wire)
    {
        if (string.IsNullOrWhiteSpace(wire))
        {
            throw new FormatException("Wire path payload cannot be empty.");
        }

        var segments = SplitUnescaped(wire, '|');
        if (segments.Count == 0 || segments.Count % 2 == 0)
        {
            throw new FormatException("Wire path payload must alternate between nodes and edges.");
        }

        var nodes = new List<string>();
        var edges = new List<IndexedEdge>();

        for (var i = 0; i < segments.Count; i++)
        {
            var fields = SplitUnescaped(segments[i], ':');
            if (i % 2 == 0)
            {
                if (fields.Count != 2 || !string.Equals(fields[0], "N", StringComparison.Ordinal))
                {
                    throw new FormatException($"Invalid node token at segment {i}.");
                }

                nodes.Add(UnescapeToken(fields[1]));
            }
            else
            {
                if (fields.Count != 5 || !string.Equals(fields[0], "E", StringComparison.Ordinal))
                {
                    throw new FormatException($"Invalid edge token at segment {i}.");
                }

                edges.Add(new IndexedEdge(
                    UnescapeToken(fields[1]),
                    UnescapeToken(fields[2]),
                    UnescapeToken(fields[3]),
                    UnescapeToken(fields[4])));
            }
        }

        var path = new MatchedPath(nodes, edges);
        ValidatePath(path);
        return path;
    }

    public string ToCypherNotation(MatchedPath path)
    {
        ValidatePath(path);
        var sb = new StringBuilder();
        sb.Append('(').Append(path.NodeIds[0]).Append(')');

        for (var i = 0; i < path.Edges.Count; i++)
        {
            var edge = path.Edges[i];
            sb.Append($"-[:{edge.Label} {{id:\"{edge.EdgeId}\"}}]->");
            sb.Append('(').Append(path.NodeIds[i + 1]).Append(')');
        }

        return sb.ToString();
    }

    public string FormatSummary(IReadOnlyList<MatchedPath> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return "Paths: 0";
        }

        var minHops = paths.Min(p => p.HopCount);
        var maxHops = paths.Max(p => p.HopCount);
        var avgHops = paths.Average(p => p.HopCount);
        return $"Paths: {paths.Count}, MinHops: {minHops}, MaxHops: {maxHops}, AvgHops: {avgHops:F2}";
    }

    private static void ValidatePath(MatchedPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.NodeIds.Count == 0)
        {
            throw new FormatException("Path must contain at least one node.");
        }

        if (path.NodeIds.Count != path.Edges.Count + 1)
        {
            throw new FormatException("Path node count must equal edge count + 1.");
        }
    }

    private static string EscapeToken(string token)
    {
        return token
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal);
    }

    private static string UnescapeToken(string token)
    {
        var sb = new StringBuilder(token.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] == '\\' && i + 1 < token.Length)
            {
                i++;
                sb.Append(token[i]);
            }
            else if (token[i] == '\\')
            {
                throw new FormatException("Dangling escape character in wire path token.");
            }
            else
            {
                sb.Append(token[i]);
            }
        }

        return sb.ToString();
    }

    private static List<string> SplitUnescaped(string input, char delimiter)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var escaped = false;

        foreach (var ch in input)
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
            }
            else if (ch == '\\')
            {
                current.Append(ch);
                escaped = true;
            }
            else if (ch == delimiter)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        if (escaped)
        {
            throw new FormatException("Unexpected trailing escape character in wire path.");
        }

        parts.Add(current.ToString());
        return parts;
    }

    private sealed record PathDto(string[] Nodes, EdgeDto[] Edges);

    private sealed record EdgeDto(
        string? EdgeId,
        string? SourceId,
        string? TargetId,
        string? Label,
        Dictionary<string, string>? Properties);
}
