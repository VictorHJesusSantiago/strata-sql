using System;
using System.Linq;
using Strata.Core.Internals.Bitsets;
using Xunit;

namespace Strata.Core.Tests.Internals.Bitsets;

public sealed class BitsetOperationsTests
{
    [Fact]
    public void PopCountWordBitset_BasicMutationAndRanges_WorkCorrectly()
    {
        PopCountWordBitset bitset = new PopCountWordBitset(200);
        Assert.True(bitset.IsEmpty());
        Assert.Equal(4, bitset.WordCount);

        bitset.Set(0);
        bitset.Set(63);
        bitset.Set(64);
        bitset.Set(199);
        Assert.Equal(4, bitset.Cardinality());
        Assert.True(bitset.Test(64));
        Assert.False(bitset.Test(65));

        bitset.Flip(64);
        Assert.False(bitset.Test(64));
        bitset.SetRange(60, 75);
        Assert.Equal(77, bitset.Cardinality());
        bitset.ClearRange(62, 70);
        Assert.Equal(7, bitset.Cardinality());

        Assert.Equal(0, bitset.NextSetBit(0));
        Assert.Equal(60, bitset.NextSetBit(1));
        Assert.Equal(199, bitset.PreviousSetBit(250));
        Assert.Equal(134, bitset.PreviousSetBit(198));

        bitset.SetAll();
        Assert.True(bitset.IsFull());
        Assert.Equal(200, bitset.Cardinality());
        bitset.ClearAll();
        Assert.True(bitset.IsEmpty());
    }

    [Fact]
    public void PopCountWordBitset_BitwiseOperationsAndErrors_BehaveProperly()
    {
        PopCountWordBitset left = new PopCountWordBitset(128);
        PopCountWordBitset right = new PopCountWordBitset(128);
        left.SetRange(10, 40);
        right.SetRange(30, 40);

        Assert.Equal(20, left.IntersectionCardinality(right));
        Assert.Equal(60, left.UnionCardinality(right));

        PopCountWordBitset clone = left.Clone();
        clone.AndWith(right);
        Assert.Equal(20, clone.Cardinality());
        Assert.NotEqual(left, clone);
        Assert.Equal(left.Clone(), left);
        Assert.Equal(left.GetHashCode(), left.Clone().GetHashCode());

        PopCountWordBitset orCopy = left.Clone();
        orCopy.OrWith(right);
        Assert.Equal(60, orCopy.Cardinality());

        PopCountWordBitset xorCopy = left.Clone();
        xorCopy.XorWith(right);
        Assert.Equal(40, xorCopy.Cardinality());

        PopCountWordBitset diffCopy = left.Clone();
        diffCopy.AndNotWith(right);
        Assert.Equal(20, diffCopy.Cardinality());
        Assert.Equal(Enumerable.Range(10, 20).ToArray(), diffCopy.ToSetIndices());

        Assert.Throws<ArgumentOutOfRangeException>(() => new PopCountWordBitset(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => left.Set(128));
        Assert.Throws<ArgumentOutOfRangeException>(() => left.SetRange(120, 10));
        Assert.Throws<ArgumentException>(() => left.AndWith(new PopCountWordBitset(64)));
    }

    [Fact]
    public void SimdMaskScanner_WordsAndBytes_MatchExpectedResults()
    {
        ulong[] words = new ulong[] { 0b10101UL, 0UL, (1UL << 63) | 1UL, 0xFFUL };
        Assert.Equal(13, SimdMaskScanner.CountSetBits(words));
        Assert.Equal(0, SimdMaskScanner.FindFirstSetBit(words, 256));
        Assert.Equal(199, SimdMaskScanner.FindLastSetBit(words, 256));
        Assert.Equal(128, SimdMaskScanner.FindNextSetBit(words, 5, 256));
        Assert.Equal(-1, SimdMaskScanner.FindNextSetBit(words, 200, 256));

        Span<int> indices = stackalloc int[4];
        int written = SimdMaskScanner.CollectSetIndices(words, 256, indices);
        Assert.Equal(4, written);
        Assert.Equal(new[] { 0, 2, 4, 128 }, indices.ToArray());

        byte[] data = Enumerable.Range(0, 137).Select(i => (byte)(i % 17)).ToArray();
        Assert.Equal(9, SimdMaskScanner.CountEqualBytes(data, 0));

        int[] matches = new int[16];
        int matchCount = SimdMaskScanner.ScanEqualBytes(data, 0, matches);
        Assert.Equal(9, matchCount);
        Assert.Equal(0, matches[0]);
        Assert.Equal(136, matches[8]);

        int gtCount = SimdMaskScanner.ScanGreaterThanBytes(data, 15, matches);
        Assert.Equal(8, gtCount);

        ulong[] eqMask = new ulong[3];
        SimdMaskScanner.BuildEqualityMask(data, 0, eqMask);
        Assert.Equal(9, SimdMaskScanner.CountSetBits(eqMask));

        ulong[] other = new ulong[] { 0b01000UL, 0UL, 0UL, 0x01UL };
        Assert.True(SimdMaskScanner.HasAnyOverlap(words, other));
        Assert.Equal(1, SimdMaskScanner.ComputeBitwiseAndCardinality(words, other));
        Assert.Equal(14, SimdMaskScanner.ComputeBitwiseOrCardinality(words, other));

        ulong[] summary = new ulong[1];
        SimdMaskScanner.BuildActiveWordSummary(words, summary);
        Assert.Equal(0b1101UL, summary[0]);

        Assert.Throws<ArgumentException>(() => SimdMaskScanner.BuildEqualityMask(data, 0, new ulong[1]));
    }

    [Fact]
    public void FixedBitArrayAllocator_LifecycleBatchAndErrors_Work()
    {
        using FixedBitArrayAllocator allocator = new FixedBitArrayAllocator(slotCount: 10, bitsPerSlot: 130, useArrayPool: true);
        Assert.Equal(3, allocator.WordsPerSlot);
        Assert.Equal(10, allocator.FreeCount);
        Assert.Equal(10, allocator.FindLongestFreeRun());

        int s0 = allocator.Allocate();
        int s1 = allocator.Allocate();
        Assert.Equal(0, s0);
        Assert.Equal(1, s1);
        Assert.True(allocator.IsAllocated(s0));
        Assert.Equal(0.2, allocator.ComputeUtilization(), 5);

        allocator.SetBit(s0, 129);
        Assert.True(allocator.TestBit(s0, 129));
        allocator.ClearBit(s0, 129);
        Assert.False(allocator.TestBit(s0, 129));

        int[] batch = new int[4];
        allocator.AllocateBatch(batch);
        Assert.Equal(6, allocator.AllocatedCount);
        Assert.Equal(4, allocator.FindLongestFreeRun());

        Assert.Throws<InvalidOperationException>(() => allocator.AllocateBatch(new int[5]));
        Assert.Equal(6, allocator.AllocatedCount);

        allocator.Free(s0);
        Assert.False(allocator.IsAllocated(s0));
        Assert.Throws<InvalidOperationException>(() => allocator.Free(s0));
        Assert.Throws<InvalidOperationException>(() => allocator.GetWords(s0));

        allocator.Reset();
        Assert.Equal(0, allocator.AllocatedCount);
        Assert.Equal(10, allocator.FindLongestFreeRun());

        allocator.Dispose();
        Assert.True(allocator.IsDisposed);
        allocator.Dispose();
        Assert.Throws<ObjectDisposedException>(() => allocator.Allocate());
    }

    [Fact]
    public void CompressedEwahBitset_RunsAndLogicalOps_MatchDenseOracle()
    {
        CompressedEwahBitset a = new CompressedEwahBitset();
        a.AddStreamOfEmptyWords(value: false, 5);
        a.AddStreamOfEmptyWords(value: true, 3);
        a.AddWord(0b1011UL);

        Assert.Equal(3 * 64 + 3, a.Cardinality());

        CompressedEwahBitset b = new CompressedEwahBitset();
        b.Set(10);
        b.Set(320);
        b.Set(325);
        b.Set(512);
        b.Set(513);

        Assert.Equal(new[] { 10, 320, 325, 512, 513 }, b.ToSetIndices());
        Assert.Throws<ArgumentException>(() => b.Set(100));

        int[] setA = a.ToSetIndices();
        int[] setB = b.ToSetIndices();

        CompressedEwahBitset orResult = a.LogicalOr(b);
        CompressedEwahBitset andResult = a.LogicalAnd(b);
        CompressedEwahBitset xorResult = a.LogicalXor(b);

        Assert.Equal(setA.Union(setB).OrderBy(x => x).ToArray(), orResult.ToSetIndices());
        Assert.Equal(setA.Intersect(setB).OrderBy(x => x).ToArray(), andResult.ToSetIndices());
        Assert.Equal(
            setA.Union(setB).Except(setA.Intersect(setB)).OrderBy(x => x).ToArray(),
            xorResult.ToSetIndices());

        a.Clear();
        Assert.True(a.IsEmpty);
    }

    [Fact]
    public void BitRankSelectIndex_RankAndSelect_MatchBruteForceOracle()
    {
        const int bitLength = 1500;
        ulong[] words = new ulong[(bitLength + 63) / 64];
        bool[] oracle = new bool[bitLength];
        for (int i = 0; i < bitLength; i++)
        {
            bool bit = (i % 3 == 0) || (i % 7 == 0) || (i >= 600 && i < 650);
            oracle[i] = bit;
            if (bit)
            {
                words[i >> 6] |= 1UL << (i & 63);
            }
        }

        BitRankSelectIndex index = new BitRankSelectIndex(words, bitLength);
        Assert.True(index.VerifyIntegrity());
        Assert.Equal(oracle.Count(b => b), index.TotalOnes);
        Assert.Equal(oracle.Count(b => !b), index.TotalZeros);

        int runningOnes = 0;
        int runningZeros = 0;
        for (int i = 0; i < bitLength; i++)
        {
            Assert.Equal(oracle[i], index.GetBit(i));
            Assert.Equal(runningOnes, index.Rank1(i));
            Assert.Equal(runningZeros, index.Rank0(i));
            if (oracle[i])
            {
                Assert.Equal(i, index.Select1(runningOnes));
                runningOnes++;
            }
            else
            {
                Assert.Equal(i, index.Select0(runningZeros));
                runningZeros++;
            }
        }

        Assert.Equal(index.TotalOnes, index.Rank1(bitLength));
        Assert.Equal(50, index.Rank1Range(600, 650));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Rank1(bitLength + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Select1(index.TotalOnes));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Select0(index.TotalZeros));
        Assert.Throws<ArgumentOutOfRangeException>(() => BitRankSelectIndex.SelectInWord(0UL, 0));
    }
}
