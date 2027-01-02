using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Core.Security.Audit;
using Xunit;

namespace Strata.Core.Tests.Security.Audit;

public sealed class AuditLoggingTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TamperEvidentAuditChain_AppendsAndVerifiesValidChain()
    {
        var chain = new TamperEvidentAuditChain();
        Assert.Equal(0, chain.Count);
        Assert.Equal(TamperEvidentAuditChain.GenesisHash, chain.HeadHash);
        Assert.True(chain.Verify().IsValid);

        AuditChainEntry first = chain.Append("alice", "LOGIN", "session/1", "ok", BaseTime);
        AuditChainEntry second = chain.Append("bob", "QUERY", "table/users", "select 1", BaseTime.AddMinutes(1));
        AuditChainEntry third = chain.Append("carol", "EXPORT", "report/q2", "rows=42", BaseTime.AddMinutes(2));

        Assert.Equal(3, chain.Count);
        Assert.Equal(1, first.Sequence);
        Assert.Equal(TamperEvidentAuditChain.GenesisHash, first.PreviousHash);
        Assert.Equal(first.EntryHash, second.PreviousHash);
        Assert.Equal(second.EntryHash, third.PreviousHash);
        Assert.Equal(third.EntryHash, chain.HeadHash);

        ChainVerificationResult result = chain.Verify(requireMonotonicTimestamps: true);
        Assert.True(result.IsValid);
        Assert.Equal(3, result.VerifiedCount);
        Assert.Null(result.BrokenSequence);
        Assert.Null(result.FailureReason);

        Assert.Equal(2, chain.GetRange(1, 2).Count);
        Assert.Equal(second.EntryHash, chain.FindBySequence(2)?.EntryHash);
        Assert.Null(chain.FindBySequence(99));
    }

    [Fact]
    public void TamperEvidentAuditChain_DetectsTamperingAndReordering()
    {
        var chain = new TamperEvidentAuditChain();
        chain.Append("alice", "INSERT", "orders", "id=10", BaseTime);
        chain.Append("bob", "UPDATE", "orders", "id=10;total=50", BaseTime.AddSeconds(10));
        chain.Append("alice", "DELETE", "orders", "id=10", BaseTime.AddSeconds(20));

        IReadOnlyList<AuditChainEntry> original = chain.GetEntries();
        var alteredPayload = original.ToArray();
        alteredPayload[1] = alteredPayload[1] with { Payload = "id=10;total=9999" };

        ChainVerificationResult payloadResult = TamperEvidentAuditChain.VerifyChain(alteredPayload);
        Assert.False(payloadResult.IsValid);
        Assert.Equal(2, payloadResult.BrokenSequence);

        var deletedEntry = new[] { original[0], original[2] };
        ChainVerificationResult deletedResult = TamperEvidentAuditChain.VerifyChain(deletedEntry);
        Assert.False(deletedResult.IsValid);
        Assert.Equal(3, deletedResult.BrokenSequence);

        var wrongGenesisResult = TamperEvidentAuditChain.VerifyChain(original, "abcdef");
        Assert.False(wrongGenesisResult.IsValid);
        Assert.Equal(1, wrongGenesisResult.BrokenSequence);

        var regressedTime = new TamperEvidentAuditChain();
        regressedTime.Append("alice", "A", "r", "p", BaseTime.AddMinutes(5));
        regressedTime.Append("alice", "B", "r", "p", BaseTime);
        Assert.True(regressedTime.Verify(requireMonotonicTimestamps: false).IsValid);
        Assert.False(regressedTime.Verify(requireMonotonicTimestamps: true).IsValid);
    }

    [Fact]
    public void TamperEvidentAuditChain_MerkleRootAndValidation()
    {
        var empty = new TamperEvidentAuditChain();
        Assert.Equal(TamperEvidentAuditChain.GenesisHash, empty.ComputeMerkleRoot());

        var chain = new TamperEvidentAuditChain();
        chain.Append("svc", "WRITE", "doc/1", "a", BaseTime);
        chain.Append("svc", "WRITE", "doc/2", "b", BaseTime.AddSeconds(1));
        string rootTwo = chain.ComputeMerkleRoot();

        chain.Append("svc", "WRITE", "doc/3", "c", BaseTime.AddSeconds(2));
        string rootThree = chain.ComputeMerkleRoot();

        Assert.NotEqual(rootTwo, rootThree);
        Assert.Equal(64, rootThree.Length);

        Assert.Throws<ArgumentException>(() => new TamperEvidentAuditChain("   "));
        Assert.Throws<ArgumentException>(() => chain.Append("", "A", "R", "P"));
        Assert.Throws<ArgumentNullException>(() => chain.Append("a", "b", "c", null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => chain.GetRange(0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => chain.GetRange(3, 1));
    }

    [Fact]
    public void DdlChangeEventLogger_ParsesClassifiesAndQueriesEvents()
    {
        var logger = new DdlChangeEventLogger();

        DdlChangeEvent created = logger.Record(
            "dba_alice",
            "sales",
            "public",
            "CREATE TABLE IF NOT EXISTS \"public\".\"customers\" (id INT PRIMARY KEY);",
            newDefinition: "customers(id INT)",
            correlationId: "corr-1",
            timestampUtc: BaseTime);

        DdlChangeEvent altered = logger.Record(
            "dba_bob",
            "sales",
            "dbo",
            "ALTER TABLE [dbo].[Orders] DROP COLUMN legacy_flag;",
            timestampUtc: BaseTime.AddMinutes(5));

        DdlChangeEvent dropped = logger.Record(
            "dba_alice",
            "sales",
            "public",
            "DROP VIEW `analytics`.`old_summary`;",
            timestampUtc: BaseTime.AddMinutes(10));

        DdlChangeEvent granted = logger.Record(
            "sec_admin",
            "sales",
            "public",
            "GRANT SELECT ON public.customers TO reader_role;",
            timestampUtc: BaseTime.AddMinutes(15));

        Assert.Equal(4, logger.Count);
        Assert.Equal(DdlOperation.Create, created.Operation);
        Assert.Equal("TABLE", created.ObjectType);
        Assert.Equal("customers", created.ObjectName);
        Assert.Equal(DdlSeverity.Info, created.Severity);

        Assert.Equal(DdlOperation.Alter, altered.Operation);
        Assert.Equal("Orders", altered.ObjectName);
        Assert.Equal(DdlSeverity.Critical, altered.Severity);

        Assert.Equal(DdlOperation.Drop, dropped.Operation);
        Assert.Equal("old_summary", dropped.ObjectName);
        Assert.Equal(DdlSeverity.Critical, dropped.Severity);

        Assert.Equal(DdlOperation.Grant, granted.Operation);
        Assert.Equal("customers", granted.ObjectName);
        Assert.Equal(DdlSeverity.Info, granted.Severity);

        IReadOnlyList<DdlChangeEvent> critical = logger.GetCriticalChanges(BaseTime.AddMinutes(6));
        Assert.Single(critical);
        Assert.Equal(dropped.EventId, critical[0].EventId);

        IReadOnlyList<DdlChangeEvent> filtered = logger.Query(new DdlChangeFilter(
            Actor: "DBA_ALICE",
            Operation: DdlOperation.Create));
        Assert.Single(filtered);

        IReadOnlyDictionary<DdlOperation, int> counts = logger.GetOperationCounts();
        Assert.Equal(1, counts[DdlOperation.Create]);
        Assert.Equal(1, counts[DdlOperation.Drop]);

        DdlChangeEvent? latest = logger.GetLatestForObject("public", "customers");
        Assert.Equal(granted.EventId, latest?.EventId);
        Assert.Null(logger.GetLatestForObject("public", "missing_table"));
    }

    [Fact]
    public void SensitiveQueryRedactor_RedactsSecretsAndValidatesLuhn()
    {
        var options = new RedactionOptions
        {
            CustomSensitiveColumns = new[] { "tax_id" }
        };
        var redactor = new SensitiveQueryRedactor(options);

        string sql = "UPDATE users SET password = 'MySecret!Password', api_key = 'tok_live_12345', " +
                     "email = 'alice@example.com', ssn = '123-45-6789', " +
                     "card = '4532-0151-1283-0366', bad_card = '4532-0151-1283-0367', " +
                     "tax_id = 'TX-998877' WHERE id = 7;";

        RedactionResult result = redactor.RedactWithReport(sql);

        Assert.DoesNotContain("MySecret!Password", result.RedactedSql);
        Assert.DoesNotContain("tok_live_12345", result.RedactedSql);
        Assert.DoesNotContain("alice@example.com", result.RedactedSql);
        Assert.DoesNotContain("123-45-6789", result.RedactedSql);
        Assert.DoesNotContain("4532-0151-1283-0366", result.RedactedSql);
        Assert.DoesNotContain("TX-998877", result.RedactedSql);
        Assert.Contains("4532-0151-1283-0367", result.RedactedSql);
        Assert.Equal(6, result.TotalRedactions);
        Assert.Equal(1, result.CountsByCategory[RedactionCategory.CreditCard]);
        Assert.Equal(1, result.CountsByCategory[RedactionCategory.PasswordLiteral]);
        Assert.Equal(1, result.CountsByCategory[RedactionCategory.ConnectionSecret]);

        Assert.True(SensitiveQueryRedactor.PassesLuhnCheck("4532-0151-1283-0366"));
        Assert.False(SensitiveQueryRedactor.PassesLuhnCheck("4532-0151-1283-0367"));
        Assert.False(SensitiveQueryRedactor.PassesLuhnCheck("12345"));
        Assert.False(redactor.ContainsSensitiveData("SELECT id, created_at FROM events;"));
        Assert.Equal(string.Empty, redactor.Redact(string.Empty));
        Assert.Throws<ArgumentNullException>(() => redactor.Redact(null!));
    }

    [Fact]
    public void ExportAuditTrailCsv_EscapesFormulasQuotesAndSupportsCustomOptions()
    {
        var chain = new TamperEvidentAuditChain();
        chain.Append("alice", "QUERY", "tbl,one", "=SUM(A1:A2) \"quoted\"", BaseTime);
        chain.Append("bob", "ALERT", "tbl/two", "+cmd|'/C calc'!A0\nline2", BaseTime.AddMinutes(1));

        var exporter = new ExportAuditTrailCsv();
        string csv = exporter.ExportChain(chain.GetEntries(), new CsvExportOptions
        {
            IncludeBom = true,
            NeutralizeFormulas = true,
            Columns = new[] { "Sequence", "Actor", "Resource", "Payload" }
        });

        Assert.StartsWith("\uFEFFSequence,Actor,Resource,Payload\r\n", csv);
        Assert.Contains("\"tbl,one\"", csv);
        Assert.Contains("\"'=SUM(A1:A2) \"\"quoted\"\"\"", csv);
        Assert.Contains("\"'+cmd|'/C calc'!A0\nline2\"", csv);

        Assert.Equal("'=1+1", ExportAuditTrailCsv.EscapeField("=1+1"));
        Assert.Equal("=1+1", ExportAuditTrailCsv.EscapeField("=1+1", neutralizeFormulas: false));
        Assert.Equal(string.Empty, ExportAuditTrailCsv.EscapeField(null));

        var ddlLogger = new DdlChangeEventLogger();
        ddlLogger.Record("dba", "app", "public", "CREATE TABLE items (id INT);", timestampUtc: BaseTime);
        using var writer = new StringWriter();
        exporter.ExportDdlEventsToWriter(ddlLogger.GetAll(), writer, new CsvExportOptions
        {
            Delimiter = ';',
            IncludeHeader = false,
            Columns = new[] { "Actor", "Operation", "ObjectName" }
        });
        Assert.Equal("dba;Create;items\r\n", writer.ToString());

        Assert.Throws<ArgumentException>(() => exporter.ExportChain(
            chain.GetEntries(),
            new CsvExportOptions { Delimiter = '"' }));
        Assert.Throws<ArgumentException>(() => exporter.ExportChain(
            chain.GetEntries(),
            new CsvExportOptions { Columns = new[] { "NonExistent" } }));
    }

    [Fact]
    public void RetentionCompliancePurger_EnforcesWindowsHoldsAndMinimumRetain()
    {
        var policy = new RetentionPolicy(
            DefaultMaxAge: TimeSpan.FromDays(30),
            CategoryMaxAges: new Dictionary<string, TimeSpan>
            {
                ["security"] = TimeSpan.FromDays(90)
            },
            MinimumRetainCountPerCategory: 1,
            RespectLegalHolds: true);

        var purger = new RetentionCompliancePurger(policy);
        var records = new List<RetentionRecord>
        {
            new("r1", "general", BaseTime.AddDays(-60), 100, IsOnLegalHold: false, DigestHash: "h1"),
            new("r2", "general", BaseTime.AddDays(-45), 200, IsOnLegalHold: true, DigestHash: "h2"),
            new("r3", "general", BaseTime.AddDays(-40), 300, IsOnLegalHold: false, DigestHash: "h3"),
            new("r4", "security", BaseTime.AddDays(-60), 400, IsOnLegalHold: false, DigestHash: "h4")
        };

        PurgeReport preview = purger.PreviewPurge(records, BaseTime);
        Assert.True(preview.IsDryRun);
        Assert.Equal(4, records.Count);
        Assert.Equal(1, preview.PurgedCount);
        Assert.Equal("r1", preview.PurgedRecords[0].Id);
        Assert.Equal(100, preview.BytesReclaimed);
        Assert.Equal(1, preview.LegalHoldSkippedCount);
        Assert.Equal(3, preview.RetainedCount);

        PurgeReport executed = purger.ExecutePurge(records, BaseTime);
        Assert.False(executed.IsDryRun);
        Assert.Equal(3, records.Count);
        Assert.Equal(preview.AttestationHash, executed.AttestationHash);
        Assert.DoesNotContain(records, r => r.Id == "r1");
        Assert.Contains(records, r => r.Id == "r2");
        Assert.Contains(records, r => r.Id == "r3");
        Assert.Contains(records, r => r.Id == "r4");

        Assert.Throws<ArgumentOutOfRangeException>(() => new RetentionCompliancePurger(
            new RetentionPolicy(TimeSpan.Zero, new Dictionary<string, TimeSpan>())));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetentionCompliancePurger(
            new RetentionPolicy(TimeSpan.FromDays(1), new Dictionary<string, TimeSpan>(), -1)));
    }
}
