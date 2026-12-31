using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Cli.Input;

public enum SqlInputState
{
    Empty,
    Complete,
    AwaitingSemicolon,
    InSingleQuote,
    InDoubleQuote,
    InLineComment,
    InBlockComment,
    InDollarQuote
}

public sealed class MultiLineSqlBuffer
{
    private readonly List<string> _lines = new();
    private readonly int _maxCharacters;
    private readonly int _maxLines;
    private int _characterCount;

    public MultiLineSqlBuffer(int maxCharacters = 262_144, int maxLines = 4_096)
    {
        if (maxCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters), "Maximum characters must be positive.");
        }

        if (maxLines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLines), "Maximum lines must be positive.");
        }

        _maxCharacters = maxCharacters;
        _maxLines = maxLines;
    }

    public IReadOnlyList<string> Lines => _lines;

    public int LineCount => _lines.Count;

    public int CharacterCount => _characterCount;

    public bool IsEmpty => _lines.Count == 0 || string.IsNullOrWhiteSpace(Text);

    public string Text => _lines.Count == 0 ? string.Empty : string.Join("\n", _lines);

    public bool IsComplete => GetContinuationState() == SqlInputState.Complete;

    public void AppendLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (_lines.Count >= _maxLines)
        {
            throw new InvalidOperationException($"SQL buffer exceeded maximum line limit of {_maxLines}.");
        }

        int addedLength = line.Length + (_lines.Count > 0 ? 1 : 0);
        if (_characterCount + addedLength > _maxCharacters)
        {
            throw new InvalidOperationException($"SQL buffer exceeded maximum character limit of {_maxCharacters}.");
        }

        _lines.Add(line);
        _characterCount += addedLength;
    }

    public string? PopLastLine()
    {
        if (_lines.Count == 0)
        {
            return null;
        }

        int lastIndex = _lines.Count - 1;
        string removed = _lines[lastIndex];
        _lines.RemoveAt(lastIndex);
        _characterCount = Math.Max(0, _characterCount - removed.Length - (_lines.Count > 0 ? 1 : 0));
        return removed;
    }

    public void Clear()
    {
        _lines.Clear();
        _characterCount = 0;
    }

    public SqlInputState GetContinuationState()
    {
        if (_lines.Count == 0)
        {
            return SqlInputState.Empty;
        }

        string text = Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return SqlInputState.Empty;
        }

        if (_lines.Count == 1 && IsMetaCommand(text))
        {
            return SqlInputState.Complete;
        }

        return ScanText(text, out bool endsWithStatementTerminator) switch
        {
            SqlInputState.InSingleQuote => SqlInputState.InSingleQuote,
            SqlInputState.InDoubleQuote => SqlInputState.InDoubleQuote,
            SqlInputState.InBlockComment => SqlInputState.InBlockComment,
            SqlInputState.InDollarQuote => SqlInputState.InDollarQuote,
            SqlInputState.InLineComment => endsWithStatementTerminator
                ? SqlInputState.Complete
                : SqlInputState.AwaitingSemicolon,
            _ => endsWithStatementTerminator
                ? SqlInputState.Complete
                : SqlInputState.AwaitingSemicolon
        };
    }

    public bool TrySubmit(out string statement)
    {
        if (!IsComplete)
        {
            statement = string.Empty;
            return false;
        }

        statement = Text.Trim();
        Clear();
        return true;
    }

    public string GetPrompt(string primaryPrompt = "strata> ", string continuationPrompt = "    ...> ")
    {
        ArgumentNullException.ThrowIfNull(primaryPrompt);
        ArgumentNullException.ThrowIfNull(continuationPrompt);

        return GetContinuationState() switch
        {
            SqlInputState.Empty => primaryPrompt,
            SqlInputState.InSingleQuote => "    '> ",
            SqlInputState.InDoubleQuote => "    \"> ",
            SqlInputState.InBlockComment => "    /*> ",
            SqlInputState.InDollarQuote => "    $$> ",
            _ => continuationPrompt
        };
    }

    public bool ExtractLeadingCommand(out string command)
    {
        string trimmed = Text.Trim();
        if (IsMetaCommand(trimmed))
        {
            command = trimmed;
            return true;
        }

        command = string.Empty;
        return false;
    }

    public static IReadOnlyList<string> SplitStatements(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        var statements = new List<string>();
        var current = new StringBuilder();
        bool hasNonTrivia = false;
        bool inSingle = false;
        bool inDouble = false;
        bool inLineComment = false;
        int blockCommentDepth = 0;
        string? dollarTag = null;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                current.Append(c);
                if (c == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (blockCommentDepth > 0)
            {
                current.Append(c);
                if (c == '/' && next == '*')
                {
                    current.Append(next);
                    blockCommentDepth++;
                    i++;
                }
                else if (c == '*' && next == '/')
                {
                    current.Append(next);
                    blockCommentDepth--;
                    i++;
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && MatchesTag(sql, i, dollarTag))
                {
                    current.Append(dollarTag);
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (inSingle)
            {
                current.Append(c);
                if (c == '\'' && next == '\'')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (inDouble)
            {
                current.Append(c);
                if (c == '"' && next == '"')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '-' && next == '-')
            {
                current.Append(c).Append(next);
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                current.Append(c).Append(next);
                blockCommentDepth = 1;
                i++;
                continue;
            }

            if (c == '\'')
            {
                hasNonTrivia = true;
                inSingle = true;
                current.Append(c);
                continue;
            }

            if (c == '"')
            {
                hasNonTrivia = true;
                inDouble = true;
                current.Append(c);
                continue;
            }

            if (c == '$' && TryReadDollarTag(sql, i, out string tag))
            {
                hasNonTrivia = true;
                dollarTag = tag;
                current.Append(tag);
                i += tag.Length - 1;
                continue;
            }

            if (c == ';')
            {
                if (hasNonTrivia)
                {
                    string piece = current.ToString().Trim();
                    if (piece.Length > 0)
                    {
                        statements.Add(piece);
                    }
                }

                current.Clear();
                hasNonTrivia = false;
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                hasNonTrivia = true;
            }

            current.Append(c);
        }

        if (hasNonTrivia)
        {
            string trailing = current.ToString().Trim();
            if (trailing.Length > 0)
            {
                statements.Add(trailing);
            }
        }

        return statements;
    }

    private static bool IsMetaCommand(string text)
    {
        string trimmed = text.TrimStart();
        return trimmed.Length > 1 && (trimmed[0] == '\\' || trimmed[0] == '.');
    }

    private static SqlInputState ScanText(string text, out bool endsWithTerminator)
    {
        bool inSingle = false;
        bool inDouble = false;
        bool inLineComment = false;
        int blockCommentDepth = 0;
        string? dollarTag = null;
        endsWithTerminator = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (blockCommentDepth > 0)
            {
                if (c == '/' && next == '*')
                {
                    blockCommentDepth++;
                    i++;
                }
                else if (c == '*' && next == '/')
                {
                    blockCommentDepth--;
                    i++;
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && MatchesTag(text, i, dollarTag))
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }

                continue;
            }

            if (inSingle)
            {
                if (c == '\'' && next == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"' && next == '"')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                blockCommentDepth = 1;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
                endsWithTerminator = false;
                continue;
            }

            if (c == '"')
            {
                inDouble = true;
                endsWithTerminator = false;
                continue;
            }

            if (c == '$' && TryReadDollarTag(text, i, out string tag))
            {
                dollarTag = tag;
                endsWithTerminator = false;
                i += tag.Length - 1;
                continue;
            }

            if (c == ';')
            {
                endsWithTerminator = true;
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                endsWithTerminator = false;
            }
        }

        if (inSingle)
        {
            return SqlInputState.InSingleQuote;
        }

        if (inDouble)
        {
            return SqlInputState.InDoubleQuote;
        }

        if (blockCommentDepth > 0)
        {
            return SqlInputState.InBlockComment;
        }

        if (dollarTag is not null)
        {
            return SqlInputState.InDollarQuote;
        }

        if (inLineComment)
        {
            return SqlInputState.InLineComment;
        }

        return SqlInputState.AwaitingSemicolon;
    }

    private static bool TryReadDollarTag(string text, int startIndex, out string tag)
    {
        int end = startIndex + 1;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
        {
            end++;
        }

        if (end < text.Length && text[end] == '$')
        {
            if (end > startIndex + 1 && char.IsDigit(text[startIndex + 1]))
            {
                tag = string.Empty;
                return false;
            }

            tag = text.Substring(startIndex, end - startIndex + 1);
            return true;
        }

        tag = string.Empty;
        return false;
    }

    private static bool MatchesTag(string text, int index, string tag)
    {
        if (index + tag.Length > text.Length)
        {
            return false;
        }

        return string.CompareOrdinal(text, index, tag, 0, tag.Length) == 0;
    }
}
