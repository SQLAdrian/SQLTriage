/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Discovery;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The decision tables behind the defect class refused-query-marks-server-offline (meta
    /// defect-classes/refused-query-marks-server-offline.md) for the two writers HealthCheckHonestOnlineTests does not
    /// cover: SqlTopologyProbe.ApplyProbeOutcome (ProbeResult.Reachable) and the breaker's open-aware
    /// RecordFailure(server, cause, connectionWasOpen), which WaitStatsService uses. The structure is guarded by
    /// RefusedQueryReachabilityCensusTests; the live arm is RefusedQueryReachabilityLiveTests.
    /// </summary>
    public sealed class RefusedQueryReachabilityTests
    {
        private static SqlException Sql(params (int Number, byte Severity)[] errors) => ServerAnswerClassifierTests.MakeSqlException(errors);

        private static ProbeResult Decide(bool opened, Exception? failure, string step = SqlTopologyProbe.ReadClientCount)
        {
            // Fix round 1 (gate1 G1-F3): a process-shared value never carries full text, so the text below is what every
            // caller sees, whatever ran before (SafeErrorText.ForSharedStore composes with fullText: false).
            var r = new ProbeResult { Server = "s" };
            SqlTopologyProbe.ApplyProbeOutcome(r, opened, failure, step);
            return r;
        }

        public static TheoryData<int, byte> AnsweredAfterOpen => new()
        {
            { 300, 14 },   // VIEW SERVER STATE denied
            { 229, 14 },   // object permission denied
            { 208, 16 },   // invalid object name (sys.dm_os_wait_stats on Azure SQL Database)
            { 8134, 16 },  // divide by zero
            { -2, 11 },    // command timeout: reachable ON PURPOSE (the class's departure from the classifier)
        };

        [Theory]
        [MemberData(nameof(AnsweredAfterOpen))]
        public void Topology_a_failure_after_open_keeps_the_server_reachable_and_names_the_step(int number, byte severity)
        {
            var r = Decide(true, Sql((number, severity)));
            Assert.True(r.Reachable);
            Assert.Null(r.Error);
            Assert.NotNull(r.Unmeasured);
            Assert.Contains(SqlTopologyProbe.ReadClientCount, r.Unmeasured);
            // INV-RA (lane handled-exception-text-in-results-and-api, build round 3): "error {number}" is the FAKE driver's
            // own message (ServerAnswerClassifierTests.MakeSqlException builds each SqlError with that text), so it stands
            // for the server's reply and never reaches the gap text. The step is still named, then the composed text.
            var head = $"Connected, but {SqlTopologyProbe.ReadClientCount} did not finish: ";
            Assert.StartsWith(head, r.Unmeasured);
            Assert.True(SafeErrorText.IsComposed(r.Unmeasured!.Substring(head.Length)), r.Unmeasured);
            Assert.DoesNotContain($"error {number}", r.Unmeasured);
        }

        [Fact]
        public void Topology_a_non_sql_failure_after_open_is_ours_and_keeps_the_server_reachable()
        {
            var r = Decide(true, new InvalidCastException("our reader"), SqlTopologyProbe.ReadTopology);
            Assert.True(r.Reachable);
            Assert.Contains(SqlTopologyProbe.ReadTopology, r.Unmeasured);
        }

        [Fact]
        public void Topology_a_broken_connection_after_open_is_unreachable()
        {
            var r = Decide(true, Sql((10054, 20)));
            Assert.False(r.Reachable);
            // INV-RA (build round 3): the fake driver's message ("error 10054") never reaches the verdict's text.
            Assert.True(SafeErrorText.IsComposed(r.Error), r.Error);
            Assert.DoesNotContain("error 10054", r.Error);
            Assert.Null(r.Unmeasured);
        }

        [Theory]
        [InlineData(53, 20)]      // no answer at all
        [InlineData(18456, 14)]   // login failed: before open, still a failure to reach
        [InlineData(300, 14)]     // even a refusal number, if it somehow came before the open
        public void Topology_a_failure_before_open_is_unreachable(int number, byte severity)
        {
            var r = Decide(false, Sql((number, severity)));
            Assert.False(r.Reachable);
            // INV-RA (build round 3): a failure before open is a CONNECTION failure, so a known number gets its FixHint
            // (53: could not reach; 18456: login refused; 300: VIEW SERVER STATE), every other the house sentence. The
            // fake driver's own message never reaches the verdict.
            Assert.True(SafeErrorText.IsComposed(r.Error), r.Error);
            Assert.DoesNotContain($"error {number}", r.Error);
            Assert.Null(r.Unmeasured);
        }

        [Fact]
        public void Topology_everything_read_is_reachable_with_nothing_unmeasured()
        {
            var r = Decide(true, null);
            Assert.True(r.Reachable);
            Assert.Null(r.Error);
            Assert.Null(r.Unmeasured);
        }

        [Fact]
        public void Triage_shows_a_partly_read_server_as_Reached_with_the_gap_named()
        {
            var node = new TopologyNode { Server = "s", Reachable = true, Unmeasured = "Connected, but the client count did not finish: x" };
            var c = Assert.Single(DiscoveredServerTriage.Classify(new[] { "s" },
                new System.Collections.Generic.Dictionary<string, TopologyNode> { ["s"] = node }, Array.Empty<string>(), null));
            Assert.Equal(AlertEvaluationService.ServerReachability.Reached, c.Reachability);
            Assert.Equal(node.Unmeasured, c.Reason);
        }

        private static ServerCircuitBreakerService NewBreaker() => new(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);

        [Theory]
        [InlineData(208, 16)]
        [InlineData(8134, 16)]
        [InlineData(300, 14)]
        public void Breaker_a_statement_error_after_open_never_backs_off_the_server(int number, byte severity)
        {
            var b = NewBreaker();
            for (var i = 0; i < 12; i++) b.RecordFailure("s", Sql((number, severity)), connectionWasOpen: true);
            Assert.True(b.ShouldAttempt("s"));
        }

        [Theory]
        [InlineData(-2, 11)]      // a hung server is still backed off
        [InlineData(10054, 20)]   // a broken connection
        public void Breaker_a_timeout_or_fatal_error_after_open_still_backs_off(int number, byte severity)
        {
            var b = NewBreaker();
            for (var i = 0; i < 3; i++) b.RecordFailure("s", Sql((number, severity)), connectionWasOpen: true);
            Assert.False(b.ShouldAttempt("s"));
        }

        [Fact]
        public void Breaker_a_statement_error_before_open_is_still_a_failure()
        {
            var b = NewBreaker();
            for (var i = 0; i < 3; i++) b.RecordFailure("s", Sql((208, 16)), connectionWasOpen: false);
            Assert.False(b.ShouldAttempt("s"));
            var b1 = NewBreaker();
            for (var i = 0; i < 3; i++) b1.RecordFailure("s", Sql((208, 16)));   // the open-blind form is the before-open rule
            Assert.False(b1.ShouldAttempt("s"));
        }
    }

    /// <summary>
    /// The live arm: a SQL login without VIEW SERVER STATE and with SELECT on sys.dm_exec_sessions denied in master, on
    /// the local test instances, against the REAL SqlTopologyProbe.ProbeAsync and WaitStatsService.GetSnapshotAsync.
    /// Armed by REFUSED2_LIVE_INSTANCES (semicolon list), REFUSED2_LIVE_USER, REFUSED2_LIVE_PWD and REFUSED2_LIVE_DEAD
    /// (an endpoint nothing listens on). Unarmed, every test skips.
    /// </summary>
    public sealed class RefusedQueryReachabilityLiveTests
    {
        private const string InstancesVar = "REFUSED2_LIVE_INSTANCES", UserVar = "REFUSED2_LIVE_USER", PwdVar = "REFUSED2_LIVE_PWD", DeadVar = "REFUSED2_LIVE_DEAD";
        private readonly ITestOutputHelper _out;
        public RefusedQueryReachabilityLiveTests(ITestOutputHelper output) => _out = output;

        private static string Env(string v) => LiveFactAttribute.RequireArmed(v);
        private static string[] Instances() => Env(InstancesVar).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static ServerConnection Login(string server)
        {
            var c = new ServerConnection
            {
                ServerNames = server,
                UseWindowsAuthentication = false,
                AuthenticationType = AuthenticationTypes.SqlServer,
                Username = Env(UserVar),
                TrustServerCertificate = true,
                IsEnabled = true,
                ConnectionTimeout = 5,
            };
            c.SetPassword(Env(PwdVar));
            return c;
        }

        [LiveFact(InstancesVar, UserVar, PwdVar)]
        public async Task Topology_a_refused_client_count_keeps_an_answering_server_reachable()
        {
            foreach (var server in Instances())
            {
                var r = await new SqlTopologyProbe().ProbeAsync(Login(server), server, 15, CancellationToken.None);
                _out.WriteLine($"{server}: reachable={r.Reachable} error={r.Error ?? "none"} unmeasured={r.Unmeasured ?? "none"} edges={r.Edges.Count}");
                Assert.True(r.Reachable, server + " answered and must stay reachable; error: " + r.Error);
                Assert.NotNull(r.Unmeasured);
                Assert.Contains(SqlTopologyProbe.ReadClientCount, r.Unmeasured);
                Assert.Null(r.ClientCount);   // lane gemini-tables-build batch 3: a refused count is not measured, never 0
            }
        }

        [LiveFact(InstancesVar, UserVar, PwdVar, DeadVar)]
        public async Task Topology_a_dead_endpoint_is_still_unreachable()
        {
            var dead = Env(DeadVar);
            var r = await new SqlTopologyProbe().ProbeAsync(Login(dead), dead, 5, CancellationToken.None);
            _out.WriteLine($"{dead}: reachable={r.Reachable} error={r.Error ?? "none"} unmeasured={r.Unmeasured ?? "none"}");
            Assert.False(r.Reachable);
            Assert.NotNull(r.Error);
        }

        private static WaitStatsService NewWaitStats() => new(NullLogger<WaitStatsService>.Instance, connections: null!, history: null!);

        [LiveFact(InstancesVar, UserVar, PwdVar)]
        public async Task WaitStats_a_refused_read_after_open_never_backs_off_the_server()
        {
            foreach (var server in Instances())
            {
                var attempt = new WaitStatsService.SnapshotAttempt();
                var ex = await Assert.ThrowsAsync<SqlException>(() => NewWaitStats().GetSnapshotAsync(Login(server), server, attempt, CancellationToken.None));
                _out.WriteLine($"{server}: opened={attempt.ConnectionOpened} numbers={string.Join(",", ex.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}"))}");
                Assert.True(attempt.ConnectionOpened);
                var b = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
                for (var i = 0; i < 12; i++) b.RecordFailure(server, ex, attempt.ConnectionOpened);
                Assert.True(b.ShouldAttempt(server), server + ": a refused wait-stats read must not open the breaker");
            }
        }

        [LiveFact(InstancesVar, UserVar, PwdVar)]
        public async Task Breaker_a_real_statement_error_on_an_open_connection_is_an_answer()
        {
            // The wait-stats query cannot raise a statement error on these instances, so the breaker's open-aware
            // decision is exercised with a real one (8134) raised on an open connection as the same login.
            foreach (var server in Instances())
            {
                await using var conn = new SqlConnection(Login(server).GetConnectionString(server, "master"));
                await conn.OpenAsync();
                using var cmd = new SqlCommand("SELECT 1/0;", conn);
                var ex = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());
                _out.WriteLine($"{server}: numbers={string.Join(",", ex.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}"))}");
                var open = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
                for (var i = 0; i < 12; i++) open.RecordFailure(server, ex, connectionWasOpen: true);
                Assert.True(open.ShouldAttempt(server));
                var blind = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
                for (var i = 0; i < 3; i++) blind.RecordFailure(server, ex);
                Assert.False(blind.ShouldAttempt(server));   // the open-blind form, as WaitStats used it before this lane
            }
        }

        [LiveFact(InstancesVar, UserVar, PwdVar, DeadVar)]
        public async Task WaitStats_a_dead_endpoint_never_opens_and_still_backs_off()
        {
            var dead = Env(DeadVar);
            var attempt = new WaitStatsService.SnapshotAttempt();
            var ex = await Assert.ThrowsAsync<SqlException>(() => NewWaitStats().GetSnapshotAsync(Login(dead), dead, attempt, CancellationToken.None));
            _out.WriteLine($"{dead}: opened={attempt.ConnectionOpened} numbers={string.Join(",", ex.Errors.Cast<SqlError>().Select(e => $"{e.Number}/{e.Class}"))}");
            Assert.False(attempt.ConnectionOpened);
            var b = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
            for (var i = 0; i < 3; i++) b.RecordFailure(dead, ex, attempt.ConnectionOpened);
            Assert.False(b.ShouldAttempt(dead));
        }
    }
}
