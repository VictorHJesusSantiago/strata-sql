using System;
using System.Security.Cryptography;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Conversion;

public enum SqlHashAlgorithm
{
    Md5 = 1,
    Sha1 = 2,
    Sha256 = 3,
    Sha384 = 4,
    Sha512 = 5,
    Crc32 = 6,
    Fnv1a32 = 7,
    Fnv1a64 = 8
}

public enum SqlHmacAlgorithm
{
    HmacSha1 = 1,
    HmacSha256 = 2,
    HmacSha384 = 3,
    HmacSha512 = 4
}

/// <summary>
/// Implements SQL cryptographic and non-cryptographic digest functions: MD5, SHA1, SHA2/256/384/512,
/// HMAC, PBKDF2, IEEE CRC-32, FNV-1a 32/64, composite tuple hashing, and constant-time digest verification.
/// </summary>
public static class HashDigestFunctions
{
    private const uint Crc32Polynomial = 0xEDB88320u;
    private const uint Fnv32OffsetBasis = 2166136261u;
    private const uint Fnv32Prime = 16777619u;
    private const ulong Fnv64OffsetBasis = 14695981039346656037UL;
    private const ulong Fnv64Prime = 1099511628211UL;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static SqlHashAlgorithm ParseHashAlgorithm(string algorithmName)
    {
        if (!TryParseHashAlgorithm(algorithmName, out SqlHashAlgorithm algorithm))
        {
            throw new StrataStorageException("ST5401", $"Algoritmo de hash SQL desconhecido: '{algorithmName}'.");
        }
        return algorithm;
    }

    public static bool TryParseHashAlgorithm(string? algorithmName, out SqlHashAlgorithm algorithm)
    {
        if (string.IsNullOrWhiteSpace(algorithmName))
        {
            algorithm = default;
            return false;
        }

        string normalized = algorithmName.Trim().ToUpperInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        switch (normalized)
        {
            case "MD5":
                algorithm = SqlHashAlgorithm.Md5;
                return true;
            case "SHA1":
                algorithm = SqlHashAlgorithm.Sha1;
                return true;
            case "SHA256":
            case "SHA2256":
                algorithm = SqlHashAlgorithm.Sha256;
                return true;
            case "SHA384":
            case "SHA2384":
                algorithm = SqlHashAlgorithm.Sha384;
                return true;
            case "SHA512":
            case "SHA2512":
                algorithm = SqlHashAlgorithm.Sha512;
                return true;
            case "CRC32":
                algorithm = SqlHashAlgorithm.Crc32;
                return true;
            case "FNV1A32":
                algorithm = SqlHashAlgorithm.Fnv1a32;
                return true;
            case "FNV1A64":
                algorithm = SqlHashAlgorithm.Fnv1a64;
                return true;
            default:
                algorithm = default;
                return false;
        }
    }

    public static SqlHmacAlgorithm ParseHmacAlgorithm(string algorithmName)
    {
        if (string.IsNullOrWhiteSpace(algorithmName))
        {
            throw new StrataStorageException("ST5401", "Nome de algoritmo HMAC não pode ser vazio.");
        }

        string normalized = algorithmName.Trim().ToUpperInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        return normalized switch
        {
            "SHA1" or "HMACSHA1" => SqlHmacAlgorithm.HmacSha1,
            "SHA256" or "HMACSHA256" => SqlHmacAlgorithm.HmacSha256,
            "SHA384" or "HMACSHA384" => SqlHmacAlgorithm.HmacSha384,
            "SHA512" or "HMACSHA512" => SqlHmacAlgorithm.HmacSha512,
            _ => throw new StrataStorageException("ST5401", $"Algoritmo HMAC desconhecido: '{algorithmName}'.")
        };
    }

    public static byte[]? ComputeDigestBytes(byte[]? data, SqlHashAlgorithm algorithm)
    {
        return data is null ? null : ComputeDigestSpan(data, algorithm);
    }

    public static byte[] ComputeDigestSpan(ReadOnlySpan<byte> data, SqlHashAlgorithm algorithm)
    {
        return algorithm switch
        {
            SqlHashAlgorithm.Md5 => MD5.HashData(data),
            SqlHashAlgorithm.Sha1 => SHA1.HashData(data),
            SqlHashAlgorithm.Sha256 => SHA256.HashData(data),
            SqlHashAlgorithm.Sha384 => SHA384.HashData(data),
            SqlHashAlgorithm.Sha512 => SHA512.HashData(data),
            SqlHashAlgorithm.Crc32 => ToBigEndianUInt32(Crc32Span(data)),
            SqlHashAlgorithm.Fnv1a32 => ToBigEndianUInt32(Fnv1a32Span(data)),
            SqlHashAlgorithm.Fnv1a64 => ToBigEndianUInt64(Fnv1a64Span(data)),
            _ => throw new StrataStorageException("ST5401", $"Algoritmo de hash inválido: {algorithm}.")
        };
    }

    public static string? DigestHex(string? text, string algorithmName, bool uppercase = false)
    {
        SqlHashAlgorithm algorithm = ParseHashAlgorithm(algorithmName);
        if (text is null)
        {
            return null;
        }
        byte[] bytes = StrictUtf8.GetBytes(text);
        return FormatHex(ComputeDigestSpan(bytes, algorithm), uppercase);
    }

    public static string? DigestHexBytes(byte[]? data, string algorithmName, bool uppercase = false)
    {
        SqlHashAlgorithm algorithm = ParseHashAlgorithm(algorithmName);
        if (data is null)
        {
            return null;
        }
        return FormatHex(ComputeDigestSpan(data, algorithm), uppercase);
    }

    public static string? Md5Hex(string? text, bool uppercase = false)
    {
        if (text is null)
        {
            return null;
        }
        return FormatHex(MD5.HashData(StrictUtf8.GetBytes(text)), uppercase);
    }

    public static string? Md5HexBytes(byte[]? data, bool uppercase = false)
    {
        return data is null ? null : FormatHex(MD5.HashData(data), uppercase);
    }

    public static string? Sha1Hex(string? text, bool uppercase = false)
    {
        if (text is null)
        {
            return null;
        }
        return FormatHex(SHA1.HashData(StrictUtf8.GetBytes(text)), uppercase);
    }

    public static string? Sha256Hex(string? text, bool uppercase = false)
    {
        if (text is null)
        {
            return null;
        }
        return FormatHex(SHA256.HashData(StrictUtf8.GetBytes(text)), uppercase);
    }

    public static string? Sha256HexBytes(byte[]? data, bool uppercase = false)
    {
        return data is null ? null : FormatHex(SHA256.HashData(data), uppercase);
    }

    public static string? Sha384Hex(string? text, bool uppercase = false)
    {
        if (text is null)
        {
            return null;
        }
        return FormatHex(SHA384.HashData(StrictUtf8.GetBytes(text)), uppercase);
    }

    public static string? Sha512Hex(string? text, bool uppercase = false)
    {
        if (text is null)
        {
            return null;
        }
        return FormatHex(SHA512.HashData(StrictUtf8.GetBytes(text)), uppercase);
    }

    public static string? Sha2Hex(string? text, int bitLength, bool uppercase = false)
    {
        SqlHashAlgorithm alg = bitLength switch
        {
            0 or 256 => SqlHashAlgorithm.Sha256,
            384 => SqlHashAlgorithm.Sha384,
            512 => SqlHashAlgorithm.Sha512,
            _ => throw new StrataStorageException(
                "ST5402",
                $"Comprimento de bits SHA2 inválido ({bitLength}); valores suportados: 0, 256, 384 ou 512.")
        };

        if (text is null)
        {
            return null;
        }
        return FormatHex(ComputeDigestSpan(StrictUtf8.GetBytes(text), alg), uppercase);
    }

    public static uint? Crc32(string? text)
    {
        return text is null ? null : Crc32Span(StrictUtf8.GetBytes(text));
    }

    public static uint? Crc32Bytes(byte[]? data)
    {
        return data is null ? null : Crc32Span(data);
    }

    public static uint Crc32Span(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            byte idx = (byte)((crc ^ data[i]) & 0xFFu);
            crc = (crc >> 8) ^ Crc32Table[idx];
        }
        return crc ^ 0xFFFF_FFFFu;
    }

    public static uint? Fnv1a32(string? text)
    {
        return text is null ? null : Fnv1a32Span(StrictUtf8.GetBytes(text));
    }

    public static uint Fnv1a32Span(ReadOnlySpan<byte> data)
    {
        uint hash = Fnv32OffsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= Fnv32Prime;
        }
        return hash;
    }

    public static ulong? Fnv1a64(string? text)
    {
        return text is null ? null : Fnv1a64Span(StrictUtf8.GetBytes(text));
    }

    public static ulong Fnv1a64Span(ReadOnlySpan<byte> data)
    {
        ulong hash = Fnv64OffsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= Fnv64Prime;
        }
        return hash;
    }

    public static byte[]? HmacBytes(byte[]? data, byte[]? key, SqlHmacAlgorithm algorithm)
    {
        if (data is null || key is null)
        {
            return null;
        }

        return algorithm switch
        {
            SqlHmacAlgorithm.HmacSha1 => HMACSHA1.HashData(key, data),
            SqlHmacAlgorithm.HmacSha256 => HMACSHA256.HashData(key, data),
            SqlHmacAlgorithm.HmacSha384 => HMACSHA384.HashData(key, data),
            SqlHmacAlgorithm.HmacSha512 => HMACSHA512.HashData(key, data),
            _ => throw new StrataStorageException("ST5401", $"Algoritmo HMAC inválido: {algorithm}.")
        };
    }

    public static string? HmacHex(string? text, string? key, string algorithmName, bool uppercase = false)
    {
        SqlHmacAlgorithm algorithm = ParseHmacAlgorithm(algorithmName);
        if (text is null || key is null)
        {
            return null;
        }

        byte[]? digest = HmacBytes(StrictUtf8.GetBytes(text), StrictUtf8.GetBytes(key), algorithm);
        return digest is null ? null : FormatHex(digest, uppercase);
    }

    public static string? Pbkdf2Hex(
        string? password,
        byte[]? salt,
        int iterations,
        int outputBytes = 32,
        SqlHmacAlgorithm prf = SqlHmacAlgorithm.HmacSha256,
        bool uppercase = false)
    {
        if (iterations < 1)
        {
            throw new StrataStorageException("ST5403", $"Contagem de iterações PBKDF2 deve ser >= 1 (recebido {iterations}).");
        }
        if (outputBytes < 1 || outputBytes > 512)
        {
            throw new StrataStorageException("ST5403", $"Tamanho de saída PBKDF2 deve estar entre 1 e 512 bytes (recebido {outputBytes}).");
        }

        HashAlgorithmName hashAlg = prf switch
        {
            SqlHmacAlgorithm.HmacSha1 => HashAlgorithmName.SHA1,
            SqlHmacAlgorithm.HmacSha256 => HashAlgorithmName.SHA256,
            SqlHmacAlgorithm.HmacSha384 => HashAlgorithmName.SHA384,
            SqlHmacAlgorithm.HmacSha512 => HashAlgorithmName.SHA512,
            _ => throw new StrataStorageException("ST5401", $"PRF PBKDF2 inválido: {prf}.")
        };

        if (password is null || salt is null)
        {
            return null;
        }

        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(StrictUtf8.GetBytes(password), salt, iterations, hashAlg, outputBytes);
        return FormatHex(derived, uppercase);
    }

    public static bool VerifyDigestFixedTime(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool VerifyHexDigest(string? actualHex, string? expectedHex)
    {
        if (actualHex is null || expectedHex is null)
        {
            return false;
        }

        try
        {
            byte[] actualBytes = Convert.FromHexString(actualHex.AsSpan().Trim());
            byte[] expectedBytes = Convert.FromHexString(expectedHex.AsSpan().Trim());
            return VerifyDigestFixedTime(actualBytes, expectedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static ulong HashTuple64(params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ulong acc = Fnv64OffsetBasis;

        for (int i = 0; i < values.Length; i++)
        {
            acc ^= (ulong)(i + 1);
            acc *= Fnv64Prime;
            object? item = values[i];
            if (item is null)
            {
                acc ^= 0xA5A5_5A5A_0000_0000UL;
                acc *= Fnv64Prime;
                continue;
            }

            switch (item)
            {
                case bool b:
                    acc ^= b ? 0x0101UL : 0x0100UL;
                    acc *= Fnv64Prime;
                    break;
                case int i32:
                    acc = MixTaggedBytes(acc, 0x02, BitConverter.GetBytes(i32));
                    break;
                case long i64:
                    acc = MixTaggedBytes(acc, 0x03, BitConverter.GetBytes(i64));
                    break;
                case double f64:
                    long bits = double.IsNaN(f64) ? 0x7FF8_0000_0000_0000L : BitConverter.DoubleToInt64Bits(f64 == 0.0 ? 0.0 : f64);
                    acc = MixTaggedBytes(acc, 0x04, BitConverter.GetBytes(bits));
                    break;
                case string text:
                    acc = MixTaggedBytes(acc, 0x05, StrictUtf8.GetBytes(text));
                    break;
                case byte[] blob:
                    acc = MixTaggedBytes(acc, 0x06, blob);
                    break;
                default:
                    acc = MixTaggedBytes(acc, 0x07, StrictUtf8.GetBytes(item.ToString() ?? string.Empty));
                    break;
            }
        }

        acc ^= acc >> 30;
        acc *= 0xBF58_476D_1CE4_E5B9UL;
        acc ^= acc >> 27;
        acc *= 0x94D0_49BB_1331_11EBUL;
        acc ^= acc >> 31;
        return acc;
    }

    public static DbValue Md5Db(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return DbValue.Null(ColumnType.Text);
        }
        return DbValue.FromText(Md5Hex(value.FormatDisplay()) ?? string.Empty);
    }

    public static DbValue Sha256Db(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return DbValue.Null(ColumnType.Text);
        }
        return DbValue.FromText(Sha256Hex(value.FormatDisplay()) ?? string.Empty);
    }

    public static DbValue Crc32Db(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return DbValue.Null(ColumnType.Int);
        }
        uint crc = Crc32Span(StrictUtf8.GetBytes(value.FormatDisplay()));
        return DbValue.FromInt(crc);
    }

    private static ulong MixTaggedBytes(ulong seed, byte tag, ReadOnlySpan<byte> payload)
    {
        ulong h = seed ^ tag;
        h *= Fnv64Prime;
        h ^= (ulong)payload.Length;
        h *= Fnv64Prime;
        for (int i = 0; i < payload.Length; i++)
        {
            h ^= payload[i];
            h *= Fnv64Prime;
        }
        return h;
    }

    private static string FormatHex(ReadOnlySpan<byte> bytes, bool uppercase)
    {
        string upper = Convert.ToHexString(bytes);
        return uppercase ? upper : upper.ToLowerInvariant();
    }

    private static byte[] ToBigEndianUInt32(uint value)
    {
        return
        [
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value
        ];
    }

    private static byte[] ToBigEndianUInt64(ulong value)
    {
        return
        [
            (byte)(value >> 56),
            (byte)(value >> 48),
            (byte)(value >> 40),
            (byte)(value >> 32),
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value
        ];
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (Crc32Polynomial ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }
}
