using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Verification.WalSuite;
using Xunit;

namespace Strata.Core.Tests.Verification.WalSuite;

public sealed class WalIntegrationSuiteTests
{
    [Fact]
    public void CrashPointFaultInjector_OneShotRuleTriggersExactHitOnly()
    {
        CrashPointFaultInjector injector = new();
        injector.RegisterRule(new FaultInjectionRule(WalCrashPhase.BeforeFsync, TriggerOnHit: 2, OneShot: true));

        injector.Checkpoint(WalCrashPhase.BeforeFsync);
        WalCrashPointException ex = Assert.Throws<WalCrashPointException>(
            () => injector.Checkpoint(WalCrashPhase.BeforeFsync));
        injector.Checkpoint(WalCrashPhase.BeforeFsync);

        Assert.Equal(WalCrashPhase.BeforeFsync, ex.Phase);
        Assert.Equal(2, ex.HitCount);
        Assert.Equal(3, injector.GetHitCount(WalCrashPhase.BeforeFsync));
        Assert.Single(injector.GetTriggeredEvents());
    }

    [Fact]
    public void CrashPointFaultInjector_ValidatesRuleArgumentsAndSiteScoping()
    {
        CrashPointFaultInjector injector = new();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            injector.RegisterRule(new FaultInjectionRule(WalCrashPhase.AfterAppend, TriggerOnHit: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            injector.RegisterRule(new FaultInjectionRule(WalCrashPhase.AfterAppend, TriggerOnHit: 1, Probability: 1.5)));

        int ruleId = injector.RegisterRule(
            new FaultInjectionRule(WalCrashPhase.AfterAppend, TriggerOnHit: 1, OneShot: true, SiteId: "wal-writer-a"));

        injector.Checkpoint(WalCrashPhase.AfterAppend, "wal-writer-b");
        Assert.True(injector.RemoveRule(ruleId));
        Assert.False(injector.RemoveRule(ruleId));
    }

    [Fact]
    public void TornWriteWalHarness_RoundTripAndTruncateTailRecovery()
    {
        TornWriteWalHarness harness = new();
        List<TornWalFrame> frames =
        [
            new(1, 10, 1, Encoding.UTF8.GetBytes("BEGIN")),
            new(2, 10, 2, Encoding.UTF8.GetBytes("SET a=1")),
            new(3, 10, 3, Encoding.UTF8.GetBytes("COMMIT"))
        ];

        byte[] raw = harness.SerializeLog(frames);
        TornWriteRecoveryResult clean = harness.Recover(raw);
        Assert.False(clean.TornFrameDetected);
        Assert.Equal(3, clean.RecoveredFrames.Count);
        Assert.True(harness.VerifyPrefixIntegrity(frames, clean));

        byte[] torn = harness.InjectTornWrite(raw, TornWriteMode.TruncateTail, frameIndex: 2, parameter: 12);
        TornWriteRecoveryResult recovered = harness.Recover(torn);
        Assert.True(recovered.TornFrameDetected);
        Assert.Equal(2, recovered.RecoveredFrames.Count);
        Assert.Equal(2, recovered.LastValidLsn);
        Assert.True(harness.VerifyPrefixIntegrity(frames, recovered));
    }

    [Fact]
    public void TornWriteWalHarness_DetectsBitFlipMagicAndLengthCorruption()
    {
        TornWriteWalHarness harness = new();
        List<TornWalFrame> frames =
        [
            new(10, 1, 2, Encoding.UTF8.GetBytes("alpha")),
            new(11, 1, 2, Encoding.UTF8.GetBytes("bravo"))
        ];

        byte[] raw = harness.SerializeLog(frames);

        byte[] flipped = harness.InjectTornWrite(raw, TornWriteMode.BitFlip, frameIndex: 1, parameter: 10);
        Assert.True(harness.Recover(flipped).TornFrameDetected);

        byte[] badMagic = harness.InjectTornWrite(raw, TornWriteMode.CorruptMagic, frameIndex: 0, parameter: 0);
        TornWriteRecoveryResult magicRes = harness.Recover(badMagic);
        Assert.True(magicRes.TornFrameDetected);
        Assert.Empty(magicRes.RecoveredFrames);

        byte[] badLen = harness.InjectTornWrite(raw, TornWriteMode.CorruptLength, frameIndex: 1, parameter: 500);
        Assert.True(harness.Recover(badLen).TornFrameDetected);
    }

    [Fact]
    public void CheckpointReplayScenario_ReplaysFuzzyCheckpointWithRedoAndUndo()
    {
        CheckpointReplayScenario scenario = new();
        long tx1 = scenario.BeginTx();
        scenario.Write(tx1, "k1", "v1");
        scenario.CommitTx(tx1);

        long tx2 = scenario.BeginTx();
        scenario.Write(tx2, "k2", "in-flight-before-ckpt");
        scenario.Write(tx2, "k1", "uncommitted-overwrite");

        long tx3 = scenario.BeginTx();
        scenario.Write(tx3, "k3", "committed-after-ckpt");

        scenario.WriteFuzzyCheckpoint();

        scenario.Write(tx2, "k4", "still-uncommitted");
        scenario.CommitTx(tx3);

        long tx4 = scenario.BeginTx();
        scenario.Write(tx4, "k5", "aborted-val");
        scenario.AbortTx(tx4);

        CheckpointReplayReport report = scenario.SimulateCrashAndReplay();
        Assert.True(report.MatchesExpected);
        Assert.Empty(report.Mismatches);
        Assert.Equal("v1", report.FinalState["k1"]);
        Assert.Equal("committed-after-ckpt", report.FinalState["k3"]);
        Assert.False(report.FinalState.ContainsKey("k2"));
        Assert.False(report.FinalState.ContainsKey("k4"));
        Assert.False(report.FinalState.ContainsKey("k5"));
        Assert.Contains(tx2, report.RolledBackActiveTxIds);
    }

    [Fact]
    public void MultiTxInterleaveRunner_DetectsDeadlockCycleAndDirtyReads()
    {
        List<InterleaveStep> deadlockSchedule =
        [
            new(1, InterleaveOpKind.Begin),
            new(2, InterleaveOpKind.Begin),
            new(1, InterleaveOpKind.Write, "A", "1"),
            new(2, InterleaveOpKind.Write, "B", "2"),
            new(1, InterleaveOpKind.Write, "B", "1b"),
            new(2, InterleaveOpKind.Write, "A", "2a"),
            new(1, InterleaveOpKind.Commit)
        ];

        MultiTxInterleaveRunner strictRunner = new(strictTwoPhaseLocking: true);
        InterleaveRunResult deadlockResult = strictRunner.Run(deadlockSchedule);
        Assert.Contains(2, deadlockResult.DeadlockedTxIds);
        Assert.Contains(2, deadlockResult.AbortedTxIds);
        Assert.Contains(1, deadlockResult.CommittedTxIds);
        Assert.Equal("1", deadlockResult.FinalState["A"]);

        List<InterleaveStep> dirtySchedule =
        [
            new(1, InterleaveOpKind.Begin),
            new(2, InterleaveOpKind.Begin),
            new(1, InterleaveOpKind.Write, "X", "dirty"),
            new(2, InterleaveOpKind.Read, "X"),
            new(1, InterleaveOpKind.Abort),
            new(2, InterleaveOpKind.Commit)
        ];

        MultiTxInterleaveRunner relaxedRunner = new(strictTwoPhaseLocking: false);
        InterleaveRunResult dirtyResult = relaxedRunner.Run(dirtySchedule);
        Assert.Contains(dirtyResult.Anomalies, a => a.Contains("dirty_read", StringComparison.Ordinal));
    }

    [Fact]
    public void SavepointNestingScenario_SupportsNestedRollbackShadowingAndReplay()
    {
        SavepointNestingScenario scenario = new();
        scenario.Begin();
        scenario.Write("a", "1");
        scenario.CreateSavepoint("s1");
        scenario.Write("b", "2");
        scenario.CreateSavepoint("s1");
        scenario.Write("c", "3");
        scenario.CreateSavepoint("s2");
        scenario.Write("d", "4");

        int undoneInner = scenario.RollbackToSavepoint("s1");
        Assert.Equal(2, undoneInner);
        Assert.Equal(2, scenario.CurrentNestingDepth);

        scenario.Write("e", "5");
        scenario.ReleaseSavepoint("s1");
        Assert.Equal(1, scenario.CurrentNestingDepth);

        scenario.Commit();

        SavepointVerificationResult verified = scenario.VerifyByReplay();
        Assert.True(verified.IsValid);
        Assert.Equal(3, verified.MaxNestingDepth);
        Assert.Equal("1", verified.FinalState["a"]);
        Assert.Equal("2", verified.FinalState["b"]);
        Assert.Equal("5", verified.FinalState["e"]);
        Assert.False(verified.FinalState.ContainsKey("c"));
        Assert.False(verified.FinalState.ContainsKey("d"));
        Assert.Throws<InvalidOperationException>(() => scenario.ReleaseSavepoint("missing"));
    }
}
