using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Strata.Core.Security.Masking;
using Xunit;

namespace Strata.Core.Tests.Security.Masking;

public sealed class DataMaskingTests
{
    private static byte[] MakeKey(byte seed)
    {
        byte[] key = new byte[ChaChaStreamCipherLite.KeySizeBytes];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(seed + i);
        }

        return key;
    }

    [Fact]
    public void DynamicDataMasker_AppliesAllConfiguredStrategies()
    {
        using DeterministicTokenHasher hasher = new(MakeKey(1), "h_");
        DynamicDataMasker masker = new(hasher);
        masker
            .AddPolicy(new MaskingPolicy("none_col", MaskingStrategy.None))
            .AddPolicy(new MaskingPolicy("secret", MaskingStrategy.Full))
            .AddPolicy(new MaskingPolicy("name", MaskingStrategy.Partial, prefixLength: 1, suffixLength: 1))
            .AddPolicy(new MaskingPolicy("email", MaskingStrategy.Email))
            .AddPolicy(new MaskingPolicy("cpf", MaskingStrategy.Cpf))
            .AddPolicy(new MaskingPolicy("salary", MaskingStrategy.NumericRange, bucketSize: 1000))
            .AddPolicy(new MaskingPolicy("token", MaskingStrategy.Hash))
            .AddPolicy(new MaskingPolicy("fallback", MaskingStrategy.DefaultValue, defaultValue: "REDACTED"));

        Assert.Equal("raw", masker.MaskValue("none_col", "raw"));
        Assert.Equal("*****", masker.MaskValue("secret", "abcde"));
        Assert.Equal("A***e", masker.MaskValue("name", "Alice"));
        Assert.Equal("a***e@example.com", masker.MaskValue("email", "alice@example.com"));
        Assert.Equal("529.***.***-25", masker.MaskValue("cpf", "529.982.247-25"));
        Assert.Equal("[5000, 6000)", masker.MaskValue("salary", "5432.10"));
        Assert.StartsWith("h_", masker.MaskValue("token", "user-42"));
        Assert.Equal("REDACTED", masker.MaskValue("fallback", "anything"));
        Assert.Null(masker.MaskValue("secret", null));
        Assert.Equal("keep", masker.MaskValue("unconfigured", "keep"));
    }

    [Fact]
    public void DynamicDataMasker_RespectsGlobalAndColumnExemptRoles()
    {
        DynamicDataMasker masker = new();
        masker.AddPrivilegedRole("ADMIN");
        masker.AddPolicy(new MaskingPolicy("ssn", MaskingStrategy.Full, exemptRole: "AUDITOR"));
        masker.AddPolicy(new MaskingPolicy("email", MaskingStrategy.Email));

        Assert.Equal("123-45", masker.MaskValue("ssn", "123-45", new[] { "auditor" }));
        Assert.Equal("a***e@x.com", masker.MaskValue("email", "alice@x.com", new[] { "auditor" }));
        Assert.Equal("123-45", masker.MaskValue("ssn", "123-45", new[] { "admin" }));
        Assert.Equal("alice@x.com", masker.MaskValue("email", "alice@x.com", new[] { "ADMIN" }));
        Assert.Equal("******", masker.MaskValue("ssn", "123-45", new[] { "reader" }));
    }

    [Fact]
    public void DynamicDataMasker_MasksRowsAndHandlesInvalidConfig()
    {
        DynamicDataMasker masker = new();
        masker.AddPolicy(new MaskingPolicy("email", MaskingStrategy.Email));
        masker.AddPolicy(new MaskingPolicy("amount", MaskingStrategy.NumericRange, bucketSize: 100));

        Dictionary<string, string?> row = new()
        {
            ["email"] = "bob@domain.org",
            ["amount"] = "not-a-number",
            ["note"] = "hello"
        };

        List<Dictionary<string, string?>> masked = masker.MaskRows(new[] { row });
        Assert.Single(masked);
        Assert.Equal("b*b@domain.org", masked[0]["email"]);
        Assert.Equal("************", masked[0]["amount"]);
        Assert.Equal("hello", masked[0]["note"]);
        Assert.Equal("[100, 200)", masker.MaskNullableObject("amount", 150.25m));
        Assert.Equal(new[] { "amount", "email" }, masker.GetRegisteredColumns());
        Assert.True(masker.RemovePolicy("email"));
        Assert.False(masker.HasPolicy("email"));

        Assert.Throws<ArgumentOutOfRangeException>(() => new MaskingPolicy("c", MaskingStrategy.NumericRange, bucketSize: 0));
        Assert.Throws<InvalidOperationException>(() =>
        {
            DynamicDataMasker noHasher = new();
            noHasher.AddPolicy(new MaskingPolicy("h", MaskingStrategy.Hash));
            noHasher.MaskValue("h", "v");
        });
    }

    [Fact]
    public void CpfEmailMaskRules_ValidatesAndMasksCpfAndEmail()
    {
        Assert.True(CpfEmailMaskRules.IsValidCpf("52998224725"));
        Assert.True(CpfEmailMaskRules.IsValidCpf("529.982.247-25"));
        Assert.False(CpfEmailMaskRules.IsValidCpf("111.111.111-11"));
        Assert.False(CpfEmailMaskRules.IsValidCpf("529.982.247-24"));
        Assert.False(CpfEmailMaskRules.IsValidCpf("123"));

        Assert.Equal("529.982.247-25", CpfEmailMaskRules.FormatCpf("52998224725"));
        Assert.Throws<FormatException>(() => CpfEmailMaskRules.FormatCpf("12345"));

        Assert.Equal("529.***.***-25", CpfEmailMaskRules.MaskCpf("529.982.247-25", '*', preserveEnds: true));
        Assert.Equal("***.982.247-**", CpfEmailMaskRules.MaskCpf("529.982.247-25", '*', preserveEnds: false));
        Assert.Equal("529******25", CpfEmailMaskRules.MaskCpf("52998224725"));

        Assert.True(CpfEmailMaskRules.IsValidEmail("alice.smith@example.com"));
        Assert.False(CpfEmailMaskRules.IsValidEmail("missing-at.com"));
        Assert.False(CpfEmailMaskRules.IsValidEmail("a@@b.com"));
        Assert.False(CpfEmailMaskRules.IsValidEmail("alice@localhost"));

        Assert.Equal("*@x.com", CpfEmailMaskRules.MaskEmail("a@x.com"));
        Assert.Equal("a*@x.com", CpfEmailMaskRules.MaskEmail("ab@x.com"));
        Assert.Equal("a***e@e*****e.com", CpfEmailMaskRules.MaskEmail("alice@example.com", '*', maskDomain: true));
    }

    [Fact]
    public void CpfEmailMaskRules_MasksPhoneCardAndEmbeddedPatterns()
    {
        Assert.Equal("+** (**) *****-4321", CpfEmailMaskRules.MaskPhone("+55 (11) 98765-4321"));
        Assert.Equal("****-****-****-1234", CpfEmailMaskRules.MaskCardNumber("4111-1111-1111-1234"));
        Assert.Equal("4111-11**-****-1234", CpfEmailMaskRules.MaskCardNumber("4111-1111-1111-1234", preserveBin: true));

        string input = "Contact (alice@example.com), CPF 529.982.247-25.";
        string masked = CpfEmailMaskRules.MaskTextWithPatterns(input);
        Assert.Contains("a***e@example.com", masked);
        Assert.Contains("529.***.***-25", masked);
    }

    [Fact]
    public void DeterministicTokenHasher_SeparatesScopesFormatsAndVerifies()
    {
        byte[] key = MakeKey(7);
        using DeterministicTokenHasher hasher = new(key, "tok_");

        string t1 = hasher.Tokenize("c", "ab");
        string t2 = hasher.Tokenize("bc", "a");
        Assert.NotEqual(t1, t2);
        Assert.Equal(t1, hasher.Tokenize("c", "ab"));
        Assert.True(hasher.VerifyToken("c", t1, "ab"));
        Assert.False(hasher.VerifyToken("c", t2, "ab"));
        Assert.Null(hasher.TokenizeNullable(null, "ab"));

        string hexUpper = hasher.Tokenize("val", "s", TokenFormat.HexUpper, 12);
        string b64 = hasher.Tokenize("val", "s", TokenFormat.Base64Url, 16);
        string b32 = hasher.Tokenize("val", "s", TokenFormat.Base32, 16);
        Assert.Equal(16, hexUpper.Length);
        Assert.Equal(20, b64.Length);
        Assert.Equal(20, b32.Length);
        Assert.Equal(8, hasher.ComputeFingerprint().Length);

        byte[] salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        using DeterministicTokenHasher derived = DeterministicTokenHasher.FromPassphrase("secret-pass", salt, 10_000, "p_");
        Assert.StartsWith("p_", derived.Tokenize("hello"));

        Assert.Throws<ArgumentException>(() => new DeterministicTokenHasher(new byte[8]));
        Assert.Throws<ArgumentOutOfRangeException>(() => hasher.Tokenize("x", "s", TokenFormat.HexLower, 4));
    }

    [Fact]
    public void ChaChaStreamCipherLite_RoundTripsAndDetectsTampering()
    {
        byte[] key = MakeKey(10);
        byte[] macKey = MakeKey(50);
        byte[] nonce = new byte[ChaChaStreamCipherLite.NonceSizeBytes];
        nonce[0] = 0x42;
        byte[] plaintext = Encoding.UTF8.GetBytes("Strata SQL confidential payload spanning more than one 64-byte ChaCha20 block!!");
        byte[] aad = Encoding.UTF8.GetBytes("table=customers");

        byte[] ciphertext = ChaChaStreamCipherLite.Transform(key, nonce, plaintext, 1);
        Assert.NotEqual(plaintext, ciphertext);
        Assert.Equal(plaintext, ChaChaStreamCipherLite.Transform(key, nonce, ciphertext, 1));

        byte[] inPlace = plaintext.AsSpan().ToArray();
        ChaChaStreamCipherLite.Process(key, nonce, 1, inPlace, inPlace);
        Assert.Equal(ciphertext, inPlace);

        byte[] otherCounter = ChaChaStreamCipherLite.Transform(key, nonce, plaintext, 2);
        Assert.NotEqual(ciphertext, otherCounter);

        byte[] packet = ChaChaStreamCipherLite.EncryptWithHmac(key, macKey, nonce, plaintext, aad);
        Assert.Equal(plaintext, ChaChaStreamCipherLite.DecryptWithHmac(key, macKey, packet, aad));
        Assert.Throws<CryptographicException>(() => ChaChaStreamCipherLite.DecryptWithHmac(key, macKey, packet, "wrong"u8));

        packet[^1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => ChaChaStreamCipherLite.DecryptWithHmac(key, macKey, packet, aad));
        Assert.Throws<ArgumentException>(() => ChaChaStreamCipherLite.Transform(new byte[16], nonce, plaintext));
    }

    [Fact]
    public void KeyRotationEnvelope_RotatesRewrapsAndSerializes()
    {
        using KeyRotationEnvelope ring = new("k1", MakeKey(11));
        EncryptedEnvelope oldEnvelope = ring.SealUtf8("sensitive-value", "row:1");

        byte[] binary = oldEnvelope.ToBytes();
        EncryptedEnvelope fromBinary = EncryptedEnvelope.FromBytes(binary);
        Assert.Equal("sensitive-value", ring.OpenUtf8(fromBinary, "row:1"));

        string compact = oldEnvelope.ToCompactString();
        EncryptedEnvelope fromCompact = EncryptedEnvelope.FromCompactString(compact);
        Assert.Equal("sensitive-value", ring.OpenUtf8(fromCompact, "row:1"));

        ring.RotateTo("k2", MakeKey(22));
        Assert.Equal("k2", ring.ActiveKeyId);
        Assert.True(ring.NeedsRewrap(oldEnvelope));
        Assert.Equal("sensitive-value", ring.OpenUtf8(oldEnvelope, "row:1"));

        EncryptedEnvelope rewrapped = ring.Rewrap(oldEnvelope, "row:1"u8);
        Assert.Equal("k2", rewrapped.KeyId);
        Assert.False(ring.NeedsRewrap(rewrapped));
        Assert.Equal("sensitive-value", ring.OpenUtf8(rewrapped, "row:1"));

        ring.RetireKey("k1");
        Assert.True(ring.IsRetired("k1"));
        Assert.Throws<InvalidOperationException>(() => ring.RetireKey("k2"));
        Assert.Throws<InvalidOperationException>(() => ring.RemoveKey("k2"));
        Assert.True(ring.RemoveKey("k1"));
        Assert.Throws<KeyNotFoundException>(() => ring.OpenUtf8(oldEnvelope, "row:1"));
        Assert.Throws<CryptographicException>(() => ring.OpenUtf8(rewrapped, "row:2"));
    }
}
