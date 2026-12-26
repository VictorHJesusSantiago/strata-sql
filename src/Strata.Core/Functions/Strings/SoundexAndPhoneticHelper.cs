using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Strings;

/// <summary>
/// Algoritmos fonéticos e de similaridade aproximada para consultas SQL:
/// Soundex NARA completo (com regra H/W), DIFFERENCE, Metaphone, NYSIIS e Jaro-Winkler.
/// </summary>
public sealed class SoundexAndPhoneticHelper
{
    public string? Soundex(string? input, bool emptyReturnsZeros = true)
    {
        if (input is null)
        {
            return null;
        }

        string letters = ExtractAsciiUpperLetters(input);
        if (letters.Length == 0)
        {
            return emptyReturnsZeros ? "0000" : string.Empty;
        }

        StringBuilder result = new(4);
        result.Append(letters[0]);
        char prevCode = GetSoundexDigit(letters[0]);

        for (int i = 1; i < letters.Length && result.Length < 4; i++)
        {
            char code = GetSoundexDigit(letters[i]);
            if (code == '-')
            {
                continue;
            }
            if (code == '0')
            {
                prevCode = '0';
                continue;
            }
            if (code != prevCode)
            {
                result.Append(code);
            }
            prevCode = code;
        }

        while (result.Length < 4)
        {
            result.Append('0');
        }
        return result.ToString();
    }

    public int? Difference(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        string leftCode = Soundex(left, emptyReturnsZeros: false) ?? string.Empty;
        string rightCode = Soundex(right, emptyReturnsZeros: false) ?? string.Empty;
        if (leftCode.Length < 4 || rightCode.Length < 4)
        {
            return 0;
        }

        int score = 0;
        for (int i = 0; i < 4; i++)
        {
            if (leftCode[i] == rightCode[i])
            {
                score++;
            }
        }
        return score;
    }

    public string? Metaphone(string? input, int maxCodeLength = 4)
    {
        if (maxCodeLength < 1 || maxCodeLength > 64)
        {
            throw new StrataStorageException("ST4320", "O comprimento máximo de Metaphone deve estar entre 1 e 64.");
        }
        if (input is null)
        {
            return null;
        }

        string raw = ExtractAsciiUpperLetters(input);
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        string word = CollapseAdjacentExceptC(raw);
        int start = 0;
        StringBuilder code = new(maxCodeLength);

        if (word.Length >= 2)
        {
            string prefix = word[..2];
            if (prefix is "KN" or "GN" or "PN" or "AE" or "WR")
            {
                start = 1;
            }
            else if (prefix == "WH")
            {
                code.Append('W');
                start = 2;
            }
        }
        if (start == 0 && word[0] == 'X')
        {
            code.Append('S');
            start = 1;
        }

        for (int i = start; i < word.Length && code.Length < maxCodeLength; i++)
        {
            char ch = word[i];
            char prev = i > 0 ? word[i - 1] : '\0';
            char next = i + 1 < word.Length ? word[i + 1] : '\0';
            char next2 = i + 2 < word.Length ? word[i + 2] : '\0';

            switch (ch)
            {
                case 'A':
                case 'E':
                case 'I':
                case 'O':
                case 'U':
                    if (i == 0)
                    {
                        code.Append(ch);
                    }
                    break;
                case 'B':
                    if (!(i == word.Length - 1 && prev == 'M'))
                    {
                        code.Append('B');
                    }
                    break;
                case 'C':
                    if (next == 'I' && next2 == 'A')
                    {
                        code.Append('X');
                        i += 2;
                    }
                    else if (next == 'H')
                    {
                        code.Append(prev == 'S' ? 'K' : 'X');
                        i++;
                    }
                    else if (next is 'E' or 'I' or 'Y')
                    {
                        code.Append('S');
                    }
                    else
                    {
                        code.Append('K');
                    }
                    break;
                case 'D':
                    if (next == 'G' && next2 is 'E' or 'I' or 'Y')
                    {
                        code.Append('J');
                        i += 2;
                    }
                    else
                    {
                        code.Append('T');
                    }
                    break;
                case 'F':
                case 'J':
                case 'L':
                case 'M':
                case 'N':
                case 'R':
                    code.Append(ch);
                    break;
                case 'G':
                    bool silentGh = next == 'H' && (i + 2 == word.Length || !IsAsciiVowel(next2));
                    bool silentGn = next == 'N' && (i + 2 == word.Length || (i + 4 == word.Length && word[i + 2] == 'E' && word[i + 3] == 'D'));
                    if (silentGh || silentGn)
                    {
                        break;
                    }
                    code.Append(next is 'E' or 'I' or 'Y' ? 'J' : 'K');
                    break;
                case 'H':
                    if (IsAsciiVowel(next) && !IsAsciiVowel(prev) && prev is not ('C' or 'S' or 'P' or 'T' or 'G'))
                    {
                        code.Append('H');
                    }
                    break;
                case 'K':
                    if (prev != 'C')
                    {
                        code.Append('K');
                    }
                    break;
                case 'P':
                    if (next == 'H')
                    {
                        code.Append('F');
                        i++;
                    }
                    else
                    {
                        code.Append('P');
                    }
                    break;
                case 'Q':
                    code.Append('K');
                    break;
                case 'S':
                    if (next == 'H')
                    {
                        code.Append('X');
                        i++;
                    }
                    else if (next == 'I' && next2 is 'O' or 'A')
                    {
                        code.Append('X');
                    }
                    else
                    {
                        code.Append('S');
                    }
                    break;
                case 'T':
                    if (next == 'I' && next2 is 'O' or 'A')
                    {
                        code.Append('X');
                    }
                    else if (next == 'H')
                    {
                        code.Append('0');
                        i++;
                    }
                    else if (!(next == 'C' && next2 == 'H'))
                    {
                        code.Append('T');
                    }
                    break;
                case 'V':
                    code.Append('F');
                    break;
                case 'W':
                case 'Y':
                    if (IsAsciiVowel(next))
                    {
                        code.Append(ch);
                    }
                    break;
                case 'X':
                    code.Append('K');
                    if (code.Length < maxCodeLength)
                    {
                        code.Append('S');
                    }
                    break;
                case 'Z':
                    code.Append('S');
                    break;
            }
        }

        return code.ToString();
    }

    public string? Nysiis(string? input, int maxLength = 6)
    {
        if (maxLength < 1 || maxLength > 64)
        {
            throw new StrataStorageException("ST4321", "O comprimento máximo de NYSIIS deve estar entre 1 e 64.");
        }
        if (input is null)
        {
            return null;
        }

        string word = ExtractAsciiUpperLetters(input);
        if (word.Length == 0)
        {
            return string.Empty;
        }

        word = ApplyNysiisPrefix(word);
        word = ApplyNysiisSuffix(word);

        StringBuilder result = new(word.Length);
        result.Append(word[0]);
        for (int i = 1; i < word.Length; i++)
        {
            char curr = word[i];
            char next = i + 1 < word.Length ? word[i + 1] : '\0';
            char next2 = i + 2 < word.Length ? word[i + 2] : '\0';
            char prev = word[i - 1];
            char mapped;

            if (curr == 'E' && next == 'V')
            {
                result.Append("AF");
                i++;
                continue;
            }
            if (IsAsciiVowel(curr))
            {
                mapped = 'A';
            }
            else if (curr == 'Q')
            {
                mapped = 'G';
            }
            else if (curr == 'Z')
            {
                mapped = 'S';
            }
            else if (curr == 'M')
            {
                mapped = 'N';
            }
            else if (curr == 'K')
            {
                if (next == 'N')
                {
                    mapped = 'N';
                    i++;
                }
                else
                {
                    mapped = 'C';
                }
            }
            else if (curr == 'S' && next == 'C' && next2 == 'H')
            {
                result.Append("SSS");
                i += 2;
                continue;
            }
            else if (curr == 'P' && next == 'H')
            {
                result.Append("FF");
                i++;
                continue;
            }
            else if (curr == 'H' && (!IsAsciiVowel(prev) || !IsAsciiVowel(next)))
            {
                mapped = prev;
            }
            else if (curr == 'W' && IsAsciiVowel(prev))
            {
                mapped = prev;
            }
            else
            {
                mapped = curr;
            }

            if (result.Length == 0 || result[^1] != mapped)
            {
                result.Append(mapped);
            }
        }

        string code = result.ToString();
        if (code.Length > 1 && code.EndsWith('S'))
        {
            code = code[..^1];
        }
        if (code.Length > 2 && code.EndsWith("AY", StringComparison.Ordinal))
        {
            code = code[..^2] + "Y";
        }
        if (code.Length > 1 && code.EndsWith('A'))
        {
            code = code[..^1];
        }

        return code.Length > maxLength ? code[..maxLength] : code;
    }

    public double? JaroWinklerSimilarity(string? left, string? right, double prefixScale = 0.1)
    {
        if (double.IsNaN(prefixScale) || prefixScale < 0.0 || prefixScale > 0.25)
        {
            throw new StrataStorageException("ST4322", "O fator de prefixo Jaro-Winkler deve estar entre 0.0 e 0.25.");
        }
        if (left is null || right is null)
        {
            return null;
        }
        if (left.Length == 0 && right.Length == 0)
        {
            return 1.0;
        }
        if (left.Length == 0 || right.Length == 0)
        {
            return 0.0;
        }

        List<Rune> a = ToRunes(left);
        List<Rune> b = ToRunes(right);
        int matchDistance = System.Math.Max(0, System.Math.Max(a.Count, b.Count) / 2 - 1);
        bool[] aMatched = new bool[a.Count];
        bool[] bMatched = new bool[b.Count];

        int matches = 0;
        for (int i = 0; i < a.Count; i++)
        {
            int start = System.Math.Max(0, i - matchDistance);
            int end = System.Math.Min(i + matchDistance + 1, b.Count);
            for (int j = start; j < end; j++)
            {
                if (!bMatched[j] && a[i] == b[j])
                {
                    aMatched[i] = true;
                    bMatched[j] = true;
                    matches++;
                    break;
                }
            }
        }

        if (matches == 0)
        {
            return 0.0;
        }

        int transpositions = 0;
        int bIdx = 0;
        for (int i = 0; i < a.Count; i++)
        {
            if (!aMatched[i])
            {
                continue;
            }
            while (!bMatched[bIdx])
            {
                bIdx++;
            }
            if (a[i] != b[bIdx])
            {
                transpositions++;
            }
            bIdx++;
        }

        double m = matches;
        double jaro = ((m / a.Count) + (m / b.Count) + ((m - transpositions / 2.0) / m)) / 3.0;

        int prefix = 0;
        int maxPrefix = System.Math.Min(4, System.Math.Min(a.Count, b.Count));
        while (prefix < maxPrefix && a[prefix] == b[prefix])
        {
            prefix++;
        }
        return jaro + (prefix * prefixScale * (1.0 - jaro));
    }

    public bool? ArePhoneticallyEquivalent(string? left, string? right, bool requireMetaphoneMatch = true)
    {
        if (left is null || right is null)
        {
            return null;
        }

        bool soundexEqual = string.Equals(Soundex(left), Soundex(right), StringComparison.Ordinal);
        if (!soundexEqual || !requireMetaphoneMatch)
        {
            return soundexEqual;
        }

        return string.Equals(Metaphone(left), Metaphone(right), StringComparison.Ordinal);
    }

    private static string ApplyNysiisPrefix(string word)
    {
        if (word.StartsWith("MAC", StringComparison.Ordinal))
        {
            return "MCC" + word[3..];
        }
        if (word.StartsWith("KN", StringComparison.Ordinal))
        {
            return "NN" + word[2..];
        }
        if (word.StartsWith('K'))
        {
            return "C" + word[1..];
        }
        if (word.StartsWith("PH", StringComparison.Ordinal) || word.StartsWith("PF", StringComparison.Ordinal))
        {
            return "FF" + word[2..];
        }
        if (word.StartsWith("SCH", StringComparison.Ordinal))
        {
            return "SSS" + word[3..];
        }
        return word;
    }

    private static string ApplyNysiisSuffix(string word)
    {
        if (word.Length <= 2)
        {
            return word;
        }
        if (word.EndsWith("EE", StringComparison.Ordinal) || word.EndsWith("IE", StringComparison.Ordinal))
        {
            return word[..^2] + "Y";
        }
        if (word.EndsWith("DT", StringComparison.Ordinal) ||
            word.EndsWith("RT", StringComparison.Ordinal) ||
            word.EndsWith("RD", StringComparison.Ordinal) ||
            word.EndsWith("NT", StringComparison.Ordinal) ||
            word.EndsWith("ND", StringComparison.Ordinal))
        {
            return word[..^2] + "D";
        }
        return word;
    }

    private static string CollapseAdjacentExceptC(string word)
    {
        StringBuilder sb = new(word.Length);
        char prev = '\0';
        for (int i = 0; i < word.Length; i++)
        {
            char ch = word[i];
            if (ch != prev || ch == 'C')
            {
                sb.Append(ch);
                prev = ch;
            }
        }
        return sb.ToString();
    }

    private static char GetSoundexDigit(char upperLetter) => upperLetter switch
    {
        'B' or 'F' or 'P' or 'V' => '1',
        'C' or 'G' or 'J' or 'K' or 'Q' or 'S' or 'X' or 'Z' => '2',
        'D' or 'T' => '3',
        'L' => '4',
        'M' or 'N' => '5',
        'R' => '6',
        'H' or 'W' => '-',
        _ => '0'
    };

    private static bool IsAsciiVowel(char ch) => ch is 'A' or 'E' or 'I' or 'O' or 'U';

    private static string ExtractAsciiUpperLetters(string input)
    {
        string normalized = input.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(normalized.Length);
        for (int i = 0; i < normalized.Length; i++)
        {
            char ch = normalized[i];
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            switch (ch)
            {
                case 'ß':
                case 'ẞ':
                    sb.Append("SS");
                    continue;
                case 'æ':
                case 'Æ':
                    sb.Append("AE");
                    continue;
                case 'œ':
                case 'Œ':
                    sb.Append("OE");
                    continue;
                case 'ø':
                case 'Ø':
                    sb.Append('O');
                    continue;
                case 'ł':
                case 'Ł':
                    sb.Append('L');
                    continue;
                case 'đ':
                case 'Đ':
                    sb.Append('D');
                    continue;
            }

            char upper = char.ToUpperInvariant(ch);
            if (upper >= 'A' && upper <= 'Z')
            {
                sb.Append(upper);
            }
        }
        return sb.ToString();
    }

    private static List<Rune> ToRunes(string text)
    {
        List<Rune> list = new(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            list.Add(rune);
        }
        return list;
    }
}
