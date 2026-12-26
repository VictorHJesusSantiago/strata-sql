using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Index;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch3BPlusTreeTests : IDisposable
{
    private readonly string _tempDir;

    public Batch3BPlusTreeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BPlusTree_DeveInserir10MilChavesECompararBuscaIndexadaComVarredura()
    {
        const int totalRows = 10_000;
        BPlusTreeIndex index = new(order: 32);
        List<(long Key, RecordPointer Ptr)> sequentialRows = new(totalRows);

        for (int i = 1; i <= totalRows; i++)
        {
            RecordPointer ptr = new(i / 50 + 1, i % 50);
            index.Insert(i, ptr);
            sequentialRows.Add((i, ptr));
        }

        Assert.Equal(totalRows, index.Count);
        Assert.True(index.Height >= 3);

        long targetKey = 9_876;
        Assert.True(index.TryFind(targetKey, out RecordPointer foundPtr, out int nodesVisited));
        Assert.Equal(targetKey / 50 + 1, foundPtr.PageId);
        Assert.Equal((int)(targetKey % 50), foundPtr.SlotIndex);

        int scanComparisons = 0;
        RecordPointer? scanned = null;
        foreach ((long key, RecordPointer ptr) in sequentialRows)
        {
            scanComparisons += 1;
            if (key == targetKey)
            {
                scanned = ptr;
                break;
            }
        }

        Assert.NotNull(scanned);
        Assert.Equal(foundPtr, scanned!.Value);
        Assert.True(nodesVisited <= 5, $"Índice B+ visitou {nodesVisited} nós.");
        Assert.True(scanComparisons > nodesVisited * 100);
    }

    [Fact]
    public void BPlusTree_DeveExecutarBuscaPorFaixaEPersistirEmDisco()
    {
        string idxPath = Path.Combine(_tempDir, "usuarios_pk.idx");
        BPlusTreeIndex tree = new(order: 16);
        for (int i = 1; i <= 500; i++)
        {
            tree.Insert(i * 10L, new RecordPointer(1, i));
        }

        IReadOnlyList<(long Key, RecordPointer Pointer)> range = tree.RangeSearch(1000, 1050);
        Assert.Equal(6, range.Count);
        Assert.Equal(1000L, range[0].Key);
        Assert.Equal(1050L, range[^1].Key);

        tree.SaveToFile(idxPath);
        BPlusTreeIndex reopened = BPlusTreeIndex.LoadFromFile(idxPath);
        Assert.Equal(500, reopened.Count);
        Assert.True(reopened.TryFind(2500L, out RecordPointer ptr, out _));
        Assert.Equal(250, ptr.SlotIndex);
    }

    [Fact]
    public void BPlusTree_DeveRejeitarArquivoInvalidoOuTruncado()
    {
        string badPath = Path.Combine(_tempDir, "bad.idx");
        File.WriteAllBytes(badPath, new byte[] { 1, 2, 3 });
        StrataStorageException ex = Assert.Throws<StrataStorageException>(() => BPlusTreeIndex.LoadFromFile(badPath));
        Assert.Equal("ST0601", ex.Code);

        string badMagic = Path.Combine(_tempDir, "bad_magic.idx");
        File.WriteAllBytes(badMagic, new byte[32]);
        StrataStorageException exMagic = Assert.Throws<StrataStorageException>(() => BPlusTreeIndex.LoadFromFile(badMagic));
        Assert.Equal("ST0602", exMagic.Code);
    }

    [Fact]
    public void BPlusTree_DeveAtualizarChaveExistenteETratarFaixaInvertida()
    {
        BPlusTreeIndex tree = new(order: 8);
        for (int i = 200; i >= 1; i--)
        {
            tree.Insert(i, new RecordPointer(1, i));
        }

        Assert.Equal(200, tree.Count);
        tree.Insert(50, new RecordPointer(9, 77));
        Assert.Equal(200, tree.Count);
        Assert.True(tree.TryFind(50, out RecordPointer updated, out _));
        Assert.Equal(9, updated.PageId);
        Assert.Equal(77, updated.SlotIndex);

        Assert.Empty(tree.RangeSearch(100, 10));
        Assert.False(tree.TryFind(9999, out _, out _));
    }
}
