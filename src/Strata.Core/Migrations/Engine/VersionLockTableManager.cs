using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Migrations.Engine;

public sealed record AppliedMigrationRecord(
    string Version,
    string Name,
    string ChecksumSha256,
    DateTimeOffset AppliedAtUtc,
    long DurationMs,
    string AppliedBy);

public sealed record MigrationLockLease(
    string OwnerId,
    string Token,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed class VersionLockTableManager
{
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<string, AppliedMigrationRecord> _applied = new(StringComparer.OrdinalIgnoreCase);
    private MigrationLockLease? _activeLock;

    public VersionLockTableManager(Func<DateTimeOffset>? utcNowProvider = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public int AppliedCount
    {
        get
        {
            lock (_gate)
            {
                return _applied.Count;
            }
        }
    }

    public MigrationLockLease AcquireLock(string ownerId, TimeSpan ttl)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ArgumentException("Lock owner ID must not be empty.", nameof(ownerId));
        }

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Lock TTL must be positive.");
        }

        string trimmedOwner = ownerId.Trim();
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            ClearExpiredLock(now);

            if (_activeLock is not null)
            {
                if (string.Equals(_activeLock.OwnerId, trimmedOwner, StringComparison.OrdinalIgnoreCase))
                {
                    _activeLock = _activeLock with { ExpiresAtUtc = now + ttl };
                    return _activeLock;
                }

                throw new InvalidOperationException(
                    $"Migration lock is currently held by '{_activeLock.OwnerId}' until {_activeLock.ExpiresAtUtc:O}.");
            }

            string token = Guid.NewGuid().ToString("N");
            _activeLock = new MigrationLockLease(trimmedOwner, token, now, now + ttl);
            return _activeLock;
        }
    }

    public MigrationLockLease RenewLock(string token, TimeSpan ttl)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("Lock token must not be empty.", nameof(token));
        }

        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "Lock TTL must be positive.");
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            ClearExpiredLock(now);

            if (_activeLock is null || !string.Equals(_activeLock.Token, token, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Cannot renew lock: token is invalid or lease has expired.");
            }

            _activeLock = _activeLock with { ExpiresAtUtc = now + ttl };
            return _activeLock;
        }
    }

    public bool ReleaseLock(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("Lock token must not be empty.", nameof(token));
        }

        lock (_gate)
        {
            ClearExpiredLock(_utcNow());
            if (_activeLock is null || !string.Equals(_activeLock.Token, token, StringComparison.Ordinal))
            {
                return false;
            }

            _activeLock = null;
            return true;
        }
    }

    public bool IsLocked()
    {
        lock (_gate)
        {
            ClearExpiredLock(_utcNow());
            return _activeLock is not null;
        }
    }

    public MigrationLockLease? GetActiveLock()
    {
        lock (_gate)
        {
            ClearExpiredLock(_utcNow());
            return _activeLock;
        }
    }

    public AppliedMigrationRecord RecordApplied(
        string version,
        string name,
        string checksumSha256,
        long durationMs,
        string appliedBy,
        string? lockToken = null)
    {
        MigrationScriptManifest.ValidateVersion(version);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Migration name must not be empty.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(checksumSha256))
        {
            throw new ArgumentException("Checksum must not be empty.", nameof(checksumSha256));
        }

        if (durationMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must not be negative.");
        }

        if (string.IsNullOrWhiteSpace(appliedBy))
        {
            throw new ArgumentException("AppliedBy must not be empty.", nameof(appliedBy));
        }

        string trimmedVersion = version.Trim();
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            ValidateLockTokenIfNeeded(lockToken, now);

            if (_applied.ContainsKey(trimmedVersion))
            {
                throw new InvalidOperationException($"Migration version '{trimmedVersion}' is already applied.");
            }

            var record = new AppliedMigrationRecord(
                trimmedVersion,
                name.Trim(),
                checksumSha256.Trim().ToLowerInvariant(),
                now,
                durationMs,
                appliedBy.Trim());

            _applied[trimmedVersion] = record;
            return record;
        }
    }

    public bool RecordRolledBack(string version, string? lockToken = null)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("Migration version must not be empty.", nameof(version));
        }

        lock (_gate)
        {
            ValidateLockTokenIfNeeded(lockToken, _utcNow());
            return _applied.Remove(version.Trim());
        }
    }

    public bool IsApplied(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        lock (_gate)
        {
            return _applied.ContainsKey(version.Trim());
        }
    }

    public AppliedMigrationRecord? GetAppliedRecord(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        lock (_gate)
        {
            return _applied.GetValueOrDefault(version.Trim());
        }
    }

    public IReadOnlyList<AppliedMigrationRecord> GetAppliedHistory()
    {
        lock (_gate)
        {
            List<AppliedMigrationRecord> list = _applied.Values.ToList();
            list.Sort((a, b) =>
            {
                int versionCmp = MigrationScriptManifest.CompareVersions(a.Version, b.Version);
                return versionCmp != 0 ? versionCmp : a.AppliedAtUtc.CompareTo(b.AppliedAtUtc);
            });
            return list;
        }
    }

    public string? GetCurrentVersion()
    {
        IReadOnlyList<AppliedMigrationRecord> history = GetAppliedHistory();
        return history.Count == 0 ? null : history[^1].Version;
    }

    private void ClearExpiredLock(DateTimeOffset now)
    {
        if (_activeLock is not null && now >= _activeLock.ExpiresAtUtc)
        {
            _activeLock = null;
        }
    }

    private void ValidateLockTokenIfNeeded(string? lockToken, DateTimeOffset now)
    {
        ClearExpiredLock(now);
        if (_activeLock is not null)
        {
            if (string.IsNullOrWhiteSpace(lockToken) ||
                !string.Equals(_activeLock.Token, lockToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A valid active lock token is required while the lock is held.");
            }
        }
        else if (lockToken is not null)
        {
            throw new InvalidOperationException("The provided lock token is no longer active.");
        }
    }
}
