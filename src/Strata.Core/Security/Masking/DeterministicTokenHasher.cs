using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Security.Masking;

public enum TokenFormat
{
    HexLower = 0,
    HexUpper = 1,
    Base64Url = 2,
    Base32 = 3
}

public sealed class DeterministicTokenHasher : IDisposable
{
    public const int MinimumKeyLengthBytes = 16;
    public const int DefaultKeyLengthBytes = 32;
    public const int MinimumOutputLength = 8;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly byte[] _key;
    private readonly string _tokenPrefix;
    private bool _disposed;

    public DeterministicTokenHasher(ReadOnlySpan<byte> key, string tokenPrefix = "tok_")
    {
        if (key.Length < MinimumKeyLengthBytes)
        {
            throw new ArgumentException(
                $"Secret key must be at least {MinimumKeyLengthBytes} bytes long.",
                nameof(key));
        }

        ArgumentNullException.ThrowIfNull(tokenPrefix);

        _key = key.ToArray();
        _tokenPrefix = tokenPrefix;
    }

    public string TokenPrefix => _tokenPrefix;

    public static byte[] GenerateRandomKey(int byteLength = DefaultKeyLengthBytes)
    {
        if (byteLength < MinimumKeyLengthBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(byteLength),
                $"Key length must be at least {MinimumKeyLengthBytes} bytes.");
        }

        byte[] key = new byte[byteLength];
        RandomNumberGenerator.Fill(key);
        return key;
    }

    public static DeterministicTokenHasher FromPassphrase(
        string passphrase,
        ReadOnlySpan<byte> salt,
        int iterations = 100_000,
        string tokenPrefix = "tok_")
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("Passphrase cannot be null or empty.", nameof(passphrase));
        }

        if (salt.Length < 8)
        {
            throw new ArgumentException("Salt must be at least 8 bytes long.", nameof(salt));
        }

        if (iterations < 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be at least 10,000.");
        }

        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            passphrase,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            DefaultKeyLengthBytes);

        try
        {
            return new DeterministicTokenHasher(derived, tokenPrefix);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    public string Tokenize(
        string value,
        string scope = "default",
        TokenFormat format = TokenFormat.HexLower,
        int? outputLength = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(value);

        if (string.IsNullOrWhiteSpace(scope))
        {
            throw new ArgumentException("Scope cannot be null or whitespace.", nameof(scope));
        }

        byte[] digest = ComputeScopedDigest(value, scope);
        string encoded = EncodeDigest(digest, format);

        if (outputLength.HasValue)
        {
            int length = outputLength.Value;
            if (length < MinimumOutputLength || length > encoded.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(outputLength),
                    $"Output length must be between {MinimumOutputLength} and {encoded.Length} for format {format}.");
            }

            encoded = encoded[..length];
        }

        return string.Concat(_tokenPrefix, encoded);
    }

    public string? TokenizeNullable(
        string? value,
        string scope = "default",
        TokenFormat format = TokenFormat.HexLower,
        int? outputLength = null)
    {
        return value is null ? null : Tokenize(value, scope, format, outputLength);
    }

    public List<string> TokenizeBatch(
        IEnumerable<string> values,
        string scope = "default",
        TokenFormat format = TokenFormat.HexLower,
        int? outputLength = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(values);

        List<string> tokens = new();
        foreach (string value in values)
        {
            tokens.Add(Tokenize(value, scope, format, outputLength));
        }

        return tokens;
    }

    public bool VerifyToken(
        string value,
        string candidateToken,
        string scope = "default",
        TokenFormat format = TokenFormat.HexLower,
        int? outputLength = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(value);

        if (string.IsNullOrEmpty(candidateToken))
        {
            return false;
        }

        string expected = Tokenize(value, scope, format, outputLength);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidateToken);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
    }

    public byte[] DeriveScopedKey(string scope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(scope))
        {
            throw new ArgumentException("Scope cannot be null or whitespace.", nameof(scope));
        }

        byte[] scopeBytes = Encoding.UTF8.GetBytes($"strata-scope-key:{scope}");
        return HMACSHA256.HashData(_key, scopeBytes);
    }

    public string ComputeFingerprint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        byte[] hash = SHA256.HashData(_key);
        return Convert.ToHexStringLower(hash.AsSpan(0, 4));
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            CryptographicOperations.ZeroMemory(_key);
            _disposed = true;
        }
    }

    private byte[] ComputeScopedDigest(string value, string scope)
    {
        byte[] scopeBytes = Encoding.UTF8.GetBytes(scope);
        byte[] valueBytes = Encoding.UTF8.GetBytes(value);
        int totalLength = sizeof(int) + scopeBytes.Length + sizeof(int) + valueBytes.Length;
        byte[] framed = new byte[totalLength];

        int offset = 0;
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(offset, sizeof(int)), scopeBytes.Length);
        offset += sizeof(int);
        scopeBytes.CopyTo(framed, offset);
        offset += scopeBytes.Length;

        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(offset, sizeof(int)), valueBytes.Length);
        offset += sizeof(int);
        valueBytes.CopyTo(framed, offset);

        return HMACSHA256.HashData(_key, framed);
    }

    private static string EncodeDigest(byte[] digest, TokenFormat format)
    {
        return format switch
        {
            TokenFormat.HexLower => Convert.ToHexStringLower(digest),
            TokenFormat.HexUpper => Convert.ToHexString(digest),
            TokenFormat.Base64Url => EncodeBase64Url(digest),
            TokenFormat.Base32 => EncodeBase32(digest),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported token format.")
        };
    }

    private static string EncodeBase64Url(byte[] data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string EncodeBase32(byte[] data)
    {
        int charCount = (data.Length * 8 + 4) / 5;
        StringBuilder builder = new(charCount);
        int buffer = 0;
        int bitsLeft = 0;

        foreach (byte current in data)
        {
            buffer = (buffer << 8) | current;
            bitsLeft += 8;

            while (bitsLeft >= 5)
            {
                int index = (buffer >> (bitsLeft - 5)) & 0x1F;
                builder.Append(Base32Alphabet[index]);
                bitsLeft -= 5;
            }
        }

        if (bitsLeft > 0)
        {
            int index = (buffer << (5 - bitsLeft)) & 0x1F;
            builder.Append(Base32Alphabet[index]);
        }

        return builder.ToString();
    }
}
