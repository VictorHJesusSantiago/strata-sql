using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Pipeline;

public enum ReceiptStatus
{
    Committed = 0,
    Aborted = 1,
    InDoubt = 2
}

public sealed record TransactionReceipt(
    long TransactionId,
    long BatchId,
    long StartLsn,
    long CommitLsn,
    int PayloadBytes,
    ReceiptStatus Status,
    long RecordedAtTicks,
    ulong Checksum);

public sealed record ReceiptLedgerSummary(
    int TotalReceipts,
    int CommittedCount,
    int AbortedCount,
    int InDoubtCount,
    long MinLsn,
    long MaxLsn,
    long TotalCommittedBytes,
    long PrunedCount);

public sealed class TransactionReceiptLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<long, TransactionReceipt> _receipts = new();
    private readonly int _maxReceipts;
    private long _prunedCount;

    public TransactionReceiptLedger(int maxReceipts = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReceipts);
        _maxReceipts = maxReceipts;
    }

    public TransactionReceipt RecordCommit(
        long transactionId,
        long batchId,
        long startLsn,
        long commitLsn,
        int payloadBytes,
        long recordedAtTicks)
    {
        ValidateCommon(transactionId, startLsn, commitLsn, payloadBytes);
        return RecordInternal(transactionId, batchId, startLsn, commitLsn, payloadBytes, ReceiptStatus.Committed, recordedAtTicks);
    }

    public TransactionReceipt RecordAbort(
        long transactionId,
        long batchId,
        long startLsn,
        long abortLsn,
        int payloadBytes,
        long recordedAtTicks)
    {
        ValidateCommon(transactionId, startLsn, abortLsn, payloadBytes);
        return RecordInternal(transactionId, batchId, startLsn, abortLsn, payloadBytes, ReceiptStatus.Aborted, recordedAtTicks);
    }

    public TransactionReceipt RecordInDoubt(
        long transactionId,
        long batchId,
        long startLsn,
        long lastLsn,
        int payloadBytes,
        long recordedAtTicks)
    {
        ValidateCommon(transactionId, startLsn, lastLsn, payloadBytes);
        return RecordInternal(transactionId, batchId, startLsn, lastLsn, payloadBytes, ReceiptStatus.InDoubt, recordedAtTicks);
    }

    public TransactionReceipt ResolveInDoubt(
        long transactionId,
        long resolutionLsn,
        bool committed,
        long resolvedAtTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transactionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resolutionLsn);

        lock (_gate)
        {
            if (!_receipts.TryGetValue(transactionId, out TransactionReceipt? existing))
            {
                throw new KeyNotFoundException($"No receipt exists for transaction {transactionId}.");
            }

            if (existing.Status != ReceiptStatus.InDoubt)
            {
                throw new InvalidOperationException(
                    $"Transaction {transactionId} is in status {existing.Status}, not InDoubt.");
            }

            if (resolutionLsn < existing.StartLsn)
            {
                throw new InvalidOperationException(
                    $"Resolution LSN {resolutionLsn} cannot be earlier than start LSN {existing.StartLsn}.");
            }

            ReceiptStatus nextStatus = committed ? ReceiptStatus.Committed : ReceiptStatus.Aborted;
            ulong checksum = ComputeChecksum(
                transactionId,
                existing.BatchId,
                existing.StartLsn,
                resolutionLsn,
                existing.PayloadBytes,
                nextStatus,
                resolvedAtTicks);

            TransactionReceipt updated = existing with
            {
                CommitLsn = resolutionLsn,
                Status = nextStatus,
                RecordedAtTicks = resolvedAtTicks,
                Checksum = checksum
            };

            _receipts[transactionId] = updated;
            return updated;
        }
    }

    public bool TryGetReceipt(long transactionId, out TransactionReceipt? receipt)
    {
        lock (_gate)
        {
            return _receipts.TryGetValue(transactionId, out receipt);
        }
    }

    public bool VerifyReceipt(long transactionId)
    {
        lock (_gate)
        {
            if (!_receipts.TryGetValue(transactionId, out TransactionReceipt? receipt))
            {
                return false;
            }

            ulong expected = ComputeChecksum(
                receipt.TransactionId,
                receipt.BatchId,
                receipt.StartLsn,
                receipt.CommitLsn,
                receipt.PayloadBytes,
                receipt.Status,
                receipt.RecordedAtTicks);
            return receipt.Checksum == expected;
        }
    }

    public IReadOnlyList<TransactionReceipt> QueryRange(long fromLsn, long toLsn)
    {
        if (fromLsn > toLsn)
        {
            throw new ArgumentException("fromLsn must not exceed toLsn.");
        }

        lock (_gate)
        {
            return _receipts.Values
                .Where(r => r.CommitLsn >= fromLsn && r.CommitLsn <= toLsn)
                .OrderBy(r => r.CommitLsn)
                .ThenBy(r => r.TransactionId)
                .ToList();
        }
    }

    public IReadOnlyList<TransactionReceipt> GetByBatch(long batchId)
    {
        lock (_gate)
        {
            return _receipts.Values
                .Where(r => r.BatchId == batchId)
                .OrderBy(r => r.TransactionId)
                .ToList();
        }
    }

    public int PruneThroughLsn(long watermarkLsn)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(watermarkLsn);

        lock (_gate)
        {
            List<long> victims = _receipts.Values
                .Where(r => r.Status != ReceiptStatus.InDoubt && r.CommitLsn <= watermarkLsn)
                .Select(r => r.TransactionId)
                .ToList();

            foreach (long id in victims)
            {
                _receipts.Remove(id);
            }

            _prunedCount += victims.Count;
            return victims.Count;
        }
    }

    public ReceiptLedgerSummary GetSummary()
    {
        lock (_gate)
        {
            int committed = 0;
            int aborted = 0;
            int inDoubt = 0;
            long minLsn = long.MaxValue;
            long maxLsn = 0;
            long committedBytes = 0;

            foreach (TransactionReceipt receipt in _receipts.Values)
            {
                switch (receipt.Status)
                {
                    case ReceiptStatus.Committed:
                        committed++;
                        committedBytes += receipt.PayloadBytes;
                        break;
                    case ReceiptStatus.Aborted:
                        aborted++;
                        break;
                    case ReceiptStatus.InDoubt:
                        inDoubt++;
                        break;
                }

                if (receipt.StartLsn < minLsn)
                {
                    minLsn = receipt.StartLsn;
                }

                if (receipt.CommitLsn > maxLsn)
                {
                    maxLsn = receipt.CommitLsn;
                }
            }

            return new ReceiptLedgerSummary(
                _receipts.Count,
                committed,
                aborted,
                inDoubt,
                _receipts.Count > 0 ? minLsn : 0,
                maxLsn,
                committedBytes,
                _prunedCount);
        }
    }

    public static ulong ComputeChecksum(
        long transactionId,
        long batchId,
        long startLsn,
        long commitLsn,
        int payloadBytes,
        ReceiptStatus status,
        long recordedAtTicks)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offsetBasis;
        hash = Mix(hash, (ulong)transactionId, prime);
        hash = Mix(hash, (ulong)batchId, prime);
        hash = Mix(hash, (ulong)startLsn, prime);
        hash = Mix(hash, (ulong)commitLsn, prime);
        hash = Mix(hash, (ulong)(uint)payloadBytes, prime);
        hash = Mix(hash, (ulong)(int)status, prime);
        hash = Mix(hash, (ulong)recordedAtTicks, prime);
        return hash;
    }

    private TransactionReceipt RecordInternal(
        long transactionId,
        long batchId,
        long startLsn,
        long commitLsn,
        int payloadBytes,
        ReceiptStatus status,
        long recordedAtTicks)
    {
        lock (_gate)
        {
            if (_receipts.TryGetValue(transactionId, out TransactionReceipt? existing))
            {
                if (existing.Status == status && existing.CommitLsn == commitLsn && existing.BatchId == batchId)
                {
                    return existing;
                }

                throw new InvalidOperationException(
                    $"Conflicting receipt already exists for transaction {transactionId}.");
            }

            if (_receipts.Count >= _maxReceipts)
            {
                EvictOldestFinalizedLocked();
            }

            ulong checksum = ComputeChecksum(
                transactionId,
                batchId,
                startLsn,
                commitLsn,
                payloadBytes,
                status,
                recordedAtTicks);

            TransactionReceipt receipt = new(
                transactionId,
                batchId,
                startLsn,
                commitLsn,
                payloadBytes,
                status,
                recordedAtTicks,
                checksum);

            _receipts[transactionId] = receipt;
            return receipt;
        }
    }

    private void EvictOldestFinalizedLocked()
    {
        TransactionReceipt? oldest = _receipts.Values
            .Where(r => r.Status != ReceiptStatus.InDoubt)
            .OrderBy(r => r.RecordedAtTicks)
            .ThenBy(r => r.CommitLsn)
            .FirstOrDefault();

        if (oldest is null)
        {
            throw new InvalidOperationException(
                "Receipt ledger capacity exhausted by unresolved InDoubt transactions.");
        }

        _receipts.Remove(oldest.TransactionId);
        _prunedCount++;
    }

    private static void ValidateCommon(long transactionId, long startLsn, long endLsn, int payloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transactionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(startLsn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(endLsn);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);
        if (endLsn < startLsn)
        {
            throw new ArgumentException("End LSN cannot be less than start LSN.");
        }
    }

    private static ulong Mix(ulong hash, ulong value, ulong prime)
    {
        for (int shift = 0; shift < 64; shift += 8)
        {
            hash ^= (value >> shift) & 0xFFUL;
            hash *= prime;
        }

        return hash;
    }
}
