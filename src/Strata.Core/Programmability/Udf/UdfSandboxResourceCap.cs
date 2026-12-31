using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Programmability.Udf;

public enum QuotaViolationKind
{
    None,
    CallDepthExceeded,
    StepBudgetExceeded,
    MemoryExceeded,
    TimeoutExceeded,
    Cancelled
}

public sealed record UdfQuotaPolicy(
    int MaxCallDepth,
    int MaxSteps,
    long MaxMemoryBytes,
    TimeSpan MaxDuration)
{
    public static UdfQuotaPolicy Default { get; } = new(
        MaxCallDepth: 32,
        MaxSteps: 100_000,
        MaxMemoryBytes: 64L * 1024L * 1024L,
        MaxDuration: TimeSpan.FromSeconds(5));

    public void Validate()
    {
        if (MaxCallDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxCallDepth), "MaxCallDepth must be positive.");
        }
        if (MaxSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSteps), "MaxSteps must be positive.");
        }
        if (MaxMemoryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxMemoryBytes), "MaxMemoryBytes must be positive.");
        }
        if (MaxDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDuration), "MaxDuration must be positive.");
        }
    }
}

public sealed class UdfQuotaExceededException : Exception
{
    public QuotaViolationKind Kind { get; }
    public string LimitDetails { get; }

    public UdfQuotaExceededException(QuotaViolationKind kind, string limitDetails)
        : base($"UDF sandbox quota exceeded ({kind}): {limitDetails}")
    {
        Kind = kind;
        LimitDetails = limitDetails;
    }
}

public sealed record UdfExecutionSnapshot(
    int CurrentDepth,
    int PeakDepth,
    int StepsUsed,
    long MemoryBytesUsed,
    long PeakMemoryBytes,
    TimeSpan Elapsed);

public sealed class UdfSandboxResourceCap
{
    private readonly UdfQuotaPolicy _policy;
    private readonly CancellationToken _cancellationToken;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Stack<string> _frames = new();

    private DateTimeOffset _startedAt;
    private int _peakDepth;
    private int _stepsUsed;
    private long _memoryBytesUsed;
    private long _peakMemoryBytes;

    public sealed class FrameLease : IDisposable
    {
        private readonly UdfSandboxResourceCap _owner;
        private bool _disposed;

        internal FrameLease(UdfSandboxResourceCap owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _owner.ExitFrame();
        }
    }

    public UdfSandboxResourceCap(
        UdfQuotaPolicy? policy = null,
        CancellationToken cancellationToken = default,
        Func<DateTimeOffset>? clock = null)
    {
        _policy = policy ?? UdfQuotaPolicy.Default;
        _policy.Validate();
        _cancellationToken = cancellationToken;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _startedAt = _clock();
    }

    public UdfQuotaPolicy Policy => _policy;

    public FrameLease EnterFrame(string frameName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(frameName);
        CheckHealth();

        int nextDepth = _frames.Count + 1;
        if (nextDepth > _policy.MaxCallDepth)
        {
            throw new UdfQuotaExceededException(
                QuotaViolationKind.CallDepthExceeded,
                $"Entering '{frameName}' reaches depth {nextDepth}, exceeding limit {_policy.MaxCallDepth}.");
        }

        ConsumeSteps(1);
        _frames.Push(frameName);
        if (nextDepth > _peakDepth)
        {
            _peakDepth = nextDepth;
        }

        return new FrameLease(this);
    }

    public void ConsumeSteps(int steps = 1)
    {
        if (steps < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(steps), "Step count cannot be negative.");
        }

        CheckHealth();

        if (steps == 0)
        {
            return;
        }

        long nextTotal = (long)_stepsUsed + steps;
        if (nextTotal > _policy.MaxSteps)
        {
            throw new UdfQuotaExceededException(
                QuotaViolationKind.StepBudgetExceeded,
                $"Requested {steps} step(s) from {_stepsUsed}, exceeding limit {_policy.MaxSteps}.");
        }

        _stepsUsed = (int)nextTotal;
    }

    public void AllocateMemory(long bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Allocated bytes cannot be negative.");
        }

        CheckHealth();

        if (bytes == 0)
        {
            return;
        }

        long nextMemory = checked(_memoryBytesUsed + bytes);
        if (nextMemory > _policy.MaxMemoryBytes)
        {
            throw new UdfQuotaExceededException(
                QuotaViolationKind.MemoryExceeded,
                $"Allocating {bytes} byte(s) reaches {nextMemory}, exceeding limit {_policy.MaxMemoryBytes}.");
        }

        _memoryBytesUsed = nextMemory;
        if (_memoryBytesUsed > _peakMemoryBytes)
        {
            _peakMemoryBytes = _memoryBytesUsed;
        }
    }

    public void ReleaseMemory(long bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Released bytes cannot be negative.");
        }

        _memoryBytesUsed = Math.Max(0L, _memoryBytesUsed - bytes);
    }

    public bool TryCheckHealth(out QuotaViolationKind violation, out string? reason)
    {
        if (_cancellationToken.IsCancellationRequested)
        {
            violation = QuotaViolationKind.Cancelled;
            reason = "Execution was cancelled by token.";
            return false;
        }

        TimeSpan elapsed = _clock() - _startedAt;
        if (elapsed > _policy.MaxDuration)
        {
            violation = QuotaViolationKind.TimeoutExceeded;
            reason = $"Elapsed {elapsed.TotalMilliseconds:F1}ms exceeded limit {_policy.MaxDuration.TotalMilliseconds:F1}ms.";
            return false;
        }

        violation = QuotaViolationKind.None;
        reason = null;
        return true;
    }

    public void CheckHealth()
    {
        if (!TryCheckHealth(out QuotaViolationKind violation, out string? reason))
        {
            throw new UdfQuotaExceededException(violation, reason ?? "Quota check failed.");
        }
    }

    public T ExecuteWithGuard<T>(
        string frameName,
        Func<UdfSandboxResourceCap, T> body,
        long estimatedMemoryBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(body);

        using FrameLease lease = EnterFrame(frameName);
        if (estimatedMemoryBytes > 0)
        {
            AllocateMemory(estimatedMemoryBytes);
        }

        try
        {
            T result = body(this);
            CheckHealth();
            return result;
        }
        finally
        {
            if (estimatedMemoryBytes > 0)
            {
                ReleaseMemory(estimatedMemoryBytes);
            }
        }
    }

    public UdfExecutionSnapshot GetSnapshot()
    {
        TimeSpan elapsed = _clock() - _startedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return new UdfExecutionSnapshot(
            CurrentDepth: _frames.Count,
            PeakDepth: _peakDepth,
            StepsUsed: _stepsUsed,
            MemoryBytesUsed: _memoryBytesUsed,
            PeakMemoryBytes: _peakMemoryBytes,
            Elapsed: elapsed);
    }

    public void Reset()
    {
        if (_frames.Count > 0)
        {
            throw new InvalidOperationException("Cannot reset resource cap while execution frames remain active.");
        }

        _startedAt = _clock();
        _peakDepth = 0;
        _stepsUsed = 0;
        _memoryBytesUsed = 0;
        _peakMemoryBytes = 0;
    }

    private void ExitFrame()
    {
        if (_frames.Count > 0)
        {
            _frames.Pop();
        }
    }
}
