using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Programmability.Procedures;
using Xunit;

namespace Strata.Core.Tests.Programmability.Procedures;

public sealed class StoredProcTests
{
    [Fact]
    public void ProceduralAstBlock_CountsFlattensAndValidates()
    {
        var block = new ProceduralAstBlock(new ProceduralStatement[]
        {
            new DeclareStatement("counter", "INT", 0, LineNumber: 1),
            new WhileStatement(
                vars => Convert.ToInt32(vars["counter"]) < 3,
                new ProceduralAstBlock(new ProceduralStatement[]
                {
                    new AssignStatement("counter", vars => Convert.ToInt32(vars["counter"]) + 1, LineNumber: 3),
                    new ContinueStatement(LineNumber: 4)
                }),
                MaxIterations: 10,
                LineNumber: 2),
            new ReturnStatement(vars => vars["counter"], LineNumber: 5)
        }, label: "main");

        Assert.Equal("main", block.Label);
        Assert.Equal(5, block.CountNodes());
        Assert.True(block.ContainsNodeKind(ProceduralNodeKind.Continue));
        Assert.False(block.ContainsNodeKind(ProceduralNodeKind.Raise));
        Assert.NotNull(block.FindFirst(s => s.Kind == ProceduralNodeKind.While));
        Assert.Empty(block.Validate());
    }

    [Fact]
    public void ProceduralAstBlock_ReportsValidationErrors()
    {
        var invalid = new ProceduralAstBlock(new ProceduralStatement[]
        {
            new DeclareStatement("x", "INT", 1, LineNumber: 1),
            new DeclareStatement("x", "INT", 2, LineNumber: 2),
            new BreakStatement(LineNumber: 3),
            new ContinueStatement(LineNumber: 4),
            new RaiseStatement(0, "bad", "45000", 30, LineNumber: 5)
        });

        IReadOnlyList<string> errors = invalid.Validate();
        Assert.True(errors.Count >= 5);
        Assert.Throws<InvalidOperationException>(() => invalid.EnsureValid());
    }

    [Fact]
    public void ExceptionRaiseHandler_InformationalAndErrorPaths()
    {
        var handler = new ExceptionRaiseHandler();
        handler.Raise(1001, "informational notice", "01000", severity: 5, lineNumber: 2, procedureName: "dbo.p1");
        Assert.Empty(handler.GetUnhandledErrors());
        Assert.Equal(1, handler.HistoryCount);

        SqlProceduralException ex = Assert.Throws<SqlProceduralException>(() =>
            handler.Raise(50001, "boom", "45000", severity: 16, lineNumber: 9, procedureName: "dbo.p1"));

        Assert.Equal(50001, ex.ErrorCode);
        Assert.True(ex.IsRecoverable);
        Assert.Single(handler.GetUnhandledErrors());

        var scope = new Dictionary<string, object?>();
        handler.EnterCatchScope("dbo.p1", "errText");
        handler.HandleException(ex, scope);
        Assert.Equal("boom", scope["errText"]);
        Assert.Equal(50001, scope["ERROR_NUMBER"]);
        Assert.Empty(handler.GetUnhandledErrors());
        Assert.Throws<SqlProceduralException>(() => handler.Rethrow());
        handler.ExitCatchScope();

        handler.ClearHistory();
        Assert.Equal(0, handler.HistoryCount);
    }

    [Fact]
    public void ExceptionRaiseHandler_ValidatesArguments()
    {
        var handler = new ExceptionRaiseHandler();
        Assert.Throws<ArgumentOutOfRangeException>(() => handler.Raise(0, "msg"));
        Assert.Throws<ArgumentException>(() => handler.Raise(10, " "));
        Assert.Throws<ArgumentException>(() => handler.Raise(10, "msg", "bad"));
        Assert.Throws<ArgumentOutOfRangeException>(() => handler.Raise(10, "msg", "45000", 26));
        Assert.Throws<InvalidOperationException>(() => handler.ExitCatchScope());
    }

    [Fact]
    public void CursorFetchIterator_ForwardOnlyAndBatch()
    {
        var cursor = new CursorFetchIterator("c_fwd", CursorScrollMode.ForwardOnly, new[] { "id", "name" });
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["id"] = 1, ["name"] = "alpha" },
            new Dictionary<string, object?> { ["id"] = 2, ["name"] = "beta" },
            new Dictionary<string, object?> { ["id"] = 3, ["name"] = "gamma" }
        };

        cursor.Open(rows);
        IReadOnlyList<CursorRow> batch = cursor.FetchBatch(2);
        Assert.Equal(2, batch.Count);
        Assert.Equal(0, cursor.FetchStatus);
        Assert.Equal("beta", cursor.ReadColumn("name"));

        Assert.Throws<InvalidOperationException>(() => cursor.Fetch(CursorFetchDirection.Prior));
        CursorRow? third = cursor.Fetch(CursorFetchDirection.Next);
        Assert.NotNull(third);
        Assert.Equal(3, third!.Values["id"]);

        Assert.Null(cursor.Fetch(CursorFetchDirection.Next));
        Assert.Equal(-1, cursor.FetchStatus);

        cursor.Reset();
        Assert.NotNull(cursor.Fetch());
        var vars = new Dictionary<string, object?>();
        cursor.MapCurrentRow(vars, new[] { "v_id", "v_name" });
        Assert.Equal(1, vars["v_id"]);
        Assert.Equal("alpha", vars["v_name"]);

        cursor.Close();
        cursor.Deallocate();
        Assert.Throws<InvalidOperationException>(() => cursor.Open(rows));
    }

    [Fact]
    public void CursorFetchIterator_ScrollableNavigation()
    {
        var cursor = new CursorFetchIterator("c_scr", CursorScrollMode.Scrollable, new[] { "k" });
        var rows = Enumerable.Range(10, 4)
            .Select(v => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["k"] = v })
            .ToList();

        cursor.Open(rows);
        Assert.Equal(13, cursor.Fetch(CursorFetchDirection.Last)?.Values["k"]);
        Assert.Equal(12, cursor.Fetch(CursorFetchDirection.Prior)?.Values["k"]);
        Assert.Equal(11, cursor.Fetch(CursorFetchDirection.Absolute, 2)?.Values["k"]);
        Assert.Equal(13, cursor.Fetch(CursorFetchDirection.Relative, 2)?.Values["k"]);
        Assert.Equal(10, cursor.Fetch(CursorFetchDirection.First)?.Values["k"]);
        Assert.Null(cursor.Fetch(CursorFetchDirection.Absolute, 99));
        cursor.Close();
    }

    [Fact]
    public void ProcedureSignatureCatalog_RegisterBindAndErrors()
    {
        var catalog = new ProcedureSignatureCatalog();
        var signature = new ProcedureSignature(
            "sales",
            "apply_discount",
            new[]
            {
                new ProcedureParameter("price", "DECIMAL", ParameterDirectionMode.In, IsNullable: false),
                new ProcedureParameter("rate", "DECIMAL", ParameterDirectionMode.In, HasDefault: true, DefaultValue: 0.1m),
                new ProcedureParameter("finalPrice", "DECIMAL", ParameterDirectionMode.Out)
            });

        catalog.Register(signature);
        Assert.True(catalog.Exists("sales.apply_discount"));
        Assert.Throws<InvalidOperationException>(() => catalog.Register(signature));
        Assert.Single(catalog.ListBySchema("sales"));

        Dictionary<string, object?> bound = catalog.BindArguments(
            signature,
            namedArguments: new Dictionary<string, object?> { ["price"] = 100m });
        Assert.Equal(100m, bound["price"]);
        Assert.Equal(0.1m, bound["rate"]);
        Assert.Null(bound["finalPrice"]);

        Assert.Throws<ArgumentException>(() => catalog.BindArguments(signature));
        Assert.Throws<ArgumentException>(() =>
            catalog.BindArguments(signature, new Dictionary<string, object?> { ["price"] = null }));
        Assert.Throws<ArgumentException>(() =>
            catalog.BindArguments(signature, new Dictionary<string, object?> { ["price"] = 1m, ["unknown"] = 2m }));
        Assert.True(catalog.Unregister("sales.apply_discount"));
    }

    [Fact]
    public void ControlFlowInterpreter_LoopsTryCatchAndSignatureInvoke()
    {
        var catalog = new ProcedureSignatureCatalog();
        catalog.Register(new ProcedureSignature(
            "dbo",
            "sum_to_limit",
            new[]
            {
                new ProcedureParameter("limit", "INT", ParameterDirectionMode.In),
                new ProcedureParameter("total", "INT", ParameterDirectionMode.Out)
            }));

        var body = new ProceduralAstBlock(new ProceduralStatement[]
        {
            new DeclareStatement("i", "INT", 0),
            new AssignStatement("total", _ => 0),
            new WhileStatement(
                vars => Convert.ToInt32(vars["i"]) < 10,
                new ProceduralAstBlock(new ProceduralStatement[]
                {
                    new AssignStatement("i", vars => Convert.ToInt32(vars["i"]) + 1),
                    new IfStatement(
                        vars => Convert.ToInt32(vars["i"]) > Convert.ToInt32(vars["limit"]),
                        new ProceduralAstBlock(new ProceduralStatement[] { new BreakStatement() })),
                    new AssignStatement("total", vars => Convert.ToInt32(vars["total"]) + Convert.ToInt32(vars["i"]))
                })),
            new TryCatchStatement(
                new ProceduralAstBlock(new ProceduralStatement[]
                {
                    new RaiseStatement(51000, "soft failure", "45000", 16)
                }),
                new ProceduralAstBlock(new ProceduralStatement[]
                {
                    new AssignStatement("total", vars => Convert.ToInt32(vars["total"]) + (vars["err"] is string ? 1 : 0))
                }),
                ErrorVariableName: "err"),
            new ReturnStatement(vars => vars["total"])
        });

        var interpreter = new ControlFlowInterpreter();
        ProcedureInvocationResult result = interpreter.InvokeWithSignature(
            catalog,
            "sum_to_limit",
            body,
            positionalArguments: new object?[] { 4 });

        Assert.Equal(ExecutionStatus.Returned, result.Execution.Status);
        Assert.Equal(11, result.Execution.ReturnValue);
        Assert.Equal(11, result.OutputParameters["total"]);
        Assert.Empty(interpreter.ExceptionHandler.GetUnhandledErrors());
    }
}
