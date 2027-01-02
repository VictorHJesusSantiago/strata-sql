using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Execution.HashJoin;
using Xunit;

namespace Strata.Core.Tests.Execution.HashJoin
{
    public sealed class HashJoinExecTests
    {
        private static Dictionary<string, object?> Row(params (string Key, object? Value)[] fields)
        {
            Dictionary<string, object?> dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach ((string key, object? value) in fields)
            {
                dict[key] = value;
            }
            return dict;
        }

        [Fact]
        public void PartitionedHashBuilder_PartitionsDeterministicallyAndHandlesNulls()
        {
            PartitionedHashBuilder builder = new PartitionedHashBuilder(4);
            List<IReadOnlyDictionary<string, object?>> rows = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("id", 1), ("name", "alpha")),
                Row(("id", 2), ("name", "beta")),
                Row(("id", null), ("name", "missing")),
                Row(("id", 1L), ("name", "alpha-long"))
            };

            PartitionedBatch excluded = builder.PartitionRows(rows, new[] { "id" }, includeNullKeys: false);
            Assert.Equal(4, excluded.TotalInputRows);
            Assert.Equal(1, excluded.NullKeyRows);
            Assert.Equal(3, excluded.Partitions.Sum(p => p.Count));

            ulong hashInt = PartitionedHashBuilder.ComputeHash(new object?[] { 1 }, 0);
            ulong hashLong = PartitionedHashBuilder.ComputeHash(new object?[] { 1L }, 0);
            Assert.Equal(hashInt, hashLong);

            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> table =
                builder.BuildHashTable(rows, new[] { "id" }, nullSafeEquality: false);
            Assert.True(table.TryGetValue(new CompositeJoinKey(new object?[] { 1m }, false), out List<IReadOnlyDictionary<string, object?>>? bucket));
            Assert.NotNull(bucket);
            Assert.Equal(2, bucket.Count);
        }

        [Fact]
        public void PartitionedHashBuilder_RejectsInvalidArguments()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new PartitionedHashBuilder(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new PartitionedHashBuilder(3));
            PartitionedHashBuilder builder = new PartitionedHashBuilder(4);
            Assert.Throws<ArgumentException>(() => builder.PartitionRows(Array.Empty<IReadOnlyDictionary<string, object?>>(), Array.Empty<string>()));
            Assert.Throws<KeyNotFoundException>(() => PartitionedHashBuilder.ExtractKeyValues(Row(("a", 1)), new[] { "b" }));
        }

        [Fact]
        public void SpillBucketHashJoin_SerializesAndSpillsRecursivelyWhenOverBudget()
        {
            List<IReadOnlyDictionary<string, object?>> left = Enumerable.Range(1, 20)
                .Select(i => (IReadOnlyDictionary<string, object?>)Row(("id", i), ("lval", $"L{i}")))
                .ToList();
            List<IReadOnlyDictionary<string, object?>> right = Enumerable.Range(1, 20)
                .Select(i => (IReadOnlyDictionary<string, object?>)Row(("id", i), ("rval", $"R{i}"), ("flag", i % 2 == 0), ("score", (decimal)i * 1.5m)))
                .ToList();

            SpillBucketHashJoin joiner = new SpillBucketHashJoin(memoryBudgetBytes: 512, subPartitionCount: 4, maxRecursionDepth: 3);
            SpillJoinResult result = joiner.ExecutePartitionJoin(left, right, new[] { "id" }, new[] { "id" });

            Assert.Equal(20, result.Rows.Count);
            Assert.True(result.Stats.SpillCount > 0);
            Assert.True(result.Stats.RecursiveSplits > 0);
            Assert.True(result.Stats.MaxDepthReached >= 1);
            Assert.True(result.Stats.SpilledBytes > 0);

            byte[] payload = SpillBucketHashJoin.SerializeBucket(right);
            List<Dictionary<string, object?>> roundTrip = SpillBucketHashJoin.DeserializeBucket(payload);
            Assert.Equal(right.Count, roundTrip.Count);
            Assert.Equal(1.5m, roundTrip[0]["score"]);
        }

        [Fact]
        public void GraceHashJoinEngine_SupportsInnerLeftRightFullAndNullSafeJoins()
        {
            List<IReadOnlyDictionary<string, object?>> left = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("k", 1), ("l", "a")),
                Row(("k", 2), ("l", "b")),
                Row(("k", null), ("l", "lnull"))
            };
            List<IReadOnlyDictionary<string, object?>> right = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("k", 2), ("r", "x")),
                Row(("k", 3), ("r", "y")),
                Row(("k", null), ("r", "rnull"))
            };

            GraceHashJoinEngine engine = new GraceHashJoinEngine(partitionCount: 4, partitionMemoryBudgetBytes: 8192);

            GraceHashJoinResult inner = engine.Execute(left, right, new[] { "k" }, new[] { "k" }, GraceJoinType.Inner);
            Assert.Single(inner.Rows);
            Assert.Equal(1, inner.MatchedCount);

            GraceHashJoinResult leftOuter = engine.Execute(left, right, new[] { "k" }, new[] { "k" }, GraceJoinType.LeftOuter);
            Assert.Equal(3, leftOuter.Rows.Count);
            Assert.Equal(2, leftOuter.UnmatchedLeftCount);

            GraceHashJoinResult rightOuter = engine.Execute(left, right, new[] { "k" }, new[] { "k" }, GraceJoinType.RightOuter);
            Assert.Equal(3, rightOuter.Rows.Count);
            Assert.Equal(2, rightOuter.UnmatchedRightCount);

            GraceHashJoinResult fullOuter = engine.Execute(left, right, new[] { "k" }, new[] { "k" }, GraceJoinType.FullOuter);
            Assert.Equal(5, fullOuter.Rows.Count);
            Assert.Equal(1, fullOuter.MatchedCount);
            Assert.Equal(2, fullOuter.UnmatchedLeftCount);
            Assert.Equal(2, fullOuter.UnmatchedRightCount);

            GraceHashJoinResult nullSafeInner = engine.Execute(left, right, new[] { "k" }, new[] { "k" }, GraceJoinType.Inner, nullSafe: true);
            Assert.Equal(2, nullSafeInner.Rows.Count);
            Assert.Equal(4, GraceHashJoinEngine.ChooseOptimalPartitionCount(3000, 1000));
            Assert.True(GraceHashJoinEngine.ComputeSkewRatio(new[] { 10, 0, 0, 0 }) >= 3.99);
        }

        [Fact]
        public void SemiJoinFilterOperator_EmitsAtMostOnceAndUsesBloomFilter()
        {
            List<IReadOnlyDictionary<string, object?>> left = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("dept", "eng"), ("emp", 1), ("salary", 100)),
                Row(("dept", "sales"), ("emp", 2), ("salary", 80)),
                Row(("dept", null), ("emp", 3), ("salary", 50)),
                Row(("dept", "hr"), ("emp", 4), ("salary", 90))
            };
            List<IReadOnlyDictionary<string, object?>> right = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("dept", "eng"), ("budget", 500)),
                Row(("dept", "eng"), ("budget", 700)),
                Row(("dept", "ops"), ("budget", 200))
            };

            SemiJoinFilterOperator op = new SemiJoinFilterOperator(bloomBitCount: 256, bloomHashCount: 3);
            SemiJoinResult result = op.Execute(left, right, new[] { "dept" }, new[] { "dept" });

            Assert.Single(result.Rows);
            Assert.Equal(1, result.Rows[0]["emp"]);
            Assert.Equal(1, result.ExactMatches);
            Assert.Equal(1, result.NullSkippedCount);
            Assert.True(result.BloomRejects >= 1);

            SemiJoinBloomFilter filter = op.BuildFilter(right, new[] { "dept" });
            Assert.True(filter.MayContain(new object?[] { "eng" }));
            Assert.True(filter.EstimateFalsePositiveRate() >= 0.0);
        }

        [Fact]
        public void AntiJoinHashOperator_DistinguishesNotExistsAndNullAwareNotIn()
        {
            List<IReadOnlyDictionary<string, object?>> left = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("k", 1), ("v", "a")),
                Row(("k", 2), ("v", "b")),
                Row(("k", null), ("v", "nullRow"))
            };
            List<IReadOnlyDictionary<string, object?>> rightNoNull = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("k", 2))
            };
            List<IReadOnlyDictionary<string, object?>> rightWithNull = new List<IReadOnlyDictionary<string, object?>>
            {
                Row(("k", 2)),
                Row(("k", null))
            };

            AntiJoinHashOperator op = new AntiJoinHashOperator(AntiJoinMode.NotExists);

            AntiJoinResult notExists = op.Execute(left, rightWithNull, new[] { "k" }, new[] { "k" }, AntiJoinMode.NotExists);
            Assert.Equal(2, notExists.EmittedCount);
            Assert.Equal(1, notExists.EliminatedByMatch);
            Assert.True(notExists.RightHadNullKey);

            AntiJoinResult notInNoNull = op.Execute(left, rightNoNull, new[] { "k" }, new[] { "k" }, AntiJoinMode.NullAwareNotIn);
            Assert.Equal(1, notInNoNull.EmittedCount);
            Assert.Equal(1, notInNoNull.Rows[0]["k"]);
            Assert.Equal(1, notInNoNull.EliminatedByNullRule);

            AntiJoinResult notInWithNull = op.Execute(left, rightWithNull, new[] { "k" }, new[] { "k" }, AntiJoinMode.NullAwareNotIn);
            Assert.Equal(0, notInWithNull.EmittedCount);
            Assert.Equal(3, notInWithNull.EliminatedByNullRule);
            Assert.True(notInWithNull.RightHadNullKey);
        }
    }
}
