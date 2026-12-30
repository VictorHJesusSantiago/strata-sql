using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Connectors.Etl;

public enum TransformOp
{
    Copy,
    Rename,
    Constant,
    Trim,
    Upper,
    Lower,
    Coalesce,
    DefaultIfEmpty,
    CastInt,
    CastDouble,
    CastDecimal,
    CastBool,
    CastDateTime,
    Replace,
    Substring,
    Concat
}

public sealed record TransformRule
{
    public required string TargetColumn { get; init; }
    public TransformOp Operation { get; init; } = TransformOp.Copy;
    public string? SourceColumn { get; init; }
    public IReadOnlyList<string>? SourceColumns { get; init; }
    public object? Argument { get; init; }
    public string? SecondaryArgument { get; init; }
    public bool Required { get; init; }
    public int? StartIndex { get; init; }
    public int? Length { get; init; }
}

public sealed record RowTransformResult(
    bool Succeeded,
    Dictionary<string, object?> OutputRow,
    IReadOnlyList<string> Errors);

public sealed class TransformRuleMapper
{
    private readonly List<TransformRule> _rules = new();
    private readonly bool _keepUnmappedColumns;
    private readonly StringComparer _comparer;

    public TransformRuleMapper(bool keepUnmappedColumns = false, bool caseInsensitive = true)
    {
        _keepUnmappedColumns = keepUnmappedColumns;
        _comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    public IReadOnlyList<TransformRule> Rules => _rules;

    public TransformRuleMapper AddRule(TransformRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(rule.TargetColumn))
        {
            throw new ArgumentException("TargetColumn must be non-empty.", nameof(rule));
        }

        if (rule.Operation is TransformOp.Coalesce or TransformOp.Concat)
        {
            if (rule.SourceColumns is null || rule.SourceColumns.Count == 0)
            {
                throw new ArgumentException($"Operation {rule.Operation} requires SourceColumns.", nameof(rule));
            }
        }
        else if (rule.Operation != TransformOp.Constant && string.IsNullOrWhiteSpace(rule.SourceColumn))
        {
            if (string.IsNullOrWhiteSpace(rule.TargetColumn))
            {
                throw new ArgumentException("SourceColumn or TargetColumn is required.", nameof(rule));
            }
        }

        _rules.Add(rule);
        return this;
    }

    public RowTransformResult Transform(IReadOnlyDictionary<string, object?> inputRow)
    {
        ArgumentNullException.ThrowIfNull(inputRow);

        var output = new Dictionary<string, object?>(_comparer);
        var errors = new List<string>();
        var mappedSources = new HashSet<string>(_comparer);

        for (int i = 0; i < _rules.Count; i++)
        {
            TransformRule rule = _rules[i];
            if (rule.SourceColumn is not null)
            {
                mappedSources.Add(rule.SourceColumn);
            }

            if (rule.SourceColumns is not null)
            {
                for (int s = 0; s < rule.SourceColumns.Count; s++)
                {
                    mappedSources.Add(rule.SourceColumns[s]);
                }
            }

            try
            {
                object? value = EvaluateRule(rule, inputRow);
                if (rule.Required && IsMissing(value))
                {
                    errors.Add($"Target column '{rule.TargetColumn}' is required but resolved to null/empty.");
                    continue;
                }

                output[rule.TargetColumn] = value;
            }
            catch (Exception ex)
            {
                errors.Add($"Rule for '{rule.TargetColumn}' ({rule.Operation}) failed: {ex.Message}");
            }
        }

        if (_keepUnmappedColumns)
        {
            foreach (var pair in inputRow)
            {
                if (!mappedSources.Contains(pair.Key) && !output.ContainsKey(pair.Key))
                {
                    output[pair.Key] = pair.Value;
                }
            }
        }

        return new RowTransformResult(errors.Count == 0, output, errors);
    }

    public IReadOnlyList<RowTransformResult> TransformMany(IEnumerable<IReadOnlyDictionary<string, object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var results = new List<RowTransformResult>();
        foreach (var row in rows)
        {
            results.Add(Transform(row));
        }

        return results;
    }

    private static object? EvaluateRule(TransformRule rule, IReadOnlyDictionary<string, object?> row)
    {
        string sourceKey = rule.SourceColumn ?? rule.TargetColumn;
        row.TryGetValue(sourceKey, out object? raw);

        return rule.Operation switch
        {
            TransformOp.Copy or TransformOp.Rename => raw,
            TransformOp.Constant => rule.Argument,
            TransformOp.Trim => raw is null ? null : ConvertToString(raw).Trim(),
            TransformOp.Upper => raw is null ? null : ConvertToString(raw).ToUpperInvariant(),
            TransformOp.Lower => raw is null ? null : ConvertToString(raw).ToLowerInvariant(),
            TransformOp.Coalesce => EvaluateCoalesce(rule.SourceColumns!, row),
            TransformOp.DefaultIfEmpty => IsMissing(raw) ? rule.Argument : raw,
            TransformOp.CastInt => CastToInt(raw),
            TransformOp.CastDouble => CastToDouble(raw),
            TransformOp.CastDecimal => CastToDecimal(raw),
            TransformOp.CastBool => CastToBool(raw),
            TransformOp.CastDateTime => CastToDateTime(raw),
            TransformOp.Replace => ApplyReplace(raw, rule.Argument, rule.SecondaryArgument),
            TransformOp.Substring => ApplySubstring(raw, rule.StartIndex ?? 0, rule.Length),
            TransformOp.Concat => EvaluateConcat(rule.SourceColumns!, row, rule.Argument as string ?? string.Empty),
            _ => throw new NotSupportedException($"Unsupported transform operation: {rule.Operation}")
        };
    }

    private static object? EvaluateCoalesce(IReadOnlyList<string> columns, IReadOnlyDictionary<string, object?> row)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (row.TryGetValue(columns[i], out object? value) && !IsMissing(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string EvaluateConcat(IReadOnlyList<string> columns, IReadOnlyDictionary<string, object?> row, string separator)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(separator);
            }

            if (row.TryGetValue(columns[i], out object? value) && value is not null)
            {
                sb.Append(ConvertToString(value));
            }
        }

        return sb.ToString();
    }

    private static int? CastToInt(object? raw)
    {
        if (IsMissing(raw))
        {
            return null;
        }

        return raw switch
        {
            int i => i,
            long l => checked((int)l),
            double d => checked((int)Math.Round(d, MidpointRounding.AwayFromZero)),
            decimal m => checked((int)Math.Round(m, MidpointRounding.AwayFromZero)),
            _ => int.Parse(ConvertToString(raw).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture)
        };
    }

    private static double? CastToDouble(object? raw)
    {
        if (IsMissing(raw))
        {
            return null;
        }

        return raw switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            _ => double.Parse(ConvertToString(raw).Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture)
        };
    }

    private static decimal? CastToDecimal(object? raw)
    {
        if (IsMissing(raw))
        {
            return null;
        }

        return raw switch
        {
            decimal m => m,
            int i => i,
            long l => l,
            double d => Convert.ToDecimal(d, CultureInfo.InvariantCulture),
            _ => decimal.Parse(ConvertToString(raw).Trim(), NumberStyles.Number, CultureInfo.InvariantCulture)
        };
    }

    private static bool? CastToBool(object? raw)
    {
        if (IsMissing(raw))
        {
            return null;
        }

        if (raw is bool b)
        {
            return b;
        }

        string text = ConvertToString(raw).Trim().ToLowerInvariant();
        return text switch
        {
            "true" or "1" or "yes" or "y" => true,
            "false" or "0" or "no" or "n" => false,
            _ => throw new FormatException($"Cannot parse '{text}' as boolean.")
        };
    }

    private static DateTimeOffset? CastToDateTime(object? raw)
    {
        if (IsMissing(raw))
        {
            return null;
        }

        return raw switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(dt),
            _ => DateTimeOffset.Parse(ConvertToString(raw).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        };
    }

    private static string? ApplyReplace(object? raw, object? oldVal, string? newVal)
    {
        if (raw is null)
        {
            return null;
        }

        string oldText = oldVal as string ?? throw new ArgumentException("Replace requires string Argument.");
        return ConvertToString(raw).Replace(oldText, newVal ?? string.Empty, StringComparison.Ordinal);
    }

    private static string? ApplySubstring(object? raw, int startIndex, int? length)
    {
        if (raw is null)
        {
            return null;
        }

        string text = ConvertToString(raw);
        if (startIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startIndex), startIndex, "StartIndex cannot be negative.");
        }

        if (startIndex >= text.Length)
        {
            return string.Empty;
        }

        int available = text.Length - startIndex;
        int take = length is null ? available : Math.Min(Math.Max(length.Value, 0), available);
        return text.Substring(startIndex, take);
    }

    private static string ConvertToString(object? value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool IsMissing(object? value) =>
        value is null || (value is string s && string.IsNullOrWhiteSpace(s));
}
