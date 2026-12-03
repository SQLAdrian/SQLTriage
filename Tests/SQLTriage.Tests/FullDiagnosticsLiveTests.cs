/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// LIVE, env-gated (lane service-first-u8-stage2, ruling R6; pattern PerfCheckLiveSmokeTests). Armed ONLY by
    /// FULLDIAG_LIVE_TARGET (the gate sets it to lpc:MSI\AG2 inside a sql-probe build-mutex window, with a snapshot of
    /// master objects and the three options before and a teardown after, R7). Unarmed it is SKIPPED by
    /// <see cref="LiveFactAttribute"/>. ⚠ These tests WRITE to the target: they install the five Full Diagnostics
    /// The REAL runner, the REAL RawDiagnosticsSettingGuard and a REAL DdlJournal over an AuditLogService in a temp dir.
    /// </summary>
    public class FullDiagnosticsLiveTests : IDisposable
    {
        private const string Var = "FULLDIAG_LIVE_TARGET";
        // Gate G-01: the audit log stores the event as its numeric AuditEventType (DdlAttempted = 50, DdlCompleted = 51).
        private const string Attempted = "\"EventType\":50";
        private const string Completed = "\"EventType\":51";
        private readonly ITestOutputHelper _out;
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "fulldiag-live-" + Guid.NewGuid().ToString("N"));

        public FullDiagnosticsLiveTests(ITestOutputHelper output)
        {
            _out = output;
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose() { try { Directory.Delete(_tempDir, true); } catch { } }

        /// <summary>Gate G-01 (2026-10-10): the runner's own loader reads the RUNTIME config folder, which a test process
        /// does not have, so these tests read the SHIPPED script configurations through ShippedConfig (the census
        /// ShippedConfigResolutionCensusTests forbids naming the runtime folder) and hand each one to the runner.</summary>
        private static List<ScriptConfiguration> ShippedConfigs() =>
            JsonSerializer.Deserialize<List<ScriptConfiguration>>(ShippedConfig.ReadAllText("script-configurations.json"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        private static string RequireTarget()
        {
            var t = Environment.GetEnvironmentVariable(Var);
            Assert.False(string.IsNullOrWhiteSpace(t), Var + " is not set; this test should have been SKIPPED by LiveFactAttribute.");
            return t!;
        }

        private static string Master(string target) => new SqlConnectionStringBuilder
        {
            DataSource = target, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true,
            ConnectTimeout = 15, ApplicationName = "SQLTriage.Tests.FullDiagnosticsLive", Pooling = false,
        }.ConnectionString;

        private static ServerConnection Conn(string target) => new()
        {
            ServerNames = target, Database = "master", UseWindowsAuthentication = true, TrustServerCertificate = true,
        };

        private static Dictionary<string, int> Options(string target)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var cmd = new SqlCommand("SELECT name, CONVERT(INT, value_in_use) FROM sys.configurations WHERE name IN "
                + "(N'xp_cmdshell', N'Ole Automation Procedures', N'show advanced options')", c);
            using var r = cmd.ExecuteReader();
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            while (r.Read()) d[r.GetString(0)] = r.GetInt32(1);
            return d;
        }

        private static void SetOption(string target, string name, int value)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var cmd = new SqlCommand("EXEC sys.sp_configure @configname = @n, @configvalue = @v; RECONFIGURE;", c);
            cmd.Parameters.AddWithValue("@n", name);
            cmd.Parameters.AddWithValue("@v", value);
            cmd.ExecuteNonQuery();
        }

        private (DiagnosticScriptRunner Runner, AuditLogService Audit, CapturingLogger Log) NewRunner()
        {
            var audit = new AuditLogService(Path.Combine(_tempDir, "audit"), startFlushTimer: false);
            var ledger = new ChangeItemService(NullLogger<ChangeItemService>.Instance, audit: null, dbPath: Path.Combine(_tempDir, "ledger.db"));
            var log = new CapturingLogger(_out);
            var runner = new DiagnosticScriptRunner(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance), log,
                journal: new DdlJournal(audit, ledger));
            return (runner, audit, log);
        }

        private List<string> AuditLines()
        {
            var dir = Path.Combine(_tempDir, "audit");
            return Directory.Exists(dir) ? Directory.GetFiles(dir, "audit-*.jsonl").SelectMany(File.ReadAllLines).ToList() : new();
        }

        /// <summary>L8-1 step 2: every enabled script journals an "install" pair, and every one with an EXEC or an output
        /// query a "run" pair, on ddl.diagnostic-install, each attempt with an outcome; the app version line is the
        /// assembly's version.</summary>
        [LiveFact(Var)]
        public async Task All_five_journal()
        {
            var target = RequireTarget();
            var (runner, audit, _) = NewRunner();
            var enabled = ShippedConfigs().Where(c => c.Enabled).OrderBy(c => c.ExecutionOrder).ToList();
            enabled.Should().HaveCount(5, "five Full Diagnostics scripts ship enabled");
            foreach (var c in enabled)
            {
                var r = await runner.ExecuteScriptAsync(c, Conn(target), target);
                _out.WriteLine($"{c.Name}: success={r.Success} error={r.ErrorMessage}");
            }
            audit.Flush();
            var lines = AuditLines().Where(l => l.Contains("ddl.diagnostic-install")).ToList();
            var version = typeof(ScriptManifest).Assembly.GetName().Version!.ToString();
            foreach (var c in enabled)
            {
                lines.Should().Contain(l => l.Contains(Attempted) && l.Contains("-- script " + c.ScriptPath) && l.Contains("install"),
                    $"{c.Name} journals its install");
                if (!string.IsNullOrEmpty(c.ExecutionParameters) || !string.IsNullOrEmpty(c.SqlQueryForOutput))
                    lines.Count(l => l.Contains("-- script " + c.ScriptPath)).Should().BeGreaterThanOrEqualTo(4,
                        $"{c.Name}: an install pair and a run pair");
            }
            lines.Should().OnlyContain(l => !l.Contains("-- app version") || l.Contains("-- app version " + version));
            lines.Count(l => l.Contains(Completed)).Should().Be(lines.Count(l => l.Contains(Attempted)),
                "every attempt has an outcome");
        }

        /// <summary>L8-1 step 3 (B-04, amended 2026-10-10 after check 606 was removed from stpChecklist_Seguranca). Gate
        /// G-01: a fixture script through the runner is refused by SqlSafetyValidator before any SQL (sp_configure), so
        /// this proves the lowered direction at the GUARD level, live: read before, lower show advanced options from 1 to
        /// 0 on another connection (standing in for a script), RestoreAsync puts it back to 1. The runner's call into the
        /// guard is covered by DiagnosticScriptRunnerGuardWiringTests and by Opt_in_timeout_kill_restore's log check.</summary>
        [LiveFact(Var)]
        public async Task Lowered_option_is_restored()
        {
            var target = RequireTarget();
            var snapshot = Options(target);
            try
            {
                SetOption(target, "show advanced options", 1);
                var log = new CapturingLogger(_out);
                var guard = new RawDiagnosticsSettingGuard(Master(target), target, log);
                var before = await guard.ReadAsync(CancellationToken.None);
                SetOption(target, "show advanced options", 0);
                await guard.RestoreAsync(before, "fulldiag-live-lower-sao", runSessionId: null, journal: null);
                Options(target)["show advanced options"].Should().Be(1, "the guard restores the lowered option");
                log.Lines.Should().Contain(l => l.Contains("[FullAudit] restored show advanced options to 1 after fulldiag-live-lower-sao"));
            }
            finally
            {
                foreach (var o in RawDiagnosticsSettingGuard.Options)
                    if (Options(target)[o] != snapshot[o]) SetOption(target, o, snapshot[o]);
            }
        }

        /// <summary>L8-1b: sp_triage opted in (@EnableXpCmdShell = 1), stopped two ways once xp_cmdshell is on: the command
        /// times out (5 s) and the run session is KILLed. Each time the run fails, the GUARD logs its restore (the script's
        /// own end-of-run restore cannot run after an abort), both settings end where they started, and no false "still
        /// has a request" wait is logged (gate G-03). Requires xp_cmdshell = 0 on the target first.
        /// RESIDUAL, recorded (gate GT-01, probe P5 on lpc:MSI\AG2, 2026-10-12): a CANCEL of this run is NOT asserted
        /// here. A cancel sent while sp_triage runs its xp_cmdshell host probes takes effect only after them: SQL Server
        /// does not stop the xp_cmdshell work on an attention, the script reaches its own end-of-run restore, and the run
        /// is reported cancelled after it has in fact run to completion. The cancel leg of INV-8r is
        /// <see cref="Cancel_stops_sp_Blitz_mid_run"/>, mid-T-SQL, where an attention is acted on.</summary>
        [LiveFact(Var)]
        public async Task Opt_in_timeout_kill_restore()
        {
            var target = RequireTarget();
            var snapshot = Options(target);
            snapshot["xp_cmdshell"].Should().Be(0, "the target must start with xp_cmdshell off");
            try
            {
                foreach (var mode in new[] { "timeout", "kill" })
                {
                    var (runner, _, log) = NewRunner();
                    var shipped = ShippedConfigs().Single(x => x.ScriptPath == "SQLDBA.ORG.sp_triage.sql");
                    var c = new ScriptConfiguration
                    {
                        Id = shipped.Id, Name = shipped.Name, ScriptPath = shipped.ScriptPath, Enabled = true,
                        ExecutionParameters = "EXEC [dbo].[sp_triage®] @EnableXpCmdShell = 1",
                        SqlQueryForOutput = "", ExecutionTest = "", ExportToCsv = false,
                        TimeoutSeconds = mode == "timeout" ? 5 : 900,
                    };
                    var run = runner.ExecuteScriptAsync(c, Conn(target), target);
                    var sawOn = await WaitForXpOnAsync(target, run, TimeSpan.FromMinutes(3));
                    _out.WriteLine($"{mode}: xp_cmdshell seen on = {sawOn}");
                    int? killed = mode == "kill" && sawOn ? KillRun(target) : null;
                    if (mode == "kill")
                    {
                        _out.WriteLine($"kill: killed session {killed?.ToString() ?? "NONE"}");
                        killed.Should().NotBeNull("kill: a runner request must be found and KILLed, or this leg proves nothing");
                    }
                    var r = await run;
                    _out.WriteLine($"{mode}: success={r.Success} error={r.ErrorMessage}");
                    sawOn.Should().BeTrue($"{mode}: the opted-in script must switch xp_cmdshell on, or this case proves nothing");
                    r.Success.Should().BeFalse($"{mode}: the run was stopped, so the restore cannot be the script's own");
                    log.Lines.Should().Contain(l => l.Contains("[FullAudit] restored xp_cmdshell to 0"), $"{mode}: the guard restored it");
                    log.Lines.Should().NotContain(l => l.Contains("still has a request"), $"{mode}: no false wait (G-03)");
                    var after = Options(target);
                    after["xp_cmdshell"].Should().Be(snapshot["xp_cmdshell"], $"{mode}: xp_cmdshell is back");
                    after["show advanced options"].Should().Be(snapshot["show advanced options"], $"{mode}: show advanced options is back");
                }
            }
            finally
            {
                foreach (var o in RawDiagnosticsSettingGuard.Options)
                    if (Options(target)[o] != snapshot[o]) SetOption(target, o, snapshot[o]);
            }
        }

        /// <summary>INV-8r live leg (gate GT-01, grounded on gate probe P6, lpc:MSI\AG2, 2026-10-12: cancels at 6 s and
        /// 14 s returned in 53 ms and 31 ms): the shipped sp_Blitz is cancelled through the caller's token while its EXEC
        /// is running on the server. The run is reported cancelled (Success false, never an EXEC failure), it returns
        /// within a few seconds of Cancel, and no sp_Blitz request is left on the server.</summary>
        [LiveFact(Var)]
        public async Task Cancel_stops_sp_Blitz_mid_run()
        {
            var target = RequireTarget();
            var (runner, _, _) = NewRunner();
            var c = ShippedConfigs().Single(x => x.ScriptPath == "sp_Blitz.sql");
            using var cts = new CancellationTokenSource();
            var started = System.Diagnostics.Stopwatch.StartNew();
            var run = runner.ExecuteScriptAsync(c, Conn(target), target, cts.Token);
            // Mid-run: wait until the install is done (sp_Blitz exists, modified since this test started) and a runner
            // request is on the server (matched by session, RG-01), then 3 s more, so the cancel lands inside the EXEC.
            var since = ServerNow(target);
            var seenAt = TimeSpan.Zero;
            while (!run.IsCompleted && started.Elapsed < TimeSpan.FromMinutes(3))
            {
                if (InstalledSince(target, "sp_Blitz", since) && RunnerRequests(target) > 0) { seenAt = started.Elapsed; break; }
                await Task.Delay(250);
            }
            seenAt.Should().BeGreaterThan(TimeSpan.Zero, "precondition: sp_Blitz's EXEC must be seen running, or this case proves nothing");
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(3)));
            run.IsCompleted.Should().BeFalse("precondition: sp_Blitz is still running when the cancel is sent");
            RunnerRequests(target).Should().BeGreaterThan(0, "precondition: a runner request is on the server at Cancel");

            var cancelAt = started.Elapsed;
            cts.Cancel();
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
            var returnedAfter = started.Elapsed - cancelAt;
            finished.Should().BeSameAs(run, "the run returns after Cancel");
            var r = await run;
            _out.WriteLine($"seen running at {seenAt.TotalMilliseconds:F0} ms; cancel at {cancelAt.TotalMilliseconds:F0} ms; "
                + $"returned {returnedAfter.TotalMilliseconds:F0} ms later: success={r.Success} error={r.ErrorMessage}");
            r.Success.Should().BeFalse("the run was cancelled");
            r.ErrorMessage.Should().Contain("cancelled", "a cancel is reported as a cancel (INV-8r), never as an EXEC failure");
            returnedAfter.Should().BeLessThan(TimeSpan.FromSeconds(5), "an attention mid-T-SQL stops the command promptly (P6: 31-53 ms)");
            await Task.Delay(1000);
            RunnerRequests(target).Should().Be(0, "no runner request is left on the server");
        }

        // ---- stage 2b (critics B-14, C-04, C-13): the footprint and the clean-up, live ----

        private sealed record LiveObject(string Database, string Schema, string Name, string Kind);

        /// <summary>The C-13 snapshot: sys.objects (is_ms_shipped = 0, parent_object_id = 0) and user types in master and msdb.</summary>
        private static HashSet<LiveObject> Objects(string target)
        {
            var set = new HashSet<LiveObject>();
            using var c = new SqlConnection(Master(target));
            c.Open();
            foreach (var db in new[] { "master", "msdb" })
            {
                using var cmd = new SqlCommand(
                    $"SELECT s.name, o.name, o.type_desc FROM [{db}].sys.objects o JOIN [{db}].sys.schemas s ON s.schema_id = o.schema_id "
                    + "WHERE o.is_ms_shipped = 0 AND o.parent_object_id = 0 "
                    + $"UNION ALL SELECT s.name, t.name, 'TYPE' FROM [{db}].sys.types t JOIN [{db}].sys.schemas s ON s.schema_id = t.schema_id WHERE t.is_user_defined = 1", c);
                using var r = cmd.ExecuteReader();
                while (r.Read()) set.Add(new LiveObject(db, r.GetString(0), r.GetString(1), KindOf(r.GetString(2))));
            }
            return set;
        }

        private static string KindOf(string typeDesc) => typeDesc switch
        {
            "SQL_STORED_PROCEDURE" or "CLR_STORED_PROCEDURE" => nameof(DisclosedKind.Procedure),
            "VIEW" => nameof(DisclosedKind.View),
            "USER_TABLE" => nameof(DisclosedKind.Table),
            "TYPE" => nameof(DisclosedKind.Type),
            _ when typeDesc.EndsWith("_FUNCTION", StringComparison.Ordinal) => nameof(DisclosedKind.Function),
            _ => "UNKNOWN:" + typeDesc,
        };

        private static List<ScriptConfiguration> Enabled() => ShippedConfigs().Where(c => c.Enabled).OrderBy(c => c.ExecutionOrder).ToList();

        /// <summary>L8-E1 at the lane SHA (B-14): the objects a first run of the five creates (the diff of the C-13
        /// snapshot) are EXACTLY the ScriptDom objects plus the footprint's runtimeObjects. Requires a target on which none
        /// of them exists yet (the gate's teardown). Fails, by design, while the footprint is unmeasured (R5 pending).</summary>
        [LiveFact(Var)]
        public async Task All_five_match_the_footprint()
        {
            var target = RequireTarget();
            var (runner, _, _) = NewRunner();
            var enabled = Enabled();
            enabled.Should().HaveCount(5);
            var disclosure = RawDiagnosticsDisclosure.ForSelected(enabled, AppContext.BaseDirectory);
            disclosure.Should().OnlyContain(d => !d.EditedSinceMeasured, "the test runs the shipped text");
            disclosure.Should().OnlyContain(d => d.RuntimeObjectsMeasured, "the footprint carries a measured runtimeObjects list for every script (R5)");
            var expected = disclosure.SelectMany(d => d.Objects.Concat(d.RuntimeObjects))
                .Select(o => new LiveObject(o.Database, o.Schema, o.Name, o.Kind.ToString())).ToHashSet();

            var before = Objects(target);
            before.Intersect(expected).Should().BeEmpty("the target must start without any Full Diagnostics object (run the teardown first)");
            foreach (var c in enabled)
            {
                var r = await runner.ExecuteScriptAsync(c, Conn(target), target);
                _out.WriteLine($"{c.Name}: success={r.Success} error={r.ErrorMessage}");
            }
            var created = Objects(target).Except(before).ToHashSet();
            foreach (var o in created.OrderBy(o => o.ToString())) _out.WriteLine("created: " + o);
            created.Should().NotContain(o => o.Kind.StartsWith("UNKNOWN", StringComparison.Ordinal), "an unknown type_desc needs a ruling (C-13)");
            created.Should().BeEquivalentTo(expected, "the confirm step names exactly what a first run creates (INV-8d)");
        }

        /// <summary>L8-1c (INV-8m): a procedure that existed before the run survives; the procedures a ticked run created
        /// are dropped through the real DiagnosticProcedureCleanup on a NEW connection; D3: the result tables a ticked run
        /// created are dropped too, and one that was there before the run is kept and named. Requires a target on which none
        /// of the candidate procedures exists yet. Needs a rig; never armed on the default instance (ruling 2026-11-02).</summary>
        [LiveFact(Var)]
        public async Task Cleanup_drops_only_what_this_run_created()
        {
            var target = RequireTarget();
            var (runner, audit, log) = NewRunner();
            var enabled = Enabled();
            var disclosure = RawDiagnosticsDisclosure.ForSelected(enabled, AppContext.BaseDirectory);
            var candidates = DiagnosticProcedureCleanup.CandidatesOf(disclosure);
            candidates.Should().Contain("sp_ineachdb");
            bool Exists(string name) => Objects(target).Any(o => o.Database == "master" && o.Schema == "dbo" && o.Name == name && o.Kind == "Procedure");
            candidates.Where(Exists).Should().BeEmpty("the target must start without the diagnostic procedures (run the teardown first)");

            // D3: which of the real result tables are there before the run decides each one's fate below.
            var tableCandidates = DiagnosticProcedureCleanup.TableCandidatesOf(disclosure);
            tableCandidates.Should().NotBeEmpty();
            bool TableExists(string name) => Objects(target).Any(o => o.Database == "master" && o.Schema == "dbo" && o.Name == name && o.Kind == "Table");
            var tablesBefore = tableCandidates.Where(TableExists).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Run 1, NOT ticked: sp_ineachdb now pre-exists for run 2.
            var first = enabled.Single(c => c.ScriptPath == "sp_ineachdb.sql");
            (await runner.ExecuteScriptAsync(first, Conn(target), target)).Success.Should().BeTrue();
            Exists("sp_ineachdb").Should().BeTrue();

            // Run 2, ticked, all five, scope around the server's run as the page does.
            var cleanup = await runner.BeginCleanupAsync(Conn(target), target, disclosure, removeCreatedProcedures: true, CancellationToken.None);
            cleanup.Active.Should().BeTrue("the snapshot was read");
            try
            {
                foreach (var c in enabled.Where(c => c != first))
                    _out.WriteLine($"{c.Name}: success={(await runner.ExecuteScriptAsync(c, Conn(target), target)).Success}");
            }
            finally { await cleanup.DisposeAsync(); }

            foreach (var w in cleanup.Warnings) _out.WriteLine("warning: " + w);
            cleanup.Warnings.Where(w => !w.Contains("kept the result table dbo.", StringComparison.Ordinal))
                .Should().BeEmpty("the only warning a clean run gives is a kept-table line");
            foreach (var name in tableCandidates)
            {
                if (tablesBefore.Contains(name))
                {
                    TableExists(name).Should().BeTrue($"{name} was there before the run: it is kept");
                    cleanup.KeptTables.Should().Contain(name);
                    cleanup.Warnings.Should().Contain(w => w.Contains("dbo." + name, StringComparison.Ordinal), $"{name} is named as kept");
                }
                else
                {
                    TableExists(name).Should().BeFalse($"{name} was absent before the run: the ticked run removes it");
                    cleanup.DroppedTables.Should().Contain(name);
                }
            }
            Exists("sp_ineachdb").Should().BeTrue("it existed before run 2: the clean-up never drops it");
            candidates.Where(n => n != "sp_ineachdb").Where(Exists).Should().BeEmpty("every procedure run 2 created is gone");
            cleanup.Dropped.Should().NotBeEmpty();
            log.Lines.Should().Contain(l => l.Contains("[FullAudit] removed procedure dbo.") && l.Contains("created by this run"));
            log.Lines.Should().Contain(l => l.Contains("[FullAudit] removed table dbo.") && l.Contains("created by this run"));
            audit.Flush();
            AuditLines().Count(l => l.Contains("ddl.diagnostic-cleanup") && l.Contains(Attempted)).Should().Be(cleanup.Dropped.Count + cleanup.DroppedTables.Count,
                "every drop is journalled first");
        }

        private static async Task<bool> WaitForXpOnAsync(string target, Task run, TimeSpan max)
        {
            var deadline = DateTime.UtcNow + max;
            while (DateTime.UtcNow < deadline && !run.IsCompleted)
            {
                if (Options(target)["xp_cmdshell"] == 1) return true;
                await Task.Delay(250);
            }
            return Options(target)["xp_cmdshell"] == 1;
        }

        /// <summary>The runner's requests on the target: sessions whose program_name is the app's own "SQLTriage"
        /// (ServerConnection's ApplicationName; this class's helpers use another name, and lpc:MSI\AG2 is not monitored).
        /// Matched by SESSION, never by SQL text (re-gate RG-01/RG-02: while sp_Blitz or sp_triage runs dynamic SQL or
        /// xp_cmdshell, the request's sql_handle is that inner batch, so a text match on the procedure name finds nothing).</summary>
        private const string RunnerRequestsSql =
            "FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id "
            + "WHERE r.session_id <> @@SPID AND s.is_user_process = 1 AND s.program_name = N'SQLTriage'";

        private static int RunnerRequests(string target)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var cmd = new SqlCommand("SELECT COUNT(*) " + RunnerRequestsSql, c);
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private static DateTime ServerNow(string target)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var cmd = new SqlCommand("SELECT SYSDATETIME()", c);
            return (DateTime)cmd.ExecuteScalar()!;
        }

        /// <summary>dbo.<paramref name="proc"/> exists in master and was created or altered at or after <paramref name="since"/>
        /// (server clock): the runner's install step for it has finished.</summary>
        private static bool InstalledSince(string target, string proc, DateTime since)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var cmd = new SqlCommand("SELECT COUNT(*) FROM master.sys.procedures WHERE schema_id = SCHEMA_ID(N'dbo') "
                + "AND name = @n AND modify_date >= @since", c);
            cmd.Parameters.AddWithValue("@n", proc);
            cmd.Parameters.Add("@since", System.Data.SqlDbType.DateTime2).Value = since;
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
        }

        /// <summary>KILLs the runner's oldest running request; returns the killed session id, or null when none was found
        /// (the caller asserts non-null: a KILL leg that killed nothing proves nothing, re-gate RG-02).</summary>
        private static int? KillRun(string target)
        {
            using var c = new SqlConnection(Master(target));
            c.Open();
            using var find = new SqlCommand("SELECT TOP (1) r.session_id " + RunnerRequestsSql + " ORDER BY r.start_time", c);
            var spid = find.ExecuteScalar();
            if (spid is null || spid is DBNull) return null;
            var id = Convert.ToInt32(spid, System.Globalization.CultureInfo.InvariantCulture);
            using var kill = new SqlCommand("KILL " + id.ToString(System.Globalization.CultureInfo.InvariantCulture), c);
            kill.ExecuteNonQuery();
            return id;
        }

        private sealed class CapturingLogger : ILogger<DiagnosticScriptRunner>
        {
            private readonly ITestOutputHelper _out;
            public readonly ConcurrentQueue<string> Lines = new();
            public CapturingLogger(ITestOutputHelper output) => _out = output;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var s = formatter(state, exception);
                Lines.Enqueue(s);
                try { _out.WriteLine($"[{logLevel}] {s}"); } catch { }
            }
        }
    }
}
