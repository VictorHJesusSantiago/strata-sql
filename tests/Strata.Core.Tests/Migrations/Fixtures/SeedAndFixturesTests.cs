using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Migrations.Fixtures;
using Xunit;

namespace Strata.Core.Tests.Migrations.Fixtures;

public sealed class SeedAndFixturesTests
{
    [Fact]
    public void ZipfianDistribution_ValidatesParametersAndProbabilitiesSumToOne()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZipfianKeyDistribution(0, 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZipfianKeyDistribution(10, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZipfianKeyDistribution(10, double.NaN));

        ZipfianKeyDistribution zipf = new(20, 1.1, 42UL);
        IReadOnlyList<double> probabilities = zipf.GetProbabilityVector();
        Assert.Equal(20, probabilities.Count);
        Assert.InRange(probabilities.Sum(), 0.999999, 1.000001);
        Assert.True(zipf.Probability(1) > zipf.Probability(2));
        Assert.True(zipf.Probability(2) > zipf.Probability(10));
        Assert.Equal(1.0, zipf.CumulativeProbability(20), 6);
        Assert.Throws<ArgumentOutOfRangeException>(() => zipf.Probability(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => zipf.Probability(21));
    }

    [Fact]
    public void ZipfianDistribution_SkewsSamplesTowardLowRanksAndSupportsUniformZeroExponent()
    {
        ZipfianKeyDistribution skewed = new(50, 1.2, 99UL);
        int[] hist = skewed.GenerateHistogram(5000);
        Assert.Equal(5000, hist.Sum());
        Assert.True(hist[0] > hist[25]);
        Assert.True(skewed.ComputeConcentration(5) > 0.5);

        ZipfianKeyDistribution uniform = new(10, 0.0, 99UL);
        Assert.Equal(0.1, uniform.Probability(1), 6);
        Assert.Equal(0.1, uniform.Probability(10), 6);

        skewed.Reset(99UL);
        int[] firstBatch = skewed.SampleIndices(10);
        skewed.Reset(99UL);
        int[] secondBatch = skewed.SampleIndices(10);
        Assert.Equal(firstBatch, secondBatch);
    }

    [Fact]
    public void DeterministicDataSeeder_ProducesReproducibleValuesAndIsolatedScopes()
    {
        DeterministicDataSeeder a = new(12345);
        DeterministicDataSeeder b = new(12345);

        Assert.Equal(a.NextUInt64(), b.NextUInt64());
        Assert.Equal(a.NextInt32(-100, 100), b.NextInt32(-100, 100));
        Assert.Equal(a.NextString(8, 12), b.NextString(8, 12));
        Assert.Equal(a.NextEmail("qa"), b.NextEmail("qa"));
        Assert.Equal(a.NextDecimal(1m, 50m, 3), b.NextDecimal(1m, 50m, 3));
        Assert.Equal(a.NextDateTimeOffset(365), b.NextDateTimeOffset(365));
        Assert.Equal(a.NextBytes(16), b.NextBytes(16));

        DeterministicDataSeeder scopeA = a.DeriveSeeder("users");
        DeterministicDataSeeder scopeB = a.DeriveSeeder("orders");
        Assert.NotEqual(scopeA.Seed, scopeB.Seed);
        Assert.NotEqual(scopeA.NextUInt64(), scopeB.NextUInt64());

        Assert.Throws<ArgumentOutOfRangeException>(() => a.NextInt32(5, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.NextBoolean(1.5));
        Assert.Throws<ArgumentException>(() => a.Pick(Array.Empty<string>()));
    }

    [Fact]
    public void ReferentialDatasetBuilder_OrdersTopologicallyAndPreservesIntegrity()
    {
        FixtureDataset dataset = BuildSampleDataset(2026UL);
        Assert.Equal(2, dataset.Tables.Count);
        Assert.Equal("customers", dataset.Tables[0].TableName);
        Assert.Equal("orders", dataset.Tables[1].TableName);

        FixtureIntegrityVerifier verifier = new();
        IntegrityVerificationReport report = verifier.Verify(dataset);
        Assert.True(report.IsValid);
        Assert.Empty(report.Violations);
        Assert.Equal(1, report.CheckedForeignKeys);
        Assert.Equal(10, report.TableRowCounts["customers"]);
        Assert.Equal(40, report.TableRowCounts["orders"]);
        Assert.False(verifier.HasOrphanReferences(dataset));
    }

    [Fact]
    public void ReferentialDatasetBuilder_RejectsCyclesDuplicatesAndMissingReferences()
    {
        ReferentialDatasetBuilder cycleBuilder = new ReferentialDatasetBuilder()
            .AddTable(new FixtureTableSpec("a", 2, [new FixtureColumnSpec("id", FixtureColumnKind.Int64, true), new FixtureColumnSpec("b_id", FixtureColumnKind.ForeignKey)]))
            .AddTable(new FixtureTableSpec("b", 2, [new FixtureColumnSpec("id", FixtureColumnKind.Int64, true), new FixtureColumnSpec("a_id", FixtureColumnKind.ForeignKey)]))
            .AddForeignKey(new FixtureForeignKeySpec("a", "b_id", "b", "id"))
            .AddForeignKey(new FixtureForeignKeySpec("b", "a_id", "a", "id"));

        Assert.Throws<InvalidOperationException>(() => cycleBuilder.Build(1UL));

        ReferentialDatasetBuilder missingBuilder = new ReferentialDatasetBuilder()
            .AddTable(new FixtureTableSpec("orders", 2, [new FixtureColumnSpec("id", FixtureColumnKind.Int64, true), new FixtureColumnSpec("cust_id", FixtureColumnKind.ForeignKey)]))
            .AddForeignKey(new FixtureForeignKeySpec("orders", "cust_id", "missing_customers", "id"));

        Assert.Throws<InvalidOperationException>(() => missingBuilder.Build(1UL));
    }

    [Fact]
    public void SnapshotFixtureExporter_RoundTripsJsonExportsCsvAndStabilizesDigest()
    {
        FixtureDataset original = BuildSampleDataset(777UL);
        SnapshotFixtureExporter exporter = new();

        string digest1 = exporter.ComputeCanonicalDigest(original);
        string json = exporter.ExportToJson(original, indented: true);
        FixtureDataset restored = exporter.ImportFromJson(json);
        string digest2 = exporter.ComputeCanonicalDigest(restored);

        Assert.Equal(digest1, digest2);
        Assert.Equal(original.Version, restored.Version);
        Assert.Equal(original.Tables.Count, restored.Tables.Count);
        Assert.Equal(original.Tables[1].Rows.Count, restored.Tables[1].Rows.Count);

        string csv = exporter.ExportTableToCsv(original.Tables[0]);
        Assert.StartsWith("customer_id,email,is_active,created_at\n", csv, StringComparison.Ordinal);
        Assert.Equal("\"a,b\"\"c\"", SnapshotFixtureExporter.EscapeCsvField("a,b\"c"));
        Assert.Equal("plain", SnapshotFixtureExporter.EscapeCsvField("plain"));
    }

    [Fact]
    public void FixtureIntegrityVerifier_DetectsOrphansDuplicateKeysNullsAndDigestMismatch()
    {
        FixtureTableData parents = new(
            "parents",
            [new FixtureColumnSpec("id", FixtureColumnKind.Int64, IsPrimaryKey: true)],
            [[1L], [1L]]);

        FixtureTableData children = new(
            "children",
            [
                new FixtureColumnSpec("id", FixtureColumnKind.Int64, IsPrimaryKey: true),
                new FixtureColumnSpec("parent_id", FixtureColumnKind.ForeignKey, IsNullable: false)
            ],
            [
                [10L, 999L],
                [11L, null]
            ]);

        FixtureDataset invalid = new(
            1UL,
            "1.0.0",
            [parents, children],
            [new FixtureForeignKeySpec("children", "parent_id", "parents", "id")]);

        FixtureIntegrityVerifier verifier = new();
        IntegrityVerificationReport report = verifier.Verify(invalid, expectedDigest: "deadbeef");

        Assert.False(report.IsValid);
        Assert.Contains(report.Violations, v => v.Code == "DUPLICATE_PK");
        Assert.Contains(report.Violations, v => v.Code == "ORPHAN_FK");
        Assert.Contains(report.Violations, v => v.Code == "NULL_CONSTRAINT");
        Assert.Contains(report.Violations, v => v.Code == "DIGEST_MISMATCH");
        Assert.True(verifier.HasOrphanReferences(invalid));
    }

    private static FixtureDataset BuildSampleDataset(ulong seed)
    {
        return new ReferentialDatasetBuilder()
            .WithVersion("2.1.0")
            .AddTable(new FixtureTableSpec(
                "orders",
                40,
                [
                    new FixtureColumnSpec("order_id", FixtureColumnKind.Int64, IsPrimaryKey: true),
                    new FixtureColumnSpec("customer_id", FixtureColumnKind.ForeignKey),
                    new FixtureColumnSpec("amount", FixtureColumnKind.Decimal),
                    new FixtureColumnSpec("payload", FixtureColumnKind.Bytes, MinLength: 4, MaxLength: 8)
                ]))
            .AddTable(new FixtureTableSpec(
                "customers",
                10,
                [
                    new FixtureColumnSpec("customer_id", FixtureColumnKind.Int64, IsPrimaryKey: true),
                    new FixtureColumnSpec("email", FixtureColumnKind.Email),
                    new FixtureColumnSpec("is_active", FixtureColumnKind.Boolean),
                    new FixtureColumnSpec("created_at", FixtureColumnKind.DateTimeOffset)
                ]))
            .AddForeignKey(new FixtureForeignKeySpec("orders", "customer_id", "customers", "customer_id", ZipfExponent: 0.9))
            .Build(seed);
    }
}
