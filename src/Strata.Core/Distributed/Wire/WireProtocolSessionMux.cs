using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;

namespace Strata.Core.Distributed.Wire;

public enum WireSessionState
{
    Startup = 0,
    Authenticating = 1,
    Ready = 2,
    Executing = 3,
    Terminated = 4
}

public sealed record WireMuxSnapshot(
    int ActiveSessions,
    int AuthenticatingSessions,
    int ReadySessions,
    int ExecutingSessions,
    long TotalFramesReceived,
    long TotalFramesSent,
    long TotalBytesReceived,
    long TotalBytesSent);

public sealed class WireSessionContext
{
    public int SessionId { get; }
    public int BackendKeyPid { get; }
    public int BackendKeySecret { get; }
    public WireSessionState State { get; internal set; } = WireSessionState.Startup;
    public PgTransactionStatus TransactionStatus { get; set; } = PgTransactionStatus.Idle;
    public string? User { get; set; }
    public string? Database { get; set; }
    public long FramesReceived { get; internal set; }
    public long FramesSent { get; internal set; }
    public long BytesReceived { get; internal set; }
    public long BytesSent { get; internal set; }
    public DateTimeOffset LastActivityUtc { get; internal set; }
    public Dictionary<string, string> Parameters { get; } = new(StringComparer.Ordinal);
    internal byte[] PendingBuffer { get; set; } = Array.Empty<byte>();

    internal WireSessionContext(int sessionId, int backendKeyPid, int backendKeySecret, DateTimeOffset nowUtc)
    {
        SessionId = sessionId;
        BackendKeyPid = backendKeyPid;
        BackendKeySecret = backendKeySecret;
        LastActivityUtc = nowUtc;
    }
}

public sealed class WireProtocolSessionMux
{
    public const byte BackendKeyDataMessageType = (byte)'K';
    public const byte TerminateMessageType = (byte)'X';

    private readonly PgWireFrameCodec _codec;
    private readonly int _maxConcurrentSessions;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, WireSessionContext> _sessions = new();

    private long _totalFramesReceived;
    private long _totalFramesSent;
    private long _totalBytesReceived;
    private long _totalBytesSent;

    public int MaxConcurrentSessions => _maxConcurrentSessions;

    public WireProtocolSessionMux(
        PgWireFrameCodec codec,
        int maxConcurrentSessions = 128,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(codec);
        if (maxConcurrentSessions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentSessions), maxConcurrentSessions, "Max concurrent sessions must be positive.");
        }

        _codec = codec;
        _maxConcurrentSessions = maxConcurrentSessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool OpenSession(int sessionId, out WireSessionContext? context, out string? error)
    {
        context = null;
        error = null;

        if (sessionId <= 0)
        {
            error = $"Session ID must be positive, got {sessionId}.";
            return false;
        }

        lock (_gate)
        {
            if (_sessions.ContainsKey(sessionId))
            {
                error = $"Session {sessionId} is already open.";
                return false;
            }

            if (_sessions.Count >= _maxConcurrentSessions)
            {
                error = $"Maximum concurrent session limit {_maxConcurrentSessions} reached.";
                return false;
            }

            int secret = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            context = new WireSessionContext(sessionId, sessionId, secret, _timeProvider.GetUtcNow());
            _sessions[sessionId] = context;
            return true;
        }
    }

    public bool TryGetSession(int sessionId, out WireSessionContext? context)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out context);
        }
    }

    public bool CloseSession(int sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out WireSessionContext? context))
            {
                return false;
            }

            context.State = WireSessionState.Terminated;
            context.PendingBuffer = Array.Empty<byte>();
            return true;
        }
    }

    public List<int> CloseIdleSessions(TimeSpan maxIdle)
    {
        if (maxIdle < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIdle), maxIdle, "Max idle duration cannot be negative.");
        }

        List<int> evicted = new();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            foreach (KeyValuePair<int, WireSessionContext> entry in _sessions)
            {
                if (now - entry.Value.LastActivityUtc > maxIdle)
                {
                    evicted.Add(entry.Key);
                }
            }

            foreach (int id in evicted)
            {
                if (_sessions.Remove(id, out WireSessionContext? context))
                {
                    context.State = WireSessionState.Terminated;
                    context.PendingBuffer = Array.Empty<byte>();
                }
            }
        }

        return evicted;
    }

    public bool TransitionState(int sessionId, WireSessionState targetState, out string? error)
    {
        error = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out WireSessionContext? context))
            {
                error = $"Session {sessionId} not found.";
                return false;
            }

            if (!IsAllowedTransition(context.State, targetState))
            {
                error = $"Invalid session transition from '{context.State}' to '{targetState}'.";
                return false;
            }

            context.State = targetState;
            context.LastActivityUtc = _timeProvider.GetUtcNow();
            return true;
        }
    }

    public bool RouteInboundBytes(
        int sessionId,
        ReadOnlyMemory<byte> rawBytes,
        out List<PgWireFrame> frames,
        out string? error)
    {
        frames = new List<PgWireFrame>();
        error = null;

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out WireSessionContext? context))
            {
                error = $"Session {sessionId} not found.";
                return false;
            }

            if (context.State == WireSessionState.Terminated)
            {
                error = $"Session {sessionId} is terminated.";
                return false;
            }

            byte[] combined = CombineBuffers(context.PendingBuffer, rawBytes.Span);
            context.BytesReceived += rawBytes.Length;
            _totalBytesReceived += rawBytes.Length;
            context.LastActivityUtc = _timeProvider.GetUtcNow();

            if (!_codec.DecodeAll(combined, out frames, out ReadOnlyMemory<byte> remainder, out string? decodeError))
            {
                context.PendingBuffer = Array.Empty<byte>();
                error = decodeError;
                return false;
            }

            context.PendingBuffer = remainder.IsEmpty ? Array.Empty<byte>() : remainder.ToArray();
            context.FramesReceived += frames.Count;
            _totalFramesReceived += frames.Count;
            return true;
        }
    }

    public void RecordOutboundFrame(int sessionId, PgWireFrame frame)
    {
        int wireBytes = PgWireFrameCodec.HeaderSize + frame.Payload.Length;
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out WireSessionContext? context))
            {
                context.FramesSent++;
                context.BytesSent += wireBytes;
                context.LastActivityUtc = _timeProvider.GetUtcNow();
                _totalFramesSent++;
                _totalBytesSent += wireBytes;
            }
        }
    }

    public void RecordOutboundBytes(int sessionId, ReadOnlyMemory<byte> bytes)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out WireSessionContext? context))
            {
                context.FramesSent++;
                context.BytesSent += bytes.Length;
                context.LastActivityUtc = _timeProvider.GetUtcNow();
                _totalFramesSent++;
                _totalBytesSent += bytes.Length;
            }
        }
    }

    public bool BuildBackendKeyDataFrame(int sessionId, out byte[]? frameBytes, out string? error)
    {
        frameBytes = null;
        error = null;

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out WireSessionContext? context))
            {
                error = $"Session {sessionId} not found.";
                return false;
            }

            Span<byte> payload = stackalloc byte[8];
            BinaryPrimitives.WriteInt32BigEndian(payload.Slice(0, 4), context.BackendKeyPid);
            BinaryPrimitives.WriteInt32BigEndian(payload.Slice(4, 4), context.BackendKeySecret);
            frameBytes = _codec.Encode(BackendKeyDataMessageType, payload);
            return true;
        }
    }

    public byte[] BuildTerminateFrame()
    {
        return _codec.Encode(TerminateMessageType, ReadOnlySpan<byte>.Empty);
    }

    public WireMuxSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            int auth = 0;
            int ready = 0;
            int executing = 0;
            foreach (WireSessionContext session in _sessions.Values)
            {
                switch (session.State)
                {
                    case WireSessionState.Authenticating:
                        auth++;
                        break;
                    case WireSessionState.Ready:
                        ready++;
                        break;
                    case WireSessionState.Executing:
                        executing++;
                        break;
                }
            }

            return new WireMuxSnapshot(
                _sessions.Count,
                auth,
                ready,
                executing,
                _totalFramesReceived,
                _totalFramesSent,
                _totalBytesReceived,
                _totalBytesSent);
        }
    }

    private static byte[] CombineBuffers(byte[] pending, ReadOnlySpan<byte> incoming)
    {
        if (pending.Length == 0)
        {
            return incoming.ToArray();
        }

        byte[] combined = new byte[pending.Length + incoming.Length];
        pending.CopyTo(combined.AsSpan());
        incoming.CopyTo(combined.AsSpan(pending.Length));
        return combined;
    }

    private static bool IsAllowedTransition(WireSessionState current, WireSessionState target)
    {
        if (target == WireSessionState.Terminated && current != WireSessionState.Terminated)
        {
            return true;
        }

        return (current, target) switch
        {
            (WireSessionState.Startup, WireSessionState.Authenticating) => true,
            (WireSessionState.Startup, WireSessionState.Ready) => true,
            (WireSessionState.Authenticating, WireSessionState.Ready) => true,
            (WireSessionState.Ready, WireSessionState.Executing) => true,
            (WireSessionState.Executing, WireSessionState.Ready) => true,
            _ => false
        };
    }
}
