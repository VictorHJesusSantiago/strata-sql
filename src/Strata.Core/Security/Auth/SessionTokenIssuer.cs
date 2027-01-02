using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Security.Auth;

public sealed class SessionTokenOptions
{
    public const int MinimumSecretKeyBytes = 16;

    public required byte[] SecretKey { get; init; }
    public string Issuer { get; init; } = "strata-sql";
    public string Audience { get; init; } = "strata-clients";
    public TimeSpan DefaultLifetime { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromMinutes(1);

    public void Validate()
    {
        if (SecretKey is null || SecretKey.Length < MinimumSecretKeyBytes)
        {
            throw new ArgumentException(
                $"SecretKey must be at least {MinimumSecretKeyBytes} bytes.",
                nameof(SecretKey));
        }

        if (string.IsNullOrWhiteSpace(Issuer))
        {
            throw new ArgumentException("Issuer must not be null or whitespace.", nameof(Issuer));
        }

        if (string.IsNullOrWhiteSpace(Audience))
        {
            throw new ArgumentException("Audience must not be null or whitespace.", nameof(Audience));
        }

        if (DefaultLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DefaultLifetime),
                DefaultLifetime,
                "DefaultLifetime must be greater than zero.");
        }

        if (ClockSkew < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ClockSkew),
                ClockSkew,
                "ClockSkew must not be negative.");
        }
    }
}

public sealed record SessionClaims(
    string TokenId,
    string Subject,
    IReadOnlyList<string> Roles,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string Issuer,
    string Audience);

public sealed record SessionValidationResult(
    bool IsValid,
    SessionClaims? Claims,
    string FailureReason);

public sealed class SessionTokenIssuer
{
    private readonly SessionTokenOptions _options;
    private readonly byte[] _secretKeyCopy;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedTokens = new(StringComparer.Ordinal);

    public SessionTokenIssuer(SessionTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _secretKeyCopy = options.SecretKey.ToArray();
    }

    public string Issue(
        string subject,
        IEnumerable<string>? roles = null,
        TimeSpan? lifetime = null,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        TimeSpan effectiveLifetime = lifetime ?? _options.DefaultLifetime;
        if (effectiveLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), effectiveLifetime, "Lifetime must be positive.");
        }

        DateTimeOffset issuedAt = now ?? DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt = issuedAt.Add(effectiveLifetime);
        string[] normalizedRoles = roles?
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        string tokenId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        SessionClaims claims = new(
            tokenId,
            subject.Trim(),
            normalizedRoles,
            issuedAt,
            expiresAt,
            _options.Issuer,
            _options.Audience);

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(claims);
        string encodedPayload = Base64UrlEncode(payloadBytes);
        byte[] signatureBytes = ComputeSignature(encodedPayload);
        string encodedSignature = Base64UrlEncode(signatureBytes);

        return $"{encodedPayload}.{encodedSignature}";
    }

    public SessionValidationResult Validate(string token, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new SessionValidationResult(false, null, "Token is empty.");
        }

        int separatorIndex = token.IndexOf('.');
        if (separatorIndex <= 0 || separatorIndex != token.LastIndexOf('.') || separatorIndex == token.Length - 1)
        {
            return new SessionValidationResult(false, null, "Token format is invalid.");
        }

        string encodedPayload = token[..separatorIndex];
        string encodedSignature = token[(separatorIndex + 1)..];

        if (!TryBase64UrlDecode(encodedSignature, out byte[] providedSignature))
        {
            return new SessionValidationResult(false, null, "Token signature is malformed.");
        }

        byte[] expectedSignature = ComputeSignature(encodedPayload);
        if (!CryptographicOperations.FixedTimeEquals(expectedSignature, providedSignature))
        {
            return new SessionValidationResult(false, null, "Token signature is invalid.");
        }

        if (!TryBase64UrlDecode(encodedPayload, out byte[] payloadBytes))
        {
            return new SessionValidationResult(false, null, "Token payload is malformed.");
        }

        SessionClaims? claims;
        try
        {
            claims = JsonSerializer.Deserialize<SessionClaims>(payloadBytes);
        }
        catch (JsonException)
        {
            return new SessionValidationResult(false, null, "Token payload JSON is invalid.");
        }

        if (claims is null ||
            string.IsNullOrWhiteSpace(claims.TokenId) ||
            string.IsNullOrWhiteSpace(claims.Subject))
        {
            return new SessionValidationResult(false, null, "Token claims are incomplete.");
        }

        if (!string.Equals(claims.Issuer, _options.Issuer, StringComparison.Ordinal))
        {
            return new SessionValidationResult(false, null, "Token issuer mismatch.");
        }

        if (!string.Equals(claims.Audience, _options.Audience, StringComparison.Ordinal))
        {
            return new SessionValidationResult(false, null, "Token audience mismatch.");
        }

        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;
        if (claims.IssuedAt > currentTime.Add(_options.ClockSkew))
        {
            return new SessionValidationResult(false, null, "Token is not yet valid.");
        }

        if (claims.ExpiresAt.Add(_options.ClockSkew) <= currentTime)
        {
            return new SessionValidationResult(false, null, "Token has expired.");
        }

        if (IsRevoked(claims.TokenId))
        {
            return new SessionValidationResult(false, null, "Token has been revoked.");
        }

        return new SessionValidationResult(true, claims, string.Empty);
    }

    public void Revoke(string tokenId, DateTimeOffset? expiresAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);
        DateTimeOffset retention = expiresAt ?? DateTimeOffset.MaxValue;
        _revokedTokens[tokenId] = retention;
    }

    public bool IsRevoked(string tokenId)
    {
        if (string.IsNullOrWhiteSpace(tokenId))
        {
            return false;
        }

        return _revokedTokens.ContainsKey(tokenId);
    }

    public int PruneRevokedTokens(DateTimeOffset? now = null)
    {
        DateTimeOffset cutoff = now ?? DateTimeOffset.UtcNow;
        int removed = 0;

        foreach (KeyValuePair<string, DateTimeOffset> entry in _revokedTokens)
        {
            if (entry.Value.Add(_options.ClockSkew) <= cutoff && _revokedTokens.TryRemove(entry.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    public string Refresh(string token, TimeSpan? lifetime = null, DateTimeOffset? now = null)
    {
        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;
        SessionValidationResult validation = Validate(token, currentTime);
        if (!validation.IsValid || validation.Claims is null)
        {
            throw new InvalidOperationException($"Cannot refresh token: {validation.FailureReason}");
        }

        Revoke(validation.Claims.TokenId, validation.Claims.ExpiresAt);
        return Issue(validation.Claims.Subject, validation.Claims.Roles, lifetime, currentTime);
    }

    private byte[] ComputeSignature(string encodedPayload)
    {
        byte[] data = Encoding.ASCII.GetBytes(encodedPayload);
        return HMACSHA256.HashData(_secretKeyCopy, data);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        string padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            case 1:
                return false;
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
