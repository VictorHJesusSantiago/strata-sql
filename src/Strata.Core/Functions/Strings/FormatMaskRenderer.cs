using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Strings;

/// <summary>
/// Motor de formatação SQL e máscaras de apresentação: PostgreSQL FORMAT(%s/%I/%L),
/// máscaras numéricas estilo TO_CHAR (FM, S, MI, PR, V, 0/9, agrupamento), máscaras de texto e mascaramento PII.
/// </summary>
public sealed class FormatMaskRenderer
{
    private static readonly HashSet<string> ReservedSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "ALTER",
        "TABLE", "INDEX", "VIEW", "JOIN", "INNER", "LEFT", "RIGHT", "ON", "GROUP", "BY",
        "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "ALL", "DISTINCT", "NULL", "TRUE",
        "FALSE", "AND", "OR", "NOT", "IN", "IS", "LIKE", "ILIKE", "AS", "CASE", "WHEN",
        "THEN", "ELSE", "END", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "DEFAULT", "USER"
    };

    public string? FormatPostgres(string? template, params object?[]? args)
    {
        if (template is null)
        {
            return null;
        }

        object?[] actualArgs = args ?? [];
        StringBuilder sb = new(template.Length + 16);
        int nextArgIndex = 0;

        for (int i = 0; i < template.Length; i++)
        {
            char ch = template[i];
            if (ch != '%')
            {
                sb.Append(ch);
                continue;
            }

            if (i + 1 >= template.Length)
            {
                throw new StrataStorageException("ST4341", "Especificador '%' incompleto ao final da string de formato.");
            }
            if (template[i + 1] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }

            i++;
            int? explicitPosition = null;
            int posScan = i;
            while (posScan < template.Length && char.IsAsciiDigit(template[posScan]))
            {
                posScan++;
            }
            if (posScan > i && posScan < template.Length && template[posScan] == '$')
            {
                if (!int.TryParse(template.AsSpan(i, posScan - i), NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPos) || parsedPos < 1)
                {
                    throw new StrataStorageException("ST4341", "Índice posicional inválido em especificador FORMAT.");
                }
                explicitPosition = parsedPos - 1;
                i = posScan + 1;
            }

            bool leftAlign = false;
            if (i < template.Length && template[i] == '-')
            {
                leftAlign = true;
                i++;
            }

            int width = 0;
            if (i < template.Length && template[i] == '*')
            {
                object? widthArg = ConsumeArg(actualArgs, null, ref nextArgIndex);
                if (widthArg is null || !TryConvertToInt(widthArg, out int indirectWidth))
                {
                    throw new StrataStorageException("ST4342", "Largura indireta '*' exige argumento inteiro não-nulo.");
                }
                if (indirectWidth < 0)
                {
                    leftAlign = true;
                    width = System.Math.Abs(indirectWidth);
                }
                else
                {
                    width = indirectWidth;
                }
                i++;
            }
            else
            {
                int widthStart = i;
                while (i < template.Length && char.IsAsciiDigit(template[i]))
                {
                    i++;
                }
                if (i > widthStart)
                {
                    if (!int.TryParse(template.AsSpan(widthStart, i - widthStart), NumberStyles.None, CultureInfo.InvariantCulture, out width))
                    {
                        throw new StrataStorageException("ST4341", "Largura numérica inválida em especificador FORMAT.");
                    }
                }
            }

            if (i >= template.Length)
            {
                throw new StrataStorageException("ST4341", "Tipo de conversão ausente em especificador FORMAT.");
            }

            char spec = template[i];
            object? value = ConsumeArg(actualArgs, explicitPosition, ref nextArgIndex);
            string rendered = spec switch
            {
                's' => FormatStringArg(value),
                'I' => QuoteSqlIdentifier(value),
                'L' => QuoteSqlLiteral(value),
                _ => throw new StrataStorageException("ST4341", $"Tipo de especificador não suportado em FORMAT: '%{spec}'.")
            };

            if (width > rendered.Length)
            {
                int pad = width - rendered.Length;
                if (leftAlign)
                {
                    sb.Append(rendered).Append(' ', pad);
                }
                else
                {
                    sb.Append(' ', pad).Append(rendered);
                }
            }
            else
            {
                sb.Append(rendered);
            }
        }

        return sb.ToString();
    }

    public string? RenderNumericMask(
        decimal? value,
        string mask,
        CultureInfo? culture = null,
        bool throwOnOverflow = false)
    {
        if (value is null)
        {
            return null;
        }
        return RenderNumericMask(value.Value, mask, culture, throwOnOverflow);
    }

    public string RenderNumericMask(
        decimal value,
        string mask,
        CultureInfo? culture = null,
        bool throwOnOverflow = false)
    {
        if (string.IsNullOrWhiteSpace(mask))
        {
            throw new StrataStorageException("ST4344", "A máscara numérica não pode ser nula ou vazia.");
        }

        CultureInfo effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        NumericMaskSpec spec = ParseNumericMask(mask);

        decimal scaled = value;
        if (spec.ImpliedShift > 0)
        {
            try
            {
                for (int i = 0; i < spec.ImpliedShift; i++)
                {
                    scaled = checked(scaled * 10m);
                }
            }
            catch (OverflowException)
            {
                if (throwOnOverflow)
                {
                    throw new StrataStorageException("ST4343", "Overflow numérico ao aplicar modificador V na máscara.");
                }
                return BuildOverflowString(spec, effectiveCulture);
            }
        }

        int roundDecimals = System.Math.Min(spec.FracSlots.Count, 28);
        decimal absRounded = System.Math.Round(System.Math.Abs(scaled), roundDecimals, MidpointRounding.AwayFromZero);
        bool isNegative = scaled < 0m && absRounded > 0m;
        bool isPositiveNonZero = scaled > 0m && absRounded > 0m;

        string rawInvariant = absRounded.ToString(
            string.Create(CultureInfo.InvariantCulture, $"F{roundDecimals}"),
            CultureInfo.InvariantCulture);

        int dotPos = rawInvariant.IndexOf('.', StringComparison.Ordinal);
        string intDigits = dotPos >= 0 ? rawInvariant[..dotPos] : rawInvariant;
        string fracDigits = dotPos >= 0 ? rawInvariant[(dotPos + 1)..] : string.Empty;
        if (fracDigits.Length < spec.FracSlots.Count)
        {
            fracDigits = fracDigits + new string('0', spec.FracSlots.Count - fracDigits.Length);
        }

        bool isEffectiveZero = absRounded == 0m;
        if (intDigits.Length > spec.IntDigitSlots || (spec.IntDigitSlots == 0 && intDigits != "0"))
        {
            if (throwOnOverflow)
            {
                throw new StrataStorageException(
                    "ST4343",
                    $"Valor {value.ToString(CultureInfo.InvariantCulture)} excede os {spec.IntDigitSlots} dígitos inteiros da máscara '{mask}'.");
            }
            return BuildOverflowString(spec, effectiveCulture);
        }

        List<char> fracRendered = RenderFractionPart(spec, fracDigits);
        bool showUnitZero = isEffectiveZero && fracRendered.Count == 0;
        List<char> intRendered = RenderIntegerPart(spec, intDigits, isEffectiveZero, showUnitZero, effectiveCulture);

        StringBuilder sb = new(spec.IntTokens.Count + spec.FracSlots.Count + 8);
        AppendPrefixSignAndCurrency(sb, spec, isNegative, isPositiveNonZero, effectiveCulture);
        for (int i = 0; i < intRendered.Count; i++)
        {
            sb.Append(intRendered[i]);
        }

        if (spec.HasDecimalPoint && (fracRendered.Count > 0 || !spec.FillMode))
        {
            sb.Append(spec.UseLocaleDecimal ? effectiveCulture.NumberFormat.NumberDecimalSeparator : ".");
            for (int i = 0; i < fracRendered.Count; i++)
            {
                sb.Append(fracRendered[i]);
            }
        }

        AppendSuffixSign(sb, spec, isNegative, isPositiveNonZero);
        return sb.ToString();
    }

    public string? ApplyPatternMask(
        string? rawInput,
        string mask,
        char wildcardDigit = '#',
        char wildcardAlpha = '@',
        char wildcardAny = '*')
    {
        if (string.IsNullOrEmpty(mask))
        {
            throw new StrataStorageException("ST4344", "A máscara de padrão não pode ser nula ou vazia.");
        }
        if (wildcardDigit == wildcardAlpha || wildcardDigit == wildcardAny || wildcardAlpha == wildcardAny)
        {
            throw new StrataStorageException("ST4344", "Os caracteres curinga da máscara devem ser distintos entre si.");
        }
        if (rawInput is null)
        {
            return null;
        }

        StringBuilder sb = new(mask.Length);
        int inputIndex = 0;

        for (int i = 0; i < mask.Length; i++)
        {
            char m = mask[i];
            if (m == '\\')
            {
                if (i + 1 >= mask.Length)
                {
                    throw new StrataStorageException("ST4344", "Sequência de escape incompleta ao final da máscara.");
                }
                i++;
                sb.Append(mask[i]);
                continue;
            }

            if (m == wildcardDigit || m == wildcardAlpha || m == wildcardAny)
            {
                if (inputIndex >= rawInput.Length)
                {
                    throw new StrataStorageException("ST4346", $"Entrada '{rawInput}' é curta demais para a máscara '{mask}'.");
                }

                char c = rawInput[inputIndex++];
                if (m == wildcardDigit && !char.IsDigit(c))
                {
                    throw new StrataStorageException("ST4346", $"Esperado dígito na posição {inputIndex} para a máscara '{mask}', encontrado '{c}'.");
                }
                if (m == wildcardAlpha && !char.IsLetter(c))
                {
                    throw new StrataStorageException("ST4346", $"Esperada letra na posição {inputIndex} para a máscara '{mask}', encontrado '{c}'.");
                }

                sb.Append(c);
            }
            else
            {
                sb.Append(m);
            }
        }

        if (inputIndex < rawInput.Length)
        {
            throw new StrataStorageException("ST4346", $"Entrada '{rawInput}' possui caracteres excedentes para a máscara '{mask}'.");
        }

        return sb.ToString();
    }

    public string? MaskSensitive(
        string? input,
        int visiblePrefix = 0,
        int visibleSuffix = 0,
        char maskChar = '*')
    {
        if (visiblePrefix < 0 || visibleSuffix < 0)
        {
            throw new StrataStorageException("ST4347", "Quantidades visíveis de prefixo e sufixo não podem ser negativas.");
        }
        if (input is null)
        {
            return null;
        }

        List<Rune> runes = [];
        foreach (Rune rune in input.EnumerateRunes())
        {
            runes.Add(rune);
        }

        if (runes.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(runes.Count);
        if (visiblePrefix + visibleSuffix >= runes.Count)
        {
            sb.Append(maskChar, runes.Count);
            return sb.ToString();
        }

        for (int i = 0; i < visiblePrefix; i++)
        {
            AppendRune(sb, runes[i]);
        }
        sb.Append(maskChar, runes.Count - visiblePrefix - visibleSuffix);
        for (int i = runes.Count - visibleSuffix; i < runes.Count; i++)
        {
            AppendRune(sb, runes[i]);
        }
        return sb.ToString();
    }

    public string? MaskEmail(string? email, char maskChar = '*')
    {
        if (email is null)
        {
            return null;
        }

        int atIndex = email.IndexOf('@', StringComparison.Ordinal);
        int lastAt = email.LastIndexOf('@');
        if (atIndex <= 0 || atIndex != lastAt || atIndex >= email.Length - 1)
        {
            throw new StrataStorageException("ST4348", $"Endereço de e-mail inválido para mascaramento: '{email}'.");
        }

        string local = email[..atIndex];
        string domain = email[(atIndex + 1)..];
        if (!domain.Contains('.', StringComparison.Ordinal) || domain.StartsWith('.') || domain.EndsWith('.'))
        {
            throw new StrataStorageException("ST4348", $"Domínio de e-mail inválido para mascaramento: '{email}'.");
        }

        string maskedLocal = local.Length == 1
            ? maskChar.ToString()
            : local[0] + new string(maskChar, local.Length - 1);
        return string.Concat(maskedLocal, "@", domain);
    }

    private enum IntTokenKind { MandatoryZero, OptionalNine, GroupingComma, GroupingLocale }
    private enum SignMode { DefaultLeadingMinus, LeadingSign, TrailingSign, TrailingMinusOrSpace, AngleBrackets }

    private sealed class NumericMaskSpec
    {
        public bool FillMode { get; set; }
        public bool HasCurrency { get; set; }
        public bool UseLocaleCurrency { get; set; }
        public SignMode SignMode { get; set; } = SignMode.DefaultLeadingMinus;
        public List<IntTokenKind> IntTokens { get; } = [];
        public int IntDigitSlots { get; set; }
        public bool HasDecimalPoint { get; set; }
        public bool UseLocaleDecimal { get; set; }
        public List<bool> FracSlots { get; } = [];
        public int ImpliedShift { get; set; }
    }

    private static NumericMaskSpec ParseNumericMask(string mask)
    {
        NumericMaskSpec spec = new();
        int i = 0;
        bool hasExplicitSign = false;

        if (mask.StartsWith("FM", StringComparison.OrdinalIgnoreCase))
        {
            spec.FillMode = true;
            i += 2;
        }

        bool inFraction = false;
        bool inImplied = false;
        while (i < mask.Length)
        {
            char ch = char.ToUpperInvariant(mask[i]);
            if (ch == 'S' && !inFraction && spec.IntDigitSlots == 0 && !hasExplicitSign)
            {
                spec.SignMode = SignMode.LeadingSign;
                hasExplicitSign = true;
                i++;
                continue;
            }
            if (ch == 'S' && spec.IntDigitSlots + spec.FracSlots.Count > 0 && !hasExplicitSign)
            {
                spec.SignMode = SignMode.TrailingSign;
                hasExplicitSign = true;
                i++;
                continue;
            }
            if (ch == 'M' && i + 1 < mask.Length && char.ToUpperInvariant(mask[i + 1]) == 'I')
            {
                if (hasExplicitSign)
                {
                    throw new StrataStorageException("ST4345", "Modificadores de sinal conflitantes na máscara numérica.");
                }
                spec.SignMode = SignMode.TrailingMinusOrSpace;
                hasExplicitSign = true;
                i += 2;
                continue;
            }
            if (ch == 'P' && i + 1 < mask.Length && char.ToUpperInvariant(mask[i + 1]) == 'R')
            {
                if (hasExplicitSign)
                {
                    throw new StrataStorageException("ST4345", "Modificadores de sinal conflitantes na máscara numérica.");
                }
                spec.SignMode = SignMode.AngleBrackets;
                hasExplicitSign = true;
                i += 2;
                continue;
            }
            if ((ch is '$' or 'L') && !spec.HasCurrency)
            {
                spec.HasCurrency = true;
                spec.UseLocaleCurrency = ch == 'L';
                i++;
                continue;
            }
            if (ch is '.' or 'D')
            {
                if (spec.HasDecimalPoint || inImplied)
                {
                    throw new StrataStorageException("ST4345", $"Múltiplos separadores decimais na máscara '{mask}'.");
                }
                spec.HasDecimalPoint = true;
                spec.UseLocaleDecimal = ch == 'D';
                inFraction = true;
                i++;
                continue;
            }
            if (ch == 'V')
            {
                if (spec.HasDecimalPoint || inImplied)
                {
                    throw new StrataStorageException("ST4345", $"Uso inválido do modificador V na máscara '{mask}'.");
                }
                inImplied = true;
                i++;
                continue;
            }
            if ((ch is ',' or 'G') && !inFraction)
            {
                spec.IntTokens.Add(ch == 'G' ? IntTokenKind.GroupingLocale : IntTokenKind.GroupingComma);
                i++;
                continue;
            }
            if (ch is '0' or '9')
            {
                if (inImplied)
                {
                    spec.ImpliedShift++;
                    spec.IntTokens.Add(ch == '0' ? IntTokenKind.MandatoryZero : IntTokenKind.OptionalNine);
                    spec.IntDigitSlots++;
                }
                else if (inFraction)
                {
                    spec.FracSlots.Add(ch == '0');
                }
                else
                {
                    spec.IntTokens.Add(ch == '0' ? IntTokenKind.MandatoryZero : IntTokenKind.OptionalNine);
                    spec.IntDigitSlots++;
                }
                i++;
                continue;
            }

            throw new StrataStorageException("ST4344", $"Token inválido '{mask[i]}' na máscara numérica '{mask}'.");
        }

        if (spec.IntDigitSlots + spec.FracSlots.Count == 0)
        {
            throw new StrataStorageException("ST4344", $"Máscara numérica '{mask}' não possui dígitos (0 ou 9).");
        }
        return spec;
    }

    private static List<char> RenderIntegerPart(
        NumericMaskSpec spec,
        string intDigits,
        bool isEffectiveZero,
        bool showUnitZero,
        CultureInfo culture)
    {
        List<char> output = new(spec.IntTokens.Count);
        char[] slotBuffer = new char[spec.IntTokens.Count];
        bool[] keepSlot = new bool[spec.IntTokens.Count];

        int digitCursor = intDigits.Length - 1;
        bool keepZeroUnit = showUnitZero;
        bool hasMandatoryZeroSeen = false;

        for (int t = spec.IntTokens.Count - 1; t >= 0; t--)
        {
            IntTokenKind kind = spec.IntTokens[t];
            if (kind is IntTokenKind.MandatoryZero or IntTokenKind.OptionalNine)
            {
                if (kind == IntTokenKind.MandatoryZero)
                {
                    hasMandatoryZeroSeen = true;
                }

                if (digitCursor >= 0)
                {
                    char d = intDigits[digitCursor--];
                    if (isEffectiveZero && d == '0' && kind == IntTokenKind.OptionalNine && !hasMandatoryZeroSeen && !keepZeroUnit)
                    {
                        slotBuffer[t] = ' ';
                        keepSlot[t] = !spec.FillMode;
                    }
                    else
                    {
                        slotBuffer[t] = d;
                        keepSlot[t] = true;
                        keepZeroUnit = false;
                    }
                }
                else if (kind == IntTokenKind.MandatoryZero || hasMandatoryZeroSeen)
                {
                    slotBuffer[t] = '0';
                    keepSlot[t] = true;
                }
                else
                {
                    slotBuffer[t] = ' ';
                    keepSlot[t] = !spec.FillMode;
                }
            }
        }

        bool hasDigitToLeft = false;
        for (int t = 0; t < spec.IntTokens.Count; t++)
        {
            IntTokenKind kind = spec.IntTokens[t];
            if (kind is IntTokenKind.MandatoryZero or IntTokenKind.OptionalNine)
            {
                if (keepSlot[t])
                {
                    output.Add(slotBuffer[t]);
                    if (slotBuffer[t] != ' ')
                    {
                        hasDigitToLeft = true;
                    }
                }
            }
            else if (hasDigitToLeft)
            {
                string sep = kind == IntTokenKind.GroupingLocale
                    ? culture.NumberFormat.NumberGroupSeparator
                    : ",";
                for (int s = 0; s < sep.Length; s++)
                {
                    output.Add(sep[s]);
                }
            }
            else if (!spec.FillMode)
            {
                output.Add(' ');
            }
        }

        return output;
    }

    private static List<char> RenderFractionPart(NumericMaskSpec spec, string fracDigits)
    {
        int count = spec.FracSlots.Count;
        List<char> output = new(count);
        for (int i = 0; i < count; i++)
        {
            output.Add(i < fracDigits.Length ? fracDigits[i] : '0');
        }

        if (spec.FillMode)
        {
            while (output.Count > 0 && output[^1] == '0' && !spec.FracSlots[output.Count - 1])
            {
                output.RemoveAt(output.Count - 1);
            }
        }
        return output;
    }

    private static void AppendPrefixSignAndCurrency(
        StringBuilder sb,
        NumericMaskSpec spec,
        bool isNegative,
        bool isPositiveNonZero,
        CultureInfo culture)
    {
        if (spec.SignMode == SignMode.AngleBrackets && isNegative)
        {
            sb.Append('<');
        }
        else if (spec.SignMode == SignMode.LeadingSign)
        {
            sb.Append(isNegative ? '-' : isPositiveNonZero ? '+' : ' ');
        }
        else if (spec.SignMode == SignMode.DefaultLeadingMinus && isNegative)
        {
            sb.Append('-');
        }

        if (spec.HasCurrency)
        {
            sb.Append(spec.UseLocaleCurrency ? culture.NumberFormat.CurrencySymbol : "$");
        }
    }

    private static void AppendSuffixSign(
        StringBuilder sb,
        NumericMaskSpec spec,
        bool isNegative,
        bool isPositiveNonZero)
    {
        if (spec.SignMode == SignMode.AngleBrackets && isNegative)
        {
            sb.Append('>');
        }
        else if (spec.SignMode == SignMode.TrailingSign)
        {
            sb.Append(isNegative ? '-' : isPositiveNonZero ? '+' : ' ');
        }
        else if (spec.SignMode == SignMode.TrailingMinusOrSpace)
        {
            if (isNegative)
            {
                sb.Append('-');
            }
            else if (!spec.FillMode)
            {
                sb.Append(' ');
            }
        }
    }

    private static string BuildOverflowString(NumericMaskSpec spec, CultureInfo culture)
    {
        StringBuilder sb = new(spec.IntTokens.Count + spec.FracSlots.Count + 2);
        for (int i = 0; i < spec.IntTokens.Count; i++)
        {
            sb.Append(spec.IntTokens[i] switch
            {
                IntTokenKind.GroupingComma => ',',
                IntTokenKind.GroupingLocale => culture.NumberFormat.NumberGroupSeparator.Length > 0
                    ? culture.NumberFormat.NumberGroupSeparator[0]
                    : ',',
                _ => '#'
            });
        }
        if (spec.HasDecimalPoint)
        {
            sb.Append(spec.UseLocaleDecimal && culture.NumberFormat.NumberDecimalSeparator.Length > 0
                ? culture.NumberFormat.NumberDecimalSeparator[0]
                : '.');
            sb.Append('#', spec.FracSlots.Count);
        }
        return sb.ToString();
    }

    private static object? ConsumeArg(object?[] args, int? explicitIndex, ref int nextArgIndex)
    {
        int idx = explicitIndex ?? nextArgIndex++;
        if (idx < 0 || idx >= args.Length)
        {
            throw new StrataStorageException("ST4342", $"Índice de argumento {idx + 1} fora dos limites em FORMAT.");
        }
        return args[idx];
    }

    private static string FormatStringArg(object? value) => value switch
    {
        null => string.Empty,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static string QuoteSqlIdentifier(object? value)
    {
        if (value is null)
        {
            throw new StrataStorageException("ST4340", "Valor NULL não pode ser formatado como identificador SQL (%I).");
        }

        string ident = FormatStringArg(value);
        if (ident.Length == 0)
        {
            return "\"\"";
        }

        bool simple = (ident[0] >= 'a' && ident[0] <= 'z') || ident[0] == '_';
        if (simple)
        {
            for (int i = 1; i < ident.Length; i++)
            {
                char c = ident[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                {
                    simple = false;
                    break;
                }
            }
        }

        if (simple && !ReservedSqlKeywords.Contains(ident))
        {
            return ident;
        }
        return string.Concat("\"", ident.Replace("\"", "\"\"", StringComparison.Ordinal), "\"");
    }

    private static string QuoteSqlLiteral(object? value)
    {
        if (value is null)
        {
            return "NULL";
        }

        string text = FormatStringArg(value);
        return string.Concat("'", text.Replace("'", "''", StringComparison.Ordinal), "'");
    }

    private static bool TryConvertToInt(object value, out int result)
    {
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l when l >= int.MinValue && l <= int.MaxValue:
                result = (int)l;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static void AppendRune(StringBuilder sb, Rune rune)
    {
        Span<char> buffer = stackalloc char[2];
        int written = rune.EncodeToUtf16(buffer);
        sb.Append(buffer[..written]);
    }
}
