using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Migrations.Archive;

public sealed record DumpRow(string TableName, IReadOnlyList<string?> Values);

public sealed record DumpChunkOptions(
    int MaxRowsPerChunk = 1000,
    long MaxBytesPerChunk = 1024 * 1024,
    string FieldSeparator = ",");

public sealed record DumpChunk(
    int ChunkIndex,
    string TableName,
    IReadOnlyList<DumpRow> Rows,
    long EstimatedBytes,
    string ChecksumHex,
    bool IsFirstForTable,
    bool IsLastForTable);

public sealed record DumpSplitSummary(
    int TotalChunks,
    long TotalRows,
    long TotalBytes,
    IReadOnlyDictionary<string, int> ChunksPerTable);

public sealed class DataDumpChunkSplitter
{
    private const string NullToken = "\\N";

    public IReadOnlyList<DumpChunk> Split(IReadOnlyList<DumpRow> rows, DumpChunkOptions options)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (rows.Count == 0)
        {
            return Array.Empty<DumpChunk>();
        }

        var grouped = new List<(string Table, List<DumpRow> Rows)>();
        var tableMap = new Dictionary<string, List<DumpRow>>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.TableName))
            {
                throw new ArgumentException("Row table name cannot be null or whitespace.", nameof(rows));
            }

            if (!tableMap.TryGetValue(row.TableName, out var bucket))
            {
                bucket = new List<DumpRow>();
                tableMap[row.TableName] = bucket;
                grouped.Add((row.TableName, bucket));
            }

            bucket.Add(row);
        }

        var chunks = new List<DumpChunk>();
        foreach (var (tableName, tableRows) in grouped)
        {
            var tableChunks = SplitTableRows(tableName, tableRows, options);
            chunks.AddRange(tableChunks);
        }

        return chunks;
    }

    public string FormatRow(DumpRow row, string separator)
    {
        ArgumentNullException.ThrowIfNull(row);
        ValidateSeparator(separator);

        if (row.Values.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < row.Values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(separator);
            }

            var value = row.Values[i];
            if (value is null)
            {
                sb.Append(NullToken);
            }
            else if (NeedsQuoting(value, separator))
            {
                sb.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(value);
            }
        }

        return sb.ToString();
    }

    public long EstimateRowBytes(DumpRow row, string separator)
    {
        var formatted = FormatRow(row, separator);
        return Encoding.UTF8.GetByteCount(formatted) + 1;
    }

    public string ComputeChunkChecksum(string tableName, IReadOnlyList<DumpRow> rows, string separator)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        ValidateSeparator(separator);

        var sb = new StringBuilder();
        sb.Append(tableName.ToLowerInvariant()).Append('\n');
        foreach (var row in rows)
        {
            sb.Append(FormatRow(row, separator)).Append('\n');
        }

        var payload = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = SHA256.HashData(payload);
        return Convert.ToHexString(hash);
    }

    public DumpSplitSummary Summarize(IReadOnlyList<DumpChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        long totalRows = 0;
        long totalBytes = 0;
        var perTable = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in chunks)
        {
            totalRows += chunk.Rows.Count;
            totalBytes += chunk.EstimatedBytes;
            perTable.TryGetValue(chunk.TableName, out var count);
            perTable[chunk.TableName] = count + 1;
        }

        return new DumpSplitSummary(chunks.Count, totalRows, totalBytes, perTable);
    }

    private List<DumpChunk> SplitTableRows(string tableName, List<DumpRow> tableRows, DumpChunkOptions options)
    {
        var drafts = new List<(List<DumpRow> Rows, long Bytes)>();
        var currentRows = new List<DumpRow>();
        long currentBytes = 0;

        foreach (var row in tableRows)
        {
            var rowBytes = EstimateRowBytes(row, options.FieldSeparator);
            var exceedsRows = currentRows.Count >= options.MaxRowsPerChunk;
            var exceedsBytes = currentRows.Count > 0 && currentBytes + rowBytes > options.MaxBytesPerChunk;

            if (exceedsRows || exceedsBytes)
            {
                drafts.Add((currentRows, currentBytes));
                currentRows = new List<DumpRow>();
                currentBytes = 0;
            }

            currentRows.Add(row);
            currentBytes += rowBytes;
        }

        if (currentRows.Count > 0)
        {
            drafts.Add((currentRows, currentBytes));
        }

        var result = new List<DumpChunk>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var (rows, bytes) = drafts[i];
            var checksum = ComputeChunkChecksum(tableName, rows, options.FieldSeparator);
            result.Add(new DumpChunk(
                ChunkIndex: i,
                TableName: tableName,
                Rows: rows.AsReadOnly(),
                EstimatedBytes: bytes,
                ChecksumHex: checksum,
                IsFirstForTable: i == 0,
                IsLastForTable: i == drafts.Count - 1));
        }

        return result;
    }

    private static bool NeedsQuoting(string value, string separator)
    {
        return value.Contains(separator, StringComparison.Ordinal)
            || value.Contains('"', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal)
            || value.Contains('\r', StringComparison.Ordinal)
            || string.Equals(value, NullToken, StringComparison.Ordinal);
    }

    private static void ValidateOptions(DumpChunkOptions options)
    {
        if (options.MaxRowsPerChunk < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRowsPerChunk must be at least 1.");
        }

        if (options.MaxBytesPerChunk < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBytesPerChunk must be at least 1.");
        }

        ValidateSeparator(options.FieldSeparator);
    }

    private static void ValidateSeparator(string separator)
    {
        if (string.IsNullOrEmpty(separator))
        {
            throw new ArgumentException("Field separator cannot be null or empty.", nameof(separator));
        }

        if (separator.Contains('"', StringComparison.Ordinal)
            || separator.Contains('\n', StringComparison.Ordinal)
            || separator.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("Field separator cannot contain quotes or newline characters.", nameof(separator));
        }
    }
}
