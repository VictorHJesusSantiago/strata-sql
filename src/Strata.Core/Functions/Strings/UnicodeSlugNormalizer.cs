using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Strings;

public enum SqlUnicodeForm
{
    Nfc = 0,
    Nfd = 1,
    Nfkc = 2,
    Nfkd = 3
}

public sealed record SlugOptions(
    string Separator = "-",
    int MaxLength = 128,
    bool Lowercase = true,
    bool PreserveUnderscores = false,
    bool AllowNonAsciiLetters = false,
    IReadOnlyDictionary<char, string>? CustomTransliterations = null);

/// <summary>
/// Normalizador Unicode e gerador de slugs/identificadores SQL com decomposição NFC/NFD/NFKC/NFKD,
/// remoção de diacríticos (UNACCENT), transliteração de dígrafos latinos, dobra de caixa e colapso de espaços.
/// </summary>
public sealed class UnicodeSlugNormalizer
{
    public string? NormalizeUnicode(string? input, SqlUnicodeForm form = SqlUnicodeForm.Nfc)
    {
        if (input is null)
        {
            return null;
        }

        return input.Normalize(ToNormalizationForm(form));
    }

    public bool? IsNormalized(string? input, SqlUnicodeForm form = SqlUnicodeForm.Nfc)
    {
        if (input is null)
        {
            return null;
        }

        return input.IsNormalized(ToNormalizationForm(form));
    }

    public string? Unaccent(string? input, bool applyCompatibilityDecomposition = true)
    {
        if (input is null)
        {
            return null;
        }

        NormalizationForm form = applyCompatibilityDecomposition
            ? NormalizationForm.FormKD
            : NormalizationForm.FormD;
        string decomposed = input.Normalize(form);
        StringBuilder sb = new(decomposed.Length);

        foreach (Rune rune in decomposed.EnumerateRunes())
        {
            UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (TryTransliterateSpecialLatin(rune.Value, out string? replacement))
            {
                sb.Append(replacement);
            }
            else
            {
                AppendRune(sb, rune);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public string? CaseFold(string? input)
    {
        if (input is null)
        {
            return null;
        }

        string compat = input.Normalize(NormalizationForm.FormKC);
        StringBuilder sb = new(compat.Length);
        foreach (Rune rune in compat.EnumerateRunes())
        {
            if (rune.Value is 'ß' or 'ẞ')
            {
                sb.Append("ss");
            }
            else
            {
                AppendRune(sb, Rune.ToLowerInvariant(rune));
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public string? CollapseWhitespace(string? input, bool trimEnds = true)
    {
        if (input is null)
        {
            return null;
        }

        StringBuilder sb = new(input.Length);
        bool pendingSpace = false;
        bool hasContent = false;

        foreach (Rune rune in input.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (hasContent || !trimEnds)
                {
                    pendingSpace = true;
                }
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            AppendRune(sb, rune);
            hasContent = true;
        }

        if (!trimEnds && pendingSpace)
        {
            sb.Append(' ');
        }
        return sb.ToString();
    }

    public string? StripControlCharacters(string? input, bool preserveNewlinesAndTabs = false)
    {
        if (input is null)
        {
            return null;
        }

        StringBuilder sb = new(input.Length);
        foreach (Rune rune in input.EnumerateRunes())
        {
            if (preserveNewlinesAndTabs && rune.Value is '\n' or '\r' or '\t')
            {
                AppendRune(sb, rune);
                continue;
            }

            UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }
            AppendRune(sb, rune);
        }
        return sb.ToString();
    }

    public string? Slugify(string? input, SlugOptions? options = null)
    {
        SlugOptions opts = options ?? new SlugOptions();
        ValidateSlugOptions(opts);
        if (input is null)
        {
            return null;
        }

        string preProcessed = ApplyCustomTransliterations(input, opts.CustomTransliterations);
        string unaccented = Unaccent(preProcessed, applyCompatibilityDecomposition: true) ?? string.Empty;

        StringBuilder sb = new(System.Math.Min(unaccented.Length, opts.MaxLength));
        bool pendingSeparator = false;
        bool hasEmittedToken = false;

        foreach (Rune rawRune in unaccented.EnumerateRunes())
        {
            Rune rune = opts.Lowercase ? Rune.ToLowerInvariant(rawRune) : rawRune;
            if (IsSlugTokenRune(rune, opts))
            {
                int sepLen = pendingSeparator && hasEmittedToken ? opts.Separator.Length : 0;
                int runeLen = rune.Utf16SequenceLength;
                if (sb.Length + sepLen + runeLen > opts.MaxLength)
                {
                    break;
                }

                if (sepLen > 0)
                {
                    sb.Append(opts.Separator);
                }
                AppendRune(sb, rune);
                pendingSeparator = false;
                hasEmittedToken = true;
            }
            else if (hasEmittedToken && opts.Separator.Length > 0)
            {
                pendingSeparator = true;
            }
        }

        return sb.ToString();
    }

    public string SanitizeSqlIdentifier(string? input, int maxLength = 63)
    {
        if (maxLength < 1)
        {
            throw new StrataStorageException("ST4334", "O comprimento máximo de identificador SQL deve ser >= 1.");
        }
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new StrataStorageException("ST4333", "Identificador SQL não pode ser nulo ou vazio.");
        }

        string unaccented = Unaccent(input, applyCompatibilityDecomposition: true) ?? string.Empty;
        StringBuilder sb = new(System.Math.Min(unaccented.Length + 1, maxLength));
        bool pendingUnderscore = false;
        bool hasToken = false;

        foreach (Rune rune in unaccented.EnumerateRunes())
        {
            int v = rune.Value;
            bool isAsciiAlnum = (v >= 'a' && v <= 'z') || (v >= 'A' && v <= 'Z') || (v >= '0' && v <= '9');
            if (isAsciiAlnum)
            {
                if (!hasToken && v >= '0' && v <= '9')
                {
                    sb.Append('_');
                    hasToken = true;
                    if (sb.Length >= maxLength)
                    {
                        break;
                    }
                }
                else if (pendingUnderscore && hasToken)
                {
                    if (sb.Length + 1 >= maxLength)
                    {
                        break;
                    }
                    sb.Append('_');
                }

                if (sb.Length >= maxLength)
                {
                    break;
                }
                sb.Append((char)v);
                pendingUnderscore = false;
                hasToken = true;
            }
            else if (hasToken)
            {
                pendingUnderscore = true;
            }
        }

        if (!hasToken)
        {
            throw new StrataStorageException("ST4333", $"Identificador '{input}' não contém caracteres alfanuméricos válidos.");
        }

        return sb.ToString();
    }

    private static void ValidateSlugOptions(SlugOptions opts)
    {
        if (opts.MaxLength < 1)
        {
            throw new StrataStorageException("ST4331", "MaxLength do slug deve ser maior ou igual a 1.");
        }
        if (opts.Separator is null)
        {
            throw new StrataStorageException("ST4332", "O separador do slug não pode ser nulo.");
        }
        for (int i = 0; i < opts.Separator.Length; i++)
        {
            if (char.IsWhiteSpace(opts.Separator[i]))
            {
                throw new StrataStorageException("ST4332", "O separador do slug não pode conter espaços em branco.");
            }
        }
    }

    private static string ApplyCustomTransliterations(string input, IReadOnlyDictionary<char, string>? map)
    {
        if (map is null || map.Count == 0)
        {
            return input;
        }

        StringBuilder sb = new(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (map.TryGetValue(ch, out string? replacement))
            {
                sb.Append(replacement);
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static bool IsSlugTokenRune(Rune rune, SlugOptions opts)
    {
        int v = rune.Value;
        if ((v >= 'a' && v <= 'z') || (v >= 'A' && v <= 'Z') || (v >= '0' && v <= '9'))
        {
            return true;
        }
        if (opts.PreserveUnderscores && v == '_')
        {
            return true;
        }
        return opts.AllowNonAsciiLetters && Rune.IsLetterOrDigit(rune);
    }

    private static bool TryTransliterateSpecialLatin(int codePoint, out string? replacement)
    {
        replacement = codePoint switch
        {
            'ß' => "ss",
            'ẞ' => "SS",
            'æ' => "ae",
            'Æ' => "AE",
            'œ' => "oe",
            'Œ' => "OE",
            'ø' => "o",
            'Ø' => "O",
            'ł' => "l",
            'Ł' => "L",
            'đ' => "d",
            'Đ' => "D",
            'ð' => "d",
            'Ð' => "D",
            'þ' => "th",
            'Þ' => "TH",
            'ı' => "i",
            'İ' => "I",
            _ => null
        };
        return replacement is not null;
    }

    private static NormalizationForm ToNormalizationForm(SqlUnicodeForm form) => form switch
    {
        SqlUnicodeForm.Nfc => NormalizationForm.FormC,
        SqlUnicodeForm.Nfd => NormalizationForm.FormD,
        SqlUnicodeForm.Nfkc => NormalizationForm.FormKC,
        SqlUnicodeForm.Nfkd => NormalizationForm.FormKD,
        _ => throw new StrataStorageException("ST4330", $"Forma de normalização Unicode desconhecida: {form}.")
    };

    private static void AppendRune(StringBuilder sb, Rune rune)
    {
        Span<char> buffer = stackalloc char[2];
        int written = rune.EncodeToUtf16(buffer);
        sb.Append(buffer[..written]);
    }
}
