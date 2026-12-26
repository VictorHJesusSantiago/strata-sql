using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Window;

public enum FunctionVolatility
{
    Immutable = 1,
    Stable = 2,
    Volatile = 3
}

public enum FunctionNullBehavior
{
    Strict = 1,
    CalledOnNullInput = 2
}

public enum ScalarFunctionCategory
{
    Math = 1,
    String = 2,
    LogicAndNull = 3,
    Comparison = 4,
    Conversion = 5,
    Diagnostic = 6
}

public sealed record ScalarParameterSpec(
    string Name,
    SqlTypeKind Type,
    bool IsOptional = false,
    bool IsVariadic = false,
    DbValue? DefaultValue = null,
    bool AllowAnyType = false);

public sealed record ScalarFunctionSignature(
    string Name,
    IReadOnlyList<ScalarParameterSpec> Parameters,
    SqlTypeKind ReturnType,
    FunctionVolatility Volatility = FunctionVolatility.Immutable,
    FunctionNullBehavior NullBehavior = FunctionNullBehavior.Strict,
    ScalarFunctionCategory Category = ScalarFunctionCategory.LogicAndNull,
    string Description = "")
{
    public bool HasVariadicTail => Parameters.Count > 0 && Parameters[^1].IsVariadic;

    public int MinArity
    {
        get
        {
            int required = 0;
            for (int i = 0; i < Parameters.Count; i++)
            {
                if (!Parameters[i].IsOptional)
                {
                    required++;
                }
            }
            return required;
        }
    }

    public int MaxArity => HasVariadicTail ? int.MaxValue : Parameters.Count;

    public bool MatchesArity(int argCount)
    {
        return argCount >= MinArity && argCount <= MaxArity;
    }

    public string FormatSignature()
    {
        IEnumerable<string> paramTexts = Parameters.Select(p =>
        {
            string prefix = p.IsVariadic ? "VARIADIC " : string.Empty;
            string opt = p.IsOptional ? "?" : string.Empty;
            return $"{prefix}{p.Name}: {p.Type}{opt}";
        });
        return $"{Name}({string.Join(", ", paramTexts)}) -> {ReturnType}";
    }
}

public sealed record ScalarFunctionEntry(
    ScalarFunctionSignature Signature,
    Func<IReadOnlyList<DbValue>, DbValue> Evaluator);

/// <summary>
/// Central registry and invocation dispatcher for SQL scalar functions, supporting overload
/// registration, alias resolution, volatility and strict-NULL metadata, optional defaults,
/// and built-in math, string, and conditional functions over DbValue.
/// </summary>
public sealed class ScalarFunctionRegistry
{
    private readonly Dictionary<string, List<ScalarFunctionEntry>> _functions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _aliases =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly FunctionOverloadResolver _resolver;

    public ScalarFunctionRegistry(bool registerBuiltIns = true, TypeCoercionMatrix? coercionMatrix = null)
    {
        _resolver = new FunctionOverloadResolver(coercionMatrix);
        if (registerBuiltIns)
        {
            RegisterBuiltIns();
        }
    }

    public FunctionOverloadResolver OverloadResolver => _resolver;

    public int FunctionCount => _functions.Count;

    public int AliasCount => _aliases.Count;

    public void Register(
        ScalarFunctionSignature signature,
        Func<IReadOnlyList<DbValue>, DbValue> evaluator,
        bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(evaluator);
        ValidateSignature(signature);

        string normalizedName = signature.Name.Trim().ToUpperInvariant();
        if (_aliases.ContainsKey(normalizedName))
        {
            throw new StrataStorageException(
                "ST5101",
                $"Cannot register function '{normalizedName}' because an alias with the same name already exists.");
        }

        ScalarFunctionSignature cleanSig = signature with { Name = normalizedName };
        if (!_functions.TryGetValue(normalizedName, out List<ScalarFunctionEntry>? overloads))
        {
            overloads = new List<ScalarFunctionEntry>();
            _functions[normalizedName] = overloads;
        }

        int existingIdx = FindExactSignatureIndex(overloads, cleanSig);
        if (existingIdx >= 0)
        {
            if (!replaceExisting)
            {
                throw new StrataStorageException(
                    "ST5102",
                    $"Duplicate overload signature registered: '{cleanSig.FormatSignature()}'.");
            }
            overloads[existingIdx] = new ScalarFunctionEntry(cleanSig, evaluator);
            return;
        }

        overloads.Add(new ScalarFunctionEntry(cleanSig, evaluator));
    }

    public void RegisterAlias(string aliasName, string targetFunctionName, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(aliasName) || string.IsNullOrWhiteSpace(targetFunctionName))
        {
            throw new StrataStorageException("ST5103", "Alias name and target function name cannot be empty.");
        }

        string normalizedAlias = aliasName.Trim().ToUpperInvariant();
        string normalizedTarget = targetFunctionName.Trim().ToUpperInvariant();
        if (string.Equals(normalizedAlias, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException("ST5103", $"Alias '{normalizedAlias}' cannot reference itself.");
        }
        if (_functions.ContainsKey(normalizedAlias))
        {
            throw new StrataStorageException("ST5103", $"Alias '{normalizedAlias}' conflicts with an existing registered function.");
        }
        if (!overwrite && _aliases.ContainsKey(normalizedAlias))
        {
            throw new StrataStorageException("ST5103", $"Alias '{normalizedAlias}' is already registered.");
        }

        string resolvedTarget = ResolveTargetName(normalizedTarget);
        if (!_functions.ContainsKey(resolvedTarget))
        {
            throw new StrataStorageException("ST5104", $"Target function '{targetFunctionName}' does not exist for alias '{aliasName}'.");
        }

        _aliases[normalizedAlias] = resolvedTarget;
    }

    public bool Unregister(string functionName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            return false;
        }

        string normalized = functionName.Trim().ToUpperInvariant();
        if (_aliases.Remove(normalized))
        {
            return true;
        }

        bool removed = _functions.Remove(normalized);
        if (removed)
        {
            List<string> staleAliases = _aliases
                .Where(kv => string.Equals(kv.Value, normalized, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (string alias in staleAliases)
            {
                _aliases.Remove(alias);
            }
        }
        return removed;
    }

    public bool Contains(string functionName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            return false;
        }
        string resolved = ResolveTargetName(functionName.Trim().ToUpperInvariant());
        return _functions.ContainsKey(resolved);
    }

    public string ResolveName(string functionName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST5104", "Function name cannot be empty.");
        }
        string resolved = ResolveTargetName(functionName.Trim().ToUpperInvariant());
        if (!_functions.ContainsKey(resolved))
        {
            throw new StrataStorageException("ST5104", $"Scalar function '{functionName}' is not registered.");
        }
        return resolved;
    }

    public IReadOnlyList<ScalarFunctionSignature> GetSignatures(string functionName)
    {
        string resolved = ResolveName(functionName);
        return _functions[resolved].Select(e => e.Signature).ToArray();
    }

    public IReadOnlyList<string> ListFunctionNames()
    {
        return _functions.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<ScalarFunctionSignature> GetByCategory(ScalarFunctionCategory category)
    {
        List<ScalarFunctionSignature> matches = new();
        foreach (List<ScalarFunctionEntry> list in _functions.Values)
        {
            foreach (ScalarFunctionEntry entry in list)
            {
                if (entry.Signature.Category == category)
                {
                    matches.Add(entry.Signature);
                }
            }
        }
        return matches.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public DbValue Invoke(string functionName, params DbValue[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Invoke(functionName, (IReadOnlyList<DbValue>)arguments);
    }

    public DbValue Invoke(string functionName, IReadOnlyList<DbValue> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string resolved = ResolveName(functionName);
        List<ScalarFunctionEntry> overloads = _functions[resolved];

        SqlTypeKind[] argTypes = new SqlTypeKind[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            DbValue arg = arguments[i] ?? throw new StrataStorageException("ST5105", $"Argument #{i + 1} to '{resolved}' cannot be CLR null.");
            argTypes[i] = TypeCoercionMatrix.FromColumnType(arg.Type);
        }

        List<ScalarFunctionSignature> signatures = overloads.Select(e => e.Signature).ToList();
        OverloadResolutionResult resolution = _resolver.Resolve(resolved, signatures, argTypes);
        ScalarFunctionEntry selected = overloads.First(e => ReferenceEquals(e.Signature, resolution.SelectedSignature));

        if (selected.Signature.NullBehavior == FunctionNullBehavior.Strict)
        {
            for (int i = 0; i < arguments.Count; i++)
            {
                if (arguments[i].IsNull)
                {
                    return DbValue.Null(MapSqlTypeToColumnType(selected.Signature.ReturnType));
                }
            }
        }

        DbValue[] coercedArgs = PrepareInvocationArguments(selected.Signature, resolution.EffectiveParameterTypes, arguments);
        return selected.Evaluator(coercedArgs);
    }

    private DbValue[] PrepareInvocationArguments(
        ScalarFunctionSignature signature,
        IReadOnlyList<SqlTypeKind> effectiveTypes,
        IReadOnlyList<DbValue> rawArgs)
    {
        int totalParams = System.Math.Max(rawArgs.Count, signature.Parameters.Count);
        if (!signature.HasVariadicTail)
        {
            totalParams = signature.Parameters.Count;
        }
        else if (rawArgs.Count < signature.Parameters.Count)
        {
            totalParams = signature.Parameters.Count;
        }

        DbValue[] prepared = new DbValue[totalParams];
        for (int i = 0; i < rawArgs.Count; i++)
        {
            int paramIdx = i < signature.Parameters.Count ? i : signature.Parameters.Count - 1;
            if (signature.Parameters[paramIdx].AllowAnyType)
            {
                prepared[i] = rawArgs[i];
                continue;
            }
            SqlTypeKind targetKind = effectiveTypes[i];
            SqlTypeKind sourceKind = TypeCoercionMatrix.FromColumnType(rawArgs[i].Type);
            prepared[i] = sourceKind == targetKind
                ? rawArgs[i]
                : _resolver.CoercionMatrix.CoerceDbValue(rawArgs[i], targetKind, CoercionContext.Implicit);
        }

        for (int i = rawArgs.Count; i < totalParams; i++)
        {
            ScalarParameterSpec paramSpec = signature.Parameters[i];
            prepared[i] = paramSpec.DefaultValue ?? DbValue.Null(MapSqlTypeToColumnType(paramSpec.Type));
        }

        return prepared;
    }

    private string ResolveTargetName(string candidate)
    {
        string current = candidate;
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        while (_aliases.TryGetValue(current, out string? next))
        {
            if (!visited.Add(current))
            {
                throw new StrataStorageException("ST5106", $"Cyclic alias detected while resolving '{candidate}'.");
            }
            current = next;
        }
        return current;
    }

    private static void ValidateSignature(ScalarFunctionSignature sig)
    {
        if (string.IsNullOrWhiteSpace(sig.Name))
        {
            throw new StrataStorageException("ST5107", "Scalar function name cannot be empty.");
        }
        if (sig.ReturnType == SqlTypeKind.Null)
        {
            throw new StrataStorageException("ST5107", $"Scalar function '{sig.Name}' cannot declare Null as return type.");
        }

        ArgumentNullException.ThrowIfNull(sig.Parameters);
        bool seenOptional = false;
        HashSet<string> paramNames = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < sig.Parameters.Count; i++)
        {
            ScalarParameterSpec p = sig.Parameters[i] ?? throw new StrataStorageException("ST5107", $"Parameter #{i + 1} cannot be null.");
            if (string.IsNullOrWhiteSpace(p.Name))
            {
                throw new StrataStorageException("ST5107", $"Parameter #{i + 1} of '{sig.Name}' cannot have an empty name.");
            }
            if (!paramNames.Add(p.Name.Trim()))
            {
                throw new StrataStorageException("ST5107", $"Duplicate parameter name '{p.Name}' in function '{sig.Name}'.");
            }
            if (p.Type == SqlTypeKind.Null)
            {
                throw new StrataStorageException("ST5107", $"Parameter '{p.Name}' of '{sig.Name}' cannot have type Null.");
            }
            if (p.IsVariadic && i != sig.Parameters.Count - 1)
            {
                throw new StrataStorageException("ST5107", $"Variadic parameter '{p.Name}' of '{sig.Name}' must be the last parameter.");
            }
            if (p.IsVariadic && p.IsOptional)
            {
                throw new StrataStorageException("ST5107", $"Variadic parameter '{p.Name}' of '{sig.Name}' cannot also be marked optional.");
            }
            if (p.IsOptional)
            {
                seenOptional = true;
            }
            else if (seenOptional && !p.IsVariadic)
            {
                throw new StrataStorageException("ST5107", $"Required parameter '{p.Name}' of '{sig.Name}' cannot follow an optional parameter.");
            }
        }
    }

    private static int FindExactSignatureIndex(List<ScalarFunctionEntry> overloads, ScalarFunctionSignature candidate)
    {
        for (int i = 0; i < overloads.Count; i++)
        {
            ScalarFunctionSignature existing = overloads[i].Signature;
            if (existing.Parameters.Count != candidate.Parameters.Count)
            {
                continue;
            }

            bool allMatch = true;
            for (int p = 0; p < existing.Parameters.Count; p++)
            {
                if (existing.Parameters[p].Type != candidate.Parameters[p].Type ||
                    existing.Parameters[p].IsVariadic != candidate.Parameters[p].IsVariadic ||
                    existing.Parameters[p].IsOptional != candidate.Parameters[p].IsOptional ||
                    existing.Parameters[p].AllowAnyType != candidate.Parameters[p].AllowAnyType)
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
            {
                return i;
            }
        }
        return -1;
    }

    private static ColumnType MapSqlTypeToColumnType(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Int32 or SqlTypeKind.Int64 => ColumnType.Int,
        SqlTypeKind.Float64 or SqlTypeKind.Decimal128 => ColumnType.Real,
        SqlTypeKind.Boolean => ColumnType.Bool,
        _ => ColumnType.Text
    };

    private void RegisterBuiltIns()
    {
        RegisterMathBuiltIns();
        RegisterStringBuiltIns();
        RegisterConditionalAndComparisonBuiltIns();
    }

    private void RegisterMathBuiltIns()
    {
        Register(
            new("ABS", [new("x", SqlTypeKind.Int64)], SqlTypeKind.Int64, Category: ScalarFunctionCategory.Math),
            args =>
            {
                long v = args[0].IntValue;
                if (v == long.MinValue)
                {
                    throw new StrataStorageException("ST5108", "ABS overflow for Int64.MinValue.");
                }
                return DbValue.FromInt(System.Math.Abs(v));
            });

        Register(
            new("ABS", [new("x", SqlTypeKind.Float64)], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args => DbValue.FromReal(System.Math.Abs(args[0].RealValue)));

        Register(
            new("SIGN", [new("x", SqlTypeKind.Int64)], SqlTypeKind.Int64, Category: ScalarFunctionCategory.Math),
            args => DbValue.FromInt(System.Math.Sign(args[0].IntValue)));

        Register(
            new("SIGN", [new("x", SqlTypeKind.Float64)], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args => double.IsNaN(args[0].RealValue)
                ? DbValue.FromReal(double.NaN)
                : DbValue.FromReal(System.Math.Sign(args[0].RealValue)));

        Register(
            new("ROUND", [new("x", SqlTypeKind.Float64), new("digits", SqlTypeKind.Int64, IsOptional: true, DefaultValue: DbValue.FromInt(0))], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args =>
            {
                long digits = args[1].IntValue;
                if (digits < 0 || digits > 15)
                {
                    throw new StrataStorageException("ST5109", $"ROUND digits ({digits}) must be within [0, 15].");
                }
                return DbValue.FromReal(System.Math.Round(args[0].RealValue, (int)digits, MidpointRounding.AwayFromZero));
            });

        Register(
            new("CEIL", [new("x", SqlTypeKind.Float64)], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args => DbValue.FromReal(System.Math.Ceiling(args[0].RealValue)));

        Register(
            new("FLOOR", [new("x", SqlTypeKind.Float64)], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args => DbValue.FromReal(System.Math.Floor(args[0].RealValue)));

        Register(
            new("POWER", [new("base", SqlTypeKind.Float64), new("exponent", SqlTypeKind.Float64)], SqlTypeKind.Float64, Category: ScalarFunctionCategory.Math),
            args =>
            {
                double res = System.Math.Pow(args[0].RealValue, args[1].RealValue);
                if (double.IsNaN(res) || double.IsInfinity(res))
                {
                    throw new StrataStorageException("ST5108", "POWER produced an invalid non-finite result.");
                }
                return DbValue.FromReal(res);
            });

        Register(
            new("MOD", [new("dividend", SqlTypeKind.Int64), new("divisor", SqlTypeKind.Int64)], SqlTypeKind.Int64, Category: ScalarFunctionCategory.Math),
            args =>
            {
                long divisor = args[1].IntValue;
                if (divisor == 0)
                {
                    throw new StrataStorageException("ST5110", "MOD division by zero.");
                }
                return DbValue.FromInt(args[0].IntValue % divisor);
            });

        RegisterAlias("CEILING", "CEIL");
        RegisterAlias("POW", "POWER");
    }

    private void RegisterStringBuiltIns()
    {
        Register(
            new("LENGTH", [new("value", SqlTypeKind.Text)], SqlTypeKind.Int64, Category: ScalarFunctionCategory.String),
            args => DbValue.FromInt((args[0].TextValue ?? string.Empty).Length));

        Register(
            new("UPPER", [new("value", SqlTypeKind.Text)], SqlTypeKind.Text, Category: ScalarFunctionCategory.String),
            args => DbValue.FromText((args[0].TextValue ?? string.Empty).ToUpperInvariant()));

        Register(
            new("LOWER", [new("value", SqlTypeKind.Text)], SqlTypeKind.Text, Category: ScalarFunctionCategory.String),
            args => DbValue.FromText((args[0].TextValue ?? string.Empty).ToLowerInvariant()));

        Register(
            new("TRIM", [new("value", SqlTypeKind.Text)], SqlTypeKind.Text, Category: ScalarFunctionCategory.String),
            args => DbValue.FromText((args[0].TextValue ?? string.Empty).Trim()));

        Register(
            new("SUBSTRING", [new("value", SqlTypeKind.Text), new("start", SqlTypeKind.Int64), new("length", SqlTypeKind.Int64, IsOptional: true, DefaultValue: DbValue.Null(ColumnType.Int))], SqlTypeKind.Text, Category: ScalarFunctionCategory.String),
            args =>
            {
                string s = args[0].TextValue ?? string.Empty;
                long start1Based = args[1].IntValue;
                bool hasLen = !args[2].IsNull;
                long len = hasLen ? args[2].IntValue : -1;
                if (hasLen && len < 0)
                {
                    throw new StrataStorageException("ST5111", $"SUBSTRING length ({len}) cannot be negative.");
                }

                int zeroIdx = start1Based <= 1 ? 0 : (int)System.Math.Min(start1Based - 1, s.Length);
                if (!hasLen)
                {
                    return DbValue.FromText(s[zeroIdx..]);
                }
                int take = (int)System.Math.Min(len, s.Length - zeroIdx);
                return DbValue.FromText(s.Substring(zeroIdx, System.Math.Max(0, take)));
            });

        Register(
            new("REPLACE", [new("value", SqlTypeKind.Text), new("oldValue", SqlTypeKind.Text), new("newValue", SqlTypeKind.Text)], SqlTypeKind.Text, Category: ScalarFunctionCategory.String),
            args =>
            {
                string text = args[0].TextValue ?? string.Empty;
                string oldVal = args[1].TextValue ?? string.Empty;
                string newVal = args[2].TextValue ?? string.Empty;
                if (oldVal.Length == 0)
                {
                    return DbValue.FromText(text);
                }
                return DbValue.FromText(text.Replace(oldVal, newVal, StringComparison.Ordinal));
            });

        Register(
            new("CONCAT", [new("values", SqlTypeKind.Text, IsVariadic: true, AllowAnyType: true)], SqlTypeKind.Text, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.String),
            args => DbValue.FromText(string.Concat(args.Where(a => !a.IsNull).Select(a => a.FormatDisplay()))));

        RegisterAlias("SUBSTR", "SUBSTRING");
        RegisterAlias("CHAR_LENGTH", "LENGTH");
    }

    private void RegisterConditionalAndComparisonBuiltIns()
    {
        RegisterCoalesceOverload(SqlTypeKind.Int64, ColumnType.Int);
        RegisterCoalesceOverload(SqlTypeKind.Float64, ColumnType.Real);
        RegisterCoalesceOverload(SqlTypeKind.Text, ColumnType.Text);
        RegisterCoalesceOverload(SqlTypeKind.Boolean, ColumnType.Bool);

        RegisterNullIfOverload(SqlTypeKind.Int64, ColumnType.Int);
        RegisterNullIfOverload(SqlTypeKind.Float64, ColumnType.Real);
        RegisterNullIfOverload(SqlTypeKind.Text, ColumnType.Text);
        RegisterNullIfOverload(SqlTypeKind.Boolean, ColumnType.Bool);

        RegisterGreatestLeastOverloads(SqlTypeKind.Int64, ColumnType.Int);
        RegisterGreatestLeastOverloads(SqlTypeKind.Float64, ColumnType.Real);
        RegisterGreatestLeastOverloads(SqlTypeKind.Text, ColumnType.Text);
        RegisterGreatestLeastOverloads(SqlTypeKind.Boolean, ColumnType.Bool);

        RegisterIifOverload(SqlTypeKind.Int64, ColumnType.Int);
        RegisterIifOverload(SqlTypeKind.Float64, ColumnType.Real);
        RegisterIifOverload(SqlTypeKind.Text, ColumnType.Text);
        RegisterIifOverload(SqlTypeKind.Boolean, ColumnType.Bool);

        RegisterAlias("NVL", "COALESCE");
    }

    private void RegisterCoalesceOverload(SqlTypeKind kind, ColumnType colType)
    {
        Register(
            new("COALESCE", [new("values", kind, IsVariadic: true)], kind, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.LogicAndNull),
            args =>
            {
                foreach (DbValue v in args)
                {
                    if (!v.IsNull)
                    {
                        return v;
                    }
                }
                return DbValue.Null(colType);
            });
    }

    private void RegisterNullIfOverload(SqlTypeKind kind, ColumnType colType)
    {
        Register(
            new("NULLIF", [new("first", kind), new("second", kind)], kind, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.LogicAndNull),
            args =>
            {
                if (args[0].IsNull)
                {
                    return DbValue.Null(colType);
                }
                if (!args[1].IsNull && WindowValueComparer.CompareNonNull(args[0], args[1]) == 0)
                {
                    return DbValue.Null(colType);
                }
                return args[0];
            });
    }

    private void RegisterGreatestLeastOverloads(SqlTypeKind kind, ColumnType colType)
    {
        Register(
            new("GREATEST", [new("values", kind, IsVariadic: true)], kind, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.Comparison),
            args => PickExtremeValue(args, colType, pickMax: true));

        Register(
            new("LEAST", [new("values", kind, IsVariadic: true)], kind, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.Comparison),
            args => PickExtremeValue(args, colType, pickMax: false));
    }

    private void RegisterIifOverload(SqlTypeKind kind, ColumnType colType)
    {
        Register(
            new("IIF", [new("condition", SqlTypeKind.Boolean), new("trueValue", kind), new("falseValue", kind)], kind, NullBehavior: FunctionNullBehavior.CalledOnNullInput, Category: ScalarFunctionCategory.LogicAndNull),
            args =>
            {
                if (args[0].IsNull || !args[0].BoolValue)
                {
                    return args[2].IsNull ? DbValue.Null(colType) : args[2];
                }
                return args[1].IsNull ? DbValue.Null(colType) : args[1];
            });
    }

    private static DbValue PickExtremeValue(IReadOnlyList<DbValue> args, ColumnType fallbackType, bool pickMax)
    {
        DbValue? best = null;
        foreach (DbValue candidate in args)
        {
            if (candidate.IsNull)
            {
                continue;
            }
            if (best is null)
            {
                best = candidate;
                continue;
            }
            int cmp = WindowValueComparer.CompareNonNull(candidate, best);
            if ((pickMax && cmp > 0) || (!pickMax && cmp < 0))
            {
                best = candidate;
            }
        }
        return best ?? DbValue.Null(fallbackType);
    }
}
