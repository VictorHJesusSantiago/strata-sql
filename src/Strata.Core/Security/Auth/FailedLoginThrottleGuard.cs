using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Security.Auth;

public sealed class ThrottleOptions
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan FailureWindow { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan BaseLockout { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxLockout { get; init; } = TimeSpan.FromMinutes(30);
    public double BackoffMultiplier { get; init; } = 2.0;

    public void Validate()
    {
        if (MaxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "MaxAttempts must be positive.");
        }

        if (FailureWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(FailureWindow), FailureWindow, "FailureWindow must be positive.");
        }

        if (BaseLockout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseLockout), BaseLockout, "BaseLockout must be positive.");
        }

        if (MaxLockout < BaseLockout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxLockout),
                MaxLockout,
                "MaxLockout must be greater than or equal to BaseLockout.");
        }

        if (BackoffMultiplier < 1.0 || double.IsNaN(BackoffMultiplier) || double.IsInfinity(BackoffMultiplier))
        {
            throw new ArgumentOutOfRangeException(
                nameof(BackoffMultiplier),
                BackoffMultiplier,
                "BackoffMultiplier must be a finite number >= 1.0.");
        }
    }
}

public sealed record ThrottleDecision(
    bool IsAllowed,
    int RemainingAttempts,
    TimeSpan RetryAfter,
    int LockoutCount,
    string Reason);

public sealed record ThrottleSnapshot(
    string Key,
    int RecentFailureCount,
    int LockoutCount,
    DateTimeOffset? LockedUntil,
    DateTimeOffset? LastFailureAt);

public sealed class FailedLoginThrottleGuard
{
    private readonly ThrottleOptions _options;
    private readonly Dictionary<string, AttemptState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public FailedLoginThrottleGuard(ThrottleOptions? options = null)
    {
        _options = options ?? new ThrottleOptions();
        _options.Validate();
    }

    public ThrottleDecision CheckAllowed(string key, DateTimeOffset? now = null)
    {
        string normalized = NormalizeKey(key);
        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            if (!_states.TryGetValue(normalized, out AttemptState? state))
            {
                return new ThrottleDecision(true, _options.MaxAttempts, TimeSpan.Zero, 0, "Allowed.");
            }

            PruneState(state, currentTime);

            if (state.LockedUntil is DateTimeOffset lockedUntil && lockedUntil > currentTime)
            {
                TimeSpan retryAfter = lockedUntil - currentTime;
                return new ThrottleDecision(false, 0, retryAfter, state.LockoutCount, "Account temporarily locked.");
            }

            int remaining = Math.Max(0, _options.MaxAttempts - state.FailureTimestamps.Count);
            return new ThrottleDecision(true, remaining, TimeSpan.Zero, state.LockoutCount, "Allowed.");
        }
    }

    public ThrottleDecision RecordFailure(string key, DateTimeOffset? now = null)
    {
        string normalized = NormalizeKey(key);
        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            if (!_states.TryGetValue(normalized, out AttemptState? state))
            {
                state = new AttemptState(normalized);
                _states[normalized] = state;
            }

            PruneState(state, currentTime);

            if (state.LockedUntil is DateTimeOffset activeLock && activeLock > currentTime)
            {
                return new ThrottleDecision(
                    false,
                    0,
                    activeLock - currentTime,
                    state.LockoutCount,
                    "Account temporarily locked.");
            }

            state.FailureTimestamps.Add(currentTime);
            state.LastFailureAt = currentTime;

            if (state.FailureTimestamps.Count >= _options.MaxAttempts)
            {
                state.LockoutCount++;
                TimeSpan lockoutDuration = ComputeLockoutDuration(state.LockoutCount);
                state.LockedUntil = currentTime.Add(lockoutDuration);
                state.FailureTimestamps.Clear();

                return new ThrottleDecision(
                    false,
                    0,
                    lockoutDuration,
                    state.LockoutCount,
                    "Maximum failed attempts exceeded; account locked.");
            }

            int remaining = _options.MaxAttempts - state.FailureTimestamps.Count;
            return new ThrottleDecision(
                true,
                remaining,
                TimeSpan.Zero,
                state.LockoutCount,
                "Failed attempt recorded.");
        }
    }

    public void RecordSuccess(string key)
    {
        string normalized = NormalizeKey(key);
        lock (_gate)
        {
            _states.Remove(normalized);
        }
    }

    public bool Unlock(string key)
    {
        string normalized = NormalizeKey(key);
        lock (_gate)
        {
            if (!_states.TryGetValue(normalized, out AttemptState? state))
            {
                return false;
            }

            bool wasLocked = state.LockedUntil.HasValue;
            state.LockedUntil = null;
            state.FailureTimestamps.Clear();
            return wasLocked;
        }
    }

    public ThrottleSnapshot? GetSnapshot(string key, DateTimeOffset? now = null)
    {
        string normalized = NormalizeKey(key);
        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            if (!_states.TryGetValue(normalized, out AttemptState? state))
            {
                return null;
            }

            PruneState(state, currentTime);
            return new ThrottleSnapshot(
                state.Key,
                state.FailureTimestamps.Count,
                state.LockoutCount,
                state.LockedUntil,
                state.LastFailureAt);
        }
    }

    public int PruneExpired(DateTimeOffset? now = null)
    {
        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;
        DateTimeOffset staleCutoff = currentTime.Subtract(_options.FailureWindow);
        int removed = 0;

        lock (_gate)
        {
            List<string> toRemove = [];
            foreach (AttemptState state in _states.Values)
            {
                PruneState(state, currentTime);

                bool isLocked = state.LockedUntil.HasValue && state.LockedUntil.Value > currentTime;
                bool hasRecentFailures = state.FailureTimestamps.Count > 0;
                bool isStale = state.LastFailureAt is null || state.LastFailureAt.Value <= staleCutoff;

                if (!isLocked && !hasRecentFailures && isStale)
                {
                    toRemove.Add(state.Key);
                }
            }

            foreach (string key in toRemove)
            {
                if (_states.Remove(key))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    public TimeSpan ComputeLockoutDuration(int lockoutCount)
    {
        if (lockoutCount <= 0)
        {
            return TimeSpan.Zero;
        }

        double maxSeconds = _options.MaxLockout.TotalSeconds;
        double scaledSeconds = _options.BaseLockout.TotalSeconds;

        for (int i = 1; i < lockoutCount; i++)
        {
            scaledSeconds *= _options.BackoffMultiplier;
            if (scaledSeconds >= maxSeconds || double.IsInfinity(scaledSeconds))
            {
                return _options.MaxLockout;
            }
        }

        return TimeSpan.FromSeconds(Math.Min(scaledSeconds, maxSeconds));
    }

    private void PruneState(AttemptState state, DateTimeOffset currentTime)
    {
        DateTimeOffset windowStart = currentTime.Subtract(_options.FailureWindow);
        state.FailureTimestamps.RemoveAll(ts => ts <= windowStart);

        if (state.LockedUntil is DateTimeOffset lockedUntil && lockedUntil <= currentTime)
        {
            state.LockedUntil = null;
        }
    }

    private static string NormalizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Throttle key must not be null or whitespace.", nameof(key));
        }

        return key.Trim();
    }

    private sealed class AttemptState(string key)
    {
        public string Key { get; } = key;
        public List<DateTimeOffset> FailureTimestamps { get; } = [];
        public int LockoutCount { get; set; }
        public DateTimeOffset? LockedUntil { get; set; }
        public DateTimeOffset? LastFailureAt { get; set; }
    }
}
