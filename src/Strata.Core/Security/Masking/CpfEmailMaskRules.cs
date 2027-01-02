using System;
using System.Text;

namespace Strata.Core.Security.Masking;

public static class CpfEmailMaskRules
{
    private const int CpfDigitLength = 11;
    private const int MaxEmailTotalLength = 254;
    private const int MaxEmailLocalLength = 64;
    private const int MaxEmailDomainLength = 253;

    public static string ExtractDigits(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        StringBuilder builder = new(input.Length);
        foreach (char ch in input)
        {
            if (ch >= '0' && ch <= '9')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public static bool IsValidCpf(string? cpf)
    {
        if (string.IsNullOrWhiteSpace(cpf))
        {
            return false;
        }

        string digits = ExtractDigits(cpf);
        if (digits.Length != CpfDigitLength)
        {
            return false;
        }

        bool allSame = true;
        for (int i = 1; i < CpfDigitLength; i++)
        {
            if (digits[i] != digits[0])
            {
                allSame = false;
                break;
            }
        }

        if (allSame)
        {
            return false;
        }

        int firstCheck = ComputeCpfCheckDigit(digits, 9, 10);
        if (firstCheck != digits[9] - '0')
        {
            return false;
        }

        int secondCheck = ComputeCpfCheckDigit(digits, 10, 11);
        return secondCheck == digits[10] - '0';
    }

    public static string FormatCpf(string cpf)
    {
        ArgumentNullException.ThrowIfNull(cpf);

        string digits = ExtractDigits(cpf);
        if (digits.Length != CpfDigitLength)
        {
            throw new FormatException($"CPF must contain exactly {CpfDigitLength} digits, found {digits.Length}.");
        }

        return $"{digits[..3]}.{digits[3..6]}.{digits[6..9]}-{digits[9..11]}";
    }

    public static string MaskCpf(string? cpf, char maskChar = '*', bool preserveEnds = true)
    {
        if (string.IsNullOrEmpty(cpf))
        {
            return string.Empty;
        }

        string digits = ExtractDigits(cpf);
        bool hasPunctuation = cpf.Contains('.') || cpf.Contains('-');

        if (digits.Length != CpfDigitLength)
        {
            return MaskAllDigitsPreservingPunctuation(cpf, maskChar);
        }

        string m3 = new(maskChar, 3);
        string m2 = new(maskChar, 2);

        if (preserveEnds)
        {
            return hasPunctuation
                ? $"{digits[..3]}.{m3}.{m3}-{digits[9..11]}"
                : $"{digits[..3]}{m3}{m3}{digits[9..11]}";
        }

        return hasPunctuation
            ? $"{m3}.{digits[3..6]}.{digits[6..9]}-{m2}"
            : $"{m3}{digits[3..6]}{digits[6..9]}{m2}";
    }

    public static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > MaxEmailTotalLength)
        {
            return false;
        }

        foreach (char ch in email)
        {
            if (char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        int atIndex = email.IndexOf('@');
        if (atIndex <= 0 || atIndex != email.LastIndexOf('@'))
        {
            return false;
        }

        string local = email[..atIndex];
        string domain = email[(atIndex + 1)..];

        if (local.Length == 0 || local.Length > MaxEmailLocalLength)
        {
            return false;
        }

        if (domain.Length == 0 || domain.Length > MaxEmailDomainLength)
        {
            return false;
        }

        if (local.StartsWith('.') || local.EndsWith('.') || local.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return domain.Contains('.');
    }

    public static string MaskEmail(string? email, char maskChar = '*', bool maskDomain = false)
    {
        if (string.IsNullOrEmpty(email))
        {
            return string.Empty;
        }

        int atIndex = email.IndexOf('@');
        if (atIndex <= 0 || atIndex >= email.Length - 1 || atIndex != email.LastIndexOf('@'))
        {
            return MaskSegment(email, maskChar);
        }

        string local = email[..atIndex];
        string domain = email[(atIndex + 1)..];

        string maskedLocal = MaskSegment(local, maskChar);
        string maskedDomain = maskDomain ? MaskDomainPreservingTld(domain, maskChar) : domain;
        return $"{maskedLocal}@{maskedDomain}";
    }

    public static string MaskPhone(string? phone, char maskChar = '*')
    {
        if (string.IsNullOrEmpty(phone))
        {
            return string.Empty;
        }

        int totalDigits = 0;
        foreach (char ch in phone)
        {
            if (char.IsAsciiDigit(ch))
            {
                totalDigits++;
            }
        }

        int digitsToMask = totalDigits <= 4 ? totalDigits : totalDigits - 4;
        StringBuilder builder = new(phone.Length);
        int maskedSoFar = 0;

        foreach (char ch in phone)
        {
            if (char.IsAsciiDigit(ch) && maskedSoFar < digitsToMask)
            {
                builder.Append(maskChar);
                maskedSoFar++;
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public static string MaskCardNumber(string? cardNumber, char maskChar = '*', bool preserveBin = false)
    {
        if (string.IsNullOrEmpty(cardNumber))
        {
            return string.Empty;
        }

        int totalDigits = 0;
        foreach (char ch in cardNumber)
        {
            if (char.IsAsciiDigit(ch))
            {
                totalDigits++;
            }
        }

        if (totalDigits <= 4)
        {
            return MaskAllDigitsPreservingPunctuation(cardNumber, maskChar);
        }

        int prefixKeep = preserveBin && totalDigits > 10 ? 6 : 0;
        int suffixStartIndex = totalDigits - 4;
        int digitIndex = 0;
        StringBuilder builder = new(cardNumber.Length);

        foreach (char ch in cardNumber)
        {
            if (char.IsAsciiDigit(ch))
            {
                bool keep = digitIndex < prefixKeep || digitIndex >= suffixStartIndex;
                builder.Append(keep ? ch : maskChar);
                digitIndex++;
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public static string MaskTextWithPatterns(string? text, char maskChar = '*')
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string[] tokens = text.Split(' ');
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (token.Contains('@') && IsValidEmail(TrimEdgePunctuation(token, out string leading, out string trailing)))
            {
                string core = TrimEdgePunctuation(token, out leading, out trailing);
                tokens[i] = string.Concat(leading, MaskEmail(core, maskChar), trailing);
            }
            else
            {
                string core = TrimEdgePunctuation(token, out leading, out trailing);
                if (core.Length == 14 && IsFormattedCpfPattern(core))
                {
                    tokens[i] = string.Concat(leading, MaskCpf(core, maskChar), trailing);
                }
            }
        }

        return string.Join(' ', tokens);
    }

    private static int ComputeCpfCheckDigit(string digits, int length, int startWeight)
    {
        int sum = 0;
        for (int i = 0; i < length; i++)
        {
            sum += (digits[i] - '0') * (startWeight - i);
        }

        int remainder = sum % 11;
        return remainder < 2 ? 0 : 11 - remainder;
    }

    private static string MaskAllDigitsPreservingPunctuation(string value, char maskChar)
    {
        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            builder.Append(char.IsAsciiDigit(ch) ? maskChar : ch);
        }

        return builder.ToString();
    }

    private static string MaskSegment(string segment, char maskChar)
    {
        return segment.Length switch
        {
            0 => string.Empty,
            1 => maskChar.ToString(),
            2 => string.Concat(segment[0], maskChar),
            _ => string.Concat(segment[0], new string(maskChar, segment.Length - 2), segment[^1])
        };
    }

    private static string MaskDomainPreservingTld(string domain, char maskChar)
    {
        int lastDot = domain.LastIndexOf('.');
        if (lastDot <= 0)
        {
            return MaskSegment(domain, maskChar);
        }

        string namePart = domain[..lastDot];
        string tldPart = domain[lastDot..];
        return string.Concat(MaskSegment(namePart, maskChar), tldPart);
    }

    private static bool IsFormattedCpfPattern(string value)
    {
        if (value[3] != '.' || value[7] != '.' || value[11] != '-')
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (i == 3 || i == 7 || i == 11)
            {
                continue;
            }

            if (!char.IsAsciiDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string TrimEdgePunctuation(string token, out string leading, out string trailing)
    {
        int start = 0;
        while (start < token.Length && (token[start] == '(' || token[start] == '[' || token[start] == '"' || token[start] == '\''))
        {
            start++;
        }

        int end = token.Length;
        while (end > start && (token[end - 1] == ')' || token[end - 1] == ']' || token[end - 1] == ',' || token[end - 1] == ';' || token[end - 1] == '.' || token[end - 1] == '"' || token[end - 1] == '\''))
        {
            end--;
        }

        leading = token[..start];
        trailing = token[end..];
        return token[start..end];
    }
}
