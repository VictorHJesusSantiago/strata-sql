using System;
using Strata.Core.Sql.Ddl;
using Xunit;

namespace Strata.Core.Tests.Sql.Ddl;

public sealed class ParserDdlExtendedTests
{
    private readonly CreateIndexStmtParser _indexParser = new();
    private readonly AlterTableStmtParser _alterParser = new();
    private readonly DropObjectStmtParser _dropParser = new();
    private readonly CreateViewStmtParser _viewParser = new();
    private readonly CreateTriggerStmtParser _triggerParser = new();

    [Fact]
    public void CreateIndex_ParsesUniquePartialCoveringIndexWithExpressions()
    {
        const string sql =
            "CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS sales.idx_orders_email " +
            "ON sales.orders USING btree (LOWER(email) COLLATE nocase DESC NULLS LAST, created_at ASC) " +
            "INCLUDE (customer_id, status) " +
            "WITH (fillfactor = 90) " +
            "WHERE deleted_at IS NULL;";

        CreateIndexStatement stmt = _indexParser.Parse(sql);

        Assert.True(stmt.IsUnique);
        Assert.True(stmt.Concurrently);
        Assert.True(stmt.IfNotExists);
        Assert.Equal("sales", stmt.SchemaName);
        Assert.Equal("idx_orders_email", stmt.IndexName);
        Assert.Equal("sales", stmt.TableSchema);
        Assert.Equal("orders", stmt.TableName);
        Assert.Equal("btree", stmt.UsingMethod);
        Assert.Equal(2, stmt.KeyColumns.Count);
        Assert.Equal("LOWER(email)", stmt.KeyColumns[0].Expression);
        Assert.Equal("nocase", stmt.KeyColumns[0].Collation);
        Assert.Equal(IndexSortDirection.Desc, stmt.KeyColumns[0].Direction);
        Assert.Equal(IndexNullsOrdering.Last, stmt.KeyColumns[0].NullsOrdering);
        Assert.Equal("created_at", stmt.KeyColumns[1].Expression);
        Assert.Equal(IndexSortDirection.Asc, stmt.KeyColumns[1].Direction);
        Assert.Equal(new[] { "customer_id", "status" }, stmt.IncludeColumns);
        Assert.Equal("90", stmt.StorageOptions["fillfactor"]);
        Assert.Equal("deleted_at IS NULL", stmt.WherePredicate);
    }

    [Fact]
    public void CreateIndex_RejectsEmptyKeyListAndDuplicateIncludeAndBlankSql()
    {
        Assert.Throws<ArgumentException>(() => _indexParser.Parse("   "));
        Assert.Throws<FormatException>(() => _indexParser.Parse("CREATE INDEX idx_empty ON users ()"));
        Assert.Throws<FormatException>(() => _indexParser.Parse("CREATE INDEX idx_dup ON users (id) INCLUDE (a, A)"));
        Assert.Throws<FormatException>(() => _indexParser.Parse("CREATE INDEX idx_bad ON users (id) WHERE "));
        Assert.Throws<FormatException>(() => _indexParser.Parse("CREATE INDEX idx_bad ON users (id) NULLS SIDEWAYS"));
    }

    [Fact]
    public void AlterTable_ParsesMultipleActionsInSingleStatement()
    {
        const string sql =
            "ALTER TABLE IF EXISTS app.orders " +
            "ADD COLUMN IF NOT EXISTS total DECIMAL(12, 2) NOT NULL DEFAULT 0.00, " +
            "DROP COLUMN IF EXISTS legacy_note CASCADE, " +
            "RENAME COLUMN cust_id TO customer_id, " +
            "ALTER COLUMN status SET DEFAULT 'pending', " +
            "ALTER COLUMN status SET NOT NULL, " +
            "ALTER COLUMN amount SET DATA TYPE NUMERIC(18, 4), " +
            "ADD CONSTRAINT chk_total CHECK (total >= 0), " +
            "DROP CONSTRAINT IF EXISTS old_chk RESTRICT;";

        AlterTableStatement stmt = _alterParser.Parse(sql);

        Assert.Equal("app", stmt.SchemaName);
        Assert.Equal("orders", stmt.TableName);
        Assert.True(stmt.IfExists);
        Assert.Equal(8, stmt.Actions.Count);

        Assert.Equal(AlterTableActionKind.AddColumn, stmt.Actions[0].Kind);
        Assert.Equal("total", stmt.Actions[0].TargetName);
        Assert.True(stmt.Actions[0].IfNotExists);
        Assert.Equal("DECIMAL(12, 2)", stmt.Actions[0].DataType);
        Assert.False(stmt.Actions[0].IsNullable);
        Assert.Equal("0.00", stmt.Actions[0].DefaultExpression);

        Assert.Equal(AlterTableActionKind.DropColumn, stmt.Actions[1].Kind);
        Assert.True(stmt.Actions[1].IfExists);
        Assert.Equal(AlterDropBehavior.Cascade, stmt.Actions[1].DropBehavior);

        Assert.Equal(AlterTableActionKind.RenameColumn, stmt.Actions[2].Kind);
        Assert.Equal("customer_id", stmt.Actions[2].NewName);

        Assert.Equal(AlterTableActionKind.AlterColumnSetDefault, stmt.Actions[3].Kind);
        Assert.Equal("'pending'", stmt.Actions[3].DefaultExpression);

        Assert.Equal(AlterTableActionKind.AlterColumnSetNotNull, stmt.Actions[4].Kind);
        Assert.Equal(AlterTableActionKind.AlterColumnType, stmt.Actions[5].Kind);
        Assert.Equal("NUMERIC(18, 4)", stmt.Actions[5].DataType);

        Assert.Equal(AlterTableActionKind.AddConstraint, stmt.Actions[6].Kind);
        Assert.Equal("CHECK", stmt.Actions[6].ConstraintKind);
        Assert.Equal("(total >= 0)", stmt.Actions[6].ConstraintBody);

        Assert.Equal(AlterTableActionKind.DropConstraint, stmt.Actions[7].Kind);
        Assert.Equal(AlterDropBehavior.Restrict, stmt.Actions[7].DropBehavior);
    }

    [Fact]
    public void AlterTable_ParsesRenameTableAndConstraintAndRejectsInvalidActions()
    {
        AlterTableStatement renamed = _alterParser.Parse("ALTER TABLE t1 RENAME TO t2;");
        Assert.Single(renamed.Actions);
        Assert.Equal(AlterTableActionKind.RenameTable, renamed.Actions[0].Kind);
        Assert.Equal("t2", renamed.Actions[0].NewName);

        AlterTableStatement renConstraint = _alterParser.Parse("ALTER TABLE t1 RENAME CONSTRAINT c1 TO c2;");
        Assert.Equal(AlterTableActionKind.RenameConstraint, renConstraint.Actions[0].Kind);
        Assert.Equal("c1", renConstraint.Actions[0].TargetName);
        Assert.Equal("c2", renConstraint.Actions[0].NewName);

        Assert.Throws<ArgumentException>(() => _alterParser.Parse(""));
        Assert.Throws<FormatException>(() => _alterParser.Parse("ALTER TABLE t1 EXPLODE col;"));
        Assert.Throws<FormatException>(() => _alterParser.Parse("ALTER TABLE t1 ADD CONSTRAINT c1 CHECK;"));
    }

    [Fact]
    public void DropObject_ParsesTablesIndexesTriggersFunctionsAndMaterializedViews()
    {
        DropObjectStatement dropTables = _dropParser.Parse("DROP TABLE IF EXISTS public.a, b CASCADE;");
        Assert.Equal(DropObjectKind.Table, dropTables.Kind);
        Assert.True(dropTables.IfExists);
        Assert.Equal(2, dropTables.Targets.Count);
        Assert.Equal("public", dropTables.Targets[0].SchemaName);
        Assert.Equal("a", dropTables.Targets[0].ObjectName);
        Assert.Equal("b", dropTables.Targets[1].ObjectName);
        Assert.Equal(DropCascadeMode.Cascade, dropTables.CascadeMode);

        DropObjectStatement dropIndex = _dropParser.Parse("DROP INDEX CONCURRENTLY IF EXISTS idx_a RESTRICT;");
        Assert.Equal(DropObjectKind.Index, dropIndex.Kind);
        Assert.True(dropIndex.Concurrently);
        Assert.Equal(DropCascadeMode.Restrict, dropIndex.CascadeMode);

        DropObjectStatement dropTrigger = _dropParser.Parse("DROP TRIGGER IF EXISTS trg_audit ON sales.orders;");
        Assert.Equal(DropObjectKind.Trigger, dropTrigger.Kind);
        Assert.Equal("sales", dropTrigger.OnTableSchema);
        Assert.Equal("orders", dropTrigger.OnTableName);

        DropObjectStatement dropFunc = _dropParser.Parse("DROP FUNCTION IF EXISTS calc_tax(INT, DECIMAL(10, 2));");
        Assert.Equal(DropObjectKind.Function, dropFunc.Kind);
        Assert.Equal("(INT, DECIMAL(10, 2))", dropFunc.Targets[0].Signature);

        DropObjectStatement dropMatView = _dropParser.Parse("DROP MATERIALIZED VIEW mv_daily_totals;");
        Assert.Equal(DropObjectKind.MaterializedView, dropMatView.Kind);
    }

    [Fact]
    public void DropObject_EnforcesSemanticRestrictions()
    {
        Assert.Throws<FormatException>(() => _dropParser.Parse("DROP TABLE CONCURRENTLY users;"));
        Assert.Throws<FormatException>(() => _dropParser.Parse("DROP TRIGGER trg_a, trg_b ON users;"));
        Assert.Throws<FormatException>(() => _dropParser.Parse("DROP TABLE users ON other_table;"));
        Assert.Throws<FormatException>(() => _dropParser.Parse("DROP VIEW v1(INT);"));
        Assert.Throws<FormatException>(() => _dropParser.Parse("DROP WIDGET w1;"));
    }

    [Fact]
    public void CreateView_ParsesStandardAndMaterializedViewsWithOptions()
    {
        const string standardSql =
            "CREATE OR REPLACE TEMP VIEW IF NOT EXISTS reporting.active_users (id, email) AS " +
            "SELECT id, email FROM users WHERE active = TRUE WITH LOCAL CHECK OPTION;";

        CreateViewStatement view = _viewParser.Parse(standardSql);
        Assert.True(view.OrReplace);
        Assert.True(view.IsTemporary);
        Assert.True(view.IfNotExists);
        Assert.False(view.IsMaterialized);
        Assert.Equal("reporting", view.SchemaName);
        Assert.Equal("active_users", view.ViewName);
        Assert.Equal(new[] { "id", "email" }, view.ColumnNames);
        Assert.Equal("SELECT id, email FROM users WHERE active = TRUE", view.QuerySql);
        Assert.Equal(ViewCheckOption.Local, view.CheckOption);

        const string matSql =
            "CREATE MATERIALIZED VIEW mv_sales WITH (fillfactor = 80) AS " +
            "SELECT region, SUM(amount) FROM sales GROUP BY region WITH NO DATA;";

        CreateViewStatement matView = _viewParser.Parse(matSql);
        Assert.True(matView.IsMaterialized);
        Assert.True(matView.WithNoData);
        Assert.Equal("80", matView.StorageOptions["fillfactor"]);
        Assert.Equal("SELECT region, SUM(amount) FROM sales GROUP BY region", matView.QuerySql);
    }

    [Fact]
    public void CreateView_RejectsInvalidCombinations()
    {
        Assert.Throws<ArgumentException>(() => _viewParser.Parse(" "));
        Assert.Throws<FormatException>(() => _viewParser.Parse("CREATE OR REPLACE MATERIALIZED VIEW mv AS SELECT 1;"));
        Assert.Throws<FormatException>(() => _viewParser.Parse("CREATE MATERIALIZED VIEW mv AS SELECT 1 WITH CHECK OPTION;"));
        Assert.Throws<FormatException>(() => _viewParser.Parse("CREATE VIEW v AS SELECT 1 WITH NO DATA;"));
        Assert.Throws<FormatException>(() => _viewParser.Parse("CREATE VIEW v (a, A) AS SELECT 1, 2;"));
        Assert.Throws<FormatException>(() => _viewParser.Parse("CREATE VIEW v AS DELETE FROM users;"));
    }

    [Fact]
    public void CreateTrigger_ParsesMultiEventExecuteAndNestedBeginEndBodies()
    {
        const string execSql =
            "CREATE OR REPLACE TRIGGER trg_orders_audit " +
            "AFTER INSERT OR UPDATE OF status, total ON sales.orders " +
            "FOR EACH ROW WHEN (NEW.total > 100) " +
            "EXECUTE FUNCTION sales.write_audit();";

        CreateTriggerStatement execStmt = _triggerParser.Parse(execSql);
        Assert.True(execStmt.OrReplace);
        Assert.Equal("trg_orders_audit", execStmt.TriggerName);
        Assert.Equal(TriggerTimingKind.After, execStmt.Timing);
        Assert.Equal(2, execStmt.Events.Count);
        Assert.Equal(TriggerEventKind.Insert, execStmt.Events[0].Event);
        Assert.Equal(TriggerEventKind.Update, execStmt.Events[1].Event);
        Assert.Equal(new[] { "status", "total" }, execStmt.Events[1].UpdateColumns);
        Assert.Equal("sales", execStmt.TableSchema);
        Assert.Equal("orders", execStmt.TableName);
        Assert.Equal(TriggerForEachKind.Row, execStmt.ForEach);
        Assert.Equal("NEW.total > 100", execStmt.WhenPredicate);
        Assert.Equal("EXECUTE FUNCTION sales.write_audit()", execStmt.BodySql);

        const string beginEndSql =
            "CREATE TRIGGER trg_nested BEFORE DELETE ON users FOR EACH ROW " +
            "BEGIN BEGIN INSERT INTO audit_log VALUES (1); END END;";

        CreateTriggerStatement blockStmt = _triggerParser.Parse(beginEndSql);
        Assert.Equal(TriggerTimingKind.Before, blockStmt.Timing);
        Assert.StartsWith("BEGIN", blockStmt.BodySql, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("END", blockStmt.BodySql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateTrigger_RejectsDuplicateEventsAndMalformedBodies()
    {
        Assert.Throws<ArgumentException>(() => _triggerParser.Parse(""));
        Assert.Throws<FormatException>(() => _triggerParser.Parse("CREATE TRIGGER t BEFORE INSERT OR INSERT ON a EXECUTE FUNCTION f();"));
        Assert.Throws<FormatException>(() => _triggerParser.Parse("CREATE TRIGGER t BEFORE INSERT ON a WHEN () EXECUTE FUNCTION f();"));
        Assert.Throws<FormatException>(() => _triggerParser.Parse("CREATE TRIGGER t AFTER DELETE ON a BEGIN INSERT INTO x VALUES (1);"));
    }
}
