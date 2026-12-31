using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Graph.Model;

public enum PropertyValueKind
{
    Int64,
    Double,
    String,
    Boolean,
    Timestamp
}

public sealed record PropertyDefinition(
    string Name,
    PropertyValueKind Kind,
    bool IsNullable = true,
    object? DefaultValue = null);

public sealed class VertexTableSchema
{
    private readonly Dictionary<string, PropertyDefinition> _properties;

    public VertexTableSchema(
        string label,
        string tableName,
        string keyColumn,
        IEnumerable<PropertyDefinition>? properties = null)
    {
        if (string.IsNullOrWhiteSpace(label))
            throw new ArgumentException("Vertex label cannot be empty.", nameof(label));
        if (string.IsNullOrWhiteSpace(tableName))
            throw new ArgumentException("Vertex table name cannot be empty.", nameof(tableName));
        if (string.IsNullOrWhiteSpace(keyColumn))
            throw new ArgumentException("Vertex key column cannot be empty.", nameof(keyColumn));

        Label = label.Trim();
        TableName = tableName.Trim();
        KeyColumn = keyColumn.Trim();
        _properties = new Dictionary<string, PropertyDefinition>(StringComparer.OrdinalIgnoreCase);

        if (properties is not null)
        {
            foreach (PropertyDefinition prop in properties)
            {
                if (string.IsNullOrWhiteSpace(prop.Name))
                    throw new ArgumentException("Property name cannot be empty.", nameof(properties));
                if (!_properties.TryAdd(prop.Name.Trim(), prop))
                    throw new ArgumentException($"Duplicate property '{prop.Name}' on vertex '{Label}'.", nameof(properties));
            }
        }
    }

    public string Label { get; }
    public string TableName { get; }
    public string KeyColumn { get; }
    public IReadOnlyDictionary<string, PropertyDefinition> Properties => _properties;

    public bool HasProperty(string name) =>
        !string.IsNullOrWhiteSpace(name) && _properties.ContainsKey(name.Trim());

    public PropertyDefinition GetProperty(string name)
    {
        if (TryGetProperty(name, out PropertyDefinition? definition) && definition is not null)
            return definition;
        throw new KeyNotFoundException($"Property '{name}' does not exist on vertex '{Label}'.");
    }

    public bool TryGetProperty(string name, out PropertyDefinition? definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            definition = null;
            return false;
        }
        return _properties.TryGetValue(name.Trim(), out definition);
    }
}

public sealed class EdgeTableSchema
{
    private readonly Dictionary<string, PropertyDefinition> _properties;

    public EdgeTableSchema(
        string label,
        string tableName,
        string sourceVertexLabel,
        string sourceKeyColumn,
        string targetVertexLabel,
        string targetKeyColumn,
        bool isDirected = true,
        string? edgeIdColumn = null,
        string? weightProperty = null,
        IEnumerable<PropertyDefinition>? properties = null)
    {
        if (string.IsNullOrWhiteSpace(label))
            throw new ArgumentException("Edge label cannot be empty.", nameof(label));
        if (string.IsNullOrWhiteSpace(tableName))
            throw new ArgumentException("Edge table name cannot be empty.", nameof(tableName));
        if (string.IsNullOrWhiteSpace(sourceVertexLabel))
            throw new ArgumentException("Source vertex label cannot be empty.", nameof(sourceVertexLabel));
        if (string.IsNullOrWhiteSpace(sourceKeyColumn))
            throw new ArgumentException("Source key column cannot be empty.", nameof(sourceKeyColumn));
        if (string.IsNullOrWhiteSpace(targetVertexLabel))
            throw new ArgumentException("Target vertex label cannot be empty.", nameof(targetVertexLabel));
        if (string.IsNullOrWhiteSpace(targetKeyColumn))
            throw new ArgumentException("Target key column cannot be empty.", nameof(targetKeyColumn));

        Label = label.Trim();
        TableName = tableName.Trim();
        SourceVertexLabel = sourceVertexLabel.Trim();
        SourceKeyColumn = sourceKeyColumn.Trim();
        TargetVertexLabel = targetVertexLabel.Trim();
        TargetKeyColumn = targetKeyColumn.Trim();
        IsDirected = isDirected;
        EdgeIdColumn = string.IsNullOrWhiteSpace(edgeIdColumn) ? null : edgeIdColumn.Trim();
        WeightProperty = string.IsNullOrWhiteSpace(weightProperty) ? null : weightProperty.Trim();
        _properties = new Dictionary<string, PropertyDefinition>(StringComparer.OrdinalIgnoreCase);

        if (properties is not null)
        {
            foreach (PropertyDefinition prop in properties)
            {
                if (string.IsNullOrWhiteSpace(prop.Name))
                    throw new ArgumentException("Property name cannot be empty.", nameof(properties));
                if (!_properties.TryAdd(prop.Name.Trim(), prop))
                    throw new ArgumentException($"Duplicate property '{prop.Name}' on edge '{Label}'.", nameof(properties));
            }
        }
    }

    public string Label { get; }
    public string TableName { get; }
    public string SourceVertexLabel { get; }
    public string SourceKeyColumn { get; }
    public string TargetVertexLabel { get; }
    public string TargetKeyColumn { get; }
    public bool IsDirected { get; }
    public string? EdgeIdColumn { get; }
    public string? WeightProperty { get; }
    public IReadOnlyDictionary<string, PropertyDefinition> Properties => _properties;

    public bool TryGetProperty(string name, out PropertyDefinition? definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            definition = null;
            return false;
        }
        return _properties.TryGetValue(name.Trim(), out definition);
    }
}

public sealed class PropertyGraphSchema
{
    private readonly Dictionary<string, VertexTableSchema> _vertexTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EdgeTableSchema> _edgeTables = new(StringComparer.OrdinalIgnoreCase);

    public PropertyGraphSchema(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Graph name cannot be empty.", nameof(name));
        Name = name.Trim();
    }

    public string Name { get; }
    public IReadOnlyDictionary<string, VertexTableSchema> VertexTables => _vertexTables;
    public IReadOnlyDictionary<string, EdgeTableSchema> EdgeTables => _edgeTables;

    public PropertyGraphSchema RegisterVertexTable(VertexTableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!_vertexTables.TryAdd(schema.Label, schema))
            throw new InvalidOperationException($"Vertex label '{schema.Label}' is already registered.");
        return this;
    }

    public PropertyGraphSchema RegisterEdgeTable(EdgeTableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!_vertexTables.ContainsKey(schema.SourceVertexLabel))
            throw new InvalidOperationException($"Source vertex label '{schema.SourceVertexLabel}' is not registered.");
        if (!_vertexTables.ContainsKey(schema.TargetVertexLabel))
            throw new InvalidOperationException($"Target vertex label '{schema.TargetVertexLabel}' is not registered.");
        if (schema.WeightProperty is not null)
        {
            if (!schema.TryGetProperty(schema.WeightProperty, out PropertyDefinition? weightDef) || weightDef is null)
                throw new InvalidOperationException($"Weight property '{schema.WeightProperty}' is not declared on edge '{schema.Label}'.");
            if (weightDef.Kind is not (PropertyValueKind.Int64 or PropertyValueKind.Double))
                throw new InvalidOperationException($"Weight property '{schema.WeightProperty}' on edge '{schema.Label}' must be numeric.");
        }
        if (!_edgeTables.TryAdd(schema.Label, schema))
            throw new InvalidOperationException($"Edge label '{schema.Label}' is already registered.");
        return this;
    }

    public VertexTableSchema GetVertexTable(string label) =>
        _vertexTables.TryGetValue(label, out VertexTableSchema? schema)
            ? schema
            : throw new KeyNotFoundException($"Vertex label '{label}' is not registered.");

    public bool TryGetVertexTable(string label, out VertexTableSchema? schema) =>
        _vertexTables.TryGetValue(label, out schema);

    public EdgeTableSchema GetEdgeTable(string label) =>
        _edgeTables.TryGetValue(label, out EdgeTableSchema? schema)
            ? schema
            : throw new KeyNotFoundException($"Edge label '{label}' is not registered.");

    public bool TryGetEdgeTable(string label, out EdgeTableSchema? schema) =>
        _edgeTables.TryGetValue(label, out schema);

    public IReadOnlyList<EdgeTableSchema> GetOutgoingEdgeSchemas(string vertexLabel)
    {
        if (!_vertexTables.ContainsKey(vertexLabel))
            throw new KeyNotFoundException($"Vertex label '{vertexLabel}' is not registered.");
        return _edgeTables.Values
            .Where(e => string.Equals(e.SourceVertexLabel, vertexLabel, StringComparison.OrdinalIgnoreCase) ||
                        (!e.IsDirected && string.Equals(e.TargetVertexLabel, vertexLabel, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public IReadOnlyList<EdgeTableSchema> GetIncomingEdgeSchemas(string vertexLabel)
    {
        if (!_vertexTables.ContainsKey(vertexLabel))
            throw new KeyNotFoundException($"Vertex label '{vertexLabel}' is not registered.");
        return _edgeTables.Values
            .Where(e => string.Equals(e.TargetVertexLabel, vertexLabel, StringComparison.OrdinalIgnoreCase) ||
                        (!e.IsDirected && string.Equals(e.SourceVertexLabel, vertexLabel, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public bool CanConnect(string sourceLabel, string edgeLabel, string targetLabel)
    {
        if (!_edgeTables.TryGetValue(edgeLabel, out EdgeTableSchema? edge))
            return false;
        bool forward = string.Equals(edge.SourceVertexLabel, sourceLabel, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(edge.TargetVertexLabel, targetLabel, StringComparison.OrdinalIgnoreCase);
        if (forward)
            return true;
        if (edge.IsDirected)
            return false;
        return string.Equals(edge.SourceVertexLabel, targetLabel, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(edge.TargetVertexLabel, sourceLabel, StringComparison.OrdinalIgnoreCase);
    }

    public bool ValidatePropertyValue(string label, bool isEdge, string propertyName, object? value)
    {
        PropertyDefinition? definition;
        if (isEdge)
        {
            if (!GetEdgeTable(label).TryGetProperty(propertyName, out definition) || definition is null)
                return false;
        }
        else
        {
            if (!GetVertexTable(label).TryGetProperty(propertyName, out definition) || definition is null)
                return false;
        }

        if (value is null)
            return definition.IsNullable;

        return definition.Kind switch
        {
            PropertyValueKind.Int64 => value is long or int or short or byte,
            PropertyValueKind.Double => value is double or float or decimal or long or int,
            PropertyValueKind.String => value is string,
            PropertyValueKind.Boolean => value is bool,
            PropertyValueKind.Timestamp => value is DateTime or DateTimeOffset,
            _ => false
        };
    }

    public string BuildSummary()
    {
        var sb = new StringBuilder();
        sb.Append(Name).Append(": ")
            .Append(_vertexTables.Count).Append(" vertex tables, ")
            .Append(_edgeTables.Count).Append(" edge tables");
        return sb.ToString();
    }
}
