using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Connectors.Fdw;

public enum ExternalColumnType
{
    String,
    Int64,
    Double,
    Decimal,
    Boolean,
    DateTime,
    DateOnly,
    Binary,
    Json
}

public sealed record ForeignColumnMapping(
    string LocalName,
    string RemoteName,
    ExternalColumnType DataType,
    int Ordinal,
    bool IsNullable = true,
    string? DefaultValue = null,
    string? FormatPattern = null);

public sealed class ForeignTableSchemaMap
{
    private readonly Dictionary<string, ForeignColumnMapping> _byLocal = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ForeignColumnMapping> _byRemote = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _nullMarkers;

    public string TableName { get; }
    public string ServerName { get; }

    public ForeignTableSchemaMap(
        string tableName,
        string serverName,
        IEnumerable<string>? nullMarkers = null)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (string.IsNullOrWhiteSpace(serverName))
        {
            throw new ArgumentException("Server name cannot be null or whitespace.", nameof(serverName));
        }

        TableName = tableName.Trim();
        ServerName = serverName.Trim();
        _nullMarkers = new HashSet<string>(
            nullMarkers ?? ["", "NULL", "null", "\\N"],
            StringComparer.Ordinal);
    }

    public IReadOnlyList<ForeignColumnMapping> Columns =>
        _byLocal.Values.OrderBy(c => c.Ordinal).ThenBy(c => c.LocalName, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyCollection<string> NullMarkers => _nullMarkers;

    public void AddColumn(ForeignColumnMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (string.IsNullOrWhiteSpace(mapping.LocalName))
        {
            throw new ArgumentException("Local column name cannot be null or whitespace.", nameof(mapping));
        }

        if (string.IsNullOrWhiteSpace(mapping.RemoteName))
        {
            throw new ArgumentException("Remote column name cannot be null or whitespace.", nameof(mapping));
        }

        if (mapping.Ordinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mapping), "Column ordinal must be non-negative.");
        }

        string localKey = mapping.LocalName.Trim();
        string remoteKey = mapping.RemoteName.Trim();
        if (_byLocal.ContainsKey(localKey))
        {
            throw new InvalidOperationException($"Local column '{localKey}' is already mapped in table '{TableName}'.");
        }

        if (_byRemote.ContainsKey(remoteKey))
        {
            throw new InvalidOperationException($"Remote column '{remoteKey}' is already mapped in table '{TableName}'.");
        }

        ForeignColumnMapping normalized = mapping with { LocalName = localKey, RemoteName = remoteKey };
        _byLocal[localKey] = normalized;
        _byRemote[remoteKey] = normalized;
    }

    public bool RemoveColumn(string localName)
    {
        if (string.IsNullOrWhiteSpace(localName))
        {
            return false;
        }

        if (!_byLocal.Remove(localName.Trim(), out ForeignColumnMapping? removed))
        {
            return false;
        }

        _byRemote.Remove(removed.RemoteName);
        return true;
    }

    public bool TryGetByLocalName(string localName, out ForeignColumnMapping? mapping)
    {
        if (string.IsNullOrWhiteSpace(localName))
        {
            mapping = null;
            return false;
        }

        return _byLocal.TryGetValue(localName.Trim(), out mapping);
    }

    public bool TryGetByRemoteName(string remoteName, out ForeignColumnMapping? mapping)
    {
        if (string.IsNullOrWhiteSpace(remoteName))
        {
            mapping = null;
            return false;
        }

        return _byRemote.TryGetValue(remoteName.Trim(), out mapping);
    }

    public IReadOnlyList<string> TranslateProjection(IEnumerable<string> localColumns)
    {
        ArgumentNullException.ThrowIfNull(localColumns);
        List<string> remoteNames = [];
        foreach (string local in localColumns)
        {
            if (!TryGetByLocalName(local, out ForeignColumnMapping? mapping) || mapping is null)
            {
                throw new KeyNotFoundException($"Column '{local}' is not mapped in foreign table '{TableName}'.");
            }

            remoteNames.Add(mapping.RemoteName);
        }

        return remoteNames;
    }

    public object? CoerceValue(string localName, string? rawValue)
    {
        if (!TryGetByLocalName(localName, out ForeignColumnMapping? mapping) || mapping is null)
        {
            throw new KeyNotFoundException($"Column '{localName}' is not mapped in foreign table '{TableName}'.");
        }

        string? candidate = rawValue;
        if (candidate is null || _nullMarkers.Contains(candidate))
        {
            if (mapping.DefaultValue is not null)
            {
                candidate = mapping.DefaultValue;
            }
            else if (mapping.IsNullable)
            {
                return null;
            }
            else
            {
                throw new FormatException($"Non-nullable column '{mapping.LocalName}' received a null value.");
            }
        }

        return ParseTypedValue(mapping, candidate);
    }

    public IReadOnlyList<string> ValidateRow(IReadOnlyDictionary<string, string?> remoteRow)
    {
        ArgumentNullException.ThrowIfNull(remoteRow);
        List<string> errors = [];

        foreach (ForeignColumnMapping column in Columns)
        {
            if (!remoteRow.TryGetValue(column.RemoteName, out string? rawValue))
            {
                if (!column.IsNullable && column.DefaultValue is null)
                {
                    errors.Add($"Missing required remote column '{column.RemoteName}' for '{column.LocalName}'.");
                }
                continue;
            }

            try
            {
                _ = CoerceValue(column.LocalName, rawValue);
            }
            catch (FormatException ex)
            {
                errors.Add($"Column '{column.LocalName}': {ex.Message}");
            }
        }

        return errors;
    }

    public IReadOnlyDictionary<string, string?> ToRemoteDictionary(IReadOnlyDictionary<string, object?> localRow)
    {
        ArgumentNullException.ThrowIfNull(localRow);
        Dictionary<string, string?> remote = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, object?> pair in localRow)
        {
            if (!TryGetByLocalName(pair.Key, out ForeignColumnMapping? mapping) || mapping is null)
            {
                throw new KeyNotFoundException($"Column '{pair.Key}' is not mapped in foreign table '{TableName}'.");
            }

            remote[mapping.RemoteName] = FormatTypedValue(mapping, pair.Value);
        }

        return remote;
    }

    private static object ParseTypedValue(ForeignColumnMapping mapping, string raw)
    {
        return mapping.DataType switch
        {
            ExternalColumnType.String or ExternalColumnType.Json => raw,
            ExternalColumnType.Int64 => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)
                ? l
                : throw new FormatException($"Cannot parse '{raw}' as Int64."),
            ExternalColumnType.Double => double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d)
                ? d
                : throw new FormatException($"Cannot parse '{raw}' as Double."),
            ExternalColumnType.Decimal => decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal m)
                ? m
                : throw new FormatException($"Cannot parse '{raw}' as Decimal."),
            ExternalColumnType.Boolean => ParseBoolean(raw),
            ExternalColumnType.DateTime => ParseDateTime(raw, mapping.FormatPattern),
            ExternalColumnType.DateOnly => ParseDateOnly(raw, mapping.FormatPattern),
            ExternalColumnType.Binary => ParseBase64(raw),
            _ => throw new NotSupportedException($"Unsupported column type '{mapping.DataType}'.")
        };
    }

    private static bool ParseBoolean(string raw)
    {
        if (bool.TryParse(raw, out bool b))
        {
            return b;
        }

        return raw.Trim() switch
        {
            "1" or "Y" or "y" or "yes" or "YES" => true,
            "0" or "N" or "n" or "no" or "NO" => false,
            _ => throw new FormatException($"Cannot parse '{raw}' as Boolean.")
        };
    }

    private static DateTime ParseDateTime(string raw, string? formatPattern)
    {
        if (!string.IsNullOrWhiteSpace(formatPattern))
        {
            if (DateTime.TryParseExact(raw, formatPattern, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime exact))
            {
                return exact;
            }
            throw new FormatException($"Cannot parse '{raw}' as DateTime using format '{formatPattern}'.");
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
        {
            return dt;
        }

        throw new FormatException($"Cannot parse '{raw}' as DateTime.");
    }

    private static DateOnly ParseDateOnly(string raw, string? formatPattern)
    {
        if (!string.IsNullOrWhiteSpace(formatPattern))
        {
            if (DateOnly.TryParseExact(raw, formatPattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly exact))
            {
                return exact;
            }
            throw new FormatException($"Cannot parse '{raw}' as DateOnly using format '{formatPattern}'.");
        }

        if (DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d))
        {
            return d;
        }

        throw new FormatException($"Cannot parse '{raw}' as DateOnly.");
    }

    private static byte[] ParseBase64(string raw)
    {
        try
        {
            return Convert.FromBase64String(raw);
        }
        catch (FormatException ex)
        {
            throw new FormatException($"Cannot parse '{raw}' as Base64 binary data.", ex);
        }
    }

    private static string? FormatTypedValue(ForeignColumnMapping mapping, object? value)
    {
        if (value is null)
        {
            return null;
        }

        return value switch
        {
            byte[] bytes => Convert.ToBase64String(bytes),
            DateTime dt => dt.ToString(mapping.FormatPattern ?? "O", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString(mapping.FormatPattern ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(mapping.FormatPattern, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }
}
