/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// D2, LIVE (lane bundle-client-reported-sqltriage-bugs): DiagnosticProcedureInstallCheck through the real runner and a real server.
// Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to an instance reached with Windows authentication.
//
// WHAT IT TOUCHES: one procedure per test, dbo.[_SQLT_TEST_procinst_<token>(R)] in master, created and dropped by the test, and
// one script file with the same name in the test bin's scripts folder, deleted by the test. It installs no real diagnostic
// procedure and writes no real output table, so it is safe on the default instance (ruling 2026-11-02). One test grants EXECUTE on
// its own throwaway procedure to public, which needs no new login; the grant goes with the procedure.

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class DiagnosticProcedureInstallCheckLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";

        private readonly ITestOutputHelper _out;
        public DiagnosticProcedureInstallCheckLiveTests(ITestOutputHelper output) => _out = output;

        private sealed class Rig
        {
            public string Instance { get; } = LiveFactAttribute.RequireArmed(InstanceVar);
            public string FileStem { get; } = "_SQLT_TEST_procinst_" + Guid.NewGuid().ToString("N")[..12];
            public string Name => FileStem + "®";
            public string Quoted => "dbo.[" + Name + "]";
            public string ScriptFile => Path.Combine(AppContext.BaseDirectory, "scripts", FileStem + ".sql");

            public string Master => new SqlConnectionStringBuilder
            {
                DataSource = Instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;

            /// <summary>Line endings as the shipped scripts have them.</summary>
            public void WriteScript(string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ScriptFile)!);
                // The sys read is what every shipped install script has: SqlSafetyValidator waives a CREATE/ALTER only in a batch that reads sys.*.
                File.WriteAllText(ScriptFile, ("SELECT TOP (0) name FROM sys.objects;\nGO\n" + text).Replace("\r\n", "\n").Replace("\n", "\r\n"));
            }

            public string Stub => $"IF OBJECT_ID(N'{Quoted}') IS NULL\n  EXEC (N'CREATE PROCEDURE {Quoted} AS RETURN 0;');\nGO\n";

            public async Task ExecAsync(string sql)
            {
                await using var cn = new SqlConnection(Master);
                await cn.OpenAsync();
                await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
                await cmd.ExecuteNonQueryAsync();
            }

            public async Task<(int? ObjectId, string? Definition)> ReadAsync()
            {
                await using var cn = new SqlConnection(Master);
                await cn.OpenAsync();
                await using var cmd = new SqlCommand("SELECT OBJECT_ID(@q), OBJECT_DEFINITION(OBJECT_ID(@q));", cn) { CommandTimeout = 30 };
                cmd.Parameters.AddWithValue("@q", Quoted);
                await using var rd = await cmd.ExecuteReaderAsync();
                await rd.ReadAsync();
                return (rd.IsDBNull(0) ? null : rd.GetInt32(0), rd.IsDBNull(1) ? null : rd.GetString(1));
            }

            /// <summary>EXECUTE rows for public on the procedure as it is now.</summary>
            public async Task<int> ExecuteGrantsToPublicAsync()
            {
                await using var cn = new SqlConnection(Master);
                await cn.OpenAsync();
                await using var cmd = new SqlCommand(
                    "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID(@q) "
                    + "AND grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public') AND permission_name = N'EXECUTE';", cn) { CommandTimeout = 30 };
                cmd.Parameters.AddWithValue("@q", Quoted);
                return (int)(await cmd.ExecuteScalarAsync())!;
            }

            public Task<ScriptExecutionResult> RunAsync(bool reinstall = false, DdlJournal? journal = null, UserSettingsService? settings = null,
                System.Threading.CancellationToken ct = default)
            {
                var runner = new DiagnosticScriptRunner(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                    NullLogger<DiagnosticScriptRunner>.Instance, journal: journal, userSettings: settings);
                var config = new ScriptConfiguration
                {
                    Id = FileStem,
                    Name = FileStem,
                    Description = "D2 live test fixture.",
                    ScriptPath = FileStem + ".sql",
                    ExecutionTest = "SELECT 0 AS ToRun;",   // always "reuse", the case the check must overrule
                    ExecutionParameters = "EXEC " + Quoted,
                    SqlQueryForOutput = "",
                    Enabled = true,
                    TimeoutSeconds = 60,
                    Category = "Diagnostic",
                    ExecutionOrder = 99,
                    ExportToCsv = false,
                };
                var connection = new ServerConnection
                {
                    ServerNames = Instance,
                    Database = "master",
                    UseWindowsAuthentication = true,
                    TrustServerCertificate = true,
                };
                return runner.ExecuteScriptAsync(config, connection, Instance, ct, reinstallProcedures: reinstall);
            }

            public async Task CleanAsync()
            {
                try { File.Delete(ScriptFile); } catch (IOException) { }
                await ExecAsync($"IF OBJECT_ID(N'{Quoted}') IS NOT NULL DROP PROCEDURE {Quoted};");
            }
        }

        /// <summary>The audit log's outcome for the install, from a run journalled into this folder.</summary>
        private static string InstallOutcome(AuditLogService audit, string folder)
        {
            audit.Flush();
            var line = Directory.GetFiles(folder, "audit-*.jsonl").SelectMany(File.ReadAllLines)
                .Single(l => l.Contains("\"Operation\":\"install\"") && l.Contains("\"Outcome\":"));
            return line.Contains("\"Outcome\":\"" + AuditLogService.DdlOutcomes.Succeeded + "\"") ? AuditLogService.DdlOutcomes.Succeeded
                : line.Contains("\"Outcome\":\"" + AuditLogService.DdlOutcomes.Failed + "\"") ? AuditLogService.DdlOutcomes.Failed : line;
        }

        private sealed class AuditFolder : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "procinst-live-" + Guid.NewGuid().ToString("N"));
            public AuditFolder() => Directory.CreateDirectory(Path);
            public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
        }

        private void Print(string label, ScriptExecutionResult r) =>
            _out.WriteLine($"{label}: success={r.Success} reused={r.ReusedPreviousExecution} err={r.ErrorMessage ?? "none"} notices={string.Join(" | ", r.AutomaticDropNotices)}");

        /// <summary>GAP-3: a new procedure text, its EXEC cancelled. The next run sees before = after and must still run fresh;
        /// only after an EXEC reached its end does ToRun=0 reuse. The record is a temp folder through the settings file's seam.</summary>
        [LiveFact(InstanceVar)]
        public async Task A_cancelled_exec_after_a_change_leaves_the_next_run_fresh()
        {
            var rig = new Rig();
            using var folder = new AuditFolder();
            var settings = new UserSettingsService(Path.Combine(folder.Path, "user-settings.json"));
            try
            {
                rig.WriteScript(rig.Stub + $"ALTER PROCEDURE {rig.Quoted} AS SELECT 'one' AS Which;\n");
                var first = await rig.RunAsync(settings: settings);
                Print("first run", first);
                first.Success.Should().BeTrue();

                rig.WriteScript(rig.Stub + $"ALTER PROCEDURE {rig.Quoted} AS WAITFOR DELAY '00:00:12'; SELECT 'two' AS Which;\n");
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
                var cancelled = await rig.RunAsync(settings: settings, ct: cts.Token);
                Print("cancelled", cancelled);
                cancelled.Success.Should().BeFalse("the EXEC was cancelled");
                (await rig.ReadAsync()).Definition.Should().Contain("'two'", "the ALTER had landed before the cancel");

                var fresh = await rig.RunAsync(settings: settings);
                Print("after the cancel", fresh);
                fresh.Success.Should().BeTrue();
                fresh.ReusedPreviousExecution.Should().BeFalse("the run that changed the procedure never finished its EXEC");

                var reused = await rig.RunAsync(settings: settings);
                Print("after a finished EXEC", reused);
                reused.ReusedPreviousExecution.Should().BeTrue("this text's EXEC reached its end");
            }
            finally { await rig.CleanAsync(); }
        }

        /// <summary>Unchanged reuses (today's behaviour); the option forces a drop, a create and a fresh run; a changed script
        /// never reuses, option or not.</summary>
        [LiveFact(InstanceVar)]
        public async Task Reuse_follows_the_definition_and_the_option()
        {
            var rig = new Rig();
            try
            {
                rig.WriteScript(rig.Stub + $"ALTER PROCEDURE {rig.Quoted} AS SELECT 'one' AS Which;\n");
                var first = await rig.RunAsync();
                Print("first run", first);
                first.Success.Should().BeTrue();
                first.ReusedPreviousExecution.Should().BeFalse("a new procedure is never reused");

                var second = await rig.RunAsync();
                Print("second run", second);
                second.Success.Should().BeTrue();
                second.ReusedPreviousExecution.Should().BeTrue("the same text was ALTERed over itself, and modify_date moving does not count");
                var before = await rig.ReadAsync();

                var forced = await rig.RunAsync(reinstall: true);
                Print("reinstall", forced);
                forced.Success.Should().BeTrue();
                forced.ReusedPreviousExecution.Should().BeFalse("the option ignores ToRun=0");
                forced.AutomaticDropNotices.Should().BeEmpty("the option's own drop has its own confirm line");
                var after = await rig.ReadAsync();
                after.ObjectId.Should().NotBe(before.ObjectId, "dropped and re-created, not altered");
                _out.WriteLine("stored text starts: " + after.Definition?[..Math.Min(40, after.Definition.Length)].ReplaceLineEndings(" "));

                rig.WriteScript(rig.Stub + $"ALTER PROCEDURE {rig.Quoted} AS SELECT 'two' AS Which;\n");
                var changed = await rig.RunAsync();
                Print("changed script", changed);
                changed.Success.Should().BeTrue();
                changed.ReusedPreviousExecution.Should().BeFalse("the definition changed in this run");
                (await rig.ReadAsync()).Definition.Should().Contain("'two'");
            }
            finally { await rig.CleanAsync(); }
        }

        /// <summary>The Check_BP_Servers shape: a plain CREATE over an older copy meets 2714, which the runner has always tolerated
        /// silently. The check drops the old copy and the second pass installs the shipped one.</summary>
        [LiveFact(InstanceVar)]
        public async Task A_create_that_meets_an_older_procedure_replaces_it_and_runs_fresh()
        {
            var rig = new Rig();
            try
            {
                await rig.ExecAsync($"CREATE PROCEDURE {rig.Quoted} AS SELECT 'old' AS Which;");
                await rig.ExecAsync($"GRANT EXECUTE ON {rig.Quoted} TO public;");
                (await rig.ExecuteGrantsToPublicAsync()).Should().Be(1, "the grant is there before the run");
                rig.WriteScript($"CREATE PROCEDURE {rig.Quoted} AS SELECT 'new' AS Which;\n");
                var r = await rig.RunAsync();
                Print("run", r);
                r.Success.Should().BeTrue();
                r.ReusedPreviousExecution.Should().BeFalse();
                (await rig.ReadAsync()).Definition.Should().Contain("'new'").And.NotContain("'old'");
                r.AutomaticDropNotices.Should().Equal(AutomaticDropCopy.ReCreated(rig.Name, rig.Instance));
                (await rig.ExecuteGrantsToPublicAsync()).Should().Be(0, "the sentence says the permission was lost, and it was");
            }
            finally { await rig.CleanAsync(); }
        }

        /// <summary>The invariant's sharp end: an ALTER the server cannot compile. It must still PARSE: a script ScriptDom cannot read names no
        /// procedure, so the check has nothing to check (a shipped script always parses: Every_enabled_shipped_script_is_in_the_check). Before the check the old procedure ran with no
        /// error. Now the old copy is gone, nothing runs, and the result names the procedure and the first error's number.</summary>
        [LiveFact(InstanceVar)]
        public async Task A_failed_alter_never_runs_the_older_procedure()
        {
            var rig = new Rig();
            try
            {
                await rig.ExecAsync($"CREATE PROCEDURE {rig.Quoted} AS SELECT 'old' AS Which;");
                rig.WriteScript(rig.Stub + $"ALTER PROCEDURE {rig.Quoted} AS SELECT no_such_column FROM sys.objects;\n");
                using var folder = new AuditFolder();
                using var audit = new AuditLogService(folder.Path, startFlushTimer: false);
                var r = await rig.RunAsync(journal: new DdlJournal(audit, ledger: null));
                Print("run", r);
                r.Success.Should().BeFalse();
                r.ReusedPreviousExecution.Should().BeFalse();
                r.ErrorMessage.Should().Contain("did not run").And.Contain(rig.Name).And.Contain("SQL error 207");
                ((await rig.ReadAsync()).Definition ?? "").Should().NotContain("'old'");
                r.AutomaticDropNotices.Should().Equal(AutomaticDropCopy.Dropped(rig.Name, rig.Instance));
                InstallOutcome(audit, folder.Path).Should().Be(AuditLogService.DdlOutcomes.Failed, "the second pass failed too");
            }
            finally { await rig.CleanAsync(); }
        }

        /// <summary>R2-7: the first pass fails for real (not 2714, which was never a batch warning), the old copy is dropped and the
        /// second pass is clean, so the install's journal row says Succeeded. Before round 7 it read Failed.</summary>
        [LiveFact(InstanceVar)]
        public async Task A_good_second_pass_journals_the_install_as_succeeded()
        {
            var rig = new Rig();
            try
            {
                await rig.ExecAsync($"CREATE PROCEDURE {rig.Quoted} AS SELECT 'old' AS Which;");
                rig.WriteScript($"IF OBJECT_ID(N'{rig.Quoted}') IS NOT NULL RAISERROR(N'an older copy is here', 16, 1);\nGO\n"
                    + $"CREATE PROCEDURE {rig.Quoted} AS SELECT 'new' AS Which;\n");
                using var folder = new AuditFolder();
                using var audit = new AuditLogService(folder.Path, startFlushTimer: false);
                var r = await rig.RunAsync(journal: new DdlJournal(audit, ledger: null));
                Print("run", r);
                r.Success.Should().BeTrue();
                (await rig.ReadAsync()).Definition.Should().Contain("'new'");
                r.AutomaticDropNotices.Should().Equal(AutomaticDropCopy.ReCreated(rig.Name, rig.Instance));
                InstallOutcome(audit, folder.Path).Should().Be(AuditLogService.DdlOutcomes.Succeeded);
            }
            finally { await rig.CleanAsync(); }
        }

        /// <summary>The comparison on a real server: a failed batch beside a good ALTER, with a non-ASCII name and CRLF text. The
        /// stored text must read as what shipped, or this procedure would be dropped.</summary>
        [LiveFact(InstanceVar)]
        public async Task A_failed_batch_beside_a_good_alter_keeps_the_procedure()
        {
            var rig = new Rig();
            try
            {
                rig.WriteScript(rig.Stub + $"/* a leading comment */\nALTER PROCEDURE {rig.Quoted}\n  @a INT = 1\nAS\nSELECT @a AS Which;\nGO\nRAISERROR(N'an unrelated batch', 16, 1);\n");
                (await rig.RunAsync()).Success.Should().BeTrue();
                var before = await rig.ReadAsync();
                var r = await rig.RunAsync();
                Print("second run", r);
                r.Success.Should().BeTrue();
                r.ErrorMessage.Should().BeNullOrEmpty();
                r.AutomaticDropNotices.Should().BeEmpty("nothing was dropped");
                (await rig.ReadAsync()).ObjectId.Should().Be(before.ObjectId, "the stored text is what shipped, so nothing was dropped");
            }
            finally { await rig.CleanAsync(); }
        }
    }
}
