using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Archive;

public enum ValidationSeverity
{
    Info,
    Warning,
    Error
}

public sealed record RestoreValidationIssue(
    ValidationSeverity Severity,
    string Code,
    string Target,
    string Message);

public sealed record RestoreManifestEntry(
    string TableName,
    IReadOnlyList<string> Columns,
    int ExpectedRowCount,
    IReadOnlyList<DumpChunk> Chunks,
    IReadOnlyList<string>? ReferencedTables = null);

public sealed record RestoreTargetSnapshot(
    IReadOnlySet<string> ExistingTables,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ExistingTableColumns,
    long AvailableDiskBytes,
    bool AllowOverwrite = false);

public sealed record RestoreDryRunResult(
    bool CanRestore,
    long TotalRows,
    long TotalBytes,
    IReadOnlyList<RestoreValidationIssue> Issues);

public sealed class RestoreDryRunValidator
{
    private const double OverheadMultiplier = 1.10;
    private const double LowDiskWarningRatio = 0.85;
    private readonly DataDumpChunkSplitter _splitter;

    public RestoreDryRunValidator(DataDumpChunkSplitter? splitter = null)
    {
        _splitter = splitter ?? new DataDumpChunkSplitter();
    }

    public long EstimateRequiredBytes(IReadOnlyList<RestoreManifestEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        long rawBytes = 0;
        foreach (var entry in entries)
        {
            foreach (var chunk in entry.Chunks)
            {
                rawBytes += Math.Max(0, chunk.EstimatedBytes);
            }
        }

        return (long)Math.Ceiling(rawBytes * OverheadMultiplier);
    }

    public RestoreDryRunResult Validate(
        IReadOnlyList<RestoreManifestEntry> entries,
        RestoreTargetSnapshot target,
        DumpChunkOptions? chunkOptions = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(target);

        var options = chunkOptions ?? new DumpChunkOptions();
        var issues = new List<RestoreValidationIssue>();
        var manifestTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.TableName))
            {
                issues.Add(new RestoreValidationIssue(ValidationSeverity.Error, "EMPTY_TABLE_NAME", "<unknown>", "Manifest entry has an empty table name."));
                continue;
            }

            if (!manifestTables.Add(entry.TableName))
            {
                issues.Add(new RestoreValidationIssue(ValidationSeverity.Error, "DUPLICATE_TABLE", entry.TableName, $"Table '{entry.TableName}' appears more than once in the manifest."));
            }
        }

        long totalRows = 0;
        long totalBytes = 0;

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.TableName))
            {
                continue;
            }

            ValidateTargetCompatibility(entry, target, issues);
            ValidateReferences(entry, manifestTables, target.ExistingTables, issues);

            var (entryRows, entryBytes) = ValidateChunks(entry, options, issues);
            totalRows += entryRows;
            totalBytes += entryBytes;

            if (entryRows != entry.ExpectedRowCount)
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Error,
                    "ROW_COUNT_MISMATCH",
                    entry.TableName,
                    $"Expected {entry.ExpectedRowCount} rows for '{entry.TableName}', but found {entryRows}."));
            }
        }

        var requiredBytes = EstimateRequiredBytes(entries);
        ValidateDiskSpace(requiredBytes, target.AvailableDiskBytes, issues);

        var hasErrors = issues.Any(i => i.Severity == ValidationSeverity.Error);
        return new RestoreDryRunResult(!hasErrors, totalRows, totalBytes, issues);
    }

    private (long Rows, long Bytes) ValidateChunks(
        RestoreManifestEntry entry,
        DumpChunkOptions options,
        List<RestoreValidationIssue> issues)
    {
        long rows = 0;
        long bytes = 0;

        if (entry.Chunks.Count == 0 && entry.ExpectedRowCount > 0)
        {
            issues.Add(new RestoreValidationIssue(
                ValidationSeverity.Error,
                "MISSING_CHUNKS",
                entry.TableName,
                $"Table '{entry.TableName}' expects {entry.ExpectedRowCount} rows but contains no chunks."));
            return (0, 0);
        }

        for (var i = 0; i < entry.Chunks.Count; i++)
        {
            var chunk = entry.Chunks[i];
            if (chunk.ChunkIndex != i)
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Error,
                    "CHUNK_SEQUENCE_GAP",
                    entry.TableName,
                    $"Expected chunk index {i} for '{entry.TableName}', found {chunk.ChunkIndex}."));
            }

            if (i == 0 && !chunk.IsFirstForTable)
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Warning,
                    "INVALID_FIRST_FLAG",
                    entry.TableName,
                    $"First chunk of '{entry.TableName}' is missing IsFirstForTable flag."));
            }

            if (i == entry.Chunks.Count - 1 && !chunk.IsLastForTable)
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Warning,
                    "INVALID_LAST_FLAG",
                    entry.TableName,
                    $"Last chunk of '{entry.TableName}' is missing IsLastForTable flag."));
            }

            var expectedChecksum = _splitter.ComputeChunkChecksum(chunk.TableName, chunk.Rows, options.FieldSeparator);
            if (!string.Equals(expectedChecksum, chunk.ChecksumHex, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Error,
                    "CHECKSUM_MISMATCH",
                    $"{entry.TableName}[{chunk.ChunkIndex}]",
                    $"Checksum mismatch on chunk {chunk.ChunkIndex} of '{entry.TableName}'."));
            }

            foreach (var row in chunk.Rows)
            {
                if (row.Values.Count != entry.Columns.Count)
                {
                    issues.Add(new RestoreValidationIssue(
                        ValidationSeverity.Error,
                        "COLUMN_ARITY_MISMATCH",
                        $"{entry.TableName}[{chunk.ChunkIndex}]",
                        $"Row has {row.Values.Count} values, expected {entry.Columns.Count}."));
                }
            }

            rows += chunk.Rows.Count;
            bytes += Math.Max(0, chunk.EstimatedBytes);
        }

        return (rows, bytes);
    }

    private static void ValidateTargetCompatibility(
        RestoreManifestEntry entry,
        RestoreTargetSnapshot target,
        List<RestoreValidationIssue> issues)
    {
        if (!target.ExistingTables.Contains(entry.TableName))
        {
            return;
        }

        if (!target.AllowOverwrite)
        {
            issues.Add(new RestoreValidationIssue(
                ValidationSeverity.Error,
                "TABLE_ALREADY_EXISTS",
                entry.TableName,
                $"Target table '{entry.TableName}' already exists and overwrite is disabled."));
            return;
        }

        issues.Add(new RestoreValidationIssue(
            ValidationSeverity.Warning,
            "TABLE_OVERWRITE",
            entry.TableName,
            $"Target table '{entry.TableName}' already exists and will be overwritten."));

        if (target.ExistingTableColumns.TryGetValue(entry.TableName, out var existingCols))
        {
            var missing = entry.Columns.Except(existingCols, StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Warning,
                    "COLUMN_DRIFT",
                    entry.TableName,
                    $"Existing table '{entry.TableName}' is missing columns: {string.Join(", ", missing)}."));
            }
        }
    }

    private static void ValidateReferences(
        RestoreManifestEntry entry,
        HashSet<string> manifestTables,
        IReadOnlySet<string> existingTables,
        List<RestoreValidationIssue> issues)
    {
        if (entry.ReferencedTables is null)
        {
            return;
        }

        foreach (var targetTable in entry.ReferencedTables)
        {
            if (!manifestTables.Contains(targetTable) && !existingTables.Contains(targetTable))
            {
                issues.Add(new RestoreValidationIssue(
                    ValidationSeverity.Error,
                    "MISSING_REFERENCE",
                    entry.TableName,
                    $"Table '{entry.TableName}' references missing table '{targetTable}'."));
            }
        }
    }

    private static void ValidateDiskSpace(long requiredBytes, long availableBytes, List<RestoreValidationIssue> issues)
    {
        if (requiredBytes > availableBytes)
        {
            issues.Add(new RestoreValidationIssue(
                ValidationSeverity.Error,
                "INSUFFICIENT_DISK_SPACE",
                "target",
                $"Estimated restore footprint ({requiredBytes} bytes) exceeds available disk ({availableBytes} bytes)."));
        }
        else if (availableBytes > 0 && requiredBytes > availableBytes * LowDiskWarningRatio)
        {
            issues.Add(new RestoreValidationIssue(
                ValidationSeverity.Warning,
                "LOW_DISK_SPACE",
                "target",
                $"Estimated restore footprint ({requiredBytes} bytes) consumes over 85% of available disk ({availableBytes} bytes)."));
        }
    }
}
