using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Health;

public sealed record WalRecordHeader(
    long Lsn,
    long PrevLsn,
    int LengthBytes,
    uint SegmentId,
    uint Checksum,
    bool IsCheckpoint = false);

public sealed record WalHole(
    long ExpectedStartLsn,
    long ActualNextLsn,
    long MissingByteSpan,
    string Reason);

public sealed record WalAnomaly(
    long Lsn,
    string Code,
    string Description);

public sealed record WalGapAnalysisResult(
    bool IsContiguous,
    long StartLsn,
    long ContiguousWatermarkLsn,
    long HighestObservedLsn,
    int TotalRecords,
    IReadOnlyList<WalHole> Holes,
    IReadOnlyList<WalAnomaly> Anomalies,
    long? LatestCheckpointLsn);

public sealed class WalHoleDetector
{
    private readonly long _expectedStartLsn;
    private readonly int _maxAllowedRecordLength;
    private readonly bool _verifyPrevLsnChain;

    public WalHoleDetector(
        long expectedStartLsn = 0,
        int maxAllowedRecordLength = 64 * 1024 * 1024,
        bool verifyPrevLsnChain = true)
    {
        if (expectedStartLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedStartLsn), "Expected start LSN cannot be negative.");
        }

        if (maxAllowedRecordLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAllowedRecordLength), "Max record length must be positive.");
        }

        _expectedStartLsn = expectedStartLsn;
        _maxAllowedRecordLength = maxAllowedRecordLength;
        _verifyPrevLsnChain = verifyPrevLsnChain;
    }

    public WalGapAnalysisResult Analyze(IEnumerable<WalRecordHeader> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<WalRecordHeader> materialized = records.ToList();
        var anomalies = new List<WalAnomaly>();

        if (materialized.Count == 0)
        {
            return new WalGapAnalysisResult(
                true,
                _expectedStartLsn,
                _expectedStartLsn,
                _expectedStartLsn,
                0,
                Array.Empty<WalHole>(),
                anomalies,
                null);
        }

        var validRecords = new List<WalRecordHeader>(materialized.Count);
        foreach (WalRecordHeader record in materialized)
        {
            if (record.Lsn < 0)
            {
                anomalies.Add(new WalAnomaly(record.Lsn, "WAL001", "Record LSN is negative."));
                continue;
            }

            if (record.LengthBytes <= 0 || record.LengthBytes > _maxAllowedRecordLength)
            {
                anomalies.Add(new WalAnomaly(
                    record.Lsn,
                    "WAL002",
                    $"Record length {record.LengthBytes} is outside valid bounds (0, {_maxAllowedRecordLength}]."));
                continue;
            }

            validRecords.Add(record);
        }

        validRecords.Sort(static (a, b) => a.Lsn.CompareTo(b.Lsn));

        var uniqueRecords = new List<WalRecordHeader>(validRecords.Count);
        var seenLsns = new HashSet<long>();
        foreach (WalRecordHeader record in validRecords)
        {
            if (!seenLsns.Add(record.Lsn))
            {
                anomalies.Add(new WalAnomaly(
                    record.Lsn,
                    "WAL003",
                    $"Duplicate WAL record detected at LSN {record.Lsn}."));
                continue;
            }

            uniqueRecords.Add(record);
        }

        IReadOnlyList<WalHole> holes = FindMissingRanges(uniqueRecords, _expectedStartLsn);

        if (_verifyPrevLsnChain)
        {
            ValidatePrevLsnChain(uniqueRecords, anomalies);
        }

        long contiguousWatermark = ComputeContiguousWatermark(uniqueRecords, _expectedStartLsn);
        long highestObserved = uniqueRecords.Count > 0 ? CalculateNextExpectedLsn(uniqueRecords[^1]) : _expectedStartLsn;
        long? latestCheckpoint = uniqueRecords
            .Where(r => r.IsCheckpoint && r.Lsn <= contiguousWatermark)
            .Select(static r => (long?)r.Lsn)
            .LastOrDefault();

        bool isContiguous = holes.Count == 0 && anomalies.Count == 0;

        return new WalGapAnalysisResult(
            isContiguous,
            _expectedStartLsn,
            contiguousWatermark,
            highestObserved,
            uniqueRecords.Count,
            holes,
            anomalies,
            latestCheckpoint);
    }

    public IReadOnlyList<WalHole> FindMissingRanges(IReadOnlyList<WalRecordHeader> sortedUniqueRecords, long startLsn)
    {
        ArgumentNullException.ThrowIfNull(sortedUniqueRecords);

        var holes = new List<WalHole>();
        long cursor = startLsn;

        foreach (WalRecordHeader record in sortedUniqueRecords)
        {
            if (record.Lsn < cursor)
            {
                holes.Add(new WalHole(
                    cursor,
                    record.Lsn,
                    cursor - record.Lsn,
                    $"Overlapping WAL frame: record at LSN {record.Lsn} starts before expected {cursor}."));
                cursor = Math.Max(cursor, CalculateNextExpectedLsn(record));
                continue;
            }

            if (record.Lsn > cursor)
            {
                long missing = record.Lsn - cursor;
                holes.Add(new WalHole(
                    cursor,
                    record.Lsn,
                    missing,
                    $"Missing WAL range [{cursor}, {record.Lsn}) spanning {missing} bytes."));
            }

            cursor = CalculateNextExpectedLsn(record);
        }

        return holes;
    }

    public bool CanSafelyRecoverTo(WalGapAnalysisResult result, long targetLsn)
    {
        ArgumentNullException.ThrowIfNull(result);
        return targetLsn >= result.StartLsn && targetLsn <= result.ContiguousWatermarkLsn;
    }

    public IReadOnlyList<long> GetOrphanedLsns(WalGapAnalysisResult result, IEnumerable<WalRecordHeader> records)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(records);

        return records
            .Where(r => r.Lsn >= result.ContiguousWatermarkLsn)
            .Select(static r => r.Lsn)
            .Distinct()
            .OrderBy(static lsn => lsn)
            .ToArray();
    }

    public static long CalculateNextExpectedLsn(WalRecordHeader record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return checked(record.Lsn + record.LengthBytes);
    }

    private static long ComputeContiguousWatermark(IReadOnlyList<WalRecordHeader> sortedUniqueRecords, long startLsn)
    {
        long cursor = startLsn;
        foreach (WalRecordHeader record in sortedUniqueRecords)
        {
            if (record.Lsn != cursor)
            {
                break;
            }

            cursor = CalculateNextExpectedLsn(record);
        }

        return cursor;
    }

    private static void ValidatePrevLsnChain(IReadOnlyList<WalRecordHeader> sortedUniqueRecords, List<WalAnomaly> anomalies)
    {
        var knownLsns = new HashSet<long>(sortedUniqueRecords.Select(static r => r.Lsn));

        for (int i = 0; i < sortedUniqueRecords.Count; i++)
        {
            WalRecordHeader record = sortedUniqueRecords[i];
            if (record.PrevLsn == 0 && i == 0)
            {
                continue;
            }

            if (record.PrevLsn >= record.Lsn)
            {
                anomalies.Add(new WalAnomaly(
                    record.Lsn,
                    "WAL004",
                    $"PrevLsn {record.PrevLsn} must be strictly less than record LSN {record.Lsn}."));
            }
            else if (record.PrevLsn > 0 && !knownLsns.Contains(record.PrevLsn))
            {
                anomalies.Add(new WalAnomaly(
                    record.Lsn,
                    "WAL005",
                    $"PrevLsn {record.PrevLsn} does not exist in scanned WAL stream."));
            }
        }
    }
}
