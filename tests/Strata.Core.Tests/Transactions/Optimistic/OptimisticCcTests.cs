using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;
using Strata.Core.Transactions.Optimistic;
using Xunit;

namespace Strata.Core.Tests.Transactions.Optimistic;

public sealed class OptimisticCcTests
{
    private sealed class ManualClock
    {
        public ManualClock(DateTimeOffset initialUtc)
        {
            UtcNow = initialUtc;
        }

        public DateTimeOffset UtcNow { get; private set; }

        public DateTimeOffset Now() => UtcNow;

        public void Advance(TimeSpan delta) => UtcNow += delta;
    }

    [Fact]
    public void OptimisticValidationCoordinator_DetectsReadWriteWriteWritePhantomAndDriftInBackwardMode()
    {
        OptimisticValidationCoordinator coordinator = new(OptimisticValidationMode.Backward);
        OccTargetId acct1 = OccTargetId.ForRow("accounts", 1);
        OccTargetId acct2 = OccTargetId.ForRow("accounts", 2);
        OccTargetId acct3 = OccTargetId.ForRow("accounts", 3);

        coordinator.SeedCommittedVersion(acct1, version: 1, valueTag: "bal=100");
        coordinator.SeedCommittedVersion(acct2, version: 1, valueTag: "bal=200");

        OptimisticTxSnapshot t1 = coordinator.BeginTransaction(workloadTag: "transfer-a");
        OptimisticTxSnapshot t2 = coordinator.BeginTransaction(workloadTag: "transfer-b");

        Assert.Equal(1L, coordinator.RecordRead(t1.TransactionId, acct1));
        Assert.Equal(1L, coordinator.RecordRead(t2.TransactionId, acct1));

        coordinator.RecordWrite(t2.TransactionId, acct1, valueTag: "bal=150", expectedBaseVersion: 1);
        OptimisticValidationResult t2Result = coordinator.ValidateAndCommit(t2.TransactionId);
        Assert.True(t2Result.Committed);
        Assert.True(t2Result.CommitTimestamp.HasValue);
        Assert.Equal(2L, t2Result.CommitTimestamp.Value);

        Assert.Equal(1L, coordinator.RecordRead(t1.TransactionId, acct1));
        OptimisticValidationResult dryRun = coordinator.ValidateOnly(t1.TransactionId);
        Assert.False(dryRun.IsValid);
        Assert.False(dryRun.Committed);
        Assert.Contains(dryRun.Conflicts, static c => c.Kind == OccConflictKind.SnapshotDrift);
        Assert.Contains(dryRun.Conflicts, static c => c.Kind == OccConflictKind.ReadWrite);

        coordinator.RecordWrite(t1.TransactionId, acct2, valueTag: "bal=250");
        StrataStorageException conflictEx = Assert.Throws<StrataStorageException>(
            () => coordinator.ValidateAndCommitOrThrow(t1.TransactionId));
        Assert.Equal("ST4101", conflictEx.Code);

        Assert.True(coordinator.TryGetCommittedVersion(acct2, out CommittedVersionEntry? acct2Entry));
        Assert.Equal(1L, acct2Entry.Version);
        Assert.True(coordinator.TryGetTransactionSnapshot(t1.TransactionId, out OptimisticTxSnapshot? t1Final));
        Assert.Equal(OptimisticTxState.Aborted, t1Final.State);

        OptimisticTxSnapshot rangeReader = coordinator.BeginTransaction();
        _ = coordinator.RecordRangeRead(rangeReader.TransactionId, "accounts", minRowKey: 10, maxRowKey: 50);

        OptimisticTxSnapshot outsideWriter = coordinator.BeginTransaction();
        coordinator.RecordWrite(outsideWriter.TransactionId, OccTargetId.ForRow("accounts", 100), valueTag: "new");
        Assert.True(coordinator.ValidateAndCommit(outsideWriter.TransactionId).Committed);
        Assert.True(coordinator.ValidateOnly(rangeReader.TransactionId).IsValid);

        OptimisticTxSnapshot phantomWriter = coordinator.BeginTransaction();
        coordinator.RecordWrite(phantomWriter.TransactionId, OccTargetId.ForRow("accounts", 25), valueTag: "phantom");
        Assert.True(coordinator.ValidateAndCommit(phantomWriter.TransactionId).Committed);

        OptimisticValidationResult phantomResult = coordinator.ValidateAndCommit(rangeReader.TransactionId);
        Assert.False(phantomResult.Committed);
        Assert.Single(phantomResult.Conflicts);
        Assert.Equal(OccConflictKind.PhantomRange, phantomResult.Conflicts[0].Kind);

        OptimisticTxSnapshot ww1 = coordinator.BeginTransaction();
        OptimisticTxSnapshot ww2 = coordinator.BeginTransaction();
        coordinator.RecordWrite(ww1.TransactionId, acct3, valueTag: "v1");
        coordinator.RecordDelete(ww2.TransactionId, acct3);
        Assert.True(coordinator.ValidateAndCommit(ww1.TransactionId).Committed);
        OptimisticValidationResult ww2Result = coordinator.ValidateAndCommit(ww2.TransactionId);
        Assert.False(ww2Result.Committed);
        Assert.Equal(OccConflictKind.WriteWrite, ww2Result.Conflicts[0].Kind);
    }

    [Fact]
    public void OptimisticValidationCoordinator_SupportsForwardHybridPruningReadOnlyAndErrors()
    {
        OptimisticValidationCoordinator forwardPoison = new(
            OptimisticValidationMode.Forward,
            ForwardConflictResolution.PoisonActiveReaders);

        OccTargetId itemKey = OccTargetId.ForRow("inventory", 7);
        forwardPoison.SeedCommittedVersion(itemKey, version: 1, valueTag: "qty=10");

        OptimisticTxSnapshot reader = forwardPoison.BeginTransaction();
        OptimisticTxSnapshot writer = forwardPoison.BeginTransaction();
        _ = forwardPoison.RecordRead(reader.TransactionId, itemKey);
        forwardPoison.RecordWrite(writer.TransactionId, itemKey, valueTag: "qty=8");
        Assert.True(forwardPoison.TryGetBufferedWrite(writer.TransactionId, itemKey, out OccWriteEntry? buffered));
        Assert.False(buffered.IsDelete);

        OptimisticValidationResult writerCommit = forwardPoison.ValidateAndCommit(writer.TransactionId);
        Assert.True(writerCommit.Committed);
        Assert.Single(writerCommit.PoisonedActiveTransactions);
        Assert.Equal(reader.TransactionId, writerCommit.PoisonedActiveTransactions[0]);

        Assert.True(forwardPoison.TryGetTransactionSnapshot(reader.TransactionId, out OptimisticTxSnapshot? poisonedSnap));
        Assert.Equal(OptimisticTxState.Poisoned, poisonedSnap.State);

        OptimisticValidationResult readerCommit = forwardPoison.ValidateAndCommit(reader.TransactionId);
        Assert.False(readerCommit.Committed);
        Assert.Equal(OccConflictKind.ReadWrite, readerCommit.Conflicts[0].Kind);

        OptimisticValidationCoordinator forwardAbortWriter = new(
            OptimisticValidationMode.Hybrid,
            ForwardConflictResolution.AbortCommittingWriter);
        OptimisticTxSnapshot r2 = forwardAbortWriter.BeginTransaction();
        OptimisticTxSnapshot w2 = forwardAbortWriter.BeginTransaction();
        _ = forwardAbortWriter.RecordRead(r2.TransactionId, itemKey);
        forwardAbortWriter.RecordWrite(w2.TransactionId, itemKey, valueTag: "qty=5");
        OptimisticValidationResult w2Fail = forwardAbortWriter.ValidateAndCommit(w2.TransactionId);
        Assert.False(w2Fail.Committed);
        Assert.True(forwardAbortWriter.ValidateAndCommit(r2.TransactionId).Committed);

        OptimisticTxSnapshot ro = forwardPoison.BeginTransaction(isReadOnly: true, workloadTag: "report");
        StrataStorageException roEx = Assert.Throws<StrataStorageException>(
            () => forwardPoison.RecordWrite(ro.TransactionId, itemKey, valueTag: "illegal"));
        Assert.Equal("ST4102", roEx.Code);
        long commitBeforeRo = forwardPoison.GetMetrics().CurrentCommitTimestamp;
        OptimisticValidationResult roCommit = forwardPoison.ValidateAndCommit(ro.TransactionId);
        Assert.True(roCommit.Committed);
        Assert.Equal(commitBeforeRo, forwardPoison.GetMetrics().CurrentCommitTimestamp);

        OptimisticTxSnapshot pinned = forwardPoison.BeginTransaction();
        OptimisticTxSnapshot extra = forwardPoison.BeginTransaction();
        forwardPoison.RecordWrite(extra.TransactionId, OccTargetId.ForRow("inventory", 9), valueTag: "x");
        Assert.True(forwardPoison.ValidateAndCommit(extra.TransactionId).Committed);

        Assert.Equal(1, forwardPoison.PruneCommittedHistory());
        Assert.Equal(1, forwardPoison.GetMetrics().CommittedHistoryCount);
        forwardPoison.AbortTransaction(pinned.TransactionId);
        Assert.Equal(1, forwardPoison.PruneCommittedHistory());
        Assert.Equal(0, forwardPoison.GetMetrics().CommittedHistoryCount);

        StrataStorageException unknownEx = Assert.Throws<StrataStorageException>(
            () => forwardPoison.AbortTransaction(99999));
        Assert.Equal("ST4103", unknownEx.Code);
        StrataStorageException closedEx = Assert.Throws<StrataStorageException>(
            () => forwardPoison.RecordRead(ro.TransactionId, itemKey));
        Assert.Equal("ST4105", closedEx.Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new OptimisticValidationCoordinator(maxCommittedHistoryEntries: 0); });
    }

    [Fact]
    public void WriteSetConflictChecker_HandlesColumnMasksBloomFastPathTableWideAndPairwise()
    {
        WriteSetConflictChecker columnChecker = new(
            enableColumnMaskGranularity: true,
            enableSignatureFastPath: true,
            treatBlindWriteOverlapAsConflict: true);

        ulong nameCol = WriteSetConflictChecker.BuildColumnMask(0, 1);
        ulong statusCol = WriteSetConflictChecker.BuildColumnMask(2);
        ulong emailCol = WriteSetConflictChecker.BuildColumnMask(3);

        OccTransactionFootprint disjointReader = new(
            TransactionId: 10,
            StartTimestamp: 1,
            CommitTimestamp: null,
            ReadSet: [new OccReadEntry(OccTargetId.ForRow("users", 42), ObservedVersion: 1, ColumnMask: nameCol)],
            WriteSet: Array.Empty<OccWriteEntry>(),
            RangeReads: Array.Empty<OccRangePredicate>());

        OccTransactionFootprint colDisjointCommit = new(
            TransactionId: 11,
            StartTimestamp: 1,
            CommitTimestamp: 2,
            ReadSet: Array.Empty<OccReadEntry>(),
            WriteSet: [new OccWriteEntry(OccTargetId.ForRow("users", 42), ColumnMask: statusCol)],
            RangeReads: Array.Empty<OccRangePredicate>());

        OccTransactionFootprint rowDisjointCommit = new(
            TransactionId: 12,
            StartTimestamp: 1,
            CommitTimestamp: 3,
            ReadSet: Array.Empty<OccReadEntry>(),
            WriteSet: [new OccWriteEntry(OccTargetId.ForRow("users", 999), ColumnMask: nameCol)],
            RangeReads: Array.Empty<OccRangePredicate>());

        OccConflictCheckReport fastAndColReport = columnChecker.CheckBackwardValidation(
            disjointReader,
            [colDisjointCommit, rowDisjointCommit]);
        Assert.False(fastAndColReport.HasConflicts);
        Assert.Empty(fastAndColReport.Conflicts);
        Assert.Equal(1, fastAndColReport.FastPathSignatureSkips);
        Assert.Equal(1, fastAndColReport.ExactComparisons);

        WriteSetConflictChecker rowLevelChecker = new(enableColumnMaskGranularity: false, enableSignatureFastPath: true);
        OccConflictCheckReport rowLevelReport = rowLevelChecker.CheckBackwardValidation(
            disjointReader,
            [colDisjointCommit]);
        Assert.True(rowLevelReport.HasConflicts);
        Assert.Single(rowLevelReport.Conflicts);
        Assert.Equal(OccConflictKind.ReadWrite, rowLevelReport.Conflicts[0].Kind);

        OccTransactionFootprint tableWideWriter = new(
            TransactionId: 13,
            StartTimestamp: 1,
            CommitTimestamp: 4,
            ReadSet: Array.Empty<OccReadEntry>(),
            WriteSet: [new OccWriteEntry(OccTargetId.ForTable("USERS"), ColumnMask: nameCol | emailCol)],
            RangeReads: Array.Empty<OccRangePredicate>());

        OccConflictCheckReport tableWideReport = columnChecker.CheckBackwardValidation(
            disjointReader,
            [tableWideWriter]);
        Assert.True(tableWideReport.HasConflicts);
        Assert.Single(tableWideReport.Conflicts);
        Assert.Equal(OccConflictKind.TableLevelConflict, tableWideReport.Conflicts[0].Kind);

        OccTransactionFootprint txA = new(
            20, 5, null,
            [new OccReadEntry(OccTargetId.ForRow("orders", 1), 1, nameCol)],
            [new OccWriteEntry(OccTargetId.ForRow("orders", 2), statusCol)],
            Array.Empty<OccRangePredicate>());
        OccTransactionFootprint txB = new(
            21, 5, null,
            [new OccReadEntry(OccTargetId.ForRow("orders", 2), 1, statusCol)],
            [new OccWriteEntry(OccTargetId.ForRow("orders", 1), nameCol)],
            Array.Empty<OccRangePredicate>());

        IReadOnlyList<OccConflictDetail> pairwise = columnChecker.CheckPairwise(txA, txB);
        Assert.Equal(2, pairwise.Count);
    }

    [Fact]
    public void WriteSetConflictChecker_ResolvesCommitBatchTracksStatsAndValidatesInputs()
    {
        WriteSetConflictChecker checker = new(treatBlindWriteOverlapAsConflict: false);
        ulong col0 = WriteSetConflictChecker.BuildColumnMask(0);

        OccTransactionFootprint oldest = new(
            100, 1, null,
            Array.Empty<OccReadEntry>(),
            [new OccWriteEntry(OccTargetId.ForRow("ledger", 1), col0, ExpectedBaseVersion: 1)],
            Array.Empty<OccRangePredicate>());

        OccTransactionFootprint conflictingYounger = new(
            101, 2, null,
            Array.Empty<OccReadEntry>(),
            [new OccWriteEntry(OccTargetId.ForRow("ledger", 1), col0, ExpectedBaseVersion: 1)],
            Array.Empty<OccRangePredicate>());

        OccTransactionFootprint independent = new(
            102, 2, null,
            [new OccReadEntry(OccTargetId.ForRow("ledger", 2), 1, col0)],
            [new OccWriteEntry(OccTargetId.ForRow("ledger", 3), col0, ExpectedBaseVersion: 1)],
            Array.Empty<OccRangePredicate>());

        OccBatchResolutionResult resolution = checker.ResolveCommitBatch([conflictingYounger, independent, oldest]);
        Assert.Equal([100L, 102L], resolution.CommittedOrder);
        Assert.Single(resolution.AbortedTransactions);
        Assert.Equal(101L, resolution.AbortedTransactions[0]);
        Assert.True(resolution.ConflictsByTransaction.ContainsKey(101L));
        Assert.Equal(OccConflictKind.WriteWrite, resolution.ConflictsByTransaction[101L][0].Kind);

        ConflictCheckerStats stats = checker.GetStats();
        Assert.Equal(1L, stats.TotalChecks);
        Assert.Equal(1L, stats.TotalWriteWriteConflicts);
        checker.ResetStats();
        Assert.Equal(0L, checker.GetStats().TotalChecks);

        Assert.Throws<ArgumentException>(() => checker.ResolveCommitBatch([oldest, oldest]));
        Assert.Throws<ArgumentOutOfRangeException>(() => WriteSetConflictChecker.BuildColumnMask(64));
        Assert.Throws<ArgumentException>(() => WriteSetConflictChecker.BuildColumnMask());
        Assert.Throws<ArgumentException>(() => OccTargetId.ForRow("   ", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OccRangePredicate("orders", minRowKey: 50, maxRowKey: 10, observedGeneration: 0));
    }

    [Fact]
    public void RetryBackoffPolicy_ComputesExponentialJitterBudgetsAndAdaptiveScaling()
    {
        RetryBackoffPolicy deterministicNone = new(
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(35),
            backoffMultiplier: 2.0,
            jitterStrategy: RetryJitterStrategy.None,
            minExecutionHeadroom: TimeSpan.FromMilliseconds(5));

        RetryDecision d1 = deterministicNone.EvaluateRetry(1, RetryableFailureReason.SerializationConflict);
        RetryDecision d2 = deterministicNone.EvaluateRetry(2, RetryableFailureReason.WriteWriteConflict);
        RetryDecision d3 = deterministicNone.EvaluateRetry(3, RetryableFailureReason.DeadlockVictim);
        RetryDecision d4 = deterministicNone.EvaluateRetry(4, RetryableFailureReason.SerializationConflict);

        Assert.True(d1.ShouldRetry);
        Assert.Equal(TimeSpan.FromMilliseconds(10), d1.Delay);
        Assert.Equal(TimeSpan.FromMilliseconds(20), d2.Delay);
        Assert.Equal(TimeSpan.FromMilliseconds(35), d3.Delay);
        Assert.False(d4.ShouldRetry);

        RetryDecision nonRetryable = deterministicNone.EvaluateRetry(1, RetryableFailureReason.TransactionTimedOut);
        Assert.False(nonRetryable.ShouldRetry);
        Assert.False(RetryBackoffPolicy.IsRetryableReason(RetryableFailureReason.PermanentError));

        RetryDecision budgetRejected = deterministicNone.EvaluateRetry(
            failedAttemptNumber: 2,
            RetryableFailureReason.SerializationConflict,
            remainingBudget: TimeSpan.FromMilliseconds(22));
        Assert.False(budgetRejected.ShouldRetry);

        RetryBackoffPolicy equalJitterA = new(
            maxRetries: 4,
            baseDelay: TimeSpan.FromMilliseconds(20),
            maxDelay: TimeSpan.FromMilliseconds(500),
            jitterStrategy: RetryJitterStrategy.EqualJitter,
            deterministicSeed: 42UL);
        RetryBackoffPolicy equalJitterB = new(
            maxRetries: 4,
            baseDelay: TimeSpan.FromMilliseconds(20),
            maxDelay: TimeSpan.FromMilliseconds(500),
            jitterStrategy: RetryJitterStrategy.EqualJitter,
            deterministicSeed: 42UL);

        IReadOnlyList<RetryScheduleStep> schedBefore = equalJitterA.BuildProjectedSchedule(
            RetryableFailureReason.SerializationConflict,
            totalBudget: TimeSpan.FromSeconds(1));
        Assert.Equal(4, schedBefore.Count);
        Assert.Equal(0L, equalJitterA.GetMetrics().TotalEvaluations);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            RetryDecision a = equalJitterA.EvaluateRetry(attempt, RetryableFailureReason.SerializationConflict);
            RetryDecision b = equalJitterB.EvaluateRetry(attempt, RetryableFailureReason.SerializationConflict);
            Assert.Equal(a.Delay, b.Delay);
            Assert.InRange(a.Delay.TotalMilliseconds, schedBefore[attempt - 1].UnjitteredCapDelay.TotalMilliseconds * 0.5, schedBefore[attempt - 1].UnjitteredCapDelay.TotalMilliseconds);
        }

        RetryBackoffPolicy decorrelated = new(
            maxRetries: 4,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(100),
            jitterStrategy: RetryJitterStrategy.DecorrelatedJitter,
            adaptiveContentionScaling: true,
            deterministicSeed: 777UL);

        for (int i = 0; i < 6; i++)
        {
            decorrelated.RecordAttemptOutcome(succeeded: false, RetryableFailureReason.SerializationConflict, wasRetryAttempt: true);
        }
        decorrelated.RecordAttemptOutcome(succeeded: true, wasRetryAttempt: true);

        RetryDecision scaled = decorrelated.EvaluateRetry(
            1,
            RetryableFailureReason.SerializationConflict,
            previousDelay: TimeSpan.FromMilliseconds(20));
        Assert.True(scaled.ShouldRetry);
        Assert.True(scaled.EffectiveMultiplierApplied > 1.0);
        Assert.InRange(scaled.Delay.TotalMilliseconds, 10.0, 100.0);

        RetryPolicyMetrics metrics = decorrelated.GetMetrics();
        Assert.Equal(1L, metrics.TotalSucceededAfterRetry);
        Assert.Equal(6L, metrics.FailureCountsByReason[RetryableFailureReason.SerializationConflict]);
        decorrelated.ResetMetrics();
        Assert.Equal(0L, decorrelated.GetMetrics().TotalEvaluations);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new RetryBackoffPolicy(maxRetries: -1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new RetryBackoffPolicy(baseDelay: TimeSpan.Zero); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new RetryBackoffPolicy(baseDelay: TimeSpan.FromSeconds(2), maxDelay: TimeSpan.FromSeconds(1)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new RetryBackoffPolicy(backoffMultiplier: 0.5); });
        Assert.Throws<ArgumentOutOfRangeException>(() => deterministicNone.EvaluateRetry(0, RetryableFailureReason.SerializationConflict));
    }

    [Fact]
    public void TransactionTimeoutWatchdog_EnforcesLayeredBudgetsWarningsAndEviction()
    {
        ManualClock clock = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        TransactionTimeoutBudget defaultBudget = new(
            transactionTimeout: TimeSpan.FromSeconds(30),
            idleInTransactionTimeout: TimeSpan.FromSeconds(10),
            statementTimeout: TimeSpan.FromSeconds(5),
            validationTimeout: TimeSpan.FromSeconds(3));

        TransactionTimeoutWatchdog watchdog = new(
            defaultBudget,
            clock.Now,
            killTransactionOnStatementTimeout: false,
            autoEvictKilledTransactions: true,
            maxViolationHistory: 10);

        watchdog.RegisterTransaction(1, sessionTag: "app-worker-1");
        watchdog.BeginStatement(1, "UPDATE orders SET total = 50");

        clock.Advance(TimeSpan.FromSeconds(4));
        IReadOnlyList<TimeoutApproachingWarning> warnings = watchdog.FindApproachingTimeouts(0.75);
        Assert.Single(warnings);
        Assert.Equal(TimeoutBreachKind.StatementTimeoutExceeded, warnings[0].NearestLimitKind);
        Assert.True(warnings[0].UtilizationRatio >= 0.80);

        clock.Advance(TimeSpan.FromSeconds(2));
        IReadOnlyList<TimeoutViolationRecord> stmtSweep = watchdog.SweepExpiredTransactions();
        Assert.Single(stmtSweep);
        Assert.Equal(TimeoutBreachKind.StatementTimeoutExceeded, stmtSweep[0].BreachKind);
        Assert.Equal(WatchdogEnforcementAction.CancelStatement, stmtSweep[0].ActionTaken);

        Assert.True(watchdog.TryGetActiveTransaction(1, out TrackedTransactionInfo? infoAfterCancel));
        Assert.Equal(TxExecutionPhase.IdleInTransaction, infoAfterCancel.Phase);

        clock.Advance(TimeSpan.FromSeconds(6));
        watchdog.RecordHeartbeat(1);
        Assert.Empty(watchdog.SweepExpiredTransactions());

        clock.Advance(TimeSpan.FromSeconds(10));
        IReadOnlyList<TimeoutViolationRecord> idleSweep = watchdog.SweepExpiredTransactions();
        Assert.Single(idleSweep);
        Assert.Equal(TimeoutBreachKind.IdleInTransactionExceeded, idleSweep[0].BreachKind);
        Assert.Equal(WatchdogEnforcementAction.KillTransaction, idleSweep[0].ActionTaken);
        Assert.False(watchdog.TryGetActiveTransaction(1, out _));
        Assert.True(watchdog.WasKilledByWatchdog(1, out TimeoutViolationRecord? killRecord));
        Assert.Equal(TimeoutBreachKind.IdleInTransactionExceeded, killRecord.BreachKind);

        StrataStorageException killedEx = Assert.Throws<StrataStorageException>(
            () => watchdog.EnsureWithinBudgetOrThrow(1));
        Assert.Equal("ST4104", killedEx.Code);

        watchdog.RegisterTransaction(2, sessionTag: "validator-tx");
        watchdog.TransitionPhase(2, TxExecutionPhase.Validating);
        clock.Advance(TimeSpan.FromSeconds(4));
        TimeoutViolationRecord? valBreach = watchdog.EvaluateTransaction(2);
        Assert.NotNull(valBreach);
        Assert.Equal(TimeoutBreachKind.ValidationTimeoutExceeded, valBreach.BreachKind);
        Assert.Throws<StrataStorageException>(() => watchdog.EnsureWithinBudgetOrThrow(2));

        watchdog.RegisterTransaction(3, sessionTag: "healthy-tx");
        clock.Advance(TimeSpan.FromSeconds(2));
        TimeSpan completedElapsed = watchdog.CompleteTransaction(3);
        Assert.Equal(TimeSpan.FromSeconds(2), completedElapsed);

        WatchdogMetricsSnapshot metrics = watchdog.GetMetrics();
        Assert.Equal(0, metrics.ActiveCount);
        Assert.Equal(1L, metrics.TotalCompletedNormally);
        Assert.Equal(1L, metrics.TotalStatementsCancelled);
        Assert.Equal(1L, metrics.TotalTransactionsKilled);
        Assert.Equal(3L, metrics.TotalViolationsDetected);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new TransactionTimeoutBudget(TimeSpan.Zero, null, null); });
        Assert.Throws<ArgumentOutOfRangeException>(() => watchdog.FindApproachingTimeouts(1.5));
        StrataStorageException missingEx = Assert.Throws<StrataStorageException>(() => watchdog.CompleteTransaction(888));
        Assert.Equal("ST4103", missingEx.Code);
    }

    [Fact]
    public void LongTxDiagnosticAlert_EvaluatesSeverityHorizonLagCooldownEscalationAndResolution()
    {
        ManualClock clock = new(new DateTimeOffset(2026, 12, 21, 13, 0, 0, TimeSpan.Zero));
        TxDiagnosticThresholds thresholds = new(
            warningAge: TimeSpan.FromSeconds(30),
            criticalAge: TimeSpan.FromMinutes(2),
            emergencyAge: TimeSpan.FromMinutes(10),
            idleSnapshotWarningAge: TimeSpan.FromSeconds(15),
            commitLagWarningThreshold: 500,
            commitLagCriticalThreshold: 5_000,
            largeWriteSetThreshold: 200,
            alertCooldown: TimeSpan.FromSeconds(60));

        LongTxDiagnosticAlert alertEngine = new(thresholds, clock.Now);
        DateTimeOffset t0 = clock.UtcNow;

        clock.Advance(TimeSpan.FromSeconds(35));
        ActiveTxDiagnosticSample idleBlocker = new(
            TransactionId: 10,
            SessionTag: "bi-export",
            SnapshotStartTimestamp: 100,
            OpenedAtUtc: t0,
            LastActivityUtc: t0,
            IsReadOnly: true,
            IsCurrentlyExecuting: false,
            ReadSetSize: 50,
            WriteSetSize: 0,
            HeldLockCount: 2,
            CurrentStatementSummary: "idle in tx");

        ActiveTxDiagnosticSample healthyFast = new(
            TransactionId: 11,
            SessionTag: "oltp-1",
            SnapshotStartTimestamp: 2_500,
            OpenedAtUtc: clock.UtcNow - TimeSpan.FromSeconds(2),
            LastActivityUtc: clock.UtcNow,
            IsReadOnly: false,
            IsCurrentlyExecuting: true,
            ReadSetSize: 3,
            WriteSetSize: 2,
            HeldLockCount: 0);

        LongTxEvaluationReport r1 = alertEngine.Evaluate(
            [idleBlocker, healthyFast],
            globalLatestCommitTimestamp: 2_600,
            totalDeadVersionsPendingVacuum: 4_000);

        Assert.Single(r1.NewlyEmittedAlerts);
        Assert.Single(r1.ActiveAlerts);
        LongTxAlertRecord blockerAlert = r1.ActiveAlerts[0];
        Assert.Equal(10L, blockerAlert.TransactionId);
        Assert.Equal(LongTxAlertSeverity.Critical, blockerAlert.Severity);
        Assert.True(blockerAlert.IsHorizonBlocker);
        Assert.Equal(4_000L, blockerAlert.EstimatedPinnedVersions);
        Assert.Equal(DiagnosticActionRecommendation.TerminateIdleSession, blockerAlert.Recommendation);
        Assert.True((blockerAlert.Reasons & LongTxAlertReasons.HoldingLocksWhileIdle) != 0);
        Assert.True((blockerAlert.Reasons & LongTxAlertReasons.PinningMvccHorizon) != 0);

        Assert.True(alertEngine.AcknowledgeAlert(10, "DBA contacted reporting owner"));
        clock.Advance(TimeSpan.FromSeconds(10));
        LongTxEvaluationReport r2 = alertEngine.Evaluate([idleBlocker], globalLatestCommitTimestamp: 3_000);
        Assert.Empty(r2.NewlyEmittedAlerts);

        clock.Advance(TimeSpan.FromMinutes(10));
        LongTxEvaluationReport r3 = alertEngine.Evaluate([idleBlocker], globalLatestCommitTimestamp: 12_000);
        Assert.Single(r3.NewlyEmittedAlerts);
        Assert.True(r3.NewlyEmittedAlerts[0].IsEscalation);
        Assert.Equal(LongTxAlertSeverity.Emergency, r3.NewlyEmittedAlerts[0].Severity);
        Assert.Equal(DiagnosticActionRecommendation.ForceRollbackAndReclaim, r3.NewlyEmittedAlerts[0].Recommendation);
        Assert.False(r3.NewlyEmittedAlerts[0].IsAcknowledged);

        string formatted = LongTxDiagnosticAlert.FormatReport(r3);
        Assert.Contains("Emergency", formatted);
        Assert.Contains("bi-export", formatted);

        Assert.Single(alertEngine.GetTopOffenders(5));

        LongTxEvaluationReport r4 = alertEngine.Evaluate(Array.Empty<ActiveTxDiagnosticSample>(), globalLatestCommitTimestamp: 12_100);
        Assert.Empty(r4.ActiveAlerts);
        Assert.Single(r4.NewlyResolved);
        Assert.Equal(LongTxAlertSeverity.Emergency, r4.NewlyResolved[0].PeakSeverity);
        Assert.Single(alertEngine.GetResolutionHistory());

        Assert.Throws<ArgumentException>(() => alertEngine.AcknowledgeAlert(10, " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => alertEngine.Evaluate([idleBlocker], globalLatestCommitTimestamp: 50));
        Assert.Throws<ArgumentException>(() => alertEngine.Evaluate([idleBlocker, idleBlocker], globalLatestCommitTimestamp: 5_000));
    }

    [Fact]
    public void OptimisticCcPipeline_IntegratesValidationRetryWatchdogAndDiagnosticAlerts()
    {
        ManualClock clock = new(new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero));
        OptimisticValidationCoordinator occ = new(OptimisticValidationMode.Backward);
        RetryBackoffPolicy retryPolicy = new(
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(25),
            maxDelay: TimeSpan.FromMilliseconds(200),
            jitterStrategy: RetryJitterStrategy.None);
        TransactionTimeoutWatchdog watchdog = new(
            new TransactionTimeoutBudget(
                transactionTimeout: TimeSpan.FromSeconds(15),
                idleInTransactionTimeout: TimeSpan.FromSeconds(5),
                statementTimeout: TimeSpan.FromSeconds(3)),
            clock.Now);
        LongTxDiagnosticAlert diagnostic = new(
            new TxDiagnosticThresholds(
                warningAge: TimeSpan.FromSeconds(4),
                criticalAge: TimeSpan.FromSeconds(10),
                emergencyAge: TimeSpan.FromSeconds(20),
                idleSnapshotWarningAge: TimeSpan.FromSeconds(3)),
            clock.Now);

        OccTargetId hotRow = OccTargetId.ForRow("balances", 1);
        occ.SeedCommittedVersion(hotRow, 1, "100");

        OptimisticTxSnapshot stalled = occ.BeginTransaction(isReadOnly: true, workloadTag: "long-analytic");
        watchdog.RegisterTransaction(stalled.TransactionId, sessionTag: stalled.WorkloadTag);
        _ = occ.RecordRead(stalled.TransactionId, hotRow);

        OptimisticTxSnapshot attempt1 = occ.BeginTransaction(workloadTag: "checkout");
        watchdog.RegisterTransaction(attempt1.TransactionId, sessionTag: attempt1.WorkloadTag);
        watchdog.BeginStatement(attempt1.TransactionId, "read-balance");
        _ = occ.RecordRead(attempt1.TransactionId, hotRow);

        OptimisticTxSnapshot rival = occ.BeginTransaction(workloadTag: "deposit");
        _ = occ.RecordRead(rival.TransactionId, hotRow);
        occ.RecordWrite(rival.TransactionId, hotRow, valueTag: "150", expectedBaseVersion: 1);
        Assert.True(occ.ValidateAndCommit(rival.TransactionId).Committed);

        occ.RecordWrite(attempt1.TransactionId, hotRow, valueTag: "90", expectedBaseVersion: 1);
        OptimisticValidationResult failRes = occ.ValidateAndCommit(attempt1.TransactionId);
        Assert.False(failRes.Committed);
        watchdog.CompleteTransaction(attempt1.TransactionId);

        TimeSpan remainingBudget = TimeSpan.FromSeconds(10);
        RetryDecision retry = retryPolicy.EvaluateRetry(1, RetryableFailureReason.SerializationConflict, remainingBudget);
        Assert.True(retry.ShouldRetry);
        clock.Advance(retry.Delay);
        retryPolicy.RecordAttemptOutcome(succeeded: false, RetryableFailureReason.SerializationConflict);

        OptimisticTxSnapshot attempt2 = occ.BeginTransaction(workloadTag: "checkout-retry");
        watchdog.RegisterTransaction(attempt2.TransactionId, sessionTag: attempt2.WorkloadTag);
        long ver = occ.RecordRead(attempt2.TransactionId, hotRow);
        Assert.Equal(2L, ver);
        occ.RecordWrite(attempt2.TransactionId, hotRow, valueTag: "140", expectedBaseVersion: ver);
        Assert.True(occ.ValidateAndCommit(attempt2.TransactionId).Committed);
        watchdog.CompleteTransaction(attempt2.TransactionId);
        retryPolicy.RecordAttemptOutcome(succeeded: true, wasRetryAttempt: true);

        clock.Advance(TimeSpan.FromSeconds(6));
        IReadOnlyList<TimeoutViolationRecord> swept = watchdog.SweepExpiredTransactions();
        Assert.Single(swept);
        Assert.Equal(stalled.TransactionId, swept[0].TransactionId);

        LongTxEvaluationReport diagReport = diagnostic.Evaluate(
            [
                new ActiveTxDiagnosticSample(
                    stalled.TransactionId,
                    stalled.WorkloadTag,
                    stalled.StartTimestamp,
                    clock.UtcNow - TimeSpan.FromSeconds(6),
                    clock.UtcNow - TimeSpan.FromSeconds(6),
                    IsReadOnly: true,
                    IsCurrentlyExecuting: false,
                    ReadSetSize: 1,
                    WriteSetSize: 0,
                    HeldLockCount: 0)
            ],
            occ.GetMetrics().CurrentCommitTimestamp,
            totalDeadVersionsPendingVacuum: 10);

        Assert.Single(diagReport.ActiveAlerts);
        Assert.Equal(LongTxAlertSeverity.Warning, diagReport.ActiveAlerts[0].Severity);

        occ.AbortTransaction(stalled.TransactionId);
        Assert.Equal(2, occ.PruneCommittedHistory());
    }
}
