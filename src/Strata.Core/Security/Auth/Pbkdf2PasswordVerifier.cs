using System;
using System.Security.Cryptography;

namespace Strata.Core.Security.Auth;

public sealed record PasswordHashRecord(
    string Algorithm,
    int Iterations,
    string SaltBase64,
    string HashBase64);

public sealed record PasswordVerificationResult(
    bool IsValid,
    bool NeedsRehash,
    string Reason);

public sealed class Pbkdf2Options
{
    public const string DefaultAlgorithm = "PBKDF2-SHA256";
    public const int MinIterations = 10_000;
    public const int MaxIterations = 1_000_000;

    public string Algorithm { get; init; } = DefaultAlgorithm;
    public int DefaultIterations { get; init; } = 100_000;
    public int SaltSizeBytes { get; init; } = 16;
    public int HashSizeBytes { get; init; } = 32;

    public void Validate()
    {
        if (DefaultIterations < MinIterations || DefaultIterations > MaxIterations)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DefaultIterations),
                DefaultIterations,
                $"Iterations must be between {MinIterations} and {MaxIterations}.");
        }

        if (SaltSizeBytes < 8 || SaltSizeBytes > 128)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SaltSizeBytes),
                SaltSizeBytes,
                "Salt size must be between 8 and 128 bytes.");
        }

        if (HashSizeBytes < 16 || HashSizeBytes > 128)
        {
            throw new ArgumentOutOfRangeException(
                nameof(HashSizeBytes),
                HashSizeBytes,
                "Hash size must be between 16 and 128 bytes.");
        }

        _ = Pbkdf2PasswordVerifier.ResolveHashAlgorithm(Algorithm);
    }
}

public sealed class Pbkdf2PasswordVerifier
{
    private readonly Pbkdf2Options _options;

    public Pbkdf2PasswordVerifier(Pbkdf2Options? options = null)
    {
        _options = options ?? new Pbkdf2Options();
        _options.Validate();
    }

    public PasswordHashRecord HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        byte[] salt = RandomNumberGenerator.GetBytes(_options.SaltSizeBytes);
        HashAlgorithmName hashAlgorithm = ResolveHashAlgorithm(_options.Algorithm);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            _options.DefaultIterations,
            hashAlgorithm,
            _options.HashSizeBytes);

        try
        {
            return new PasswordHashRecord(
                _options.Algorithm.ToUpperInvariant(),
                _options.DefaultIterations,
                Convert.ToBase64String(salt),
                Convert.ToBase64String(derived));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    public string HashAndEncode(string password)
    {
        PasswordHashRecord record = HashPassword(password);
        return FormatEncoded(record);
    }

    public static string FormatEncoded(PasswordHashRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _ = ResolveHashAlgorithm(record.Algorithm);

        if (record.Iterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Iterations must be positive.");
        }

        if (string.IsNullOrWhiteSpace(record.SaltBase64) || string.IsNullOrWhiteSpace(record.HashBase64))
        {
            throw new ArgumentException("Salt and hash values must be non-empty.", nameof(record));
        }

        string tag = record.Algorithm.ToLowerInvariant();
        return $"${tag}${record.Iterations}${record.SaltBase64}${record.HashBase64}";
    }

    public static PasswordHashRecord ParseEncoded(string encoded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encoded);

        if (!encoded.StartsWith('$'))
        {
            throw new FormatException("Encoded password hash must start with '$'.");
        }

        string[] parts = encoded.Split('$', StringSplitOptions.None);
        if (parts.Length != 5 || parts[0].Length != 0)
        {
            throw new FormatException("Encoded password hash must have exactly 4 dollar-delimited segments.");
        }

        string algorithm = parts[1].ToUpperInvariant();
        _ = ResolveHashAlgorithm(algorithm);

        if (!int.TryParse(parts[2], out int iterations) || iterations <= 0)
        {
            throw new FormatException("Encoded password hash contains an invalid iteration count.");
        }

        byte[] salt = DecodeBase64Segment(parts[3], "salt");
        byte[] hash = DecodeBase64Segment(parts[4], "hash");

        if (salt.Length == 0 || hash.Length == 0)
        {
            throw new FormatException("Salt and hash segments must not be empty.");
        }

        return new PasswordHashRecord(
            algorithm,
            iterations,
            parts[3],
            parts[4]);
    }

    public PasswordVerificationResult Verify(string password, PasswordHashRecord record)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentNullException.ThrowIfNull(record);

        HashAlgorithmName hashAlgorithm;
        try
        {
            hashAlgorithm = ResolveHashAlgorithm(record.Algorithm);
        }
        catch (ArgumentException)
        {
            return new PasswordVerificationResult(false, false, "Unsupported algorithm.");
        }

        if (record.Iterations <= 0)
        {
            return new PasswordVerificationResult(false, false, "Invalid iteration count.");
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(record.SaltBase64);
            expectedHash = Convert.FromBase64String(record.HashBase64);
        }
        catch (FormatException)
        {
            return new PasswordVerificationResult(false, false, "Invalid Base64 encoding.");
        }

        if (salt.Length == 0 || expectedHash.Length == 0)
        {
            return new PasswordVerificationResult(false, false, "Empty salt or hash.");
        }

        byte[] computed = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            record.Iterations,
            hashAlgorithm,
            expectedHash.Length);

        try
        {
            bool matches = CryptographicOperations.FixedTimeEquals(computed, expectedHash);
            if (!matches)
            {
                return new PasswordVerificationResult(false, false, "Password mismatch.");
            }

            bool needsRehash =
                record.Iterations < _options.DefaultIterations ||
                expectedHash.Length != _options.HashSizeBytes ||
                !string.Equals(record.Algorithm, _options.Algorithm, StringComparison.OrdinalIgnoreCase);

            string reason = needsRehash ? "Verified; upgrade recommended." : "Verified.";
            return new PasswordVerificationResult(true, needsRehash, reason);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(computed);
        }
    }

    public PasswordVerificationResult VerifyEncoded(string password, string encoded)
    {
        if (string.IsNullOrEmpty(password))
        {
            return new PasswordVerificationResult(false, false, "Password is empty.");
        }

        PasswordHashRecord record;
        try
        {
            record = ParseEncoded(encoded);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return new PasswordVerificationResult(false, false, "Malformed encoded password hash.");
        }

        return Verify(password, record);
    }

    public string? RehashIfNeeded(string password, string encoded)
    {
        PasswordVerificationResult result = VerifyEncoded(password, encoded);
        if (!result.IsValid || !result.NeedsRehash)
        {
            return null;
        }

        return HashAndEncode(password);
    }

    public static HashAlgorithmName ResolveHashAlgorithm(string algorithmName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithmName);

        return algorithmName.ToUpperInvariant() switch
        {
            "PBKDF2-SHA256" => HashAlgorithmName.SHA256,
            "PBKDF2-SHA384" => HashAlgorithmName.SHA384,
            "PBKDF2-SHA512" => HashAlgorithmName.SHA512,
            _ => throw new ArgumentException($"Unsupported PBKDF2 algorithm '{algorithmName}'.", nameof(algorithmName))
        };
    }

    private static byte[] DecodeBase64Segment(string value, string segmentName)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException ex)
        {
            throw new FormatException($"Encoded password hash contains an invalid Base64 {segmentName}.", ex);
        }
    }
}
