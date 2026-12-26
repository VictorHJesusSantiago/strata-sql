using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Conversion;

public enum HexFormatStyle
{
    UpperRaw = 1,
    LowerRaw = 2,
    PostgresBytea = 3,
    SqlLiteral = 4,
    Prefixed0x = 5
}

public enum BinaryEncodingFormat
{
    Base64 = 1,
    Base64Url = 2,
    Hex = 3,
    Escape = 4,
    Base32 = 5
}

public sealed record HexParseOptions(
    bool AllowWhitespace = true,
    bool AllowPrefixes = true,
    bool RequirePrefix = false);

/// <summary>
/// Implements SQL binary-to-text and text-to-binary encoding codecs:
/// Base64 (standard &amp; MIME-wrapped), Base64Url (RFC 4648 §5), Hex / UNHEX,
/// RFC 4648 Base32, and PostgreSQL bytea escape encoding/decoding.
/// </summary>
public static class Base64HexFunctions
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly int[] Base32Lookup = BuildBase32Lookup();

    public static BinaryEncodingFormat ParseEncodingFormat(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            throw new StrataStorageException("ST5506", "Formato de codificação SQL não pode ser vazio.");
        }

        return format.Trim().ToUpperInvariant() switch
        {
            "BASE64" => BinaryEncodingFormat.Base64,
            "BASE64URL" => BinaryEncodingFormat.Base64Url,
            "HEX" => BinaryEncodingFormat.Hex,
            "ESCAPE" => BinaryEncodingFormat.Escape,
            "BASE32" => BinaryEncodingFormat.Base32,
            _ => throw new StrataStorageException("ST5506", $"Formato de codificação SQL desconhecido: '{format}'.")
        };
    }

    public static string? Encode(byte[]? data, string format)
    {
        BinaryEncodingFormat fmt = ParseEncodingFormat(format);
        if (data is null)
        {
            return null;
        }

        return fmt switch
        {
            BinaryEncodingFormat.Base64 => ToBase64Span(data),
            BinaryEncodingFormat.Base64Url => ToBase64UrlSpan(data),
            BinaryEncodingFormat.Hex => ToHexSpan(data, HexFormatStyle.LowerRaw),
            BinaryEncodingFormat.Escape => ToPostgresEscapeSpan(data),
            BinaryEncodingFormat.Base32 => ToBase32Span(data),
            _ => throw new StrataStorageException("ST5506", $"Formato não suportado: {fmt}.")
        };
    }

    public static byte[]? Decode(string? encoded, string format)
    {
        BinaryEncodingFormat fmt = ParseEncodingFormat(format);
        if (encoded is null)
        {
            return null;
        }

        return fmt switch
        {
            BinaryEncodingFormat.Base64 => FromBase64(encoded),
            BinaryEncodingFormat.Base64Url => FromBase64Url(encoded),
            BinaryEncodingFormat.Hex => FromHex(encoded),
            BinaryEncodingFormat.Escape => FromPostgresEscape(encoded),
            BinaryEncodingFormat.Base32 => FromBase32(encoded),
            _ => throw new StrataStorageException("ST5506", $"Formato não suportado: {fmt}.")
        };
    }

    public static string? ToBase64(byte[]? data, bool wrapMimeLines = false)
    {
        return data is null ? null : ToBase64Span(data, wrapMimeLines);
    }

    public static string ToBase64Span(ReadOnlySpan<byte> data, bool wrapMimeLines = false)
    {
        Base64FormattingOptions opts = wrapMimeLines
            ? Base64FormattingOptions.InsertLineBreaks
            : Base64FormattingOptions.None;
        return Convert.ToBase64String(data, opts);
    }

    public static string? ToBase64Utf8(string? text, bool wrapMimeLines = false)
    {
        return text is null ? null : ToBase64Span(StrictUtf8.GetBytes(text), wrapMimeLines);
    }

    public static byte[]? FromBase64(string? encoded, bool ignoreWhitespace = true)
    {
        if (encoded is null)
        {
            return null;
        }

        string cleaned = ignoreWhitespace ? StripAsciiWhitespace(encoded) : encoded;
        if (cleaned.Length == 0)
        {
            return Array.Empty<byte>();
        }
        if ((cleaned.Length & 3) != 0)
        {
            throw new StrataStorageException("ST5501", "Comprimento de string Base64 deve ser múltiplo de 4.");
        }

        try
        {
            return Convert.FromBase64String(cleaned);
        }
        catch (FormatException ex)
        {
            throw new StrataStorageException("ST5501", $"Sequência Base64 inválida: {ex.Message}");
        }
    }

    public static bool TryFromBase64(string? encoded, out byte[]? decoded, bool ignoreWhitespace = true)
    {
        if (encoded is null)
        {
            decoded = null;
            return true;
        }

        try
        {
            decoded = FromBase64(encoded, ignoreWhitespace);
            return true;
        }
        catch (StrataStorageException)
        {
            decoded = null;
            return false;
        }
    }

    public static string? FromBase64ToUtf8(string? encoded, bool ignoreWhitespace = true)
    {
        byte[]? bytes = FromBase64(encoded, ignoreWhitespace);
        return bytes is null ? null : DecodeStrictUtf8(bytes);
    }

    public static string? ToBase64Url(byte[]? data, bool includePadding = false)
    {
        return data is null ? null : ToBase64UrlSpan(data, includePadding);
    }

    public static string ToBase64UrlSpan(ReadOnlySpan<byte> data, bool includePadding = false)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        string std = Convert.ToBase64String(data);
        StringBuilder sb = new(std.Length);
        for (int i = 0; i < std.Length; i++)
        {
            char c = std[i];
            if (c == '+')
            {
                sb.Append('-');
            }
            else if (c == '/')
            {
                sb.Append('_');
            }
            else if (c == '=' && !includePadding)
            {
                continue;
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static byte[]? FromBase64Url(string? encoded)
    {
        if (encoded is null)
        {
            return null;
        }

        string trimmed = StripAsciiWhitespace(encoded);
        if (trimmed.Length == 0)
        {
            return Array.Empty<byte>();
        }
        if ((trimmed.Length & 3) == 1)
        {
            throw new StrataStorageException("ST5502", "Comprimento inválido para string Base64Url.");
        }

        if (trimmed.Contains('=') && (trimmed.Length & 3) != 0)
        {
            throw new StrataStorageException("ST5502", "Base64Url com padding '=' deve possuir comprimento múltiplo de 4.");
        }

        StringBuilder std = new(trimmed.Length + 2);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '+' || c == '/')
            {
                throw new StrataStorageException("ST5502", $"Caractere '{c}' não permitido em Base64Url.");
            }
            std.Append(c switch
            {
                '-' => '+',
                '_' => '/',
                _ => c
            });
        }

        int remainder = std.Length & 3;
        if (remainder == 2)
        {
            std.Append("==");
        }
        else if (remainder == 3)
        {
            std.Append('=');
        }

        try
        {
            return Convert.FromBase64String(std.ToString());
        }
        catch (FormatException ex)
        {
            throw new StrataStorageException("ST5502", $"Sequência Base64Url inválida: {ex.Message}");
        }
    }

    public static string? ToHex(byte[]? data, HexFormatStyle style = HexFormatStyle.UpperRaw)
    {
        return data is null ? null : ToHexSpan(data, style);
    }

    public static string ToHexSpan(ReadOnlySpan<byte> data, HexFormatStyle style = HexFormatStyle.UpperRaw)
    {
        string upper = Convert.ToHexString(data);
        return style switch
        {
            HexFormatStyle.UpperRaw => upper,
            HexFormatStyle.LowerRaw => upper.ToLowerInvariant(),
            HexFormatStyle.PostgresBytea => "\\x" + upper.ToLowerInvariant(),
            HexFormatStyle.SqlLiteral => $"X'{upper}'",
            HexFormatStyle.Prefixed0x => "0x" + upper,
            _ => throw new StrataStorageException("ST5503", $"Estilo hexadecimal inválido: {style}.")
        };
    }

    public static string? ToHexFromInt64(long? value, bool uppercase = true)
    {
        if (!value.HasValue)
        {
            return null;
        }
        ulong unsigned = unchecked((ulong)value.Value);
        return unsigned.ToString(uppercase ? "X" : "x", CultureInfo.InvariantCulture);
    }

    public static string? ToHexFromUtf8(string? text, HexFormatStyle style = HexFormatStyle.UpperRaw)
    {
        return text is null ? null : ToHexSpan(StrictUtf8.GetBytes(text), style);
    }

    public static byte[]? FromHex(string? hex, HexParseOptions? options = null)
    {
        if (hex is null)
        {
            return null;
        }

        HexParseOptions opts = options ?? new HexParseOptions();
        ReadOnlySpan<char> body = hex.AsSpan().Trim();
        bool foundPrefix = false;

        if (opts.AllowPrefixes)
        {
            if (body.StartsWith("\\x", StringComparison.OrdinalIgnoreCase) ||
                body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                body = body.Slice(2);
                foundPrefix = true;
            }
            else if (body.StartsWith("X'", StringComparison.OrdinalIgnoreCase))
            {
                if (body.Length < 3 || body[^1] != '\'')
                {
                    throw new StrataStorageException("ST5503", $"Literal hexadecimal X'...' não fechado: '{hex}'.");
                }
                body = body.Slice(2, body.Length - 3);
                foundPrefix = true;
            }
        }

        if (opts.RequirePrefix && !foundPrefix)
        {
            throw new StrataStorageException("ST5503", $"Prefixo hexadecimal obrigatório ausente em '{hex}'.");
        }

        string normalized = opts.AllowWhitespace ? StripAsciiWhitespace(body.ToString()) : body.ToString();
        if ((normalized.Length & 1) != 0)
        {
            throw new StrataStorageException(
                "ST5503",
                $"Literal hexadecimal deve possuir quantidade par de dígitos ({normalized.Length} fornecidos).");
        }

        try
        {
            return Convert.FromHexString(normalized);
        }
        catch (FormatException ex)
        {
            throw new StrataStorageException("ST5503", $"Literal hexadecimal inválido: {ex.Message}");
        }
    }

    public static bool TryFromHex(string? hex, out byte[]? decoded, HexParseOptions? options = null)
    {
        if (hex is null)
        {
            decoded = null;
            return true;
        }

        try
        {
            decoded = FromHex(hex, options);
            return true;
        }
        catch (StrataStorageException)
        {
            decoded = null;
            return false;
        }
    }

    public static string? UnhexToUtf8(string? hex, HexParseOptions? options = null)
    {
        byte[]? bytes = FromHex(hex, options);
        return bytes is null ? null : DecodeStrictUtf8(bytes);
    }

    public static string? ToBase32(byte[]? data, bool includePadding = true)
    {
        return data is null ? null : ToBase32Span(data, includePadding);
    }

    public static string ToBase32Span(ReadOnlySpan<byte> data, bool includePadding = true)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        int outChars = ((data.Length + 4) / 5) * 8;
        StringBuilder sb = new(outChars);
        int buffer = 0;
        int bitsLeft = 0;

        for (int i = 0; i < data.Length; i++)
        {
            buffer = (buffer << 8) | data[i];
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                int idx = (buffer >> (bitsLeft - 5)) & 0x1F;
                sb.Append(Base32Alphabet[idx]);
                bitsLeft -= 5;
            }
        }

        if (bitsLeft > 0)
        {
            int idx = (buffer << (5 - bitsLeft)) & 0x1F;
            sb.Append(Base32Alphabet[idx]);
        }

        if (includePadding)
        {
            while ((sb.Length & 7) != 0)
            {
                sb.Append('=');
            }
        }

        return sb.ToString();
    }

    public static byte[]? FromBase32(string? encoded)
    {
        if (encoded is null)
        {
            return null;
        }

        string cleaned = StripAsciiWhitespace(encoded);
        if (cleaned.Length == 0)
        {
            return Array.Empty<byte>();
        }

        int padStart = cleaned.IndexOf('=');
        int dataLen = cleaned.Length;
        if (padStart >= 0)
        {
            if ((cleaned.Length & 7) != 0)
            {
                throw new StrataStorageException("ST5504", "Comprimento de Base32 com padding deve ser múltiplo de 8.");
            }
            for (int i = padStart; i < cleaned.Length; i++)
            {
                if (cleaned[i] != '=')
                {
                    throw new StrataStorageException("ST5504", "Padding '=' só é permitido ao final da string Base32.");
                }
            }
            int padCount = cleaned.Length - padStart;
            if (padCount is not (1 or 3 or 4 or 6))
            {
                throw new StrataStorageException("ST5504", $"Quantidade inválida de '=' ({padCount}) em Base32.");
            }
            dataLen = padStart;
        }

        int mod8 = dataLen & 7;
        if (mod8 is 1 or 3 or 6)
        {
            throw new StrataStorageException("ST5504", "Comprimento de dados Base32 inválido para decodificação em bytes.");
        }

        List<byte> output = new((dataLen * 5) / 8);
        int buffer = 0;
        int bitsLeft = 0;

        for (int i = 0; i < dataLen; i++)
        {
            char ch = cleaned[i];
            int val = ch < Base32Lookup.Length ? Base32Lookup[ch] : -1;
            if (val < 0)
            {
                throw new StrataStorageException("ST5504", $"Caractere inválido '{ch}' na entrada Base32.");
            }

            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        if (bitsLeft > 0)
        {
            int mask = (1 << bitsLeft) - 1;
            if ((buffer & mask) != 0)
            {
                throw new StrataStorageException("ST5504", "Bits de preenchimento não-zero detectados ao final da entrada Base32.");
            }
        }

        return output.ToArray();
    }

    public static string? ToPostgresEscape(byte[]? data)
    {
        return data is null ? null : ToPostgresEscapeSpan(data);
    }

    public static string ToPostgresEscapeSpan(ReadOnlySpan<byte> data)
    {
        StringBuilder sb = new(data.Length);
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == 0x5C)
            {
                sb.Append("\\\\");
            }
            else if (b >= 0x20 && b <= 0x7E)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('\\');
                sb.Append((char)('0' + ((b >> 6) & 7)));
                sb.Append((char)('0' + ((b >> 3) & 7)));
                sb.Append((char)('0' + (b & 7)));
            }
        }
        return sb.ToString();
    }

    public static byte[]? FromPostgresEscape(string? escaped)
    {
        if (escaped is null)
        {
            return null;
        }

        List<byte> result = new(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            char ch = escaped[i];
            if (ch != '\\')
            {
                if (ch <= 0x7F)
                {
                    result.Add((byte)ch);
                }
                else
                {
                    byte[] utf8 = StrictUtf8.GetBytes(escaped.AsSpan(i, char.IsHighSurrogate(ch) && i + 1 < escaped.Length ? 2 : 1).ToArray());
                    result.AddRange(utf8);
                    if (char.IsHighSurrogate(ch) && i + 1 < escaped.Length)
                    {
                        i++;
                    }
                }
                continue;
            }

            if (i + 1 >= escaped.Length)
            {
                throw new StrataStorageException("ST5505", "Barra invertida isolada no final da string escape PostgreSQL.");
            }

            char next = escaped[i + 1];
            if (next == '\\')
            {
                result.Add((byte)'\\');
                i++;
                continue;
            }

            if (i + 3 >= escaped.Length)
            {
                throw new StrataStorageException("ST5505", "Sequência octal incompleta na string escape PostgreSQL.");
            }

            char d0 = escaped[i + 1];
            char d1 = escaped[i + 2];
            char d2 = escaped[i + 3];
            if (d0 is < '0' or > '3' || d1 is < '0' or > '7' || d2 is < '0' or > '7')
            {
                throw new StrataStorageException(
                    "ST5505",
                    $"Sequência escape octal inválida '\\{d0}{d1}{d2}' na entrada PostgreSQL.");
            }

            int value = ((d0 - '0') << 6) | ((d1 - '0') << 3) | (d2 - '0');
            result.Add((byte)value);
            i += 3;
        }

        return result.ToArray();
    }

    public static DbValue HexDb(DbValue value, bool uppercase = true)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return DbValue.Null(ColumnType.Text);
        }

        if (value.Type == ColumnType.Int)
        {
            return DbValue.FromText(ToHexFromInt64(value.IntValue, uppercase) ?? "0");
        }

        HexFormatStyle style = uppercase ? HexFormatStyle.UpperRaw : HexFormatStyle.LowerRaw;
        return DbValue.FromText(ToHexFromUtf8(value.FormatDisplay(), style) ?? string.Empty);
    }

    public static DbValue ToBase64Db(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return DbValue.Null(ColumnType.Text);
        }
        return DbValue.FromText(ToBase64Utf8(value.FormatDisplay()) ?? string.Empty);
    }

    private static string DecodeStrictUtf8(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new StrataStorageException("ST5505", $"Sequência decodificada não é UTF-8 válida: {ex.Message}");
        }
    }

    private static string StripAsciiWhitespace(string input)
    {
        StringBuilder sb = new(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (ch is not (' ' or '\t' or '\r' or '\n'))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static int[] BuildBase32Lookup()
    {
        int[] table = new int[128];
        Array.Fill(table, -1);
        for (int i = 0; i < Base32Alphabet.Length; i++)
        {
            char upper = Base32Alphabet[i];
            table[upper] = i;
            if (upper is >= 'A' and <= 'Z')
            {
                table[char.ToLowerInvariant(upper)] = i;
            }
        }
        return table;
    }
}
