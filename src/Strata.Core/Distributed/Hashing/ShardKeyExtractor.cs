using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Core.Distributed.Hashing;

public enum ShardKeyFormat
{
    CanonicalString,
    DelimiterSeparated,
    LengthPrefixedBinary
}

public sealed class ShardKeySpec
{
    public ShardKeySpec(
        IReadOnlyList<string> keyColumns,
        ShardKeyFormat format = ShardKeyFormat.DelimiterSeparated,
        string delimiter = "|",
        bool caseInsensitiveStrings = false,
        bool allowNullComponents = true)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);
        if (keyColumns.Count == 0)
        {
            throw new ArgumentException("At least one shard key column must be specified.", nameof(keyColumns));
        }

        if (string.IsNullOrEmpty(delimiter))
        {
            throw new ArgumentException("Delimiter must not be null or empty.", nameof(delimiter));
        }

        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        List<string> validated = new(keyColumns.Count);
        foreach (string column in keyColumns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(column);
            string trimmed = column.Trim();
            if (!unique.Add(trimmed))
            {
                throw new ArgumentException($"Duplicate shard key column '{trimmed}'.", nameof(keyColumns));
            }

            validated.Add(trimmed);
        }

        KeyColumns = validated.AsReadOnly();
        Format = format;
        Delimiter = delimiter;
        CaseInsensitiveStrings = caseInsensitiveStrings;
        AllowNullComponents = allowNullComponents;
    }

    public IReadOnlyList<string> KeyColumns { get; }

    public ShardKeyFormat Format { get; }

    public string Delimiter { get; }

    public bool CaseInsensitiveStrings { get; }

    public bool AllowNullComponents { get; }
}

public sealed class ShardKeyExtractor
{
    private const string NullSentinel = "\u0000NULL";
    private const byte TagNull = 0;
    private const byte TagBool = 1;
    private const byte TagInt64 = 2;
    private const byte TagUInt64 = 3;
    private const byte TagDouble = 4;
    private const byte TagDecimal = 5;
    private const byte TagString = 6;
    private const byte TagBinary = 7;
    private const byte TagDateTimeTicks = 8;
    private const byte TagGuid = 9;
    private const byte TagTimeSpanTicks = 10;

    private readonly ShardKeySpec _spec;

    public ShardKeyExtractor(ShardKeySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        _spec = spec;
    }

    public ShardKeySpec Spec => _spec;

    public string ExtractKey(IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        object?[] values = ExtractColumnValues(row);
        return ExtractFromValues(values);
    }

    public byte[] ExtractKeyBytes(IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        object?[] values = ExtractColumnValues(row);
        return ExtractBytesFromValues(values);
    }

    public ulong ComputeToken(IReadOnlyDictionary<string, object?> row)
    {
        byte[] bytes = ExtractKeyBytes(row);
        return ConsistentHashRing.ComputeHash(bytes);
    }

    public string ExtractFromValues(params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateArity(values.Length);

        if (_spec.Format == ShardKeyFormat.LengthPrefixedBinary)
        {
            return Convert.ToHexString(ExtractBytesFromValues(values));
        }

        StringBuilder builder = new();
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(_spec.Format == ShardKeyFormat.CanonicalString ? ":" : _spec.Delimiter);
            }

            string normalized = FormatComponentAsString(values[i]);
            if (_spec.Format == ShardKeyFormat.DelimiterSeparated)
            {
                normalized = EscapeDelimiter(normalized, _spec.Delimiter);
            }
            else if (_spec.Format == ShardKeyFormat.CanonicalString)
            {
                normalized = $"{normalized.Length}:{normalized}";
            }

            builder.Append(normalized);
        }

        return builder.ToString();
    }

    public byte[] ExtractBytesFromValues(params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateArity(values.Length);

        if (_spec.Format != ShardKeyFormat.LengthPrefixedBinary)
        {
            return Encoding.UTF8.GetBytes(ExtractFromValues(values));
        }

        using MemoryStream stream = new();
        Span<byte> lengthBuffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBuffer, values.Length);
        stream.Write(lengthBuffer);

        foreach (object? value in values)
        {
            WriteBinaryComponent(stream, value);
        }

        return stream.ToArray();
    }

    private object?[] ExtractColumnValues(IReadOnlyDictionary<string, object?> row)
    {
        object?[] values = new object?[_spec.KeyColumns.Count];
        for (int i = 0; i < _spec.KeyColumns.Count; i++)
        {
            string column = _spec.KeyColumns[i];
            if (!row.TryGetValue(column, out object? value))
            {
                throw new KeyNotFoundException($"Row is missing required shard key column '{column}'.");
            }

            if (value is null && !_spec.AllowNullComponents)
            {
                throw new InvalidOperationException($"Shard key column '{column}' cannot be null.");
            }

            values[i] = value;
        }

        return values;
    }

    private void ValidateArity(int providedCount)
    {
        if (providedCount != _spec.KeyColumns.Count)
        {
            throw new ArgumentException(
                $"Expected {_spec.KeyColumns.Count} shard key component(s), but received {providedCount}.");
        }
    }

    private string FormatComponentAsString(object? value)
    {
        if (value is null)
        {
            if (!_spec.AllowNullComponents)
            {
                throw new InvalidOperationException("Null shard key components are not permitted by this spec.");
            }

            return NullSentinel;
        }

        return value switch
        {
            bool b => b ? "1" : "0",
            sbyte or byte or short or ushort or int or uint or long =>
                Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            ulong ul => ul.ToString(CultureInfo.InvariantCulture),
            float f => NormalizeFloat(f),
            double d => NormalizeDouble(d),
            decimal m => m.ToString("G29", CultureInfo.InvariantCulture),
            DateTime dt => NormalizeDateTime(dt).ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            TimeSpan ts => ts.Ticks.ToString(CultureInfo.InvariantCulture),
            Guid g => g.ToString("N"),
            string s => _spec.CaseInsensitiveStrings ? s.ToLowerInvariant() : s,
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => throw new NotSupportedException($"Unsupported shard key component type '{value.GetType().FullName}'.")
        };
    }

    private void WriteBinaryComponent(Stream stream, object? value)
    {
        if (value is null)
        {
            if (!_spec.AllowNullComponents)
            {
                throw new InvalidOperationException("Null shard key components are not permitted by this spec.");
            }

            stream.WriteByte(TagNull);
            return;
        }

        Span<byte> buf8 = stackalloc byte[8];
        switch (value)
        {
            case bool b:
                stream.WriteByte(TagBool);
                stream.WriteByte(b ? (byte)1 : (byte)0);
                break;
            case sbyte or byte or short or ushort or int or uint or long:
                stream.WriteByte(TagInt64);
                BinaryPrimitives.WriteInt64LittleEndian(buf8, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                stream.Write(buf8);
                break;
            case ulong ul:
                stream.WriteByte(TagUInt64);
                BinaryPrimitives.WriteUInt64LittleEndian(buf8, ul);
                stream.Write(buf8);
                break;
            case float f:
                stream.WriteByte(TagDouble);
                double fd = f == 0.0f ? 0.0 : f;
                BinaryPrimitives.WriteDoubleLittleEndian(buf8, fd);
                stream.Write(buf8);
                break;
            case double d:
                stream.WriteByte(TagDouble);
                double nd = d == 0.0 ? 0.0 : d;
                BinaryPrimitives.WriteDoubleLittleEndian(buf8, nd);
                stream.Write(buf8);
                break;
            case decimal m:
                WriteTaggedBytes(stream, TagDecimal, Encoding.UTF8.GetBytes(m.ToString("G29", CultureInfo.InvariantCulture)));
                break;
            case string s:
                string normalized = _spec.CaseInsensitiveStrings ? s.ToLowerInvariant() : s;
                WriteTaggedBytes(stream, TagString, Encoding.UTF8.GetBytes(normalized));
                break;
            case byte[] bytes:
                WriteTaggedBytes(stream, TagBinary, bytes);
                break;
            case DateTime dt:
                stream.WriteByte(TagDateTimeTicks);
                BinaryPrimitives.WriteInt64LittleEndian(buf8, NormalizeDateTime(dt).Ticks);
                stream.Write(buf8);
                break;
            case DateTimeOffset dto:
                stream.WriteByte(TagDateTimeTicks);
                BinaryPrimitives.WriteInt64LittleEndian(buf8, dto.ToUniversalTime().Ticks);
                stream.Write(buf8);
                break;
            case TimeSpan ts:
                stream.WriteByte(TagTimeSpanTicks);
                BinaryPrimitives.WriteInt64LittleEndian(buf8, ts.Ticks);
                stream.Write(buf8);
                break;
            case Guid g:
                Span<byte> guidBytes = stackalloc byte[16];
                g.TryWriteBytes(guidBytes);
                stream.WriteByte(TagGuid);
                stream.Write(guidBytes);
                break;
            default:
                throw new NotSupportedException($"Unsupported shard key component type '{value.GetType().FullName}'.");
        }
    }

    private static void WriteTaggedBytes(Stream stream, byte tag, ReadOnlySpan<byte> payload)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        stream.WriteByte(tag);
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        stream.Write(lenBuf);
        stream.Write(payload);
    }

    private static string NormalizeFloat(float value)
    {
        if (float.IsNaN(value))
        {
            return "NaN";
        }

        return value == 0.0f ? "0" : value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string NormalizeDouble(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        return value == 0.0 ? "0" : value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static DateTime NormalizeDateTime(DateTime value)
    {
        return value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Local
                ? value.ToUniversalTime()
                : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    private static string EscapeDelimiter(string value, string delimiter)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(delimiter, "\\" + delimiter, StringComparison.Ordinal);
    }
}
