using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Engine;
using Strata.Core.Functions.Window;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Functions.Window;

public sealed class WindowFunctionsTests
{
    [Fact]
    public void ScalarFunctionRegistry_ShouldEvaluateBuiltInsAliasesOptionalDefaultsAndErrorPaths()
    {
        ScalarFunctionRegistry registry = new();
        Assert.True(registry.FunctionCount >= 18);
        Assert.True(registry.AliasCount >= 5);
        Assert.True(registry.Contains("SUBSTR"));
        Assert.Equal("SUBSTRING", registry.ResolveName("substr"));
        Assert.NotEmpty(registry.GetByCategory(ScalarFunctionCategory.Math));
        Assert.Contains("COALESCE", registry.ListFunctionNames());

        Assert.Equal(42L, registry.Invoke("ABS", DbValue.FromInt(-42)).IntValue);
        Assert.Equal(3.5, registry.Invoke("ABS", DbValue.FromReal(-3.5)).RealValue, 6);
        Assert.True(registry.Invoke("ABS", DbValue.Null(ColumnType.Real)).IsNull);
        Assert.Equal(-1L, registry.Invoke("SIGN", DbValue.FromInt(-99)).IntValue);
        Assert.Equal(3.0, registry.Invoke("ROUND", DbValue.FromReal(3.49)).RealValue, 6);
        Assert.Equal(3.13, registry.Invoke("ROUND", DbValue.FromReal(3.125), DbValue.FromInt(2)).RealValue, 6);
        Assert.Equal(5.0, registry.Invoke("CEILING", DbValue.FromReal(4.1)).RealValue, 6);
        Assert.Equal(4.0, registry.Invoke("FLOOR", DbValue.FromReal(4.9)).RealValue, 6);
        Assert.Equal(8.0, registry.Invoke("POW", DbValue.FromInt(2), DbValue.FromInt(3)).RealValue, 6);
        Assert.Equal(2L, registry.Invoke("MOD", DbValue.FromInt(17), DbValue.FromInt(5)).IntValue);

        Assert.Equal(5L, registry.Invoke("CHAR_LENGTH", DbValue.FromText("hello")).IntValue);
        Assert.Equal("STRATA", registry.Invoke("UPPER", DbValue.FromText("strata")).TextValue);
        Assert.Equal("strata", registry.Invoke("LOWER", DbValue.FromText("STRATA")).TextValue);
        Assert.Equal("abc", registry.Invoke("TRIM", DbValue.FromText("  abc  ")).TextValue);
        Assert.Equal("bcd", registry.Invoke("SUBSTR", DbValue.FromText("abcdef"), DbValue.FromInt(2), DbValue.FromInt(3)).TextValue);
        Assert.Equal("cdef", registry.Invoke("SUBSTRING", DbValue.FromText("abcdef"), DbValue.FromInt(3)).TextValue);
        Assert.True(registry.Invoke("SUBSTRING", DbValue.FromText("abcdef"), DbValue.FromInt(2), DbValue.Null(ColumnType.Int)).IsNull);
        Assert.Equal("a-c", registry.Invoke("REPLACE", DbValue.FromText("a_c"), DbValue.FromText("_"), DbValue.FromText("-")).TextValue);
        Assert.Equal("id=7:TRUE", registry.Invoke("CONCAT", DbValue.FromText("id="), DbValue.FromInt(7), DbValue.Null(ColumnType.Text), DbValue.FromText(":"), DbValue.FromBool(true)).TextValue);

        Assert.Equal(99L, registry.Invoke("NVL", DbValue.Null(ColumnType.Int), DbValue.Null(ColumnType.Int), DbValue.FromInt(99)).IntValue);
        Assert.True(registry.Invoke("NULLIF", DbValue.FromInt(5), DbValue.FromInt(5)).IsNull);
        Assert.Equal(5L, registry.Invoke("NULLIF", DbValue.FromInt(5), DbValue.FromInt(6)).IntValue);
        Assert.Equal(30L, registry.Invoke("GREATEST", DbValue.Null(ColumnType.Int), DbValue.FromInt(10), DbValue.FromInt(30), DbValue.FromInt(20)).IntValue);
        Assert.Equal(10L, registry.Invoke("LEAST", DbValue.Null(ColumnType.Int), DbValue.FromInt(10), DbValue.FromInt(30)).IntValue);
        Assert.Equal("yes", registry.Invoke("IIF", DbValue.FromBool(true), DbValue.FromText("yes"), DbValue.FromText("no")).TextValue);
        Assert.Equal("no", registry.Invoke("IIF", DbValue.Null(ColumnType.Bool), DbValue.FromText("yes"), DbValue.FromText("no")).TextValue);

        ScalarFunctionSignature customSig = new("DOUBLE_IT", [new("x", SqlTypeKind.Int64)], SqlTypeKind.Int64);
        registry.Register(customSig, args => DbValue.FromInt(args[0].IntValue * 2));
        Assert.Equal(16L, registry.Invoke("DOUBLE_IT", DbValue.FromInt(8)).IntValue);
        Assert.Throws<StrataStorageException>(() => registry.Register(customSig, args => args[0], replaceExisting: false));
        registry.Register(customSig, args => DbValue.FromInt(args[0].IntValue * 3), replaceExisting: true);
        Assert.Equal(24L, registry.Invoke("DOUBLE_IT", DbValue.FromInt(8)).IntValue);
        registry.RegisterAlias("TRIPLE_IT", "DOUBLE_IT");
        Assert.True(registry.Unregister("DOUBLE_IT"));
        Assert.False(registry.Contains("TRIPLE_IT"));

        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("ABS", DbValue.FromInt(long.MinValue)); });
        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("MOD", DbValue.FromInt(10), DbValue.FromInt(0)); });
        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("ROUND", DbValue.FromReal(1.23), DbValue.FromInt(20)); });
        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("POWER", DbValue.FromInt(-2), DbValue.FromReal(0.5)); });
        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("SUBSTRING", DbValue.FromText("abc"), DbValue.FromInt(1), DbValue.FromInt(-1)); });
        Assert.Throws<StrataStorageException>(() => { _ = registry.Invoke("UNKNOWN_FN", DbValue.FromInt(1)); });
        Assert.Throws<StrataStorageException>(() => registry.RegisterAlias("SELF_LOOP", "SELF_LOOP"));
        Assert.Throws<StrataStorageException>(() => registry.Register(
            new("BAD_SIG", [new("opt", SqlTypeKind.Int64, IsOptional: true), new("req", SqlTypeKind.Int64)], SqlTypeKind.Int64),
            args => args[0]));
    }

    [Fact]
    public void FunctionOverloadResolver_ShouldRankExactImplicitVariadicOptionalAndDetectAmbiguity()
    {
        FunctionOverloadResolver resolver = new();

        ScalarFunctionSignature sigInt64 = new("SCALE", [new("v", SqlTypeKind.Int64)], SqlTypeKind.Int64);
        ScalarFunctionSignature sigFloat64 = new("SCALE", [new("v", SqlTypeKind.Float64)], SqlTypeKind.Float64);
        ScalarFunctionSignature sigVarFloat = new("SCALE", [new("v", SqlTypeKind.Float64, IsVariadic: true)], SqlTypeKind.Float64);
        ScalarFunctionSignature sigOptInt = new("SCALE", [new("v", SqlTypeKind.Int64), new("factor", SqlTypeKind.Int64, IsOptional: true)], SqlTypeKind.Int64);

        OverloadResolutionResult exactInt = resolver.Resolve("SCALE", [sigInt64, sigFloat64, sigVarFloat, sigOptInt], [SqlTypeKind.Int64]);
        Assert.Same(sigInt64, exactInt.SelectedSignature);
        Assert.Equal(OverloadMatchKind.Exact, exactInt.MatchKind);

        OverloadResolutionResult promotedInt32 = resolver.Resolve("SCALE", [sigInt64, sigFloat64], [SqlTypeKind.Int32]);
        Assert.Same(sigInt64, promotedInt32.SelectedSignature);
        Assert.Equal(OverloadMatchKind.ImplicitCoercion, promotedInt32.MatchKind);
        Assert.Equal(1, promotedInt32.TotalCost);

        OverloadResolutionResult variadicMatch = resolver.Resolve("SCALE", [sigInt64, sigVarFloat], [SqlTypeKind.Int32, SqlTypeKind.Float64]);
        Assert.Same(sigVarFloat, variadicMatch.SelectedSignature);
        Assert.Equal(OverloadMatchKind.VariadicMatch, variadicMatch.MatchKind);

        OverloadResolutionResult nullPreferred = resolver.Resolve("SCALE", [sigInt64, sigFloat64], [SqlTypeKind.Null]);
        Assert.Same(sigFloat64, nullPreferred.SelectedSignature);

        ScalarFunctionSignature leftBias = new("MIX", [new("a", SqlTypeKind.Int64), new("b", SqlTypeKind.Decimal128)], SqlTypeKind.Decimal128);
        ScalarFunctionSignature rightBias = new("MIX", [new("a", SqlTypeKind.Decimal128), new("b", SqlTypeKind.Int64)], SqlTypeKind.Decimal128);
        OverloadAnalysisReport report = resolver.AnalyzeCandidates("MIX", [leftBias, rightBias], [SqlTypeKind.Int32, SqlTypeKind.Int32]);
        Assert.True(report.IsAmbiguous);
        Assert.False(report.IsUnambiguous);
        Assert.False(resolver.TryResolve("MIX", [leftBias, rightBias], [SqlTypeKind.Int32, SqlTypeKind.Int32], out _));
        Assert.Throws<StrataStorageException>(() => { _ = resolver.Resolve("MIX", [leftBias, rightBias], [SqlTypeKind.Int32, SqlTypeKind.Int32]); });

        OverloadAnalysisReport rejectedReport = resolver.AnalyzeCandidates("SCALE", [sigInt64], [SqlTypeKind.Uuid]);
        Assert.Empty(rejectedReport.ViableCandidates);
        Assert.Single(rejectedReport.RejectedCandidates);
        Assert.Throws<StrataStorageException>(() => { _ = resolver.Resolve("SCALE", [sigInt64], [SqlTypeKind.Uuid]); });
    }

    [Fact]
    public void AggregateAccumulatorFactory_ShouldComputeAllAggregatesDistinctAndInverseTransitions()
    {
        AggregateAccumulatorFactory factory = new();

        IAggregateAccumulator countStar = factory.Create("COUNT_STAR");
        IAggregateAccumulator countDistinct = factory.Create("COUNT", ColumnType.Int, distinct: true);
        foreach (DbValue v in new[] { DbValue.FromInt(10), DbValue.Null(ColumnType.Int), DbValue.FromInt(10), DbValue.FromInt(20) })
        {
            countStar.Accumulate(v);
            countDistinct.Accumulate(v);
        }
        Assert.Equal(4L, countStar.GetResult().IntValue);
        Assert.Equal(2L, countDistinct.GetResult().IntValue);
        Assert.True(countDistinct.TryRetract(DbValue.FromInt(10)));
        Assert.Equal(2L, countDistinct.GetResult().IntValue);
        Assert.True(countDistinct.TryRetract(DbValue.FromInt(10)));
        Assert.Equal(1L, countDistinct.GetResult().IntValue);

        IAggregateAccumulator minAcc = factory.Create(new(AggregateFunctionKind.Min, ColumnType.Int));
        minAcc.Accumulate(DbValue.FromInt(5));
        minAcc.Accumulate(DbValue.FromInt(5));
        minAcc.Accumulate(DbValue.FromInt(9));
        Assert.Equal(5L, minAcc.GetResult().IntValue);
        Assert.True(minAcc.TryRetract(DbValue.FromInt(5)));
        Assert.Equal(5L, minAcc.GetResult().IntValue);
        Assert.True(minAcc.TryRetract(DbValue.FromInt(5)));
        Assert.Equal(9L, minAcc.GetResult().IntValue);

        IAggregateAccumulator boolAnd = factory.Create("EVERY", ColumnType.Bool);
        boolAnd.Accumulate(DbValue.FromBool(true));
        boolAnd.Accumulate(DbValue.FromBool(false));
        boolAnd.Accumulate(DbValue.Null(ColumnType.Bool));
        Assert.False(boolAnd.GetResult().BoolValue);
        Assert.True(boolAnd.TryRetract(DbValue.FromBool(false)));
        Assert.True(boolAnd.GetResult().BoolValue);

        DbValue strAgg = factory.Evaluate(
            new(AggregateFunctionKind.StringAgg, ColumnType.Text, Separator: "|", Distinct: true),
            [DbValue.FromText("a"), DbValue.Null(ColumnType.Text), DbValue.FromText("b"), DbValue.FromText("a")]);
        Assert.Equal("a|b", strAgg.TextValue);
        Assert.False(factory.Create("STRING_AGG", ColumnType.Text).SupportsInverse);

        DbValue[] statsInput = [DbValue.FromInt(2), DbValue.FromInt(4), DbValue.FromInt(4), DbValue.FromInt(4), DbValue.FromInt(5), DbValue.FromInt(5), DbValue.FromInt(7), DbValue.FromInt(9)];
        Assert.Equal(4.0, factory.Evaluate(new(AggregateFunctionKind.VariancePop, ColumnType.Int), statsInput).RealValue, 6);
        Assert.Equal(2.0, factory.Evaluate(new(AggregateFunctionKind.StdDevPop, ColumnType.Int), statsInput).RealValue, 6);
        Assert.Equal(4.571429, factory.Evaluate(new(AggregateFunctionKind.VarianceSamp, ColumnType.Int), statsInput).RealValue, 5);
        Assert.True(factory.Evaluate(new(AggregateFunctionKind.StdDevSamp, ColumnType.Int), [DbValue.FromInt(5)]).IsNull);
        Assert.True(factory.Evaluate(new(AggregateFunctionKind.Sum, ColumnType.Int), Array.Empty<DbValue>()).IsNull);

        IAggregateAccumulator overflowSum = factory.Create("SUM", ColumnType.Int);
        overflowSum.Accumulate(DbValue.FromInt(long.MaxValue));
        overflowSum.Accumulate(DbValue.FromInt(1));
        Assert.Throws<StrataStorageException>(() => { _ = overflowSum.GetResult(); });

        Assert.Throws<StrataStorageException>(() => { _ = factory.Create(new(AggregateFunctionKind.CountStar, ColumnType.Int, Distinct: true)); });
        Assert.Throws<StrataStorageException>(() => { _ = factory.Create("SUM", ColumnType.Text); });
        Assert.Throws<StrataStorageException>(() => { _ = factory.Create("UNKNOWN_AGG"); });
        Assert.Throws<StrataStorageException>(() => minAcc.Accumulate(DbValue.FromText("bad")));
        Assert.Throws<StrataStorageException>(() => { _ = countStar.CreateFresh().TryRetract(DbValue.FromInt(1)); });
    }

    [Fact]
    public void WindowFrameBoundary_ShouldParseValidateAndResolveRowsRangeGroupsAndExclusions()
    {
        Assert.Equal(WindowFrameBoundary.UnboundedPreceding(), WindowFrameBoundary.Parse("  unbounded   preceding "));
        Assert.Equal(WindowFrameBoundary.CurrentRow(), WindowFrameBoundary.Parse("CURRENT ROW"));
        Assert.Equal(WindowFrameBoundary.FollowingValue(2.5), WindowFrameBoundary.Parse("2.5 FOLLOWING"));
        Assert.Equal("2.5 FOLLOWING", WindowFrameBoundary.FollowingValue(2.5).ToSqlString());

        Assert.Throws<StrataStorageException>(() => { _ = WindowFrameBoundary.Parse("INVALID"); });
        Assert.Throws<StrataStorageException>(() => { _ = WindowFrameBoundary.Preceding(-1); });
        Assert.Throws<StrataStorageException>(() => { _ = WindowFrameBoundary.FollowingValue(double.NaN); });
        Assert.Throws<StrataStorageException>(() => WindowFrameBoundary.ValidateFramePair(
            WindowFrameMode.Rows, WindowFrameBoundary.UnboundedFollowing(), WindowFrameBoundary.CurrentRow(), true, 1));
        Assert.Throws<StrataStorageException>(() => WindowFrameBoundary.ValidateFramePair(
            WindowFrameMode.Rows, WindowFrameBoundary.CurrentRow(), WindowFrameBoundary.Preceding(1), true, 1));
        Assert.Throws<StrataStorageException>(() => WindowFrameBoundary.ValidateFramePair(
            WindowFrameMode.Rows, WindowFrameBoundary.PrecedingValue(1.5), WindowFrameBoundary.CurrentRow(), true, 1));
        Assert.Throws<StrataStorageException>(() => WindowFrameBoundary.ValidateFramePair(
            WindowFrameMode.Range, WindowFrameBoundary.PrecedingValue(10), WindowFrameBoundary.CurrentRow(), true, 2));

        DbValue[][] partition =
        [
            [DbValue.FromInt(10)],
            [DbValue.FromInt(20)],
            [DbValue.FromInt(20)],
            [DbValue.FromInt(35)],
            [DbValue.Null(ColumnType.Int)]
        ];
        WindowOrderKey[] ascOrder = [new(0, SortDirection.Ascending, SqlNullOrdering.NullsLast)];

        WindowFrameSpec emptyRows = new(WindowFrameMode.Rows, WindowFrameBoundary.Preceding(5), WindowFrameBoundary.Preceding(3));
        Assert.Empty(emptyRows.ResolveFrame(partition, 1, ascOrder).IncludedRowIndices);

        WindowFrameSpec groupsSpec = new(WindowFrameMode.Groups, WindowFrameBoundary.Preceding(1), WindowFrameBoundary.CurrentRow());
        Assert.Equal(new[] { 0, 1, 2 }, groupsSpec.ResolveFrame(partition, 2, ascOrder).IncludedRowIndices);

        WindowFrameSpec excludeTies = new(WindowFrameMode.Range, WindowFrameBoundary.UnboundedPreceding(), WindowFrameBoundary.CurrentRow(), WindowFrameExclusion.Ties);
        Assert.Equal(new[] { 0, 2 }, excludeTies.ResolveFrame(partition, 2, ascOrder).IncludedRowIndices);

        WindowFrameSpec excludeGroup = new(WindowFrameMode.Range, WindowFrameBoundary.UnboundedPreceding(), WindowFrameBoundary.UnboundedFollowing(), WindowFrameExclusion.Group);
        Assert.Equal(new[] { 0, 3, 4 }, excludeGroup.ResolveFrame(partition, 1, ascOrder).IncludedRowIndices);

        WindowFrameSpec rangeOffsets = new(WindowFrameMode.Range, WindowFrameBoundary.PrecedingValue(10), WindowFrameBoundary.FollowingValue(10));
        Assert.Equal(new[] { 0, 1, 2 }, rangeOffsets.ResolveFrame(partition, 1, ascOrder).IncludedRowIndices);
        Assert.Equal(new[] { 4 }, rangeOffsets.ResolveFrame(partition, 4, ascOrder).IncludedRowIndices);

        DbValue[][] descPartition =
        [
            [DbValue.FromInt(100)],
            [DbValue.FromInt(95)],
            [DbValue.FromInt(90)],
            [DbValue.FromInt(80)]
        ];
        WindowOrderKey[] descOrder = [new(0, SortDirection.Descending)];
        WindowFrameSpec descRange = new(WindowFrameMode.Range, WindowFrameBoundary.PrecedingValue(6), WindowFrameBoundary.FollowingValue(10));
        Assert.Equal(new[] { 1, 2, 3 }, descRange.ResolveFrame(descPartition, 2, descOrder).IncludedRowIndices);
    }

    [Fact]
    public void WindowFunctionEvaluator_ShouldEvaluateRankingNavigationFramesAndMultiWindowAlignment()
    {
        WindowFunctionEvaluator evaluator = new();

        DbValue[][] rows =
        [
            [DbValue.FromText("eng"), DbValue.FromInt(100), DbValue.FromText("a")],
            [DbValue.FromText("sales"), DbValue.FromInt(50), DbValue.FromText("b")],
            [DbValue.FromText("eng"), DbValue.FromInt(100), DbValue.FromText("c")],
            [DbValue.FromText("eng"), DbValue.FromInt(80), DbValue.Null(ColumnType.Text)],
            [DbValue.Null(ColumnType.Text), DbValue.FromInt(40), DbValue.FromText("d")]
        ];

        WindowFunctionSpec[] specs =
        [
            new("rn", WindowFunctionKind.RowNumber, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)]),
            new("rnk", WindowFunctionKind.Rank, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)]),
            new("drnk", WindowFunctionKind.DenseRank, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)]),
            new("nt", WindowFunctionKind.Ntile, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)], OffsetOrBucketOrNth: 2),
            new("pr", WindowFunctionKind.PercentRank, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)]),
            new("cd", WindowFunctionKind.CumeDist, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)]),
            new("lag_ignore", WindowFunctionKind.Lag, ValueColumnIndex: 2, ValueColumnType: ColumnType.Text, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)], OffsetOrBucketOrNth: 1, DefaultValue: DbValue.FromText("NONE"), NullTreatment: WindowNullTreatment.IgnoreNulls),
            new("slide_sum", WindowFunctionKind.Sum, ValueColumnIndex: 1, ValueColumnType: ColumnType.Int, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)], Frame: new WindowFrameSpec(WindowFrameMode.Rows, WindowFrameBoundary.Preceding(1), WindowFrameBoundary.Following(1))),
            new("all_names", WindowFunctionKind.StringAgg, ValueColumnIndex: 2, ValueColumnType: ColumnType.Text, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)], Frame: new WindowFrameSpec(WindowFrameMode.Rows, WindowFrameBoundary.UnboundedPreceding(), WindowFrameBoundary.UnboundedFollowing()), AggregateSeparator: ","),
            new("nth_name", WindowFunctionKind.NthValue, ValueColumnIndex: 2, ValueColumnType: ColumnType.Text, PartitionBy: [0], OrderBy: [new(1, SortDirection.Descending)], Frame: new WindowFrameSpec(WindowFrameMode.Rows, WindowFrameBoundary.UnboundedPreceding(), WindowFrameBoundary.UnboundedFollowing()), OffsetOrBucketOrNth: 2, NullTreatment: WindowNullTreatment.IgnoreNulls)
        ];

        WindowEvaluationResult result = evaluator.EvaluateAll(rows, specs);
        Assert.Equal(5, result.WindowValues.Count);
        Assert.Equal(3, result.PartitionCounts[0]);

        Assert.Equal(1L, result.WindowValues[0][0].IntValue);
        Assert.Equal(2L, result.WindowValues[2][0].IntValue);
        Assert.Equal(1L, result.WindowValues[2][1].IntValue);
        Assert.Equal(3L, result.WindowValues[3][1].IntValue);
        Assert.Equal(2L, result.WindowValues[3][2].IntValue);
        Assert.Equal(1L, result.WindowValues[0][3].IntValue);
        Assert.Equal(2L, result.WindowValues[3][3].IntValue);
        Assert.Equal(1.0, result.WindowValues[3][4].RealValue, 6);
        Assert.Equal(0.0, result.WindowValues[1][4].RealValue, 6);
        Assert.Equal(1.0, result.WindowValues[1][5].RealValue, 6);
        Assert.Equal(2.0 / 3.0, result.WindowValues[0][5].RealValue, 6);

        Assert.Equal("NONE", result.WindowValues[0][6].TextValue);
        Assert.Equal("a", result.WindowValues[2][6].TextValue);
        Assert.Equal("c", result.WindowValues[3][6].TextValue);

        Assert.Equal(200L, result.WindowValues[0][7].IntValue);
        Assert.Equal(280L, result.WindowValues[2][7].IntValue);
        Assert.Equal(180L, result.WindowValues[3][7].IntValue);

        Assert.Equal("a,c", result.WindowValues[0][8].TextValue);
        Assert.Equal("c", result.WindowValues[3][9].TextValue);

        IReadOnlyList<DbValue[]> appended = evaluator.AppendToRows(rows, [specs[0]]);
        Assert.Equal(4, appended[0].Length);
        Assert.Empty(evaluator.EvaluateAll(Array.Empty<DbValue[]>(), [specs[0]]).WindowValues);

        Assert.Throws<StrataStorageException>(() => { _ = evaluator.EvaluateSingle(rows, new WindowFunctionSpec("bad", WindowFunctionKind.Ntile, OffsetOrBucketOrNth: 0)); });
        Assert.Throws<StrataStorageException>(() => { _ = evaluator.EvaluateSingle(rows, new WindowFunctionSpec("bad", WindowFunctionKind.Lag, ValueColumnIndex: 1, OffsetOrBucketOrNth: -1)); });
        Assert.Throws<StrataStorageException>(() => { _ = evaluator.EvaluateSingle(rows, new WindowFunctionSpec("bad", WindowFunctionKind.Sum, ValueColumnIndex: 99)); });
        Assert.Throws<StrataStorageException>(() => { _ = evaluator.EvaluateAll([], Array.Empty<WindowFunctionSpec>()); });
    }
}
