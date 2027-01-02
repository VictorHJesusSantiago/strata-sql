using System;
using System.Collections.Generic;
using Strata.Core.Execution.Exchange;
using Xunit;

namespace Strata.Core.Tests.Execution.Exchange
{
    public sealed class ParallelExchangeTests
    {
        [Fact]
        public void HashPartitionExchange_RoutesDeterministicallyAndTracksSkew()
        {
            var exchange = new HashPartitionExchange<string>(4, s => s);
            var inputs = new[] { "alpha", "beta", "gamma", "delta", "alpha", "beta", "epsilon", "zeta" };
            IReadOnlyList<int> assigned = exchange.RouteRange(inputs);

            Assert.Equal(inputs.Length, assigned.Count);
            Assert.Equal(assigned[0], assigned[4]);
            Assert.Equal(assigned[1], assigned[5]);
            Assert.Equal(inputs.Length, exchange.TotalRouted);

            PartitionExchangeStats stats = exchange.GetStats();
            Assert.Equal(4, stats.PartitionCount);
            Assert.Equal(inputs.Length, stats.TotalRouted);
            Assert.True(stats.SkewRatio >= 1.0);

            IReadOnlyList<IReadOnlyList<string>> drained = exchange.DrainAll();
            int totalDrained = 0;
            foreach (IReadOnlyList<string> part in drained)
            {
                totalDrained += part.Count;
            }
            Assert.Equal(inputs.Length, totalDrained);
        }

        [Fact]
        public void HashPartitionExchange_NullStrategiesAndBackpressureWork()
        {
            var rrExchange = new HashPartitionExchange<string?>(3, s => s, maxBufferSize: 2, nullStrategy: NullPartitionStrategy.NullRoundRobin);
            Assert.Equal(0, rrExchange.Route(null));
            Assert.Equal(1, rrExchange.Route(null));
            Assert.Equal(2, rrExchange.Route(null));
            Assert.Equal(3, rrExchange.TotalNullKeys);

            var zeroExchange = new HashPartitionExchange<string?>(2, s => s, maxBufferSize: 1, nullStrategy: NullPartitionStrategy.NullToZero);
            Assert.True(zeroExchange.TryRoute(null, out int firstPart));
            Assert.Equal(0, firstPart);
            Assert.True(zeroExchange.IsPartitionFull(0));
            Assert.False(zeroExchange.TryRoute(null, out _));
            Assert.Throws<InvalidOperationException>(() => zeroExchange.Route(null));

            zeroExchange.Complete();
            Assert.True(zeroExchange.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => zeroExchange.Route("late"));
        }

        [Fact]
        public void HashPartitionExchange_ValidatesArguments()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new HashPartitionExchange<int>(0, x => x));
            Assert.Throws<ArgumentOutOfRangeException>(() => new HashPartitionExchange<int>(2, x => x, maxBufferSize: 0));
            Assert.Throws<ArgumentNullException>(() => new HashPartitionExchange<int>(2, null!));

            var ex = new HashPartitionExchange<int>(2, x => x);
            Assert.Throws<ArgumentOutOfRangeException>(() => ex.DrainPartition(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => ex.GetBufferedCount(2));
        }

        [Fact]
        public void RoundRobinMorselSplitter_SplitsDispatchesAndSteals()
        {
            var splitter = new RoundRobinMorselSplitter<int>(workerCount: 3, morselSize: 2);
            int accepted = splitter.AppendRange(new[] { 1, 2, 3, 4, 5, 6, 7 });
            Assert.Equal(7, accepted);
            Assert.Equal(1, splitter.StagingCount);
            Assert.Equal(3, splitter.TotalMorselsEmitted);

            splitter.Complete();
            Assert.True(splitter.IsCompleted);
            Assert.Equal(4, splitter.TotalMorselsEmitted);
            Assert.Equal(7, splitter.TotalRowsEmitted);
            Assert.Equal(new[] { 2, 1, 1 }, splitter.GetWorkerQueueDepths());

            Assert.True(splitter.TryStealMorsel(2, out ExchangeMorsel<int>? stolen));
            Assert.NotNull(stolen);
            Assert.Equal(1, splitter.StealCount);
            Assert.Throws<InvalidOperationException>(() => splitter.Append(8));
        }

        [Fact]
        public void RoundRobinMorselSplitter_EnforcesBackpressureAndValidates()
        {
            var splitter = new RoundRobinMorselSplitter<int>(workerCount: 2, morselSize: 2, maxQueuedMorselsPerWorker: 1, throwOnFull: false);
            Assert.Equal(4, splitter.AppendRange(new[] { 1, 2, 3, 4 }));
            Assert.False(splitter.Append(5) && splitter.Append(6));
            Assert.Equal(1, splitter.OverflowRejections);

            Assert.True(splitter.TryDequeueMorsel(0, out ExchangeMorsel<int>? first));
            Assert.Equal(new[] { 1, 2 }, first!.Rows);
            Assert.True(splitter.Flush());
            Assert.Equal(1, splitter.GetWorkerQueueDepths()[0]);

            Assert.Throws<ArgumentOutOfRangeException>(() => new RoundRobinMorselSplitter<int>(0, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RoundRobinMorselSplitter<int>(2, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => splitter.DrainWorker(5));
        }

        [Fact]
        public void GatherOrderPreservingMerge_StallsOnBlockedStreamAndMergesSorted()
        {
            var merge = new GatherOrderPreservingMerge<int>(streamCount: 3, deduplicate: true);
            merge.PushBatch(0, new[] { 1, 4, 7 });
            merge.PushBatch(1, new[] { 2, 4, 9 });

            Assert.Equal(new[] { 2 }, merge.GetBlockedStreamIds());
            Assert.False(merge.TryMergeNext(out _));
            Assert.False(merge.PeekMinimum(out _));

            merge.PushBatch(2, new[] { 0, 4, 10 });
            Assert.True(merge.PeekMinimum(out int peeked));
            Assert.Equal(0, peeked);

            merge.CompleteAll();
            IReadOnlyList<int> output = merge.MergeAvailable();
            Assert.Equal(new[] { 0, 1, 2, 4, 7, 9, 10 }, output);
            Assert.Equal(2, merge.TotalDuplicatesSkipped);
            Assert.True(merge.IsExhausted);
        }

        [Fact]
        public void GatherOrderPreservingMerge_DescendingAndOutOfOrderValidation()
        {
            var desc = new GatherOrderPreservingMerge<int>(2, ascending: false);
            desc.PushBatch(0, new[] { 10, 5, 1 });
            desc.PushBatch(1, new[] { 8, 6, 2 });
            desc.CompleteAll();
            Assert.Equal(new[] { 10, 8, 6, 5, 2, 1 }, desc.MergeAvailable());

            var checkedMerge = new GatherOrderPreservingMerge<int>(1, validateStreamOrder: true);
            checkedMerge.PushItem(0, 5);
            Assert.Throws<InvalidOperationException>(() => checkedMerge.PushItem(0, 3));
            checkedMerge.CompleteStream(0);
            Assert.Throws<InvalidOperationException>(() => checkedMerge.PushItem(0, 9));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GatherOrderPreservingMerge<int>(0));
        }

        [Fact]
        public void BroadcastExchangeEmitter_FansOutFiltersAndHandlesClose()
        {
            var emitter = new BroadcastExchangeEmitter<int>(consumerCount: 3, maxBacklogPerConsumer: 3);
            emitter.RegisterFilter(1, x => x % 2 == 0);

            Assert.Equal(3, emitter.EmitRange(new[] { 1, 2, 3 }));
            Assert.Equal(3, emitter.TotalBroadcastEvents);
            Assert.Equal(7, emitter.TotalFanOutDeliveries);
            Assert.False(emitter.TryEmit(4));
            Assert.Equal(1, emitter.BackpressureRejections);

            emitter.CloseConsumer(2);
            Assert.Equal(2, emitter.ActiveConsumerCount);
            Assert.Equal(0, emitter.GetConsumerMetrics(2).CurrentBacklog);

            IReadOnlyList<int> c0 = emitter.ConsumeBatch(0, 2);
            Assert.Equal(new[] { 1, 2 }, c0);
            Assert.True(emitter.TryConsume(1, out int even));
            Assert.Equal(2, even);
            Assert.Equal(2, emitter.GetConsumerMetrics(1).FilteredOutCount);

            emitter.Complete();
            Assert.Throws<InvalidOperationException>(() => emitter.Emit(10));
        }

        [Fact]
        public void AdaptiveMorselBalancer_AdaptsSizeTapersTailAndPicksStealDonor()
        {
            var balancer = new AdaptiveMorselBalancer(workerCount: 3, minMorselSize: 16, maxMorselSize: 1024, initialMorselSize: 128, targetLatencyMs: 10.0);
            balancer.RecordCompletion(0, 1000, 10.0);
            balancer.RecordCompletion(1, 50, 10.0);
            Assert.True(balancer.RecommendMorselSize(0) > balancer.RecommendMorselSize(1));

            int remaining = 100;
            Assert.True(balancer.TryAssignNextMorsel(0, ref remaining, out int assigned));
            Assert.InRange(assigned, 16, 100);
            Assert.Equal(100 - assigned, remaining);

            int donor = balancer.EvaluateStealCandidate(0, new[] { 0, 5, 2 });
            Assert.Equal(2, donor);
            balancer.RecordSteal(0, donor);
            Assert.Equal(1, balancer.GetWorkerSnapshot(0).StealWins);
            Assert.Equal(1, balancer.GetWorkerSnapshot(2).StealDonations);
            Assert.True(balancer.ComputeLoadImbalanceFactor() > 1.0);

            Assert.Throws<ArgumentOutOfRangeException>(() => balancer.RecordCompletion(0, -1, 5.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => balancer.RecordCompletion(0, 10, double.NaN));
            Assert.Throws<ArgumentException>(() => balancer.RecordSteal(1, 1));
            Assert.Throws<ArgumentException>(() => balancer.EvaluateStealCandidate(0, new[] { 1, 2 }));
        }
    }
}
