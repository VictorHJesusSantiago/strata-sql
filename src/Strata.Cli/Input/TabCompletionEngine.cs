using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Cli.Input;

public enum CompletionKind
{
    Command,
    Alias,
    Table,
    Column,
    Function,
    Keyword
}

public sealed record CompletionItem(string Text, CompletionKind Kind, string? Detail = null);

public sealed record CompletionResult(
    string Prefix,
    int ReplaceStart,
    int ReplaceLength,
    IReadOnlyList<CompletionItem> Items,
    string? CommonPrefix);

public sealed class TabCompletionEngine
{
    private static readonly string[] DefaultKeywords =
    [
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET",
        "DELETE", "CREATE", "TABLE", "INDEX", "DROP", "ALTER", "JOIN", "INNER",
        "LEFT", "RIGHT", "FULL", "CROSS", "ON", "AND", "OR", "NOT", "NULL",
        "IS", "IN", "BETWEEN", "LIKE", "ORDER", "BY", "ASC", "DESC", "GROUP",
        "HAVING", "LIMIT", "OFFSET", "DISTINCT", "AS", "UNION", "ALL", "CASE",
        "WHEN", "THEN", "ELSE", "END", "BEGIN", "COMMIT", "ROLLBACK", "EXPLAIN",
        "PRIMARY", "KEY", "UNIQUE", "FOREIGN", "REFERENCES", "DEFAULT", "CHECK"
    ];

    private static readonly string[] DefaultFunctions =
    [
        "COUNT(", "SUM(", "AVG(", "MIN(", "MAX(", "COALESCE(", "NULLIF(",
        "LOWER(", "UPPER(", "LENGTH(", "TRIM(", "SUBSTR(", "ABS(", "ROUND(", "NOW("
    ];

    private static readonly HashSet<string> TableClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "DESCRIBE"
    };

    private static readonly HashSet<string> ExpressionClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "ON", "AND", "OR", "SET", "HAVING", "ORDER", "GROUP"
    };

    private readonly HashSet<string> _keywords = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

    public TabCompletionEngine(bool seedDefaults = true)
    {
        if (seedDefaults)
        {
            foreach (string keyword in DefaultKeywords)
            {
                _keywords.Add(keyword);
            }

            foreach (string fn in DefaultFunctions)
            {
                _functions.Add(fn);
            }
        }
    }

    public void RegisterTable(string tableName, IEnumerable<string> columns)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }

        ArgumentNullException.ThrowIfNull(columns);

        if (!_tables.TryGetValue(tableName, out HashSet<string>? columnSet))
        {
            columnSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _tables[tableName] = columnSet;
        }

        foreach (string column in columns)
        {
            if (!string.IsNullOrWhiteSpace(column))
            {
                columnSet.Add(column.Trim());
            }
        }
    }

    public void RegisterCommand(string command, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("Command cannot be empty.", nameof(command));
        }

        _commands[command.Trim()] = description;
    }

    public void RegisterAlias(string alias, string target)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Alias cannot be empty.", nameof(alias));
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("Alias target cannot be empty.", nameof(target));
        }

        _aliases[alias.Trim()] = target.Trim();
    }

    public void RegisterKeyword(string keyword)
    {
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            _keywords.Add(keyword.Trim());
        }
    }

    public CompletionResult Complete(string input, int cursorPosition)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (cursorPosition < 0 || cursorPosition > input.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(cursorPosition), "Cursor position is outside the input bounds.");
        }

        int tokenStart = FindTokenStart(input, cursorPosition);
        string token = input.Substring(tokenStart, cursorPosition - tokenStart);
        string beforeToken = input.Substring(0, tokenStart).TrimStart();

        if (beforeToken.Length == 0 && token.Length > 0 && (token[0] == '\\' || token[0] == '.'))
        {
            return BuildResult(token, tokenStart, GetCommandCandidates());
        }

        int dotIndex = token.LastIndexOf('.');
        if (dotIndex > 0)
        {
            string qualifier = token.Substring(0, dotIndex);
            string columnPrefix = token.Substring(dotIndex + 1);
            Dictionary<string, string> sqlAliases = ExtractSqlTableAliases(input);
            string resolvedTable = sqlAliases.TryGetValue(qualifier, out string? mapped) ? mapped : qualifier;
            var columns = GetColumnCandidates(resolvedTable);
            return BuildResult(columnPrefix, tokenStart + dotIndex + 1, columns);
        }

        string? previousWord = FindPreviousWord(input, tokenStart);
        if (previousWord is not null && TableClauseKeywords.Contains(previousWord))
        {
            return BuildResult(token, tokenStart, GetTableCandidates());
        }

        if (previousWord is not null && ExpressionClauseKeywords.Contains(previousWord))
        {
            var candidates = new List<CompletionItem>();
            HashSet<string> referencedTables = ExtractReferencedTables(input);
            if (referencedTables.Count > 0)
            {
                foreach (string table in referencedTables)
                {
                    candidates.AddRange(GetColumnCandidates(table));
                }
            }
            else
            {
                foreach (string table in _tables.Keys)
                {
                    candidates.AddRange(GetColumnCandidates(table));
                }
            }

            candidates.AddRange(GetFunctionCandidates());
            candidates.AddRange(GetKeywordCandidates());
            return BuildResult(token, tokenStart, candidates);
        }

        var general = new List<CompletionItem>();
        general.AddRange(GetKeywordCandidates());
        general.AddRange(GetFunctionCandidates());
        general.AddRange(GetTableCandidates());
        return BuildResult(token, tokenStart, general);
    }

    public (string Text, int CursorPosition) Apply(string input, int cursorPosition, CompletionItem item)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(item);

        if (cursorPosition < 0 || cursorPosition > input.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(cursorPosition), "Cursor position is outside the input bounds.");
        }

        int tokenStart = FindTokenStart(input, cursorPosition);
        int dotIndex = input.Substring(tokenStart, cursorPosition - tokenStart).LastIndexOf('.');
        int replaceStart = dotIndex >= 0 ? tokenStart + dotIndex + 1 : tokenStart;
        string updated = string.Concat(
            input.AsSpan(0, replaceStart),
            item.Text,
            input.AsSpan(cursorPosition));
        return (updated, replaceStart + item.Text.Length);
    }

    private CompletionResult BuildResult(string prefix, int replaceStart, IEnumerable<CompletionItem> pool)
    {
        var deduplicated = pool
            .GroupBy(item => (item.Text.ToUpperInvariant(), item.Kind))
            .Select(group => group.First())
            .ToArray();

        CompletionItem[] prefixMatches = deduplicated
            .Where(item => item.Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        CompletionItem[] items = prefixMatches;
        if (items.Length == 0 && prefix.Length > 0)
        {
            items = deduplicated
                .Where(item => item.Text.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Kind)
                .ThenBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        string? commonPrefix = ComputeCommonPrefix(items.Select(i => i.Text).ToArray());
        return new CompletionResult(prefix, replaceStart, prefix.Length, items, commonPrefix);
    }

    private IEnumerable<CompletionItem> GetCommandCandidates()
    {
        foreach (var pair in _commands)
        {
            yield return new CompletionItem(pair.Key, CompletionKind.Command, pair.Value);
        }

        foreach (var pair in _aliases)
        {
            yield return new CompletionItem(pair.Key, CompletionKind.Alias, $"-> {pair.Value}");
        }
    }

    private IEnumerable<CompletionItem> GetTableCandidates()
    {
        foreach (string table in _tables.Keys)
        {
            yield return new CompletionItem(table, CompletionKind.Table);
        }
    }

    private IEnumerable<CompletionItem> GetColumnCandidates(string tableName)
    {
        if (!_tables.TryGetValue(tableName, out HashSet<string>? columns))
        {
            yield break;
        }

        foreach (string column in columns)
        {
            yield return new CompletionItem(column, CompletionKind.Column, tableName);
        }
    }

    private IEnumerable<CompletionItem> GetFunctionCandidates() =>
        _functions.Select(fn => new CompletionItem(fn, CompletionKind.Function));

    private IEnumerable<CompletionItem> GetKeywordCandidates() =>
        _keywords.Select(kw => new CompletionItem(kw, CompletionKind.Keyword));

    private static int FindTokenStart(string input, int cursorPosition)
    {
        int start = cursorPosition;
        while (start > 0 && IsTokenChar(input[start - 1]))
        {
            start--;
        }

        return start;
    }

    private static bool IsTokenChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '\\';

    private static string? FindPreviousWord(string input, int beforeIndex)
    {
        int end = beforeIndex;
        while (end > 0 && (char.IsWhiteSpace(input[end - 1]) || input[end - 1] == ',' || input[end - 1] == '('))
        {
            end--;
        }

        if (end == 0)
        {
            return null;
        }

        int start = end;
        while (start > 0 && (char.IsLetterOrDigit(input[start - 1]) || input[start - 1] == '_'))
        {
            start--;
        }

        return start < end ? input.Substring(start, end - start) : null;
    }

    private Dictionary<string, string> ExtractSqlTableAliases(string sql)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = TokenizeWords(sql);
        for (int i = 0; i < tokens.Length - 2; i++)
        {
            if (!tokens[i].Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
                !tokens[i].Equals("JOIN", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string table = tokens[i + 1];
            if (!_tables.ContainsKey(table))
            {
                continue;
            }

            string candidate = tokens[i + 2];
            if (candidate.Equals("AS", StringComparison.OrdinalIgnoreCase) && i + 3 < tokens.Length)
            {
                aliases[tokens[i + 3]] = table;
            }
            else if (!_keywords.Contains(candidate))
            {
                aliases[candidate] = table;
            }
        }

        return aliases;
    }

    private HashSet<string> ExtractReferencedTables(string sql)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = TokenizeWords(sql);
        for (int i = 0; i < tokens.Length - 1; i++)
        {
            if ((tokens[i].Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
                 tokens[i].Equals("JOIN", StringComparison.OrdinalIgnoreCase)) &&
                _tables.ContainsKey(tokens[i + 1]))
            {
                found.Add(tokens[i + 1]);
            }
        }

        return found;
    }

    private static string[] TokenizeWords(string sql)
    {
        char[] separators = [' ', '\t', '\r', '\n', ',', ';', '(', ')'];
        return sql.Split(separators, StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? ComputeCommonPrefix(string[] values)
    {
        if (values.Length == 0)
        {
            return null;
        }

        string first = values[0];
        int length = first.Length;
        for (int i = 1; i < values.Length; i++)
        {
            string current = values[i];
            int limit = Math.Min(length, current.Length);
            int matched = 0;
            while (matched < limit &&
                   char.ToUpperInvariant(first[matched]) == char.ToUpperInvariant(current[matched]))
            {
                matched++;
            }

            length = matched;
            if (length == 0)
            {
                return null;
            }
        }

        return first.Substring(0, length);
    }
}
