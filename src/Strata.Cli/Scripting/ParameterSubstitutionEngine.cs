using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Scripting;

public enum MissingParameterBehavior
{
    Throw,
    LeaveUnchanged,
    ReplaceWithNull
}

public sealed record SubstitutionOptions(
    MissingParameterBehavior MissingBehavior = MissingParameterBehavior.Throw,
    bool QuoteStringValues = false,
    bool CaseSensitiveNames = false);

public sealed record SubstitutionResult(
    string Sql,
    IReadOnlyDictionary<string, string> AppliedParameters,
    IReadOnlyList<string> UnresolvedParameters,
    int ReplacementCount);

public sealed class ParameterSubstitutionEngine
{
    private readonly SubstitutionOptions _options;

    public ParameterSubstitutionEngine(SubstitutionOptions? options = null)
    {
        _options = options ?? new SubstitutionOptions();
    }

    public SubstitutionResult Substitute(
        string template,
        IReadOnlyDictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(parameters);

        StringComparer comparer = _options.CaseSensitiveNames
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

        Dictionary<string, object?> lookup = new Dictionary<string, object?>(comparer);
        foreach (KeyValuePair<string, object?> pair in parameters)
        {
            ValidateParameterName(pair.Key);
            lookup[pair.Key] = pair.Value;
        }

        Dictionary<string, string> applied = new Dictionary<string, string>(comparer);
        List<string> unresolved = new List<string>();
        HashSet<string> unresolvedSet = new HashSet<string>(comparer);
        StringBuilder output = new StringBuilder(template.Length + 32);
        int replacementCount = 0;

        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            char next = i + 1 < template.Length ? template[i + 1] : '\0';

            if (inLineComment)
            {
                output.Append(c);
                if (c == '\n')
                {
                    inLineComment = false;
                }
                continue;
            }

            if (inBlockComment)
            {
                output.Append(c);
                if (c == '*' && next == '/')
                {
                    output.Append(next);
                    i++;
                    inBlockComment = false;
                }
                continue;
            }

            if (inSingleQuote)
            {
                output.Append(c);
                if (c == '\'' && next == '\'')
                {
                    output.Append(next);
                    i++;
                }
                else if (c == '\'')
                {
                    inSingleQuote = false;
                }
                continue;
            }

            if (inDoubleQuote)
            {
                output.Append(c);
                if (c == '"' && next == '"')
                {
                    output.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    inDoubleQuote = false;
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                output.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                output.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                output.Append(c);
                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                output.Append(c);
                continue;
            }

            if (c == '$' && next == '$' && i + 2 < template.Length && template[i + 2] == '{')
            {
                output.Append("${");
                i += 2;
                continue;
            }

            if (c == '$' && next == '{')
            {
                int closeIndex = template.IndexOf('}', i + 2);
                if (closeIndex < 0)
                {
                    throw new FormatException($"Unclosed parameter placeholder starting at index {i}.");
                }

                string rawToken = template.Substring(i + 2, closeIndex - (i + 2));
                string name;
                string? defaultValue = null;
                int colonIndex = rawToken.IndexOf(':');
                if (colonIndex >= 0)
                {
                    name = rawToken.Substring(0, colonIndex).Trim();
                    defaultValue = rawToken.Substring(colonIndex + 1);
                }
                else
                {
                    name = rawToken.Trim();
                }

                ValidateParameterName(name);
                string resolved = ResolveValue(
                    name,
                    defaultValue,
                    template.Substring(i, closeIndex - i + 1),
                    lookup,
                    applied,
                    unresolved,
                    unresolvedSet,
                    ref replacementCount);
                output.Append(resolved);
                i = closeIndex;
                continue;
            }

            if (c == ':' && IsIdentifierStart(next))
            {
                char prev = i > 0 ? template[i - 1] : '\0';
                if (prev == ':')
                {
                    output.Append(c);
                    continue;
                }

                int end = i + 2;
                while (end < template.Length && IsIdentifierPart(template[end]))
                {
                    end++;
                }

                string name = template.Substring(i + 1, end - (i + 1));
                string raw = template.Substring(i, end - i);
                string resolved = ResolveValue(
                    name,
                    null,
                    raw,
                    lookup,
                    applied,
                    unresolved,
                    unresolvedSet,
                    ref replacementCount);
                output.Append(resolved);
                i = end - 1;
                continue;
            }

            output.Append(c);
        }

        return new SubstitutionResult(output.ToString(), applied, unresolved, replacementCount);
    }

    public IReadOnlyList<string> ExtractParameterNames(string template)
    {
        ArgumentNullException.ThrowIfNull(template);

        SubstitutionEngineExtractor extractor = new SubstitutionEngineExtractor(_options.CaseSensitiveNames);
        return extractor.Extract(template);
    }

    public string FormatValue(object? value)
    {
        if (value is null)
        {
            return "NULL";
        }

        return value switch
        {
            bool b => b ? "TRUE" : "FALSE",
            string s => _options.QuoteStringValues ? $"'{s.Replace("'", "''", StringComparison.Ordinal)}'" : s,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private string ResolveValue(
        string name,
        string? defaultValue,
        string rawPlaceholder,
        Dictionary<string, object?> lookup,
        Dictionary<string, string> applied,
        List<string> unresolved,
        HashSet<string> unresolvedSet,
        ref int replacementCount)
    {
        if (lookup.TryGetValue(name, out object? value))
        {
            string formatted = FormatValue(value);
            applied[name] = formatted;
            replacementCount++;
            return formatted;
        }

        if (defaultValue is not null)
        {
            applied[name] = defaultValue;
            replacementCount++;
            return defaultValue;
        }

        if (unresolvedSet.Add(name))
        {
            unresolved.Add(name);
        }

        return _options.MissingBehavior switch
        {
            MissingParameterBehavior.Throw => throw new KeyNotFoundException($"Missing required SQL parameter '{name}'."),
            MissingParameterBehavior.ReplaceWithNull => "NULL",
            MissingParameterBehavior.LeaveUnchanged => rawPlaceholder,
            _ => rawPlaceholder
        };
    }

    private static void ValidateParameterName(string name)
    {
        if (string.IsNullOrEmpty(name) || !IsIdentifierStart(name[0]))
        {
            throw new FormatException($"Invalid parameter name '{name}'.");
        }

        for (int i = 1; i < name.Length; i++)
        {
            if (!IsIdentifierPart(name[i]))
            {
                throw new FormatException($"Invalid parameter name '{name}'.");
            }
        }
    }

    private static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_';
    private static bool IsIdentifierPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private sealed class SubstitutionEngineExtractor
    {
        private readonly bool _caseSensitive;

        public SubstitutionEngineExtractor(bool caseSensitive)
        {
            _caseSensitive = caseSensitive;
        }

        public IReadOnlyList<string> Extract(string template)
        {
            ParameterSubstitutionEngine probe = new ParameterSubstitutionEngine(
                new SubstitutionOptions(MissingParameterBehavior.LeaveUnchanged, false, _caseSensitive));
            SubstitutionResult result = probe.Substitute(template, new Dictionary<string, object?>());
            return result.UnresolvedParameters.ToArray();
        }
    }
}
