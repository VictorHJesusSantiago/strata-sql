using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Columnar.Exec;
using Xunit;

namespace Strata.Core.Tests.Columnar.Exec
{
    public sealed class ColumnarExecTests
    {
        [Fact]
        public void SelectionVectorMask_ConstructsAndManipulatesBits()
        {
            SelectionVectorMask mask = new SelectionVectorMask(130, false);
            Assert.True(mask.IsEmpty);
            Assert.False(mask.IsFull);
            Assert.Equal(0.0, mask.Selectivity);

            Assert.True(mask.Select(0));
            Assert.False(mask.Select(0));
            Assert.True(mask.Select(64));
            Assert.True(mask.Select(129));
            Assert.Equal(3, mask.SelectedCount);
            Assert.True(mask.IsSelected(64));
            Assert.False(mask.IsSelected(65));

            Assert.True(mask.Deselect(64));
            Assert.False(mask.Deselect(64));
            Assert.Equal(new[] { 0, 129 }, mask.ToList());
        }

        [Fact]
        public void SelectionVectorMask_SetOperationsAndCompact()
        {
            SelectionVectorMask a = SelectionVectorMask.FromIndices(10, new[] { 1, 3, 5, 3, 7 });
            SelectionVectorMask b = SelectionVectorMask.FromIndices(10, new[] { 3, 4, 5, 8 });

            Assert.Equal(new[] { 3, 5 }, a.Intersect(b).ToList());
            Assert.Equal(new[] { 1, 3, 4, 5, 7, 8 }, a.Union(b).ToList());
            Assert.Equal(new[] { 1, 7 }, a.Difference(b).ToList());
            Assert.Equal(new[] { 0, 2, 4, 6, 8, 9 }, a.Invert().ToList());

            int[] source = Enumerable.Range(10, 10).ToArray();
            int[] dest = new int[4];
            int count = a.Compact(source, dest);
            Assert.Equal(4, count);
            Assert.Equal(new[] { 11, 13, 15, 17 }, dest);

            Assert.Equal(new[] { 0, 2 }, a.Slice(3, 4).ToList());
        }

        [Fact]
        public void SelectionVectorMask_FromBitmaskAndValidationErrors()
        {
            ulong[] words = new ulong[] { 0b1011UL, ulong.MaxValue };
            SelectionVectorMask fromBits = SelectionVectorMask.FromBitmask(68, words);
            Assert.Equal(7, fromBits.SelectedCount);
            Assert.True(fromBits.IsSelected(67));

            Assert.Throws<ArgumentOutOfRangeException>(() => new SelectionVectorMask(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => fromBits.Select(68));
            Assert.Throws<ArgumentException>(() => SelectionVectorMask.FromBitmask(130, words));
            Assert.Throws<ArgumentException>(() => fromBits.Intersect(new SelectionVectorMask(10)));
        }

        [Fact]
        public void VectorizedCompareKernel_ComparesInt64AndRanges()
        {
            long[] values = Enumerable.Range(0, 19).Select(x => (long)x * 2).ToArray();
            bool[] output = new bool[values.Length];

            int geCount = VectorizedCompareKernel.CompareInt64(values, 20, CompareOp.GreaterThanOrEqual, output);
            Assert.Equal(9, geCount);
            Assert.False(output[9]);
            Assert.True(output[10]);

            SelectionVectorMask range = VectorizedCompareKernel.CompareInt64RangeToMask(values, 6, 14, inclusiveLow: true, inclusiveHigh: false);
            Assert.Equal(new[] { 3, 4, 5, 6 }, range.ToList());

            long[] other = Enumerable.Range(0, 19).Select(x => (long)x + 10).ToArray();
            bool[] colOut = new bool[values.Length];
            int ltCount = VectorizedCompareKernel.CompareInt64Columns(values, other, CompareOp.LessThan, colOut);
            Assert.Equal(10, ltCount);
        }

        [Fact]
        public void VectorizedCompareKernel_HandlesDoubleNaNAndErrors()
        {
            double[] values = new[] { 1.0, double.NaN, 3.5, 5.0, 2.0, double.NaN, 7.0 };
            bool[] output = new bool[values.Length];

            int gtCount = VectorizedCompareKernel.CompareDouble(values, 3.0, CompareOp.GreaterThan, output);
            Assert.Equal(3, gtCount);
            Assert.False(output[1]);
            Assert.True(output[2]);

            SelectionVectorMask active = SelectionVectorMask.FromIndices(values.Length, new[] { 0, 2, 3 });
            SelectionVectorMask masked = VectorizedCompareKernel.CompareDoubleToMask(values, 3.5, CompareOp.Equal, active);
            Assert.Equal(new[] { 2 }, masked.ToList());

            Assert.Throws<ArgumentException>(() => VectorizedCompareKernel.CompareInt64(new long[4], 1, CompareOp.Equal, new bool[2]));
            Assert.Throws<ArgumentException>(() => VectorizedCompareKernel.CompareInt64RangeToMask(new long[4], 10, 5));
        }

        [Fact]
        public void VectorizedArithmeticKernel_ExecutesVectorOpsAndNulls()
        {
            long[] left = new long[] { 10, 20, 30, 40, 50, 60, 70, 80, 90 };
            long[] right = new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            long[] outLong = new long[left.Length];

            Assert.Equal(left.Length, VectorizedArithmeticKernel.ApplyInt64(left, right, ArithmeticOp.Add, outLong));
            Assert.Equal(11, outLong[0]);
            Assert.Equal(99, outLong[8]);

            Assert.Equal(left.Length, VectorizedArithmeticKernel.ApplyInt64Scalar(left, 10, ArithmeticOp.Divide, outLong));
            Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, outLong);

            double[] a = new[] { 2.0, 3.0, 4.0, 5.0, 6.0 };
            double[] b = new[] { 10.0, 20.0, 30.0, 40.0, 50.0 };
            double[] c = new[] { 1.0, 2.0, 3.0, 4.0, 5.0 };
            double[] fma = new double[a.Length];
            VectorizedArithmeticKernel.FusedMultiplyAdd(a, b, c, fma);
            Assert.Equal(new[] { 21.0, 62.0, 123.0, 204.0, 305.0 }, fma);

            bool[] leftNulls = new[] { false, true, false, false, false };
            bool[] rightNulls = new[] { false, false, false, true, false };
            bool[] outNulls = new bool[a.Length];
            double[] outDouble = new double[a.Length];
            int nonNull = VectorizedArithmeticKernel.ApplyDoubleWithNulls(a, leftNulls, b, rightNulls, ArithmeticOp.Multiply, outDouble, outNulls);
            Assert.Equal(3, nonNull);
            Assert.True(outNulls[1]);
            Assert.True(outNulls[3]);
            Assert.Equal(120.0, outDouble[2]);

            Assert.Throws<OverflowException>(() => VectorizedArithmeticKernel.ApplyInt64Checked(new[] { long.MaxValue }, new[] { 1L }, ArithmeticOp.Add, new long[1]));
            Assert.Throws<DivideByZeroException>(() => VectorizedArithmeticKernel.ApplyInt64(new[] { 5L }, new[] { 0L }, ArithmeticOp.Divide, new long[1]));
        }

        [Fact]
        public void DictionaryFilterKernel_FiltersAndCountsWithoutMaterializing()
        {
            string[] dict = new[] { "alpha", "beta", "gamma", "apricot", "Alpha" };
            int[] codes = new[] { 0, 1, 2, 0, 3, 4, 1, 2 };

            SelectionVectorMask eq = DictionaryFilterKernel.FilterEquals(dict, codes, "alpha", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new[] { 0, 3, 5 }, eq.ToList());

            SelectionVectorMask inSet = DictionaryFilterKernel.FilterInSet(dict, codes, new[] { "beta", "gamma" });
            Assert.Equal(new[] { 1, 2, 6, 7 }, inSet.ToList());

            SelectionVectorMask prefix = DictionaryFilterKernel.FilterPrefix(dict, codes, "ap");
            Assert.Equal(new[] { 4 }, prefix.ToList());

            SelectionVectorMask range = DictionaryFilterKernel.FilterRange(dict, codes, "alpha", "beta", inclusiveLow: true, inclusiveHigh: true);
            Assert.Equal(new[] { 0, 1, 3, 4, 6 }, range.ToList());

            Dictionary<string, int> counts = DictionaryFilterKernel.CountMatchesByValue(dict, codes, inSet);
            Assert.Equal(2, counts["beta"]);
            Assert.Equal(2, counts["gamma"]);

            int[] withNulls = new[] { 0, -1, 2, -1, 1 };
            SelectionVectorMask nullMask = DictionaryFilterKernel.FilterWithNullCode(dict, withNulls, nullCode: -1, s => s.StartsWith('g'), includeNulls: true);
            Assert.Equal(new[] { 1, 2, 3 }, nullMask.ToList());

            Assert.Throws<ArgumentOutOfRangeException>(() => DictionaryFilterKernel.FilterEquals(dict, new[] { 99 }, "alpha"));
        }

        [Fact]
        public void VectorizedTopNCollector_CollectsAscendingDescendingAndMerges()
        {
            VectorizedTopNCollector<int, string> minCollector = new VectorizedTopNCollector<int, string>(3, descending: false);
            minCollector.OfferBatch(new[] { 50, 10, 40, 5, 30, 20 }, new[] { "e", "b", "d", "a", "c", "f" });
            Assert.True(minCollector.TryPeekBoundary(out int boundaryKey, out _));
            Assert.Equal(20, boundaryKey);
            Assert.Equal(new[] { 5, 10, 20 }, minCollector.SnapshotSorted().Select(x => x.Key).ToArray());

            VectorizedTopNCollector<int, string> partA = new VectorizedTopNCollector<int, string>(3, descending: true);
            VectorizedTopNCollector<int, string> partB = new VectorizedTopNCollector<int, string>(3, descending: true);
            partA.OfferBatch(new[] { 1, 9, 3, 7 }, new[] { "a", "b", "c", "d" });
            partB.OfferBatch(new[] { 2, 10, 4, 8 }, new[] { "e", "f", "g", "h" });
            partA.MergeFrom(partB);
            Assert.Equal(new[] { 10, 9, 8 }, partA.DrainSorted().Select(x => x.Key).ToArray());
            Assert.Equal(0, partA.Count);

            double[] keys = new[] { 4.2, double.NaN, 1.1, 9.8, 2.5, 7.3 };
            SelectionVectorMask mask = SelectionVectorMask.FromIndices(keys.Length, new[] { 0, 1, 2, 4, 5 });
            int[] topIdx = TopNHelper.SelectTopIndices(keys, limit: 2, descending: true, mask: mask);
            Assert.Equal(new[] { 5, 0 }, topIdx);

            Assert.Throws<ArgumentOutOfRangeException>(() => new VectorizedTopNCollector<int, int>(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => TopNHelper.SelectTopIndices(keys, 0));
        }
    }
}
