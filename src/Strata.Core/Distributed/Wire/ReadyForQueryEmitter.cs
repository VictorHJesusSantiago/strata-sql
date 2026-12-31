using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Distributed.Wire;

public enum PgTransactionStatus : byte
{
    Idle = (byte)'I',
    InTransaction = (byte)'T',
    FailedTransaction = (byte)'E'
}

public sealed record PgDiagnosticMessage(
    string Severity,
    string SqlState,
    string Message,
    string? Detail = null,
    string? Hint = null,
    string? Routine = null);

public sealed class ReadyForQueryEmitter
{
    public const byte ReadyForQueryMessageType = (byte)'Z';
    public const byte CommandCompleteMessageType = (byte)'C';
    public const byte ErrorResponseMessageType = (byte)'E';
    public const byte NoticeResponseMessageType = (byte)'N';

    public PgTransactionStatus TransactionStatus { get; private set; }

    public ReadyForQueryEmitter(PgTransactionStatus initialStatus = PgTransactionStatus.Idle)
    {
        EnsureValidStatus(initialStatus);
        TransactionStatus = initialStatus;
    }

    public void BeginTransaction()
    {
        if (TransactionStatus == PgTransactionStatus.Idle)
        {
            TransactionStatus = PgTransactionStatus.InTransaction;
        }
    }

    public void CommitTransaction()
    {
        TransactionStatus = PgTransactionStatus.Idle;
    }

    public void RollbackTransaction()
    {
        TransactionStatus = PgTransactionStatus.Idle;
    }

    public void MarkStatementError()
    {
        if (TransactionStatus == PgTransactionStatus.InTransaction)
        {
            TransactionStatus = PgTransactionStatus.FailedTransaction;
        }
    }

    public void SetTransactionStatus(PgTransactionStatus status)
    {
        EnsureValidStatus(status);
        TransactionStatus = status;
    }

    public byte[] BuildReadyForQueryPayload(PgTransactionStatus? overrideStatus = null)
    {
        PgTransactionStatus status = overrideStatus ?? TransactionStatus;
        EnsureValidStatus(status);
        return [(byte)status];
    }

    public byte[] EmitReadyForQueryFrame(PgWireFrameCodec codec, PgTransactionStatus? overrideStatus = null)
    {
        ArgumentNullException.ThrowIfNull(codec);
        byte[] payload = BuildReadyForQueryPayload(overrideStatus);
        return codec.Encode(ReadyForQueryMessageType, payload);
    }

    public string FormatCommandTag(string verb, long rowCount = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verb);
        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), rowCount, "Row count cannot be negative.");
        }

        string normalized = verb.Trim().ToUpperInvariant();
        return normalized switch
        {
            "INSERT" => $"INSERT 0 {rowCount}",
            "SELECT" or "UPDATE" or "DELETE" or "COPY" or "FETCH" or "MOVE" => $"{normalized} {rowCount}",
            _ => normalized
        };
    }

    public byte[] EmitCommandCompleteFrame(PgWireFrameCodec codec, string commandTag)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandTag);
        if (commandTag.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Command tag cannot contain null bytes.", nameof(commandTag));
        }

        byte[] tagBytes = Encoding.UTF8.GetBytes(commandTag);
        byte[] payload = new byte[tagBytes.Length + 1];
        tagBytes.CopyTo(payload.AsSpan());
        payload[^1] = 0;
        return codec.Encode(CommandCompleteMessageType, payload);
    }

    public byte[] EmitErrorResponseFrame(PgWireFrameCodec codec, PgDiagnosticMessage error)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(error);
        return codec.Encode(ErrorResponseMessageType, SerializeDiagnosticPayload(error));
    }

    public byte[] EmitNoticeResponseFrame(PgWireFrameCodec codec, PgDiagnosticMessage notice)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(notice);
        return codec.Encode(NoticeResponseMessageType, SerializeDiagnosticPayload(notice));
    }

    public bool TryParseReadyForQuery(ReadOnlySpan<byte> payload, out PgTransactionStatus status, out string? error)
    {
        status = PgTransactionStatus.Idle;
        error = null;

        if (payload.Length != 1)
        {
            error = $"ReadyForQuery payload must be exactly 1 byte, got {payload.Length}.";
            return false;
        }

        byte code = payload[0];
        if (code is not ((byte)'I' or (byte)'T' or (byte)'E'))
        {
            error = $"Invalid ReadyForQuery transaction status byte 0x{code:X2}.";
            return false;
        }

        status = (PgTransactionStatus)code;
        return true;
    }

    public bool TryParseCommandComplete(ReadOnlySpan<byte> payload, out string commandTag, out string? error)
    {
        commandTag = string.Empty;
        error = null;

        if (payload.Length < 2 || payload[^1] != 0)
        {
            error = "CommandComplete payload must be a non-empty null-terminated UTF-8 string.";
            return false;
        }

        int nullPos = payload.IndexOf((byte)0);
        if (nullPos != payload.Length - 1)
        {
            error = "CommandComplete payload contains an embedded null byte before terminator.";
            return false;
        }

        commandTag = Encoding.UTF8.GetString(payload.Slice(0, nullPos));
        return true;
    }

    public bool TryParseDiagnosticFields(
        ReadOnlySpan<byte> payload,
        out Dictionary<byte, string> fields,
        out string? error)
    {
        fields = new Dictionary<byte, string>();
        error = null;

        if (payload.IsEmpty || payload[^1] != 0)
        {
            error = "Diagnostic payload must end with a terminating null byte.";
            return false;
        }

        int offset = 0;
        while (offset < payload.Length - 1)
        {
            byte fieldType = payload[offset++];
            int nullIndex = payload.Slice(offset).IndexOf((byte)0);
            if (nullIndex < 0)
            {
                error = $"Diagnostic field '{(char)fieldType}' is missing null terminator.";
                return false;
            }

            fields[fieldType] = Encoding.UTF8.GetString(payload.Slice(offset, nullIndex));
            offset += nullIndex + 1;
        }

        return true;
    }

    private static byte[] SerializeDiagnosticPayload(PgDiagnosticMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Severity) || string.IsNullOrWhiteSpace(message.SqlState) || string.IsNullOrWhiteSpace(message.Message))
        {
            throw new ArgumentException("Diagnostic message requires Severity, SqlState, and Message.", nameof(message));
        }

        List<byte> buffer = new List<byte>(128);
        AppendField(buffer, (byte)'S', message.Severity);
        AppendField(buffer, (byte)'V', message.Severity.ToUpperInvariant());
        AppendField(buffer, (byte)'C', message.SqlState);
        AppendField(buffer, (byte)'M', message.Message);
        if (!string.IsNullOrEmpty(message.Detail))
        {
            AppendField(buffer, (byte)'D', message.Detail);
        }

        if (!string.IsNullOrEmpty(message.Hint))
        {
            AppendField(buffer, (byte)'H', message.Hint);
        }

        if (!string.IsNullOrEmpty(message.Routine))
        {
            AppendField(buffer, (byte)'R', message.Routine);
        }

        buffer.Add(0);
        return buffer.ToArray();
    }

    private static void AppendField(List<byte> buffer, byte fieldCode, string value)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Diagnostic field '{(char)fieldCode}' cannot contain null bytes.");
        }

        buffer.Add(fieldCode);
        buffer.AddRange(Encoding.UTF8.GetBytes(value));
        buffer.Add(0);
    }

    private static void EnsureValidStatus(PgTransactionStatus status)
    {
        if (status is not (PgTransactionStatus.Idle or PgTransactionStatus.InTransaction or PgTransactionStatus.FailedTransaction))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported PostgreSQL transaction status.");
        }
    }
}
