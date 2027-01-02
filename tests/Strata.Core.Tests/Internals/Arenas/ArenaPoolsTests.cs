using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Internals.Arenas;
using Xunit;

namespace Strata.Core.Tests.Internals.Arenas;

public sealed class ArenaPoolsTests
{
    [Fact]
    public void BumpPointerArena_AllocatesWithAlignmentAndRollsOverChunks()
    {
        using var arena = new BumpPointerArena(defaultChunkSize: 32, maxTotalBytes: 128);

        Span<byte> first = arena.Allocate(3, alignment: 1);
        first[0] = 10;
        first[1] = 20;
        first[2] = 30;

        Span<byte> aligned = arena.Allocate(8, alignment: 8);
        Assert.Equal(8, aligned.Length);
        Assert.Equal(11, arena.BytesAllocated);
        Assert.Equal(16, 32 - arena.ActiveChunkRemaining);

        Span<byte> rollover = arena.AllocateZeroed(24, alignment: 8);
        Assert.Equal(2, arena.ChunkCount);
        Assert.All(rollover.ToArray(), b => Assert.Equal(0, b));

        ReadOnlySpan<byte> copied = arena.CopyUtf8("strata-sql");
        Assert.Equal("strata-sql", Encoding.UTF8.GetString(copied));
        Assert.True(arena.Allocate(0).IsEmpty);
        Assert.True(arena.CopyOf(ReadOnlySpan<byte>.Empty).IsEmpty);
    }

    [Fact]
    public void BumpPointerArena_CheckpointsScopesResetAndTrimExcessWork()
    {
        using var arena = new BumpPointerArena(defaultChunkSize: 32);

        ArenaCheckpoint checkpoint = arena.Save();
        arena.Allocate(20, alignment: 1);
        arena.Allocate(24, alignment: 1);
        Assert.Equal(2, arena.ChunkCount);

        using (BumpPointerArena.ArenaScope scope = arena.CreateScope())
        {
            arena.Allocate(30, alignment: 1);
            Assert.Equal(3, arena.ChunkCount);
        }

        Assert.Equal(3, arena.ChunkCount);
        Assert.Equal(1, arena.TrimExcess());
        Assert.Equal(2, arena.ChunkCount);

        arena.Restore(checkpoint);
        Assert.Equal(0, arena.BytesAllocated);
        Assert.Equal(1, arena.TrimExcess());

        arena.Allocate(40, alignment: 1);
        Assert.Equal(2, arena.ChunkCount);
        arena.Reset(retainExtraChunks: false);
        Assert.Equal(1, arena.ChunkCount);
        Assert.Equal(0, arena.BytesAllocated);
    }

    [Fact]
    public void BumpPointerArena_ValidatesArgumentsBudgetAndDisposedState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BumpPointerArena(defaultChunkSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BumpPointerArena(defaultChunkSize: 64, maxTotalBytes: 32));

        var arena = new BumpPointerArena(defaultChunkSize: 32, maxTotalBytes: 48);
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Allocate(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Allocate(4, alignment: 3));
        Assert.Throws<InvalidOperationException>(() => arena.Allocate(64, alignment: 1));
        Assert.Throws<ArgumentNullException>(() => arena.CopyUtf8(null!));

        arena.Dispose();
        Assert.True(arena.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => arena.Allocate(4));
        Assert.Throws<ObjectDisposedException>(() => arena.Reset());
    }

    [Fact]
    public void StringInterningTable_InternsStringsAndSpansWithCaseSensitivity()
    {
        var table = new StringInterningTable(initialCapacity: 4, comparison: StringComparison.OrdinalIgnoreCase);

        string s1 = table.InternWithId("CustomerId", out int id1);
        string s2 = table.InternWithId("customerid".AsSpan(), out int id2);
        string s3 = table.Intern("ORDER_ID");

        Assert.Same(s1, s2);
        Assert.Equal(id1, id2);
        Assert.Equal("CustomerId", table.GetById(id1));
        Assert.Equal("ORDER_ID", s3);
        Assert.True(table.Contains("CUSTOMERID".AsSpan()));
        Assert.True(table.TryGetId("order_id", out int orderId));
        Assert.Equal(1, orderId);
        Assert.Equal(1, table.Hits);
        Assert.Equal(2, table.Misses);
        Assert.Equal(1.0 / 3.0, table.HitRate, precision: 6);
    }

    [Fact]
    public void StringInterningTable_ResizesTracksFrequencyAndEnforcesLimits()
    {
        var table = new StringInterningTable(initialCapacity: 4, maxEntries: 12);

        for (int i = 0; i < 12; i++)
        {
            Assert.True(table.TryIntern($"col_{i}".AsSpan(), out _, out int id));
            Assert.Equal(i, id);
        }

        Assert.False(table.TryIntern("overflow".AsSpan(), out _, out int failId));
        Assert.Equal(-1, failId);
        Assert.Throws<InvalidOperationException>(() => table.Intern("overflow"));

        table.Intern("col_3");
        table.Intern("col_3");
        table.Intern("col_7");

        IReadOnlyList<KeyValuePair<string, int>> top = table.GetMostFrequent(2);
        Assert.Equal(2, top.Count);
        Assert.Equal("col_3", top[0].Key);
        Assert.Equal(3, top[0].Value);
        Assert.Equal("col_7", top[1].Key);
        Assert.Equal(2, top[1].Value);

        Assert.Throws<ArgumentNullException>(() => table.Intern((string)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetById(99));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetMostFrequent(-1));
        Assert.Throws<ArgumentException>(() => new StringInterningTable(comparison: StringComparison.CurrentCulture));

        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.Equal(0, table.Hits);
        Assert.Equal(0, table.Misses);
    }

    [Fact]
    public void PooledArrayRecycler_ReusesBucketsClearsAndSupportsScopedLeases()
    {
        using var pool = new PooledArrayRecycler<int>(minBucketSize: 16, maxBucketSize: 64, maxArraysPerBucket: 2, clearOnReturn: true);

        Assert.Empty(pool.Rent(0));

        int[] rented = pool.Rent(17);
        Assert.Equal(32, rented.Length);
        rented[0] = 99;
        rented[10] = 42;
        pool.Return(rented);

        using (PooledArrayRecycler<int>.Lease lease = pool.RentScoped(20))
        {
            Assert.Same(rented, lease.Array);
            Assert.Equal(0, lease.Array[0]);
            Assert.Equal(0, lease.Array[10]);
            Assert.Equal(20, lease.Span.Length);
            lease.Span[0] = 7;
        }

        PoolStats stats = pool.GetStats();
        Assert.Equal(1, stats.Hits);
        Assert.Equal(1, stats.Misses);
        Assert.Equal(2, stats.Returns);
        Assert.Equal(1, stats.RetainedArrays);
        Assert.Equal(32, stats.RetainedElements);

        int[] oversized = pool.Rent(128);
        Assert.Equal(128, oversized.Length);
        pool.Return(oversized);
        pool.Return(new int[20]);
        Assert.Equal(2, pool.GetStats().DroppedReturns);
        Assert.Equal(1, pool.GetStats().OversizedAllocations);
    }

    [Fact]
    public void PooledArrayRecycler_TrimsClearsAndValidatesErrors()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PooledArrayRecycler<byte>(minBucketSize: 15));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PooledArrayRecycler<byte>(minBucketSize: 64, maxBucketSize: 32));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PooledArrayRecycler<byte>(maxArraysPerBucket: 0));

        var pool = new PooledArrayRecycler<byte>(minBucketSize: 16, maxBucketSize: 32, maxArraysPerBucket: 3);
        byte[] a = pool.Rent(16);
        byte[] b = pool.Rent(16);
        byte[] c = pool.Rent(16);
        pool.Return(a);
        pool.Return(b);
        pool.Return(c);

        Assert.Equal(2, pool.Trim(1));
        Assert.Equal(1, pool.GetStats().RetainedArrays);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Trim(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1));
        Assert.Throws<ArgumentNullException>(() => pool.Return(null!));

        pool.Clear();
        Assert.Equal(0, pool.GetStats().RetainedArrays);

        pool.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(16));
    }

    [Fact]
    public void ByteSliceRingQueue_HandlesFifoWrapAroundPeekAndUndersizedBuffers()
    {
        var queue = new ByteSliceRingQueue(initialCapacity: 24, maxCapacity: 24, autoGrow: false);

        queue.Enqueue(new byte[] { 1, 2, 3, 4, 5, 6 });
        queue.Enqueue(new byte[] { 7, 8, 9, 10 });
        Assert.Equal(2, queue.Count);
        Assert.Equal(18, queue.UsedBytes);
        Assert.False(queue.TryEnqueue(new byte[] { 11, 12, 13 }));

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, queue.Dequeue());

        byte[] wrapped = { 21, 22, 23, 24, 25, 26, 27 };
        queue.Enqueue(wrapped);

        Span<byte> tooSmall = stackalloc byte[2];
        Assert.False(queue.TryDequeue(tooSmall, out int needed));
        Assert.Equal(4, needed);
        Assert.Equal(2, queue.Count);

        Assert.True(queue.TryPeekLength(out int peekLen));
        Assert.Equal(4, peekLen);

        Span<byte> peekBuf = stackalloc byte[8];
        Assert.True(queue.TryPeek(peekBuf, out int peekWritten));
        Assert.Equal(4, peekWritten);
        Assert.Equal(new byte[] { 7, 8, 9, 10 }, peekBuf.Slice(0, peekWritten).ToArray());

        Assert.Equal(new byte[] { 7, 8, 9, 10 }, queue.Dequeue());
        Assert.Equal(wrapped, queue.Dequeue());
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void ByteSliceRingQueue_AutoGrowsAndValidatesErrors()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ByteSliceRingQueue(initialCapacity: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ByteSliceRingQueue(initialCapacity: 32, maxCapacity: 16));

        var queue = new ByteSliceRingQueue(initialCapacity: 16, maxCapacity: 64, autoGrow: true);
        queue.Enqueue(Encoding.UTF8.GetBytes("alpha"));
        queue.Enqueue(Encoding.UTF8.GetBytes("beta-gamma-delta"));
        queue.Enqueue(ReadOnlySpan<byte>.Empty);

        Assert.True(queue.Capacity >= 32);
        Assert.Equal("alpha", Encoding.UTF8.GetString(queue.Dequeue()));
        Assert.Equal("beta-gamma-delta", Encoding.UTF8.GetString(queue.Dequeue()));
        Assert.Empty(queue.Dequeue());

        Assert.Throws<InvalidOperationException>(() => queue.Dequeue());
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(new byte[80]));

        queue.Enqueue(new byte[] { 1, 2 });
        queue.Clear();
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.UsedBytes);
    }

    [Fact]
    public void ZeroCopySpanReader_ReadsPrimitivesVarintsAndStrings()
    {
        byte[] buffer = new byte[128];
        int pos = 0;

        buffer[pos++] = 0x5A;
        buffer[pos++] = 1;
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(pos), -1234);
        pos += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(pos), 54321);
        pos += 2;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos), -123456789);
        pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(pos), 0xDEADBEEF);
        pos += 4;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(pos), long.MinValue + 42);
        pos += 8;
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos), ulong.MaxValue - 7);
        pos += 8;
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(pos), 3.5f);
        pos += 4;
        BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(pos), -123.75);
        pos += 8;

        // VarUInt64 = 300 (0xAC, 0x02)
        buffer[pos++] = 0xAC;
        buffer[pos++] = 0x02;
        // ZigZag VarInt64 = -1 -> encoded 1
        buffer[pos++] = 0x01;
        // Length-prefixed UTF-8 string "strata"
        byte[] strBytes = Encoding.UTF8.GetBytes("strata");
        buffer[pos++] = (byte)strBytes.Length;
        strBytes.CopyTo(buffer.AsSpan(pos));
        pos += strBytes.Length;
        // Null-terminated "ok\0"
        buffer[pos++] = (byte)'o';
        buffer[pos++] = (byte)'k';
        buffer[pos++] = 0x00;

        var reader = new ZeroCopySpanReader(buffer.AsSpan(0, pos));
        Assert.True(reader.PeekByte(out byte peeked));
        Assert.Equal(0x5A, peeked);
        Assert.Equal(0x5A, reader.ReadByte());
        Assert.True(reader.ReadBoolean());
        Assert.Equal((short)-1234, reader.ReadInt16());
        Assert.Equal((ushort)54321, reader.ReadUInt16());
        Assert.Equal(-123456789, reader.ReadInt32());
        Assert.Equal(0xDEADBEEF, reader.ReadUInt32());
        Assert.Equal(long.MinValue + 42, reader.ReadInt64());
        Assert.Equal(ulong.MaxValue - 7, reader.ReadUInt64());
        Assert.Equal(3.5f, reader.ReadSingle());
        Assert.Equal(-123.75, reader.ReadDouble());
        Assert.Equal(300UL, reader.ReadVarUInt64());
        Assert.Equal(-1L, reader.ReadVarInt64());
        Assert.Equal("strata", reader.ReadLengthPrefixedString());
        Assert.Equal("ok", Encoding.UTF8.GetString(reader.ReadNullTerminatedBytes()));
        Assert.True(reader.IsAtEnd);
        Assert.False(reader.TryReadByte(out _));
        Assert.False(reader.TryReadInt32(out _));
        Assert.False(reader.TryReadInt64(out _));
        Assert.False(reader.TryReadVarUInt64(out _));
    }

    [Fact]
    public void ZeroCopySpanReader_HandlesPositioningAndFormatErrors()
    {
        byte[] data = { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02 };
        var overflowReader = new ZeroCopySpanReader(data);
        Assert.False(overflowReader.TryReadVarUInt64(out _));
        Assert.Equal(0, overflowReader.Position);

        bool threwOverflow = false;
        try
        {
            overflowReader.ReadVarUInt64();
        }
        catch (FormatException)
        {
            threwOverflow = true;
        }
        Assert.True(threwOverflow);

        byte[] delimited = { 1, 2, 3 };
        var r = new ZeroCopySpanReader(delimited);
        r.Advance(1);
        r.Rewind(1);
        r.Seek(2);
        Assert.Equal(1, r.SliceRemaining().Length);

        bool threwDelimiter = false;
        try
        {
            var d = new ZeroCopySpanReader(delimited);
            d.ReadUntil(0xFF);
        }
        catch (FormatException)
        {
            threwDelimiter = true;
        }
        Assert.True(threwDelimiter);
    }
}
