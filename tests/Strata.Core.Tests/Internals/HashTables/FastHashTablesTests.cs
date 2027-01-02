using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Internals.HashTables;
using Xunit;

namespace Strata.Core.Tests.Internals.HashTables;

public sealed class FastHashTablesTests
{
    private sealed class ConstantHashComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;
        public int GetHashCode(int obj) => 42;
    }

    [Fact]
    public void RobinHood_InsertLookupOverwriteAndResize()
    {
        var table = new RobinHoodOpenHashTable<int, string>(initialCapacity: 4, maxLoadFactor: 0.75);
        Assert.True(table.TryAdd(1, "one"));
        Assert.False(table.TryAdd(1, "ignored"));
        Assert.Equal("one", table[1]);
        Assert.False(table.Set(1, "ONE"));
        Assert.Equal("ONE", table[1]);

        for (int i = 2; i <= 50; i++)
        {
            Assert.True(table.Set(i, $"val-{i}"));
        }

        Assert.Equal(50, table.Count);
        Assert.True(table.ResizeCount > 0);
        Assert.True(table.LoadFactor <= 0.75);
        for (int i = 2; i <= 50; i++)
        {
            Assert.True(table.TryGetValue(i, out string? v));
            Assert.Equal($"val-{i}", v);
        }
    }

    [Fact]
    public void RobinHood_BackwardShiftDeletePreservesProbeChain()
    {
        var table = new RobinHoodOpenHashTable<int, int>(initialCapacity: 16, comparer: new ConstantHashComparer());
        for (int i = 0; i < 10; i++)
        {
            table.Set(i, i * 10);
        }

        Assert.True(table.Remove(0));
        Assert.True(table.Remove(3));
        Assert.False(table.Remove(99));
        Assert.Equal(8, table.Count);

        for (int i = 0; i < 10; i++)
        {
            if (i == 0 || i == 3)
            {
                Assert.False(table.ContainsKey(i));
            }
            else
            {
                Assert.Equal(i * 10, table[i]);
            }
        }

        RobinHoodProbeStats stats = table.GetProbeStats();
        Assert.Equal(8, stats.Count);
        Assert.True(stats.MaxProbeDistance >= 0);
        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.Equal(0, table.GetProbeStats().MaxProbeDistance);
    }

    [Fact]
    public void RobinHood_ErrorPaths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RobinHoodOpenHashTable<int, int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RobinHoodOpenHashTable<int, int>(16, 0.99));
        var table = new RobinHoodOpenHashTable<string, int>();
        Assert.Throws<KeyNotFoundException>(() => _ = table["missing"]);
        Assert.Throws<ArgumentNullException>(() => table.Set(null!, 1));
        Assert.Throws<ArgumentNullException>(() => table.Remove(null!));
        Assert.Throws<ArgumentNullException>(() => table.TryGetValue(null!, out _));
    }

    [Fact]
    public void SwissTable_InsertLookupDeleteAndGroupRehash()
    {
        var table = new SwissTableProbeLite<int, string>(initialCapacity: 8);
        Assert.Equal(SwissTableProbeLite<int, string>.GroupSize, table.Capacity);
        Assert.True(table.TryAdd(10, "ten"));
        Assert.False(table.TryAdd(10, "dup"));
        Assert.False(table.Insert(10, "TEN"));
        Assert.Equal("TEN", table.TryGetValue(10, out string? ten) ? ten : null);

        for (int i = 100; i < 180; i++)
        {
            Assert.True(table.Insert(i, $"v{i}"));
        }

        Assert.Equal(81, table.Count);
        for (int i = 100; i < 140; i++)
        {
            Assert.True(table.Remove(i));
        }

        Assert.Equal(41, table.Count);
        Assert.Equal(41, table.GetEntries().Count());
        Assert.False(table.Remove(999));

        table.Rehash(128);
        Assert.Equal(0, table.TombstoneCount);
        Assert.True(table.TryGetValue(179, out string? last));
        Assert.Equal("v179", last);

        table.Clear();
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void SwissTable_CollisionsAndErrorPaths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SwissTableProbeLite<int, int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SwissTableProbeLite<int, int>(8, 0.05));
        var table = new SwissTableProbeLite<int, int>(initialCapacity: 8, comparer: new ConstantHashComparer());
        for (int i = 0; i < 20; i++)
        {
            table.Insert(i, i + 1);
        }

        Assert.True(table.Remove(5));
        Assert.True(table.Remove(12));
        Assert.True(table.Insert(100, 101));
        Assert.Equal(19, table.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Rehash(1));
    }

    [Fact]
    public void LinearProbing_TombstoneReuseTrimAndStats()
    {
        var map = new LinearProbingKeyMap<int, string>(initialCapacity: 8, maxLoadFactor: 0.70);
        Assert.Null(map.Put(1, "a"));
        Assert.Equal("a", map.Put(1, "b"));
        Assert.False(map.TryAdd(1, "c"));
        Assert.Equal("b", map.GetOrAdd(1, _ => "never"));
        Assert.Equal("new", map.GetOrAdd(2, k => "new"));

        for (int i = 10; i < 60; i++)
        {
            map.Put(i, $"x{i}");
        }

        for (int i = 10; i < 55; i++)
        {
            Assert.True(map.Remove(i));
        }

        Assert.True(map.TombstoneCount > 0);
        map.TrimExcess();
        Assert.Equal(0, map.TombstoneCount);
        Assert.True(map.ContainsKey(59));

        map.ResetStats();
        Assert.True(map.TryGetValue(59, out _));
        Assert.Equal(1, map.LookupCount);
        Assert.True(map.AverageProbesPerLookup >= 1.0);
        Assert.Throws<ArgumentNullException>(() => map.GetOrAdd(1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LinearProbingKeyMap<int, int>(-1));
    }

    [Fact]
    public void Murmur3Hash64Mixer_MixUnmixAndVectors()
    {
        ulong[] samples = [0UL, 1UL, 42UL, 0xDEADBEEFCAFEBABEUL, ulong.MaxValue];
        foreach (ulong s in samples)
        {
            ulong mixed = Murmur3Hash64Mixer.Fmix64(s);
            Assert.Equal(s, Murmur3Hash64Mixer.Unmix64(mixed));
        }

        Assert.NotEqual(
            Murmur3Hash64Mixer.MixUInt64(123, seed: 1),
            Murmur3Hash64Mixer.MixUInt64(123, seed: 2));
        Assert.NotEqual(
            Murmur3Hash64Mixer.MixPair(1, 2),
            Murmur3Hash64Mixer.MixPair(2, 1));

        for (int len = 0; len <= 33; len++)
        {
            byte[] data = Enumerable.Range(0, len).Select(i => (byte)(i * 7 + 3)).ToArray();
            MurmurHash128 h128 = Murmur3Hash64Mixer.ComputeHash128(data, 0x1234UL);
            ulong h64 = Murmur3Hash64Mixer.ComputeHash64(data, 0x1234UL);
            Assert.Equal(h128.Low ^ h128.High, h64);
        }

        Assert.Equal(
            Murmur3Hash64Mixer.ComputeHash64(Encoding.UTF8.GetBytes("strata-sql")),
            Murmur3Hash64Mixer.ComputeStringHash64("strata-sql"));
        Assert.Throws<ArgumentNullException>(() => Murmur3Hash64Mixer.ComputeStringHash64(null!));

        ulong[] dst = new ulong[samples.Length];
        Murmur3Hash64Mixer.ComputeBatchHashes(samples, dst, 99UL);
        Assert.Equal(Murmur3Hash64Mixer.MixUInt64(samples[2], 99UL), dst[2]);
        Assert.Throws<ArgumentException>(() => Murmur3Hash64Mixer.ComputeBatchHashes(samples, new ulong[2]));
    }

    [Fact]
    public void WyHashFastDigest_LengthsCompositeAndBuilder()
    {
        int[] lengths = [0, 1, 2, 3, 4, 7, 8, 12, 16, 17, 32, 48, 49, 120, 300];
        var seen = new HashSet<ulong>();
        foreach (int len in lengths)
        {
            byte[] data = Enumerable.Range(0, len).Select(i => (byte)(i * 13 + 5)).ToArray();
            ulong h = WyHashFastDigest.Hash(data, 7UL);
            Assert.Equal(h, WyHashFastDigest.Hash(data, 7UL));
            Assert.True(seen.Add(h));
        }

        Assert.NotEqual(WyHashFastDigest.HashUInt64(99, 0), WyHashFastDigest.HashUInt64(99, 1));
        Assert.Equal(WyHashFastDigest.HashUInt64(42, 3), WyHashFastDigest.HashInt64(42, 3));
        Assert.Equal(
            WyHashFastDigest.Hash(Encoding.UTF8.GetBytes("query-engine")),
            WyHashFastDigest.HashString("query-engine"));
        Assert.Throws<ArgumentNullException>(() => WyHashFastDigest.HashString(null!));

        ulong c1 = WyHashFastDigest.HashComposite("ab"u8, "cd"u8, 5UL);
        ulong c2 = WyHashFastDigest.HashComposite("a"u8, "bcd"u8, 5UL);
        Assert.NotEqual(c1, c2);

        var builder = new WyHashFastDigest.DigestBuilder(11UL);
        builder.Update("hello "u8);
        builder.Update("world"u8);
        ulong d1 = builder.FinalizeDigest();
        Assert.Equal(11UL, builder.TotalLength);
        builder.Reset(11UL);
        builder.Update("hello "u8);
        builder.Update("world"u8);
        Assert.Equal(d1, builder.FinalizeDigest());

        var secret = WyHashFastDigest.MakeSecret(12345UL);
        Assert.NotEqual(secret.S0, secret.S1);
        Assert.NotEqual(secret.S2, secret.S3);
    }
}
