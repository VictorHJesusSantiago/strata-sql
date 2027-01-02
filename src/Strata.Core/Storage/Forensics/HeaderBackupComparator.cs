using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Storage.Forensics;

public enum FieldDivergenceSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum HeaderRestorabilityStatus
{
    ExactMatch = 0,
    CompatibleRestorable = 1,
    RequiresMigration = 2,
    Incompatible = 3,
    Corrupted = 4
}

public sealed record DatabaseHeaderSnapshot(
    uint Magic,
    ushort FormatVersion,
    int PageSize,
    long TotalPages,
    long CheckpointLsn,
    long LastBackupLsn,
    uint Flags,
    Guid DatabaseId,
    uint EncryptionEpoch,
    long CreatedUtcTicks,
    uint Checksum);

public sealed record HeaderFieldDifference(
    string FieldName,
    string PrimaryValue,
    string BackupValue,
    FieldDivergenceSeverity Severity,
    string Explanation);

public sealed record HeaderComparisonReport(
    bool AreIdentical,
    bool PrimaryChecksumValid,
    bool BackupChecksumValid,
    long LsnDelta,
    IReadOnlyList<HeaderFieldDifference> Differences,
    HeaderRestorabilityStatus Restorability);

public sealed class HeaderBackupComparator
{
    public const int SerializedHeaderSize = 80;
    public const uint ExpectedMagic = 0x53545241u;
    private const int ChecksumOffset = 76;

    public HeaderComparisonReport CompareSnapshots(
        DatabaseHeaderSnapshot primary,
        DatabaseHeaderSnapshot backup)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(backup);

        uint primaryExpectedCrc = ComputeSnapshotChecksum(primary);
        uint backupExpectedCrc = ComputeSnapshotChecksum(backup);
        bool primaryCrcValid = primary.Checksum == primaryExpectedCrc;
        bool backupCrcValid = backup.Checksum == backupExpectedCrc;

        List<HeaderFieldDifference> differences = new();

        if (primary.Magic != backup.Magic)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.Magic),
                $"0x{primary.Magic:X8}",
                $"0x{backup.Magic:X8}",
                FieldDivergenceSeverity.Critical,
                "Database magic signature differs between primary and backup."));
        }

        if (primary.DatabaseId != backup.DatabaseId)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.DatabaseId),
                primary.DatabaseId.ToString("D"),
                backup.DatabaseId.ToString("D"),
                FieldDivergenceSeverity.Critical,
                "Database instance identity GUID does not match backup header."));
        }

        if (primary.PageSize != backup.PageSize)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.PageSize),
                primary.PageSize.ToString(),
                backup.PageSize.ToString(),
                FieldDivergenceSeverity.Critical,
                "Page size mismatch prevents direct physical page restore."));
        }

        if (primary.FormatVersion != backup.FormatVersion)
        {
            FieldDivergenceSeverity severity = backup.FormatVersion < primary.FormatVersion
                ? FieldDivergenceSeverity.Warning
                : FieldDivergenceSeverity.Critical;
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.FormatVersion),
                primary.FormatVersion.ToString(),
                backup.FormatVersion.ToString(),
                severity,
                severity == FieldDivergenceSeverity.Warning
                    ? "Backup uses an older format version and requires migration."
                    : "Backup uses a newer format version than primary."));
        }

        if (primary.EncryptionEpoch != backup.EncryptionEpoch)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.EncryptionEpoch),
                primary.EncryptionEpoch.ToString(),
                backup.EncryptionEpoch.ToString(),
                FieldDivergenceSeverity.Warning,
                "Encryption epoch differs; matching key version must be available."));
        }

        if (primary.Flags != backup.Flags)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.Flags),
                $"0x{primary.Flags:X8}",
                $"0x{backup.Flags:X8}",
                FieldDivergenceSeverity.Warning,
                "Header feature flags differ between primary and backup."));
        }

        if (primary.TotalPages != backup.TotalPages)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.TotalPages),
                primary.TotalPages.ToString(),
                backup.TotalPages.ToString(),
                FieldDivergenceSeverity.Info,
                "Total allocated page count changed since backup was captured."));
        }

        if (primary.CheckpointLsn != backup.CheckpointLsn)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.CheckpointLsn),
                primary.CheckpointLsn.ToString(),
                backup.CheckpointLsn.ToString(),
                FieldDivergenceSeverity.Info,
                "Checkpoint LSN progressed between backup and primary."));
        }

        if (primary.LastBackupLsn != backup.LastBackupLsn)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.LastBackupLsn),
                primary.LastBackupLsn.ToString(),
                backup.LastBackupLsn.ToString(),
                FieldDivergenceSeverity.Info,
                "Last recorded backup LSN differs."));
        }

        if (primary.CreatedUtcTicks != backup.CreatedUtcTicks)
        {
            differences.Add(new HeaderFieldDifference(
                nameof(DatabaseHeaderSnapshot.CreatedUtcTicks),
                primary.CreatedUtcTicks.ToString(),
                backup.CreatedUtcTicks.ToString(),
                FieldDivergenceSeverity.Critical,
                "Database creation timestamp differs, indicating unrelated lineage."));
        }

        long lsnDelta = primary.CheckpointLsn - backup.CheckpointLsn;
        HeaderRestorabilityStatus restorability = EvaluateRestorability(primaryCrcValid, backupCrcValid, primary, backup, differences);
        bool areIdentical = differences.Count == 0 && primary.Checksum == backup.Checksum;

        return new HeaderComparisonReport(
            areIdentical,
            primaryCrcValid,
            backupCrcValid,
            lsnDelta,
            differences,
            restorability);
    }

    public HeaderComparisonReport CompareBuffers(
        ReadOnlySpan<byte> primaryHeader,
        ReadOnlySpan<byte> backupHeader)
    {
        DatabaseHeaderSnapshot primary = DeserializeHeader(primaryHeader);
        DatabaseHeaderSnapshot backup = DeserializeHeader(backupHeader);
        return CompareSnapshots(primary, backup);
    }

    public static void SerializeHeader(DatabaseHeaderSnapshot snapshot, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (destination.Length < SerializedHeaderSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {SerializedHeaderSize} bytes.", nameof(destination));
        }

        Span<byte> slice = destination.Slice(0, SerializedHeaderSize);
        slice.Clear();

        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(0, 4), snapshot.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(4, 2), snapshot.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(slice.Slice(8, 4), snapshot.PageSize);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(12, 8), snapshot.TotalPages);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(20, 8), snapshot.CheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(28, 8), snapshot.LastBackupLsn);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(36, 4), snapshot.Flags);
        snapshot.DatabaseId.TryWriteBytes(slice.Slice(40, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(56, 4), snapshot.EncryptionEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(60, 8), snapshot.CreatedUtcTicks);

        uint crc = Crc32CastagnoliChecksum.ComputeWithZeroedSlice(slice, ChecksumOffset, sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(ChecksumOffset, 4), crc);
    }

    public static DatabaseHeaderSnapshot DeserializeHeader(ReadOnlySpan<byte> source)
    {
        if (source.Length < SerializedHeaderSize)
        {
            throw new ArgumentException($"Source buffer must be at least {SerializedHeaderSize} bytes.", nameof(source));
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(4, 2));
        int pageSize = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(8, 4));
        long totalPages = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(12, 8));
        long checkpointLsn = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(20, 8));
        long lastBackupLsn = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(28, 8));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(36, 4));
        Guid dbId = new(source.Slice(40, 16));
        uint encryptionEpoch = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(56, 4));
        long createdTicks = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(60, 8));
        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(ChecksumOffset, 4));

        return new DatabaseHeaderSnapshot(
            magic,
            version,
            pageSize,
            totalPages,
            checkpointLsn,
            lastBackupLsn,
            flags,
            dbId,
            encryptionEpoch,
            createdTicks,
            checksum);
    }

    public static uint ComputeSnapshotChecksum(DatabaseHeaderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        Span<byte> buffer = stackalloc byte[SerializedHeaderSize];
        SerializeHeader(snapshot, buffer);
        return BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(ChecksumOffset, 4));
    }

    public static HeaderRestorabilityStatus EvaluateRestorability(HeaderComparisonReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Restorability;
    }

    private static HeaderRestorabilityStatus EvaluateRestorability(
        bool primaryCrcValid,
        bool backupCrcValid,
        DatabaseHeaderSnapshot primary,
        DatabaseHeaderSnapshot backup,
        IReadOnlyList<HeaderFieldDifference> differences)
    {
        if (!backupCrcValid || backup.Magic != ExpectedMagic)
        {
            return HeaderRestorabilityStatus.Corrupted;
        }

        if (differences.Any(static d => d.Severity == FieldDivergenceSeverity.Critical))
        {
            return HeaderRestorabilityStatus.Incompatible;
        }

        if (backup.FormatVersion < primary.FormatVersion)
        {
            return HeaderRestorabilityStatus.RequiresMigration;
        }

        if (differences.Count == 0 && primaryCrcValid)
        {
            return HeaderRestorabilityStatus.ExactMatch;
        }

        return HeaderRestorabilityStatus.CompatibleRestorable;
    }
}
