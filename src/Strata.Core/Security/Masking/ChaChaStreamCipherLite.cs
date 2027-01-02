using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Strata.Core.Security.Masking;

public static class ChaChaStreamCipherLite
{
    public const int KeySizeBytes = 32;
    public const int NonceSizeBytes = 12;
    public const int BlockSizeBytes = 64;
    public const int MacTagSizeBytes = 32;

    private const uint Constant0 = 0x61707865;
    private const uint Constant1 = 0x3320646e;
    private const uint Constant2 = 0x79622d32;
    private const uint Constant3 = 0x6b206574;

    public static void Process(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        uint initialCounter,
        ReadOnlySpan<byte> input,
        Span<byte> output)
    {
        ValidateKeyAndNonce(key, nonce);

        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output buffer must be at least as large as the input buffer.", nameof(output));
        }

        if (input.IsEmpty)
        {
            return;
        }

        long blocksNeeded = ((long)input.Length + BlockSizeBytes - 1) / BlockSizeBytes;
        if ((ulong)initialCounter + (ulong)blocksNeeded - 1UL > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialCounter),
                "Input length would overflow the 32-bit ChaCha20 block counter.");
        }

        Span<byte> keystream = stackalloc byte[BlockSizeBytes];
        try
        {
            int offset = 0;
            uint counter = initialCounter;

            while (offset < input.Length)
            {
                GenerateKeystreamBlock(key, nonce, counter, keystream);
                int remaining = input.Length - offset;
                int chunkSize = remaining < BlockSizeBytes ? remaining : BlockSizeBytes;

                for (int i = 0; i < chunkSize; i++)
                {
                    output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
                }

                offset += chunkSize;
                counter++;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keystream);
        }
    }

    public static byte[] Transform(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> input,
        uint initialCounter = 1)
    {
        byte[] output = new byte[input.Length];
        Process(key, nonce, initialCounter, input, output);
        return output;
    }

    public static void GenerateKeystreamBlock(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        uint counter,
        Span<byte> destination)
    {
        ValidateKeyAndNonce(key, nonce);

        if (destination.Length < BlockSizeBytes)
        {
            throw new ArgumentException($"Destination buffer must be at least {BlockSizeBytes} bytes.", nameof(destination));
        }

        Span<uint> initial = stackalloc uint[16];
        Span<uint> working = stackalloc uint[16];

        InitializeState(initial, key, nonce, counter);
        initial.CopyTo(working);

        for (int round = 0; round < 10; round++)
        {
            QuarterRound(ref working[0], ref working[4], ref working[8], ref working[12]);
            QuarterRound(ref working[1], ref working[5], ref working[9], ref working[13]);
            QuarterRound(ref working[2], ref working[6], ref working[10], ref working[14]);
            QuarterRound(ref working[3], ref working[7], ref working[11], ref working[15]);

            QuarterRound(ref working[0], ref working[5], ref working[10], ref working[15]);
            QuarterRound(ref working[1], ref working[6], ref working[11], ref working[12]);
            QuarterRound(ref working[2], ref working[7], ref working[8], ref working[13]);
            QuarterRound(ref working[3], ref working[4], ref working[9], ref working[14]);
        }

        for (int i = 0; i < 16; i++)
        {
            uint word = unchecked(working[i] + initial[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(i * 4, 4), word);
        }
    }

    public static byte[] EncryptWithHmac(
        ReadOnlySpan<byte> encryptionKey,
        ReadOnlySpan<byte> macKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default)
    {
        ValidateKeyAndNonce(encryptionKey, nonce);
        if (macKey.Length < KeySizeBytes)
        {
            throw new ArgumentException($"MAC key must be at least {KeySizeBytes} bytes.", nameof(macKey));
        }

        byte[] packet = new byte[NonceSizeBytes + plaintext.Length + MacTagSizeBytes];
        nonce.CopyTo(packet.AsSpan(0, NonceSizeBytes));

        Span<byte> ciphertext = packet.AsSpan(NonceSizeBytes, plaintext.Length);
        Process(encryptionKey, nonce, 1, plaintext, ciphertext);

        byte[] tag = ComputeAuthenticationTag(macKey, nonce, ciphertext, associatedData);
        tag.CopyTo(packet.AsSpan(NonceSizeBytes + plaintext.Length, MacTagSizeBytes));
        return packet;
    }

    public static byte[] DecryptWithHmac(
        ReadOnlySpan<byte> encryptionKey,
        ReadOnlySpan<byte> macKey,
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> associatedData = default)
    {
        if (encryptionKey.Length != KeySizeBytes)
        {
            throw new ArgumentException($"Encryption key must be exactly {KeySizeBytes} bytes.", nameof(encryptionKey));
        }

        if (macKey.Length < KeySizeBytes)
        {
            throw new ArgumentException($"MAC key must be at least {KeySizeBytes} bytes.", nameof(macKey));
        }

        if (packet.Length < NonceSizeBytes + MacTagSizeBytes)
        {
            throw new CryptographicException("Encrypted packet is too short to contain nonce and authentication tag.");
        }

        ReadOnlySpan<byte> nonce = packet.Slice(0, NonceSizeBytes);
        int ciphertextLength = packet.Length - NonceSizeBytes - MacTagSizeBytes;
        ReadOnlySpan<byte> ciphertext = packet.Slice(NonceSizeBytes, ciphertextLength);
        ReadOnlySpan<byte> receivedTag = packet.Slice(NonceSizeBytes + ciphertextLength, MacTagSizeBytes);

        byte[] expectedTag = ComputeAuthenticationTag(macKey, nonce, ciphertext, associatedData);
        if (!CryptographicOperations.FixedTimeEquals(expectedTag, receivedTag))
        {
            throw new CryptographicException("Authentication tag verification failed.");
        }

        byte[] plaintext = new byte[ciphertextLength];
        Process(encryptionKey, nonce, 1, ciphertext, plaintext);
        return plaintext;
    }

    private static void InitializeState(
        Span<uint> state,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        uint counter)
    {
        state[0] = Constant0;
        state[1] = Constant1;
        state[2] = Constant2;
        state[3] = Constant3;

        for (int i = 0; i < 8; i++)
        {
            state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(i * 4, 4));
        }

        state[12] = counter;
        state[13] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(0, 4));
        state[14] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(4, 4));
        state[15] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(8, 4));
    }

    private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a = unchecked(a + b);
        d ^= a;
        d = BitOperations.RotateLeft(d, 16);

        c = unchecked(c + d);
        b ^= c;
        b = BitOperations.RotateLeft(b, 12);

        a = unchecked(a + b);
        d ^= a;
        d = BitOperations.RotateLeft(d, 8);

        c = unchecked(c + d);
        b ^= c;
        b = BitOperations.RotateLeft(b, 7);
    }

    private static byte[] ComputeAuthenticationTag(
        ReadOnlySpan<byte> macKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> associatedData)
    {
        int totalLength = sizeof(int) + associatedData.Length + nonce.Length + sizeof(int) + ciphertext.Length;
        byte[] buffer = new byte[totalLength];
        int offset = 0;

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

    private static void ValidateKeyAndNonce(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce)
    {
        if (key.Length != KeySizeBytes)
        {
            throw new ArgumentException($"Key must be exactly {KeySizeBytes} bytes.", nameof(key));
        }

        if (nonce.Length != NonceSizeBytes)
        {
            throw new ArgumentException($"Nonce must be exactly {NonceSizeBytes} bytes.", nameof(nonce));
        }
    }
}
