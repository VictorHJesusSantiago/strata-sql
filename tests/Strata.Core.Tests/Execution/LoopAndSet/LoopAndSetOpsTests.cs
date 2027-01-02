using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Execution.LoopAndSet;
using Xunit;

namespace Strata.Core.Tests.Execution.LoopAndSet
{
    public sealed class LoopAndSetOpsTests
    {
        private sealed record OrderRow(int OrderId, int? CustomerId, int Amount);
        private sealed record CustomerRow(int CustomerId, string Name, bool Active);

        [Fact]
        public void NestedLoopIndexJoin_InnerAndLeftOuter_HandlesNullKeysAndResiduals()
        {
            var orders = new[]
            {
                new OrderRow(1, 10, 200),
                new OrderRow(2, 20, 50),
                new OrderRow(3, null, 100),
                new OrderRow(4, 99, 75)
            };
            var customers = new[]
            {
                new CustomerRow(10, "Ada", true),
                new CustomerRow(20, "Grace", false),
                new CustomerRow(10, "Ada-Alt", true)
            };

            var probe = NestedLoopIndexJoin.BuildIndexProbe(customers, c => c.CustomerId);
            var join = new NestedLoopIndexJoin(maxProbeCacheEntries: 8, treatNullKeyAsNoMatch: true);

            var inner = join.Execute(
                orders,
                o => o.CustomerId,
                key => key.HasValue ? probe(key.Value) : Array.Empty<CustomerRow>(),
                (o, c, matched) => (o.OrderId, c?.Name),
                NestedLoopIndexJoin.JoinKind.Inner,
                (o, c) => c.Active);

            Assert.Equal(new[] { (1, (string?)"Ada"), (1, (string?)"Ada-Alt") }, inner);
            Assert.Equal(4, join.LastMetrics.OuterRowsRead);
            Assert.Equal(1, join.LastMetrics.ResidualFiltered);

            var left = join.Execute(
                orders,
                o => o.CustomerId,
                key => key.HasValue ? probe(key.Value) : Array.Empty<CustomerRow>(),
                (o, c, matched) => (o.OrderId, matched),
                NestedLoopIndexJoin.JoinKind.LeftOuter);

            Assert.Equal(5, left.Count);
            Assert.Contains((3, false), left);
            Assert.Contains((4, false), left);
        }

        [Fact]
        public void NestedLoopIndexJoin_SemiAntiAndValidation()
        {
            var probe = NestedLoopIndexJoin.BuildIndexProbe(new[] { 1, 2 }, x => x);
            var join = new NestedLoopIndexJoin();

            var semi = join.Execute(
                new[] { 1, 2, 3, 2 },
                x => x,
                probe,
                (o, i, matched) => o,
                NestedLoopIndexJoin.JoinKind.LeftSemi);
            Assert.Equal(new[] { 1, 2, 2 }, semi);

            var anti = join.Execute(
                new[] { 1, 2, 3, 4 },
                x => x,
                probe,
                (o, i, matched) => o,
                NestedLoopIndexJoin.JoinKind.LeftAnti);
            Assert.Equal(new[] { 3, 4 }, anti);

            Assert.Throws<ArgumentOutOfRangeException>(() => new NestedLoopIndexJoin(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => NestedLoopIndexJoin.EstimateCost(10, 10, 2, 1.5));
            Assert.True(NestedLoopIndexJoin.EstimateCost(100, 1000, 3, 0.01) > 1000);
        }

        [Fact]
        public void BlockNestedLoopJoin_RespectsBlockSizeByteBudgetAndJoinTypes()
        {
            var outer = new[] { 1, 2, 3, 4, 5 };
            var inner = new[] { 2, 4, 4 };
            var bnlj = new BlockNestedLoopJoin(blockSize: 2);

            var equijoin = bnlj.ExecuteEquiJoin(
                outer,
                inner,
                o => o,
                i => i,
                (o, i, matched) => (o, i, matched),
                BlockNestedLoopJoin.BlockJoinType.LeftOuter);

            Assert.Equal(3, bnlj.LastMetrics.BlocksProcessed);
            Assert.Equal(3, bnlj.LastMetrics.InnerScans);
            Assert.Equal(6, equijoin.Count);
            Assert.Equal(2, equijoin.Count(r => r.o == 4 && r.matched));
            Assert.Equal(3, equijoin.Count(r => !r.matched));

            var byteBudgeted = new BlockNestedLoopJoin(blockSize: 10, maxBlockBytes: 100);
            var anti = byteBudgeted.Execute(
                outer,
                inner,
                (o, i) => o == i,
                (o, i, matched) => o,
                BlockNestedLoopJoin.BlockJoinType.LeftAnti,
                _ => 60);

            Assert.Equal(new[] { 1, 3, 5 }, anti);
            Assert.Equal(5, byteBudgeted.LastMetrics.BlocksProcessed);
            Assert.Equal(5, byteBudgeted.EstimateInnerScans(5, 60));

            Assert.Throws<ArgumentOutOfRangeException>(() => new BlockNestedLoopJoin(0));
            Assert.Throws<ArgumentException>(() =>
                byteBudgeted.Execute(outer, inner, (o, i) => o == i, (o, i, m) => o));
        }

        [Fact]
        public void CrossJoinCartesianOperator_HandlesFiltersPagingChunkingAndLimits()
        {
            var left = new[] { "A", "B", "C" };
            var right = new[] { 1, 2 };
            var op = new CrossJoinCartesianOperator(maxOutputRows: 10);

            var filtered = op.Execute(left, right, (l, r) => $"{l}{r}", (_, r) => r == 2);
            Assert.Equal(new[] { "A2", "B2", "C2" }, filtered);
            Assert.Equal(3, op.LastMetrics.PairsFiltered);

            var paged = op.ExecutePaged(left, right, offset: 2, count: 3, (l, r) => $"{l}{r}");
            Assert.Equal(new[] { "B1", "B2", "C1" }, paged);

            var chunks = op.ExecuteChunked(left, right, chunkSize: 4, (l, r) => $"{l}{r}");
            Assert.Equal(2, chunks.Count);
            Assert.Equal(4, chunks[0].Count);
            Assert.Equal(2, chunks[1].Count);

            var cappedThrow = new CrossJoinCartesianOperator(maxOutputRows: 3, throwOnLimitExceeded: true);
            Assert.Throws<InvalidOperationException>(() => cappedThrow.Execute(left, right, (l, r) => $"{l}{r}"));

            var cappedTruncate = new CrossJoinCartesianOperator(maxOutputRows: 3, throwOnLimitExceeded: false);
            var truncated = cappedTruncate.Execute(left, right, (l, r) => $"{l}{r}");
            Assert.Equal(3, truncated.Count);
            Assert.True(cappedTruncate.LastMetrics.LimitTriggered);

            Assert.False(CrossJoinCartesianOperator.TryEstimateCardinality(long.MaxValue, 2, out _));
            Assert.True(CrossJoinCartesianOperator.TryEstimateCardinality(100, 0, out long zero));
            Assert.Equal(0, zero);
        }

        [Fact]
        public void UnionDistinctSetOperator_HandlesDistinctAllNullsKeysAndLimits()
        {
            var op = new UnionDistinctSetOperator();
            var branch1 = new string?[] { "a", null, "b", "a" };
            var branch2 = new string?[] { "B", null, "c" };

            var distinct = op.Execute(branch1, branch2, UnionDistinctSetOperator.UnionMode.Distinct, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new string?[] { "a", null, "b", "c" }, distinct);
            Assert.Equal(3, op.LastMetrics.DuplicatesEliminated);
            Assert.Equal(2, op.LastMetrics.NullRowsSeen);

            var all = op.Execute(branch1, branch2, UnionDistinctSetOperator.UnionMode.All);
            Assert.Equal(7, all.Count);

            var byKey = op.ExecuteWithKey(
                new[] { (1, "first"), (2, "second") },
                new[] { (2, "dup"), (3, "third") },
                x => x.Item1);
            Assert.Equal(new[] { (1, "first"), (2, "second"), (3, "third") }, byKey);

            var ordered = op.ExecuteOrdered(new[] { 3, 1 }, new[] { 2, 1 });
            Assert.Equal(new[] { 1, 2, 3 }, ordered);

            var limited = new UnionDistinctSetOperator(maxDistinctEntries: 2);
            Assert.Throws<InvalidOperationException>(() =>
                limited.Execute(new[] { 1, 2 }, new[] { 3 }));
        }

        [Fact]
        public void IntersectExceptOperator_HandlesSetAndBagSemanticsAndNulls()
        {
            var op = new IntersectExceptOperator();
            var left = new string?[] { "a", "a", "a", "b", null, null, "c" };
            var right = new string?[] { "a", "a", null, "d" };

            var intersect = op.Execute(left, right, IntersectExceptOperator.SetOperationKind.Intersect);
            Assert.Equal(new string?[] { "a", null }, intersect);

            var intersectAll = op.Execute(left, right, IntersectExceptOperator.SetOperationKind.IntersectAll);
            Assert.Equal(new string?[] { "a", "a", null }, intersectAll);

            var except = op.Execute(left, right, IntersectExceptOperator.SetOperationKind.Except);
            Assert.Equal(new string?[] { "b", "c" }, except);

            var exceptAll = op.Execute(left, right, IntersectExceptOperator.SetOperationKind.ExceptAll);
            Assert.Equal(new string?[] { "a", "b", null, "c" }, exceptAll);

            var symDiff = op.ExecuteSymmetricDifference(new[] { 1, 2, 2, 3 }, new[] { 2, 4 }, distinct: false);
            Assert.Equal(new[] { 1, 2, 3, 4 }, symDiff);

            var multi = op.ExecuteMulti(
                new[] { 1, 2, 3, 4 },
                new[] { new[] { 2, 3, 4 }, new[] { 3, 4, 5 } },
                IntersectExceptOperator.SetOperationKind.Intersect);
            Assert.Equal(new[] { 3, 4 }, multi);

            var capped = new IntersectExceptOperator(maxBuildRows: 1);
            Assert.Throws<InvalidOperationException>(() =>
                capped.Execute(new[] { 1 }, new[] { 1, 2 }, IntersectExceptOperator.SetOperationKind.Intersect));
        }
    }
}
