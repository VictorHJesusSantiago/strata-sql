using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Sql;

public enum SqlTokenKind
{
    Eof = 0,
    Identifier,
    IntegerLiteral,
    RealLiteral,
    StringLiteral,
    Comma,
    Semicolon,
    Dot,
    LeftParen,
    RightParen,
    Plus,
    Minus,
    Star,
    Slash,
    Equal,
    NotEqual,
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
    Keyword
}

public sealed record SqlToken(SqlTokenKind Kind, string Lexeme, int Position);

/// <summary>
/// Analisador léxico SQL com suporte a literais, operadores relacionais e palavras-chave.
/// </summary>
public sealed class SqlLexer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "CREATE", "TABLE",
        "UPDATE", "SET", "DELETE", "JOIN", "INNER", "LEFT", "ON", "GROUP", "BY",
        "ORDER", "ASC", "DESC", "LIMIT", "EXPLAIN", "BEGIN", "COMMIT", "ROLLBACK",
        "PRIMARY", "KEY", "NOT", "NULL", "UNIQUE", "CHECK", "AND", "OR", "IN", "AS",
        "INT", "INTEGER", "TEXT", "REAL", "BOOL", "TRUE", "FALSE",
        "COUNT", "SUM", "AVG", "MIN", "MAX"
    };

    private readonly string _sql;
    private int _pos;

    public SqlLexer(string sql)
    {
        _sql = sql ?? string.Empty;
    }

    public IReadOnlyList<SqlToken> TokenizeAll()
    {
        List<SqlToken> tokens = new();
        while (_pos < _sql.Length)
        {
            char ch = _sql[_pos];
            if (char.IsWhiteSpace(ch))
            {
                _pos += 1;
                continue;
            }

            if (ch == '-' && _pos + 1 < _sql.Length && _sql[_pos + 1] == '-')
            {
                while (_pos < _sql.Length && _sql[_pos] != '\n')
                {
                    _pos += 1;
                }
                continue;
            }

            int start = _pos;
            if (char.IsLetter(ch) || ch == '_')
            {
                while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
                {
                    _pos += 1;
                }
                string word = _sql[start.._pos];
                SqlTokenKind kind = Keywords.Contains(word) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
                tokens.Add(new SqlToken(kind, word, start));
                continue;
            }

            if (char.IsDigit(ch))
            {
                bool isReal = false;
                while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || (_sql[_pos] == '.' && !isReal)))
                {
                    if (_sql[_pos] == '.')
                    {
                        isReal = true;
                    }
                    _pos += 1;
                }
                string num = _sql[start.._pos];
                tokens.Add(new SqlToken(isReal ? SqlTokenKind.RealLiteral : SqlTokenKind.IntegerLiteral, num, start));
                continue;
            }

            if (ch == '\'')
            {
                tokens.Add(ReadStringLiteral());
                continue;
            }

            tokens.Add(ReadSymbol());
        }

        tokens.Add(new SqlToken(SqlTokenKind.Eof, string.Empty, _pos));
        return tokens;
    }

    private SqlToken ReadStringLiteral()
    {
        int start = _pos;
        _pos += 1;
        StringBuilder sb = new();
        while (_pos < _sql.Length)
        {
            char c = _sql[_pos++];
            if (c == '\'')
            {
                if (_pos < _sql.Length && _sql[_pos] == '\'')
                {
                    sb.Append('\'');
                    _pos += 1;
                    continue;
                }
                return new SqlToken(SqlTokenKind.StringLiteral, sb.ToString(), start);
            }
            sb.Append(c);
        }
        throw new StrataStorageException("ST0701", $"Literal de texto não fechado na posição {start}.");
    }

    private SqlToken ReadSymbol()
    {
        int start = _pos;
        char ch = _sql[_pos++];
        char next = _pos < _sql.Length ? _sql[_pos] : '\0';

        switch (ch)
        {
            case ',': return new(SqlTokenKind.Comma, ",", start);
            case ';': return new(SqlTokenKind.Semicolon, ";", start);
            case '.': return new(SqlTokenKind.Dot, ".", start);
            case '(': return new(SqlTokenKind.LeftParen, "(", start);
            case ')': return new(SqlTokenKind.RightParen, ")", start);
            case '+': return new(SqlTokenKind.Plus, "+", start);
            case '-': return new(SqlTokenKind.Minus, "-", start);
            case '*': return new(SqlTokenKind.Star, "*", start);
            case '/': return new(SqlTokenKind.Slash, "/", start);
            case '=': return new(SqlTokenKind.Equal, "=", start);
            case '<':
                if (next == '=') { _pos++; return new(SqlTokenKind.LessEqual, "<=", start); }
                if (next == '>') { _pos++; return new(SqlTokenKind.NotEqual, "<>", start); }
                return new(SqlTokenKind.Less, "<", start);
            case '>':
                if (next == '=') { _pos++; return new(SqlTokenKind.GreaterEqual, ">=", start); }
                return new(SqlTokenKind.Greater, ">", start);
            case '!' when next == '=':
                _pos++;
                return new(SqlTokenKind.NotEqual, "!=", start);
            default:
                throw new StrataStorageException("ST0702", $"Caractere SQL inesperado '{ch}' na posição {start}.");
        }
    }
}
