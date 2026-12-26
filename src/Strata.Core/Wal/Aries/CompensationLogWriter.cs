using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Aries;

public sealed record UndoChainValidationResult(
    bool IsValid,
    int StepsTraversed,
    int ClrSkipsEncountered,
    long TerminalLsn,
    string? FailureReason);

public sealed record TransactionRollbackOutput(
    long TransactionId,
    IReadOnlyList<AriesLogRecord> GeneratedRecords,
    int OperationsUndone,
    int ClrSkipsFollowed,
    long FinalTransactionLsn);

/// <summary>
/// Gera registros de log de compensação (CLRs) redo-only durante reversões (Rollback / Undo)
/// e percorre cadeias UndoNextLsn para garantir idempotência em quedas durante a recuperação.
/// </summary>
public sealed class CompensationLogWriter
{
    private long _clrsWritten;
    private long _endRecordsWritten;
    private long _clrSkipsFollowed;

    public long TotalClrsWritten => _clrsWritten;
    public long TotalEndRecordsWritten => _endRecordsWritten;
    public long TotalClrSkipsFollowed => _clrSkipsFollowed;

    public AriesLogRecord CreateCompensationRecord(
        long clrLsn,
        long transactionLastLsn,
        AriesLogRecord recordToUndo,
        long? overrideUndoNextLsn = null)
    {
        ArgumentNullException.ThrowIfNull(recordToUndo);
        if (clrLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clrLsn), "CLR LSN must be positive.");
        }
        if (transactionLastLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionLastLsn), "Transaction LastLsn cannot be negative.");
        }
        if (!recordToUndo.IsUndoableOperation)
        {
            throw new StrataStorageException(
                "ST7006",
                $"Registro LSN {recordToUndo.Lsn} do tipo {recordToUndo.Type} não pode ser compensado por CLR.");
        }
        if (!recordToUndo.PageId.IsValid)
        {
            throw new StrataStorageException(
                "ST7006",
                $"Registro undoável LSN {recordToUndo.Lsn} não possui PageId válido.");
        }
        if (clrLsn <= recordToUndo.Lsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(clrLsn),
                $"CLR LSN ({clrLsn}) must exceed recordToUndo LSN ({recordToUndo.Lsn}).");
        }
        if (clrLsn <= transactionLastLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(clrLsn),
                $"CLR LSN ({clrLsn}) must exceed transaction LastLsn ({transactionLastLsn}).");
        }

        long undoNextLsn = overrideUndoNextLsn ?? recordToUndo.PrevLsn;
        if (undoNextLsn < 0 || undoNextLsn >= recordToUndo.Lsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrideUndoNextLsn),
                $"UndoNextLsn ({undoNextLsn}) must be in [0..{recordToUndo.Lsn - 1}].");
        }

        AriesLogRecord clr = AriesLogRecord.CreateClr(
            clrLsn,
            recordToUndo.TransactionId,
            transactionLastLsn,
            recordToUndo.PageId,
            recordToUndo.PageOffset,
            undoNextLsn,
            recordToUndo.BeforeImage);

        _clrsWritten += 1;
        return clr;
    }

    public AriesLogRecord CreateEndRecord(
        long endLsn,
        long transactionId,
        long transactionLastLsn)
    {
        if (endLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(endLsn), "End LSN must be positive.");
        }
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "TransactionId must be positive.");
        }
        if (transactionLastLsn < 0 || endLsn <= transactionLastLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endLsn),
                $"End LSN ({endLsn}) must exceed transaction LastLsn ({transactionLastLsn}).");
        }

        AriesLogRecord end = AriesLogRecord.End(endLsn, transactionId, transactionLastLsn);
        _endRecordsWritten += 1;
        return end;
    }

    public IReadOnlyList<AriesLogRecord> PlanReverseUndoChain(
        long transactionId,
        long startUndoLsn,
        IReadOnlyDictionary<long, AriesLogRecord> logByLsn)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "TransactionId must be positive.");
        }
        if (startUndoLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startUndoLsn), "Start Undo LSN cannot be negative.");
        }
        ArgumentNullException.ThrowIfNull(logByLsn);

        List<AriesLogRecord> plan = new();
        HashSet<long> visited = new();
        long currentLsn = startUndoLsn;

        while (currentLsn > 0)
        {
            if (!visited.Add(currentLsn))
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Ciclo detectado na cadeia de Undo da transação {transactionId} no LSN {currentLsn}.");
            }
            if (!logByLsn.TryGetValue(currentLsn, out AriesLogRecord? record))
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Registro ausente LSN {currentLsn} na cadeia de Undo da transação {transactionId}.");
            }
            if (record.TransactionId != transactionId)
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"LSN {currentLsn} pertence à transação {record.TransactionId}, esperada {transactionId}.");
            }

            if (record.Type == AriesLogRecordType.Begin)
            {
                break;
            }
            if (record.Type == AriesLogRecordType.Clr)
            {
                currentLsn = AdvanceBackwardChecked(record.Lsn, record.UndoNextLsn, transactionId);
                continue;
            }
            if (record.Type == AriesLogRecordType.Abort)
            {
                currentLsn = AdvanceBackwardChecked(record.Lsn, record.PrevLsn, transactionId);
                continue;
            }
            if (record.IsUndoableOperation)
            {
                plan.Add(record);
                currentLsn = AdvanceBackwardChecked(record.Lsn, record.PrevLsn, transactionId);
                continue;
            }

            throw new StrataStorageException(
                "ST7007",
                $"Registro inválido {record.Type} (LSN {record.Lsn}) encontrado durante Undo da transação {transactionId}.");
        }

        return plan;
    }

    public TransactionRollbackOutput RollbackTransaction(
        long transactionId,
        long startUndoLsn,
        long initialTransactionLastLsn,
        Func<long> allocateLsn,
        IReadOnlyDictionary<long, AriesLogRecord> logByLsn,
        Action<AriesLogRecord>? onClrCreated = null)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "TransactionId must be positive.");
        }
        if (startUndoLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startUndoLsn), "Start Undo LSN cannot be negative.");
        }
        if (initialTransactionLastLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTransactionLastLsn), "Initial LastLsn cannot be negative.");
        }
        ArgumentNullException.ThrowIfNull(allocateLsn);
        ArgumentNullException.ThrowIfNull(logByLsn);

        List<AriesLogRecord> generated = new();
        HashSet<long> visited = new();
        long currentLsn = startUndoLsn;
        long txLastLsn = initialTransactionLastLsn;
        int operationsUndone = 0;
        int skipsFollowed = 0;

        while (currentLsn > 0)
        {
            if (!visited.Add(currentLsn))
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Ciclo detectado durante rollback da transação {transactionId} no LSN {currentLsn}.");
            }
            if (!logByLsn.TryGetValue(currentLsn, out AriesLogRecord? record))
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"LSN {currentLsn} ausente durante rollback da transação {transactionId}.");
            }
            if (record.TransactionId != transactionId)
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"LSN {currentLsn} pertence à transação {record.TransactionId}, esperada {transactionId}.");
            }

            if (record.Type == AriesLogRecordType.Begin)
            {
                break;
            }
            if (record.Type == AriesLogRecordType.Clr)
            {
                skipsFollowed += 1;
                _clrSkipsFollowed += 1;
                currentLsn = AdvanceBackwardChecked(record.Lsn, record.UndoNextLsn, transactionId);
                continue;
            }
            if (record.Type == AriesLogRecordType.Abort)
            {
                currentLsn = AdvanceBackwardChecked(record.Lsn, record.PrevLsn, transactionId);
                continue;
            }
            if (!record.IsUndoableOperation)
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Registro {record.Type} (LSN {record.Lsn}) inválido para rollback da transação {transactionId}.");
            }

            long clrLsn = allocateLsn();
            AriesLogRecord clr = CreateCompensationRecord(clrLsn, txLastLsn, record);
            generated.Add(clr);
            onClrCreated?.Invoke(clr);

            txLastLsn = clr.Lsn;
            operationsUndone += 1;
            currentLsn = clr.UndoNextLsn;
        }

        long endLsn = allocateLsn();
        AriesLogRecord endRecord = CreateEndRecord(endLsn, transactionId, txLastLsn);
        generated.Add(endRecord);

        return new TransactionRollbackOutput(
            transactionId,
            generated,
            operationsUndone,
            skipsFollowed,
            endRecord.Lsn);
    }

    public UndoChainValidationResult ValidateUndoChain(
        long transactionId,
        long startUndoLsn,
        IReadOnlyDictionary<long, AriesLogRecord> logByLsn)
    {
        if (transactionId <= 0)
        {
            return new UndoChainValidationResult(false, 0, 0, 0L, "TransactionId deve ser positivo.");
        }
        if (startUndoLsn < 0)
        {
            return new UndoChainValidationResult(false, 0, 0, 0L, "StartUndoLsn não pode ser negativo.");
        }
        ArgumentNullException.ThrowIfNull(logByLsn);

        HashSet<long> visited = new();
        long currentLsn = startUndoLsn;
        int steps = 0;
        int clrSkips = 0;

        while (currentLsn > 0)
        {
            if (!visited.Add(currentLsn))
            {
                return new UndoChainValidationResult(
                    false,
                    steps,
                    clrSkips,
                    currentLsn,
                    $"Ciclo detectado no LSN {currentLsn}.");
            }
            if (!logByLsn.TryGetValue(currentLsn, out AriesLogRecord? record))
            {
                return new UndoChainValidationResult(
                    false,
                    steps,
                    clrSkips,
                    currentLsn,
                    $"Registro LSN {currentLsn} não encontrado.");
            }
            if (record.TransactionId != transactionId)
            {
                return new UndoChainValidationResult(
                    false,
                    steps,
                    clrSkips,
                    currentLsn,
                    $"LSN {currentLsn} pertence à transação {record.TransactionId}.");
            }

            steps += 1;
            if (record.Type == AriesLogRecordType.Begin)
            {
                return new UndoChainValidationResult(true, steps, clrSkips, record.Lsn, null);
            }

            long nextLsn;
            if (record.Type == AriesLogRecordType.Clr)
            {
                clrSkips += 1;
                nextLsn = record.UndoNextLsn;
            }
            else if (record.Type == AriesLogRecordType.Abort || record.IsUndoableOperation)
            {
                nextLsn = record.PrevLsn;
            }
            else
            {
                return new UndoChainValidationResult(
                    false,
                    steps,
                    clrSkips,
                    record.Lsn,
                    $"Tipo {record.Type} inválido na cadeia de Undo.");
            }

            if (nextLsn >= record.Lsn || nextLsn < 0)
            {
                return new UndoChainValidationResult(
                    false,
                    steps,
                    clrSkips,
                    record.Lsn,
                    $"Ponteiro regressivo inválido ({nextLsn}) a partir do LSN {record.Lsn}.");
            }
            currentLsn = nextLsn;
        }

        return new UndoChainValidationResult(true, steps, clrSkips, 0L, null);
    }

    public void ResetCounters()
    {
        _clrsWritten = 0L;
        _endRecordsWritten = 0L;
        _clrSkipsFollowed = 0L;
    }

    private static long AdvanceBackwardChecked(long fromLsn, long nextLsn, long transactionId)
    {
        if (nextLsn < 0 || nextLsn >= fromLsn)
        {
            throw new StrataStorageException(
                "ST7007",
                $"Ponteiro regressivo inválido ({nextLsn}) a partir do LSN {fromLsn} na transação {transactionId}.");
        }
        return nextLsn;
    }
}
