using System;
using System.IO;
using System.Text;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7StorageSubsystemsTests : IDisposable
{
    private readonly string _tempDir;

    public Batch7StorageSubsystemsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b7_st_{Guid.NewGuid():N}");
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
    public void FreeSpaceMap_DeveClassificarPaginasELocalizarMelhorPagina()
    {
        FreeSpaceMap fsm = new();
        fsm.UpdatePage(new PageId(1), 100);
        fsm.UpdatePage(new PageId(2), 1800);
        fsm.UpdatePage(new PageId(3), 4020);

        Assert.Equal(FreeSpaceBucket.Full, fsm.GetBucket(new PageId(1)));
        Assert.Equal(FreeSpaceBucket.Half, fsm.GetBucket(new PageId(2)));
        Assert.Equal(FreeSpaceBucket.Empty, fsm.GetBucket(new PageId(3)));

        PageId chosen = fsm.FindPageWithFreeSpace(1500);
        Assert.Equal(2, chosen.Value);
        Assert.Equal(PageId.Invalid, fsm.FindPageWithFreeSpace(4050));

        var candidates = fsm.FindCompactionCandidates(500);
        Assert.Single(candidates);
        Assert.Equal(2, candidates[0].Value);

        FreeSpaceSummary summary = fsm.Summarize();
        Assert.Equal(3, summary.TrackedPages);
        Assert.Equal(5920L, summary.EstimatedFreeBytes);
    }

    [Fact]
    public void SlottedPageCompactor_DeveRecuperarEspacoPreservandoSlotIds()
    {
        SlottedPage page = SlottedPage.InitializeNew();
        Assert.True(page.TryInsert(new byte[300], out int s0));
        Assert.True(page.TryInsert(new byte[300], out int s1));
        Assert.True(page.TryInsert(new byte[300], out int s2));

        Assert.True(page.DeleteRecord(s1));
        CompactionResult comp = SlottedPageCompactor.CompactPreservingSlotIds(page);
        Assert.Equal(2, comp.LiveRecordsCount);
        Assert.True(comp.ReclaimedBytes >= 300);

        Assert.True(page.TryGetRecord(s0, out _));
        Assert.False(page.TryGetRecord(s1, out _));
        Assert.True(page.TryGetRecord(s2, out _));

        byte[] replacement = Encoding.UTF8.GetBytes("registro-substituido-maior-" + new string('x', 350));
        Assert.True(SlottedPageCompactor.TryReplaceRecordInPage(page, s0, replacement));
        Assert.True(page.TryGetRecord(s0, out ReadOnlySpan<byte> readBack));
        Assert.Equal(replacement, readBack.ToArray());
    }

    [Fact]
    public void OverflowPageChain_DeveGravarELerPayloadMultiPaginas()
    {
        string dbPath = Path.Combine(_tempDir, "overflow.strata");
        using PageManager pm = PageManager.OpenOrCreate(dbPath);

        byte[] large = new byte[10_500];
        for (int i = 0; i < large.Length; i++)
        {
            large[i] = (byte)((i * 31) % 251);
        }

        PageId head = OverflowPageChain.WriteLargePayload(pm, large);
        int chainPages = OverflowPageChain.CountChainPages(pm, head);
        Assert.Equal(3, chainPages);

        byte[] restored = OverflowPageChain.ReadLargePayload(pm, head);
        Assert.Equal(large, restored);
    }

    [Fact]
    public void PageHexInspector_DeveInspecionarCabecalhoEPaginaComSlots()
    {
        string dbPath = Path.Combine(_tempDir, "inspect.strata");
        using PageManager pm = PageManager.OpenOrCreate(dbPath);
        PageId p1 = pm.AllocatePage();
        SlottedPage sp = SlottedPage.InitializeNew();
        sp.TryInsert(Encoding.UTF8.GetBytes("ABC123"), out _);
        pm.WritePage(p1, sp.RawBytes);

        string headerDump = PageHexInspector.FormatPageDiagnostic(pm, new PageId(0));
        string dataDump = PageHexInspector.FormatPageDiagnostic(pm, p1);
        Assert.Contains("Cabeçalho do Arquivo", headerDump);
        Assert.Contains("STRT", headerDump);
        Assert.Contains("Slots    : 1", dataDump);
        Assert.Contains("0000:", dataDump);
        Assert.Contains("Ocupação não-nula", dataDump);

        byte[] emptyPage = new byte[PageManager.PageSize];
        Assert.Equal(0.0, PageHexInspector.ComputeNonZeroPercentage(emptyPage), 4);
        string hexZero = PageHexInspector.FormatHexDump(emptyPage, maxBytes: 16);
        Assert.Contains("00 00", hexZero);
        Assert.Contains("|................|", hexZero);

        PageInspectionReport headerRep = PageHexInspector.InspectBuffer(new PageId(0), emptyPage);
        Assert.True(headerRep.IsHeaderPage);
        Assert.Equal(PageManager.PageSize - 64, headerRep.FreeSpaceBytes);
    }
}
