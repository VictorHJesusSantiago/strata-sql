using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Distributed.Wire;
using Xunit;

namespace Strata.Core.Tests.Distributed.Wire;

public sealed class WireProtocolTests
{
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public MutableTimeProvider(DateTimeOffset start)
        {
            _now = start;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta)
        {
            _now = _now.Add(delta);
        }
    }

    [Fact]
    public void FrameCodec_RoundTripsMultipleFramesAndPartialTail()
    {
        PgWireFrameCodec codec = new(maxFrameLength: 1024);
        byte[] f1 = codec.Encode((byte)'Q', Encoding.UTF8.GetBytes("SELECT 1\0"));
        byte[] f2 = codec.Encode((byte)'Z', [(byte)'I']);

        byte[] combined = new byte[f1.Length + f2.Length + 3];
        f1.CopyTo(combined.AsSpan());
        f2.CopyTo(combined.AsSpan(f1.Length));
        combined[^3] = (byte)'Q';
        combined[^2] = 0;
        combined[^1] = 0;

        bool ok = codec.DecodeAll(combined, out List<PgWireFrame> frames, out ReadOnlyMemory<byte> remainder, out string? error);

        Assert.True(ok, error);
        Assert.Equal(2, frames.Count);
        Assert.Equal((byte)'Q', frames[0].Type);
        Assert.Equal("SELECT 1\0", Encoding.UTF8.GetString(frames[0].Payload.Span));
        Assert.Equal((byte)'Z', frames[1].Type);
        Assert.Equal(3, remainder.Length);
    }

    [Fact]
    public void FrameCodec_RejectsInvalidAndOversizedFrames()
    {
        PgWireFrameCodec codec = new(maxFrameLength: 16);
        byte[] tooSmall = [(byte)'Q', 0, 0, 0, 2];

        bool okSmall = codec.TryDecode(tooSmall, out _, out _, out PgWireDecodeStatus smallStatus, out string? smallError);
        Assert.False(okSmall);
        Assert.Equal(PgWireDecodeStatus.InvalidFrame, smallStatus);
        Assert.NotNull(smallError);

        byte[] tooLarge = [(byte)'Q', 0, 0, 0, 32, 0, 0, 0];
        bool okLarge = codec.TryDecode(tooLarge, out _, out _, out PgWireDecodeStatus largeStatus, out _);
        Assert.False(okLarge);
        Assert.Equal(PgWireDecodeStatus.InvalidFrame, largeStatus);
    }

    [Fact]
    public void FrameCodec_RoundTripsStartupMessage()
    {
        PgWireFrameCodec codec = new();
        Dictionary<string, string> input = new(StringComparer.Ordinal)
        {
            ["user"] = "strata_admin",
            ["database"] = "analytics",
            ["application_name"] = "strata-cli"
        };

        byte[] encoded = codec.EncodeStartupMessage(input);
        bool ok = codec.TryDecodeStartupMessage(encoded, out int version, out Dictionary<string, string> parsed, out int consumed, out PgWireDecodeStatus status, out string? error);

        Assert.True(ok, error);
        Assert.Equal(PgWireDecodeStatus.Complete, status);
        Assert.Equal(PgWireFrameCodec.StartupProtocolVersion30, version);
        Assert.Equal(encoded.Length, consumed);
        Assert.Equal("strata_admin", parsed["user"]);
        Assert.Equal("analytics", parsed["database"]);
        Assert.Equal("strata-cli", parsed["application_name"]);
    }

    [Fact]
    public void ScramHandshake_CompletesValidAuthenticationAndRejectsBadProof()
    {
        byte[] salt = Encoding.UTF8.GetBytes("0123456789abcdef");
        ScramUserCredential cred = AuthScramHandshakeLite.CreateCredential("alice,1=2", "s3cr3t!", salt, 2048);
        Dictionary<string, ScramUserCredential> store = new(StringComparer.Ordinal) { [cred.Username] = cred };

        AuthScramHandshakeLite server = new(store, () => "serverNonceXYZ");
        string clientFirst = "n,,n=alice=2C1=3D2,r=clientNonceABC";

        Assert.True(server.ProcessClientFirst(clientFirst, out string serverFirst, out string? firstErr), firstErr);
        Assert.Equal(ScramHandshakeStage.ServerFirstSent, server.Stage);

        string clientFinalNoProof = "c=biws,r=clientNonceABCserverNonceXYZ";
        string authMessage = $"{clientFirst.Substring(3)},{serverFirst},{clientFinalNoProof}";
        byte[] proof = AuthScramHandshakeLite.ComputeClientProof("s3cr3t!", salt, 2048, authMessage);
        string clientFinal = $"{clientFinalNoProof},p={Convert.ToBase64String(proof)}";

        Assert.True(server.ProcessClientFinal(clientFinal, out string serverFinal, out string? finalErr), finalErr);
        Assert.Equal(ScramHandshakeStage.Authenticated, server.Stage);
        Assert.Equal("alice,1=2", server.AuthenticatedUser);
        Assert.StartsWith("v=", serverFinal, StringComparison.Ordinal);

        AuthScramHandshakeLite failing = new(store, () => "nonce2");
        Assert.True(failing.ProcessClientFirst("n,,n=alice=2C1=3D2,r=cn", out string sf2, out _));
        string cfn2 = "c=biws,r=cnnonce2";
        byte[] wrongProof = AuthScramHandshakeLite.ComputeClientProof("wrong", salt, 2048, $"n=alice=2C1=3D2,r=cn,{sf2},{cfn2}");
        Assert.False(failing.ProcessClientFinal($"{cfn2},p={Convert.ToBase64String(wrongProof)}", out _, out string? badErr));
        Assert.Equal(ScramHandshakeStage.Failed, failing.Stage);
        Assert.NotNull(badErr);
    }

    [Fact]
    public void RowDescriptionSerializer_RoundTripsDescriptorsAndNullableDataRows()
    {
        RowDescriptionSerializer serializer = new();
        PgWireFrameCodec codec = new();
        List<PgColumnDescriptor> descriptors =
        [
            new("id", 101, 1, RowDescriptionSerializer.Int8Oid, 8, -1, PgFormatCode.Text),
            new("payload", 101, 2, RowDescriptionSerializer.TextOid, -1, -1, PgFormatCode.Binary)
        ];

        byte[] descFrame = serializer.EncodeRowDescriptionFrame(codec, descriptors);
        Assert.True(codec.TryDecode(descFrame, out PgWireFrame df, out _, out _, out _));
        Assert.Equal(RowDescriptionSerializer.RowDescriptionMessageType, df.Type);
        Assert.True(serializer.TryDeserializeRowDescription(df.Payload.Span, out List<PgColumnDescriptor> decodedCols, out string? descErr), descErr);
        Assert.Equal(2, decodedCols.Count);
        Assert.Equal("id", decodedCols[0].Name);
        Assert.Equal(PgFormatCode.Binary, decodedCols[1].FormatCode);

        byte[] textRow = serializer.SerializeTextRow(["42", null, "strata"]);
        Assert.True(serializer.TryDeserializeDataRow(textRow, out List<byte[]?> values, out string? rowErr), rowErr);
        Assert.Equal(3, values.Count);
        Assert.Equal("42", Encoding.UTF8.GetString(values[0]!));
        Assert.Null(values[1]);
        Assert.Equal("strata", Encoding.UTF8.GetString(values[2]!));
    }

    [Fact]
    public void ReadyForQueryEmitter_TracksTransactionLifecycleAndDiagnostics()
    {
        PgWireFrameCodec codec = new();
        ReadyForQueryEmitter emitter = new();

        emitter.BeginTransaction();
        byte[] inTxFrame = emitter.EmitReadyForQueryFrame(codec);
        Assert.True(codec.TryDecode(inTxFrame, out PgWireFrame rfq1, out _, out _, out _));
        Assert.True(emitter.TryParseReadyForQuery(rfq1.Payload.Span, out PgTransactionStatus s1, out _));
        Assert.Equal(PgTransactionStatus.InTransaction, s1);

        emitter.MarkStatementError();
        Assert.Equal(PgTransactionStatus.FailedTransaction, emitter.TransactionStatus);
        emitter.RollbackTransaction();
        Assert.Equal(PgTransactionStatus.Idle, emitter.TransactionStatus);

        string tag = emitter.FormatCommandTag("insert", 7);
        Assert.Equal("INSERT 0 7", tag);
        byte[] completeFrame = emitter.EmitCommandCompleteFrame(codec, tag);
        Assert.True(codec.TryDecode(completeFrame, out PgWireFrame cf, out _, out _, out _));
        Assert.True(emitter.TryParseCommandComplete(cf.Payload.Span, out string parsedTag, out _));
        Assert.Equal("INSERT 0 7", parsedTag);

        PgDiagnosticMessage diag = new("ERROR", "42P01", "relation missing", Detail: "orders not found", Hint: "Create table");
        byte[] errFrame = emitter.EmitErrorResponseFrame(codec, diag);
        Assert.True(codec.TryDecode(errFrame, out PgWireFrame ef, out _, out _, out _));
        Assert.True(emitter.TryParseDiagnosticFields(ef.Payload.Span, out Dictionary<byte, string> fields, out _));
        Assert.Equal("42P01", fields[(byte)'C']);
        Assert.Equal("orders not found", fields[(byte)'D']);
    }

    [Fact]
    public void SessionMux_ReassemblesFragmentedInboundAndEvictsIdleSessions()
    {
        MutableTimeProvider clock = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        PgWireFrameCodec codec = new();
        WireProtocolSessionMux mux = new(codec, maxConcurrentSessions: 2, timeProvider: clock);

        Assert.True(mux.OpenSession(1, out _, out _));
        Assert.True(mux.OpenSession(2, out _, out _));
        Assert.False(mux.OpenSession(3, out _, out string? limitErr));
        Assert.NotNull(limitErr);

        Assert.True(mux.TransitionState(1, WireSessionState.Authenticating, out _));
        Assert.False(mux.TransitionState(1, WireSessionState.Executing, out _));
        Assert.True(mux.TransitionState(1, WireSessionState.Ready, out _));

        byte[] fullFrame = codec.Encode((byte)'Q', Encoding.UTF8.GetBytes("SELECT 42\0"));
        Assert.True(mux.RouteInboundBytes(1, fullFrame.AsMemory(0, 4), out List<PgWireFrame> part1, out _));
        Assert.Empty(part1);

        Assert.True(mux.RouteInboundBytes(1, fullFrame.AsMemory(4), out List<PgWireFrame> part2, out _));
        Assert.Single(part2);
        Assert.Equal("SELECT 42\0", Encoding.UTF8.GetString(part2[0].Payload.Span));

        Assert.True(mux.BuildBackendKeyDataFrame(1, out byte[]? keyFrame, out _));
        Assert.NotNull(keyFrame);
        mux.RecordOutboundBytes(1, keyFrame);

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(mux.RouteInboundBytes(1, codec.Encode((byte)'Z', [(byte)'I']), out _, out _));
        List<int> evicted = mux.CloseIdleSessions(TimeSpan.FromMinutes(5));
        Assert.Single(evicted);
        Assert.Equal(2, evicted[0]);

        WireMuxSnapshot snap = mux.GetSnapshot();
        Assert.Equal(1, snap.ActiveSessions);
        Assert.Equal(1, snap.ReadySessions);
        Assert.Equal(2, snap.TotalFramesReceived);
        Assert.Equal(1, snap.TotalFramesSent);
    }
}
