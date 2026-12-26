using System;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Constraints;
using Strata.Core.Engine;
using Strata.Core.Optimizer;
using Strata.Core.Sql;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7OptimizerAndConstraintsTests : IDisposable
{
    private readonly string _tempDir;

    public Batch7OptimizerAndConstraintsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b7_opt_{Guid.NewGuid():N}");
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
    public void ConstraintValidator_DeveImporPrimaryKeyUniqueCheckENotNull()
    {
        TableSchema schema = new("funcionarios", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("email", ColumnType.Text, IsNullable: false),
            new ColumnDefinition("salario", ColumnType.Int, IsNullable: false)
        }, 1);

        ConstraintValidator validator = new();
        validator.RegisterRules("funcionarios", new TableConstraintSet(
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "email" },
            new[] { new CheckConstraintRule("chk_salario_positivo", "salario", CheckOperator.GreaterThan, 0) }));

        var existing = new System.Collections.Generic.List<DbValue[]>
        {
            new[] { DbValue.FromInt(1), DbValue.FromText("ana@empresa.com"), DbValue.FromInt(5000) }
        };

        StrataStorageException exDupPk = Assert.Throws<StrataStorageException>(() =>
            validator.ValidateInsert(schema, new[] { DbValue.FromInt(1), DbValue.FromText("outro@x.com"), DbValue.FromInt(3000) }, existing));
        Assert.Equal("ST1003", exDupPk.Code);

        StrataStorageException exDupEmail = Assert.Throws<StrataStorageException>(() =>
            validator.ValidateInsert(schema, new[] { DbValue.FromInt(2), DbValue.FromText("ana@empresa.com"), DbValue.FromInt(3000) }, existing));
        Assert.Equal("ST1003", exDupEmail.Code);

        StrataStorageException exCheck = Assert.Throws<StrataStorageException>(() =>
            validator.ValidateInsert(schema, new[] { DbValue.FromInt(2), DbValue.FromText("bruno@empresa.com"), DbValue.FromInt(0) }, existing));
        Assert.Equal("ST1004", exCheck.Code);
    }

    [Fact]
    public void StatisticsCollector_DeveConstruirHistogramaEEstimarSeletividade()
    {
        string dbPath = Path.Combine(_tempDir, "stats.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        db.CreateTable("medicoes", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("val", ColumnType.Int, IsNullable: false)
        });

        var batch = new System.Collections.Generic.List<System.Collections.Generic.IReadOnlyList<DbValue>>(100);
        for (int i = 1; i <= 100; i++)
        {
            batch.Add(new[] { DbValue.FromInt(i), DbValue.FromInt(i * 2) });
        }
        db.InsertRowsBatch("medicoes", batch);

        TableAnalyticsSnapshot stats = StatisticsCollector.CollectForTable(db, "medicoes", bucketCount: 5);
        Assert.Equal(100L, stats.TotalRows);
        Assert.Equal(100L, stats.DistinctPrimaryKeys);
        Assert.Equal(5, stats.PrimaryKeyHistogram.Count);

        double halfSelectivity = StatisticsCollector.EstimateRangeSelectivity(stats.PrimaryKeyHistogram, 1, 50);
        Assert.InRange(halfSelectivity, 0.40, 0.60);
    }

    [Fact]
    public void LogicalOptimizerPassesESqlResultFormatter_DeveDobrarConstantesEFormatarSaidas()
    {
        SelectStmt raw = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT id FROM itens WHERE (2 + 3 * 4) = 14 AND id > (10 - 5);").ParseStatement());

        SelectStmt optimized = LogicalOptimizerPasses.OptimizeSelect(raw);
        BinaryExpr foldedWhere = Assert.IsType<BinaryExpr>(optimized.WhereClause);
        Assert.Equal(">", foldedWhere.Operator);
        LiteralExpr foldedRhs = Assert.IsType<LiteralExpr>(foldedWhere.Right);
        Assert.Equal(5L, foldedRhs.Value);

        QueryResult result = new(
            new[] { "id", "nome" },
            new[] { new[] { DbValue.FromInt(1), DbValue.FromText("Teclado, Pro") } },
            "1 linha(s) retornada(s).");

        Assert.Contains("Teclado, Pro", SqlResultFormatter.ToAlignedTable(result));
        Assert.Contains("\"Teclado, Pro\"", SqlResultFormatter.ToCsv(result));
        Assert.Contains("\"nome\": \"Teclado, Pro\"", SqlResultFormatter.ToJson(result));

        SelectStmt tautology = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT id FROM itens WHERE TRUE OR id = 1;").ParseStatement());
        Assert.True(LogicalOptimizerPasses.IsAlwaysTruePredicate(tautology.WhereClause));

        SelectStmt contradiction = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT id FROM itens WHERE FALSE AND id = 1;").ParseStatement());
        Assert.True(LogicalOptimizerPasses.IsAlwaysFalsePredicate(contradiction.WhereClause));
        Assert.False(LogicalOptimizerPasses.IsAlwaysTruePredicate(contradiction.WhereClause));
    }
}
