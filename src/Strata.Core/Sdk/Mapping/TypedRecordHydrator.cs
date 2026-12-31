using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Strata.Core.Sdk.Mapping;

public sealed class HydrationOptions
{
    public ColumnNameCamelMapper NameMapper { get; set; } = ColumnNameCamelMapper.Default;

    public bool CaseSensitive { get; set; }

    public bool RequireAllProperties { get; set; }

    public bool IgnoreUnmappedColumns { get; set; } = true;

    public bool AllowDefaultForMissingValueTypes { get; set; } = true;

    public IFormatProvider FormatProvider { get; set; } = CultureInfo.InvariantCulture;
}

public sealed class HydrationResult<T>
{
    public HydrationResult(
        T value,
        IReadOnlyList<string> mappedColumns,
        IReadOnlyList<string> unmappedColumns,
        IReadOnlyList<string> missingMembers)
    {
        Value = value;
        MappedColumns = mappedColumns;
        UnmappedColumns = unmappedColumns;
        MissingMembers = missingMembers;
    }

    public T Value { get; }

    public IReadOnlyList<string> MappedColumns { get; }

    public IReadOnlyList<string> UnmappedColumns { get; }

    public IReadOnlyList<string> MissingMembers { get; }
}

public sealed class TypedRecordHydrator
{
    private readonly HydrationOptions _options;
    private readonly RowDictionaryConverter _rowConverter;
    private readonly ConcurrentDictionary<Type, TypeBindingPlan> _planCache = new();

    public TypedRecordHydrator(HydrationOptions? options = null)
    {
        _options = options ?? new HydrationOptions();
        _rowConverter = new RowDictionaryConverter(new RowConversionOptions
        {
            KeyComparer = _options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase,
            NormalizeDbNullToNull = true
        });
    }

    public T Hydrate<T>(IReadOnlyDictionary<string, object?> row)
    {
        return HydrateWithDiagnostics<T>(row).Value;
    }

    public HydrationResult<T> HydrateWithDiagnostics<T>(IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);

        Type targetType = typeof(T);
        TypeBindingPlan plan = _planCache.GetOrAdd(targetType, BuildBindingPlan);
        StringComparer comparer = _options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        var mappedColumns = new HashSet<string>(comparer);
        var missingMembers = new List<string>();
        var columnLookup = new Dictionary<string, string>(comparer);

        foreach (string col in row.Keys)
        {
            columnLookup[col] = col;
            string pascal = _options.NameMapper.ToPascalCase(col);
            if (!columnLookup.ContainsKey(pascal))
            {
                columnLookup[pascal] = col;
            }
        }

        T instance;
        if (plan.Constructor is not null && plan.ConstructorParameters.Length > 0)
        {
            var args = new object?[plan.ConstructorParameters.Length];
            for (int i = 0; i < plan.ConstructorParameters.Length; i++)
            {
                ParameterInfo parameter = plan.ConstructorParameters[i];
                string paramName = parameter.Name ?? $"arg{i}";

                if (TryFindColumnKey(paramName, row.Keys, columnLookup, out string? columnKey) &&
                    columnKey is not null)
                {
                    mappedColumns.Add(columnKey);
                    args[i] = ConvertValue(row[columnKey], parameter.ParameterType, paramName);
                }
                else if (parameter.HasDefaultValue)
                {
                    args[i] = parameter.DefaultValue;
                }
                else if (IsNullableOrReference(parameter.ParameterType) || _options.AllowDefaultForMissingValueTypes)
                {
                    missingMembers.Add(paramName);
                    args[i] = GetDefaultValue(parameter.ParameterType);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Missing required constructor parameter '{paramName}' for type '{targetType.Name}'.");
                }
            }

            instance = (T)plan.Constructor.Invoke(args);
        }
        else if (plan.ParameterlessConstructor is not null)
        {
            instance = (T)plan.ParameterlessConstructor.Invoke(null);
        }
        else
        {
            throw new InvalidOperationException(
                $"Type '{targetType.Name}' does not have a supported constructor for hydration.");
        }

        foreach (PropertyInfo property in plan.WritableProperties)
        {
            if (plan.ConstructorParamNames.Contains(property.Name))
            {
                continue;
            }

            if (TryFindColumnKey(property.Name, row.Keys, columnLookup, out string? columnKey) &&
                columnKey is not null)
            {
                mappedColumns.Add(columnKey);
                object? converted = ConvertValue(row[columnKey], property.PropertyType, property.Name);
                property.SetValue(instance, converted);
            }
            else
            {
                missingMembers.Add(property.Name);
            }
        }

        List<string> unmappedColumns = row.Keys.Where(k => !mappedColumns.Contains(k)).ToList();

        if (_options.RequireAllProperties && missingMembers.Count > 0)
        {
            throw new InvalidOperationException(
                $"Missing required member(s) for '{targetType.Name}': {string.Join(", ", missingMembers)}.");
        }

        if (!_options.IgnoreUnmappedColumns && unmappedColumns.Count > 0)
        {
            throw new InvalidOperationException(
                $"Unmapped column(s) for '{targetType.Name}': {string.Join(", ", unmappedColumns)}.");
        }

        return new HydrationResult<T>(
            instance,
            mappedColumns.ToList(),
            unmappedColumns,
            missingMembers);
    }

    public List<T> HydrateBatch<T>(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        var items = new List<T>();
        foreach (IReadOnlyList<object?> row in rows)
        {
            Dictionary<string, object?> dict = _rowConverter.ToDictionary(columns, row);
            items.Add(Hydrate<T>(dict));
        }

        return items;
    }

    public Dictionary<string, object?> ExtractRow<T>(T instance)
    {
        if (instance is null)
        {
            throw new ArgumentNullException(nameof(instance));
        }

        TypeBindingPlan plan = _planCache.GetOrAdd(typeof(T), BuildBindingPlan);
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (PropertyInfo property in plan.ReadableProperties)
        {
            string columnName = _options.NameMapper.ToSnakeCase(property.Name);
            row[columnName] = property.GetValue(instance);
        }

        return row;
    }

    public object? ConvertValue(object? rawValue, Type targetType, string memberName)
    {
        if (rawValue is null || rawValue is DBNull)
        {
            if (IsNullableOrReference(targetType))
            {
                return null;
            }

            throw new InvalidOperationException(
                $"Cannot assign null/DBNull to non-nullable member '{memberName}' of type '{targetType.Name}'.");
        }

        Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (underlying.IsInstanceOfType(rawValue))
        {
            return rawValue;
        }

        try
        {
            if (underlying.IsEnum)
            {
                if (rawValue is string enumText)
                {
                    return Enum.Parse(underlying, enumText, ignoreCase: true);
                }

                return Enum.ToObject(underlying, rawValue);
            }

            if (underlying == typeof(Guid))
            {
                return rawValue is byte[] bytes ? new Guid(bytes) : Guid.Parse(rawValue.ToString()!);
            }

            if (underlying == typeof(DateOnly))
            {
                return rawValue is DateTime dt
                    ? DateOnly.FromDateTime(dt)
                    : DateOnly.Parse(rawValue.ToString()!, _options.FormatProvider);
            }

            if (underlying == typeof(TimeOnly))
            {
                return rawValue is DateTime dt
                    ? TimeOnly.FromDateTime(dt)
                    : TimeOnly.Parse(rawValue.ToString()!, _options.FormatProvider);
            }

            if (underlying == typeof(DateTimeOffset))
            {
                return rawValue is DateTime dt
                    ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
                    : DateTimeOffset.Parse(rawValue.ToString()!, _options.FormatProvider);
            }

            if (underlying == typeof(TimeSpan))
            {
                return TimeSpan.Parse(rawValue.ToString()!, _options.FormatProvider);
            }

            if (underlying == typeof(Uri))
            {
                return new Uri(rawValue.ToString()!, UriKind.RelativeOrAbsolute);
            }

            return Convert.ChangeType(rawValue, underlying, _options.FormatProvider);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or ArgumentException or OverflowException)
        {
            throw new InvalidOperationException(
                $"Failed to convert value '{rawValue}' ({rawValue.GetType().Name}) to '{targetType.Name}' for member '{memberName}'.",
                ex);
        }
    }

    private bool TryFindColumnKey(
        string memberName,
        IEnumerable<string> columns,
        IReadOnlyDictionary<string, string> lookup,
        out string? matchedColumn)
    {
        if (lookup.TryGetValue(memberName, out matchedColumn))
        {
            return true;
        }

        string snake = _options.NameMapper.ToSnakeCase(memberName);
        if (lookup.TryGetValue(snake, out matchedColumn))
        {
            return true;
        }

        StringComparer comparer = _options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        foreach (string column in columns)
        {
            string normalized = _options.NameMapper.ToPascalCase(column);
            if (comparer.Equals(normalized, memberName))
            {
                matchedColumn = column;
                return true;
            }
        }

        matchedColumn = null;
        return false;
    }

    private static TypeBindingPlan BuildBindingPlan(Type type)
    {
        ConstructorInfo[] constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        ConstructorInfo? parameterless = constructors.FirstOrDefault(c => c.GetParameters().Length == 0);
        ConstructorInfo? bestParamCtor = constructors
            .Where(c => c.GetParameters().Length > 0)
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();

        ConstructorInfo? chosenCtor = parameterless is not null ? null : bestParamCtor;
        ParameterInfo[] ctorParams = chosenCtor?.GetParameters() ?? [];
        var ctorParamNames = new HashSet<string>(
            ctorParams.Select(p => p.Name ?? string.Empty),
            StringComparer.OrdinalIgnoreCase);

        PropertyInfo[] properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo[] writable = properties.Where(p => p.CanWrite && p.GetIndexParameters().Length == 0).ToArray();
        PropertyInfo[] readable = properties.Where(p => p.CanRead && p.GetIndexParameters().Length == 0).ToArray();

        return new TypeBindingPlan(chosenCtor, ctorParams, ctorParamNames, parameterless, writable, readable);
    }

    private static bool IsNullableOrReference(Type type) =>
        !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

    private static object? GetDefaultValue(Type type) =>
        type.IsValueType ? Activator.CreateInstance(type) : null;

    private sealed record TypeBindingPlan(
        ConstructorInfo? Constructor,
        ParameterInfo[] ConstructorParameters,
        HashSet<string> ConstructorParamNames,
        ConstructorInfo? ParameterlessConstructor,
        PropertyInfo[] WritableProperties,
        PropertyInfo[] ReadableProperties);
}
