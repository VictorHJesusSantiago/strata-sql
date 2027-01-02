using System;
using System.Collections.Generic;
using System.Threading;
using Strata.Core.Programmability.Udf;
using Xunit;

namespace Strata.Core.Tests.Programmability.Udf;

public sealed class UserDefinedTests
{
    [Fact]
    public void Catalog_RegistersResolvesOverloadsAndOptionalDefaults()
    {
        var catalog = new UserScalarFunctionCatalog();
        catalog.Register(new UdfDefinition(
            Schema: "math",
            Name: "scale",
            Parameters: new[]
            {
                new UdfParameterSpec("value", UdfValueType.Integer),
                new UdfParameterSpec("factor", UdfValueType.Integer, IsOptional: true, DefaultValue: 10)
            },
            ReturnType: UdfValueType.Integer,
            Determinism: UdfDeterminism.Deterministic,
            ReturnsNullOnNullInput: true,
            Implementation: args => Convert.ToInt64(args[0]) * Convert.ToInt64(args[1])));

        catalog.Register(new UdfDefinition(
            Schema: "MATH",
            Name: "SCALE",
            Parameters: new[]
            {
                new UdfParameterSpec("value", UdfValueType.Floating),
                new UdfParameterSpec("factor", UdfValueType.Floating)
            },
            ReturnType: UdfValueType.Floating,
            Determinism: UdfDeterminism.Deterministic,
            ReturnsNullOnNullInput: true,
            Implementation: args => Convert.ToDouble(args[0]) * Convert.ToDouble(args[1])));

        Assert.Equal(2, catalog.Count);
        Assert.Equal(2, catalog.GetSignatureCount("math", "scale"));
        Assert.Equal(50L, catalog.Invoke("math", "scale", new object?[] { 5 }));
        Assert.Equal(15L, catalog.Invoke("math", "scale", new object?[] { 5, 3 }));
        Assert.Equal(7.5, catalog.Invoke("math", "scale", new object?[] { 2.5, 3.0 }));
        Assert.Null(catalog.Invoke("math", "scale", new object?[] { null, 3 }));
    }

    [Fact]
    public void Catalog_RejectsDuplicatesBadParamsAndIncompatibleReturns()
    {
        var catalog = new UserScalarFunctionCatalog();
        var definition = new UdfDefinition(
            Schema: "app",
            Name: "echo",
            Parameters: new[] { new UdfParameterSpec("x", UdfValueType.Text) },
            ReturnType: UdfValueType.Text,
            Determinism: UdfDeterminism.Deterministic,
            ReturnsNullOnNullInput: false,
            Implementation: args => args[0]);

        catalog.Register(definition);
        Assert.Throws<InvalidOperationException>(() => catalog.Register(definition));

        catalog.Register(definition with { Implementation = args => 42 }, replace: true);
        Assert.Throws<InvalidOperationException>(() => catalog.Invoke("app", "echo", new object?[] { "hi" }));

        Assert.Throws<ArgumentException>(() => catalog.Register(new UdfDefinition(
            "app",
            "bad_order",
            new[]
            {
                new UdfParameterSpec("a", UdfValueType.Integer, IsOptional: true, DefaultValue: 1),
                new UdfParameterSpec("b", UdfValueType.Integer)
            },
            UdfValueType.Integer,
            UdfDeterminism.Deterministic,
            true,
            args => args[0])));

        Assert.True(catalog.Unregister("app", "echo", 1));
        Assert.Equal(0, catalog.Count);
        Assert.False(catalog.Unregister("app", "missing"));
    }

    [Fact]
    public void LambdaBinder_SupportsClosuresConstantFoldingAndSqlNullLogic()
    {
        var binder = new LambdaExpressionBinder();
        var outerScope = new Dictionary<string, object?> { ["bias"] = 5 };

        LambdaExpr body = new BinaryExpr(
            LambdaOperator.Add,
            new BinaryExpr(LambdaOperator.Multiply, new ParamExpr("x"), new BinaryExpr(LambdaOperator.Add, new LiteralExpr(1), new LiteralExpr(2))),
            new ParamExpr("bias"));

        BoundLambda bound = binder.Bind(new[] { "x" }, body, outerScope);
        Assert.Contains("x", bound.ReferencedParameters);
        Assert.Contains("bias", bound.ReferencedParameters);
        Assert.Equal(17.0, bound.Evaluator(new Dictionary<string, object?> { ["x"] = 4 }));

        LambdaExpr logicExpr = new BinaryExpr(
            LambdaOperator.And,
            new LiteralExpr(false),
            new ParamExpr("flag"));
        BoundLambda logic = binder.Bind(new[] { "flag" }, logicExpr);
        Assert.Equal(false, logic.Evaluator(new Dictionary<string, object?> { ["flag"] = null }));

        LambdaExpr coalesceExpr = new BinaryExpr(
            LambdaOperator.Coalesce,
            new ParamExpr("name"),
            new LiteralExpr("unknown"));
        BoundLambda coalesce = binder.Bind(new[] { "name" }, coalesceExpr);
        Assert.Equal("unknown", coalesce.Evaluator(new Dictionary<string, object?> { ["name"] = null }));
        Assert.Equal("alice", coalesce.Evaluator(new Dictionary<string, object?> { ["name"] = "alice" }));
    }

    [Fact]
    public void LambdaBinder_ReportsUnboundIdentifiersAndDivisionByZero()
    {
        var binder = new LambdaExpressionBinder();
        Assert.Throws<InvalidOperationException>(() =>
            binder.Bind(new[] { "x" }, new BinaryExpr(LambdaOperator.Add, new ParamExpr("x"), new ParamExpr("missing"))));

        BoundLambda div = binder.Bind(
            new[] { "d" },
            new BinaryExpr(LambdaOperator.Divide, new LiteralExpr(10), new ParamExpr("d")));

        Assert.Throws<DivideByZeroException>(() =>
            div.Evaluator(new Dictionary<string, object?> { ["d"] = 0 }));

        Assert.Throws<ArgumentException>(() =>
            div.Evaluator(new Dictionary<string, object?>()));
    }

    [Fact]
    public void Memoizer_CachesDeterministicResultsHandlesTtlLruAndInvalidation()
    {
        DateTimeOffset now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var memoizer = new DeterministicResultMemoizer(maxEntries: 2, defaultTtl: TimeSpan.FromMinutes(5), clock: () => now);
        int computeCount = 0;

        object? first = memoizer.GetOrAdd("f", new object?[] { 1 }, true, () => ++computeCount);
        object? second = memoizer.GetOrAdd("f", new object?[] { 1 }, true, () => ++computeCount);
        Assert.Equal(1, first);
        Assert.Equal(1, second);
        Assert.Equal(1, computeCount);

        object? typeDistinct = memoizer.GetOrAdd("f", new object?[] { "1" }, true, () => ++computeCount);
        Assert.Equal(2, typeDistinct);

        object? nonDet = memoizer.GetOrAdd("rand", Array.Empty<object?>(), false, () => ++computeCount);
        Assert.Equal(3, nonDet);

        memoizer.GetOrAdd("f", new object?[] { 1 }, true, () => ++computeCount);
        memoizer.GetOrAdd("g", new object?[] { 2 }, true, () => ++computeCount);
        Assert.False(memoizer.TryGet("f", new object?[] { "1" }, out _));
        Assert.True(memoizer.TryGet("f", new object?[] { 1 }, out _));

        now = now.AddMinutes(6);
        Assert.False(memoizer.TryGet("f", new object?[] { 1 }, out _));

        memoizer.GetOrAdd("h", new object?[] { 9 }, true, () => 99);
        Assert.Equal(1, memoizer.InvalidateFunction("H"));
        Assert.Equal(1, memoizer.Count);

        MemoizerStats stats = memoizer.GetStats();
        Assert.True(stats.Hits >= 2);
        Assert.True(stats.Evictions >= 1);
        Assert.True(stats.Expirations >= 1);
    }

    [Fact]
    public void SandboxCap_EnforcesDepthStepsMemoryTimeoutAndCancellation()
    {
        DateTimeOffset now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var policy = new UdfQuotaPolicy(MaxCallDepth: 2, MaxSteps: 5, MaxMemoryBytes: 1024, MaxDuration: TimeSpan.FromSeconds(10));
        var cap = new UdfSandboxResourceCap(policy, clock: () => now);

        int value = cap.ExecuteWithGuard("outer", outer =>
        {
            return outer.ExecuteWithGuard("inner", inner =>
            {
                inner.ConsumeSteps(2);
                Assert.Throws<UdfQuotaExceededException>(() => inner.EnterFrame("too_deep"));
                return 42;
            }, estimatedMemoryBytes: 256);
        }, estimatedMemoryBytes: 256);

        Assert.Equal(42, value);
        UdfExecutionSnapshot snap = cap.GetSnapshot();
        Assert.Equal(0, snap.CurrentDepth);
        Assert.Equal(2, snap.PeakDepth);
        Assert.Equal(512, snap.PeakMemoryBytes);
        Assert.Equal(0, snap.MemoryBytesUsed);

        Assert.Throws<UdfQuotaExceededException>(() => cap.AllocateMemory(2048));
        Assert.Throws<UdfQuotaExceededException>(() => cap.ConsumeSteps(10));

        now = now.AddSeconds(11);
        Assert.False(cap.TryCheckHealth(out QuotaViolationKind kind, out _));
        Assert.Equal(QuotaViolationKind.TimeoutExceeded, kind);

        cap.Reset();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledCap = new UdfSandboxResourceCap(policy, cts.Token);
        UdfQuotaExceededException ex = Assert.Throws<UdfQuotaExceededException>(() => cancelledCap.CheckHealth());
        Assert.Equal(QuotaViolationKind.Cancelled, ex.Kind);
    }

    [Fact]
    public void AggregateReducer_ComputesFullPartitionedGroupedAndSlidingWindows()
    {
        AggregateStateReducer<NumericSummaryState, NumericSummaryResult> reducer = AggregateStateReducer.CreateNumericSummary();
        Assert.True(reducer.SupportsRetraction);

        NumericSummaryResult full = reducer.ReduceAll(new object?[] { 2, null, 4, 6, 8 });
        Assert.Equal(4, full.Count);
        Assert.Equal(5.0, full.Mean, precision: 6);
        Assert.Equal(5.0, full.Variance, precision: 6);
        Assert.Equal(2.0, full.Min);
        Assert.Equal(8.0, full.Max);

        NumericSummaryResult partitioned = reducer.ReducePartitioned(new IEnumerable<object?>[]
        {
            new object?[] { 2, 4 },
            Array.Empty<object?>(),
            new object?[] { 6, null, 8 }
        });
        Assert.Equal(full.Count, partitioned.Count);
        Assert.Equal(full.Mean, partitioned.Mean, precision: 6);

        var rows = new[]
        {
            new KeyValuePair<string, object?>("a", 10),
            new KeyValuePair<string, object?>("b", 5),
            new KeyValuePair<string, object?>("a", 20)
        };
        IReadOnlyDictionary<string, NumericSummaryResult> grouped = reducer.ReduceByGroup(rows);
        Assert.Equal(15.0, grouped["a"].Mean, precision: 6);
        Assert.Equal(5.0, grouped["b"].Mean, precision: 6);

        IReadOnlyList<NumericSummaryResult> window = reducer.ComputeSlidingWindow(new object?[] { 10, 20, 30, 40 }, windowSize: 2);
        Assert.Equal(4, window.Count);
        Assert.Equal(10.0, window[0].Mean, precision: 6);
        Assert.Equal(15.0, window[1].Mean, precision: 6);
        Assert.Equal(25.0, window[2].Mean, precision: 6);
        Assert.Equal(35.0, window[3].Mean, precision: 6);
    }
}
