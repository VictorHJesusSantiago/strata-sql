using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.Catalog.SecurityDiff;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Catalog.SecurityDiff;

public sealed class CatalogSecurityDiffTests
{
    [Fact]
    public void ComputedColumnEvaluator_DeveOrdenarTopologicamenteEAvaliarExpressoes()
    {
        ComputedColumnEvaluator evaluator = new();
        TableSchema schema = new("itens_pedido", new[]
        {
            new ColumnDefinition("codigo", ColumnType.Text, IsNullable: false),
            new ColumnDefinition("preco", ColumnType.Real, IsNullable: false),
            new ColumnDefinition("qtd", ColumnType.Int, IsNullable: false),
            new ColumnDefinition("tag", ColumnType.Text, IsNullable: true)
        }, 1);

        evaluator.RegisterComputedColumn("itens_pedido", new ComputedColumnSpec(
            "total_liquido", ColumnType.Real, "subtotal + imposto", ComputedStorageMode.Stored, IsNullable: false));
        evaluator.RegisterComputedColumn("itens_pedido", new ComputedColumnSpec(
            "imposto", ColumnType.Real, "ROUND(subtotal * 0.15, 2)", ComputedStorageMode.Virtual));
        evaluator.RegisterComputedColumn("itens_pedido", new ComputedColumnSpec(
            "subtotal", ColumnType.Real, "preco * qtd", ComputedStorageMode.Stored));
        evaluator.RegisterComputedColumn("itens_pedido", new ComputedColumnSpec(
            "etiqueta", ColumnType.Text, "UPPER(TRIM(codigo)) || '-' || COALESCE(tag, 'PADRAO')", ComputedStorageMode.Virtual));

        IReadOnlyList<ComputedColumnSpec> order = evaluator.ResolveEvaluationOrder("itens_pedido");
        Assert.Equal(4, order.Count);
        Assert.True(
            order.ToList().FindIndex(s => s.ColumnName == "subtotal") <
            order.ToList().FindIndex(s => s.ColumnName == "imposto"));
        Assert.True(
            order.ToList().FindIndex(s => s.ColumnName == "imposto") <
            order.ToList().FindIndex(s => s.ColumnName == "total_liquido"));
        Assert.Equal(2, evaluator.GetStoredColumns("itens_pedido").Count);
        Assert.Equal(2, evaluator.GetVirtualColumns("itens_pedido").Count);

        Dictionary<string, DbValue> row = new()
        {
            ["codigo"] = DbValue.FromText("  sku07 "),
            ["preco"] = DbValue.FromReal(25.5),
            ["qtd"] = DbValue.FromInt(4),
            ["tag"] = DbValue.Null(ColumnType.Text)
        };

        IReadOnlyDictionary<string, DbValue> computed = evaluator.EvaluateRow(schema, row);
        Assert.Equal(102.0, computed["subtotal"].RealValue, 4);
        Assert.Equal(15.3, computed["imposto"].RealValue, 4);
        Assert.Equal(117.3, computed["total_liquido"].RealValue, 4);
        Assert.Equal("SKU07-PADRAO", computed["etiqueta"].TextValue);

        DbValue conditional = evaluator.EvaluateSingle(
            "IIF(qtd > 2 AND NOT FALSE, ABS(-10), LENGTH('abc'))", row);
        Assert.Equal(10L, conditional.IntValue);
    }

    [Fact]
    public void ComputedColumnEvaluator_DeveDetectarCiclosDivisaoPorZeroENullIndevido()
    {
        ComputedColumnEvaluator evaluator = new();
        evaluator.RegisterComputedColumn("calc", new ComputedColumnSpec("a", ColumnType.Int, "b + 1"));
        Assert.Throws<StrataStorageException>(() =>
            evaluator.RegisterComputedColumn("calc", new ComputedColumnSpec("b", ColumnType.Int, "a + 1")));
        Assert.Throws<StrataStorageException>(() =>
            evaluator.RegisterComputedColumn("calc", new ComputedColumnSpec("self", ColumnType.Int, "self * 2")));

        Dictionary<string, DbValue> row = new()
        {
            ["x"] = DbValue.FromInt(10),
            ["z"] = DbValue.FromInt(0),
            ["n"] = DbValue.Null(ColumnType.Int)
        };
        Assert.Throws<StrataStorageException>(() => evaluator.EvaluateSingle("x / z", row));
        Assert.Throws<StrataStorageException>(() => evaluator.EvaluateSingle("desconhecida + 1", row));

        evaluator.RegisterComputedColumn("strict_tbl", new ComputedColumnSpec(
            "obrigatoria", ColumnType.Int, "n + 5", IsNullable: false));
        TableSchema schema = new("strict_tbl", new[] { new ColumnDefinition("n", ColumnType.Int) }, 1);
        Assert.Throws<StrataStorageException>(() => evaluator.EvaluateRow(schema, row));
    }

    [Fact]
    public void CollationRegistry_DeveCompararOrdenarEValidarCompatibilidade()
    {
        CollationRegistry registry = new();
        Assert.True(registry.Count >= 6);
        Assert.True(registry.Equals("São Paulo", "sao paulo", "PT_BR_CI_AI"));
        Assert.False(registry.Equals("São Paulo", "sao paulo", "PT_BR_CS_AS"));
        Assert.True(registry.Equals("abc   ", "abc", "RTRIM"));
        Assert.False(registry.Equals("abc   ", "abc", "BINARY"));
        Assert.Equal(0, registry.Compare(null, null, "NOCASE"));
        Assert.True(registry.Compare(null, "a", "NOCASE") < 0);

        byte[] keyA = registry.ComputeSortKeyBytes("Álvaro", "PT_BR_CI_AI");
        byte[] keyB = registry.ComputeSortKeyBytes("alvaro", "PT_BR_CI_AI");
        Assert.Equal(keyA, keyB);
        Assert.Equal("sao jose", registry.NormalizeForComparison("São José  ", "PT_BR_CI_AI").TrimEnd());

        Assert.Equal("PT_BR_CS_AS", registry.ResolveCoercedCollation("PT_BR_CS_AS", "BINARY", "NOCASE"));
        Assert.Equal("NOCASE", registry.ResolveCoercedCollation(null, "NOCASE", null));
        Assert.Throws<StrataStorageException>(() =>
            registry.ResolveCoercedCollation(null, "BINARY", "PT_BR_CI_AI"));

        registry.Register(new CollationDefinition("CUSTOM_PT", "pt-BR", false, false));
        Assert.True(registry.AreCompatible("CUSTOM_PT", "PT_BR_CI_AI"));
        Assert.Throws<StrataStorageException>(() =>
            registry.Register(new CollationDefinition("CUSTOM_PT", "pt-BR", false, false)));
        Assert.Throws<StrataStorageException>(() =>
            registry.Register(new CollationDefinition("BAD_LOCALE", "xx_invalid_locale_!@#", true, true)));
    }

    [Fact]
    public void ColumnPrivilegeMatrix_DeveResolverHerancaDenyERevokeCascade()
    {
        ColumnPrivilegeMatrix matrix = new();
        matrix.Grant(ColumnPrivilegeMatrix.PublicRole, "clientes", "nome", ColumnPrivilegeFlags.Select);
        matrix.GrantRoleMembership("analista", "leitor");
        matrix.GrantRoleMembership("joao", "analista");
        matrix.Grant("leitor", "clientes", "cpf", ColumnPrivilegeFlags.Select, withGrantOption: true);

        Assert.True(matrix.HasPrivilege("joao", "clientes", "nome", ColumnPrivilegeFlags.Select));
        Assert.True(matrix.HasPrivilege("joao", "clientes", "cpf", ColumnPrivilegeFlags.Select));

        matrix.GrantDelegated("joao", "maria", "clientes", "cpf", ColumnPrivilegeFlags.Select, withGrantOption: true);
        matrix.GrantDelegated("maria", "pedro", "clientes", "cpf", ColumnPrivilegeFlags.Select);
        Assert.True(matrix.HasPrivilege("pedro", "clientes", "cpf", ColumnPrivilegeFlags.Select));

        matrix.Deny("analista", "clientes", "cpf", ColumnPrivilegeFlags.Select);
        Assert.False(matrix.HasPrivilege("joao", "clientes", "cpf", ColumnPrivilegeFlags.Select));

        Assert.Throws<StrataStorageException>(() =>
            matrix.GrantRoleMembership("leitor", "joao"));
        Assert.Throws<StrataStorageException>(() =>
            matrix.GrantDelegated("pedro", "lucas", "clientes", "cpf", ColumnPrivilegeFlags.Select));
        Assert.Throws<StrataStorageException>(() =>
            matrix.Revoke("joao", "clientes", "cpf", ColumnPrivilegeFlags.Select, cascade: false));

        matrix.Revoke("joao", "clientes", "cpf", ColumnPrivilegeFlags.Select, cascade: true);
        Assert.False(matrix.HasPrivilege("maria", "clientes", "cpf", ColumnPrivilegeFlags.Select));
        Assert.False(matrix.HasPrivilege("pedro", "clientes", "cpf", ColumnPrivilegeFlags.Select));
    }

    [Fact]
    public void TableOwnershipTracker_DeveControlarTransferenciaEncadeamentoERemocao()
    {
        TableOwnershipTracker tracker = new();
        tracker.AssignInitialOwner("public", "pedidos", CatalogObjectKind.Table, "alice");
        tracker.AssignInitialOwner("public", "v_pedidos", CatalogObjectKind.View, "alice");
        tracker.AssignInitialOwner("public", "v_resumo", CatalogObjectKind.MaterializedView, "alice");
        tracker.RegisterDependency("public", "v_pedidos", "public", "pedidos");
        tracker.RegisterDependency("public", "v_resumo", "public", "v_pedidos");

        Assert.True(tracker.HasUnbrokenOwnershipChain("public", "v_resumo", "public", "pedidos"));
        Assert.Throws<StrataStorageException>(() =>
            tracker.TransferOwnership("public", "v_pedidos", "bob", executedBy: "charlie"));

        tracker.TransferOwnership("public", "v_pedidos", "bob", executedBy: "alice");
        Assert.False(tracker.HasUnbrokenOwnershipChain("public", "v_resumo", "public", "pedidos"));
        Assert.Throws<StrataStorageException>(() =>
            tracker.RemoveObject("public", "pedidos", forceCascadeDependencies: false));

        IReadOnlyList<OwnershipTransferEvent> reassigned =
            tracker.ReassignOwnedObjects("alice", "dba_admin", executedBy: "root", isSuperuser: true);
        Assert.Equal(2, reassigned.Count);
        Assert.Equal(2, tracker.GetOwnedObjects("dba_admin").Count);
        Assert.Equal(3, tracker.GetAuditTrail().Count);

        tracker.RemoveObject("public", "pedidos", forceCascadeDependencies: true);
        Assert.Equal(0, tracker.TrackedObjectCount);
    }

    [Fact]
    public void SchemaDiffCalculator_DeveGerarDiffCompletoDeSchemaSegurancaECollation()
    {
        SchemaCatalog baseCatalog = new();
        baseCatalog.RegisterTable(new TableSchema("usuarios", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("nome", ColumnType.Text, IsNullable: false),
            new ColumnDefinition("legado", ColumnType.Text, IsNullable: true)
        }, 1));
        baseCatalog.RegisterTable(new TableSchema("temp_old", new[]
        {
            new ColumnDefinition("k", ColumnType.Int, IsPrimaryKey: true, IsNullable: false)
        }, 2));

        SchemaCatalog targetCatalog = new();
        targetCatalog.RegisterTable(new TableSchema("usuarios", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("nome", ColumnType.Text, IsNullable: false),
            new ColumnDefinition("score", ColumnType.Real, IsNullable: true)
        }, 1));
        targetCatalog.RegisterTable(new TableSchema("auditoria", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("evento", ColumnType.Text, IsNullable: false)
        }, 3));

        TableOwnershipTracker baseOwners = new();
        baseOwners.AssignInitialOwner("public", "usuarios", CatalogObjectKind.Table, "app_v1");
        TableOwnershipTracker targetOwners = new();
        targetOwners.AssignInitialOwner("public", "usuarios", CatalogObjectKind.Table, "app_v2");
        targetOwners.AssignInitialOwner("public", "auditoria", CatalogObjectKind.Table, "sec_role");

        ColumnPrivilegeMatrix basePrivs = new();
        basePrivs.Grant("analista", "usuarios", "legado", ColumnPrivilegeFlags.Select);
        ColumnPrivilegeMatrix targetPrivs = new();
        targetPrivs.Grant("analista", "usuarios", "nome", ColumnPrivilegeFlags.Select | ColumnPrivilegeFlags.Update);

        ComputedColumnEvaluator targetComputed = new();
        targetComputed.RegisterComputedColumn("usuarios", new ComputedColumnSpec(
            "score", ColumnType.Real, "id * 1.5", ComputedStorageMode.Stored));

        CatalogSnapshotDescriptor baseline = new(
            baseCatalog,
            new Dictionary<string, string> { ["usuarios.nome"] = "BINARY" },
            baseOwners,
            basePrivs);
        CatalogSnapshotDescriptor target = new(
            targetCatalog,
            new Dictionary<string, string> { ["usuarios.nome"] = "PT_BR_CI_AI" },
            targetOwners,
            targetPrivs,
            targetComputed);

        SchemaDiffCalculator calculator = new();
        SchemaDiffResult diff = calculator.ComputeDiff(baseline, target);

        Assert.True(diff.HasBreakingChanges);
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.TableAdded && o.TargetObject == "auditoria");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.TableDropped && o.TargetObject == "temp_old");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.ColumnDropped && o.TargetObject == "usuarios.legado");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.ColumnAdded && o.TargetObject == "usuarios.score");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.CollationChanged && o.TargetObject == "usuarios.nome");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.OwnershipChanged && o.TargetObject == "usuarios");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.PrivilegeGranted && o.TargetObject == "usuarios.nome");
        Assert.Contains(diff.Operations, o => o.Kind == DiffChangeKind.PrivilegeRevoked && o.TargetObject == "usuarios.legado");

        string script = diff.FormatMigrationScript();
        Assert.Contains("CREATE TABLE auditoria", script);
        Assert.Contains("DROP TABLE temp_old;", script);
        Assert.Contains("OWNER TO app_v2;", script);

        SchemaDiffResult identical = calculator.ComputeDiff(target, target);
        Assert.False(identical.HasBreakingChanges);
        Assert.Empty(identical.Operations);
    }
}
