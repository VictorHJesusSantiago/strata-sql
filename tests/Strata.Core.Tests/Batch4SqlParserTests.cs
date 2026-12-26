using Strata.Core.Catalog;
using Strata.Core.Sql;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch4SqlParserTests
{
    [Fact]
    public void SqlParser_DeveAnalisarCreateTableEInsert()
    {
        SqlStatement createStmt = new SqlParser(
            "CREATE TABLE pedidos (id INT PRIMARY KEY, cliente TEXT NOT NULL, total REAL);").ParseStatement();

        CreateTableStmt ct = Assert.IsType<CreateTableStmt>(createStmt);
        Assert.Equal("pedidos", ct.TableName);
        Assert.Equal(3, ct.Columns.Count);
        Assert.True(ct.Columns[0].IsPrimaryKey);
        Assert.False(ct.Columns[1].IsNullable);
        Assert.Equal(ColumnType.Real, ct.Columns[2].Type);

        SqlStatement insertStmt = new SqlParser(
            "INSERT INTO pedidos (id, cliente, total) VALUES (1, 'Ana', 99.5);").ParseStatement();
        InsertStmt ins = Assert.IsType<InsertStmt>(insertStmt);
        Assert.Equal("pedidos", ins.TableName);
        Assert.Equal(3, ins.Values.Count);
    }

    [Fact]
    public void SqlParser_DeveAnalisarSelectComJoinWhereGroupByOrderByELimit()
    {
        string sql = """
            EXPLAIN SELECT u.nome, COUNT(*) AS qtd
            FROM usuarios
            INNER JOIN pedidos ON usuarios.id = pedidos.usuario_id
            WHERE usuarios.ativo = TRUE AND pedidos.total >= 50
            GROUP BY nome
            ORDER BY qtd DESC
            LIMIT 10;
            """;

        ExplainStmt explain = Assert.IsType<ExplainStmt>(new SqlParser(sql).ParseStatement());
        SelectStmt sel = Assert.IsType<SelectStmt>(explain.Inner);
        Assert.Equal("usuarios", sel.FromTable);
        Assert.Single(sel.Joins);
        Assert.NotNull(sel.WhereClause);
        Assert.Single(sel.GroupByColumns);
        Assert.Single(sel.OrderBy);
        Assert.True(sel.OrderBy[0].Descending);
        Assert.Equal(10, sel.Limit);
    }

    [Fact]
    public void SqlParser_DeveAnalisarSubconsultaInUpdateDeleteETransacoes()
    {
        SelectStmt sub = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT id FROM usuarios WHERE id IN (SELECT usuario_id FROM pedidos);").ParseStatement());
        Assert.IsType<InSubqueryExpr>(sub.WhereClause);

        UpdateStmt upd = Assert.IsType<UpdateStmt>(
            new SqlParser("UPDATE usuarios SET nome = 'Novo' WHERE id = 2;").ParseStatement());
        Assert.Equal("usuarios", upd.TableName);
        Assert.Single(upd.Assignments);

        DeleteStmt del = Assert.IsType<DeleteStmt>(
            new SqlParser("DELETE FROM usuarios WHERE id = 3;").ParseStatement());
        Assert.Equal("usuarios", del.TableName);

        Assert.Equal(TransactionCommandKind.Begin, Assert.IsType<TransactionStmt>(new SqlParser("BEGIN;").ParseStatement()).Kind);
        Assert.Equal(TransactionCommandKind.Commit, Assert.IsType<TransactionStmt>(new SqlParser("COMMIT;").ParseStatement()).Kind);
        Assert.Equal(TransactionCommandKind.Rollback, Assert.IsType<TransactionStmt>(new SqlParser("ROLLBACK;").ParseStatement()).Kind);
    }

    [Fact]
    public void SqlLexerEParser_DeveRejeitarErroDeSintaxeComMensagemUtil()
    {
        StrataStorageException exLex = Assert.Throws<StrataStorageException>(() => new SqlLexer("SELECT 'nao fechado").TokenizeAll());
        Assert.Equal("ST0701", exLex.Code);

        StrataStorageException exParse = Assert.Throws<StrataStorageException>(() => new SqlParser("SELECT FROM;").ParseStatement());
        Assert.Equal("ST0715", exParse.Code);
    }

    [Fact]
    public void SqlAstPrinter_DeveFormatarDeclaracoesEPrecedenciaDeExpressoes()
    {
        SqlStatement stmt = new SqlParser(
            "SELECT id, (preco * 2 + 10) AS total FROM produtos WHERE ativo = TRUE ORDER BY total DESC LIMIT 5;").ParseStatement();

        string printed = SqlAstPrinter.Format(stmt);
        Assert.Contains("SELECT id,", printed);
        Assert.Contains("AS total", printed);
        Assert.Contains("ORDER BY total DESC", printed);
        Assert.Contains("LIMIT 5;", printed);

        SqlStatement reparsed = new SqlParser(printed).ParseStatement();
        SelectStmt s1 = Assert.IsType<SelectStmt>(stmt);
        SelectStmt s2 = Assert.IsType<SelectStmt>(reparsed);
        Assert.Equal(s1.FromTable, s2.FromTable);
        Assert.Equal(s1.Limit, s2.Limit);

        string ins = SqlAstPrinter.Format(new SqlParser("INSERT INTO produtos VALUES (1, 'Teclado');").ParseStatement());
        Assert.Equal("INSERT INTO produtos VALUES (1, 'Teclado');", ins);

        string upd = SqlAstPrinter.Format(new SqlParser("UPDATE produtos SET nome = 'Mouse' WHERE id = 1;").ParseStatement());
        Assert.Contains("UPDATE produtos SET nome = 'Mouse' WHERE", upd);
    }

    [Fact]
    public void SqlLexer_DeveSuportarComentariosEApostrofoEscapado()
    {
        string sql = "-- comentario\nSELECT 'O''Reilly', 10 <> 20, 5 <= 6 FROM dual;";
        SelectStmt sel = Assert.IsType<SelectStmt>(new SqlParser(sql).ParseStatement());
        Assert.Equal(3, sel.Columns.Count);
        LiteralExpr lit = Assert.IsType<LiteralExpr>(sel.Columns[0].Expression);
        Assert.Equal("O'Reilly", lit.Value);
    }
}
