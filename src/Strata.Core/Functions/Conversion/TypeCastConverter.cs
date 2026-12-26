using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.DataTypes.Jsonb;
using Strata.Core.DataTypes.Misc;
using Strata.Core.DataTypes.Temporal;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Conversion;

public enum CastTruncationPolicy
{
    Truncate = 1,
    StrictError = 2
}

public sealed record SqlTargetTypeSpec(
    SqlTypeKind Kind,
    int? Length = null,
    byte? Precision = null,
    byte? Scale = null,
    bool IsFixedWidth = false);

/// <summary>
/// Implements SQL CAST, TRY_CAST / SAFE_CAST, and type specification parsing across numeric,
/// boolean, character, binary, bit-string, UUID, temporal, and JSONB data types.
/// </summary>
public sealed class TypeCastConverter
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly TypeCoercionMatrix _coercionMatrix;
    private readonly DecimalFormattingCodec _decimalCodec;
    private readonly NumericOverflowGuard _overflowGuard;
    private readonly Iso8601Parser _isoParser;
    private readonly TimestampUtcConverter _utcConverter;
    private readonly TimeIntervalArithmetic _intervalArithmetic;
    private readonly JsonBinaryEncoder _jsonEncoder;

    public TypeCastConverter()
        : this(
            new TypeCoercionMatrix(),
            new DecimalFormattingCodec(),
            new NumericOverflowGuard(),
            new Iso8601Parser(),
            new TimestampUtcConverter(),
            new TimeIntervalArithmetic(),
            new JsonBinaryEncoder())
    {
    }

    public TypeCastConverter(
        TypeCoercionMatrix coercionMatrix,
        DecimalFormattingCodec decimalCodec,
        NumericOverflowGuard overflowGuard,
        Iso8601Parser isoParser,
        TimestampUtcConverter utcConverter,
        TimeIntervalArithmetic intervalArithmetic,
        JsonBinaryEncoder jsonEncoder)
    {
        _coercionMatrix = coercionMatrix ?? throw new ArgumentNullException(nameof(coercionMatrix));
        _decimalCodec = decimalCodec ?? throw new ArgumentNullException(nameof(decimalCodec));
        _overflowGuard = overflowGuard ?? throw new ArgumentNullException(nameof(overflowGuard));
        _isoParser = isoParser ?? throw new ArgumentNullException(nameof(isoParser));
        _utcConverter = utcConverter ?? throw new ArgumentNullException(nameof(utcConverter));
        _intervalArithmetic = intervalArithmetic ?? throw new ArgumentNullException(nameof(intervalArithmetic));
        _jsonEncoder = jsonEncoder ?? throw new ArgumentNullException(nameof(jsonEncoder));
    }

    public static SqlTargetTypeSpec ParseTargetType(string typeSql)
    {
        if (string.IsNullOrWhiteSpace(typeSql))
        {
            throw new StrataStorageException("ST5301", "Especificação de tipo alvo para CAST não pode ser vazia.");
        }

        string trimmed = typeSql.Trim();
        int openParen = trimmed.IndexOf('(');
        string baseName;
        int[] typeArgs = Array.Empty<int>();

        if (openParen >= 0)
        {
            if (trimmed[^1] != ')')
            {
                throw new StrataStorageException("ST5301", $"Parênteses malformados no tipo SQL '{typeSql}'.");
            }

            baseName = NormalizeWhitespaceUpper(trimmed.Substring(0, openParen));
            string argText = trimmed.Substring(openParen + 1, trimmed.Length - openParen - 2);
            typeArgs = ParseTypeArguments(argText, typeSql);
        }
        else
        {
            baseName = NormalizeWhitespaceUpper(trimmed);
        }

        return BuildTypeSpec(baseName, typeArgs, typeSql);
    }

    public static bool TryParseTargetType(string? typeSql, [NotNullWhen(true)] out SqlTargetTypeSpec? spec)
    {
        if (string.IsNullOrWhiteSpace(typeSql))
        {
            spec = null;
            return false;
        }

        try
        {
            spec = ParseTargetType(typeSql);
            return true;
        }
        catch (StrataStorageException)
        {
            spec = null;
            return false;
        }
    }

    public static SqlTypeKind InferSqlTypeKind(object? value) => value switch
    {
        null => SqlTypeKind.Null,
        bool => SqlTypeKind.Boolean,
        sbyte or byte or short or ushort or int => SqlTypeKind.Int32,
        long => SqlTypeKind.Int64,
        float or double => SqlTypeKind.Float64,
        decimal or Decimal128 => SqlTypeKind.Decimal128,
        string => SqlTypeKind.Text,
        byte[] => SqlTypeKind.Blob,
        BitStringValue => SqlTypeKind.BitString,
        Guid => SqlTypeKind.Uuid,
        SqlDate => SqlTypeKind.Date,
        SqlTime => SqlTypeKind.Time,
        SqlTimestamp => SqlTypeKind.Timestamp,
        DateTimeOffset => SqlTypeKind.TimestampTz,
        SqlInterval => SqlTypeKind.Interval,
        JsonElement or JsonNode => SqlTypeKind.Jsonb,
        _ => throw new StrataStorageException(
            "ST5302",
            $"Tipo CLR '{value.GetType().Name}' não possui mapeamento de tipo SQL para CAST.")
    };

    public object? Cast(
        object? value,
        string targetTypeSql,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        SqlTargetTypeSpec spec = ParseTargetType(targetTypeSql);
        return Cast(value, spec, truncationPolicy);
    }

    public object? Cast(
        object? value,
        SqlTargetTypeSpec targetSpec,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        ArgumentNullException.ThrowIfNull(targetSpec);
        if (value is null)
        {
            return null;
        }

        SqlTypeKind sourceKind = InferSqlTypeKind(value);
        return CastTyped(value, sourceKind, targetSpec, truncationPolicy);
    }

    public object? CastTyped(
        object? value,
        SqlTypeKind sourceKind,
        SqlTargetTypeSpec targetSpec,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        ArgumentNullException.ThrowIfNull(targetSpec);
        if (targetSpec.Kind == SqlTypeKind.Null)
        {
            throw new StrataStorageException("ST5303", "Não é permitido executar CAST para tipo NULL.");
        }
        if (value is null || sourceKind == SqlTypeKind.Null)
        {
            return null;
        }

        if (!_coercionMatrix.CanCoerce(sourceKind, targetSpec.Kind, CoercionContext.Explicit))
        {
            throw new StrataStorageException(
                "ST5303",
                $"CAST explícito de {sourceKind} para {targetSpec.Kind} é proibido.");
        }

        return targetSpec.Kind switch
        {
            SqlTypeKind.Boolean => ConvertToBoolean(value, sourceKind),
            SqlTypeKind.Int32 => ConvertToInt32(value, sourceKind),
            SqlTypeKind.Int64 => ConvertToInt64(value, sourceKind),
            SqlTypeKind.Float64 => ConvertToFloat64(value, sourceKind),
            SqlTypeKind.Decimal128 => ConvertToDecimal128(value, sourceKind, targetSpec),
            SqlTypeKind.Text => ConvertToText(value, sourceKind, targetSpec, truncationPolicy),
            SqlTypeKind.Blob => ConvertToBlob(value, sourceKind),
            SqlTypeKind.BitString => ConvertToBitString(value, sourceKind, targetSpec, truncationPolicy),
            SqlTypeKind.Uuid => ConvertToUuid(value, sourceKind),
            SqlTypeKind.Date => ConvertToDate(value, sourceKind),
            SqlTypeKind.Time => ConvertToTime(value, sourceKind),
            SqlTypeKind.Timestamp => ConvertToTimestamp(value, sourceKind),
            SqlTypeKind.TimestampTz => ConvertToTimestampTz(value, sourceKind),
            SqlTypeKind.Interval => ConvertToInterval(value, sourceKind),
            SqlTypeKind.Jsonb => ConvertToJsonb(value, sourceKind),
            _ => throw new StrataStorageException("ST5303", $"CAST não implementado para tipo alvo {targetSpec.Kind}.")
        };
    }

    public bool TryCast(
        object? value,
        string targetTypeSql,
        out object? result,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        SqlTargetTypeSpec spec = ParseTargetType(targetTypeSql);
        if (value is null)
        {
            result = null;
            return true;
        }

        try
        {
            result = Cast(value, spec, truncationPolicy);
            return true;
        }
        catch (StrataStorageException)
        {
            result = null;
            return false;
        }
        catch (OverflowException)
        {
            result = null;
            return false;
        }
        catch (FormatException)
        {
            result = null;
            return false;
        }
    }

    public DbValue CastDbValue(
        DbValue value,
        string targetTypeSql,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        ArgumentNullException.ThrowIfNull(value);
        SqlTargetTypeSpec spec = ParseTargetType(targetTypeSql);
        ColumnType targetColumnType = TypeCoercionMatrix.ToColumnType(spec.Kind);
        if (value.IsNull)
        {
            return DbValue.Null(targetColumnType);
        }

        object raw = value.Type switch
        {
            ColumnType.Int => value.IntValue,
            ColumnType.Real => value.RealValue,
            ColumnType.Bool => value.BoolValue,
            ColumnType.Text => value.TextValue ?? string.Empty,
            _ => throw new StrataStorageException("ST5302", $"ColumnType '{value.Type}' desconhecido.")
        };

        object? converted = Cast(raw, spec, truncationPolicy);
        if (converted is null)
        {
            return DbValue.Null(targetColumnType);
        }

        return spec.Kind switch
        {
            SqlTypeKind.Int32 => DbValue.FromInt((int)converted),
            SqlTypeKind.Int64 => DbValue.FromInt((long)converted),
            SqlTypeKind.Float64 => DbValue.FromReal((double)converted),
            SqlTypeKind.Boolean => DbValue.FromBool((bool)converted),
            SqlTypeKind.Text => DbValue.FromText((string)converted),
            _ => throw new StrataStorageException("ST5303", $"DbValue não suporta diretamente o tipo {spec.Kind}.")
        };
    }

    public bool TryCastDbValue(
        DbValue value,
        string targetTypeSql,
        out DbValue result,
        CastTruncationPolicy truncationPolicy = CastTruncationPolicy.Truncate)
    {
        ArgumentNullException.ThrowIfNull(value);
        SqlTargetTypeSpec spec = ParseTargetType(targetTypeSql);
        ColumnType targetColumnType = TypeCoercionMatrix.ToColumnType(spec.Kind);

        try
        {
            result = CastDbValue(value, targetTypeSql, truncationPolicy);
            return true;
        }
        catch (StrataStorageException)
        {
            result = DbValue.Null(targetColumnType);
            return false;
        }
    }

    private static int[] ParseTypeArguments(string argText, string fullSql)
    {
        if (string.IsNullOrWhiteSpace(argText))
        {
            throw new StrataStorageException("ST5301", $"Parâmetros vazios no tipo SQL '{fullSql}'.");
        }

        string[] parts = argText.Split(',');
        int[] parsed = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
            {
                throw new StrataStorageException("ST5301", $"Parâmetro numérico inválido '{parts[i]}' em '{fullSql}'.");
            }
            parsed[i] = val;
        }

        return parsed;
    }

    private static SqlTargetTypeSpec BuildTypeSpec(string baseName, int[] args, string fullSql)
    {
        switch (baseName)
        {
            case "BOOL":
            case "BOOLEAN":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Boolean);
            case "INT2":
            case "SMALLINT":
            case "INT":
            case "INT4":
            case "INTEGER":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Int32);
            case "INT8":
            case "BIGINT":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Int64);
            case "REAL":
            case "FLOAT":
            case "FLOAT4":
            case "FLOAT8":
            case "DOUBLE":
            case "DOUBLE PRECISION":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Float64);
            case "DECIMAL":
            case "NUMERIC":
                return BuildDecimalSpec(args, fullSql);
            case "TEXT":
            case "CLOB":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Text);
            case "VARCHAR":
            case "CHARACTER VARYING":
                return BuildLengthStringSpec(args, isFixed: false, fullSql);
            case "CHAR":
            case "CHARACTER":
                return BuildLengthStringSpec(args, isFixed: true, fullSql);
            case "BLOB":
            case "BYTEA":
            case "BINARY":
            case "VARBINARY":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Blob);
            case "BIT":
                return BuildBitSpec(args, isFixed: true, fullSql);
            case "VARBIT":
            case "BIT VARYING":
                return BuildBitSpec(args, isFixed: false, fullSql);
            case "UUID":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Uuid);
            case "DATE":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Date);
            case "TIME":
            case "TIME WITHOUT TIME ZONE":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Time);
            case "TIMESTAMP":
            case "TIMESTAMP WITHOUT TIME ZONE":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Timestamp);
            case "TIMESTAMPTZ":
            case "TIMESTAMP WITH TIME ZONE":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.TimestampTz);
            case "INTERVAL":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Interval);
            case "JSON":
            case "JSONB":
                EnsureArgCount(args, 0, fullSql);
                return new SqlTargetTypeSpec(SqlTypeKind.Jsonb);
            default:
                throw new StrataStorageException("ST5301", $"Tipo SQL desconhecido para CAST: '{fullSql}'.");
        }
    }

    private static SqlTargetTypeSpec BuildDecimalSpec(int[] args, string fullSql)
    {
        if (args.Length == 0)
        {
            return new SqlTargetTypeSpec(SqlTypeKind.Decimal128);
        }
        if (args.Length > 2)
        {
            throw new StrataStorageException("ST5301", $"DECIMAL/NUMERIC aceita no máximo 2 argumentos em '{fullSql}'.");
        }

        int precision = args[0];
        int scale = args.Length == 2 ? args[1] : 0;
        if (precision < 1 || precision > DecimalPrecisionSpec.MaxPrecision || scale < 0 || scale > precision)
        {
            throw new StrataStorageException("ST5301", $"Precisão ou escala inválida em '{fullSql}'.");
        }

        return new SqlTargetTypeSpec(SqlTypeKind.Decimal128, Precision: (byte)precision, Scale: (byte)scale);
    }

    private static SqlTargetTypeSpec BuildLengthStringSpec(int[] args, bool isFixed, string fullSql)
    {
        if (args.Length == 0)
        {
            return isFixed
                ? new SqlTargetTypeSpec(SqlTypeKind.Text, Length: 1, IsFixedWidth: true)
                : new SqlTargetTypeSpec(SqlTypeKind.Text, Length: null, IsFixedWidth: false);
        }
        if (args.Length != 1 || args[0] < 1)
        {
            throw new StrataStorageException("ST5301", $"Especificação de comprimento inválida em '{fullSql}'.");
        }
        return new SqlTargetTypeSpec(SqlTypeKind.Text, Length: args[0], IsFixedWidth: isFixed);
    }

    private static SqlTargetTypeSpec BuildBitSpec(int[] args, bool isFixed, string fullSql)
    {
        if (args.Length == 0)
        {
            return new SqlTargetTypeSpec(SqlTypeKind.BitString, Length: isFixed ? 1 : null, IsFixedWidth: isFixed);
        }
        if (args.Length != 1 || args[0] < 1)
        {
            throw new StrataStorageException("ST5301", $"Comprimento de BIT inválido em '{fullSql}'.");
        }
        return new SqlTargetTypeSpec(SqlTypeKind.BitString, Length: args[0], IsFixedWidth: isFixed);
    }

    private static void EnsureArgCount(int[] args, int expected, string fullSql)
    {
        if (args.Length != expected)
        {
            throw new StrataStorageException("ST5301", $"Tipo '{fullSql}' não aceita parâmetros entre parênteses.");
        }
    }

    private static string NormalizeWhitespaceUpper(string raw)
    {
        string[] tokens = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', tokens).ToUpperInvariant();
    }

    private static bool ConvertToBoolean(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Boolean => (bool)value,
            SqlTypeKind.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0,
            SqlTypeKind.Int64 => (long)value != 0L,
            SqlTypeKind.Text => ParseBooleanText((string)value),
            _ => throw new StrataStorageException("ST5304", $"Não é possível converter {sourceKind} para BOOLEAN.")
        };
    }

    private static bool ParseBooleanText(string raw)
    {
        string norm = raw.Trim().ToUpperInvariant();
        return norm switch
        {
            "TRUE" or "T" or "1" or "YES" or "Y" or "ON" => true,
            "FALSE" or "F" or "0" or "NO" or "N" or "OFF" => false,
            _ => throw new StrataStorageException("ST5304", $"Texto '{raw}' inválido para conversão BOOLEAN.")
        };
    }

    private static int ConvertToInt32(object value, SqlTypeKind sourceKind)
    {
        long v = ConvertToInt64(value, sourceKind);
        if (v < int.MinValue || v > int.MaxValue)
        {
            throw new StrataStorageException("ST5304", $"Valor {v} excede intervalo de INT32.");
        }
        return (int)v;
    }

    private static long ConvertToInt64(object value, SqlTypeKind sourceKind)
    {
        switch (sourceKind)
        {
            case SqlTypeKind.Boolean:
                return (bool)value ? 1L : 0L;
            case SqlTypeKind.Int32:
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case SqlTypeKind.Int64:
                return (long)value;
            case SqlTypeKind.Float64:
                double dbl = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(dbl) || double.IsInfinity(dbl))
                {
                    throw new StrataStorageException("ST5304", "Não é possível converter NaN ou Infinito para inteiro.");
                }
                double trunc = System.Math.Truncate(dbl);
                if (trunc < long.MinValue || trunc >= 9223372036854775808.0)
                {
                    throw new StrataStorageException("ST5304", $"Valor '{dbl}' excede intervalo de INT64.");
                }
                return (long)trunc;
            case SqlTypeKind.Decimal128:
                Decimal128 dec = value is decimal m ? Decimal128Arithmetic.FromDecimal(m) : (Decimal128)value;
                decimal sysDec = Decimal128Arithmetic.ToDecimal(dec);
                decimal truncatedDec = System.Math.Truncate(sysDec);
                if (truncatedDec < long.MinValue || truncatedDec > long.MaxValue)
                {
                    throw new StrataStorageException("ST5304", $"Decimal '{dec}' excede intervalo de INT64.");
                }
                return (long)truncatedDec;
            case SqlTypeKind.BitString:
                return BitStringOperations.ToInt64((BitStringValue)value, signExtend: false);
            case SqlTypeKind.Text:
                string text = ((string)value).Trim();
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedInt))
                {
                    return parsedInt;
                }
                throw new StrataStorageException("ST5304", $"Texto '{value}' inválido para inteiro.");
            default:
                throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para INT64 não suportada.");
        }
    }

    private double ConvertToFloat64(object value, SqlTypeKind sourceKind)
    {
        switch (sourceKind)
        {
            case SqlTypeKind.Float64:
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            case SqlTypeKind.Int32:
            case SqlTypeKind.Int64:
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            case SqlTypeKind.Decimal128:
                Decimal128 dec = value is decimal m ? Decimal128Arithmetic.FromDecimal(m) : (Decimal128)value;
                string canonical = DecimalFormattingCodec.FormatCanonicalValue(dec);
                return double.Parse(canonical, NumberStyles.Float, CultureInfo.InvariantCulture);
            case SqlTypeKind.Text:
                string s = ((string)value).Trim();
                if (double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d))
                {
                    return d;
                }
                throw new StrataStorageException("ST5304", $"Texto '{value}' inválido para DOUBLE PRECISION.");
            default:
                throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para DOUBLE PRECISION não suportada.");
        }
    }

    private Decimal128 ConvertToDecimal128(object value, SqlTypeKind sourceKind, SqlTargetTypeSpec targetSpec)
    {
        DecimalPrecisionSpec? precisionSpec = targetSpec.Precision.HasValue && targetSpec.Scale.HasValue
            ? new DecimalPrecisionSpec(targetSpec.Precision.Value, targetSpec.Scale.Value)
            : null;

        Decimal128 raw = sourceKind switch
        {
            SqlTypeKind.Int32 => Decimal128Arithmetic.FromInt64(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            SqlTypeKind.Int64 => Decimal128Arithmetic.FromInt64((long)value),
            SqlTypeKind.Float64 => _decimalCodec.Parse(
                Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
                precisionSpec,
                new DecimalParseOptions(AllowRoundingOnScaleOverflow: true)),
            SqlTypeKind.Decimal128 => value is decimal m ? Decimal128Arithmetic.FromDecimal(m) : (Decimal128)value,
            SqlTypeKind.Text => _decimalCodec.Parse((string)value, precisionSpec),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para DECIMAL não suportada.")
        };

        if (precisionSpec.HasValue)
        {
            return _overflowGuard.EnforceSpec((BigInteger)raw.Mantissa, raw.Scale, precisionSpec.Value);
        }

        return raw;
    }

    private string ConvertToText(
        object value,
        SqlTypeKind sourceKind,
        SqlTargetTypeSpec targetSpec,
        CastTruncationPolicy truncationPolicy)
    {
        string formatted = sourceKind switch
        {
            SqlTypeKind.Text => (string)value,
            SqlTypeKind.Boolean => (bool)value ? "true" : "false",
            SqlTypeKind.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            SqlTypeKind.Int64 => ((long)value).ToString(CultureInfo.InvariantCulture),
            SqlTypeKind.Float64 => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("G", CultureInfo.InvariantCulture),
            SqlTypeKind.Decimal128 => value is decimal m
                ? DecimalFormattingCodec.FormatCanonicalValue(Decimal128Arithmetic.FromDecimal(m))
                : DecimalFormattingCodec.FormatCanonicalValue((Decimal128)value),
            SqlTypeKind.Blob => BinaryBlobSliceCodec.ToPostgresHex((byte[])value),
            SqlTypeKind.BitString => ((BitStringValue)value).ToBinaryString(),
            SqlTypeKind.Uuid => UuidGeneratorV4AndV7.FormatCanonical((Guid)value),
            SqlTypeKind.Date => ((SqlDate)value).ToIsoString(),
            SqlTypeKind.Time => ((SqlTime)value).ToIsoString(),
            SqlTypeKind.Timestamp => ((SqlTimestamp)value).ToIsoString(),
            SqlTypeKind.TimestampTz => FormatTimestampTz((DateTimeOffset)value),
            SqlTypeKind.Interval => TimeIntervalArithmetic.FormatSqlInterval((SqlInterval)value),
            SqlTypeKind.Jsonb => FormatJsonbValue(value),
            _ => value.ToString() ?? string.Empty
        };

        if (targetSpec.Length.HasValue)
        {
            int limit = targetSpec.Length.Value;
            if (formatted.Length > limit)
            {
                if (truncationPolicy == CastTruncationPolicy.StrictError)
                {
                    throw new StrataStorageException(
                        "ST5305",
                        $"Texto de comprimento {formatted.Length} excede o limite especificado ({limit}).");
                }
                formatted = formatted.Substring(0, limit);
            }
            else if (targetSpec.IsFixedWidth && formatted.Length < limit)
            {
                formatted = formatted.PadRight(limit, ' ');
            }
        }

        return formatted;
    }

    private static byte[] ConvertToBlob(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Blob => (byte[])((byte[])value).Clone(),
            SqlTypeKind.Uuid => UuidGeneratorV4AndV7.ToBigEndianBytes((Guid)value),
            SqlTypeKind.BitString => ((BitStringValue)value).ToByteArray(),
            SqlTypeKind.Text => ParseBlobFromText((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para BLOB não suportada.")
        };
    }

    private static byte[] ParseBlobFromText(string raw)
    {
        ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
        if (trimmed.StartsWith("\\x", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("X'", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return BinaryBlobSliceCodec.ParseHex(raw);
        }
        return StrictUtf8.GetBytes(raw);
    }

    private static BitStringValue ConvertToBitString(
        object value,
        SqlTypeKind sourceKind,
        SqlTargetTypeSpec targetSpec,
        CastTruncationPolicy truncationPolicy)
    {
        BitStringValue bits = sourceKind switch
        {
            SqlTypeKind.BitString => (BitStringValue)value,
            SqlTypeKind.Int32 => BitStringOperations.FromInt64(Convert.ToInt64(value, CultureInfo.InvariantCulture), targetSpec.Length ?? 32),
            SqlTypeKind.Int64 => BitStringOperations.FromInt64((long)value, targetSpec.Length ?? 64),
            SqlTypeKind.Blob => BitStringOperations.FromBytes((byte[])value, ((byte[])value).Length * 8),
            SqlTypeKind.Text => ParseBitStringText((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para BIT não suportada.")
        };

        if (targetSpec.Length.HasValue && bits.BitLength != targetSpec.Length.Value)
        {
            int targetBits = targetSpec.Length.Value;
            if (bits.BitLength > targetBits)
            {
                if (truncationPolicy == CastTruncationPolicy.StrictError)
                {
                    throw new StrataStorageException(
                        "ST5305",
                        $"Cadeia de {bits.BitLength} bits excede BIT({targetBits}).");
                }
                return BitStringOperations.FromBinaryString(bits.ToBinaryString().Substring(0, targetBits));
            }
            if (targetSpec.IsFixedWidth)
            {
                return BitStringOperations.FromBinaryString(bits.ToBinaryString().PadRight(targetBits, '0'));
            }
        }

        return bits;
    }

    private static BitStringValue ParseBitStringText(string raw)
    {
        ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
        if (trimmed.StartsWith("X'", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return BitStringOperations.FromHexLiteral(raw);
        }
        return BitStringOperations.FromBinaryString(raw);
    }

    private static Guid ConvertToUuid(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Uuid => (Guid)value,
            SqlTypeKind.Text => UuidGeneratorV4AndV7.Parse((string)value),
            SqlTypeKind.Blob => UuidGeneratorV4AndV7.FromBigEndianBytes((byte[])value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para UUID não suportada.")
        };
    }

    private SqlDate ConvertToDate(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Date => (SqlDate)value,
            SqlTypeKind.Timestamp => ((SqlTimestamp)value).Date,
            SqlTypeKind.TimestampTz => _utcConverter.FromEpochMicroseconds(ToUtcMicroseconds((DateTimeOffset)value)).Date,
            SqlTypeKind.Text => ParseDateOrTimestampDate((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para DATE não suportada.")
        };
    }

    private SqlDate ParseDateOrTimestampDate(string raw)
    {
        if (_isoParser.TryParseDate(raw, out SqlDate date, out _, out _))
        {
            return date;
        }
        return _isoParser.ParseTimestamp(raw).Date;
    }

    private SqlTime ConvertToTime(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Time => (SqlTime)value,
            SqlTypeKind.Timestamp => ExtractTime((SqlTimestamp)value),
            SqlTypeKind.TimestampTz => ExtractTime(_utcConverter.ApplyFixedOffset(
                ToUtcMicroseconds((DateTimeOffset)value),
                (int)((DateTimeOffset)value).Offset.TotalMinutes)),
            SqlTypeKind.Text => _isoParser.ParseTime((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para TIME não suportada.")
        };
    }

    private SqlTimestamp ConvertToTimestamp(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Timestamp => (SqlTimestamp)value,
            SqlTypeKind.Date => new SqlTimestamp((SqlDate)value, 0, 0, 0, 0),
            SqlTypeKind.TimestampTz => _utcConverter.FromEpochMicroseconds(ToUtcMicroseconds((DateTimeOffset)value)),
            SqlTypeKind.Text => ParseTimestampNaive((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para TIMESTAMP não suportada.")
        };
    }

    private SqlTimestamp ParseTimestampNaive(string raw)
    {
        if (_isoParser.TryParseTimestamp(raw, out ParsedIsoTimestamp parsed, out _))
        {
            return parsed.ToSqlTimestamp();
        }
        SqlDate date = _isoParser.ParseDate(raw);
        return new SqlTimestamp(date, 0, 0, 0, 0);
    }

    private DateTimeOffset ConvertToTimestampTz(object value, SqlTypeKind sourceKind)
    {
        switch (sourceKind)
        {
            case SqlTypeKind.TimestampTz:
                return (DateTimeOffset)value;
            case SqlTypeKind.Date:
                SqlDate d = (SqlDate)value;
                return new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero);
            case SqlTypeKind.Timestamp:
                SqlTimestamp ts = (SqlTimestamp)value;
                return new DateTimeOffset(ts.Year, ts.Month, ts.Day, ts.Hour, ts.Minute, ts.Second, TimeSpan.Zero)
                    .AddTicks(ts.Microsecond * 10L);
            case SqlTypeKind.Text:
                if (_isoParser.TryParseTimestamp((string)value, out ParsedIsoTimestamp parsed, out _))
                {
                    TimeSpan offset = TimeSpan.FromMinutes(parsed.OffsetMinutes ?? 0);
                    return new DateTimeOffset(
                        parsed.Date.Year,
                        parsed.Date.Month,
                        parsed.Date.Day,
                        parsed.Time.Hour,
                        parsed.Time.Minute,
                        parsed.Time.Second,
                        offset).AddTicks(parsed.Time.Microsecond * 10L);
                }
                SqlDate dateOnly = _isoParser.ParseDate((string)value);
                return new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, TimeSpan.Zero);
            default:
                throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para TIMESTAMPTZ não suportada.");
        }
    }

    private SqlInterval ConvertToInterval(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Interval => (SqlInterval)value,
            SqlTypeKind.Text => ParseIntervalText((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para INTERVAL não suportada.")
        };
    }

    private SqlInterval ParseIntervalText(string raw)
    {
        if (_isoParser.TryParseDuration(raw, out SqlInterval isoInterval, out _))
        {
            return isoInterval;
        }
        return _intervalArithmetic.ParseSqlInterval(raw);
    }

    private byte[] ConvertToJsonb(object value, SqlTypeKind sourceKind)
    {
        return sourceKind switch
        {
            SqlTypeKind.Jsonb => EncodeJsonObject(value),
            SqlTypeKind.Text => _jsonEncoder.Encode((string)value),
            _ => throw new StrataStorageException("ST5304", $"Conversão de {sourceKind} para JSONB não suportada.")
        };
    }

    private byte[] EncodeJsonObject(object value) => value switch
    {
        JsonNode node => _jsonEncoder.EncodeNode(node),
        JsonElement element => _jsonEncoder.Encode(element.GetRawText()),
        _ => throw new StrataStorageException("ST5304", "Objeto JSONB inválido para codificação.")
    };

    private string FormatJsonbValue(object value) => value switch
    {
        JsonNode node => node.ToJsonString(),
        JsonElement element => element.GetRawText(),
        byte[] binary => _jsonEncoder.DecodeToJson(binary),
        _ => throw new StrataStorageException("ST5304", "Valor JSONB inválido para formatação textual.")
    };

    private static SqlTime ExtractTime(SqlTimestamp ts)
    {
        return new SqlTime(ts.Hour, ts.Minute, ts.Second, ts.Microsecond);
    }

    private static long ToUtcMicroseconds(DateTimeOffset dto)
    {
        long ticksSinceUnix = dto.UtcTicks - DateTimeOffset.UnixEpoch.Ticks;
        return ticksSinceUnix / 10L;
    }

    private static string FormatTimestampTz(DateTimeOffset dto)
    {
        return dto.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFK", CultureInfo.InvariantCulture);
    }
}
