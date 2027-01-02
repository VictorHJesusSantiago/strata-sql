using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Strata.Cli.Doctor;
using Xunit;

namespace Strata.Core.Tests.Cli.Doctor;

public sealed class DoctorAndUiTests : IDisposable
{
    private readonly string _tempDir;

    public DoctorAndUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_doctor_tests_{Guid.NewGuid():N}");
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
    public void InteractivePagerRenderer_PaginatesFreezesHeaderAndHandlesNulls()
    {
        InteractivePagerRenderer renderer = new();
        string[] headers = { "id", "name", "note" };
        List<IReadOnlyList<string?>> rows = new()
        {
            new[] { "1", "Alice", null },
            new[] { "2", "Bob", "line1\nline2" },
            new[] { "3", "Charlie", "very long value exceeding width" },
            new[] { "4", "Diana", "ok" },
            new[] { "5", "Evan", "done" }
        };

        PagerOptions options = new(ViewportWidth: 60, ViewportHeight: 5, MaxColumnWidth: 12, ShowRowNumbers: true);
        IReadOnlyList<PagerPage> pages = renderer.RenderPages(headers, rows, options);

        Assert.Equal(3, pages.Count);
        Assert.Contains("id", pages[0].Lines[0]);
        Assert.Contains("NULL", pages[0].Lines[2]);
        Assert.Contains("line1 line2", pages[0].Lines[3]);
        Assert.Contains("very long...", pages[1].Lines[2]);
        Assert.Equal("Page 1/3 | rows 1-2/5", pages[0].StatusBar);
        Assert.Equal("Page 3/3 | rows 5-5/5", pages[2].StatusBar);
    }

    [Fact]
    public void InteractivePagerRenderer_EmptyRowsSlicesAndNavigationWork()
    {
        InteractivePagerRenderer renderer = new();
        PagerOptions options = new(ViewportWidth: 40, ViewportHeight: 6);
        IReadOnlyList<PagerPage> emptyPages = renderer.RenderPages(new[] { "col" }, Array.Empty<IReadOnlyList<string?>>(), options);

        Assert.Single(emptyPages);
        Assert.Contains("(0 rows)", emptyPages[0].Lines);

        PagerPage sliced = renderer.SliceHorizontally(emptyPages[0], 2, 10);
        Assert.Equal(2, sliced.HorizontalOffset);
        Assert.Contains("col 3..12", sliced.StatusBar);

        PagerPage[] fakePages = { emptyPages[0], emptyPages[0], emptyPages[0] };
        Assert.Equal(1, renderer.Navigate(fakePages, 0, "n"));
        Assert.Equal(2, renderer.Navigate(fakePages, 0, "G"));
        Assert.Equal(0, renderer.Navigate(fakePages, 2, "g"));
        Assert.Equal(1, renderer.Navigate(fakePages, 2, "prev"));
        Assert.Equal(2, renderer.Navigate(fakePages, 0, "3"));
    }

    [Fact]
    public void InteractivePagerRenderer_ValidatesInvalidArguments()
    {
        InteractivePagerRenderer renderer = new();
        PagerOptions badOptions = new(ViewportWidth: 0, ViewportHeight: 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderPages(new[] { "a" }, Array.Empty<IReadOnlyList<string?>>(), badOptions));
        Assert.Throws<ArgumentException>(() => renderer.RenderPages(Array.Empty<string>(), Array.Empty<IReadOnlyList<string?>>(), new PagerOptions(40, 5)));
        Assert.Throws<ArgumentException>(() => renderer.ComputeColumnWidths(new[] { "a", "b" }, new[] { new[] { "only_one" } }, new PagerOptions(40, 5)));
        PagerPage page = renderer.RenderPages(new[] { "a" }, Array.Empty<IReadOnlyList<string?>>(), new PagerOptions(40, 5))[0];
        Assert.Throws<ArgumentException>(() => renderer.Navigate(new[] { page }, 0, "bogus"));
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.SliceHorizontally(page, -1, 10));
    }

    [Fact]
    public void HistoryPersistenceStore_AppendsRedactsDeduplicatesAndPersists()
    {
        string path = Path.Combine(_tempDir, "history.log");
        HistoryPersistenceStore store = new(path, maxEntries: 3, deduplicateConsecutive: true, redactSecrets: true);

        HistoryEntry e1 = store.Append("CREATE USER alice IDENTIFIED BY 's3cr3t!'", succeeded: true, durationMs: 12);
        HistoryEntry e2 = store.Append("CREATE USER alice IDENTIFIED BY 's3cr3t!'", succeeded: true, durationMs: 25);
        Assert.Equal(e1.SequenceId, e2.SequenceId);
        Assert.Equal(25, e2.DurationMs);
        Assert.DoesNotContain("s3cr3t!", e2.Command);
        Assert.Contains("***", e2.Command);

        store.Append("SELECT 1;\nSELECT 2;", succeeded: true, durationMs: 5);
        store.Append("UPDATE cfg SET password = 'abc'", succeeded: false, durationMs: 7);
        store.Append("SELECT * FROM users", succeeded: true, durationMs: 9);

        Assert.Equal(3, store.Entries.Count);
        store.Save();

        HistoryPersistenceStore reloaded = new(path, maxEntries: 10);
        reloaded.Load();
        Assert.Equal(3, reloaded.Entries.Count);
        Assert.Contains("SELECT 1;\nSELECT 2;", reloaded.Entries[0].Command);
        Assert.DoesNotContain("abc", reloaded.Entries[1].Command);

        IReadOnlyList<HistoryEntry> okMatches = reloaded.Search(new HistorySearchOptions(Substring: "SELECT", OnlySucceeded: true));
        Assert.Equal(2, okMatches.Count);
        Assert.Equal("SELECT * FROM users", okMatches[0].Command);
        Assert.True(reloaded.RemoveEntry(okMatches[0].SequenceId));
        Assert.False(reloaded.RemoveEntry(99999));
    }

    [Fact]
    public void HistoryPersistenceStore_RejectsInvalidInputs()
    {
        Assert.Throws<ArgumentException>(() => new HistoryPersistenceStore(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryPersistenceStore(Path.Combine(_tempDir, "h.log"), maxEntries: 0));
        HistoryPersistenceStore store = new(Path.Combine(_tempDir, "h.log"));
        Assert.Throws<ArgumentException>(() => store.Append("   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Append("SELECT 1", durationMs: -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.GetRecent(-1));
    }

    [Fact]
    public void CliCommandAutoCompleter_CompletesMetaTablesColumnsAndFuzzy()
    {
        CliCommandAutoCompleter completer = new();
        completer.RegisterTable("users", new[] { "id", "email", "created_at" });
        completer.RegisterTable("orders", new[] { "id", "user_id", "total" });

        CompletionContext meta = completer.Complete(".do", 3);
        Assert.Single(meta.Suggestions);
        Assert.Equal(".doctor", meta.Suggestions[0].Text);
        Assert.Equal(CompletionKind.MetaCommand, meta.Suggestions[0].Kind);

        CompletionContext tableCtx = completer.Complete("SELECT * FROM us", 16);
        Assert.Equal("users", tableCtx.Suggestions[0].Text);
        Assert.Equal(CompletionKind.Table, tableCtx.Suggestions[0].Kind);

        CompletionContext dotted = completer.Complete("SELECT users.cr", 15);
        Assert.Single(dotted.Suggestions);
        Assert.Equal("created_at", dotted.Suggestions[0].Text);
        Assert.Equal(13, dotted.ReplaceStart);
        Assert.Equal(2, dotted.ReplaceLength);

        CompletionContext fuzzy = completer.Complete("SELECT crt", 10);
        Assert.Contains(fuzzy.Suggestions, s => s.Text == "created_at");

        string common = completer.FindCommonPrefix(new[]
        {
            new CompletionItem("CREATE", CompletionKind.Keyword),
            new CompletionItem("created_at", CompletionKind.Column),
            new CompletionItem("CROSS", CompletionKind.Keyword)
        });
        Assert.Equal("CR", common, ignoreCase: true);
    }

    [Fact]
    public void CliCommandAutoCompleter_ValidatesBoundsAndUnregister()
    {
        CliCommandAutoCompleter completer = new();
        completer.RegisterTable("temp_tbl", new[] { "x" });
        Assert.Single(completer.GetRegisteredTables());
        Assert.True(completer.UnregisterTable("temp_tbl"));
        Assert.Empty(completer.GetRegisteredTables());
        Assert.Throws<ArgumentOutOfRangeException>(() => completer.Complete("SELECT", 99));
        Assert.Throws<ArgumentOutOfRangeException>(() => completer.Complete("SELECT", 2, maxSuggestions: 0));
        Assert.Throws<ArgumentException>(() => completer.RegisterTable("", Array.Empty<string>()));
    }

    [Fact]
    public void DiagnosticBundleArchiver_CreatesRedactsVerifiesAndDetectsTampering()
    {
        string sourceLog = Path.Combine(_tempDir, "engine.log");
        File.WriteAllText(sourceLog, "startup ok\npassword=supersecret\n", Encoding.UTF8);

        DiagnosticBundleArchiver archiver = new();
        archiver.AddFileEntry("logs/engine.log", sourceLog, redactSecrets: true);
        archiver.AddKeyValueSnapshot("config/runtime.env", new Dictionary<string, string>
        {
            ["MODE"] = "wal",
            ["API_KEY"] = "my-private-key"
        });

        string zipPath = Path.Combine(_tempDir, "diag.zip");
        BundleManifest manifest = archiver.CreateArchive(zipPath, bundleId: "bundle-42");
        Assert.Equal("bundle-42", manifest.BundleId);
        Assert.Equal(2, manifest.Entries.Count);

        BundleVerificationResult validResult = archiver.VerifyArchive(zipPath);
        Assert.True(validResult.IsValid);
        Assert.Empty(validResult.MissingEntries);
        Assert.Empty(validResult.CorruptedEntries);
        Assert.Empty(validResult.ExtraEntries);

        using (ZipArchive readZip = ZipFile.OpenRead(zipPath))
        {
            using StreamReader reader = new(readZip.GetEntry("logs/engine.log")!.Open(), Encoding.UTF8);
            string logText = reader.ReadToEnd();
            Assert.DoesNotContain("supersecret", logText);
            Assert.Contains("password=***", logText);
        }

        using (ZipArchive tamperZip = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry extra = tamperZip.CreateEntry("notes/extra.txt");
            using StreamWriter writer = new(extra.Open(), Encoding.UTF8);
            writer.Write("unexpected");

            ZipArchiveEntry? logEntry = tamperZip.GetEntry("logs/engine.log");
            logEntry!.Delete();
            ZipArchiveEntry replacement = tamperZip.CreateEntry("logs/engine.log");
            using StreamWriter rw = new(replacement.Open(), Encoding.UTF8);
            rw.Write("corrupted!");
        }

        BundleVerificationResult tampered = archiver.VerifyArchive(zipPath);
        Assert.False(tampered.IsValid);
        Assert.Contains("logs/engine.log", tampered.CorruptedEntries);
        Assert.Contains("notes/extra.txt", tampered.ExtraEntries);
    }

    [Fact]
    public void DiagnosticBundleArchiver_RejectsPathTraversalAndMissingFiles()
    {
        DiagnosticBundleArchiver archiver = new();
        Assert.Throws<ArgumentException>(() => archiver.AddTextEntry("../escape.txt", "boom"));
        Assert.Throws<ArgumentException>(() => archiver.AddTextEntry(DiagnosticBundleArchiver.ManifestEntryName, "{}"));
        Assert.Throws<FileNotFoundException>(() => archiver.AddFileEntry("logs/missing.log", Path.Combine(_tempDir, "nope.log")));
        Assert.Throws<FileNotFoundException>(() => archiver.ReadManifest(Path.Combine(_tempDir, "missing.zip")));
    }

    [Fact]
    public void DatabaseDoctorRepairTool_InspectsHealthyAndRepairsStaleArtifacts()
    {
        string dbPath = Path.Combine(_tempDir, "sample.db");
        byte[] dbBytes = new byte[4096];
        Encoding.ASCII.GetBytes("STRATA01").CopyTo(dbBytes, 0);
        File.WriteAllBytes(dbPath, dbBytes);

        DatabaseDoctorRepairTool tool = new();
        DoctorReport healthy = tool.Inspect(dbPath);
        Assert.True(healthy.IsHealthy);
        Assert.Contains(healthy.Findings, f => f.Code == "HEALTH_OK");

        string lockPath = $"{dbPath}.lock";
        string orphanTemp = $"{dbPath}.1.tmp";
        File.WriteAllText(lockPath, "1234", Encoding.UTF8);
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddMinutes(-30));
        File.WriteAllText(orphanTemp, "temp", Encoding.UTF8);

        DoctorReport dryRun = tool.Repair(dbPath, dryRun: true);
        Assert.Equal(0, dryRun.RepairedCount);
        Assert.True(File.Exists(lockPath));
        Assert.True(File.Exists(orphanTemp));

        DoctorReport repaired = tool.Repair(dbPath, dryRun: false);
        Assert.Equal(2, repaired.RepairedCount);
        Assert.False(File.Exists(lockPath));
        Assert.False(File.Exists(orphanTemp));

        string formatted = tool.FormatReport(repaired);
        Assert.Contains("HEALTHY", formatted);
        Assert.Contains("FIXED", formatted);
    }

    [Fact]
    public void DatabaseDoctorRepairTool_FlagsCorruptionAndMissingFiles()
    {
        DatabaseDoctorRepairTool tool = new();
        string missingPath = Path.Combine(_tempDir, "missing.db");
        DoctorReport missingReport = tool.Inspect(missingPath);
        Assert.False(missingReport.IsHealthy);
        Assert.Contains(missingReport.Findings, f => f.Code == "DB_MISSING");

        string corruptPath = Path.Combine(_tempDir, "corrupt.db");
        File.WriteAllBytes(corruptPath, Encoding.ASCII.GetBytes("BADMAGIC123"));
        File.WriteAllBytes($"{corruptPath}.wal", new byte[123]);

        DoctorReport corruptReport = tool.Inspect(corruptPath, new DoctorCheckOptions(MaxWalBytes: 100));
        Assert.False(corruptReport.IsHealthy);
        Assert.Contains(corruptReport.Findings, f => f.Code == "DB_BAD_MAGIC");
        Assert.Contains(corruptReport.Findings, f => f.Code == "DB_BAD_ALIGNMENT");
        Assert.Contains(corruptReport.Findings, f => f.Code == "WAL_OVERSIZED");
        Assert.Contains(corruptReport.Findings, f => f.Code == "WAL_UNALIGNED");
    }
}
