using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Strings;

/// <summary>
/// Biblioteca de funções escalares SQL ANSI/PostgreSQL para manipulação de cadeias de caracteres
/// com indexação 1-based, propagação estrita de NULL e preservação de pares substitutos UTF-16 via <see cref="Rune"/>.
/// </summary>
public sealed class StringScalarFunctions
{
    public const int DefaultMaxRepeatLength = 16 * 1024 * 1024;

    private readonly int _maxRepeatLength;

    public StringScalarFunctions(int maxRepeatLength = DefaultMaxRepeatLength)
    {
        if (maxRepeatLength <= 0)
        {
            throw new StrataStorageException("ST4300", "O comprimento máximo de repetição deve ser positivo.");
        }

        _maxRepeatLength = maxRepeatLength;
    }

    public int MaxRepeatLength => _maxRepeatLength;

    public string Concat(params string?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        StringBuilder sb = new();
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is not null)
            {
                sb.Append(values[i]);
            }
        }
        return sb.ToString();
    }

    public string? ConcatWs(string? separator, params string?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (separator is null)
        {
            return null;
        }

        StringBuilder sb = new();
        bool hasElement = false;
        for (int i = 0; i < values.Length; i++)
        {
            string? item = values[i];
            if (item is null)
            {
                continue;
            }
            if (hasElement)
            {
                sb.Append(separator);
            }
            sb.Append(item);
            hasElement = true;
        }
        return sb.ToString();
    }

    public int? CharLength(string? input)
    {
        if (input is null)
        {
            return null;
        }

        int count = 0;
        foreach (Rune _ in input.EnumerateRunes())
        {
            count++;
        }
        return count;
    }

    public int? OctetLength(string? input)
    {
        return input is null ? null : Encoding.UTF8.GetByteCount(input);
    }

    public long? BitLength(string? input)
    {
        return input is null ? null : (long)Encoding.UTF8.GetByteCount(input) * 8L;
    }

    public string? Upper(string? input) => input?.ToUpperInvariant();

    public string? Lower(string? input) => input?.ToLowerInvariant();

    public string? InitCap(string? input)
    {
        if (input is null)
        {
            return null;
        }

        StringBuilder sb = new(input.Length);
        bool atWordStart = true;
        foreach (Rune rune in input.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                Rune transformed = atWordStart
                    ? Rune.ToUpperInvariant(rune)
                    : Rune.ToLowerInvariant(rune);
                AppendRune(sb, transformed);
                atWordStart = false;
            }
            else
            {
                AppendRune(sb, rune);
                atWordStart = true;
            }
        }
        return sb.ToString();
    }

    public string? Substring(string? input, int startPosition, int? length = null)
    {
        if (length is < 0)
        {
            throw new StrataStorageException("ST4301", "O comprimento de SUBSTRING não pode ser negativo.");
        }
        if (input is null)
        {
            return null;
        }

        List<Rune> runes = ToRunes(input);
        long zeroStart = (long)startPosition - 1L;

        if (length is null)
        {
            int start = (int)System.Math.Clamp(zeroStart, 0L, runes.Count);
            return FromRunes(runes, start, runes.Count - start);
        }

        long zeroEnd = zeroStart + length.Value;
        int clampedStart = (int)System.Math.Clamp(zeroStart, 0L, runes.Count);
        int clampedEnd = (int)System.Math.Clamp(zeroEnd, 0L, runes.Count);
        int take = System.Math.Max(0, clampedEnd - clampedStart);
        return FromRunes(runes, clampedStart, take);
    }

    public string? Left(string? input, int count)
    {
        if (input is null)
        {
            return null;
        }
        if (count == 0)
        {
            return string.Empty;
        }

        List<Rune> runes = ToRunes(input);
        if (count > 0)
        {
            return FromRunes(runes, 0, System.Math.Min(count, runes.Count));
        }

        long keep = (long)runes.Count + count;
        return keep <= 0 ? string.Empty : FromRunes(runes, 0, (int)keep);
    }

    public string? Right(string? input, int count)
    {
        if (input is null)
        {
            return null;
        }
        if (count == 0)
        {
            return string.Empty;
        }

        List<Rune> runes = ToRunes(input);
        if (count > 0)
        {
            int take = System.Math.Min(count, runes.Count);
            return FromRunes(runes, runes.Count - take, take);
        }

        long skip = -(long)count;
        return skip >= runes.Count
            ? string.Empty
            : FromRunes(runes, (int)skip, runes.Count - (int)skip);
    }

    public string? Trim(string? input, string? characters = null) =>
        TrimCore(input, characters, trimStart: true, trimEnd: true);

    public string? LTrim(string? input, string? characters = null) =>
        TrimCore(input, characters, trimStart: true, trimEnd: false);

    public string? RTrim(string? input, string? characters = null) =>
        TrimCore(input, characters, trimStart: false, trimEnd: true);

    public string? LPad(string? input, int targetLength, string? fill = " ") =>
        PadCore(input, targetLength, fill, padLeft: true);

    public string? RPad(string? input, int targetLength, string? fill = " ") =>
        PadCore(input, targetLength, fill, padLeft: false);

    public int? Position(string? substring, string? input, int startPosition = 1)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4303", "A posição inicial em POSITION deve ser maior ou igual a 1.");
        }
        if (substring is null || input is null)
        {
            return null;
        }

        List<Rune> haystack = ToRunes(input);
        List<Rune> needle = ToRunes(substring);
        int startIndex = startPosition - 1;

        if (needle.Count == 0)
        {
            return startIndex <= haystack.Count ? startPosition : 0;
        }
        if (startIndex + needle.Count > haystack.Count)
        {
            return 0;
        }

        int limit = haystack.Count - needle.Count;
        for (int i = startIndex; i <= limit; i++)
        {
            bool matched = true;
            for (int j = 0; j < needle.Count; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
            {
                return i + 1;
            }
        }
        return 0;
    }

    public int? Strpos(string? input, string? substring) => Position(substring, input, 1);

    public string? Replace(string? input, string? from, string? to)
    {
        if (input is null || from is null || to is null)
        {
            return null;
        }
        if (from.Length == 0)
        {
            return input;
        }

        return input.Replace(from, to, StringComparison.Ordinal);
    }

    public string? Translate(string? input, string? fromChars, string? toChars)
    {
        if (input is null || fromChars is null || toChars is null)
        {
            return null;
        }

        List<Rune> fromRunes = ToRunes(fromChars);
        List<Rune> toRunes = ToRunes(toChars);
        Dictionary<Rune, Rune?> map = new();
        for (int i = 0; i < fromRunes.Count; i++)
        {
            if (!map.ContainsKey(fromRunes[i]))
            {
                map[fromRunes[i]] = i < toRunes.Count ? toRunes[i] : null;
            }
        }

        StringBuilder sb = new(input.Length);
        foreach (Rune rune in input.EnumerateRunes())
        {
            if (map.TryGetValue(rune, out Rune? replacement))
            {
                if (replacement is Rune target)
                {
                    AppendRune(sb, target);
                }
            }
            else
            {
                AppendRune(sb, rune);
            }
        }
        return sb.ToString();
    }

    public string? SplitPart(string? input, string? delimiter, int fieldNumber)
    {
        if (fieldNumber == 0)
        {
            throw new StrataStorageException("ST4304", "O índice do campo em SPLIT_PART não pode ser zero.");
        }
        if (input is null || delimiter is null)
        {
            return null;
        }
        if (delimiter.Length == 0)
        {
            return System.Math.Abs(fieldNumber) == 1 ? input : string.Empty;
        }

        string[] parts = input.Split(delimiter, StringSplitOptions.None);
        if (fieldNumber > 0)
        {
            int index = fieldNumber - 1;
            return index < parts.Length ? parts[index] : string.Empty;
        }

        long reverseIndex = (long)parts.Length + fieldNumber;
        return reverseIndex >= 0 && reverseIndex < parts.Length
            ? parts[(int)reverseIndex]
            : string.Empty;
    }

    public string? Repeat(string? input, int count)
    {
        if (count < 0)
        {
            throw new StrataStorageException("ST4305", "A contagem de REPEAT não pode ser negativa.");
        }
        if (input is null)
        {
            return null;
        }
        if (count == 0 || input.Length == 0)
        {
            return string.Empty;
        }

        long totalChars = (long)input.Length * count;
        if (totalChars > _maxRepeatLength)
        {
            throw new StrataStorageException(
                "ST4306",
                $"Resultado de REPEAT ({totalChars} chars) excede o limite de {_maxRepeatLength} chars.");
        }

        StringBuilder sb = new((int)totalChars);
        for (int i = 0; i < count; i++)
        {
            sb.Append(input);
        }
        return sb.ToString();
    }

    public string? Reverse(string? input)
    {
        if (input is null)
        {
            return null;
        }

        List<Rune> runes = ToRunes(input);
        StringBuilder sb = new(input.Length);
        for (int i = runes.Count - 1; i >= 0; i--)
        {
            AppendRune(sb, runes[i]);
        }
        return sb.ToString();
    }

    public int? Ascii(string? input)
    {
        if (input is null)
        {
            return null;
        }

        foreach (Rune rune in input.EnumerateRunes())
        {
            return rune.Value;
        }
        return 0;
    }

    public string Chr(int codePoint)
    {
        if (codePoint <= 0 || !Rune.TryCreate(codePoint, out Rune rune))
        {
            throw new StrataStorageException(
                "ST4307",
                string.Create(CultureInfo.InvariantCulture, $"Ponto de código inválido para CHR: {codePoint}."));
        }

        return rune.ToString();
    }

    public string? Overlay(string? input, string? replacement, int startPosition, int? length = null)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4308", "A posição inicial em OVERLAY deve ser maior ou igual a 1.");
        }
        if (length is < 0)
        {
            throw new StrataStorageException("ST4301", "O comprimento de substituição em OVERLAY não pode ser negativo.");
        }
        if (input is null || replacement is null)
        {
            return null;
        }

        List<Rune> src = ToRunes(input);
        List<Rune> rep = ToRunes(replacement);
        int replaceLen = length ?? rep.Count;
        int prefixCount = System.Math.Min(startPosition - 1, src.Count);
        int suffixStart = (int)System.Math.Min((long)prefixCount + replaceLen, src.Count);

        StringBuilder sb = new(input.Length + replacement.Length);
        for (int i = 0; i < prefixCount; i++)
        {
            AppendRune(sb, src[i]);
        }
        for (int i = 0; i < rep.Count; i++)
        {
            AppendRune(sb, rep[i]);
        }
        for (int i = suffixStart; i < src.Count; i++)
        {
            AppendRune(sb, src[i]);
        }
        return sb.ToString();
    }

    public int? LevenshteinDistance(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        List<Rune> a = ToRunes(left);
        List<Rune> b = ToRunes(right);
        if (b.Count > a.Count)
        {
            (a, b) = (b, a);
        }

        int[] prev = new int[b.Count + 1];
        int[] curr = new int[b.Count + 1];
        for (int j = 0; j <= b.Count; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Count; i++)
        {
            curr[0] = i;
            Rune ca = a[i - 1];
            for (int j = 1; j <= b.Count; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                int del = prev[j] + 1;
                int ins = curr[j - 1] + 1;
                int sub = prev[j - 1] + cost;
                curr[j] = System.Math.Min(del, System.Math.Min(ins, sub));
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Count];
    }

    private static string? TrimCore(string? input, string? characters, bool trimStart, bool trimEnd)
    {
        if (input is null)
        {
            return null;
        }

        List<Rune> runes = ToRunes(input);
        HashSet<Rune>? charSet = characters is null ? null : new HashSet<Rune>(ToRunes(characters));

        int start = 0;
        int end = runes.Count;
        if (trimStart)
        {
            while (start < end && ShouldTrimRune(runes[start], charSet))
            {
                start++;
            }
        }
        if (trimEnd)
        {
            while (end > start && ShouldTrimRune(runes[end - 1], charSet))
            {
                end--;
            }
        }
        return FromRunes(runes, start, end - start);
    }

    private string? PadCore(string? input, int targetLength, string? fill, bool padLeft)
    {
        if (targetLength < 0)
        {
            throw new StrataStorageException("ST4302", "O tamanho alvo de preenchimento não pode ser negativo.");
        }
        if (targetLength > _maxRepeatLength)
        {
            throw new StrataStorageException("ST4306", "O tamanho alvo de preenchimento excede o limite máximo.");
        }
        if (input is null || fill is null)
        {
            return null;
        }

        List<Rune> runes = ToRunes(input);
        if (targetLength <= runes.Count)
        {
            return FromRunes(runes, 0, targetLength);
        }

        List<Rune> fillRunes = ToRunes(fill);
        if (fillRunes.Count == 0)
        {
            return input;
        }

        int padCount = targetLength - runes.Count;
        StringBuilder sb = new(targetLength);
        if (padLeft)
        {
            for (int i = 0; i < padCount; i++)
            {
                AppendRune(sb, fillRunes[i % fillRunes.Count]);
            }
        }
        for (int i = 0; i < runes.Count; i++)
        {
            AppendRune(sb, runes[i]);
        }
        if (!padLeft)
        {
            for (int i = 0; i < padCount; i++)
            {
                AppendRune(sb, fillRunes[i % fillRunes.Count]);
            }
        }
        return sb.ToString();
    }

    private static bool ShouldTrimRune(Rune rune, HashSet<Rune>? charSet) =>
        charSet is null ? Rune.IsWhiteSpace(rune) : charSet.Contains(rune);

    private static List<Rune> ToRunes(string text)
    {
        List<Rune> list = new(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            list.Add(rune);
        }
        return list;
    }

    private static string FromRunes(List<Rune> runes, int start, int count)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(count);
        int end = start + count;
        for (int i = start; i < end; i++)
        {
            AppendRune(sb, runes[i]);
        }
        return sb.ToString();
    }

    private static void AppendRune(StringBuilder sb, Rune rune)
    {
        Span<char> buffer = stackalloc char[2];
        int written = rune.EncodeToUtf16(buffer);
        sb.Append(buffer[..written]);
    }
}
