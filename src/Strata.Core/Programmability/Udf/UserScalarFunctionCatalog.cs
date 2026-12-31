using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Udf;

public enum UdfValueType
{
    Null,
    Integer,
    Floating,
    Text,
    Boolean,
    Decimal
}

public enum UdfDeterminism
{
    Deterministic,
    Stable,
    Volatile
}

public sealed record UdfParameterSpec(
    string Name,
    UdfValueType Type,
    bool IsOptional = false,
    object? DefaultValue = null);

public sealed record UdfDefinition(
    string Schema,
    string Name,
    IReadOnlyList<UdfParameterSpec> Parameters,
    UdfValueType ReturnType,
    UdfDeterminism Determinism,
    bool ReturnsNullOnNullInput,
    Func<IReadOnlyList<object?>, object?> Implementation,
    string Language = "SQL");

public sealed class UserScalarFunctionCatalog
{
    private readonly Dictionary<(string Schema, string Name), List<UdfDefinition>> _functions = new();

    public int Count
    {
        get
        {
            int total = 0;
            foreach (List<UdfDefinition> overloads in _functions.Values)
            {
                total += overloads.Count;
            }
            return total;
        }
    }

    public void Register(UdfDefinition definition, bool replace = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentNullException.ThrowIfNull(definition.Parameters);
        ArgumentNullException.ThrowIfNull(definition.Implementation);

        ValidateParameters(definition.Parameters);

        (string Schema, string Name) key = NormalizeKey(definition.Schema, definition.Name);
        if (!_functions.TryGetValue(key, out List<UdfDefinition>? overloads))
        {
            overloads = new List<UdfDefinition>();
            _functions[key] = overloads;
        }

        int existingIndex = overloads.FindIndex(existing => HasIdenticalSignature(existing.Parameters, definition.Parameters));
        if (existingIndex >= 0)
        {
            if (!replace)
            {
                throw new InvalidOperationException(
                    $"Scalar function '{definition.Schema}.{definition.Name}' with identical signature is already registered.");
            }
            overloads[existingIndex] = definition;
            return;
        }

        overloads.Add(definition);
        overloads.Sort((a, b) => a.Parameters.Count.CompareTo(b.Parameters.Count));
    }

    public bool Unregister(string schema, string name, int? arity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        (string Schema, string Name) key = NormalizeKey(schema, name);
        if (!_functions.TryGetValue(key, out List<UdfDefinition>? overloads))
        {
            return false;
        }

        if (arity is null)
        {
            return _functions.Remove(key);
        }

        int removed = overloads.RemoveAll(def => def.Parameters.Count == arity.Value);
        if (overloads.Count == 0)
        {
            _functions.Remove(key);
        }
        return removed > 0;
    }

    public int GetSignatureCount(string schema, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return _functions.TryGetValue(NormalizeKey(schema, name), out List<UdfDefinition>? overloads)
            ? overloads.Count
            : 0;
    }

    public bool TryResolve(
        string schema,
        string name,
        IReadOnlyList<UdfValueType> argumentTypes,
        out UdfDefinition? resolved)
    {
        ArgumentNullException.ThrowIfNull(argumentTypes);
        resolved = null;

        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (!_functions.TryGetValue(NormalizeKey(schema, name), out List<UdfDefinition>? overloads))
        {
            return false;
        }

        int bestCost = int.MaxValue;
        bool ambiguous = false;

        foreach (UdfDefinition candidate in overloads)
        {
            int cost = ScoreCandidate(candidate.Parameters, argumentTypes);
            if (cost < 0)
            {
                continue;
            }

            if (cost < bestCost)
            {
                bestCost = cost;
                resolved = candidate;
                ambiguous = false;
            }
            else if (cost == bestCost)
            {
                ambiguous = true;
            }
        }

        if (ambiguous)
        {
            resolved = null;
            return false;
        }

        return resolved is not null;
    }

    public UdfDefinition Resolve(string schema, string name, IReadOnlyList<UdfValueType> argumentTypes)
    {
        if (TryResolve(schema, name, argumentTypes, out UdfDefinition? resolved) && resolved is not null)
        {
            return resolved;
        }

        string argList = string.Join(", ", argumentTypes);
        throw new InvalidOperationException(
            $"Unable to uniquely resolve scalar function '{schema}.{name}({argList})'.");
    }

    public object? Invoke(string schema, string name, IReadOnlyList<object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var argTypes = new UdfValueType[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            argTypes[i] = InferType(arguments[i]);
        }

        UdfDefinition definition = Resolve(schema, name, argTypes);
        var boundArgs = new object?[definition.Parameters.Count];

        for (int i = 0; i < definition.Parameters.Count; i++)
        {
            boundArgs[i] = i < arguments.Count ? arguments[i] : definition.Parameters[i].DefaultValue;
            if (definition.ReturnsNullOnNullInput && boundArgs[i] is null)
            {
                return null;
            }
        }

        object? result = definition.Implementation(boundArgs);
        UdfValueType resultType = InferType(result);
        if (resultType != UdfValueType.Null && GetConversionCost(resultType, definition.ReturnType) < 0)
        {
            throw new InvalidOperationException(
                $"Function '{definition.Schema}.{definition.Name}' returned incompatible type '{resultType}'; expected '{definition.ReturnType}'.");
        }

        return result;
    }

    public IReadOnlyList<UdfDefinition> ListFunctions(string? schema = null)
    {
        IEnumerable<UdfDefinition> query = _functions.Values.SelectMany(list => list);
        if (!string.IsNullOrWhiteSpace(schema))
        {
            string normalized = schema.Trim();
            query = query.Where(def => string.Equals(def.Schema, normalized, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderBy(def => def.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(def => def.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(def => def.Parameters.Count)
            .ToList();
    }

    public static UdfValueType InferType(object? value) => value switch
    {
        null => UdfValueType.Null,
        int or long or short or byte => UdfValueType.Integer,
        decimal => UdfValueType.Decimal,
        double or float => UdfValueType.Floating,
        string or char => UdfValueType.Text,
        bool => UdfValueType.Boolean,
        _ => throw new NotSupportedException($"Unsupported UDF runtime value type '{value.GetType().Name}'.")
    };

    private static (string Schema, string Name) NormalizeKey(string schema, string name) =>
        (schema.Trim().ToUpperInvariant(), name.Trim().ToUpperInvariant());

    private static void ValidateParameters(IReadOnlyList<UdfParameterSpec> parameters)
    {
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawOptional = false;

        foreach (UdfParameterSpec parameter in parameters)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(parameter.Name);
            if (!seenNames.Add(parameter.Name))
            {
                throw new ArgumentException($"Duplicate parameter name '{parameter.Name}'.");
            }

            if (parameter.IsOptional)
            {
                sawOptional = true;
                UdfValueType defaultType = InferType(parameter.DefaultValue);
                if (defaultType != UdfValueType.Null && GetConversionCost(defaultType, parameter.Type) < 0)
                {
                    throw new ArgumentException(
                        $"Default value for parameter '{parameter.Name}' has type '{defaultType}', incompatible with '{parameter.Type}'.");
                }
            }
            else if (sawOptional)
            {
                throw new ArgumentException(
                    $"Required parameter '{parameter.Name}' cannot follow an optional parameter.");
            }
        }
    }

    private static bool HasIdenticalSignature(IReadOnlyList<UdfParameterSpec> left, IReadOnlyList<UdfParameterSpec> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i].Type != right[i].Type)
            {
                return false;
            }
        }

        return true;
    }

    private static int ScoreCandidate(IReadOnlyList<UdfParameterSpec> parameters, IReadOnlyList<UdfValueType> argumentTypes)
    {
        if (argumentTypes.Count > parameters.Count)
        {
            return -1;
        }

        int requiredCount = parameters.Count(p => !p.IsOptional);
        if (argumentTypes.Count < requiredCount)
        {
            return -1;
        }

        int totalCost = (parameters.Count - argumentTypes.Count) * 10;
        for (int i = 0; i < argumentTypes.Count; i++)
        {
            int step = GetConversionCost(argumentTypes[i], parameters[i].Type);
            if (step < 0)
            {
                return -1;
            }
            totalCost += step;
        }

        return totalCost;
    }

    private static int GetConversionCost(UdfValueType from, UdfValueType to)
    {
        if (from == to)
        {
            return 0;
        }

        if (from == UdfValueType.Null)
        {
            return 1;
        }

        return (from, to) switch
        {
            (UdfValueType.Integer, UdfValueType.Decimal) => 2,
            (UdfValueType.Integer, UdfValueType.Floating) => 3,
            (UdfValueType.Decimal, UdfValueType.Floating) => 2,
            _ => -1
        };
    }
}
