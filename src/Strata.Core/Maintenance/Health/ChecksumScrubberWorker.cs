using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Health;

public enum ScrubberState
{
    Idle = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Halted = 4
}

public sealed record ChecksumMismatchEvent(
    long PageId,
    uint ExpectedChecksum,
    uint ActualChecksum,
    DateTimeOffset DetectedAtUtc);

public sealed record ScrubberProgress(
    ScrubberState State,
    long NextPageId,
    long TotalPages,
    long PagesScrubbed,
    long MismatchesFound,
    long ErrorsEncountered,
    double CompletionRatio,
    int ConsecutiveErrorBatches);

public delegate uint PageChecksumCalculator(ReadOnlySpan<byte> data);

public sealed class ChecksumScrubberWorker
{
    private readonly Func<long, byte[]?> _pageReader;
    private readonly PageChecksumCalculator _checksumCalculator;
    private readonly long _totalPages;
    private readonly int _batchSize;
    private readonly int _maxConsecutiveErrorBatches;
    private readonly int _checksumTrailerOffset;
    private readonly List<ChecksumMismatchEvent> _mismatches = new();
    private readonly HashSet<long> _quarantinedPages = new();
    private readonly object _sync = new();

    private ScrubberState _state = ScrubberState.Idle;
    private long _nextPageId;
    private long _pagesScrubbed;
    private long _errorsEncountered;
    private int _consecutiveErrorBatches;

    public ChecksumScrubberWorker(
        Func<long, byte[]?> pageReader,
        long totalPages,
        int batchSize = 64,
        int maxConsecutiveErrorBatches = 3,
        int checksumTrailerOffset = 4,
        PageChecksumCalculator? checksumCalculator = null)
    {
        ArgumentNullException.ThrowIfNull(pageReader);
        if (totalPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalPages), "Total pages cannot be negative.");
        }

        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
        }

        if (maxConsecutiveErrorBatches <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveErrorBatches), "Max consecutive error batches must be positive.");
        }

        if (checksumTrailerOffset < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(checksumTrailerOffset), "Checksum trailer offset must be at least 4 bytes from end.");
        }

        _pageReader = pageReader;
        _totalPages = totalPages;
        _batchSize = batchSize;
        _maxConsecutiveErrorBatches = maxConsecutiveErrorBatches;
        _checksumTrailerOffset = checksumTrailerOffset;
        _checksumCalculator = checksumCalculator ?? CorruptionScrubbingScanner.ComputeChecksum;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_state is ScrubberState.Halted or ScrubberState.Completed)
            {
                throw new InvalidOperationException($"Cannot start scrubber from state {_state}. Call Reset first.");
            }

            _state = _totalPages == 0 ? ScrubberState.Completed : ScrubberState.Running;
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_state == ScrubberState.Running)
            {
                _state = ScrubberState.Paused;
            }
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (_state != ScrubberState.Paused)
            {
                throw new InvalidOperationException($"Cannot resume scrubber from state {_state}.");
            }

            _state = _nextPageId >= _totalPages ? ScrubberState.Completed : ScrubberState.Running;
        }
    }

    public void Reset(long startPageId = 0)
    {
        if (startPageId < 0 || startPageId > _totalPages)
        {
            throw new ArgumentOutOfRangeException(nameof(startPageId), $"Start page must be within [0, {_totalPages}].");
        }

        lock (_sync)
        {
            _nextPageId = startPageId;
            _pagesScrubbed = 0;
            _errorsEncountered = 0;
            _consecutiveErrorBatches = 0;
            _mismatches.Clear();
            _quarantinedPages.Clear();
            _state = ScrubberState.Idle;
        }
    }

    public int RunBatch(DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset timestamp = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_sync)
        {
            if (_state == ScrubberState.Idle)
            {
                Start();
            }

            if (_state != ScrubberState.Running)
            {
                return 0;
            }

            int processedInBatch = 0;
            int errorsInBatch = 0;

            while (processedInBatch < _batchSize && _nextPageId < _totalPages)
            {
                long pageId = _nextPageId++;
                processedInBatch++;

                byte[]? pageData;
                try
                {
                    pageData = _pageReader(pageId);
                }
                catch (Exception)
                {
                    errorsInBatch++;
                    _errorsEncountered++;
                    _quarantinedPages.Add(pageId);
                    continue;
                }

                if (pageData is null || pageData.Length < _checksumTrailerOffset)
                {
                    errorsInBatch++;
                    _errorsEncountered++;
                    _quarantinedPages.Add(pageId);
                    continue;
                }

                int checksumOffset = pageData.Length - _checksumTrailerOffset;
                uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(pageData.AsSpan(checksumOffset, 4));
                uint computedChecksum = _checksumCalculator(pageData.AsSpan(0, checksumOffset));
                _pagesScrubbed++;

                if (storedChecksum != computedChecksum)
                {
                    _mismatches.Add(new ChecksumMismatchEvent(pageId, storedChecksum, computedChecksum, timestamp));
                    _quarantinedPages.Add(pageId);
                }
            }

            if (processedInBatch > 0 && errorsInBatch == processedInBatch)
            {
                _consecutiveErrorBatches++;
                if (_consecutiveErrorBatches >= _maxConsecutiveErrorBatches)
                {
                    _state = ScrubberState.Halted;
                    return processedInBatch;
                }
            }
            else if (processedInBatch > 0)
            {
                _consecutiveErrorBatches = 0;
            }

            if (_nextPageId >= _totalPages)
            {
                _state = ScrubberState.Completed;
            }

            return processedInBatch;
        }
    }

    public ScrubberProgress RunToCompletion(int maxBatches = int.MaxValue)
    {
        if (maxBatches <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatches), "Max batches must be positive.");
        }

        for (int i = 0; i < maxBatches; i++)
        {
            int processed = RunBatch();
            ScrubberProgress progress = GetProgress();
            if (processed == 0 || progress.State is ScrubberState.Completed or ScrubberState.Halted or ScrubberState.Paused)
            {
                return progress;
            }
        }

        return GetProgress();
    }

    public IReadOnlyList<ChecksumMismatchEvent> GetMismatches()
    {
        lock (_sync)
        {
            return _mismatches.ToArray();
        }
    }

    public IReadOnlyCollection<long> GetQuarantinedPages()
    {
        lock (_sync)
        {
            return _quarantinedPages.OrderBy(static id => id).ToArray();
        }
    }

    public bool AcknowledgeAndClearQuarantine(long pageId)
    {
        lock (_sync)
        {
            return _quarantinedPages.Remove(pageId);
        }
    }

    public ScrubberProgress GetProgress()
    {
        lock (_sync)
        {
            double ratio = _totalPages == 0
                ? 1.0
                : Math.Clamp((double)_nextPageId / _totalPages, 0.0, 1.0);

            return new ScrubberProgress(
                _state,
                _nextPageId,
                _totalPages,
                _pagesScrubbed,
                _mismatches.Count,
                _errorsEncountered,
                ratio,
                _consecutiveErrorBatches);
        }
    }
}
