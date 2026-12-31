using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Graph.Model;

public sealed record AdaptedVertex(
    long InternalId,
    string Label,
    string Key,
    IReadOnlyDictionary<string, object?> Properties);

public sealed record AdaptedEdge(
    long EdgeId,
    string Label,
    long SourceInternalId,
    long TargetInternalId,
    string SourceKey,
    string TargetKey,
    double Weight,
    bool IsDirected,
    IReadOnlyDictionary<string, object?> Properties);

public sealed record TableAdaptationResult(
    int AcceptedCount,
    int SkippedCount,
    IReadOnlyList<string> Diagnostics);

public sealed class VertexEdgeTableAdapter
{
    private readonly PropertyGraphSchema _schema;
    private readonly Dictionary<string, long> _vertexIdByCompositeKey = new(StringComparer.Ordinal);
    private readonly List<AdaptedVertex> _vertices = new();
    private readonly List<AdaptedEdge> _edges = new();
    private readonly Dictionary<string, int> _edgeLabelIds = new(StringComparer.OrdinalIgnoreCase);
    private long _nextVertexId = 1;
    private long _nextEdgeId = 1;

    public VertexEdgeTableAdapter(PropertyGraphSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        _schema = schema;
    }

    public IReadOnlyList<AdaptedVertex> Vertices => _vertices;
    public IReadOnlyList<AdaptedEdge> Edges => _edges;

    public bool TryResolveVertexId(string label, object? keyValue, out long internalId)
    {
        if (keyValue is null)
        {
            internalId = -1;
            return false;
        }
        return _vertexIdByCompositeKey.TryGetValue(BuildCompositeKey(label, NormalizeKey(keyValue)), out internalId);
    }

    public TableAdaptationResult AdaptVertexRows(
        string vertexLabel,
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        bool skipInvalid = false)
    {
        ArgumentNullException.ThrowIfNull(rows);
        VertexTableSchema tableSchema = _schema.GetVertexTable(vertexLabel);
        int accepted = 0;
        int skipped = 0;
        var diagnostics = new List<string>();

        foreach (IReadOnlyDictionary<string, object?> row in rows)
        {
            if (!TryGetColumnValue(row, tableSchema.KeyColumn, out object? rawKey) || rawKey is null)
            {
                HandleIssue(skipInvalid, $"Missing key column '{tableSchema.KeyColumn}' on vertex '{tableSchema.Label}'.", diagnostics, ref skipped);
                continue;
            }

            string normalizedKey = NormalizeKey(rawKey);
            string compositeKey = BuildCompositeKey(tableSchema.Label, normalizedKey);
            if (_vertexIdByCompositeKey.ContainsKey(compositeKey))
            {
                HandleIssue(skipInvalid, $"Duplicate vertex key '{normalizedKey}' for label '{tableSchema.Label}'.", diagnostics, ref skipped);
                continue;
            }

            var props = ExtractProperties(row, tableSchema.Properties, tableSchema.Label, isEdge: false, out string? propError);
            if (propError is not null)
            {
                HandleIssue(skipInvalid, propError, diagnostics, ref skipped);
                continue;
            }

            long id = _nextVertexId++;
            _vertexIdByCompositeKey[compositeKey] = id;
            _vertices.Add(new AdaptedVertex(id, tableSchema.Label, normalizedKey, props));
            accepted++;
        }

        return new TableAdaptationResult(accepted, skipped, diagnostics);
    }

    public TableAdaptationResult AdaptEdgeRows(
        string edgeLabel,
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        bool skipDangling = false,
        bool skipInvalid = false)
    {
        ArgumentNullException.ThrowIfNull(rows);
        EdgeTableSchema edgeSchema = _schema.GetEdgeTable(edgeLabel);
        int accepted = 0;
        int skipped = 0;
        var diagnostics = new List<string>();

        foreach (IReadOnlyDictionary<string, object?> row in rows)
        {
            if (!TryGetColumnValue(row, edgeSchema.SourceKeyColumn, out object? rawSrc) || rawSrc is null ||
                !TryGetColumnValue(row, edgeSchema.TargetKeyColumn, out object? rawDst) || rawDst is null)
            {
                HandleIssue(skipInvalid, $"Missing endpoint key column on edge '{edgeSchema.Label}'.", diagnostics, ref skipped);
                continue;
            }

            string srcKey = NormalizeKey(rawSrc);
            string dstKey = NormalizeKey(rawDst);
            if (!_vertexIdByCompositeKey.TryGetValue(BuildCompositeKey(edgeSchema.SourceVertexLabel, srcKey), out long srcId) ||
                !_vertexIdByCompositeKey.TryGetValue(BuildCompositeKey(edgeSchema.TargetVertexLabel, dstKey), out long dstId))
            {
                HandleIssue(skipDangling, $"Dangling edge '{edgeSchema.Label}' from '{srcKey}' to '{dstKey}'.", diagnostics, ref skipped);
                continue;
            }

            var props = ExtractProperties(row, edgeSchema.Properties, edgeSchema.Label, isEdge: true, out string? propError);
            if (propError is not null)
            {
                HandleIssue(skipInvalid, propError, diagnostics, ref skipped);
                continue;
            }

            double weight = 1.0;
            if (edgeSchema.WeightProperty is not null)
            {
                if (!props.TryGetValue(edgeSchema.WeightProperty, out object? rawWeight) || rawWeight is null ||
                    !TryConvertToDouble(rawWeight, out weight) || !double.IsFinite(weight))
                {
                    HandleIssue(skipInvalid, $"Invalid weight value for property '{edgeSchema.WeightProperty}' on edge '{edgeSchema.Label}'.", diagnostics, ref skipped);
                    continue;
                }
            }

            long edgeId = _nextEdgeId++;
            if (edgeSchema.EdgeIdColumn is not null &&
                TryGetColumnValue(row, edgeSchema.EdgeIdColumn, out object? rawEdgeId) &&
                rawEdgeId is not null)
            {
                edgeId = Convert.ToInt64(rawEdgeId, CultureInfo.InvariantCulture);
            }

            _edges.Add(new AdaptedEdge(edgeId, edgeSchema.Label, srcId, dstId, srcKey, dstKey, weight, edgeSchema.IsDirected, props));
            accepted++;
        }

        return new TableAdaptationResult(accepted, skipped, diagnostics);
    }

    public CsrGraph BuildCsr(bool sortNeighbors = true, bool allowParallelEdges = true, bool allowSelfLoops = true)
    {
        var builder = new AdjacencyCsrBuilder
        {
            SortNeighborsByVertexIndex = sortNeighbors,
            AllowParallelEdges = allowParallelEdges,
            AllowSelfLoops = allowSelfLoops,
            AutoRegisterVertices = false
        };

        foreach (AdaptedVertex vertex in _vertices)
            builder.AddVertex(vertex.InternalId);

        foreach (AdaptedEdge edge in _edges)
        {
            if (!_edgeLabelIds.TryGetValue(edge.Label, out int labelId))
            {
                labelId = _edgeLabelIds.Count;
                _edgeLabelIds[edge.Label] = labelId;
            }
            builder.AddEdge(edge.SourceInternalId, edge.TargetInternalId, edge.EdgeId, edge.Weight, labelId, bidirectional: !edge.IsDirected);
        }

        return builder.Build();
    }

    private Dictionary<string, object?> ExtractProperties(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyDictionary<string, PropertyDefinition> definitions,
        string label,
        bool isEdge,
        out string? error)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyDefinition def in definitions.Values)
        {
            TryGetColumnValue(row, def.Name, out object? val);
            val ??= def.DefaultValue;
            if (!_schema.ValidatePropertyValue(label, isEdge, def.Name, val))
            {
                error = $"Invalid value for property '{def.Name}' on '{label}'.";
                return result;
            }
            result[def.Name] = val;
        }
        error = null;
        return result;
    }

    private static bool TryGetColumnValue(IReadOnlyDictionary<string, object?> row, string columnName, out object? value)
    {
        if (row.TryGetValue(columnName, out value))
            return true;
        foreach (KeyValuePair<string, object?> entry in row)
        {
            if (string.Equals(entry.Key, columnName, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static void HandleIssue(bool shouldSkip, string message, List<string> diagnostics, ref int skipped)
    {
        if (!shouldSkip)
            throw new InvalidOperationException(message);
        skipped++;
        diagnostics.Add(message);
    }

    private static string BuildCompositeKey(string label, string normalizedKey) =>
        string.Concat(label.ToUpperInvariant(), "::", normalizedKey);

    private static string NormalizeKey(object keyValue) =>
        Convert.ToString(keyValue, CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool TryConvertToDouble(object value, out double result)
    {
        switch (value)
        {
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            default:
                return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        }
    }
}
