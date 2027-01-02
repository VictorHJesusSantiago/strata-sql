using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Optimizer.JoinEnum;
using Xunit;

namespace Strata.Core.Tests.Optimizer.JoinEnum
{
    public sealed class JoinEnumerationTests
    {
        [Fact]
        public void HyperEdge_CreateSimpleAndSatisfaction_RespectsCommutativity()
        {
            QueryGraphHyperEdge inner = QueryGraphHyperEdge.CreateSimple("e_inner", 0, 1, 0.1, HyperEdgeJoinKind.Inner);
            Assert.True(inner.IsSimpleEdge);
            Assert.True(inner.IsCommutative);
            Assert.True(inner.IsSatisfiedBy(1UL << 0, 1UL << 1));
            Assert.True(inner.IsSatisfiedBy(1UL << 1, 1UL << 0));
            Assert.False(inner.IsSatisfiedBy(1UL << 0, 1UL << 0));

            QueryGraphHyperEdge leftOuter = QueryGraphHyperEdge.CreateSimple("e_lo", 0, 1, 0.5, HyperEdgeJoinKind.LeftOuter);
            Assert.False(leftOuter.IsCommutative);
            Assert.True(leftOuter.IsSatisfiedBy(1UL << 0, 1UL << 1));
            Assert.False(leftOuter.IsSatisfiedBy(1UL << 1, 1UL << 0));
        }

        [Fact]
        public void HyperEdge_FlipAndExpandEligibility_BehavesCorrectly()
        {
            QueryGraphHyperEdge leftOuter = QueryGraphHyperEdge.CreateSimple("e_lo", 0, 1, 0.25, HyperEdgeJoinKind.LeftOuter);
            QueryGraphHyperEdge flipped = leftOuter.Flip();
            Assert.Equal(HyperEdgeJoinKind.RightOuter, flipped.Kind);
            Assert.Equal(leftOuter.RightMask, flipped.LeftMask);
            Assert.Equal(leftOuter.LeftMask, flipped.RightMask);

            QueryGraphHyperEdge expanded = leftOuter.ExpandEligibility(1UL << 2, 1UL << 3);
            Assert.True(expanded.IsContainedIn(0b1111UL));
            Assert.True(expanded.Overlaps(1UL << 2));
            Assert.Equal(4, expanded.RelationCount);
            Assert.Equal(0b1010UL, expanded.GetNeighborMask(1UL << 0));

            QueryGraphHyperEdge semi = QueryGraphHyperEdge.CreateSimple("e_semi", 0, 1, 0.3, HyperEdgeJoinKind.Semi);
            Assert.Throws<InvalidOperationException>(() => semi.Flip());
            Assert.Throws<ArgumentException>(() => leftOuter.ExpandEligibility(1UL << 1, 0UL));
        }

        [Fact]
        public void HyperEdge_Validation_RejectsInvalidArguments()
        {
            Assert.Throws<ArgumentException>(() => new QueryGraphHyperEdge(" ", 1UL, 2UL, 0.5));
            Assert.Throws<ArgumentOutOfRangeException>(() => new QueryGraphHyperEdge("e", 0UL, 2UL, 0.5));
            Assert.Throws<ArgumentOutOfRangeException>(() => new QueryGraphHyperEdge("e", 1UL, 0UL, 0.5));
            Assert.Throws<ArgumentException>(() => new QueryGraphHyperEdge("e", 3UL, 2UL, 0.5));
            Assert.Throws<ArgumentOutOfRangeException>(() => new QueryGraphHyperEdge("e", 1UL, 2UL, double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => new QueryGraphHyperEdge("e", 1UL, 2UL, 1.5));
            Assert.Throws<ArgumentException>(() => QueryGraphHyperEdge.CreateSimple("self", 1, 1, 0.1));
        }

        [Fact]
        public void ConnectedSubgraphIterator_ChainAndClique_ProducesUniqueValidPairs()
        {
            var chainEdges = new List<QueryGraphHyperEdge>
            {
                QueryGraphHyperEdge.CreateSimple("e01", 0, 1, 0.1),
                QueryGraphHyperEdge.CreateSimple("e12", 1, 2, 0.1)
            };

            var iter = new ConnectedSubgraphIterator(3, chainEdges);
            IReadOnlyList<ulong> subgraphs = iter.EnumerateConnectedSubgraphs();
            Assert.Equal(6, subgraphs.Count);
            Assert.True(iter.IsConnected(0b111UL));
            Assert.False(iter.IsConnected(0b101UL));
            Assert.Equal(2, iter.CountConnectedComponents(0b101UL));

            var pairs = iter.EnumerateConnectedComplementPairs().ToList();
            Assert.NotEmpty(pairs);
            foreach ((ulong left, ulong right) in pairs)
            {
                Assert.True(QueryGraphHyperEdge.AreDisjoint(left, right));
                Assert.True(iter.HasConnectingHyperEdge(left, right));
            }
        }

        [Fact]
        public void ConnectedSubgraphIterator_ValidationAndLimit_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectedSubgraphIterator(0, Array.Empty<QueryGraphHyperEdge>()));
            Assert.Throws<ArgumentException>(() => new ConnectedSubgraphIterator(
                2,
                new[] { QueryGraphHyperEdge.CreateSimple("oob", 0, 2, 0.1) }));

            var clique = new List<QueryGraphHyperEdge>
            {
                QueryGraphHyperEdge.CreateSimple("e01", 0, 1, 0.2),
                QueryGraphHyperEdge.CreateSimple("e12", 1, 2, 0.2),
                QueryGraphHyperEdge.CreateSimple("e02", 0, 2, 0.2)
            };
            var bounded = new ConnectedSubgraphIterator(3, clique, maxEnumeratedSubgraphs: 2);
            Assert.Throws<InvalidOperationException>(() => bounded.EnumerateConnectedSubgraphs());
        }

        [Fact]
        public void DpCcpGraphEnumerator_SingleAndMultiRelation_FindsOptimalPlan()
        {
            var single = new DpCcpGraphEnumerator(
                new[] { new RelationInfo(0, "Only", 500.0) },
                Array.Empty<QueryGraphHyperEdge>());
            DpCcpResult singleResult = single.EnumerateBestPlan();
            Assert.Equal("Only", singleResult.BestPlan.RelationName);
            Assert.Equal(1, singleResult.SubgraphsEvaluated);

            var relations = new[]
            {
                new RelationInfo(0, "Orders", 100_000.0),
                new RelationInfo(1, "Customers", 1_000.0),
                new RelationInfo(2, "Region", 10.0)
            };
            var edges = new[]
            {
                QueryGraphHyperEdge.CreateSimple("o_c", 0, 1, 0.001),
                QueryGraphHyperEdge.CreateSimple("c_r", 1, 2, 0.01)
            };

            var enumerator = new DpCcpGraphEnumerator(relations, edges);
            DpCcpResult result = enumerator.EnumerateBestPlan();
            Assert.Equal(0b111UL, result.BestPlan.Mask);
            Assert.True(result.ValidPlansConsidered >= 2);
            string formatted = DpCcpGraphEnumerator.FormatPlanTree(result.BestPlan);
            Assert.Contains("Orders", formatted);
            Assert.Contains("Region", formatted);
        }

        [Fact]
        public void DpCcpGraphEnumerator_DisconnectedGraph_Throws()
        {
            var relations = new[]
            {
                new RelationInfo(0, "A", 100.0),
                new RelationInfo(1, "B", 200.0)
            };
            var enumerator = new DpCcpGraphEnumerator(relations, Array.Empty<QueryGraphHyperEdge>());
            Assert.Throws<InvalidOperationException>(() => enumerator.EnumerateBestPlan());
        }

        [Fact]
        public void StarSchemaJoinPlanner_BitmapTransformAndRanking_Works()
        {
            var planner = new StarSchemaJoinPlanner(bitmapTransformThreshold: 0.2);
            var fact = new FactTableSpec(0, "SalesFact", 10_000_000.0, 1.0, 128.0);
            var dims = new[]
            {
                new DimensionSpec(1, "DateDim", 3_650.0, 0.1, 0.5),
                new DimensionSpec(2, "StoreDim", 200.0, 0.05, 0.2, IsPrimaryKeyLookup: true),
                new DimensionSpec(3, "PromoDim", 500.0, 1.0, 1.0)
            };

            Assert.True(planner.ShouldApplyBitmapStarTransform(fact, dims));
            StarSchemaPlan plan = planner.Plan(fact, dims, allowBitmapStarTransformation: true);
            Assert.True(plan.UsedBitmapStarTransform);
            Assert.Equal(3, plan.Steps.Count);
            Assert.Equal("StoreDim", plan.Steps[0].DimensionName);
            Assert.True(plan.TotalCost > 0.0);

            StarSchemaPlan noBitmap = planner.Plan(fact, dims, allowBitmapStarTransformation: false);
            Assert.False(noBitmap.UsedBitmapStarTransform);
            Assert.Throws<ArgumentException>(() => planner.Plan(fact, Array.Empty<DimensionSpec>()));
        }

        [Fact]
        public void ChainJoinCostModel_SpillAndBushyOptimization_Works()
        {
            var tightConfig = ChainCostConfig.Default with { MemoryBudgetBytes = 4096.0 };
            var tightModel = new ChainJoinCostModel(tightConfig);

            double hashCost = tightModel.EstimateOperatorCost(
                PhysicalJoinOperator.HashJoin, 10_000.0, 64.0, 5_000.0, 64.0, out double memBytes, out bool spills);
            Assert.True(spills);
            Assert.True(memBytes > tightConfig.MemoryBudgetBytes);
            Assert.True(hashCost > 0.0);

            var model = new ChainJoinCostModel();
            var relations = new[]
            {
                new RelationInfo(0, "R0", 50_000.0, 64.0),
                new RelationInfo(1, "R1", 50_000.0, 64.0),
                new RelationInfo(2, "R2", 500.0, 64.0),
                new RelationInfo(3, "R3", 500.0, 64.0)
            };
            var selectivities = new[] { 0.5, 0.01, 0.001 };

            ChainJoinPlanNode optimal = model.OptimizeChain(relations, selectivities);
            double speedup = model.ComputeSpeedupRatio(relations, selectivities);
            Assert.Equal(0, optimal.StartIndex);
            Assert.Equal(3, optimal.EndIndex);
            Assert.True(speedup >= 1.0);

            Assert.Throws<ArgumentException>(() => model.OptimizeChain(relations, new[] { 0.5 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => model.OptimizeChain(relations, new[] { 0.5, -0.1, 0.1 }));
        }
    }
}
