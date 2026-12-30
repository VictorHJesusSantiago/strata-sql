using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Cli.Doctor;

public enum CompletionKind
{
    Keyword,
    MetaCommand,
    Table,
    Column,
    Function
}

public sealed record CompletionItem(string Text, CompletionKind Kind, string? Detail = null, int Priority = 0);

public sealed record CompletionContext(
    string Buffer,
    int CursorPosition,
    IReadOnlyList<CompletionItem> Suggestions,
    int ReplaceStart,
    int ReplaceLength);

public sealed class CliCommandAutoCompleter
{
    private static readonly string[] DefaultKeywords =
    {
        "SELECT", "FROM", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS",
        "ON", "AS", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CREATE",
        "ALTER", "DROP", "TABLE", "INDEX", "VIEW", "GROUP", "BY", "ORDER", "HAVING",
        "LIMIT", "OFFSET", "DISTINCT", "UNION", "ALL", "AND", "OR", "NOT", "NULL",
        "TRUE", "FALSE", "IN", "LIKE", "BETWEEN", "EXISTS", "CASE", "WHEN", "THEN",
        "ELSE", "END", "BEGIN", "COMMIT", "ROLLBACK", "EXPLAIN", "ANALYZE", "VACUUM",
        "PRAGMA", "WITH", "ASC", "DESC", "PRIMARY", "KEY", "FOREIGN", "REFERENCES"
    };

    private static readonly string[] DefaultMetaCommands =
    {
        ".help", ".tables", ".schema", ".indexes", ".mode", ".headers", ".output",
        ".read", ".quit", ".exit", ".doctor", ".history", ".export", ".import"
    };

    private static readonly HashSet<string> TableContextKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "DESCRIBE"
    };

    private static readonly HashSet<string> ColumnContextKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "ON", "SET", "AND", "OR", "BY", "HAVING"
    };

    private readonly Dictionary<string, HashSet<string>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _functions = new(StringComparer.OrdinalIgnoreCase);

    public CliCommandAutoCompleter()
    {
        RegisterFunction("COUNT", "COUNT(expr)");
        RegisterFunction("SUM", "SUM(expr)");
        RegisterFunction("AVG", "AVG(expr)");
        RegisterFunction("MIN", "MIN(expr)");
        RegisterFunction("MAX", "MAX(expr)");
        RegisterFunction("COALESCE", "COALESCE(a, b, ...)");
        RegisterFunction("LENGTH", "LENGTH(text)");
        RegisterFunction("LOWER", "LOWER(text)");
        RegisterFunction("UPPER", "UPPER(text)");
    }

    public void RegisterTable(string tableName, IEnumerable<string> columns)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }

        ArgumentNullException.ThrowIfNull(columns);
        HashSet<string> colSet = new(StringComparer.OrdinalIgnoreCase);
        foreach (string column in columns)
        {
            if (!string.IsNullOrWhiteSpace(column))
            {
                colSet.Add(column.Trim());
            }
        }

        _tables[tableName.Trim()] = colSet;
    }

    public bool UnregisterTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        return _tables.Remove(tableName.Trim());
    }

    public void RegisterFunction(string functionName, string? signature = null)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new ArgumentException("Function name cannot be empty.", nameof(functionName));
        }

        _functions[functionName.Trim()] = signature;
    }

    public void ClearSchema()
    {
        _tables.Clear();
    }

    public IReadOnlyList<string> GetRegisteredTables()
    {
        return _tables.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public CompletionContext Complete(string buffer, int cursorPosition, int maxSuggestions = 20)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (cursorPosition < 0 || cursorPosition > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(cursorPosition), "Cursor position is outside buffer bounds.");
        }

        if (maxSuggestions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSuggestions), "MaxSuggestions must be at least 1.");
        }

        int tokenStart = FindTokenStart(buffer, cursorPosition);
        string token = buffer.Substring(tokenStart, cursorPosition - tokenStart);
        string beforeToken = buffer.Substring(0, tokenStart).TrimEnd();

        List<CompletionItem> candidates;
        int replaceStart = tokenStart;
        int replaceLength = token.Length;

        if (string.IsNullOrEmpty(beforeToken) && token.StartsWith('.'))
        {
            candidates = DefaultMetaCommands.Select(m => new CompletionItem(m, CompletionKind.MetaCommand, "CLI command", 10)).ToList();
        }
        else if (token.Contains('.', StringComparison.Ordinal))
        {
            int dotIndex = token.LastIndexOf('.');
            string qualifier = token.Substring(0, dotIndex);
            string memberPrefix = token.Substring(dotIndex + 1);
            replaceStart = tokenStart + dotIndex + 1;
            replaceLength = memberPrefix.Length;
            token = memberPrefix;
            candidates = BuildMemberCandidates(qualifier);
        }
        else
        {
            string? previousWord = ExtractLastWord(beforeToken);
            candidates = BuildContextualCandidates(buffer, previousWord);
        }

        List<CompletionItem> ranked = candidates
            .Select(c => ScoreCandidate(c, token))
            .Where(s => s is not null)
            .Select(s => s!)
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Item.Text, StringComparer.OrdinalIgnoreCase)
            .Take(maxSuggestions)
            .Select(s => s.Item)
            .ToList();

        return new CompletionContext(buffer, cursorPosition, ranked, replaceStart, replaceLength);
    }

    public string FindCommonPrefix(IReadOnlyList<CompletionItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return string.Empty;
        }

        string prefix = items[0].Text;
        for (int i = 1; i < items.Count; i++)
        {
            string candidate = items[i].Text;
            int len = Math.Min(prefix.Length, candidate.Length);
            int matched = 0;
            while (matched < len && char.ToUpperInvariant(prefix[matched]) == char.ToUpperInvariant(candidate[matched]))
            {
                matched++;
            }

            prefix = prefix.Substring(0, matched);
            if (prefix.Length == 0)
            {
                return string.Empty;
            }
        }

        return prefix;
    }

    private List<CompletionItem> BuildMemberCandidates(string qualifier)
    {
        if (!_tables.TryGetValue(qualifier, out HashSet<string>? columns))
        {
            return new List<CompletionItem>();
        }

        return columns
            .Select(c => new CompletionItem(c, CompletionKind.Column, $"column of {qualifier}", 20))
            .ToList();
    }

    private List<CompletionItem> BuildContextualCandidates(string buffer, string? previousWord)
    {
        List<CompletionItem> list = new();
        bool preferTables = previousWord is not null && TableContextKeywords.Contains(previousWord);
        bool preferColumns = previousWord is not null && ColumnContextKeywords.Contains(previousWord);

        foreach (string table in _tables.Keys)
        {
            list.Add(new CompletionItem(table, CompletionKind.Table, "table", preferTables ? 30 : 12));
        }

        HashSet<string> seenColumns = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string table, HashSet<string> columns) in _tables)
        {
            bool referenced = buffer.Contains(table, StringComparison.OrdinalIgnoreCase);
            int weight = preferColumns ? (referenced ? 28 : 18) : (referenced ? 14 : 6);
            foreach (string column in columns)
            {
                if (seenColumns.Add(column))
                {
                    list.Add(new CompletionItem(column, CompletionKind.Column, $"column ({table})", weight));
                }
            }
        }

        foreach ((string func, string? signature) in _functions)
        {
            list.Add(new CompletionItem(func, CompletionKind.Function, signature, preferColumns ? 16 : 10));
        }

        foreach (string keyword in DefaultKeywords)
        {
            list.Add(new CompletionItem(keyword, CompletionKind.Keyword, "SQL keyword", preferTables ? 4 : 8));
        }

        return list;
    }

    private static ScoredCandidate? ScoreCandidate(CompletionItem item, string token)
    {
        if (token.Length == 0)
        {
            return new ScoredCandidate(item, item.Priority);
        }

        if (item.Text.StartsWith(token, StringComparison.Ordinal))
        {
            return new ScoredCandidate(item, 1000 + item.Priority - item.Text.Length);
        }

        if (item.Text.StartsWith(token, StringComparison.OrdinalIgnoreCase))
        {
            return new ScoredCandidate(item, 900 + item.Priority - item.Text.Length);
        }

        if (item.Text.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return new ScoredCandidate(item, 500 + item.Priority - item.Text.Length);
        }

        if (IsSubsequence(token, item.Text))
        {
            return new ScoredCandidate(item, 250 + item.Priority - item.Text.Length);
        }

        return null;
    }

    private static bool IsSubsequence(string needle, string haystack)
    {
        int n = 0;
        for (int h = 0; h < haystack.Length && n < needle.Length; h++)
        {
            if (char.ToUpperInvariant(needle[n]) == char.ToUpperInvariant(haystack[h]))
            {
                n++;
            }
        }

        return n == needle.Length;
    }

    private static int FindTokenStart(string buffer, int cursorPosition)
    {
        int idx = cursorPosition - 1;
        while (idx >= 0)
        {
            char ch = buffer[idx];
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '.' || ch == '$')
            {
                idx--;
                continue;
            }

            break;
        }

        return idx + 1;
    }

    private static string? ExtractLastWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int end = text.Length - 1;
        while (end >= 0 && !char.IsLetterOrDigit(text[end]) && text[end] != '_')
        {
            end--;
        }

        if (end < 0)
        {
            return null;
        }

        int start = end;
        while (start >= 0 && (char.IsLetterOrDigit(text[start]) || text[start] == '_'))
        {
            start--;
        }

        return text.Substring(start + 1, end - start);
    }

    private sealed record ScoredCandidate(CompletionItem Item, int Score);
}
