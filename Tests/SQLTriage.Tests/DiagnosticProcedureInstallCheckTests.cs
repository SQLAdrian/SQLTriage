/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// D2 (lane bundle-client-reported-sqltriage-bugs): the procedure that runs is the one this build shipped, and output is
    /// never reused across a changed procedure. Each branch of <see cref="DiagnosticProcedureInstallCheck"/> on the fake
    /// server the clean-up tests use, driven the way the runner drives it: BeforeInstallAsync, the batches (here the test
    /// changes the fake's definition), AfterInstallAsync. The real server is DiagnosticProcedureInstallCheckLiveTests.
    /// </summary>
    public class DiagnosticProcedureInstallCheckTests
    {
        private const string Shipped = "AS SELECT 'new' AS Which;";
        private const string NewText = "CREATE PROCEDURE dbo.p " + Shipped;
        private const string OldText = "CREATE PROCEDURE dbo.p AS SELECT 'old' AS Which;";

        private readonly ITestOutputHelper _out;
        public DiagnosticProcedureInstallCheckTests(ITestOutputHelper output) => _out = output;

        private static DiagnosticProcedureInstallCheck Check(bool reinstall = false, DdlJournal? journal = null) =>
            new(new[] { new ShippedProcedure("p", Shipped) }, "script.sql", "S1", reinstall, journal, NullLogger.Instance);

        private static DiagnosticProcedureCleanupTests.CleanupServer Server() => new("S1");

        private static Task<DbConnection> Open(DiagnosticProcedureCleanupTests.CleanupServer s) => s.Open(CancellationToken.None);

        // ── GAP-2: not knowing is the fresh side ──

        /// <summary>A script ScriptDom cannot parse names no procedure, so the check has nothing to read. With a failed batch it
        /// cannot say what is on the server; with none, nothing went wrong and the run reuses as before.</summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task A_script_that_does_not_parse_plus_a_failed_batch_reuses_nothing(bool batchFailed, bool mayReuse)
        {
            var conn = await Open(Server());
            var check = new DiagnosticProcedureInstallCheck(Array.Empty<ShippedProcedure>(), "script.sql", "S1", false, null, NullLogger.Instance, scriptParseFailed: true);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            if (batchFailed) check.NoteBatchFailure("safe text", 102);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().Be(mayReuse);
            check.Refusal.Should().BeNull("no procedure is named, so there is none to refuse over");
        }

        /// <summary>The route: the manifest the runner builds carries the parse failure. A failed batch alone, on a script that
        /// parses and names no procedure, keeps today's answer.</summary>
        [Fact]
        public async Task The_manifest_carries_the_parse_failure_and_a_parsed_script_keeps_todays_answer()
        {
            const string broken = "SELECT FROM WHERE (((;";
            ScriptManifest.For("x.sql", new[] { broken }, broken, null, ScriptHashSource.OperatorSupplied).ScriptParseFailed.Should().BeTrue();
            ScriptManifest.For("x.sql", new[] { "SELECT 1;" }, "SELECT 1;", null, ScriptHashSource.OperatorSupplied).ScriptParseFailed.Should().BeFalse();

            var conn = await Open(Server());
            var check = new DiagnosticProcedureInstallCheck(Array.Empty<ShippedProcedure>(), "script.sql", "S1", false, null, NullLogger.Instance);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("safe text", 102);
            await check.AfterInstallAsync(conn, CancellationToken.None);
            check.MayReuseEarlierRows.Should().BeTrue();
        }

        // ── GAP-3: never reused across a changed procedure, even when the run that changed it did not finish ──

        private static DiagnosticProcedureInstallCheck Check(ProcedureChangeRecord record) =>
            new(new[] { new ShippedProcedure("p", Shipped) }, "script.sql", "S1", false, null, NullLogger.Instance, changeRecord: record);

        /// <summary>The install half of a run, as the runner drives it; <paramref name="install"/> is what the batches did.</summary>
        private static async Task<DiagnosticProcedureInstallCheck> InstallAsync(DiagnosticProcedureCleanupTests.CleanupServer s, ProcedureChangeRecord record, Action? install = null)
        {
            var conn = await Open(s);
            var check = Check(record);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            install?.Invoke();
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            return check;
        }

        /// <summary>The runner's two lines around its EXEC. Their place in the runner is the IL census below and the live test.</summary>
        private static async Task ExecAsync(DiagnosticProcedureInstallCheck check, Func<Task> exec)
        {
            try
            {
                await exec();
                check.NoteExecutionReachedEnd();
            }
            catch (OperationCanceledException) { }
            catch (Microsoft.Data.SqlClient.SqlException) { }
        }

        private static IEnumerable<object[]> Interruptions() => new[]
        {
            new object[] { "cancelled", (Func<Task>)(() => throw new OperationCanceledException()) },
            new object[] { "failed", (Func<Task>)(() => throw RawDiagnosticsTestSql.Error("Could not find stored procedure.")) },
        };

        public static IEnumerable<object[]> InterruptionRows => Interruptions();

        [Theory]
        [MemberData(nameof(InterruptionRows))]
        public async Task An_exec_that_did_not_end_leaves_the_next_run_fresh_until_one_ends(string shape, Func<Task> exec)
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            var s = Server();
            s.Install("p", OldText);

            var changing = await InstallAsync(s, record, () => s.Install("p", NewText));
            changing.MayReuseEarlierRows.Should().BeFalse("the definition changed in this run");
            await ExecAsync(changing, exec);
            record.IsOpen("S1", "script.sql").Should().BeTrue(shape);

            var next = await InstallAsync(s, record);
            next.MayReuseEarlierRows.Should().BeFalse($"before = after, but the run that changed it {shape} before its EXEC ended");
            await ExecAsync(next, () => Task.CompletedTask);
            record.IsOpen("S1", "script.sql").Should().BeFalse("this EXEC reached its end");

            (await InstallAsync(s, record)).MayReuseEarlierRows.Should().BeTrue("the rows now come from this text");
        }

        [Fact]
        public async Task A_completed_run_allows_reuse_and_an_unchanged_run_leaves_no_entry()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            var s = Server();
            s.Install("p", OldText);
            var changing = await InstallAsync(s, record, () => s.Install("p", NewText));
            await ExecAsync(changing, () => Task.CompletedTask);

            var unchanged = await InstallAsync(s, record);
            unchanged.MayReuseEarlierRows.Should().BeTrue();
            record.IsOpen("S1", "script.sql").Should().BeFalse("ToRun=0 skips the EXEC, so the install's own entry must not outlive the install");
        }

        [Fact]
        public async Task A_run_stopped_inside_its_install_leaves_the_next_run_fresh()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            var s = Server();
            s.Install("p", NewText);
            var conn = await Open(s);
            await Check(record).BeforeInstallAsync(conn, CancellationToken.None);   // stopped here: AfterInstallAsync never ran
            (await InstallAsync(s, record)).MayReuseEarlierRows.Should().BeFalse();
        }

        /// <summary>This run reuses nothing, so an EXEC stopped part way must leave the next run fresh too.</summary>
        [Fact]
        public async Task A_parse_failure_plus_a_failed_batch_keeps_the_entry_open_until_the_exec_ends()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            var conn = await Open(Server());
            var check = new DiagnosticProcedureInstallCheck(Array.Empty<ShippedProcedure>(), "script.sql", "S1", false, null, NullLogger.Instance, scriptParseFailed: true, changeRecord: record);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("safe text", 102);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().BeFalse();
            record.IsOpen("S1", "script.sql").Should().BeTrue();
            check.NoteExecutionReachedEnd();
            record.IsOpen("S1", "script.sql").Should().BeFalse();
        }

        /// <summary>An entry that exists and cannot be read (a folder in its place: the read is refused).</summary>
        [Fact]
        public async Task A_record_that_cannot_be_read_means_a_fresh_run()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            Directory.CreateDirectory(record.PathOf("S1", "script.sql"));
            // Asserted directly: the folder also makes the write fail, and that alone would keep the run fresh.
            record.IsOpen("S1", "script.sql").Should().BeTrue();
            var s = Server();
            s.Install("p", NewText);
            (await InstallAsync(s, record)).MayReuseEarlierRows.Should().BeFalse();
        }

        /// <summary>A folder that cannot be made (a file in its place): nothing can be recorded, so this run reuses nothing.</summary>
        [Fact]
        public async Task A_record_that_cannot_be_written_means_a_fresh_run()
        {
            using var dir = new TempDir();
            var taken = System.IO.Path.Combine(dir.Path, "taken");
            File.WriteAllText(taken, "x");
            var s = Server();
            s.Install("p", NewText);
            (await InstallAsync(s, new ProcedureChangeRecord(taken))).MayReuseEarlierRows.Should().BeFalse();
        }

        [Fact]
        public void Entries_do_not_collide_across_servers_or_scripts_and_hold_no_name()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            record.TryOpen("PRIVATESERVER", "script.sql").Should().BeTrue();
            record.IsOpen("OTHERSERVER", "script.sql").Should().BeFalse();
            record.IsOpen("PRIVATESERVER", "other.sql").Should().BeFalse();
            record.IsOpen("privateserver", "script.sql").Should().BeTrue("a server name is not case sensitive here");
            var file = Directory.GetFiles(dir.Path).Single();
            file.Should().NotContain("PRIVATESERVER");
            File.ReadAllText(file).Should().NotContain("PRIVATESERVER");
        }

        /// <summary>FullAudit runs scripts in parallel in one process: no entry is lost to another's write.</summary>
        [Fact]
        public void Parallel_scripts_lose_no_entry()
        {
            using var dir = new TempDir();
            var record = new ProcedureChangeRecord(dir.Path);
            Parallel.For(0, 64, i => record.TryOpen("S1", "s" + i + ".sql").Should().BeTrue());
            Enumerable.Range(0, 64).Should().OnlyContain(i => record.IsOpen("S1", "s" + i + ".sql"));
            Directory.GetFiles(dir.Path, "*.tmp").Should().BeEmpty();
        }

        /// <summary>Both hosts register UserSettingsService, and the runner has one constructor, so DI hands it over.</summary>
        [Fact]
        public void The_runner_takes_the_settings_service_and_passes_the_record_and_the_parse_failure_to_the_check()
        {
            typeof(DiagnosticScriptRunner).GetConstructors().Should().ContainSingle().Which.GetParameters()
                .Should().Contain(p => p.ParameterType == typeof(UserSettingsService));
            var source = System.IO.Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "DiagnosticScriptRunner.cs");
            var creation = CSharpSyntaxTree.ParseText(File.ReadAllText(source)).GetCompilationUnitRoot().DescendantNodes()
                .OfType<ObjectCreationExpressionSyntax>()
                .Single(o => o.Type.ToString().EndsWith(nameof(DiagnosticProcedureInstallCheck), StringComparison.Ordinal));
            var args = creation.ArgumentList!.Arguments.Select(a => a.ToString()).ToList();
            args.Should().Contain("manifest.ScriptParseFailed").And.Contain("_procedureChanges");
        }

        // ── Off: today's behaviour ──

        [Fact]
        public async Task An_unchanged_procedure_may_reuse_earlier_rows_and_nothing_is_dropped()
        {
            var s = Server();
            s.Install("p", NewText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().BeTrue("the definition did not change: ToRun=0 stands");
            check.Refusal.Should().BeNull();
            s.Drops.Should().BeEmpty("off, nothing is dropped");
        }

        [Fact]
        public async Task A_changed_procedure_never_reuses_earlier_rows()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Install("p", NewText);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().BeFalse("the definition changed in this run");
            s.Drops.Should().BeEmpty("a clean ALTER needs no drop");
        }

        [Fact]
        public async Task A_procedure_new_on_this_server_never_reuses_earlier_rows()
        {
            var s = Server();
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Install("p", NewText);
            await check.AfterInstallAsync(conn, CancellationToken.None);
            check.MayReuseEarlierRows.Should().BeFalse();
        }

        [Fact]
        public async Task A_definition_it_could_not_read_counts_as_changed_and_does_not_stop_a_clean_install()
        {
            var s = Server();
            s.Install("p", NewText);
            s.FailDefinitionRead = true;
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.FailDefinitionRead = false;
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().BeFalse("not knowing is treated as changed");
            check.Refusal.Should().BeNull("no batch failed, so the run goes on");
        }

        // ── A failed batch ──

        [Fact]
        public async Task A_failed_batch_beside_a_good_procedure_goes_on_with_no_drop()
        {
            var s = Server();
            s.Install("p", NewText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("an unrelated batch failed", 208);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().BeNull();
            s.Drops.Should().BeEmpty();
        }

        [Fact]
        public async Task A_failed_alter_drops_the_old_procedure_once_and_a_good_second_pass_goes_on()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue("send the batches once more");
            s.Drops.Should().Equal("p");
            s.Commands.Single(c => c.Text == DiagnosticProcedureCleanup.DropStatement).Parameters["@name"].Should().Be("p", "bound, never spliced");

            s.Install("p", NewText);   // the second pass
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().BeNull();
            check.MayReuseEarlierRows.Should().BeFalse();
        }

        [Fact]
        public async Task A_procedure_still_not_what_shipped_after_the_second_pass_refuses_the_run_with_the_first_error()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            s.Install("p", "CREATE PROCEDURE dbo.p AS RETURN 0;");   // the second pass left the stub
            check.NoteBatchFailure("a later failure", 102);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse("one retry, no more");
            check.Refusal.Should().Contain("script.sql did not run on S1").And.Contain("dbo.p")
                .And.Contain("the ALTER failed (SQL error 207)", "the first error is the root cause").And.NotContain("a later failure");
            s.Drops.Should().Equal("p");
        }

        [Fact]
        public async Task A_failed_batch_with_a_definition_it_cannot_read_refuses_without_a_blind_drop()
        {
            var s = Server();
            s.Install("p", null);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the ALTER failed", 229);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().NotBeNull();
            s.Drops.Should().BeEmpty();
        }

        [Fact]
        public async Task A_failed_create_with_no_procedure_sends_the_batches_again_then_refuses()
        {
            var s = Server();
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the CREATE failed", 102);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            s.Drops.Should().BeEmpty("there is nothing to drop");
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().NotBeNull();
        }

        // ── On: the operator's reinstall option ──

        [Fact]
        public async Task Reinstall_drops_before_the_batches_and_ignores_earlier_rows_even_when_the_text_is_the_same()
        {
            using var dir = new TempDir();
            using var audit = new AuditLogService(dir.Path, startFlushTimer: false);
            var s = Server();
            s.Install("p", NewText);
            var conn = await Open(s);
            var check = Check(reinstall: true, journal: new DdlJournal(audit, ledger: null));
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Drops.Should().Equal(new[] { "p" }, "dropped before the first batch");
            s.Exists("p").Should().BeFalse();
            s.Install("p", NewText);   // the batches re-create the SAME text
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.MayReuseEarlierRows.Should().BeFalse("the option ignores ToRun=0 whatever the definition did");
            check.Refusal.Should().BeNull();

            audit.Flush();
            var lines = Directory.GetFiles(dir.Path, "audit-*.jsonl").SelectMany(File.ReadAllLines).ToList();
            lines.Count(l => l.Contains(AuditLogService.DdlSurfaces.DiagnosticInstall) && l.Contains("\"EventType\":50")).Should().Be(1, "the drop is journalled first");
            lines.Should().Contain(l => l.Contains(AuditLogService.DdlSurfaces.DiagnosticInstall) && l.Contains("Succeeded"));
        }

        [Fact]
        public async Task Reinstall_with_no_procedure_on_the_server_has_nothing_to_drop()
        {
            var s = Server();
            var conn = await Open(s);
            var check = Check(reinstall: true);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Drops.Should().BeEmpty();
        }

        [Fact]
        public async Task A_failed_reinstall_drop_is_an_install_failure_and_the_shipped_text_still_goes_on()
        {
            var s = Server();
            s.Install("p", OldText);
            s.FailDrop = "p";
            var conn = await Open(s);
            var check = Check(reinstall: true);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Install("p", NewText);   // the ALTER overwrote it
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().BeNull();
        }

        // ── R2-1: every automatic drop that succeeded is told; R2-7: a later pass replaces the earlier pass's failures ──

        private const string ToldReCreated = "SQLTriage dropped and re-created dbo.p on S1 because the install failed. Any permission granted on it was lost.";
        private const string ToldDropped = "SQLTriage dropped dbo.p on S1 because the install failed. Any permission granted on it was lost.";

        [Fact]
        public void The_shared_copy_builds_each_sentence_word_for_word()
        {
            AutomaticDropCopy.ReCreated("p", "S1").Should().Be(ToldReCreated);
            AutomaticDropCopy.Dropped("p", "S1").Should().Be(ToldDropped);
        }

        [Fact]
        public async Task A_good_second_pass_says_dropped_and_re_created()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.AutomaticDropNotices.Should().BeEmpty();
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            check.AutomaticDropNotices.Should().Equal(new[] { ToldDropped }, "a run that stops here has only dropped it");
            s.Install("p", NewText);   // the second pass
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().BeNull();
            check.AutomaticDropNotices.Should().Equal(ToldReCreated);
        }

        [Fact]
        public async Task A_refused_second_pass_says_only_dropped_beside_the_refusal()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            s.Install("p", "CREATE PROCEDURE dbo.p AS RETURN 0;");   // the second pass left the stub
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().NotBeNull();
            check.AutomaticDropNotices.Should().Equal(ToldDropped);
        }

        [Fact]
        public async Task The_options_own_drop_adds_no_sentence()
        {
            var s = Server();
            s.Install("p", NewText);
            var conn = await Open(s);
            var check = Check(reinstall: true);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Drops.Should().Equal("p");
            s.Install("p", NewText);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.AutomaticDropNotices.Should().BeEmpty("the confirm dialog's ReinstallLine already said so");
        }

        [Fact]
        public async Task A_failed_automatic_drop_says_nothing()
        {
            var s = Server();
            s.Install("p", OldText);
            s.FailDrop = "p";
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            s.Drops.Should().BeEmpty();
            check.AutomaticDropNotices.Should().BeEmpty("nothing was dropped");
            s.Install("p", NewText);   // the ALTER overwrote it on the second pass
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.AutomaticDropNotices.Should().BeEmpty("nothing was dropped");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_journal_reason_names_the_permission_loss_on_both_paths(bool reinstall)
        {
            using var dir = new TempDir();
            using var audit = new AuditLogService(dir.Path, startFlushTimer: false);
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check(reinstall: reinstall, journal: new DdlJournal(audit, ledger: null));
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            if (!reinstall)
            {
                check.NoteBatchFailure("the ALTER failed", 207);
                (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            }
            s.Drops.Should().Equal("p");
            audit.Flush();
            var lines = Directory.GetFiles(dir.Path, "audit-*.jsonl").SelectMany(File.ReadAllLines).ToList();
            lines.Should().Contain(l => l.Contains(AuditLogService.DdlSurfaces.DiagnosticInstall) && l.Contains("any permission granted on it is lost"));
        }

        [Fact]
        public async Task A_later_pass_empties_the_earlier_passes_batch_failures_and_the_first_pass_does_not()
        {
            var s = Server();
            s.Install("p", OldText);
            var conn = await Open(s);
            var check = Check();
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            var warnings = new List<string> { "kept: not a later pass" };
            check.BeginInstallPass(warnings);
            warnings.Should().ContainSingle();
            check.NoteBatchFailure("the ALTER failed", 207);
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeTrue();
            check.BeginInstallPass(warnings);
            warnings.Should().BeEmpty("the journal row must say what the second pass did");
            s.Install("p", "CREATE PROCEDURE dbo.p AS RETURN 0;");
            (await check.AfterInstallAsync(conn, CancellationToken.None)).Should().BeFalse();
            check.Refusal.Should().Contain("the ALTER failed (SQL error 207)", "the check keeps its own first failure");
        }

        /// <summary>INV-8m holds: a procedure the option dropped existed before the run, so the clean-up keeps the re-created copy.</summary>
        [Fact]
        public async Task The_clean_up_keeps_a_procedure_the_option_re_created()
        {
            var s = Server();
            s.Install("p", NewText);
            var disclosure = new[] { RawDiagnosticsDisclosure.Analyse("x.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;", null) };
            var scope = await DiagnosticProcedureCleanup.BeginAsync(s.Open, "S1", disclosure, true, null, NullLogger.Instance, CancellationToken.None);
            var conn = await Open(s);
            var check = Check(reinstall: true);
            await check.BeforeInstallAsync(conn, CancellationToken.None);
            s.Install("p", NewText);
            await check.AfterInstallAsync(conn, CancellationToken.None);
            await scope.DisposeAsync();
            s.Exists("p").Should().BeTrue();
            s.Drops.Should().Equal(new[] { "p" }, "only the option's drop; the clean-up's snapshot had it");
        }

        // ── The pure parts ──

        [Theory]
        [InlineData(false, true, false, "Proceed")]
        [InlineData(false, false, false, "Proceed")]    // a clean install is trusted: the comparison cannot stop a healthy run
        [InlineData(false, null, false, "Proceed")]
        [InlineData(true, true, false, "Proceed")]
        [InlineData(true, true, true, "Proceed")]
        [InlineData(true, false, false, "DropAndReinstall")]
        [InlineData(true, false, true, "Refuse")]
        [InlineData(true, null, false, "Refuse")]
        [InlineData(true, null, true, "Refuse")]
        public void The_decision_table(bool batchFailed, bool? isShipped, bool retried, string expected) =>
            DiagnosticProcedureInstallCheck.Decide(batchFailed, isShipped, retried).ToString().Should().Be(expected);

        [Theory]
        [InlineData("CREATE PROCEDURE dbo.p AS SELECT 1;", true)]                     // the server may store ALTER as CREATE
        [InlineData("ALTER PROCEDURE [dbo].[p] AS SELECT 1;", true)]                  // or keep it
        [InlineData("/* a leading comment */\r\nALTER PROCEDURE dbo.p AS SELECT 1;\r\n", true)]
        [InlineData("CREATE PROCEDURE dbo.p AS SELECT 2;", false)]
        [InlineData("CREATE PROCEDURE dbo.p AS RETURN 0;", false)]
        public void The_stored_text_is_compared_by_what_follows_the_name(string stored, bool expected) =>
            DiagnosticProcedureInstallCheck.IsShipped(stored, "AS SELECT 1;").Should().Be(expected);

        [Fact]
        public void The_shipped_text_is_the_alter_not_the_stub_and_a_longer_name_does_not_match()
        {
            var batches = new[]
            {
                "IF OBJECT_ID('dbo.sp_x®') IS NULL EXEC ('CREATE PROCEDURE dbo.[sp_x®] AS RETURN 0;');",
                "ALTER PROCEDURE dbo.sp_xLonger AS SELECT 'other';",
                "/* note */\r\nALTER PROCEDURE [dbo].[sp_x®] @a INT\r\nAS\r\nSELECT 'mine';\r\n",
            };
            var p = DiagnosticProcedureInstallCheck.ShippedProceduresOf(new[] { "sp_x®", "sp_absent" }, batches);
            p[0].ShippedBody.Should().Be("@a INT\nAS\nSELECT 'mine';");
            p[1].ShippedBody.Should().BeNull();
            DiagnosticProcedureInstallCheck.ShippedProceduresOf(new[] { "sp_x" }, new[] { "ALTER PROCEDURE dbo.sp_xLonger AS SELECT 1;" })[0]
                .ShippedBody.Should().BeNull();
        }

        // ── The census: every enabled script, every call site ──

        /// <summary>STRUCTURE: the procedures come from the ScriptDom walk behind ScriptManifest, not a text match. Every enabled
        /// shipped script installs at least one procedure the check knows, with its shipped text found.</summary>
        [Fact]
        public void Every_enabled_shipped_script_is_in_the_check()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var enabled = JsonSerializer.Deserialize<List<ScriptConfiguration>>(ShippedConfig.ReadAllText("script-configurations.json"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Where(c => c.Enabled).ToList();
            enabled.Should().NotBeEmpty();
            foreach (var c in enabled)
            {
                var text = File.ReadAllText(Path.Combine(root, "scripts", c.ScriptPath));
                var batches = SqlGoBatchSplitter.Split(text).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
                var manifest = ScriptManifest.For(c.ScriptPath, batches, text, c.ExecutionParameters, ScriptHashSource.Release);
                var procedures = DiagnosticProcedureInstallCheck.ShippedProceduresOf(manifest.InstalledProcedures, batches);
                foreach (var p in procedures) _out.WriteLine($"{c.ScriptPath}: {p.Name}, shipped text {p.ShippedBody?.Length ?? -1} chars");
                procedures.Should().NotBeEmpty($"{c.ScriptPath} installs a procedure");
                procedures.Should().OnlyContain(p => !string.IsNullOrEmpty(p.ShippedBody), $"{c.ScriptPath}: the check found each header");
            }
        }

        /// <summary>STRUCTURE: the runner's own IL calls the check around the install and reads both answers.</summary>
        [Fact]
        public void The_runner_calls_the_check_around_the_install()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: pins call PRESENCES in ExecuteScriptAsync's state machine");
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var callees = ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).ToList();
            foreach (var name in new[]
            {
                nameof(DiagnosticProcedureInstallCheck.BeforeInstallAsync),
                nameof(DiagnosticProcedureInstallCheck.AfterInstallAsync),
                nameof(DiagnosticProcedureInstallCheck.NoteBatchFailure),
                nameof(DiagnosticProcedureInstallCheck.BeginInstallPass),
                nameof(DiagnosticProcedureInstallCheck.NoteExecutionReachedEnd),
                "get_" + nameof(DiagnosticProcedureInstallCheck.AutomaticDropNotices),
                "get_" + nameof(DiagnosticProcedureInstallCheck.Refusal),
                "get_" + nameof(DiagnosticProcedureInstallCheck.MayReuseEarlierRows),
            })
                callees.Should().Contain(c => ProductIl.Is(c, typeof(DiagnosticProcedureInstallCheck), name), name);
        }

        /// <summary>R2-1, STRUCTURE (IL, per owning member, lambdas and state machines included): every product caller of
        /// ExecuteScriptAsync tells the automatic drops through the page's one member, or is on ScriptResidual with its reason,
        /// and that member reads the notices and shows them both ways. The floor is the four *Confirmed sites.</summary>
        [Fact]
        public void Every_run_site_tells_the_automatic_drops()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the liveness floor of 4 run sites that tell the automatic drops (2026-11-02)");
            const string tell = "TellAutomaticDrops";
            var byOwner = new Dictionary<string, (bool Calls, bool Tells)>();
            foreach (var t in ProductIl.Types(ProductIl.Product))
                foreach (var m in ProductIl.Methods(t))
                {
                    var callees = ProductIl.Callees(m);
                    bool calls = callees.Any(c => c.DeclaringType == typeof(DiagnosticScriptRunner) && c.Name == nameof(DiagnosticScriptRunner.ExecuteScriptAsync));
                    bool tells = callees.Any(c => c.Name == tell);
                    if (!calls && !tells) continue;
                    var key = ProductIl.OwnerOf(m).Key;
                    byOwner.TryGetValue(key, out var v);
                    byOwner[key] = (v.Calls || calls, v.Tells || tells);
                }
            var sites = byOwner.Where(kv => kv.Value.Calls && !ExecuteChecksCapGateCensusTests.ScriptResidual.ContainsKey(kv.Key)).ToList();
            foreach (var site in sites) _out.WriteLine($"{site.Key}: tells={site.Value.Tells}");
            sites.Where(kv => !kv.Value.Tells).Select(kv => kv.Key).Should().BeEmpty();
            sites.Count.Should().BeGreaterThanOrEqualTo(4);

            var member = ProductIl.Types(ProductIl.Product).SelectMany(ProductIl.Methods).Single(m => m.Name == tell);
            var body = ProductIl.Callees(member);
            var getter = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.AutomaticDropNotices))!.GetMethod!;
            body.Should().Contain(c => c == getter);
            body.Should().Contain(c => c.Name == "ShowWarning", "the toast");
            body.Should().Contain(c => c.Name == "Enqueue", "the post-run modal drains this queue");
        }

        /// <summary>Owners that read a run's ExecutionTime and show nothing to anyone, each with its reason.</summary>
        private static readonly IReadOnlyDictionary<string, string> NotAResultSurface = new Dictionary<string, string>
        {
            ["SQLTriage.Data.FullAuditStateService.AddExecutionResult"] = "orders the eviction of old results; shows nothing",
        };

        /// <summary>R2-1, STRUCTURE (IL, per owning member): the surfaces are enumerated from the code as the members that read
        /// a script result's ExecutionTime (what every result surface prints). Each must also read AutomaticDropNotices, because
        /// a notice shows on a successful run, where nothing else carries it. The auto-export's JSON serialises the property.
        /// LIMITS: this finds a surface ONLY by its reading ExecutionTime, so a surface that shows a result and never reads that
        /// property is not found. One owner can hold two surfaces (the page's card and summary table are both BuildRenderTree).</summary>
        [Fact]
        public void Every_result_surface_shows_the_automatic_drop_notices()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the liveness floor of 3 script result surfaces (2026-11-02)");
            var notices = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.AutomaticDropNotices))!.GetMethod!;
            var byOwner = ResultSurfaces(notices);
            var surfaces = byOwner.Where(kv => kv.Value.Surface).Select(kv => kv.Key).ToList();
            foreach (var key in surfaces) _out.WriteLine($"{key}: shows={byOwner[key].Shows}");
            surfaces.Where(k => !byOwner[k].Shows && !NotAResultSurface.ContainsKey(k)).Should().BeEmpty();
            NotAResultSurface.Keys.Where(k => !surfaces.Contains(k)).Should().BeEmpty("a stale row hides nothing, so it goes");
            surfaces.Count(k => !NotAResultSurface.ContainsKey(k)).Should().BeGreaterThanOrEqualTo(3);
        }

        /// <summary>Lane gemini-tables-build batch 3 (B3-F1), STRUCTURE (IL, per owning member), the same owner walk and the same
        /// exemptions, no new row: every surface that reads a script result's ExecutionTime also reads StepsCouldNotRun. Today
        /// that is the page's BuildRenderTree (the script card AND the Execution Summary row, one owner, so the two mounts are
        /// held apart by the tripwire StepsCouldNotRunTests.The_page_mounts_the_note_on_the_card_and_the_summary_row) and the
        /// two summary CSV writers, AutoExportAuditResults and ExportSummaryCsvAsync. The auto-export's JSON serialises the
        /// property (StepsCouldNotRunTests.The_auto_export_json_carries_the_count). LIMITS: as the notices census above.</summary>
        [Fact]
        public void Every_result_surface_shows_the_steps_that_could_not_run()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the liveness floor of 3 script result surfaces (2026-11-05)");
            var count = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.StepsCouldNotRun))!.GetMethod!;
            var byOwner = ResultSurfaces(count);
            var surfaces = byOwner.Where(kv => kv.Value.Surface).Select(kv => kv.Key).ToList();
            foreach (var key in surfaces) _out.WriteLine($"{key}: shows={byOwner[key].Shows}");
            surfaces.Where(k => !byOwner[k].Shows && !NotAResultSurface.ContainsKey(k)).Should().BeEmpty();
            surfaces.Count(k => !NotAResultSurface.ContainsKey(k)).Should().BeGreaterThanOrEqualTo(3);
        }

        /// <summary>The owner walk both result-surface censuses share: per IL owner (lambdas and state machines folded into
        /// their member), whether it reads a script result's ExecutionTime (a surface) and whether it calls
        /// <paramref name="shown"/>.</summary>
        private static Dictionary<string, (bool Surface, bool Shows)> ResultSurfaces(System.Reflection.MethodBase shown)
        {
            var time = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.ExecutionTime))!.GetMethod!;
            var byOwner = new Dictionary<string, (bool Surface, bool Shows)>();
            foreach (var t in ProductIl.Types(ProductIl.Product))
                foreach (var m in ProductIl.Methods(t))
                {
                    var callees = ProductIl.Callees(m);
                    bool surface = callees.Any(c => c == time);
                    bool shows = callees.Any(c => c == shown);
                    if (!surface && !shows) continue;
                    var key = ProductIl.OwnerOf(m).Key;
                    byOwner.TryGetValue(key, out var v);
                    byOwner[key] = (v.Surface || surface, v.Shows || shows);
                }
            return byOwner;
        }

        /// <summary>TRIPWIRE, a character scan of a .razor file (the page's IL closes over the parallel path's lambda): every
        /// ExecuteScriptAsync call on /fullaudit passes this run's reinstall choice. The floor is the four *Confirmed sites.</summary>
        [Fact]
        public void Every_full_audit_run_site_passes_the_reinstall_choice_and_the_box_reads_the_setting()
        {
            var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "FullAudit.razor"));
            var calls = Regex.Matches(page, @"ScriptRunner\.ExecuteScriptAsync\([^;\r\n]*;").Select(x => x.Value).ToList();
            calls.Count.Should().BeGreaterThanOrEqualTo(4);
            calls.Should().OnlyContain(c => c.Contains("_runReinstall)", StringComparison.Ordinal));
            page.Should().Contain("_pendingReinstall = UserSettings.GetReinstallDiagnosticProcedures();");
            page.Should().Contain("_runReinstall = _reinstallChosen;");
        }

        private sealed class TempDir : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "procinstall-" + Guid.NewGuid().ToString("N"));
            public TempDir() => Directory.CreateDirectory(Path);
            public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
        }
    }
}
