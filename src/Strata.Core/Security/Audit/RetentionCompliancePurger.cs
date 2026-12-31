using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Security.Audit;

public sealed record RetentionRecord(
    string Id,
    string Category,
    DateTimeOffset TimestampUtc,
    long SizeBytes,
    bool IsOnLegalHold,
    string? DigestHash = null);

public sealed record RetentionPolicy(
    TimeSpan DefaultMaxAge,
    IReadOnlyDictionary<string, TimeSpan> CategoryMaxAges,
    int MinimumRetainCountPerCategory = 0,
    bool RespectLegalHolds = true);

public sealed record PurgeDecision(
    RetentionRecord Record,
    bool ShouldPurge,
    string Reason);

public sealed record PurgeReport(
    DateTimeOffset EvaluatedAtUtc,
    bool IsDryRun,
    int TotalEvaluated,
    int PurgedCount,
    int RetainedCount,
    int LegalHoldSkippedCount,
    long BytesReclaimed,
    IReadOnlyList<RetentionRecord> PurgedRecords,
    IReadOnlyList<RetentionRecord> RetainedRecords,
    string AttestationHash);

public sealed class RetentionCompliancePurger
{
    private readonly RetentionPolicy _policy;
    private readonly Dictionary<string, TimeSpan> _normalizedCategoryAges;

    public RetentionCompliancePurger(RetentionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (policy.DefaultMaxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "Default retention max age must be greater than zero.");
        }

        if (policy.MinimumRetainCountPerCategory < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "Minimum retain count per category cannot be negative.");
        }

        _normalizedCategoryAges = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        if (policy.CategoryMaxAges is not null)
        {
            foreach (KeyValuePair<string, TimeSpan> pair in policy.CategoryMaxAges)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    throw new ArgumentException("Category name in retention policy cannot be blank.", nameof(policy));
                }

                if (pair.Value <= TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(policy),
                        $"Retention max age for category '{pair.Key}' must be greater than zero.");
                }

                _normalizedCategoryAges[pair.Key] = pair.Value;
            }
        }

        _policy = policy;
    }

    public RetentionPolicy Policy => _policy;

    public TimeSpan GetMaxAgeForCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return _policy.DefaultMaxAge;
        }

        return _normalizedCategoryAges.TryGetValue(category, out TimeSpan maxAge)
            ? maxAge
            : _policy.DefaultMaxAge;
    }

    public IReadOnlyList<PurgeDecision> Evaluate(
        IReadOnlyList<RetentionRecord> records,
        DateTimeOffset asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(records);

        DateTimeOffset normalizedAsOf = asOfUtc.ToUniversalTime();
        var protectedIds = new HashSet<string>(StringComparer.Ordinal);

        if (_policy.MinimumRetainCountPerCategory > 0)
        {
            foreach (IGrouping<string, RetentionRecord> group in records
                .Where(r => r is not null)
                .GroupBy(r => r.Category, StringComparer.OrdinalIgnoreCase))
            {
                foreach (RetentionRecord newest in group
                    .OrderByDescending(r => r.TimestampUtc)
                    .ThenBy(r => r.Id, StringComparer.Ordinal)
                    .Take(_policy.MinimumRetainCountPerCategory))
                {
                    protectedIds.Add(newest.Id);
                }
            }
        }

        var decisions = new List<PurgeDecision>(records.Count);

        for (int i = 0; i < records.Count; i++)
        {
            RetentionRecord record = records[i]
                ?? throw new ArgumentException($"Retention record at index {i} is null.", nameof(records));

            if (record.SizeBytes < 0)
            {
                throw new ArgumentException(
                    $"Retention record '{record.Id}' has negative size {record.SizeBytes}.",
                    nameof(records));
            }

            if (_policy.RespectLegalHolds && record.IsOnLegalHold)
            {
                decisions.Add(new PurgeDecision(record, false, "LegalHold"));
                continue;
            }

            if (protectedIds.Contains(record.Id))
            {
                decisions.Add(new PurgeDecision(record, false, "MinimumRetainCount"));
                continue;
            }

            TimeSpan maxAge = GetMaxAgeForCategory(record.Category);
            TimeSpan age = normalizedAsOf - record.TimestampUtc.ToUniversalTime();

            if (age > maxAge)
            {
                decisions.Add(new PurgeDecision(record, true, "Expired"));
            }
            else
            {
                decisions.Add(new PurgeDecision(record, false, "WithinRetentionWindow"));
            }
        }

        return decisions;
    }

    public PurgeReport PreviewPurge(
        IReadOnlyList<RetentionRecord> records,
        DateTimeOffset asOfUtc)
    {
        return BuildReport(records, asOfUtc, isDryRun: true);
    }

    public PurgeReport ExecutePurge(
        IList<RetentionRecord> records,
        DateTimeOffset asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(records);

        var snapshot = records.ToList();
        PurgeReport report = BuildReport(snapshot, asOfUtc, isDryRun: false);

        if (report.PurgedCount > 0)
        {
            var purgedIds = new HashSet<string>(report.PurgedRecords.Select(r => r.Id), StringComparer.Ordinal);
            for (int i = records.Count - 1; i >= 0; i--)
            {
                if (purgedIds.Contains(records[i].Id))
                {
                    records.RemoveAt(i);
                }
            }
        }

        return report;
    }

    public static string ComputeAttestationHash(
        DateTimeOffset evaluatedAtUtc,
        IReadOnlyList<RetentionRecord> purgedRecords)
    {
        ArgumentNullException.ThrowIfNull(purgedRecords);

        var builder = new StringBuilder();
        builder.Append(evaluatedAtUtc.ToUniversalTime().ToString("O"));
        builder.Append('\n');

        foreach (RetentionRecord record in purgedRecords
            .OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            builder.Append(record.Id);
            builder.Append('|');
            builder.Append(record.Category);
            builder.Append('|');
            builder.Append(record.TimestampUtc.ToUniversalTime().ToString("O"));
            builder.Append('|');
            builder.Append(record.SizeBytes);
            builder.Append('|');
            builder.Append(record.DigestHash ?? string.Empty);
            builder.Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexStringLower(digest);
    }

    private PurgeReport BuildReport(
        IReadOnlyList<RetentionRecord> records,
        DateTimeOffset asOfUtc,
        bool isDryRun)
    {
        DateTimeOffset normalizedAsOf = asOfUtc.ToUniversalTime();
        IReadOnlyList<PurgeDecision> decisions = Evaluate(records, normalizedAsOf);

        var purged = new List<RetentionRecord>();
        var retained = new List<RetentionRecord>();
        int legalHoldSkipped = 0;
        long bytesReclaimed = 0;

        foreach (PurgeDecision decision in decisions)
        {
            if (decision.ShouldPurge)
            {
                purged.Add(decision.Record);
                bytesReclaimed += decision.Record.SizeBytes;
            }
            else
            {
                retained.Add(decision.Record);
                if (string.Equals(decision.Reason, "LegalHold", StringComparison.Ordinal))
                {
                    legalHoldSkipped++;
                }
            }
        }

        string attestation = ComputeAttestationHash(normalizedAsOf, purged);

        return new PurgeReport(
            normalizedAsOf,
            isDryRun,
            decisions.Count,
            purged.Count,
            retained.Count,
            legalHoldSkipped,
            bytesReclaimed,
            purged,
            retained,
            attestation);
    }
}
