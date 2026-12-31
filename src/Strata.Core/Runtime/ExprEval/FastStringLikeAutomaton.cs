using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Runtime.ExprEval;

public sealed class FastStringLikeAutomaton
{
    private enum FastPathKind
    {
        General,
        Exact,
        Prefix,
        Suffix,
        Contains,
        PrefixAndSuffix,
        MatchAll
    }

    private enum TokenKind
    {
        Literal,
        AnyChar,
        AnySequence
    }

    private readonly record struct PatternToken(TokenKind Kind, char Value);

    private readonly PatternToken[] _tokens;
    private readonly StringComparison _comparison;
    private readonly FastPathKind _fastPath;
    private readonly string _primaryLiteral;
    private readonly string _secondaryLiteral;

    private FastStringLikeAutomaton(
        PatternToken[] tokens,
        StringComparison comparison,
        FastPathKind fastPath,
        string primaryLiteral,
        string secondaryLiteral)
    {
        _tokens = tokens;
        _comparison = comparison;
        _fastPath = fastPath;
        _primaryLiteral = primaryLiteral;
        _secondaryLiteral = secondaryLiteral;
    }

    public int TokenCount => _tokens.Length;
    public bool IsCaseSensitive => _comparison == StringComparison.Ordinal;

    public static FastStringLikeAutomaton Compile(string pattern, bool caseSensitive = true, char? escapeChar = null)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        StringComparison comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        List<PatternToken> tokens = ParseTokens(pattern, escapeChar);
        (FastPathKind kind, string primary, string secondary) = ClassifyFastPath(tokens);
        return new FastStringLikeAutomaton(tokens.ToArray(), comparison, kind, primary, secondary);
    }

    public bool? EvaluateNullable(string? input)
    {
        if (input is null)
        {
            return null;
        }

        return IsMatch(input.AsSpan());
    }

    public bool IsMatch(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return IsMatch(input.AsSpan());
    }

    public bool IsMatch(ReadOnlySpan<char> input)
    {
        return _fastPath switch
        {
            FastPathKind.MatchAll => true,
            FastPathKind.Exact => input.Equals(_primaryLiteral.AsSpan(), _comparison),
            FastPathKind.Prefix => input.StartsWith(_primaryLiteral.AsSpan(), _comparison),
            FastPathKind.Suffix => input.EndsWith(_primaryLiteral.AsSpan(), _comparison),
            FastPathKind.Contains => input.IndexOf(_primaryLiteral.AsSpan(), _comparison) >= 0,
            FastPathKind.PrefixAndSuffix =>
                input.Length >= _primaryLiteral.Length + _secondaryLiteral.Length &&
                input.StartsWith(_primaryLiteral.AsSpan(), _comparison) &&
                input.EndsWith(_secondaryLiteral.AsSpan(), _comparison),
            _ => MatchGeneral(input)
        };
    }

    public string? TryExtractPrefix()
    {
        if (_tokens.Length == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        for (int i = 0; i < _tokens.Length; i++)
        {
            if (_tokens[i].Kind != TokenKind.Literal)
            {
                break;
            }

            sb.Append(_tokens[i].Value);
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private bool MatchGeneral(ReadOnlySpan<char> input)
    {
        int ti = 0;
        int si = 0;
        int starTokenIdx = -1;
        int starMatchIdx = 0;

        while (si < input.Length)
        {
            if (ti < _tokens.Length && _tokens[ti].Kind == TokenKind.AnySequence)
            {
                starTokenIdx = ti++;
                starMatchIdx = si;
            }
            else if (ti < _tokens.Length &&
                     (_tokens[ti].Kind == TokenKind.AnyChar || CharsEqual(input[si], _tokens[ti].Value)))
            {
                ti++;
                si++;
            }
            else if (starTokenIdx >= 0)
            {
                ti = starTokenIdx + 1;
                si = ++starMatchIdx;
            }
            else
            {
                return false;
            }
        }

        while (ti < _tokens.Length && _tokens[ti].Kind == TokenKind.AnySequence)
        {
            ti++;
        }

        return ti == _tokens.Length;
    }

    private bool CharsEqual(char a, char b)
    {
        if (_comparison == StringComparison.Ordinal)
        {
            return a == b;
        }

        return char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }

    private static List<PatternToken> ParseTokens(string pattern, char? escapeChar)
    {
        List<PatternToken> tokens = new(pattern.Length);
        bool previousWasWildcard = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (escapeChar.HasValue && c == escapeChar.Value)
            {
                if (i + 1 >= pattern.Length)
                {
                    throw new FormatException($"Dangling escape character '{escapeChar.Value}' at end of LIKE pattern.");
                }

                tokens.Add(new PatternToken(TokenKind.Literal, pattern[++i]));
                previousWasWildcard = false;
            }
            else if (c == '%')
            {
                if (!previousWasWildcard)
                {
                    tokens.Add(new PatternToken(TokenKind.AnySequence, '%'));
                    previousWasWildcard = true;
                }
            }
            else if (c == '_')
            {
                tokens.Add(new PatternToken(TokenKind.AnyChar, '_'));
                previousWasWildcard = false;
            }
            else
            {
                tokens.Add(new PatternToken(TokenKind.Literal, c));
                previousWasWildcard = false;
            }
        }

        return tokens;
    }

    private static (FastPathKind Kind, string Primary, string Secondary) ClassifyFastPath(List<PatternToken> tokens)
    {
        if (tokens.Count == 1 && tokens[0].Kind == TokenKind.AnySequence)
        {
            return (FastPathKind.MatchAll, string.Empty, string.Empty);
        }

        int starCount = 0;
        int firstStar = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.AnyChar)
            {
                return (FastPathKind.General, string.Empty, string.Empty);
            }

            if (tokens[i].Kind == TokenKind.AnySequence)
            {
                starCount++;
                if (firstStar < 0) firstStar = i;
            }
        }

        if (starCount == 0)
        {
            return (FastPathKind.Exact, ExtractLiteral(tokens, 0, tokens.Count), string.Empty);
        }

        if (starCount == 1)
        {
            if (firstStar == tokens.Count - 1)
            {
                return (FastPathKind.Prefix, ExtractLiteral(tokens, 0, firstStar), string.Empty);
            }

            if (firstStar == 0)
            {
                return (FastPathKind.Suffix, ExtractLiteral(tokens, 1, tokens.Count - 1), string.Empty);
            }

            string prefix = ExtractLiteral(tokens, 0, firstStar);
            string suffix = ExtractLiteral(tokens, firstStar + 1, tokens.Count - firstStar - 1);
            return (FastPathKind.PrefixAndSuffix, prefix, suffix);
        }

        if (starCount == 2 && tokens[0].Kind == TokenKind.AnySequence && tokens[^1].Kind == TokenKind.AnySequence)
        {
            return (FastPathKind.Contains, ExtractLiteral(tokens, 1, tokens.Count - 2), string.Empty);
        }

        return (FastPathKind.General, string.Empty, string.Empty);
    }

    private static string ExtractLiteral(List<PatternToken> tokens, int start, int length)
    {
        if (length == 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = tokens[start + i].Value;
        }

        return new string(buffer);
    }
}
