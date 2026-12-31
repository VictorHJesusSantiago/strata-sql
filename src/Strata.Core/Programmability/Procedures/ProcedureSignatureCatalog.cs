using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Procedures;

public enum ParameterDirectionMode
{
    In,
    Out,
    InOut
}

public sealed record ProcedureParameter(
    string Name,
    string DataType,
    ParameterDirectionMode Direction = ParameterDirectionMode.In,
    bool HasDefault = false,
    object? DefaultValue = null,
    bool IsNullable = true);

public sealed record ProcedureSignature(
    string Schema,
    string Name,
    IReadOnlyList<ProcedureParameter> Parameters,
    string ReturnType = "VOID",
    bool IsDeterministic = false,
    string Language = "SQL")
{
    public string FullName => $"{Schema}.{Name}";

    public int RequiredParameterCount =>
        Parameters.Count(static p => p.Direction != ParameterDirectionMode.Out && !p.HasDefault);
}

public sealed class ProcedureSignatureCatalog
{
    private readonly Dictionary<string, ProcedureSignature> _procedures =
        new(StringComparer.OrdinalIgnoreCase);

    public int Count => _procedures.Count;

    public void Register(ProcedureSignature signature, bool replaceIfExists = false)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ValidateSignature(signature);

        string key = NormalizeKey(signature.Schema, signature.Name);
        if (!replaceIfExists && _procedures.ContainsKey(key))
        {
            throw new InvalidOperationException(
                $"Procedure '{signature.FullName}' is already registered.");
        }

        _procedures[key] = signature;
    }

    public bool TryGet(
        string name,
        out ProcedureSignature? signature,
        string defaultSchema = "dbo")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            signature = null;
            return false;
        }

        string key = ResolveQualifiedKey(name, defaultSchema);
        return _procedures.TryGetValue(key, out signature);
    }

    public ProcedureSignature GetRequired(string name, string defaultSchema = "dbo")
    {
        if (!TryGet(name, out ProcedureSignature? signature, defaultSchema) || signature is null)
        {
            throw new KeyNotFoundException($"Procedure '{name}' was not found in the catalog.");
        }

        return signature;
    }

    public bool Exists(string name, string defaultSchema = "dbo")
    {
        return TryGet(name, out _, defaultSchema);
    }

    public bool Unregister(string name, string defaultSchema = "dbo")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string key = ResolveQualifiedKey(name, defaultSchema);
        return _procedures.Remove(key);
    }

    public IReadOnlyList<ProcedureSignature> ListBySchema(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            throw new ArgumentException("Schema name cannot be null or whitespace.", nameof(schema));
        }

        return _procedures.Values
            .Where(p => string.Equals(p.Schema, schema, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<ProcedureSignature> ListAll()
    {
        return _procedures.Values
            .OrderBy(static p => p.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Dictionary<string, object?> BindArguments(
        ProcedureSignature signature,
        IReadOnlyDictionary<string, object?>? namedArguments = null,
        IReadOnlyList<object?>? positionalArguments = null)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (positionalArguments is not null)
        {
            if (positionalArguments.Count > signature.Parameters.Count)
            {
                throw new ArgumentException(
                    $"Procedure '{signature.FullName}' accepts at most {signature.Parameters.Count} arguments, got {positionalArguments.Count}.",
                    nameof(positionalArguments));
            }

            for (int i = 0; i < positionalArguments.Count; i++)
            {
                ProcedureParameter param = signature.Parameters[i];
                bound[param.Name] = positionalArguments[i];
            }
        }

        if (namedArguments is not null)
        {
            var validNames = new HashSet<string>(
                signature.Parameters.Select(static p => p.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach ((string key, object? value) in namedArguments)
            {
                if (!validNames.Contains(key))
                {
                    throw new ArgumentException(
                        $"Unknown parameter '{key}' for procedure '{signature.FullName}'.",
                        nameof(namedArguments));
                }

                if (bound.ContainsKey(key))
                {
                    throw new ArgumentException(
                        $"Parameter '{key}' was supplied both positionally and by name.",
                        nameof(namedArguments));
                }

                bound[key] = value;
            }
        }

        foreach (ProcedureParameter param in signature.Parameters)
        {
            if (!bound.TryGetValue(param.Name, out object? value))
            {
                if (param.HasDefault)
                {
                    bound[param.Name] = param.DefaultValue;
                }
                else if (param.Direction == ParameterDirectionMode.Out)
                {
                    bound[param.Name] = null;
                }
                else
                {
                    throw new ArgumentException(
                        $"Missing required parameter '{param.Name}' for procedure '{signature.FullName}'.");
                }
            }
            else if (value is null && !param.IsNullable && param.Direction != ParameterDirectionMode.Out)
            {
                throw new ArgumentException(
                    $"Parameter '{param.Name}' for procedure '{signature.FullName}' cannot be null.");
            }
        }

        return bound;
    }

    private static void ValidateSignature(ProcedureSignature signature)
    {
        if (string.IsNullOrWhiteSpace(signature.Schema))
        {
            throw new ArgumentException("Procedure schema cannot be empty.", nameof(signature));
        }

        if (string.IsNullOrWhiteSpace(signature.Name))
        {
            throw new ArgumentException("Procedure name cannot be empty.", nameof(signature));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawOptional = false;
        foreach (ProcedureParameter param in signature.Parameters)
        {
            if (string.IsNullOrWhiteSpace(param.Name))
            {
                throw new ArgumentException("Parameter name cannot be empty.", nameof(signature));
            }

            if (string.IsNullOrWhiteSpace(param.DataType))
            {
                throw new ArgumentException($"Parameter '{param.Name}' must specify a data type.", nameof(signature));
            }

            if (!seen.Add(param.Name))
            {
                throw new ArgumentException($"Duplicate parameter '{param.Name}' in procedure '{signature.FullName}'.", nameof(signature));
            }

            if (param.HasDefault)
            {
                sawOptional = true;
                if (param.DefaultValue is null && !param.IsNullable)
                {
                    throw new ArgumentException(
                        $"Non-nullable parameter '{param.Name}' cannot have a null default value.",
                        nameof(signature));
                }
            }
            else if (sawOptional && param.Direction != ParameterDirectionMode.Out)
            {
                throw new ArgumentException(
                    $"Required parameter '{param.Name}' cannot follow an optional parameter.",
                    nameof(signature));
            }
        }
    }

    private static string ResolveQualifiedKey(string name, string defaultSchema)
    {
        int dotIndex = name.IndexOf('.');
        if (dotIndex > 0 && dotIndex < name.Length - 1)
        {
            string schema = name[..dotIndex].Trim();
            string procName = name[(dotIndex + 1)..].Trim();
            return NormalizeKey(schema, procName);
        }

        return NormalizeKey(defaultSchema, name.Trim());
    }

    private static string NormalizeKey(string schema, string name)
    {
        return $"{schema.Trim()}.{name.Trim()}".ToUpperInvariant();
    }
}
