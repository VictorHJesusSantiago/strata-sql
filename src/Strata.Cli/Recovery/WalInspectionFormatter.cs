using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Cli.Recovery;

public enum WalRecordType : byte
{
    Begin = 1,
    Insert = 2,
    Update = 3,
    Delete = 4,
    Commit = 5,
    Rollback = 6,
    Checkpoint = 7,
    PageImage = 8
}

public sealed record WalRecord(
    long Lsn,
    long TransactionId,
    WalRecordType RecordType,
    long PageNumber,
    int PayloadLength,
    uint Checksum,
    DateTimeOffset TimestampUtc,
    string Detail = "");

public sealed record WalAnomaly(
    long Lsn,
    long TransactionId,
    string Code,
    string Message);

public sealed record WalInspectionSummary(
    int RecordCount,
    long? MinLsn,
    long? MaxLsn,
    int TransactionCount,
    int CommittedCount,
    int RolledBackCount,
    int UncommittedCount,
    int CheckpointCount,
    long TotalPayloadBytes,
    IReadOnlyList<WalAnomaly> Anomalies);

public sealed class WalInspectionFormatter
{
    public const uint FrameMagic = 0x57414C31;
    public const int HeaderSizeBytes = 45;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            byte index = (byte)((crc ^ data[i]) & 0xFF);
            crc = (crc >> 8) ^ Crc32Table[index];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    public static byte[] EncodeBinaryFrame(WalRecord record, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(record);
        byte[] buffer = new byte[HeaderSizeBytes + payload.Length];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], FrameMagic);
        BinaryPrimitives.WriteInt64LittleEndian(span[4..12], record.Lsn);
        BinaryPrimitives.WriteInt64LittleEndian(span[12..20], record.TransactionId);
        span[20] = (byte)record.RecordType;
        BinaryPrimitives.WriteInt64LittleEndian(span[21..29], record.PageNumber);
        BinaryPrimitives.WriteInt32LittleEndian(span[29..33], payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(span[33..41], record.TimestampUtc.UtcTicks);

        payload.CopyTo(span[HeaderSizeBytes..]);
        uint crc = ComputeFrameChecksum(span[0..41], payload);
        BinaryPrimitives.WriteUInt32LittleEndian(span[41..45], crc);

        return buffer;
    }

    public static (WalRecord Record, byte[] Payload) ParseBinaryFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < HeaderSizeBytes)
        {
            throw new InvalidDataException($"WAL frame is too short ({frame.Length} bytes; minimum {HeaderSizeBytes}).");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(frame[0..4]);
        if (magic != FrameMagic)
        {
            throw new InvalidDataException($"Invalid WAL frame magic: 0x{magic:X8}.");
        }

        long lsn = BinaryPrimitives.ReadInt64LittleEndian(frame[4..12]);
        long txId = BinaryPrimitives.ReadInt64LittleEndian(frame[12..20]);
        byte typeByte = frame[20];
        if (!Enum.IsDefined(typeof(WalRecordType), typeByte))
        {
            throw new InvalidDataException($"Unknown WAL record type byte: {typeByte}.");
        }

        WalRecordType type = (WalRecordType)typeByte;
        long pageNumber = BinaryPrimitives.ReadInt64LittleEndian(frame[21..29]);
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frame[29..33]);
        long utcTicks = BinaryPrimitives.ReadInt64LittleEndian(frame[33..41]);
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frame[41..45]);

        if (payloadLen < 0 || HeaderSizeBytes + payloadLen > frame.Length)
        {
            throw new InvalidDataException($"Declared payload length {payloadLen} exceeds frame bounds.");
        }

        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException("WAL record timestamp ticks are out of range.");
        }

        ReadOnlySpan<byte> payload = frame.Slice(HeaderSizeBytes, payloadLen);
        uint computedCrc = ComputeFrameChecksum(frame[0..41], payload);
        if (computedCrc != storedCrc)
        {
            throw new InvalidDataException($"WAL CRC32 mismatch at LSN {lsn}: expected 0x{storedCrc:X8}, got 0x{computedCrc:X8}.");
        }

        WalRecord record = new(
            lsn,
            txId,
            type,
            pageNumber,
            payloadLen,
            storedCrc,
            new DateTimeOffset(utcTicks, TimeSpan.Zero));

        return (record, payload.ToArray());
    }

    public WalInspectionSummary Analyze(IReadOnlyList<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return new WalInspectionSummary(0, null, null, 0, 0, 0, 0, 0, 0, Array.Empty<WalAnomaly>());
        }

        List<WalAnomaly> anomalies = new();
        HashSet<long> seenLsns = new();
        HashSet<long> begunTxs = new();
        HashSet<long> committedTxs = new();
        HashSet<long> rolledBackTxs = new();
        HashSet<long> allTxs = new();

        long? prevLsn = null;
        int checkpointCount = 0;
        long totalPayloadBytes = 0;

        foreach (WalRecord rec in records)
        {
            totalPayloadBytes += Math.Max(0, rec.PayloadLength);
            if (!seenLsns.Add(rec.Lsn))
            {
                anomalies.Add(new WalAnomaly(rec.Lsn, rec.TransactionId, "DUPLICATE_LSN", $"Duplicate LSN {rec.Lsn} encountered."));
            }
            else if (prevLsn.HasValue && rec.Lsn <= prevLsn.Value)
            {
                anomalies.Add(new WalAnomaly(rec.Lsn, rec.TransactionId, "NON_MONOTONIC_LSN", $"LSN {rec.Lsn} is not greater than previous LSN {prevLsn.Value}."));
            }

            prevLsn = rec.Lsn;

            if (rec.RecordType == WalRecordType.Checkpoint)
            {
                checkpointCount++;
                continue;
            }

            allTxs.Add(rec.TransactionId);
            switch (rec.RecordType)
            {
                case WalRecordType.Begin:
                    begunTxs.Add(rec.TransactionId);
                    break;
                case WalRecordType.Commit:
                    if (!begunTxs.Contains(rec.TransactionId))
                    {
                        anomalies.Add(new WalAnomaly(rec.Lsn, rec.TransactionId, "ORPHAN_COMMIT", $"Commit for transaction {rec.TransactionId} has no preceding Begin."));
                    }

                    committedTxs.Add(rec.TransactionId);
                    break;
                case WalRecordType.Rollback:
                    if (!begunTxs.Contains(rec.TransactionId))
                    {
                        anomalies.Add(new WalAnomaly(rec.Lsn, rec.TransactionId, "ORPHAN_ROLLBACK", $"Rollback for transaction {rec.TransactionId} has no preceding Begin."));
                    }

                    rolledBackTxs.Add(rec.TransactionId);
                    break;
            }
        }

        int uncommittedCount = 0;
        foreach (long txId in begunTxs.OrderBy(id => id))
        {
            if (!committedTxs.Contains(txId) && !rolledBackTxs.Contains(txId))
            {
                uncommittedCount++;
                long lastLsn = records.Where(r => r.TransactionId == txId).Max(r => r.Lsn);
                anomalies.Add(new WalAnomaly(lastLsn, txId, "UNCOMMITTED_TX", $"Transaction {txId} was never committed or rolled back."));
            }
        }

        return new WalInspectionSummary(
            records.Count,
            records.Min(r => r.Lsn),
            records.Max(r => r.Lsn),
            allTxs.Count,
            committedTxs.Count,
            rolledBackTxs.Count,
            uncommittedCount,
            checkpointCount,
            totalPayloadBytes,
            anomalies);
    }

    public IReadOnlyList<WalRecord> Filter(
        IReadOnlyList<WalRecord> records,
        long? transactionId = null,
        WalRecordType? recordType = null,
        long? minLsn = null,
        long? maxLsn = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        IEnumerable<WalRecord> query = records;

        if (transactionId.HasValue)
        {
            query = query.Where(r => r.TransactionId == transactionId.Value);
        }

        if (recordType.HasValue)
        {
            query = query.Where(r => r.RecordType == recordType.Value);
        }

        if (minLsn.HasValue)
        {
            query = query.Where(r => r.Lsn >= minLsn.Value);
        }

        if (maxLsn.HasValue)
        {
            query = query.Where(r => r.Lsn <= maxLsn.Value);
        }

        return query.ToList();
    }

    public string FormatTable(IReadOnlyList<WalRecord> records, int maxRows = 50)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (maxRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRows), "maxRows must be at least 1.");
        }

        StringBuilder sb = new();
        sb.AppendLine("LSN      | TX       | TYPE       | PAGE    | BYTES  | CRC32      | TIMESTAMP UTC");
        sb.AppendLine(new string('-', 88));

        if (records.Count == 0)
        {
            sb.AppendLine("(no WAL records)");
            return sb.ToString().TrimEnd();
        }

        int take = Math.Min(records.Count, maxRows);
        for (int i = 0; i < take; i++)
        {
            WalRecord r = records[i];
            sb.AppendLine(
                $"{r.Lsn,8} | {r.TransactionId,8} | {r.RecordType.ToString().PadRight(10)} | {r.PageNumber,7} | {r.PayloadLength,6} | 0x{r.Checksum:X8} | {r.TimestampUtc:yyyy-MM-ddTHH:mm:ssZ}");
        }

        if (records.Count > maxRows)
        {
            sb.AppendLine($"... ({records.Count - maxRows} additional record(s) omitted)");
        }

        return sb.ToString().TrimEnd();
    }

    public string FormatSummary(WalInspectionSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        StringBuilder sb = new();
        sb.AppendLine($"WAL Records:     {summary.RecordCount}");
        sb.AppendLine($"LSN Range:       {(summary.MinLsn.HasValue ? $"{summary.MinLsn}..{summary.MaxLsn}" : "n/a")}");
        sb.AppendLine($"Transactions:    {summary.TransactionCount} (committed={summary.CommittedCount}, rolledBack={summary.RolledBackCount}, uncommitted={summary.UncommittedCount})");
        sb.AppendLine($"Checkpoints:     {summary.CheckpointCount}");
        sb.AppendLine($"Payload Bytes:   {summary.TotalPayloadBytes}");
        sb.AppendLine($"Anomalies:       {summary.Anomalies.Count}");

        foreach (WalAnomaly anomaly in summary.Anomalies)
        {
            sb.AppendLine($"  [{anomaly.Code}] LSN={anomaly.Lsn} TX={anomaly.TransactionId}: {anomaly.Message}");
        }

        return sb.ToString().TrimEnd();
    }

    public string FormatTransactionTimeline(IReadOnlyList<WalRecord> records, long transactionId)
    {
        IReadOnlyList<WalRecord> txRecords = Filter(records, transactionId: transactionId)
            .OrderBy(r => r.Lsn)
            .ToList();

        if (txRecords.Count == 0)
        {
            return $"No WAL records found for transaction {transactionId}.";
        }

        StringBuilder sb = new();
        sb.AppendLine($"Transaction {transactionId} Timeline ({txRecords.Count} record(s)):");
        foreach (WalRecord r in txRecords)
        {
            string detailSuffix = string.IsNullOrEmpty(r.Detail) ? string.Empty : $" ({r.Detail})";
            sb.AppendLine($"  -> LSN {r.Lsn}: {r.RecordType} page={r.PageNumber} bytes={r.PayloadLength}{detailSuffix}");
        }

        return sb.ToString().TrimEnd();
    }

    private static uint ComputeFrameChecksum(ReadOnlySpan<byte> headerWithoutCrc, ReadOnlySpan<byte> payload)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < headerWithoutCrc.Length; i++)
        {
            byte index = (byte)((crc ^ headerWithoutCrc[i]) & 0xFF);
            crc = (crc >> 8) ^ Crc32Table[index];
        }

        for (int i = 0; i < payload.Length; i++)
        {
            byte index = (byte)((crc ^ payload[i]) & 0xFF);
            crc = (crc >> 8) ^ Crc32Table[index];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
