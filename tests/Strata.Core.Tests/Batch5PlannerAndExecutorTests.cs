using System;
using System.IO;
using Strata.Core.Engine;
using Strata.Core.Sql;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch5PlannerAndExecutorTests : IDisposable
{
    private readonly string _tempDir;

    public Batch5PlannerAndExecutorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SqlExecutor_DeveExecutarCreateInsertSelectJoinAgregacaoESubconsulta()
    {
        string dbPath = Path.Combine(_tempDir, "loja.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);

        exec.ExecuteSql("CREATE TABLE clientes (id INT PRIMARY KEY, nome TEXT NOT NULL);");
        exec.ExecuteSql("CREATE TABLE pedidos (pid INT PRIMARY KEY, cid INT NOT NULL, valor INT NOT NULL);");

        exec.ExecuteSql("INSERT INTO clientes VALUES (1, 'Alice');");
        exec.ExecuteSql("INSERT INTO clientes VALUES (2, 'Bruno');");
        exec.ExecuteSql("INSERT INTO pedidos VALUES (10, 1, 150);");
        exec.ExecuteSql("INSERT INTO pedidos VALUES (11, 1, 50);");
        exec.ExecuteSql("INSERT INTO pedidos VALUES (12, 2, 80);");

        QueryResult joinRes = exec.ExecuteSql(
            "SELECT nome, valor FROM clientes INNER JOIN pedidos ON id = cid WHERE valor >= 80;");
        Assert.Equal(2, joinRes.Rows.Count);

        QueryResult aggRes = exec.ExecuteSql("SELECT COUNT(*) AS qtd, SUM(valor) AS total FROM pedidos;");
        Assert.Single(aggRes.Rows);
        Assert.Equal(3L, aggRes.Rows[0][0].IntValue);
        Assert.Equal(280L, aggRes.Rows[0][1].IntValue);

        QueryResult subRes = exec.ExecuteSql(
            "SELECT nome FROM clientes WHERE id IN (SELECT cid FROM pedidos WHERE valor >= 150);");
        Assert.Single(subRes.Rows);
        Assert.Equal("Alice", subRes.Rows[0][0].TextValue);
    }

    [Fact]
    public void SqlExecutor_ExplainDeveSelecionarIndexSeekParaChavePrimariaESeqScanSemIndice()
    {
        string dbPath = Path.Combine(_tempDir, "planos.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);

        exec.ExecuteSql("CREATE TABLE itens (id INT PRIMARY KEY, titulo TEXT NOT NULL);");
        exec.ExecuteSql("INSERT INTO itens VALUES (1, 'Item A');");

        QueryResult pkPlan = exec.ExecuteSql("EXPLAIN SELECT titulo FROM itens WHERE id = 1;");
        Assert.Contains("IndexSeek(itens, pk=1)", pkPlan.ExplainPlan);

        QueryResult scanPlan = exec.ExecuteSql("EXPLAIN SELECT titulo FROM itens WHERE titulo = 'Item A';");
        Assert.Contains("SeqScan(itens)", scanPlan.ExplainPlan);
    }

    [Fact]
    public void SqlExecutor_DeveSuportarLimitStarEDiagnosticosDeRestricao()
    {
        string dbPath = Path.Combine(_tempDir, "limit.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);

        exec.ExecuteSql("CREATE TABLE produtos (id INT PRIMARY KEY, nome TEXT NOT NULL, preco INT NOT NULL);");
        exec.ExecuteSql("INSERT INTO produtos VALUES (1, 'Caderno', 25);");
        exec.ExecuteSql("INSERT INTO produtos VALUES (2, 'Caneta', 5);");
        exec.ExecuteSql("INSERT INTO produtos VALUES (3, 'Mochila', 120);");

        QueryResult limited = exec.ExecuteSql("SELECT * FROM produtos LIMIT 2;");
        Assert.Equal(3, limited.Columns.Count);
        Assert.Equal(2, limited.Rows.Count);
        Assert.Equal("Caderno", limited.Rows[0][1].TextValue);

        Strata.Core.Storage.StrataStorageException exNull = Assert.Throws<Strata.Core.Storage.StrataStorageException>(() =>
            exec.ExecuteSql("INSERT INTO produtos VALUES (4, NULL, 10);"));
        Assert.Equal("ST0202", exNull.Code);

        Strata.Core.Storage.StrataStorageException exCol = Assert.Throws<Strata.Core.Storage.StrataStorageException>(() =>
            exec.ExecuteSql("SELECT inexistente FROM produtos;"));
        Assert.Equal("ST0803", exCol.Code);

        QueryResult emptyAgg = exec.ExecuteSql("SELECT COUNT(*) FROM produtos WHERE preco > 999;");
        Assert.Single(emptyAgg.Rows);
        Assert.Equal(0L, emptyAgg.Rows[0][0].IntValue);
    }

    [Fact]
    public void QueryPlanner_DeveConstruirArvoreDePlanoComJoinFiltroAgregacaoELimite()
    {
        string dbPath = Path.Combine(_tempDir, "plano_complexo.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);

        exec.ExecuteSql("CREATE TABLE usuarios (id INT PRIMARY KEY, nome TEXT NOT NULL);");
        exec.ExecuteSql("CREATE TABLE vendas (vid INT PRIMARY KEY, uid INT NOT NULL, valor INT NOT NULL);");
        exec.ExecuteSql("INSERT INTO usuarios VALUES (1, 'Lia');");
        exec.ExecuteSql("INSERT INTO vendas VALUES (10, 1, 300);");

        QueryResult plan = exec.ExecuteSql(
            "EXPLAIN SELECT nome, COUNT(*) AS qtd FROM usuarios INNER JOIN vendas ON id = uid WHERE valor >= 100 GROUP BY nome LIMIT 5;");
        Assert.NotNull(plan.ExplainPlan);
        Assert.Contains("HashJoin", plan.ExplainPlan);
        Assert.Contains("Filter", plan.ExplainPlan);
        Assert.Contains("Aggregate", plan.ExplainPlan);
        Assert.Contains("SortLimit(limit=5)", plan.ExplainPlan);
    }
}
