using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Strings;

/// <summary>
/// Motor de expressões regulares e predicados SQL LIKE/ILIKE com cache limitado de padrões compilados,
/// proteção por timeout contra backtracking catastrófico e suporte a retrovisores no estilo SQL.
/// </summary>
public sealed class RegexMatchFunctions
{
    public const int DefaultMaxCachedPatterns = 256;
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly record struct RegexCacheKey(string Pattern, RegexOptions Options);

    private readonly TimeSpan _matchTimeout;
    private readonly int _maxCachedPatterns;
    private readonly ConcurrentDictionary<RegexCacheKey, Regex> _cache = new();

    public RegexMatchFunctions(
        TimeSpan? matchTimeout = null,
        int maxCachedPatterns = DefaultMaxCachedPatterns)
    {
        TimeSpan effectiveTimeout = matchTimeout ?? DefaultMatchTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new StrataStorageException("ST4312", "O timeout de execução regex deve ser positivo.");
        }
        if (maxCachedPatterns <= 0)
        {
            throw new StrataStorageException("ST4312", "O limite de padrões em cache deve ser positivo.");
        }

        _matchTimeout = effectiveTimeout;
        _maxCachedPatterns = maxCachedPatterns;
    }

    public int CachedPatternCount => _cache.Count;

    public bool? RegexpLike(string? input, string? pattern, string? flags = null)
    {
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        return ExecuteWithTimeoutGuard(() => regex.IsMatch(input), pattern);
    }

    public int? RegexpCount(string? input, string? pattern, int startPosition = 1, string? flags = null)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4314", "A posição inicial em REGEXP_COUNT deve ser >= 1.");
        }
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        int startIndex = startPosition - 1;
        if (startIndex > input.Length)
        {
            return 0;
        }

        return ExecuteWithTimeoutGuard(() => regex.Matches(input, startIndex).Count, pattern);
    }

    public int? RegexpInstr(
        string? input,
        string? pattern,
        int startPosition = 1,
        int occurrence = 1,
        int returnOption = 0,
        string? flags = null)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4314", "A posição inicial em REGEXP_INSTR deve ser >= 1.");
        }
        if (occurrence < 1)
        {
            throw new StrataStorageException("ST4315", "O número de ocorrência em REGEXP_INSTR deve ser >= 1.");
        }
        if (returnOption is not (0 or 1))
        {
            throw new StrataStorageException("ST4316", "returnOption em REGEXP_INSTR deve ser 0 (início) ou 1 (após o fim).");
        }
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        int startIndex = startPosition - 1;
        if (startIndex > input.Length)
        {
            return 0;
        }

        return ExecuteWithTimeoutGuard(() =>
        {
            MatchCollection matches = regex.Matches(input, startIndex);
            if (occurrence > matches.Count)
            {
                return 0;
            }

            Match target = matches[occurrence - 1];
            return (returnOption == 0 ? target.Index : target.Index + target.Length) + 1;
        }, pattern);
    }

    public string? RegexpSubstr(
        string? input,
        string? pattern,
        int startPosition = 1,
        int occurrence = 1,
        string? flags = null,
        int subexpression = 0)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4314", "A posição inicial em REGEXP_SUBSTR deve ser >= 1.");
        }
        if (occurrence < 1)
        {
            throw new StrataStorageException("ST4315", "O número de ocorrência em REGEXP_SUBSTR deve ser >= 1.");
        }
        if (subexpression < 0)
        {
            throw new StrataStorageException("ST4317", "O índice de subexpressão não pode ser negativo.");
        }
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        if (subexpression >= regex.GetGroupNumbers().Length)
        {
            throw new StrataStorageException("ST4317", $"Subexpressão {subexpression} não existe no padrão '{pattern}'.");
        }

        int startIndex = startPosition - 1;
        if (startIndex > input.Length)
        {
            return null;
        }

        return ExecuteWithTimeoutGuard(() =>
        {
            MatchCollection matches = regex.Matches(input, startIndex);
            if (occurrence > matches.Count)
            {
                return null;
            }

            Group group = matches[occurrence - 1].Groups[subexpression];
            return group.Success ? group.Value : null;
        }, pattern);
    }

    public IReadOnlyList<string?>? RegexpMatch(string? input, string? pattern, string? flags = null)
    {
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        return ExecuteWithTimeoutGuard(() =>
        {
            Match match = regex.Match(input);
            return match.Success ? ExtractCaptures(match) : null;
        }, pattern);
    }

    public IReadOnlyList<IReadOnlyList<string?>>? RegexpMatches(
        string? input,
        string? pattern,
        string? flags = "g")
    {
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out bool isGlobal);
        Regex regex = GetOrCompile(pattern, options);
        return ExecuteWithTimeoutGuard<IReadOnlyList<IReadOnlyList<string?>>>(() =>
        {
            List<IReadOnlyList<string?>> rows = [];
            if (!isGlobal)
            {
                Match single = regex.Match(input);
                if (single.Success)
                {
                    rows.Add(ExtractCaptures(single));
                }
                return rows;
            }

            MatchCollection all = regex.Matches(input);
            for (int i = 0; i < all.Count; i++)
            {
                rows.Add(ExtractCaptures(all[i]));
            }
            return rows;
        }, pattern);
    }

    public string? RegexpReplace(
        string? input,
        string? pattern,
        string? replacement,
        int startPosition = 1,
        int occurrence = 0,
        string? flags = null)
    {
        if (startPosition < 1)
        {
            throw new StrataStorageException("ST4314", "A posição inicial em REGEXP_REPLACE deve ser >= 1.");
        }
        if (occurrence < 0)
        {
            throw new StrataStorageException("ST4315", "O número de ocorrência em REGEXP_REPLACE não pode ser negativo.");
        }
        if (input is null || pattern is null || replacement is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        int startIndex = startPosition - 1;
        if (startIndex > input.Length)
        {
            return input;
        }

        string dotnetReplacement = TranslateSqlReplacement(replacement);
        return ExecuteWithTimeoutGuard(() =>
        {
            MatchCollection matches = regex.Matches(input, startIndex);
            if (matches.Count == 0 || (occurrence > 0 && occurrence > matches.Count))
            {
                return input;
            }

            StringBuilder sb = new(input.Length);
            int cursor = 0;
            for (int i = 0; i < matches.Count; i++)
            {
                if (occurrence > 0 && i + 1 != occurrence)
                {
                    continue;
                }

                Match m = matches[i];
                sb.Append(input, cursor, m.Index - cursor);
                sb.Append(m.Result(dotnetReplacement));
                cursor = m.Index + m.Length;

                if (occurrence > 0)
                {
                    break;
                }
            }

            sb.Append(input, cursor, input.Length - cursor);
            return sb.ToString();
        }, pattern);
    }

    public IReadOnlyList<string>? RegexpSplitToArray(string? input, string? pattern, string? flags = null)
    {
        if (input is null || pattern is null)
        {
            return null;
        }

        RegexOptions options = ParseFlags(flags, out _);
        Regex regex = GetOrCompile(pattern, options);
        return ExecuteWithTimeoutGuard(() => regex.Split(input), pattern);
    }

    public bool? LikeMatch(
        string? input,
        string? likePattern,
        char? escapeChar = null,
        bool caseInsensitive = false)
    {
        if (input is null || likePattern is null)
        {
            return null;
        }

        string compiledPattern = CompileLikeToRegex(likePattern, escapeChar);
        RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Singleline;
        if (caseInsensitive)
        {
            options |= RegexOptions.IgnoreCase;
        }

        Regex regex = GetOrCompile(compiledPattern, options);
        return ExecuteWithTimeoutGuard(() => regex.IsMatch(input), likePattern);
    }

    private static string CompileLikeToRegex(string likePattern, char? escapeChar)
    {
        StringBuilder sb = new(likePattern.Length * 2 + 2);
        sb.Append('^');
        for (int i = 0; i < likePattern.Length; i++)
        {
            char ch = likePattern[i];
            if (escapeChar.HasValue && ch == escapeChar.Value)
            {
                if (i + 1 >= likePattern.Length)
                {
                    throw new StrataStorageException("ST4318", "Padrão LIKE termina com caractere de escape incompleto.");
                }

                i++;
                sb.Append(Regex.Escape(likePattern[i].ToString()));
            }
            else if (ch == '%')
            {
                sb.Append(".*");
            }
            else if (ch == '_')
            {
                sb.Append('.');
            }
            else
            {
                sb.Append(Regex.Escape(ch.ToString()));
            }
        }
        sb.Append('$');
        return sb.ToString();
    }

    private static string TranslateSqlReplacement(string replacement)
    {
        StringBuilder sb = new(replacement.Length);
        for (int i = 0; i < replacement.Length; i++)
        {
            char ch = replacement[i];
            if (ch == '\\' && i + 1 < replacement.Length)
            {
                char next = replacement[i + 1];
                if (next == '\\')
                {
                    sb.Append('\\');
                    i++;
                    continue;
                }
                if (next == '&')
                {
                    sb.Append("$&");
                    i++;
                    continue;
                }
                if (next >= '1' && next <= '9')
                {
                    sb.Append('$').Append(next);
                    i++;
                    continue;
                }
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string?[] ExtractCaptures(Match match)
    {
        if (match.Groups.Count == 1)
        {
            return [match.Value];
        }

        string?[] captures = new string?[match.Groups.Count - 1];
        for (int i = 1; i < match.Groups.Count; i++)
        {
            Group g = match.Groups[i];
            captures[i - 1] = g.Success ? g.Value : null;
        }
        return captures;
    }

    private static RegexOptions ParseFlags(string? flags, out bool isGlobal)
    {
        RegexOptions options = RegexOptions.CultureInvariant;
        isGlobal = false;
        if (string.IsNullOrEmpty(flags))
        {
            return options;
        }

        for (int i = 0; i < flags.Length; i++)
        {
            char flag = flags[i];
            switch (flag)
            {
                case 'i':
                    options |= RegexOptions.IgnoreCase;
                    break;
                case 'c':
                    options &= ~RegexOptions.IgnoreCase;
                    break;
                case 'm':
                case 'n':
                    options |= RegexOptions.Multiline;
                    break;
                case 's':
                    options |= RegexOptions.Singleline;
                    break;
                case 'x':
                    options |= RegexOptions.IgnorePatternWhitespace;
                    break;
                case 'g':
                    isGlobal = true;
                    break;
                default:
                    throw new StrataStorageException("ST4310", $"Flag de expressão regular não suportada: '{flag}'.");
            }
        }
        return options;
    }

    private Regex GetOrCompile(string pattern, RegexOptions options)
    {
        RegexCacheKey key = new(pattern, options);
        if (_cache.TryGetValue(key, out Regex? cached))
        {
            return cached;
        }

        Regex compiled;
        try
        {
            compiled = new Regex(pattern, options, _matchTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new StrataStorageException("ST4311", $"Expressão regular inválida '{pattern}': {ex.Message}");
        }

        if (_cache.Count >= _maxCachedPatterns)
        {
            _cache.Clear();
        }
        _cache.TryAdd(key, compiled);
        return compiled;
    }

    private static T ExecuteWithTimeoutGuard<T>(Func<T> operation, string pattern)
    {
        try
        {
            return operation();
        }
        catch (RegexMatchTimeoutException)
        {
            throw new StrataStorageException(
                "ST4313",
                $"Execução de expressão regular excedeu o tempo limite para o padrão '{pattern}'.");
        }
    }
}
