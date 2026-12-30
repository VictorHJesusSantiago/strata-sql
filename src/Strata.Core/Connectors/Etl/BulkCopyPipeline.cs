using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Strata.Core.Connectors.Etl;

public sealed record BulkCopyOptions
{
    public required string TargetName { get; init; }
    public int BatchSize { get; init; } = 100;
    public int MaxErrors { get; init; }
    public bool AbortOnFirstError { get; init; }
    public bool FallbackToRowByRowOnBatchFailure { get; init; } = true;
    public bool IgnoreNullRows { get; init; } = true;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TargetName))
        {
            throw new ArgumentException("TargetName must be non-empty.", nameof(TargetName));
        }

        if (BatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(BatchSize), BatchSize, "BatchSize must be positive.");
        }

        if (MaxErrors < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxErrors), MaxErrors, "MaxErrors cannot be negative.");
        }
    }
}

public sealed record BulkCopyError(
    long RowIndex,
    int BatchNumber,
    string Stage,
    string Message,
    Exception? Exception);

public sealed record BulkCopyBatchResult(
    int BatchNumber,
    int RowCount,
    int InsertedCount,
    int FailedCount,
    bool UsedRowFallback,
    TimeSpan Elapsed);

public sealed record BulkCopySummary(
    string TargetName,
    long RowsRead,
    long RowsFiltered,
    long RowsInserted,
    long RowsFailed,
    int BatchesAttempted,
    int BatchesSucceeded,
    int BatchesFailed,
    bool Aborted,
    TimeSpan Elapsed,
    IReadOnlyList<BulkCopyError> Errors,
    IReadOnlyList<BulkCopyBatchResult> BatchResults);

public interface IBulkCopySink
{
    void WriteBatch(string targetName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken);
}

public sealed class BulkCopyPipeline
{
    private readonly BulkCopyOptions _options;
    private readonly IBulkCopySink _sink;
    private readonly Func<IReadOnlyDictionary<string, object?>, bool>? _filter;
    private readonly Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>>? _transform;
    private readonly Action<BulkCopyBatchResult>? _onBatchCompleted;

    public BulkCopyPipeline(
        BulkCopyOptions options,
        IBulkCopySink sink,
        Func<IReadOnlyDictionary<string, object?>, bool>? filter = null,
        Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>>? transform = null,
        Action<BulkCopyBatchResult>? onBatchCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);
        options.Validate();

        _options = options;
        _sink = sink;
        _filter = filter;
        _transform = transform;
        _onBatchCompleted = onBatchCompleted;
    }

    public BulkCopySummary Execute(
        IEnumerable<IReadOnlyDictionary<string, object?>?> source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var totalWatch = Stopwatch.StartNew();
        var errors = new List<BulkCopyError>();
        var batchResults = new List<BulkCopyBatchResult>();
        var buffer = new List<(long RowIndex, IReadOnlyDictionary<string, object?> Row)>(_options.BatchSize);

        long rowsRead = 0;
        long rowsFiltered = 0;
        long rowsInserted = 0;
        long rowsFailed = 0;
        int batchesAttempted = 0;
        int batchesSucceeded = 0;
        int batchesFailed = 0;
        bool aborted = false;

        foreach (var rawRow in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rowsRead++;

            if (rawRow is null)
            {
                if (_options.IgnoreNullRows)
                {
                    rowsFiltered++;
                    continue;
                }

                rowsFailed++;
                errors.Add(new BulkCopyError(rowsRead - 1, batchesAttempted + 1, "read", "Encountered null row.", null));
                if (ShouldAbort(errors.Count))
                {
                    aborted = true;
                    break;
                }

                continue;
            }

            IReadOnlyDictionary<string, object?> candidate = rawRow;

            if (_filter is not null)
            {
                bool keep;
                try
                {
                    keep = _filter(candidate);
                }
                catch (Exception ex)
                {
                    rowsFailed++;
                    errors.Add(new BulkCopyError(rowsRead - 1, batchesAttempted + 1, "filter", ex.Message, ex));
                    if (ShouldAbort(errors.Count))
                    {
                        aborted = true;
                        break;
                    }

                    continue;
                }

                if (!keep)
                {
                    rowsFiltered++;
                    continue;
                }
            }

            if (_transform is not null)
            {
                try
                {
                    candidate = _transform(candidate) ?? throw new InvalidOperationException("Transform returned null row.");
                }
                catch (Exception ex)
                {
                    rowsFailed++;
                    errors.Add(new BulkCopyError(rowsRead - 1, batchesAttempted + 1, "transform", ex.Message, ex));
                    if (ShouldAbort(errors.Count))
                    {
                        aborted = true;
                        break;
                    }

                    continue;
                }
            }

            buffer.Add((rowsRead - 1, candidate));

            if (buffer.Count >= _options.BatchSize)
            {
                batchesAttempted++;
                var batchResult = FlushBatch(buffer, batchesAttempted, errors, cancellationToken);
                batchResults.Add(batchResult);
                rowsInserted += batchResult.InsertedCount;
                rowsFailed += batchResult.FailedCount;
                if (batchResult.FailedCount == 0)
                {
                    batchesSucceeded++;
                }
                else
                {
                    batchesFailed++;
                }

                _onBatchCompleted?.Invoke(batchResult);
                buffer.Clear();

                if (ShouldAbort(errors.Count) && batchResult.FailedCount > 0)
                {
                    aborted = true;
                    break;
                }
            }
        }

        if (!aborted && buffer.Count > 0)
        {
            batchesAttempted++;
            var batchResult = FlushBatch(buffer, batchesAttempted, errors, cancellationToken);
            batchResults.Add(batchResult);
            rowsInserted += batchResult.InsertedCount;
            rowsFailed += batchResult.FailedCount;
            if (batchResult.FailedCount == 0)
            {
                batchesSucceeded++;
            }
            else
            {
                batchesFailed++;
            }

            _onBatchCompleted?.Invoke(batchResult);
            buffer.Clear();
        }

        totalWatch.Stop();

        return new BulkCopySummary(
            _options.TargetName,
            rowsRead,
            rowsFiltered,
            rowsInserted,
            rowsFailed,
            batchesAttempted,
            batchesSucceeded,
            batchesFailed,
            aborted,
            totalWatch.Elapsed,
            errors,
            batchResults);
    }

    private BulkCopyBatchResult FlushBatch(
        List<(long RowIndex, IReadOnlyDictionary<string, object?> Row)> buffer,
        int batchNumber,
        List<BulkCopyError> errors,
        CancellationToken cancellationToken)
    {
        var batchWatch = Stopwatch.StartNew();
        var rows = new List<IReadOnlyDictionary<string, object?>>(buffer.Count);
        for (int i = 0; i < buffer.Count; i++)
        {
            rows.Add(buffer[i].Row);
        }

        try
        {
            _sink.WriteBatch(_options.TargetName, rows, cancellationToken);
            batchWatch.Stop();
            return new BulkCopyBatchResult(batchNumber, buffer.Count, buffer.Count, 0, false, batchWatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception batchEx)
        {
            if (!_options.FallbackToRowByRowOnBatchFailure || buffer.Count == 1)
            {
                batchWatch.Stop();
                for (int i = 0; i < buffer.Count; i++)
                {
                    errors.Add(new BulkCopyError(buffer[i].RowIndex, batchNumber, "sink", batchEx.Message, batchEx));
                }

                return new BulkCopyBatchResult(batchNumber, buffer.Count, 0, buffer.Count, false, batchWatch.Elapsed);
            }

            int inserted = 0;
            int failed = 0;
            var singleRow = new IReadOnlyDictionary<string, object?>[1];

            for (int i = 0; i < buffer.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                singleRow[0] = buffer[i].Row;
                try
                {
                    _sink.WriteBatch(_options.TargetName, singleRow, cancellationToken);
                    inserted++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception rowEx)
                {
                    failed++;
                    errors.Add(new BulkCopyError(buffer[i].RowIndex, batchNumber, "sink-fallback", rowEx.Message, rowEx));
                    if (ShouldAbort(errors.Count))
                    {
                        int remaining = buffer.Count - i - 1;
                        failed += remaining;
                        break;
                    }
                }
            }

            batchWatch.Stop();
            return new BulkCopyBatchResult(batchNumber, buffer.Count, inserted, failed, true, batchWatch.Elapsed);
        }
    }

    private bool ShouldAbort(int currentErrorCount)
    {
        if (_options.AbortOnFirstError && currentErrorCount > 0)
        {
            return true;
        }

        return _options.MaxErrors > 0 && currentErrorCount >= _options.MaxErrors;
    }
}
