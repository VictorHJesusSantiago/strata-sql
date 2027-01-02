using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Security.Masking;

public sealed class EncryptedEnvelope
{
    public const byte CurrentVersion = 1;
    private static readonly byte[] MagicBytes = "STEV"u8.ToArray();

    public byte Version { get; }
    public string KeyId { get; }
    public byte[] Nonce { get; }
    public byte[] Ciphertext { get; }
    public byte[] Tag { get; }

    public EncryptedEnvelope(byte version, string keyId, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new ArgumentException("Key ID cannot be null or whitespace.", nameof(keyId));
        }

        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(tag);

        Version = version;
        KeyId = keyId;
        Nonce = nonce.ToArray();
        Ciphertext = ciphertext.ToArray();
        Tag = tag.ToArray();
    }

    public byte[] ToBytes()
    {
        byte[] keyIdBytes = Encoding.UTF8.GetBytes(KeyId);
        int length = MagicBytes.Length
            + 1
            + sizeof(ushort) + keyIdBytes.Length
            + 1 + Nonce.Length
            + sizeof(int) + Ciphertext.Length
            + 1 + Tag.Length;

        byte[] buffer = new byte[length];
        int offset = 0;

        MagicBytes.CopyTo(buffer.AsSpan(offset));
        offset += MagicBytes.Length;

        buffer[offset++] = Version;

        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, sizeof(ushort)), (ushort)keyIdBytes.Length);
        offset += sizeof(ushort);
        keyIdBytes.CopyTo(buffer.AsSpan(offset));
        offset += keyIdBytes.Length;

        buffer[offset++] = (byte)Nonce.Length;
        Nonce.CopyTo(buffer.AsSpan(offset));
        offset += Nonce.Length;

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, sizeof(int)), Ciphertext.Length);
        offset += sizeof(int);
        Ciphertext.CopyTo(buffer.AsSpan(offset));
        offset += Ciphertext.Length;

        buffer[offset++] = (byte)Tag.Length;
        Tag.CopyTo(buffer.AsSpan(offset));

        return buffer;
    }

    public static EncryptedEnvelope FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < MagicBytes.Length + 1 + sizeof(ushort) + 1 + sizeof(int) + 1)
        {
            throw new FormatException("Envelope data is truncated.");
        }

        if (!data.Slice(0, MagicBytes.Length).SequenceEqual(MagicBytes))
        {
            throw new FormatException("Envelope header magic is invalid.");
        }

        int offset = MagicBytes.Length;
        byte version = data[offset++];

        ushort keyIdLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        if (offset + keyIdLength + 1 > data.Length)
        {
            throw new FormatException("Envelope key ID field is truncated.");
        }

        string keyId = Encoding.UTF8.GetString(data.Slice(offset, keyIdLength));
        offset += keyIdLength;

        byte nonceLength = data[offset++];
        if (offset + nonceLength + sizeof(int) > data.Length)
        {
            throw new FormatException("Envelope nonce field is truncated.");
        }

        byte[] nonce = data.Slice(offset, nonceLength).ToArray();
        offset += nonceLength;

        int ciphertextLength = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, sizeof(int)));
        offset += sizeof(int);
        if (ciphertextLength < 0 || offset + ciphertextLength + 1 > data.Length)
        {
            throw new FormatException("Envelope ciphertext field is invalid.");
        }

        byte[] ciphertext = data.Slice(offset, ciphertextLength).ToArray();
        offset += ciphertextLength;

        byte tagLength = data[offset++];
        if (offset + tagLength != data.Length)
        {
            throw new FormatException("Envelope tag field length mismatch.");
        }

        byte[] tag = data.Slice(offset, tagLength).ToArray();
        return new EncryptedEnvelope(version, keyId, nonce, ciphertext, tag);
    }

    public string ToCompactString()
    {
        return string.Join(
            '.',
            $"v{Version}",
            KeyId,
            ToBase64Url(Nonce),
            ToBase64Url(Ciphertext),
            ToBase64Url(Tag));
    }

    public static EncryptedEnvelope FromCompactString(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new FormatException("Compact envelope string cannot be empty.");
        }

        string[] parts = encoded.Split('.');
        if (parts.Length != 5 || parts[0].Length < 2 || parts[0][0] != 'v')
        {
            throw new FormatException("Compact envelope string format is invalid.");
        }

        if (!byte.TryParse(parts[0].AsSpan(1), out byte version))
        {
            throw new FormatException("Compact envelope version is invalid.");
        }

        string keyId = parts[1];
        byte[] nonce = FromBase64Url(parts[2]);
        byte[] ciphertext = FromBase64Url(parts[3]);
        byte[] tag = FromBase64Url(parts[4]);
        return new EncryptedEnvelope(version, keyId, nonce, ciphertext, tag);
    }

    private static string ToBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static byte[] FromBase64Url(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        int remainder = padded.Length % 4;
        if (remainder == 2)
        {
            padded += "==";
        }
        else if (remainder == 3)
        {
            padded += "=";
        }
        else if (remainder == 1)
        {
            throw new FormatException("Invalid Base64Url length.");
        }

        return Convert.FromBase64String(padded);
    }
}

public sealed class KeyRotationEnvelope : IDisposable
{
    private static readonly byte[] EncryptionSubkeyLabel = "strata-envelope-enc-v1"u8.ToArray();
    private static readonly byte[] MacSubkeyLabel = "strata-envelope-mac-v1"u8.ToArray();

    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _retiredKeys = new(StringComparer.Ordinal);
    private string _activeKeyId;
    private bool _disposed;

    public KeyRotationEnvelope(string activeKeyId, ReadOnlySpan<byte> masterKey)
    {
        ValidateKeyId(activeKeyId);
        ValidateMasterKey(masterKey);

        _keys[activeKeyId] = masterKey.ToArray();
        _activeKeyId = activeKeyId;
    }

    public string ActiveKeyId
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _activeKeyId;
        }
    }

    public void RegisterKey(string keyId, ReadOnlySpan<byte> masterKey, bool setActive = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKeyId(keyId);
        ValidateMasterKey(masterKey);

        if (_keys.ContainsKey(keyId))
        {
            throw new InvalidOperationException($"Key ID '{keyId}' is already registered.");
        }

        _keys[keyId] = masterKey.ToArray();
        if (setActive)
        {
            _activeKeyId = keyId;
        }
    }

    public void RotateTo(string newKeyId, ReadOnlySpan<byte> newMasterKey)
    {
        RegisterKey(newKeyId, newMasterKey, setActive: true);
    }

    public void RetireKey(string keyId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_keys.ContainsKey(keyId))
        {
            throw new KeyNotFoundException($"Key ID '{keyId}' is not registered.");
        }

        if (string.Equals(keyId, _activeKeyId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cannot retire the currently active key.");
        }

        _retiredKeys.Add(keyId);
    }

    public bool RemoveKey(string keyId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.Equals(keyId, _activeKeyId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cannot remove the currently active key.");
        }

        if (_keys.TryGetValue(keyId, out byte[]? keyBytes))
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            _keys.Remove(keyId);
            _retiredKeys.Remove(keyId);
            return true;
        }

        return false;
    }

    public IReadOnlyList<string> GetRegisteredKeyIds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _keys.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
    }

    public bool IsRetired(string keyId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _retiredKeys.Contains(keyId);
    }

    public bool NeedsRewrap(EncryptedEnvelope envelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(envelope);
        return !string.Equals(envelope.KeyId, _activeKeyId, StringComparison.Ordinal);
    }

    public EncryptedEnvelope Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        byte[] masterKey = _keys[_activeKeyId];
        byte[] encKey = HMACSHA256.HashData(masterKey, EncryptionSubkeyLabel);
        byte[] macKey = HMACSHA256.HashData(masterKey, MacSubkeyLabel);

        try
        {
            byte[] nonce = new byte[ChaChaStreamCipherLite.NonceSizeBytes];
            RandomNumberGenerator.Fill(nonce);

            byte[] ciphertext = ChaChaStreamCipherLite.Transform(encKey, nonce, plaintext, 1);
            byte[] tag = ComputeEnvelopeTag(
                macKey,
                EncryptedEnvelope.CurrentVersion,
                _activeKeyId,
                nonce,
                ciphertext,
                associatedData);

            return new EncryptedEnvelope(EncryptedEnvelope.CurrentVersion, _activeKeyId, nonce, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    public byte[] Open(EncryptedEnvelope envelope, ReadOnlySpan<byte> associatedData = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope.Version != EncryptedEnvelope.CurrentVersion)
        {
            throw new NotSupportedException($"Envelope version {envelope.Version} is not supported.");
        }

        if (!_keys.TryGetValue(envelope.KeyId, out byte[]? masterKey))
        {
            throw new KeyNotFoundException($"Unknown key ID '{envelope.KeyId}'.");
        }

        byte[] encKey = HMACSHA256.HashData(masterKey, EncryptionSubkeyLabel);
        byte[] macKey = HMACSHA256.HashData(masterKey, MacSubkeyLabel);

        try
        {
            byte[] expectedTag = ComputeEnvelopeTag(
                macKey,
                envelope.Version,
                envelope.KeyId,
                envelope.Nonce,
                envelope.Ciphertext,
                associatedData);

            if (!CryptographicOperations.FixedTimeEquals(expectedTag, envelope.Tag))
            {
                throw new CryptographicException("Envelope authentication tag verification failed.");
            }

            return ChaChaStreamCipherLite.Transform(encKey, envelope.Nonce, envelope.Ciphertext, 1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    public EncryptedEnvelope SealUtf8(string plaintext, string? associatedData = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[] data = Encoding.UTF8.GetBytes(plaintext);
        byte[] ad = associatedData is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(associatedData);
        return Seal(data, ad);
    }

    public string OpenUtf8(EncryptedEnvelope envelope, string? associatedData = null)
    {
        byte[] ad = associatedData is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(associatedData);
        byte[] plaintext = Open(envelope, ad);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public EncryptedEnvelope Rewrap(EncryptedEnvelope envelope, ReadOnlySpan<byte> associatedData = default)
    {
        byte[] plaintext = Open(envelope, associatedData);
        try
        {
            return Seal(plaintext, associatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            foreach (byte[] key in _keys.Values)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            _keys.Clear();
            _retiredKeys.Clear();
            _disposed = true;
        }
    }

    private static byte[] ComputeEnvelopeTag(
        ReadOnlySpan<byte> macKey,
        byte version,
        string keyId,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> associatedData)
    {
        byte[] keyIdBytes = Encoding.UTF8.GetBytes(keyId);
        int length = 1
            + sizeof(int) + keyIdBytes.Length
            + sizeof(int) + associatedData.Length
            + nonce.Length
            + sizeof(int) + ciphertext.Length;

        byte[] buffer = new byte[length];
        int offset = 0;

        buffer[offset++] = version;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, sizeof(int)), keyIdBytes.Length);
        offset += sizeof(int);
        keyIdBytes.CopyTo(buffer.AsSpan(offset));
        offset += keyIdBytes.Length;

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, sizeof(int)), associatedData.Length);
        offset += sizeof(int);
        associatedData.CopyTo(buffer.AsSpan(offset));
        offset += associatedData.Length;

        nonce.CopyTo(buffer.AsSpan(offset));
        offset += nonce.Length;

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, sizeof(int)), ciphertext.Length);
        offset += sizeof(int);
        ciphertext.CopyTo(buffer.AsSpan(offset));

        return HMACSHA256.HashData(macKey, buffer);
    }

    private static void ValidateKeyId(string keyId)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new ArgumentException("Key ID cannot be null or whitespace.", nameof(keyId));
        }

        if (keyId.Contains('.'))
        {
            throw new ArgumentException("Key ID cannot contain '.' characters.", nameof(keyId));
        }
    }

    private static void ValidateMasterKey(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != ChaChaStreamCipherLite.KeySizeBytes)
        {
            throw new ArgumentException(
                $"Master key must be exactly {ChaChaStreamCipherLite.KeySizeBytes} bytes.",
                nameof(masterKey));
        }
    }
}
