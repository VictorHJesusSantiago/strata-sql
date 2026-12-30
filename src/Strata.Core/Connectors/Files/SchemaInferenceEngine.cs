using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Connectors.Files;

public enum InferredColumnType
{
    Null,
    Boolean,
    Integer,
    Double,
    DateOnly,
    DateTime,
    Guid,
    String
}

public sealed record InferredColumnSchema(
    string Name,
    InferredColumnType DataType,
    bool Nullable,
    long NonNullCount,
    long NullCount,
    int MaxLength,
    IReadOnlyList<string> SampleValues);

public sealed class SchemaInferenceEngine
{
    private static readonly string[] IsoDateFormats = ["yyyy-MM-dd", "yyyy/MM/dd"];
    private readonly int _sampleLimit;
    private readonly bool _treatEmptyAsNull;
    private readonly HashSet<string> _nullTokens;
    private readonly CultureInfo _culture;

    public SchemaInferenceEngine(
        int sampleLimit = 5,
        bool treatEmptyAsNull = true,
        IEnumerable<string>? nullTokens = null,
        CultureInfo? culture = null)
    {
        if (sampleLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleLimit), "sampleLimit cannot be negative.");
        }

        _sampleLimit = sampleLimit;
        _treatEmptyAsNull = treatEmptyAsNull;
        _culture = culture ?? CultureInfo.InvariantCulture;
        _nullTokens = new HashSet<string>(
            nullTokens ?? ["null", "NULL", "NaN", "N/A"],
            StringComparer.Ordinal);
    }

    public IReadOnlyList<InferredColumnSchema> InferFromRows(
        IReadOnlyList<string> columnNames,
        IEnumerable<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(columnNames);
        ArgumentNullException.ThrowIfNull(rows);

        var accumulators = new ColumnAccumulator[columnNames.Count];
        for (int i = 0; i < columnNames.Count; i++)
        {
            accumulators[i] = new ColumnAccumulator(columnNames[i], _sampleLimit);
        }

        foreach (IReadOnlyList<string?> row in rows)
        {
            for (int i = 0; i < accumulators.Length; i++)
            {
                string? cell = i < row.Count ? row[i] : null;
                if (IsNullToken(cell))
                {
                    accumulators[i].ObserveNull();
                }
                else
                {
                    string text = cell!;
                    accumulators[i].Observe(ClassifyString(text), text);
                }
            }
        }

        return accumulators.Select(a => a.Build()).ToList();
    }

    public IReadOnlyList<InferredColumnSchema> InferFromObjects(
        IEnumerable<IReadOnlyDictionary<string, object?>> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var accumulators = new Dictionary<string, ColumnAccumulator>(StringComparer.Ordinal);
        long recordCount = 0;

        foreach (IReadOnlyDictionary<string, object?> record in records)
        {
            recordCount++;
            foreach ((string key, object? value) in record)
            {
                if (!accumulators.TryGetValue(key, out ColumnAccumulator? acc))
                {
                    acc = new ColumnAccumulator(key, _sampleLimit);
                    for (long missing = 0; missing < recordCount - 1; missing++)
                    {
                        acc.ObserveNull();
                    }

                    accumulators[key] = acc;
                }

                ObserveObjectValue(acc, value);
            }

            foreach (ColumnAccumulator acc in accumulators.Values)
            {
                if (acc.TotalCount < recordCount)
                {
                    acc.ObserveNull();
                }
            }
        }

        return accumulators.Values.Select(a => a.Build()).ToList();
    }

    public InferredColumnType ClassifyString(string value)
    {
        if (IsNullToken(value))
        {
            return InferredColumnType.Null;
        }

        string trimmed = value.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return InferredColumnType.Boolean;
        }

        if (HasLeadingZeroIntegerPattern(trimmed))
        {
            return InferredColumnType.String;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, _culture, out _))
        {
            return InferredColumnType.Integer;
        }

        if (double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, _culture, out double d) &&
            double.IsFinite(d))
        {
            return InferredColumnType.Double;
        }

        if (Guid.TryParse(trimmed, out _))
        {
            return InferredColumnType.Guid;
        }

        if (DateOnly.TryParseExact(trimmed, IsoDateFormats, _culture, DateTimeStyles.None, out _))
        {
            return InferredColumnType.DateOnly;
        }

        if (DateTimeOffset.TryParse(trimmed, _culture, DateTimeStyles.AssumeUniversal, out _))
        {
            return InferredColumnType.DateTime;
        }

        return InferredColumnType.String;
    }

    public static InferredColumnType Widen(InferredColumnType current, InferredColumnType incoming)
    {
        if (current == InferredColumnType.Null)
        {
            return incoming;
        }

        if (incoming == InferredColumnType.Null || current == incoming)
        {
            return current;
        }

        if ((current == InferredColumnType.Integer && incoming == InferredColumnType.Double) ||
            (current == InferredColumnType.Double && incoming == InferredColumnType.Integer))
        {
            return InferredColumnType.Double;
        }

        if ((current == InferredColumnType.DateOnly && incoming == InferredColumnType.DateTime) ||
            (current == InferredColumnType.DateTime && incoming == InferredColumnType.DateOnly))
        {
            return InferredColumnType.DateTime;
        }

        return InferredColumnType.String;
    }

    private void ObserveObjectValue(ColumnAccumulator acc, object? value)
    {
        switch (value)
        {
            case null:
                acc.ObserveNull();
                break;
            case bool b:
                acc.Observe(InferredColumnType.Boolean, b ? "true" : "false");
                break;
            case byte or sbyte or short or ushort or int or uint or long:
                acc.Observe(InferredColumnType.Integer, Convert.ToString(value, _culture) ?? string.Empty);
                break;
            case float or double or decimal:
                acc.Observe(InferredColumnType.Double, Convert.ToString(value, _culture) ?? string.Empty);
                break;
            case DateOnly d:
                acc.Observe(InferredColumnType.DateOnly, d.ToString("yyyy-MM-dd", _culture));
                break;
            case DateTime or DateTimeOffset:
                acc.Observe(InferredColumnType.DateTime, Convert.ToString(value, _culture) ?? string.Empty);
                break;
            case Guid g:
                acc.Observe(InferredColumnType.Guid, g.ToString());
                break;
            case string s:
                if (IsNullToken(s))
                {
                    acc.ObserveNull();
                }
                else
                {
                    acc.Observe(ClassifyString(s), s);
                }

                break;
            default:
                acc.Observe(InferredColumnType.String, value.ToString() ?? string.Empty);
                break;
        }
    }

    private bool IsNullToken(string? value)
    {
        if (value is null)
        {
            return true;
        }

        if (_treatEmptyAsNull && value.Trim().Length == 0)
        {
            return true;
        }

        return _nullTokens.Contains(value.Trim());
    }

    private static bool HasLeadingZeroIntegerPattern(string value)
    {
        int start = value.Length > 0 && (value[0] == '+' || value[0] == '-') ? 1 : 0;
        int digitCount = value.Length - start;
        if (digitCount <= 1 || value[start] != '0')
        {
            return false;
        }

        for (int i = start + 1; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ColumnAccumulator(string name, int sampleLimit)
    {
        private readonly HashSet<string> _seenSamples = new(StringComparer.Ordinal);
        private readonly List<string> _samples = [];
        private InferredColumnType _type = InferredColumnType.Null;
        private long _nonNull;
        private long _nulls;
        private int _maxLength;

        public long TotalCount => _nonNull + _nulls;

        public void ObserveNull()
        {
            _nulls++;
        }

        public void Observe(InferredColumnType incoming, string text)
        {
            _nonNull++;
            _type = Widen(_type, incoming);
            if (text.Length > _maxLength)
            {
                _maxLength = text.Length;
            }

            if (_samples.Count < sampleLimit && _seenSamples.Add(text))
            {
                _samples.Add(text);
            }
        }

        public InferredColumnSchema Build()
        {
            bool nullable = _nulls > 0 || _nonNull == 0;
            return new InferredColumnSchema(name, _type, nullable, _nonNull, _nulls, _maxLength, _samples.ToList());
        }
    }
}
