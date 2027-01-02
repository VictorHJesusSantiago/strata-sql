using System;
using System.Collections.Generic;
using System.Threading;
using Strata.Core.Sql.Session;
using Xunit;

namespace Strata.Core.Tests.Sql.Session
{
    public sealed class SessionAndHintsTests
    {
        private sealed class FakeTimeProvider : TimeProvider
        {
            private DateTimeOffset _now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

            public override DateTimeOffset GetUtcNow() => _now;

            public void Advance(TimeSpan delta) => _now = _now.Add(delta);
        }

        [Fact]
        public void ErrorCatalog_FormatsKnownAndUnknownCodes_InPtBr()
        {
            var catalog = new SqlErrorCatalogPtBr();
            Assert.True(catalog.Count >= 18);

            var formatted = catalog.Format("42p01", new Dictionary<string, string> { ["table"] = "clientes" });
            Assert.Equal("42P01", formatted.SqlState);
            Assert.Contains("clientes", formatted.Message);
            Assert.Equal(SqlErrorSeverity.Error, formatted.Severity);

            var line = catalog.FormatDiagnosticLine(formatted);
            Assert.StartsWith("[42P01]", line);
            Assert.Contains("Dica:", line);

            var unknown = catalog.Format("ZZZZZ");
            Assert.Equal("XX000", unknown.SqlState);
            Assert.Contains("desconhecido", unknown.Message);
        }

        [Fact]
        public void ErrorCatalog_ValidatesStrictFormattingAndCustomRegistration()
        {
            var catalog = new SqlErrorCatalogPtBr();
            Assert.Throws<KeyNotFoundException>(() =>
                catalog.FormatStrict("99999", new Dictionary<string, string>()));

            Assert.Throws<ArgumentException>(() =>
                catalog.FormatStrict("42703", new Dictionary<string, string> { ["column"] = "id" }));

            catalog.Register(new SqlErrorDescriptor(
                "ST001", "Custom", SqlErrorSeverity.Warning,
                "Aviso customizado em '{alvo}'.",
                "Verifique o alvo."));

            Assert.Single(catalog.GetByCategory("Custom"));
            Assert.True(catalog.GetBySeverity(SqlErrorSeverity.Warning).Count >= 2);
            Assert.NotEmpty(catalog.SearchByText("deadlock"));
            Assert.Throws<ArgumentException>(() =>
                catalog.Register(new SqlErrorDescriptor("BAD", "Cat", SqlErrorSeverity.Error, "msg", "hint")));
        }

        [Fact]
        public void QueryTimeoutEnforcer_CompletesAndTracksWarningThreshold()
        {
            var clock = new FakeTimeProvider();
            var enforcer = new QueryTimeoutEnforcer(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), 0.75, clock);

            var result = enforcer.Execute("q-1", lease =>
            {
                Assert.False(lease.IsWarningReached);
                clock.Advance(TimeSpan.FromSeconds(8));
                Assert.True(lease.IsWarningReached);
                Assert.Equal(TimeSpan.FromSeconds(2), lease.Remaining);
                lease.ThrowIfExpired();
                return 42;
            });

            Assert.Equal(42, result);
            Assert.Equal(1, enforcer.TotalStarted);
            Assert.Equal(1, enforcer.TotalCompleted);
            Assert.Equal(0, enforcer.TotalTimedOut);
            Assert.Empty(enforcer.GetActiveExecutions());
        }

        [Fact]
        public void QueryTimeoutEnforcer_EnforcesTimeoutSweepAndClamping()
        {
            var clock = new FakeTimeProvider();
            var enforcer = new QueryTimeoutEnforcer(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), 0.8, clock);

            Assert.Throws<ArgumentOutOfRangeException>(() => enforcer.ResolveEffectiveTimeout(TimeSpan.FromSeconds(20)));
            Assert.Equal(TimeSpan.FromSeconds(10), enforcer.ResolveEffectiveTimeout(TimeSpan.FromSeconds(20), clampToMax: true));

            using var lease = enforcer.Begin("q-slow", TimeSpan.FromSeconds(4));
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.True(lease.IsExpired);
            var swept = enforcer.SweepExpired();
            Assert.Equal(1, swept);
            Assert.True(lease.CancellationToken.IsCancellationRequested);

            var ex = Assert.Throws<QueryTimeoutException>(() => lease.ThrowIfExpired());
            Assert.Equal("57014", ex.SqlState);
            Assert.Equal(1, enforcer.TotalTimedOut);

            using var cts = new CancellationTokenSource();
            using var canceledLease = enforcer.Begin("q-cancel", externalToken: cts.Token);
            cts.Cancel();
            Assert.Equal(TimeoutOutcome.Canceled, canceledLease.Outcome);
            Assert.Throws<OperationCanceledException>(() => canceledLease.ThrowIfExpired());
        }

        [Fact]
        public void StatementMemoryQuotaGuard_TracksReservationsResizeAndSpill()
        {
            var guard = new StatementMemoryQuotaGuard(1000, 600, 0.5, 0.75, 0.9);
            guard.RegisterStatement("s1", 500);

            using (var r1 = guard.Reserve("s1", "hash-join", 300))
            {
                Assert.Equal(MemoryPressureLevel.Elevated, guard.GetStatementSnapshot("s1").Pressure);
                Assert.False(guard.ShouldSpill("s1"));

                r1.Resize(400);
                Assert.True(guard.ShouldSpill("s1"));
                Assert.Equal(400, guard.GlobalUsedBytes);
                Assert.Equal(400, guard.GlobalPeakBytes);

                var ex = Assert.Throws<StatementMemoryLimitException>(() => guard.Reserve("s1", "sort", 200));
                Assert.Equal("53200", ex.SqlState);
                Assert.False(ex.IsGlobalLimit);

                Assert.False(guard.TryReserve("s2", "agg", 650, out _));
            }

            Assert.Equal(0, guard.GlobalUsedBytes);
            Assert.Equal(400, guard.GlobalPeakBytes);
            Assert.Equal(2, guard.TotalRejections);
        }

        [Fact]
        public void StatementMemoryQuotaGuard_EnforcesGlobalLimitAndCleansLeaks()
        {
            var guard = new StatementMemoryQuotaGuard(1000, 800);
            var r1 = guard.Reserve("s1", "sort", 600);
            var ex = Assert.Throws<StatementMemoryLimitException>(() => guard.Reserve("s2", "hash", 500));
            Assert.True(ex.IsGlobalLimit);
            Assert.Equal("53200", ex.SqlState);

            var top = guard.GetTopConsumers(1);
            Assert.Single(top);
            Assert.Equal("s1", top[0].StatementId);

            var leaked = guard.ReleaseStatement("s1");
            Assert.Equal(600, leaked);
            Assert.True(r1.IsReleased);
            Assert.Equal(0, guard.GlobalUsedBytes);
            Assert.Equal(0, guard.GetGlobalSnapshot().ActiveReservations);
        }

        [Fact]
        public void SqlCommentHintParser_ParsesBlockAndLineHints_IgnoringLiterals()
        {
            var parser = new SqlCommentHintParser();
            var sql = """
                --+ TIMEOUT=3000
                SELECT /*+ PARALLEL INDEX(orders idx_orders_dt) MAX_EXECUTION_TIME(5000) LABEL('fast') */
                    '/*+ FAKE_HINT */' AS literal_text,
                    "/*+ ALSO_FAKE */" AS col_alias
                /* normal comment */
                FROM orders
                -- normal line comment
                """;

            var result = parser.Parse(sql);
            Assert.Empty(result.Warnings);
            Assert.Equal(5, result.Directives.Count);
            Assert.True(parser.HasHint(sql, "parallel"));
            Assert.False(parser.HasHint(sql, "FAKE_HINT"));
            Assert.False(parser.HasHint(sql, "ALSO_FAKE"));

            Assert.True(parser.TryGetIntHint(result, "MAX_EXECUTION_TIME", out var maxExec));
            Assert.Equal(5000, maxExec);
            Assert.True(parser.TryGetIntHint(result, "TIMEOUT", out var timeout));
            Assert.Equal(3000, timeout);
            Assert.True(parser.TryGetStringHint(result, "LABEL", out var label));
            Assert.Equal("fast", label);

            Assert.Contains("'/*+ FAKE_HINT */'", result.StrippedSql);
            Assert.Contains("/* normal comment */", result.StrippedSql);
            Assert.DoesNotContain("MAX_EXECUTION_TIME", result.StrippedSql);
        }

        [Fact]
        public void SqlCommentHintParser_ReportsWarningsForMalformedHints()
        {
            var parser = new SqlCommentHintParser();
            var unclosed = parser.Parse("SELECT /*+ INDEX(t idx");
            Assert.NotEmpty(unclosed.Warnings);
            Assert.Single(unclosed.Directives);
            Assert.Equal("INDEX", unclosed.Directives[0].Name);

            var badChar = parser.Parse("SELECT /*+ @@@ PARALLEL */ 1");
            Assert.NotEmpty(badChar.Warnings);
            Assert.Contains(badChar.Directives, d => d.Name == "PARALLEL");
        }

        [Fact]
        public void SqlSessionVariableStore_ValidatesTypesBoundsAndReadOnly()
        {
            var store = new SqlSessionVariableStore();
            Assert.Equal("public", store.Get("search_path"));
            Assert.Equal(30000, store.GetInt("statement_timeout_ms"));
            Assert.True(store.GetBool("enable_seqscan"));

            store.Set("enable_seqscan", "off");
            Assert.False(store.GetBool("enable_seqscan"));
            store.Set("statement_timeout_ms", "12000");
            Assert.Equal(12000, store.GetInt("statement_timeout_ms"));

            Assert.Throws<ArgumentOutOfRangeException>(() => store.Set("statement_timeout_ms", "-1"));
            Assert.Throws<ArgumentException>(() => store.Set("isolation_level", "bogus"));
            Assert.Throws<InvalidOperationException>(() => store.Set("server_version", "2.0"));
            Assert.Throws<KeyNotFoundException>(() => store.Get("does_not_exist"));

            Assert.Equal(2, store.ExportModified().Count);
            store.Reset("enable_seqscan");
            Assert.True(store.GetBool("enable_seqscan"));
            store.ResetAll();
            Assert.Empty(store.ExportModified());
        }

        [Fact]
        public void SqlSessionVariableStore_HandlesTransactionLocalAndSavepoints()
        {
            var store = new SqlSessionVariableStore();
            Assert.Throws<InvalidOperationException>(() => store.Set("search_path", "analytics", VariableScope.TransactionLocal));

            store.BeginTransaction();
            store.Set("search_path", "app", VariableScope.TransactionLocal);
            Assert.Equal("app", store.Get("search_path"));

            store.CreateSavepoint("sp1");
            store.Set("search_path", "reporting", VariableScope.TransactionLocal);
            Assert.Equal("reporting", store.Get("search_path"));

            store.RollbackToSavepoint("sp1");
            Assert.Equal("app", store.Get("search_path"));

            store.CommitTransaction();
            Assert.Equal("public", store.Get("search_path"));
            Assert.False(store.InTransaction);

            var all = store.ListAll();
            Assert.True(all.Count >= 10);
        }
    }
}
