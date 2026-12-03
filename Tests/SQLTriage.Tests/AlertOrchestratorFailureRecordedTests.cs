/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// RED-THEN-GREEN for lane bundle-alerts-small M2. <b>Invariant:</b> every (alert, server) pair the cycle meant to
    /// evaluate either measures or writes a failure record (the NOC Unknown tile and the "cannot be evaluated" panel
    /// read it). Before the lane both orchestrator wrappers logged, told the breaker, broke the breach run and returned,
    /// and wrote NO record, so a pair the orchestrator could not run kept its last state on the NOC. Driven through the
    /// real wrappers with a fake orchestrator (the shape of AlertBreachHoldTests.SwitchableOrchestrator). The structural
    /// guard is AlertPairExitCensusTests.
    /// </summary>
    public sealed class AlertOrchestratorFailureRecordedTests : IDisposable
    {
        private const string Server = @"ORCH-FAIL\SQL1,1433";
        private readonly List<IDisposable> _disposables = new();
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "orch-fail-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            foreach (var d in _disposables) { try { d.Dispose(); } catch { /* best effort */ } }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private enum Mode { NoSlot, WorkFaulted }

        private sealed class FailingOrchestrator : IQueryOrchestrator
        {
            public Mode Mode;
            public int WorkRuns;

            public Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken ct = default) =>
                Task.FromResult(Mode == Mode.NoSlot
                    ? new QueryResult { QueryId = request.QueryId, Success = false, FailedBeforeWorkStarted = true,
                                        Exception = new TimeoutException("no slot came free in time (test seam)") }
                    : new QueryResult { QueryId = request.QueryId, Success = false,
                                        Exception = new InvalidOperationException("the evaluation work threw (test seam)") });

            public Task<OrchestratorHealth> GetHealthAsync(CancellationToken ct = default) => Task.FromResult(new OrchestratorHealth());
            public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken ct = default) => Task.FromResult(new OrchestratorMetrics());
            public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
            public void Start() { }
            public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        }

        private (AlertEvaluationService Svc, FailingOrchestrator Orch, ServerCircuitBreakerService Breaker) Build(Mode mode)
        {
            var orch = new FailingOrchestrator { Mode = mode };
            var breaker = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance);
            var svc = new AlertEvaluationService(
                NullLogger<AlertEvaluationService>.Instance,
                new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance),
                new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
                new AlertingService(NullLogger<AlertingService>.Instance),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new ToastBroadcast(),
                new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates),
                new liveQueriesCacheStore(),
                orch,
                breaker: breaker,
                evalFailureStorePath: Path.Combine(_dir, "eval-failures-" + Guid.NewGuid().ToString("N") + ".json"))
            {
                DryRun = true,
            };
            _disposables.Add(svc);
            return (svc, orch, breaker);
        }

        private static AlertDefinition Standard() => new()
        {
            Id = "orch_fail_standard", Name = "Orchestrator failure probe (standard)", Enabled = true, Severity = "Warning",
            Thresholds = new AlertThresholds { Warning = 10, Critical = 20 }, Operator = "greater_than",
            FrequencySeconds = 60, Query = "SELECT 1 AS value",
        };

        private static AlertDefinition Special() => new()
        {
            Id = "orch_fail_special", Name = "Orchestrator failure probe (special)", Enabled = true, Severity = "Critical",
            QueryMode = "connectivity_check", Operator = "greater_than", Thresholds = new AlertThresholds { Warning = 0 },
            FrequencySeconds = 60,
        };

        private static ServerConnection Connection() => new()
        {
            Id = Guid.NewGuid().ToString(), ServerNames = Server, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        };

        private static Task Run(AlertEvaluationService svc, bool special, AlertDefinition alert) => special
            ? svc.ThrottledSpecialEvaluateAsync(alert, Connection(), Server, new AlertGlobalDefaults(), CancellationToken.None)
            : svc.ThrottledEvaluateAsync(alert, Connection(), Server, new AlertGlobalDefaults(), CancellationToken.None);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task No_slot_writes_a_failure_record_that_says_SQLTriage_was_busy_and_leaves_the_breaker_alone(bool special)
        {
            var (svc, _, breaker) = Build(Mode.NoSlot);
            var alert = special ? Special() : Standard();
            for (var i = 0; i < 5; i++) await Run(svc, special, alert);

            Assert.True(svc.HasEvaluationFailure(Server),
                $"{(special ? "ThrottledSpecialEvaluateAsync" : "ThrottledEvaluateAsync")}: the orchestrator granted no slot and "
                + "the pair left NO failure record, so its tile keeps a stale state. WHAT TO CHECK: the wrapper's "
                + "!result.Success arm calls RecordPairNotEvaluated.");
            var rec = Assert.Single(svc.EvaluationFailures, f => f.AlertId == alert.Id);
            Assert.Equal(AlertEvaluationService.NoSlotReason, rec.ErrorSummary);
            Assert.Contains("too busy", rec.ErrorSummary);
            Assert.DoesNotContain("server failed", rec.ErrorSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(5, rec.FailureCount);   // one episode, not five records
            Assert.True(breaker.ShouldAttempt(Server), "five no-slot failures are OUR load, not the server's: the breaker must stay closed");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_faulted_evaluation_writes_a_failure_record_naming_its_cause(bool special)
        {
            var (svc, _, _) = Build(Mode.WorkFaulted);
            var alert = special ? Special() : Standard();
            await Run(svc, special, alert);

            Assert.True(svc.HasEvaluationFailure(Server),
                $"{(special ? "ThrottledSpecialEvaluateAsync" : "ThrottledEvaluateAsync")}: the evaluation faulted in the "
                + "orchestrator and the pair left NO failure record.");
            var rec = Assert.Single(svc.EvaluationFailures, f => f.AlertId == alert.Id);
            // INV-RA (lane handled-exception-text-in-results-and-api): the record feeds an audit row the LAN API serves, so its
            // cause is named by TYPE plus SafeErrorText.ForResult's house sentence; the message itself goes to the log.
            Assert.StartsWith("InvalidOperationException: ", rec.ErrorSummary);
            Assert.True(SQLTriage.Data.Services.SafeErrorText.IsHouseSentence(rec.ErrorSummary.Substring("InvalidOperationException: ".Length)), rec.ErrorSummary);
            Assert.DoesNotContain("the evaluation work threw", rec.ErrorSummary);
            Assert.NotEqual(AlertEvaluationService.NoSlotReason, rec.ErrorSummary);
        }

        [Fact]
        public void A_breaker_skip_records_back_off_and_keeps_an_open_episode_s_real_cause()
        {
            var (svc, _, _) = Build(Mode.NoSlot);
            var fresh = Standard();
            svc.RecordPairNotEvaluated(fresh, Server, orchestratorResult: null, CancellationToken.None);
            var rec = Assert.Single(svc.EvaluationFailures, f => f.AlertId == fresh.Id);
            Assert.Equal(AlertEvaluationService.BreakerBackOffReason, rec.ErrorSummary);

            var failing = Special();
            svc.RecordEvaluationFailure(AlertEvaluationService.StateKey(failing.Id, Server), failing.Id, Server, "Login failed for user 'x'.");
            for (var i = 0; i < 3; i++)
                svc.RecordPairNotEvaluated(failing, Server, orchestratorResult: null, CancellationToken.None);
            var kept = Assert.Single(svc.EvaluationFailures, f => f.AlertId == failing.Id);
            Assert.Equal(AlertEvaluationService.BreakerBackOffReason + " Last error: Login failed for user 'x'.", kept.ErrorSummary);
            Assert.Equal(4, kept.FailureCount);
        }

        [Fact]
        public void Shutdown_records_nothing()
        {
            var (svc, _, _) = Build(Mode.NoSlot);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            svc.RecordPairNotEvaluated(Standard(), Server,
                new QueryResult { QueryId = "x", Success = false, Exception = new OperationCanceledException() }, cts.Token);
            Assert.False(svc.HasEvaluationFailure(Server), "a request cancelled by the cycle's own token is stopping, not a fault");
        }
    }
}
