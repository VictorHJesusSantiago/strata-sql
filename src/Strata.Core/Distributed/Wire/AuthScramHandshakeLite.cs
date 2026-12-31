using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Distributed.Wire;

public enum ScramHandshakeStage
{
    Initial = 0,
    ClientFirstReceived = 1,
    ServerFirstSent = 2,
    Authenticated = 3,
    Failed = 4
}

public sealed record ScramUserCredential(
    string Username,
    byte[] Salt,
    int IterationCount,
    byte[] StoredKey,
    byte[] ServerKey);

public sealed class AuthScramHandshakeLite
{
    public const string MechanismName = "SCRAM-SHA-256";
    public const byte AuthMessageType = (byte)'R';
    public const int AuthOkCode = 0;
    public const int AuthSaslCode = 10;
    public const int AuthSaslContinueCode = 11;
    public const int AuthSaslFinalCode = 12;

    private readonly IReadOnlyDictionary<string, ScramUserCredential> _credentials;
    private readonly Func<string> _serverNonceGenerator;

    private ScramUserCredential? _activeCredential;
    private string? _combinedNonce;
    private string? _clientFirstBare;
    private string? _serverFirstMessage;

    public ScramHandshakeStage Stage { get; private set; } = ScramHandshakeStage.Initial;
    public string? AuthenticatedUser { get; private set; }
    public string? FailureReason { get; private set; }

    public AuthScramHandshakeLite(
        IReadOnlyDictionary<string, ScramUserCredential> credentials,
        Func<string>? serverNonceGenerator = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        _credentials = credentials;
        _serverNonceGenerator = serverNonceGenerator ?? GenerateDefaultServerNonce;
    }

    public static ScramUserCredential CreateCredential(string username, string password, byte[] salt, int iterationCount = 4096)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(salt);

        if (salt.Length < 8)
        {
            throw new ArgumentOutOfRangeException(nameof(salt), salt.Length, "SCRAM salt must be at least 8 bytes.");
        }

        if (iterationCount < 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(iterationCount), iterationCount, "SCRAM iteration count must be at least 1000.");
        }

        byte[] saltedPassword = DeriveSaltedPassword(password, salt, iterationCount);
        byte[] clientKey = ComputeHmacSha256(saltedPassword, "Client Key");
        byte[] storedKey = SHA256.HashData(clientKey);
        byte[] serverKey = ComputeHmacSha256(saltedPassword, "Server Key");
        return new ScramUserCredential(username, (byte[])salt.Clone(), iterationCount, storedKey, serverKey);
    }

    public bool ProcessClientFirst(string clientFirstMessage, out string serverFirstMessage, out string? error)
    {
        serverFirstMessage = string.Empty;
        error = null;

        if (Stage != ScramHandshakeStage.Initial)
        {
            return Fail($"Invalid handshake stage '{Stage}' for client-first message.", out error);
        }

        if (string.IsNullOrWhiteSpace(clientFirstMessage) || !clientFirstMessage.StartsWith("n,,", StringComparison.Ordinal))
        {
            return Fail("Client-first message must start with GS2 header 'n,,'.", out error);
        }

        string bare = clientFirstMessage.Substring(3);
        if (!TryParseAttributes(bare, out Dictionary<char, string> attributes, out string? parseError))
        {
            return Fail(parseError ?? "Malformed client-first attributes.", out error);
        }

        if (!attributes.TryGetValue('n', out string? escapedUser) || string.IsNullOrEmpty(escapedUser))
        {
            return Fail("Client-first message is missing username attribute 'n'.", out error);
        }

        if (!attributes.TryGetValue('r', out string? clientNonce) || string.IsNullOrEmpty(clientNonce))
        {
            return Fail("Client-first message is missing nonce attribute 'r'.", out error);
        }

        if (!TryUnescapeSaslName(escapedUser, out string username, out string? unescapeError))
        {
            return Fail(unescapeError ?? "Invalid SASL escaped username.", out error);
        }

        if (!_credentials.TryGetValue(username, out ScramUserCredential? credential))
        {
            return Fail($"Unknown SCRAM user '{username}'.", out error);
        }

        Stage = ScramHandshakeStage.ClientFirstReceived;
        string serverNonce = _serverNonceGenerator();
        if (string.IsNullOrEmpty(serverNonce))
        {
            return Fail("Server nonce generator returned an empty value.", out error);
        }

        _activeCredential = credential;
        _clientFirstBare = bare;
        _combinedNonce = clientNonce + serverNonce;
        string saltBase64 = Convert.ToBase64String(credential.Salt);
        _serverFirstMessage = $"r={_combinedNonce},s={saltBase64},i={credential.IterationCount}";
        serverFirstMessage = _serverFirstMessage;
        Stage = ScramHandshakeStage.ServerFirstSent;
        return true;
    }

    public bool ProcessClientFinal(string clientFinalMessage, out string serverFinalMessage, out string? error)
    {
        serverFinalMessage = string.Empty;
        error = null;

        if (Stage != ScramHandshakeStage.ServerFirstSent || _activeCredential is null || _combinedNonce is null || _clientFirstBare is null || _serverFirstMessage is null)
        {
            return Fail($"Invalid handshake stage '{Stage}' for client-final message.", out error);
        }

        int proofIndex = clientFinalMessage.LastIndexOf(",p=", StringComparison.Ordinal);
        if (proofIndex <= 0)
        {
            return Fail("Client-final message is missing proof attribute ',p='.", out error);
        }

        string clientFinalWithoutProof = clientFinalMessage.Substring(0, proofIndex);
        if (!TryParseAttributes(clientFinalMessage, out Dictionary<char, string> attributes, out string? parseError))
        {
            return Fail(parseError ?? "Malformed client-final attributes.", out error);
        }

        if (!attributes.TryGetValue('c', out string? channelBinding) || !string.Equals(channelBinding, "biws", StringComparison.Ordinal))
        {
            return Fail("Unsupported GS2 channel binding; expected 'biws' (base64 of 'n,,').", out error);
        }

        if (!attributes.TryGetValue('r', out string? nonce) || !string.Equals(nonce, _combinedNonce, StringComparison.Ordinal))
        {
            return Fail("Client-final nonce does not match negotiated combined nonce.", out error);
        }

        if (!attributes.TryGetValue('p', out string? proofBase64))
        {
            return Fail("Client-final message is missing proof value.", out error);
        }

        byte[] clientProof;
        try
        {
            clientProof = Convert.FromBase64String(proofBase64);
        }
        catch (FormatException)
        {
            return Fail("Client-final proof is not valid base64.", out error);
        }

        if (clientProof.Length != 32)
        {
            return Fail("Client-final proof must be 32 bytes for SCRAM-SHA-256.", out error);
        }

        string authMessage = $"{_clientFirstBare},{_serverFirstMessage},{clientFinalWithoutProof}";
        byte[] clientSignature = ComputeHmacSha256(_activeCredential.StoredKey, authMessage);
        byte[] recoveredClientKey = new byte[clientProof.Length];
        for (int i = 0; i < clientProof.Length; i++)
        {
            recoveredClientKey[i] = (byte)(clientProof[i] ^ clientSignature[i]);
        }

        byte[] computedStoredKey = SHA256.HashData(recoveredClientKey);
        if (!CryptographicOperations.FixedTimeEquals(computedStoredKey, _activeCredential.StoredKey))
        {
            return Fail("SCRAM client proof verification failed.", out error);
        }

        byte[] serverSignature = ComputeHmacSha256(_activeCredential.ServerKey, authMessage);
        serverFinalMessage = $"v={Convert.ToBase64String(serverSignature)}";
        AuthenticatedUser = _activeCredential.Username;
        Stage = ScramHandshakeStage.Authenticated;
        return true;
    }

    public byte[] BuildAuthenticationSaslFrame(PgWireFrameCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        byte[] mechanismBytes = Encoding.UTF8.GetBytes(MechanismName);
        byte[] payload = new byte[4 + mechanismBytes.Length + 2];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), AuthSaslCode);
        mechanismBytes.CopyTo(payload.AsSpan(4));
        return codec.Encode(AuthMessageType, payload);
    }

    public byte[] BuildAuthenticationSaslContinueFrame(PgWireFrameCodec codec, string serverFirst)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(serverFirst);
        return BuildAuthPayloadFrame(codec, AuthSaslContinueCode, serverFirst);
    }

    public byte[] BuildAuthenticationSaslFinalFrame(PgWireFrameCodec codec, string serverFinal)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(serverFinal);
        return BuildAuthPayloadFrame(codec, AuthSaslFinalCode, serverFinal);
    }

    public byte[] BuildAuthenticationOkFrame(PgWireFrameCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, AuthOkCode);
        return codec.Encode(AuthMessageType, payload);
    }

    public static byte[] ComputeClientProof(string password, byte[] salt, int iterationCount, string authMessage)
    {
        byte[] saltedPassword = DeriveSaltedPassword(password, salt, iterationCount);
        byte[] clientKey = ComputeHmacSha256(saltedPassword, "Client Key");
        byte[] storedKey = SHA256.HashData(clientKey);
        byte[] clientSignature = ComputeHmacSha256(storedKey, authMessage);
        byte[] proof = new byte[clientKey.Length];
        for (int i = 0; i < clientKey.Length; i++)
        {
            proof[i] = (byte)(clientKey[i] ^ clientSignature[i]);
        }

        return proof;
    }

    private static byte[] BuildAuthPayloadFrame(PgWireFrameCodec codec, int authCode, string text)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        byte[] payload = new byte[4 + textBytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), authCode);
        textBytes.CopyTo(payload.AsSpan(4));
        return codec.Encode(AuthMessageType, payload);
    }

    private static byte[] DeriveSaltedPassword(string password, byte[] salt, int iterationCount)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
        return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterationCount, HashAlgorithmName.SHA256, 32);
    }

    private static byte[] ComputeHmacSha256(byte[] key, string data)
    {
        byte[] dataBytes = Encoding.UTF8.GetBytes(data);
        return HMACSHA256.HashData(key, dataBytes);
    }

    private static string GenerateDefaultServerNonce()
    {
        Span<byte> bytes = stackalloc byte[18];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static bool TryParseAttributes(string input, out Dictionary<char, string> attributes, out string? error)
    {
        attributes = new Dictionary<char, string>();
        error = null;
        string[] parts = input.Split(',');
        foreach (string part in parts)
        {
            if (part.Length < 2 || part[1] != '=')
            {
                error = $"Malformed SCRAM attribute segment '{part}'.";
                return false;
            }

            char key = part[0];
            string value = part.Substring(2);
            if (!attributes.TryAdd(key, value))
            {
                error = $"Duplicate SCRAM attribute '{key}'.";
                return false;
            }
        }

        return true;
    }

    private static bool TryUnescapeSaslName(string escaped, out string result, out string? error)
    {
        error = null;
        StringBuilder builder = new StringBuilder(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            char c = escaped[i];
            if (c != '=')
            {
                builder.Append(c);
                continue;
            }

            if (i + 2 >= escaped.Length)
            {
                result = string.Empty;
                error = "Truncated escape sequence in SASL username.";
                return false;
            }

            string code = escaped.Substring(i + 1, 2);
            if (code == "2C")
            {
                builder.Append(',');
            }
            else if (code == "3D")
            {
                builder.Append('=');
            }
            else
            {
                result = string.Empty;
                error = $"Invalid escape sequence '={code}' in SASL username.";
                return false;
            }

            i += 2;
        }

        result = builder.ToString();
        return true;
    }

    private bool Fail(string reason, out string? error)
    {
        Stage = ScramHandshakeStage.Failed;
        FailureReason = reason;
        error = reason;
        return false;
    }
}
