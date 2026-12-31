using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sdk.Mapping;

public sealed class ColumnNameCamelMapper
{
    private static readonly string[] DefaultAcronyms =
    [
        "ID", "SQL", "URL", "URI", "HTTP", "HTTPS", "JSON", "XML", "UUID", "API", "UTC"
    ];

    public static ColumnNameCamelMapper Default { get; } = new();

    private readonly HashSet<string> _acronyms;
    private readonly StringComparer _comparer;
    private readonly Dictionary<string, string> _columnToMemberOverrides;
    private readonly Dictionary<string, string> _memberToColumnOverrides;
    private readonly Dictionary<string, string> _pascalCache;
    private readonly Dictionary<string, string> _camelCache;
    private readonly Dictionary<string, string> _snakeCache;
    private readonly bool _separateDigits;

    public ColumnNameCamelMapper(
        IEnumerable<string>? acronyms = null,
        StringComparer? comparer = null,
        bool separateDigits = false)
    {
        _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        _separateDigits = separateDigits;
        _acronyms = new HashSet<string>(acronyms ?? DefaultAcronyms, StringComparer.OrdinalIgnoreCase);
        _columnToMemberOverrides = new Dictionary<string, string>(_comparer);
        _memberToColumnOverrides = new Dictionary<string, string>(_comparer);
        _pascalCache = new Dictionary<string, string>(_comparer);
        _camelCache = new Dictionary<string, string>(_comparer);
        _snakeCache = new Dictionary<string, string>(_comparer);
    }

    public int OverrideCount => _columnToMemberOverrides.Count;

    public int CachedColumnCount => _pascalCache.Count + _camelCache.Count + _snakeCache.Count;

    public void RegisterOverride(string columnName, string memberName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        if (string.IsNullOrWhiteSpace(memberName))
        {
            throw new ArgumentException("Member name cannot be null or whitespace.", nameof(memberName));
        }

        string trimmedCol = columnName.Trim();
        string trimmedMember = memberName.Trim();

        if (_columnToMemberOverrides.TryGetValue(trimmedCol, out string? existingMember) &&
            !_comparer.Equals(existingMember, trimmedMember))
        {
            throw new InvalidOperationException(
                $"Column '{trimmedCol}' is already overridden to member '{existingMember}'.");
        }

        if (_memberToColumnOverrides.TryGetValue(trimmedMember, out string? existingCol) &&
            !_comparer.Equals(existingCol, trimmedCol))
        {
            throw new InvalidOperationException(
                $"Member '{trimmedMember}' is already overridden from column '{existingCol}'.");
        }

        _columnToMemberOverrides[trimmedCol] = trimmedMember;
        _memberToColumnOverrides[trimmedMember] = trimmedCol;
        _pascalCache.Remove(trimmedCol);
        _camelCache.Remove(trimmedCol);
        _snakeCache.Remove(trimmedMember);
    }

    public string ToPascalCase(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        string key = columnName.Trim();
        if (_columnToMemberOverrides.TryGetValue(key, out string? mapped))
        {
            return mapped;
        }

        if (_pascalCache.TryGetValue(key, out string? cached))
        {
            return cached;
        }

        List<string> tokens = SplitIntoTokens(key);
        var builder = new StringBuilder(key.Length);
        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (_acronyms.Contains(token) && token.Length > 1)
            {
                builder.Append(char.ToUpperInvariant(token[0]));
                builder.Append(token.Substring(1).ToLowerInvariant());
            }
            else
            {
                builder.Append(char.ToUpperInvariant(token[0]));
                if (token.Length > 1)
                {
                    builder.Append(token.Substring(1).ToLowerInvariant());
                }
            }
        }

        string result = builder.ToString();
        _pascalCache[key] = result;
        return result;
    }

    public string ToCamelCase(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        string key = columnName.Trim();
        if (_camelCache.TryGetValue(key, out string? cached))
        {
            return cached;
        }

        string pascal = ToPascalCase(key);
        if (pascal.Length == 0)
        {
            return string.Empty;
        }

        string result = pascal.Length == 1
            ? char.ToLowerInvariant(pascal[0]).ToString()
            : char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);

        _camelCache[key] = result;
        return result;
    }

    public string ToSnakeCase(string memberName)
    {
        if (string.IsNullOrWhiteSpace(memberName))
        {
            throw new ArgumentException("Member name cannot be null or whitespace.", nameof(memberName));
        }

        string key = memberName.Trim();
        if (_memberToColumnOverrides.TryGetValue(key, out string? mapped))
        {
            return mapped;
        }

        if (_snakeCache.TryGetValue(key, out string? cached))
        {
            return cached;
        }

        var builder = new StringBuilder(key.Length + 6);
        for (int i = 0; i < key.Length; i++)
        {
            char current = key[i];
            if (IsDelimiter(current))
            {
                if (builder.Length > 0 && builder[builder.Length - 1] != '_')
                {
                    builder.Append('_');
                }

                continue;
            }

            bool isUpper = char.IsUpper(current);
            bool isDigit = char.IsDigit(current);
            bool prevExists = i > 0 && !IsDelimiter(key[i - 1]);
            bool prevLower = prevExists && char.IsLower(key[i - 1]);
            bool prevDigit = prevExists && char.IsDigit(key[i - 1]);
            bool nextLower = i + 1 < key.Length && char.IsLower(key[i + 1]);

            if (builder.Length > 0 && builder[builder.Length - 1] != '_')
            {
                if (isUpper && (prevLower || prevDigit || nextLower))
                {
                    builder.Append('_');
                }
                else if (_separateDigits && isDigit && prevExists && !prevDigit)
                {
                    builder.Append('_');
                }
            }

            builder.Append(char.ToLowerInvariant(current));
        }

        string result = builder.ToString().Trim('_');
        _snakeCache[key] = result;
        return result;
    }

    public bool TryResolveMember(
        string columnName,
        IReadOnlyCollection<string> candidateMembers,
        out string? matchedMember)
    {
        ArgumentNullException.ThrowIfNull(candidateMembers);
        matchedMember = null;

        if (string.IsNullOrWhiteSpace(columnName) || candidateMembers.Count == 0)
        {
            return false;
        }

        string trimmedCol = columnName.Trim();
        if (_columnToMemberOverrides.TryGetValue(trimmedCol, out string? overrideMember))
        {
            matchedMember = candidateMembers.FirstOrDefault(m => _comparer.Equals(m, overrideMember));
            if (matchedMember is not null)
            {
                return true;
            }
        }

        string pascal = ToPascalCase(trimmedCol);
        string camel = ToCamelCase(trimmedCol);
        string normalizedCol = RemoveDelimiters(trimmedCol);

        foreach (string member in candidateMembers)
        {
            if (_comparer.Equals(member, trimmedCol) ||
                _comparer.Equals(member, pascal) ||
                _comparer.Equals(member, camel) ||
                _comparer.Equals(RemoveDelimiters(member), normalizedCol))
            {
                matchedMember = member;
                return true;
            }
        }

        return false;
    }

    public IReadOnlyDictionary<string, string> BuildColumnToMemberMap(
        IEnumerable<string> columns,
        IEnumerable<string> members)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(members);

        List<string> memberList = members.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        var map = new Dictionary<string, string>(_comparer);
        var usedMembers = new Dictionary<string, string>(_comparer);

        foreach (string column in columns)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                continue;
            }

            if (!TryResolveMember(column, memberList, out string? matched) || matched is null)
            {
                continue;
            }

            if (usedMembers.TryGetValue(matched, out string? previousColumn))
            {
                throw new InvalidOperationException(
                    $"Ambiguous mapping: both '{previousColumn}' and '{column}' map to member '{matched}'.");
            }

            usedMembers[matched] = column;
            map[column] = matched;
        }

        return map;
    }

    public void ClearCache()
    {
        _pascalCache.Clear();
        _camelCache.Clear();
        _snakeCache.Clear();
    }

    private static List<string> SplitIntoTokens(string value)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (IsDelimiter(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0 && char.IsUpper(c) && char.IsLower(value[i - 1]))
            {
                tokens.Add(current.ToString());
                current.Clear();
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static bool IsDelimiter(char c) =>
        c == '_' || c == '-' || c == '.' || char.IsWhiteSpace(c);

    private static string RemoveDelimiters(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (!IsDelimiter(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
