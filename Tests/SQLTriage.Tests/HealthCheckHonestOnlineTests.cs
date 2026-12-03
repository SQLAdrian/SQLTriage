/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane healthcheck-single-batch-and-honest-online, I1 (honest online) and its readers. The decision table is
    /// exercised through HealthCheckService.ApplyPollOutcome, the one method the poll itself calls, with SqlExceptions
    /// built by SqlClient's own factory (ServerAnswerClassifierTests.MakeSqlException); the poll end to end through a
    /// fake DbConnection whose reader returns the batch's status rows (DataTableReader, one table per part).
    /// Defect class: meta defect-classes/refused-query-marks-server-offline.md.
    /// </summary>
    public sealed class HealthCheckHonestOnlineTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "hc-online-" + Guid.NewGuid().ToString("N"));

        public HealthCheckHonestOnlineTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
        }

        private static ServerHealthStatus NewStatus(string name = "srv") => new() { ServerId = name, ServerName = name };

        private static SqlException Sql(int number, byte severity) => ServerAnswerClassifierTests.MakeSqlException((number, severity));

        private static IEnumerable<HealthPart> AllParts => HealthCheckService.BatchParts.Select(p => p.Part);

        // ── The I1 decision table (ApplyPollOutcome) ──────────────────────

        [Theory]
        [InlineData(300, 14)]   // permission refusal (VIEW SERVER STATE)
        [InlineData(297, 16)]
        [InlineData(229, 14)]
        [InlineData(208, 16)]   // statement error: invalid object name
        [InlineData(1222, 16)]  // lock timeout
        [InlineData(-2, 11)]    // command timeout: departs from the classifier ON PURPOSE
        [InlineData(50001, 16)] // user error
        public void After_open_a_refusal_or_statement_error_keeps_the_server_online_and_names_every_unread_part(int number, byte severity)
        {
            var h = NewStatus();
            var d = HealthCheckService.ApplyPollOutcome(h, connectionWasOpen: true, Sql(number, severity));

            Assert.Equal(HealthCheckService.OnlineDecision.Online, d);
            Assert.True(h.IsOnline);
            Assert.Null(h.ErrorMessage);
            Assert.Equal(AllParts.OrderBy(p => p), h.Unmeasured.Keys.OrderBy(p => p));
            Assert.All(h.Unmeasured.Values, r => Assert.Equal(HealthCheckService.ReasonFor(Sql(number, severity)), r));
            Assert.Equal(HealthCheckWording.OnlineSomeNotMeasured, h.ConnectionStatusText);
            Assert.NotNull(h.UnmeasuredNote);
        }

        [Fact]
        public void The_reasons_are_plain_words_with_the_number_only_in_the_detail()
        {
            Assert.Equal("the health query timed out after 10 s", HealthCheckService.ReasonFor(Sql(-2, 11)));
            Assert.Equal("waited too long for a lock (error 1222)", HealthCheckService.ReasonFor(Sql(1222, 16)));
            Assert.Equal("this login is not allowed to read it (error 300)", HealthCheckService.ReasonFor(Sql(300, 14)));
            Assert.Equal("this login lacks VIEW SERVER STATE (error 300)",
                HealthCheckService.ReasonForServerError(300, "VIEW SERVER STATE permission was denied on object 'server', database 'master'."));
            Assert.Equal("this login lacks VIEW SERVER STATE (error 300)",
                HealthCheckService.ReasonForServerError(300, "VIEW SERVER PERFORMANCE STATE permission was denied on object 'server', database 'master'."));
            Assert.Equal("the server returned error 208", HealthCheckService.ReasonFor(Sql(208, 16)));
            Assert.Equal(HealthCheckWording.ReasonReadFailed, HealthCheckService.ReasonFor(new InvalidCastException()));
            Assert.Equal("the connection to the server was lost (error 11001)", HealthCheckService.ReasonFor(Sql(11001, 20)));
        }

        [Theory]
        [InlineData(11001, 20)]
        [InlineData(596, 21)]
        public void After_open_severity_20_or_more_is_offline_ruling_R1(int number, byte severity)
        {
            var h = NewStatus();
            var d = HealthCheckService.ApplyPollOutcome(h, connectionWasOpen: true, Sql(number, severity));
            Assert.Equal(HealthCheckService.OnlineDecision.Offline, d);
            Assert.False(h.IsOnline);
            Assert.Equal(HealthCheckWording.Offline, h.ConnectionStatusText);
            Assert.Null(h.UnmeasuredNote);
        }

        [Fact]
        public void After_open_a_non_sql_exception_in_our_reader_is_online_never_offline()
        {
            var h = NewStatus();
            var d = HealthCheckService.ApplyPollOutcome(h, connectionWasOpen: true, new InvalidCastException("Unable to cast Int64 to Decimal"));
            Assert.Equal(HealthCheckService.OnlineDecision.Online, d);
            Assert.True(h.IsOnline);
            Assert.All(h.Unmeasured.Values, r => Assert.Equal(HealthCheckWording.ReasonReadFailed, r));
        }

        [Fact]
        public void Before_open_a_sql_exception_is_offline_as_before()
        {
            var h = NewStatus();
            HealthCheckService.ApplyPollOutcome(h, true, null, null, AllParts.ToList());
            Assert.True(h.IsOnline);
            var d = HealthCheckService.ApplyPollOutcome(h, connectionWasOpen: false, Sql(18456, 14));
            Assert.Equal(HealthCheckService.OnlineDecision.Offline, d);
            Assert.False(h.IsOnline);
            Assert.NotNull(h.ErrorMessage);
        }

        [Theory]
        [InlineData("timeout")]
        [InlineData("disposed")]
        [InlineData("badstring")]
        public void Before_open_our_own_failure_leaves_a_previously_online_server_online_C1(string kind)
        {
            Exception ex = kind switch
            {
                "timeout" => new TimeoutException("[POOL] No connection available"),
                "disposed" => new ObjectDisposedException(nameof(SqlConnectionPoolService)),
                _ => new InvalidOperationException("Username is required for SQL Server Authentication."),
            };
            var h = NewStatus();
            HealthCheckService.ApplyPollOutcome(h, true, null, null, AllParts.ToList());
            Assert.True(h.IsOnline);

            var d = HealthCheckService.ApplyPollOutcome(h, connectionWasOpen: false, ex);
            Assert.Equal(HealthCheckService.OnlineDecision.Unchanged, d);
            Assert.True(h.IsOnline);
            var expected = ex is TimeoutException ? HealthCheckWording.ReasonPoolBusy : HealthCheckWording.ReasonOwnSide;
            Assert.Equal(AllParts.Count(), h.Unmeasured.Count);
            Assert.All(h.Unmeasured.Values, r => Assert.Equal(expected, r));
        }

        [Fact]
        public async Task A_busy_pool_TimeoutException_through_the_real_poll_leaves_a_previously_online_server_online()
        {
            // The real SqlConnectionPoolService at a per-server cap of 0 with a 0 s wait throws its own
            // TimeoutException at once, without touching the network.
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionPool:MaxPerServer"] = "0",
                ["ConnectionPool:TimeoutSeconds"] = "0",
            }).Build();
            using var pool = new SqlConnectionPoolService(config, NullLogger<SqlConnectionPoolService>.Instance);
            var fake = new HealthCheckFakes.Connection(HealthCheckFakes.Measured());
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => fake), pool: pool);

            var first = await svc.GetHealthStatusAsync("pool-busy");
            Assert.True(first.IsOnline);
            Assert.False(first.AnyUnmeasured);
            var before = first.LastUpdated;
            await Task.Delay(20);

            var conn = new ServerConnection { ServerNames = "pool-busy", UseWindowsAuthentication = true, ConnectionTimeout = 1 };
            var second = await svc.GetHealthStatusAsync("pool-busy", conn);

            Assert.True(second.IsOnline, "our own pool being busy is not evidence about the server");
            Assert.All(second.Unmeasured.Values, r => Assert.Equal(HealthCheckWording.ReasonPoolBusy, r));
            Assert.Equal(HealthCheckWording.OnlineSomeNotMeasured, second.ConnectionStatusText);
            Assert.True(second.LastUpdated > before);
            Assert.False(second.IsLoading);
        }

        [Fact]
        public async Task A_pre_open_sql_exception_from_the_factory_is_offline()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => throw Sql(18456, 14)));
            var h = await svc.GetHealthStatusAsync("login-failed");
            Assert.False(h.IsOnline);
            Assert.Equal(HealthCheckWording.Offline, h.ConnectionStatusText);
        }

        // ── The poll end to end (fake connection, real batch reader) ──────

        private static async Task<ServerHealthStatus> Poll(HealthCheckService svc, string server) => await svc.GetHealthStatusAsync(server);

        [Fact]
        public async Task Every_part_measured_reads_online_with_no_note_and_applies_the_values()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured(totalBlocked: 3, cpu: 41))));
            var h = await Poll(svc, "all-measured");

            Assert.True(h.IsOnline);
            Assert.False(h.AnyUnmeasured);
            Assert.Null(h.UnmeasuredNote);
            Assert.Equal(HealthCheckWording.Online, h.ConnectionStatusText);
            Assert.Equal(2048m, h.BufferPoolMb);
            Assert.Equal(3, h.TotalBlocked);
            Assert.Equal(512, h.TotalThreads);
            Assert.Equal(41, h.CpuPercent);
            Assert.Equal("CXPACKET", h.TopWaitType);
            Assert.Equal(TopWaitSource.SinceRestart, h.TopWaitSource);
            Assert.Equal(HealthSeverity.Unknown, h.WaitSeverity);   // R3: a since-restart total is not a reading of now
            Assert.Equal("CXPACKET: 12346s since the last restart", h.WaitDisplayText);
        }

        [Fact]
        public async Task Every_section_refused_reads_online_with_every_part_named_and_no_card_pretending()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Refused())));
            var h = await Poll(svc, "vss-denied");

            Assert.True(h.IsOnline);
            Assert.Equal(HealthCheckWording.OnlineSomeNotMeasured, h.ConnectionStatusText);
            Assert.Equal(6, h.Unmeasured.Count);
            Assert.All(h.Unmeasured.Values, r => Assert.Equal("this login lacks VIEW SERVER STATE (error 300)", r));
            Assert.Contains("CPU: not measured (this login lacks VIEW SERVER STATE (error 300))", h.UnmeasuredNote);
            foreach (var text in new[] { h.CpuDisplayText, h.MemoryDisplayText, h.BlockingDisplayText, h.ThreadsDisplayText,
                                         h.DeadlockDisplayText, h.WaitDisplayText, h.BlockingMaxDetailText, h.ThreadsAvailableDetailText })
                Assert.Equal(HealthCheckWording.NotMeasured, text);
            foreach (var sev in new[] { h.CpuSeverity, h.MemorySeverity, h.BlockingSeverity, h.ThreadsSeverity, h.DeadlockSeverity, h.WaitSeverity })
                Assert.Equal(HealthSeverity.Unknown, sev);
            Assert.NotEqual(HealthSeverity.Healthy, h.OverallSeverity);
        }

        [Fact]
        public async Task One_refused_section_loses_only_that_part()
        {
            var rows = HealthCheckFakes.Replace(HealthCheckFakes.Measured(), HealthCheckFakes.Row("cpu", 300, "VIEW SERVER STATE permission was denied"));
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(rows)));
            var h = await Poll(svc, "cpu-refused");

            Assert.True(h.IsOnline);
            Assert.Equal(new[] { HealthPart.Cpu }, h.Unmeasured.Keys.ToArray());
            Assert.Equal(HealthCheckWording.NotMeasured, h.CpuDisplayText);
            Assert.Equal("2048 MB", h.MemoryDisplayText);
        }

        [Fact]
        public async Task A_cast_error_in_our_reader_marks_only_that_part()
        {
            var rows = HealthCheckFakes.Replace(HealthCheckFakes.Measured(), HealthCheckFakes.Row("memory", null, null, "not-a-number", 1m, 0));
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(rows)));
            var h = await Poll(svc, "cast-error");

            Assert.True(h.IsOnline);
            Assert.Equal(new[] { HealthPart.Memory }, h.Unmeasured.Keys.ToArray());
            Assert.Equal(HealthCheckWording.ReasonReadFailed, h.Unmeasured[HealthPart.Memory]);
        }

        [Fact]
        public async Task A_cpu_ring_buffer_with_no_sample_is_named_not_faked()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured(cpu: null))));
            var h = await Poll(svc, "no-cpu-sample");
            Assert.Equal(HealthCheckWording.ReasonNoCpuSample, h.Unmeasured[HealthPart.Cpu]);
        }

        [Fact]
        public async Task A_timeout_mid_batch_keeps_the_parts_already_read_and_names_the_rest_timed_out()
        {
            var conn = new HealthCheckFakes.Connection(HealthCheckFakes.Measured()) { FailAfterResults = 1, Failure = Sql(-2, 11) };
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => conn));
            var h = await Poll(svc, "mid-timeout");

            Assert.True(h.IsOnline);
            Assert.True(h.IsMeasured(HealthPart.Memory));
            Assert.Equal(5, h.Unmeasured.Count);
            Assert.All(h.Unmeasured.Values, r => Assert.Equal("the health query timed out after 10 s", r));
        }

        [Fact]
        public async Task A_refusal_thrown_by_the_whole_batch_keeps_the_server_online()
        {
            var conn = new HealthCheckFakes.Connection(HealthCheckFakes.Measured()) { ExecuteFailure = Sql(300, 14) };
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => conn));
            var h = await Poll(svc, "batch-refused");
            Assert.True(h.IsOnline);
            Assert.Equal(6, h.Unmeasured.Count);
        }

        [Fact]
        public async Task A_broken_connection_mid_poll_is_offline()
        {
            var conn = new HealthCheckFakes.Connection(HealthCheckFakes.Measured()) { ExecuteFailure = Sql(10054, 20) };
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => conn));
            var h = await Poll(svc, "conn-broken");
            Assert.False(h.IsOnline);
        }

        // ── C2: the reused status object never shows an old number as current ──

        [Fact]
        public async Task Measured_then_refused_the_blocking_card_does_not_show_the_old_number()
        {
            var polls = new Queue<List<DataTable>>(new[] { HealthCheckFakes.Measured(totalBlocked: 7), HealthCheckFakes.Refused() });
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(polls.Dequeue())));
            var first = await Poll(svc, "c2-i");
            Assert.Equal("7", first.BlockingDisplayText);
            Assert.Equal(HealthSeverity.Critical, first.BlockingSeverity);

            var second = await Poll(svc, "c2-i");
            Assert.Same(first, second);
            Assert.Equal(HealthCheckWording.NotMeasured, second.BlockingDisplayText);
            Assert.Equal(HealthSeverity.Unknown, second.BlockingSeverity);
            Assert.DoesNotContain("max:", second.BlockingDetailText);
        }

        [Fact]
        public async Task Refused_then_measured_the_deadlock_delta_baseline_is_the_first_real_read()
        {
            var polls = new Queue<List<DataTable>>(new[] { HealthCheckFakes.Refused(), HealthCheckFakes.Measured(deadlocks: 42) });
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(polls.Dequeue())));
            await Poll(svc, "c2-ii");
            var h = await Poll(svc, "c2-ii");
            Assert.Equal(0, h.DeadlocksSinceLastCheck);
            Assert.Equal("0", h.DeadlockDisplayText);
            Assert.Equal(HealthSeverity.Healthy, h.DeadlockSeverity);
        }

        // ── C3: the readers that would otherwise print a fabricated reading ──

        [Fact]
        public async Task Online_with_memory_and_threads_unmeasured_is_not_Healthy_and_the_Resource_score_is_not_assessed()
        {
            var rows = HealthCheckFakes.Replace(
                HealthCheckFakes.Replace(HealthCheckFakes.Measured(), HealthCheckFakes.Row("memory", 300, "denied")),
                HealthCheckFakes.Row("threads", 300, "denied"));
            var health = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(rows)));
            var h = await Poll(health, "c3");
            Assert.True(h.IsOnline);
            Assert.NotEqual(HealthSeverity.Healthy, h.OverallSeverity);

            var dbPath = Path.Combine(_dir, "governance-history.db");
            var exec = new ExecutiveHealthService(
                health,
                new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, dbDir: _dir),
                new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, "blocking-history.db")),
                new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: dbPath),
                new VulnerabilityAssessmentStateService(),
                NullLogger<ExecutiveHealthService>.Instance);
            var score = await exec.GetHealthScoreAsync("c3");

            Assert.Equal(DimensionState.NotAssessed, score.Breakdown.Resource.State);
            Assert.Null(score.Breakdown.Resource.MeasuredScore);
            Assert.Equal("Memory and threads were not measured this poll.", score.Breakdown.Resource.Summary);
        }

        [Fact]
        public async Task Server_inventory_says_online_yes_with_the_note_and_never_a_number_it_did_not_read()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Refused())));
            var h = await Poll(svc, "inv-refused");
            var rows = ReportBundleService.ServerInventoryRows(h, "display").ToDictionary(r => r.Item1, r => r.Item2);

            Assert.Equal(HealthCheckWording.InventoryOnlineYesSomeNotMeasured, rows["Online"]);
            Assert.Equal(h.UnmeasuredNote, rows[HealthCheckWording.InventoryNotMeasuredLabel]);
            Assert.Equal(HealthCheckWording.NotMeasured, rows["CPU Usage"]);
            Assert.Equal(HealthCheckWording.NotMeasured, rows["Buffer Pool (MB)"]);
            Assert.Equal(HealthCheckWording.NotMeasured, rows["Top Wait Type"]);
        }

        [Fact]
        public async Task Server_inventory_labels_the_top_wait_with_its_source()
        {
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured())));
            var h = await Poll(svc, "inv-measured");
            var rows = ReportBundleService.ServerInventoryRows(h, "display").ToDictionary(r => r.Item1, r => r.Item2);

            Assert.Equal("Yes", rows["Online"]);
            Assert.False(rows.ContainsKey(HealthCheckWording.InventoryNotMeasuredLabel));
            Assert.Equal("CXPACKET (since the last restart)", rows["Top Wait Type"]);
            Assert.Equal("12 %", rows["CPU Usage"]);
        }

        // ── I5 / C4: the stored window wins over the since-restart total ──

        [Fact]
        public async Task The_top_wait_comes_from_the_stored_five_minute_window_when_one_exists()
        {
            using var waits = new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance);
            var server = "hc-window-" + Guid.NewGuid().ToString("N");
            var now = DateTime.UtcNow;
            foreach (var at in new[] { now.AddSeconds(-120), now.AddSeconds(-60), now.AddSeconds(-5) })
                await waits.RecordSnapshotAsync(server, new WaitStatsSnapshot
                {
                    RecordedAtUtc = at,
                    Deltas = { new WaitDelta { WaitType = "PAGEIOLATCH_SH", DeltaWaitMs = 30_000, DeltaTasks = 10 } },
                });
            var waitRead = waits.GetWindowTotals(server, HealthCheckService.TopWaitWindowMinutes);
            Assert.False(waitRead.CouldNotRead);
            Assert.NotNull(waitRead.Value);

            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured())),
                waitHistory: waits);
            var h = await Poll(svc, server);

            Assert.Equal(TopWaitSource.Window, h.TopWaitSource);
            Assert.Equal("PAGEIOLATCH_SH", h.TopWaitType);
            Assert.NotEqual(HealthSeverity.Unknown, h.WaitSeverity);
            Assert.Contains("in the last", h.WaitDisplayText);
        }

        // ── I4 / C7: last blocking / deadlock from SQLTriage's own store ──

        private BlockingHistoryService NewBlockingHistory() =>
            new(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, "blocking-" + Guid.NewGuid().ToString("N") + ".db"));

        [Fact]
        public async Task Last_blocking_none_only_when_this_poll_saw_blocking_and_watch_is_on()
        {
            using var history = NewBlockingHistory();
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured())),
                blockingHistory: history) { CommunityBuildForTests = false };
            var h = await Poll(svc, "last-none");
            Assert.Equal("Last: none in the last 30 days", h.BlockingDetailText);
            Assert.Equal("Last: none in the last 30 days", h.DeadlockDetailText);
        }

        [Fact]
        public async Task Last_blocking_not_recorded_when_this_login_cannot_see_blocking()
        {
            using var history = NewBlockingHistory();
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Refused())),
                blockingHistory: history) { CommunityBuildForTests = false };
            var h = await Poll(svc, "last-refused");
            Assert.Equal("Last: not recorded (this login cannot see blocking)", h.BlockingDetailText);
            Assert.Equal("Last: not recorded (this login cannot see deadlocks)", h.DeadlockDetailText);
        }

        [Fact]
        public async Task Last_blocking_not_recorded_while_watch_my_servers_is_off_in_a_community_build()
        {
            using var history = NewBlockingHistory();
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured())),
                blockingHistory: history) { CommunityBuildForTests = true };   // no AlertDefinitionService: the switch reads closed
            var h = await Poll(svc, "last-watch-off");
            Assert.Equal("Last: not recorded (blocking history is collected only while Watch my servers is on)", h.BlockingDetailText);
        }

        [Fact]
        public async Task Last_blocking_from_a_recorded_event_reads_minutes_ago()
        {
            using var history = NewBlockingHistory();
            await history.RecordBlockingEventAsync(new BlockingEvent
            {
                ServerName = "last-event", CapturedUtc = DateTime.UtcNow.AddMinutes(-7), BlockerSpid = 51, BlockedSpid = 52, DurationSeconds = 30,
            });
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => new HealthCheckFakes.Connection(HealthCheckFakes.Measured())),
                blockingHistory: history) { CommunityBuildForTests = false };
            var h = await Poll(svc, "last-event");
            Assert.Matches("^Last: (6|7)m ago$", h.BlockingDetailText);
        }

        // ── C12: the container fills every optional dependency ────────────

        [Fact]
        public void The_shared_container_gives_the_health_poll_its_pool_wait_window_and_blocking_history()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSharedServices(configuration);
            services.AddSingleton(new UserSettingsService(Path.Combine(_dir, "user-settings.json")));
            services.AddSingleton(new InstallProvenanceService(_dir));
            services.AddSingleton(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(_dir, "connections.json")));
            var defsPath = Path.Combine(_dir, "alert-definitions.json");
            U3DefinitionsFiles.Write(defsPath, new AlertGlobalDefaults());
            services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath));
            using var provider = services.BuildServiceProvider();

            var svc = provider.GetRequiredService<HealthCheckService>();
            Assert.True(svc.HasPool, "SqlConnectionPoolService was not injected (I3)");
            Assert.True(svc.HasWaitHistory, "WaitStatsHistoryService was not injected (I5)");
            Assert.True(svc.HasBlockingHistory, "BlockingHistoryService was not injected (I4)");
        }
    }

    /// <summary>Fakes for the health poll: a DbConnection whose command returns the batch's status rows.</summary>
    internal static class HealthCheckFakes
    {
        internal static DataTable Row(string part, int? error, string? message, params object?[] values)
        {
            var t = new DataTable(part);
            t.Columns.Add("part", typeof(string));
            t.Columns.Add("error_number", typeof(object));
            t.Columns.Add("error_message", typeof(object));
            for (var i = 0; i < values.Length; i++) t.Columns.Add("v" + i, typeof(object));
            var row = new object[3 + values.Length];
            row[0] = part;
            row[1] = error.HasValue ? error.Value : DBNull.Value;
            row[2] = (object?)message ?? DBNull.Value;
            for (var i = 0; i < values.Length; i++) row[3 + i] = values[i] ?? DBNull.Value;
            t.Rows.Add(row);
            return t;
        }

        internal static List<DataTable> Measured(long totalBlocked = 0, long deadlocks = 10, int? cpu = 12) => new()
        {
            Row("memory", null, null, 2048m, 10m, 0),
            Row("blocking", null, null, totalBlocked, 0m),
            Row("threads", null, null, 512, 400, 0, 0),
            Row("deadlocks", null, null, deadlocks),
            Row("topwait", null, null, "CXPACKET", 12345.6m),
            Row("cpu", null, null, cpu.HasValue
                ? $"<Record><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>{cpu.Value}</ProcessUtilization></SystemHealth></SchedulerMonitorEvent></Record>"
                : null),
        };

        internal static List<DataTable> Refused(int number = 300,
            string message = "VIEW SERVER STATE permission was denied on object 'server', database 'master'.")
            => HealthCheckService.BatchParts.Select(p => Row(p.Name, number, message)).ToList();

        internal static List<DataTable> Replace(List<DataTable> rows, DataTable with)
            => rows.Select(t => t.TableName == with.TableName ? with : t).ToList();

        internal sealed class Factory : IDbConnectionFactory
        {
            private readonly Func<IDbConnection> _open;
            public Factory(Func<IDbConnection> open) => _open = open;
            public string DataSourceType => "fake";
            public IDbConnection CreateConnection() => _open();
            public Task<IDbConnection> CreateConnectionAsync() => Task.FromResult(_open());
        }

        internal sealed class Connection : DbConnection
        {
            private readonly List<DataTable> _tables;
            public Connection(List<DataTable> tables) => _tables = tables;
            public List<string> Executed { get; } = new();
            // Fields, not properties: DbConnection is a Component, and the WinForms analyzer (WFO1000) treats a public
            // settable property on one as designer-serializable.
            public int FailAfterResults = -1;
            public Exception? Failure;
            public Exception? ExecuteFailure;

            public override string ConnectionString { get; set; } = "Server=fake";
            public override string Database => "master";
            public override string DataSource => "fake";
            public override string ServerVersion => "16.0.0";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) { }
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new Command(this);

            internal DbDataReader Execute(string text)
            {
                Executed.Add(text);
                if (ExecuteFailure != null) throw ExecuteFailure;
                return new Reader(_tables.Select(t => t.Copy()).ToArray(), FailAfterResults, Failure);
            }
        }

        private sealed class Command : DbCommand
        {
            private readonly Connection _conn;
            public Command(Connection conn) => _conn = conn;
            public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection { get; } = new SqlCommand().Parameters;
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => new SqlParameter();
            public override int ExecuteNonQuery() => throw new NotSupportedException("the health poll reads only");
            public override object? ExecuteScalar() => throw new NotSupportedException("the health poll uses one reader");
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => _conn.Execute(CommandText);
        }

        /// <summary>A reader over the status tables (DataTableReader is sealed, so this wraps one) that throws
        /// <c>failure</c> on the Nth NextResult (a timeout mid-batch).</summary>
        private sealed class Reader : DbDataReader
        {
            private readonly DataTableReader _r;
            private readonly int _failAfter;
            private readonly Exception? _failure;
            private int _results = 1;
            public Reader(DataTable[] tables, int failAfter, Exception? failure)
            {
                _r = new DataTableReader(tables);
                _failAfter = failAfter;
                _failure = failure;
            }

            public override bool NextResult()
            {
                if (_failure != null && _failAfter >= 0 && _results >= _failAfter) throw _failure;
                _results++;
                return _r.NextResult();
            }

            public override bool Read() => _r.Read();
            public override object this[int ordinal] => _r[ordinal];
            public override object this[string name] => _r[name];
            public override int Depth => _r.Depth;
            public override int FieldCount => _r.FieldCount;
            public override bool HasRows => _r.HasRows;
            public override bool IsClosed => _r.IsClosed;
            public override int RecordsAffected => _r.RecordsAffected;
            public override bool GetBoolean(int ordinal) => _r.GetBoolean(ordinal);
            public override byte GetByte(int ordinal) => _r.GetByte(ordinal);
            public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => _r.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
            public override char GetChar(int ordinal) => _r.GetChar(ordinal);
            public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => _r.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
            public override string GetDataTypeName(int ordinal) => _r.GetDataTypeName(ordinal);
            public override DateTime GetDateTime(int ordinal) => _r.GetDateTime(ordinal);
            public override decimal GetDecimal(int ordinal) => _r.GetDecimal(ordinal);
            public override double GetDouble(int ordinal) => _r.GetDouble(ordinal);
            public override Type GetFieldType(int ordinal) => _r.GetFieldType(ordinal);
            public override float GetFloat(int ordinal) => _r.GetFloat(ordinal);
            public override Guid GetGuid(int ordinal) => _r.GetGuid(ordinal);
            public override short GetInt16(int ordinal) => _r.GetInt16(ordinal);
            public override int GetInt32(int ordinal) => _r.GetInt32(ordinal);
            public override long GetInt64(int ordinal) => _r.GetInt64(ordinal);
            public override string GetName(int ordinal) => _r.GetName(ordinal);
            public override int GetOrdinal(string name) => _r.GetOrdinal(name);
            public override string GetString(int ordinal) => _r.GetString(ordinal);
            public override object GetValue(int ordinal) => _r.GetValue(ordinal);
            public override int GetValues(object[] values) => _r.GetValues(values);
            public override bool IsDBNull(int ordinal) => _r.IsDBNull(ordinal);
            public override System.Collections.IEnumerator GetEnumerator() => ((System.Collections.IEnumerable)_r).GetEnumerator();
        }
    }
}
