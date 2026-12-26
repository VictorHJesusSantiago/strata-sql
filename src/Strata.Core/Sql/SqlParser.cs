using System;
using System.Collections.Generic;
using System.Globalization;
using Strata.Core.Catalog;
using Strata.Core.Storage;

namespace Strata.Core.Sql;

/// <summary>
/// Parser SQL recursivo descendente com suporte a DDL, DML, JOIN, GROUP BY,
/// agregações, subconsultas IN e EXPLAIN.
/// </summary>
public sealed class SqlParser
{
    private readonly IReadOnlyList<SqlToken> _tokens;
    private int _idx;

    public SqlParser(string sql)
    {
        _tokens = new SqlLexer(sql).TokenizeAll();
    }

    private SqlToken Current => _idx < _tokens.Count ? _tokens[_idx] : _tokens[^1];

    public SqlStatement ParseStatement()
    {
        SqlStatement stmt = Current.Kind == SqlTokenKind.Keyword
            ? Current.Lexeme.ToUpperInvariant() switch
            {
                "EXPLAIN" => ParseExplain(),
                "CREATE" => ParseCreateTable(),
                "INSERT" => ParseInsert(),
                "SELECT" => ParseSelect(),
                "UPDATE" => ParseUpdate(),
                "DELETE" => ParseDelete(),
                "BEGIN" => ConsumeTx(TransactionCommandKind.Begin),
                "COMMIT" => ConsumeTx(TransactionCommandKind.Commit),
                "ROLLBACK" => ConsumeTx(TransactionCommandKind.Rollback),
                _ => throw new StrataStorageException("ST0710", $"Comando SQL não suportado: '{Current.Lexeme}'.")
            }
            : throw new StrataStorageException("ST0711", $"Esperado comando SQL na posição {Current.Position}, encontrado '{Current.Lexeme}'.");

        if (Current.Kind == SqlTokenKind.Semicolon)
        {
            _idx++;
        }
        return stmt;
    }

    private ExplainStmt ParseExplain()
    {
        _idx++;
        return new ExplainStmt(ParseStatement());
    }

    private TransactionStmt ConsumeTx(TransactionCommandKind kind)
    {
        _idx++;
        return new TransactionStmt(kind);
    }

    private CreateTableStmt ParseCreateTable()
    {
        ExpectKeyword("CREATE");
        ExpectKeyword("TABLE");
        string tableName = ExpectIdentifier();
        Expect(SqlTokenKind.LeftParen);

        List<CreateTableColumnSpec> cols = new();
        do
        {
            string colName = ExpectIdentifier();
            ColumnType colType = ParseColumnType();
            bool isPk = false;
            bool isNullable = true;
            bool isUnique = false;

            while (Current.Kind == SqlTokenKind.Keyword)
            {
                string kw = Current.Lexeme.ToUpperInvariant();
                if (kw == "PRIMARY")
                {
                    _idx++;
                    ExpectKeyword("KEY");
                    isPk = true;
                    isNullable = false;
                }
                else if (kw == "NOT")
                {
                    _idx++;
                    ExpectKeyword("NULL");
                    isNullable = false;
                }
                else if (kw == "UNIQUE")
                {
                    _idx++;
                    isUnique = true;
                }
                else
                {
                    break;
                }
            }

            cols.Add(new CreateTableColumnSpec(colName, colType, isPk, isNullable, isUnique));
        } while (Match(SqlTokenKind.Comma));

        Expect(SqlTokenKind.RightParen);
        return new CreateTableStmt(tableName, cols);
    }

    private ColumnType ParseColumnType()
    {
        if (Current.Kind != SqlTokenKind.Keyword)
        {
            throw new StrataStorageException("ST0712", $"Tipo de coluna esperado na posição {Current.Position}.");
        }
        string kw = Current.Lexeme.ToUpperInvariant();
        _idx++;
        return kw switch
        {
            "INT" or "INTEGER" => ColumnType.Int,
            "TEXT" => ColumnType.Text,
            "REAL" => ColumnType.Real,
            "BOOL" => ColumnType.Bool,
            _ => throw new StrataStorageException("ST0713", $"Tipo de coluna desconhecido: '{kw}'.")
        };
    }

    private InsertStmt ParseInsert()
    {
        ExpectKeyword("INSERT");
        ExpectKeyword("INTO");
        string tableName = ExpectIdentifier();

        List<string>? colNames = null;
        if (Match(SqlTokenKind.LeftParen))
        {
            colNames = new List<string>();
            do
            {
                colNames.Add(ExpectIdentifier());
            } while (Match(SqlTokenKind.Comma));
            Expect(SqlTokenKind.RightParen);
        }

        ExpectKeyword("VALUES");
        Expect(SqlTokenKind.LeftParen);
        List<SqlExpr> values = new();
        do
        {
            values.Add(ParseExpression());
        } while (Match(SqlTokenKind.Comma));
        Expect(SqlTokenKind.RightParen);

        return new InsertStmt(tableName, colNames, values);
    }

    private SelectStmt ParseSelect()
    {
        ExpectKeyword("SELECT");
        List<SelectItem> items = new();
        do
        {
            SqlExpr expr = Current.Kind == SqlTokenKind.Star ? ConsumeStar() : ParseExpression();
            string? alias = null;
            if (MatchKeyword("AS"))
            {
                alias = ExpectIdentifier();
            }
            items.Add(new SelectItem(expr, alias));
        } while (Match(SqlTokenKind.Comma));

        ExpectKeyword("FROM");
        string fromTable = ExpectIdentifier();

        List<JoinClause> joins = new();
        while (MatchKeyword("INNER") || CurrentIsKeyword("JOIN"))
        {
            if (CurrentIsKeyword("JOIN"))
            {
                _idx++;
            }
            else
            {
                ExpectKeyword("JOIN");
            }
            string joinTable = ExpectIdentifier();
            ExpectKeyword("ON");
            SqlExpr onCond = ParseExpression();
            joins.Add(new JoinClause(joinTable, onCond));
        }

        SqlExpr? where = MatchKeyword("WHERE") ? ParseExpression() : null;

        List<string> groupBy = new();
        if (MatchKeyword("GROUP"))
        {
            ExpectKeyword("BY");
            do
            {
                groupBy.Add(ExpectIdentifier());
            } while (Match(SqlTokenKind.Comma));
        }

        List<OrderByItem> orderBy = new();
        if (MatchKeyword("ORDER"))
        {
            ExpectKeyword("BY");
            do
            {
                string col = ExpectIdentifier();
                bool desc = MatchKeyword("DESC");
                if (!desc)
                {
                    MatchKeyword("ASC");
                }
                orderBy.Add(new OrderByItem(col, desc));
            } while (Match(SqlTokenKind.Comma));
        }

        int? limit = null;
        if (MatchKeyword("LIMIT"))
        {
            if (Current.Kind != SqlTokenKind.IntegerLiteral)
            {
                throw new StrataStorageException("ST0714", "LIMIT exige inteiro positivo.");
            }
            limit = int.Parse(Current.Lexeme, CultureInfo.InvariantCulture);
            _idx++;
        }

        return new SelectStmt(items, fromTable, joins, where, groupBy, orderBy, limit);
    }

    private UpdateStmt ParseUpdate()
    {
        ExpectKeyword("UPDATE");
        string tableName = ExpectIdentifier();
        ExpectKeyword("SET");
        List<UpdateAssignment> assignments = new();
        do
        {
            string col = ExpectIdentifier();
            Expect(SqlTokenKind.Equal);
            SqlExpr val = ParseExpression();
            assignments.Add(new UpdateAssignment(col, val));
        } while (Match(SqlTokenKind.Comma));

        SqlExpr? where = MatchKeyword("WHERE") ? ParseExpression() : null;
        return new UpdateStmt(tableName, assignments, where);
    }

    private DeleteStmt ParseDelete()
    {
        ExpectKeyword("DELETE");
        ExpectKeyword("FROM");
        string tableName = ExpectIdentifier();
        SqlExpr? where = MatchKeyword("WHERE") ? ParseExpression() : null;
        return new DeleteStmt(tableName, where);
    }

    private SqlExpr ParseExpression() => ParseOr();

    private SqlExpr ParseOr()
    {
        SqlExpr left = ParseAnd();
        while (MatchKeyword("OR"))
        {
            left = new BinaryExpr(left, "OR", ParseAnd());
        }
        return left;
    }

    private SqlExpr ParseAnd()
    {
        SqlExpr left = ParseComparison();
        while (MatchKeyword("AND"))
        {
            left = new BinaryExpr(left, "AND", ParseComparison());
        }
        return left;
    }

    private SqlExpr ParseComparison()
    {
        SqlExpr left = ParseAdditive();
        if (MatchKeyword("IN"))
        {
            Expect(SqlTokenKind.LeftParen);
            SelectStmt sub = ParseSelect();
            Expect(SqlTokenKind.RightParen);
            return new InSubqueryExpr(left, sub);
        }

        if (Current.Kind is SqlTokenKind.Equal or SqlTokenKind.NotEqual or SqlTokenKind.Less or SqlTokenKind.LessEqual or SqlTokenKind.Greater or SqlTokenKind.GreaterEqual)
        {
            string op = Current.Lexeme;
            _idx++;
            return new BinaryExpr(left, op, ParseAdditive());
        }
        return left;
    }

    private SqlExpr ParseAdditive()
    {
        SqlExpr left = ParseMultiplicative();
        while (Current.Kind is SqlTokenKind.Plus or SqlTokenKind.Minus)
        {
            string op = Current.Lexeme;
            _idx++;
            left = new BinaryExpr(left, op, ParseMultiplicative());
        }
        return left;
    }

    private SqlExpr ParseMultiplicative()
    {
        SqlExpr left = ParsePrimary();
        while (Current.Kind is SqlTokenKind.Star or SqlTokenKind.Slash)
        {
            string op = Current.Lexeme;
            _idx++;
            left = new BinaryExpr(left, op, ParsePrimary());
        }
        return left;
    }

    private SqlExpr ParsePrimary()
    {
        if (Match(SqlTokenKind.LeftParen))
        {
            SqlExpr inner = ParseExpression();
            Expect(SqlTokenKind.RightParen);
            return inner;
        }

        if (Current.Kind == SqlTokenKind.IntegerLiteral)
        {
            long v = long.Parse(Current.Lexeme, CultureInfo.InvariantCulture);
            _idx++;
            return new LiteralExpr(v, ColumnType.Int);
        }
        if (Current.Kind == SqlTokenKind.RealLiteral)
        {
            double v = double.Parse(Current.Lexeme, CultureInfo.InvariantCulture);
            _idx++;
            return new LiteralExpr(v, ColumnType.Real);
        }
        if (Current.Kind == SqlTokenKind.StringLiteral)
        {
            string s = Current.Lexeme;
            _idx++;
            return new LiteralExpr(s, ColumnType.Text);
        }
        if (MatchKeyword("TRUE")) return new LiteralExpr(true, ColumnType.Bool);
        if (MatchKeyword("FALSE")) return new LiteralExpr(false, ColumnType.Bool);
        if (MatchKeyword("NULL")) return new LiteralExpr(null, null);

        if (Current.Kind == SqlTokenKind.Keyword && Current.Lexeme.ToUpperInvariant() is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX")
        {
            string fn = Current.Lexeme.ToUpperInvariant();
            _idx++;
            Expect(SqlTokenKind.LeftParen);
            SqlExpr arg = Current.Kind == SqlTokenKind.Star ? ConsumeStar() : ParseExpression();
            Expect(SqlTokenKind.RightParen);
            return new AggregateExpr(fn, arg);
        }

        if (Current.Kind == SqlTokenKind.Identifier)
        {
            string first = Current.Lexeme;
            _idx++;
            if (Match(SqlTokenKind.Dot))
            {
                string second = ExpectIdentifier();
                return new ColumnRefExpr(first, second);
            }
            return new ColumnRefExpr(null, first);
        }

        throw new StrataStorageException("ST0715", $"Expressão esperada na posição {Current.Position}, encontrado '{Current.Lexeme}'.");
    }

    private StarExpr ConsumeStar()
    {
        _idx++;
        return new StarExpr();
    }

    private bool CurrentIsKeyword(string kw) =>
        Current.Kind == SqlTokenKind.Keyword && string.Equals(Current.Lexeme, kw, StringComparison.OrdinalIgnoreCase);

    private bool MatchKeyword(string kw)
    {
        if (!CurrentIsKeyword(kw)) return false;
        _idx++;
        return true;
    }

    private void ExpectKeyword(string kw)
    {
        if (!MatchKeyword(kw))
        {
            throw new StrataStorageException("ST0716", $"Esperada palavra-chave '{kw}' na posição {Current.Position}, encontrado '{Current.Lexeme}'.");
        }
    }

    private bool Match(SqlTokenKind kind)
    {
        if (Current.Kind != kind) return false;
        _idx++;
        return true;
    }

    private void Expect(SqlTokenKind kind)
    {
        if (!Match(kind))
        {
            throw new StrataStorageException("ST0717", $"Esperado token '{kind}' na posição {Current.Position}, encontrado '{Current.Lexeme}'.");
        }
    }

    private string ExpectIdentifier()
    {
        if (Current.Kind != SqlTokenKind.Identifier)
        {
            throw new StrataStorageException("ST0718", $"Esperado identificador na posição {Current.Position}, encontrado '{Current.Lexeme}'.");
        }
        string name = Current.Lexeme;
        _idx++;
        return name;
    }
}
