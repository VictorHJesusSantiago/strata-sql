using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Wal;

public enum WalRecordType : byte
{
    Begin = 1,
    Insert = 2,
    Delete = 3,
    Commit = 4,
    Abort = 5,
    Checkpoint = 6
}

public sealed record WalRecord(
    long Lsn,
    long TransactionId,
    WalRecordType Type,
    string TableName,
    long Key,
    byte[] Payload);

/// <summary>
/// Log de Gravação Antecipada (WAL) em disco com checksum por registro
/// e tolerância a registros truncados na cauda após falha de energia.
/// </summary>
public sealed class WriteAheadLog : IDisposable
{
    private readonly string _walPath;
    private FileStream _stream;
    private long _nextLsn;
    private bool _disposed;

    private WriteAheadLog(string walPath, FileStream stream, long nextLsn)
    {
        _walPath = walPath;
        _stream = stream;
        _nextLsn = nextLsn;
    }

    public string WalPath => _walPath;
    public long NextLsn => _nextLsn;

    public static WriteAheadLog OpenOrCreate(string walPath)
    {
        if (string.IsNullOrWhiteSpace(walPath))
        {
            throw new StrataStorageException("ST0401", "Caminho do WAL inválido.");
        }
        string full = Path.GetFullPath(walPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        FileStream stream = new(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        long maxLsn = 0;
        foreach (WalRecord rec in ReadRecordsFromStream(stream))
        {
            if (rec.Lsn > maxLsn)
            {
                maxLsn = rec.Lsn;
            }
        }
        stream.Seek(0, SeekOrigin.End);
        return new WriteAheadLog(full, stream, maxLsn + 1);
    }

    public long Append(long txId, WalRecordType type, string tableName, long key, byte[]? payload = null)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WriteAheadLog));
        }
        long lsn = _nextLsn++;
        byte[] tableBytes = Encoding.UTF8.GetBytes(tableName ?? string.Empty);
        byte[] dataBytes = payload ?? Array.Empty<byte>();

        int bodyLen = 8 + 8 + 1 + 4 + tableBytes.Length + 8 + 4 + dataBytes.Length;
        byte[] frame = new byte[4 + bodyLen + 4];

        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLen);
        int pos = 4;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), lsn);
        pos += 8;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), txId);
        pos += 8;
        frame[pos++] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), tableBytes.Length);
        pos += 4;
        tableBytes.CopyTo(frame.AsSpan(pos));
        pos += tableBytes.Length;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), key);
        pos += 8;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), dataBytes.Length);
        pos += 4;
        dataBytes.CopyTo(frame.AsSpan(pos));
        pos += dataBytes.Length;

        uint crc = ComputeFnv1a(frame.AsSpan(4, bodyLen));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(pos, 4), crc);

        _stream.Seek(0, SeekOrigin.End);
        _stream.Write(frame, 0, frame.Length);
        _stream.Flush(flushToDisk: true);
        return lsn;
    }

    public IReadOnlyList<WalRecord> ReadAllRecords()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WriteAheadLog));
        }
        return ReadRecordsFromStream(_stream);
    }

    public void Truncate()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WriteAheadLog));
        }
        _stream.SetLength(0);
        _stream.Flush(flushToDisk: true);
    }

    private static List<WalRecord> ReadRecordsFromStream(FileStream stream)
    {
        List<WalRecord> records = new();
        stream.Seek(0, SeekOrigin.Begin);
        Span<byte> lenBuf = stackalloc byte[4];

        while (stream.Position + 4 <= stream.Length)
        {
            int n = stream.Read(lenBuf);
            if (n < 4)
            {
                break;
            }
            int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (bodyLen <= 0 || bodyLen > 16 * 1024 * 1024 || stream.Position + bodyLen + 4 > stream.Length)
            {
                break;
            }

            byte[] bodyAndCrc = new byte[bodyLen + 4];
            int read = stream.Read(bodyAndCrc, 0, bodyAndCrc.Length);
            if (read < bodyAndCrc.Length)
            {
                break;
            }

            uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bodyAndCrc.AsSpan(bodyLen, 4));
            uint actualCrc = ComputeFnv1a(bodyAndCrc.AsSpan(0, bodyLen));
            if (storedCrc != actualCrc)
            {
                break;
            }

            int pos = 0;
            long lsn = BinaryPrimitives.ReadInt64LittleEndian(bodyAndCrc.AsSpan(pos, 8));
            pos += 8;
            long txId = BinaryPrimitives.ReadInt64LittleEndian(bodyAndCrc.AsSpan(pos, 8));
            pos += 8;
            WalRecordType type = (WalRecordType)bodyAndCrc[pos++];
            int tableLen = BinaryPrimitives.ReadInt32LittleEndian(bodyAndCrc.AsSpan(pos, 4));
            pos += 4;
            string tableName = Encoding.UTF8.GetString(bodyAndCrc.AsSpan(pos, tableLen));
            pos += tableLen;
            long key = BinaryPrimitives.ReadInt64LittleEndian(bodyAndCrc.AsSpan(pos, 8));
            pos += 8;
            int dataLen = BinaryPrimitives.ReadInt32LittleEndian(bodyAndCrc.AsSpan(pos, 4));
            pos += 4;
            byte[] payload = bodyAndCrc.AsSpan(pos, dataLen).ToArray();

            records.Add(new WalRecord(lsn, txId, type, tableName, key, payload));
        }

        return records;
    }

    private static uint ComputeFnv1a(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _stream.Dispose();
            _disposed = true;
        }
    }
}
