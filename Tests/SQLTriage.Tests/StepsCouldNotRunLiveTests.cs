/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// THE STEPS-COULD-NOT-RUN COUNT, RUN LIVE (lane gemini-tables-build batch 3, item fullaudit-could-not-run-rows-never-show-on-the-page,
// critic B3-F4, 2026-11-05).
//
// WHAT IT PROVES. The REAL DiagnosticScriptRunner runs the SHIPPED sp_triage entry against a real instance where a database is held
// SINGLE_USER by another session, so sp_triage writes Section = 'Could not run' rows. The runner's ScriptExecutionResult.StepsCouldNotRun
// equals the number of those rows it read, on a fresh run (ToRun = 1) and again on the reused path (ToRun = 0, the shipped
// ExecutionTest within a day of the fresh run), and the note the page mounts prints DiagnosticScriptRunner.CouldNotRunText of it.
// The fresh run uses the shipped entry with ONE change, ExecutionTest = SELECT 1 AS ToRun, because the shipped test answers 0 within
// a day of any earlier run on the instance; Id, ScriptPath, ExecutionParameters and SqlQueryForOutput are the shipped ones.
//
// WHAT IT DOES NOT. The page itself: the lane-copy click is blocked on the parked queue item
// fullaudit-shows-no-connected-servers-on-a-lane-copy. The two summary CSV writers: private page members, held by the IL census
// DiagnosticProcedureInstallCheckTests.Every_result_surface_shows_the_steps_that_could_not_run.
//
// INVOCATION. Inert unless armed: STEPS_CNR_LIVE_TARGET = one instance reachable with Windows authentication (the lane's packet
// uses .\OLD2017), and STEPS_CNR_LIVE_HELD_DB = the database the CALLER created and holds SINGLE_USER from its own session. The
// caller owns that database (creates it, holds it, drops it); this test never touches it. WRITES ON THE TARGET: the runner
// installs sp_triage in master, the settings guard changes and restores server options, and sp_triage writes its output table
// in master. Never '.', never AgTestDb.
//
// FIX ROUND 1 (gate G3-4, 2026-11-05). Window 114 ran this armed on .\OLD2017: success, 3091 rows, ZERO Could not run rows. The
// SINGLE_USER database alone no longer makes a skip row: sp_triage now leaves an unreadable database out by design (its
// readable-database guard, invariant 3). So the caller may hold MORE seeds (the box step adds a lock held past sp_triage's
// 5 s LOCK_TIMEOUT, error 1222) and names them in STEPS_CNR_LIVE_SEEDS; the test prints the count and every Section before
// it asserts, and asserts only what the product owns: at least one Could not run row, and the runner's count equal to them.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class StepsCouldNotRunLiveTests
    {
        private const string TargetVar = "STEPS_CNR_LIVE_TARGET";
        private const string HeldDbVar = "STEPS_CNR_LIVE_HELD_DB";
        /// <summary>Optional: the caller's own description of every seed it holds, printed and named in the failure message.</summary>
        private const string SeedsVar = "STEPS_CNR_LIVE_SEEDS";

        private readonly ITestOutputHelper _out;
        public StepsCouldNotRunLiveTests(ITestOutputHelper output) => _out = output;

        /// <summary>The shipped sp_triage entry, read fresh each call (through ShippedConfig, as FullDiagnosticsLiveTests does).</summary>
        private static ScriptConfiguration Shipped() =>
            JsonSerializer.Deserialize<List<ScriptConfiguration>>(ShippedConfig.ReadAllText("script-configurations.json"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
                .Single(c => c.Id == DiagnosticScriptRunner.SpTriageConfigId);

        private static ServerConnection Conn(string target) => new()
        {
            ServerNames = target, Database = "master", UseWindowsAuthentication = true, TrustServerCertificate = true,
        };

        private static string Cell(Dictionary<string, object> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null ? v.ToString() ?? string.Empty : string.Empty;

        /// <summary>The Could not run rows, read independently of the product's count: the shipped query names the column
        /// Section exactly and sp_triage writes the value exactly.</summary>
        private static List<Dictionary<string, object>> CouldNotRunRows(List<Dictionary<string, object>>? rows) =>
            (rows ?? new List<Dictionary<string, object>>()).Where(r => Cell(r, "Section") == "Could not run").ToList();

        [LiveFact(TargetVar, HeldDbVar)]
        public async Task The_runner_counts_the_steps_sp_triage_could_not_run_fresh_and_reused()
        {
            var target = LiveFactAttribute.RequireArmed(TargetVar);
            var heldDb = LiveFactAttribute.RequireArmed(HeldDbVar);
            var runner = new DiagnosticScriptRunner(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                NullLogger<DiagnosticScriptRunner>.Instance);

            // Fresh: ToRun = 1.
            var fresh = Shipped();
            fresh.ExecutionTest = "SELECT 1 AS [ToRun];";
            var r1 = await runner.ExecuteScriptAsync(fresh, Conn(target), target);
            _out.WriteLine("FRESH success=" + r1.Success + " reused=" + r1.ReusedPreviousExecution + " rows=" + r1.RowsAffected
                + " notRun=" + (r1.NotRunReason ?? "") + " error=" + (r1.ErrorMessage ?? ""));
            // Gate G3-4: say what the run produced BEFORE any assertion, so a failed premise reads as a count and a
            // section list, not as one bare "expected not empty".
            var seeds = Environment.GetEnvironmentVariable(SeedsVar);
            if (string.IsNullOrWhiteSpace(seeds)) seeds = "SINGLE_USER " + heldDb;
            _out.WriteLine("SEEDS " + seeds);
            _out.WriteLine("FRESH StepsCouldNotRun=" + (r1.StepsCouldNotRun?.ToString() ?? "null"));
            foreach (var section in (r1.Results ?? new List<Dictionary<string, object>>()).GroupBy(row => Cell(row, "Section"))
                         .OrderBy(grp => grp.Key, StringComparer.Ordinal))
                _out.WriteLine("SECTION [" + section.Key + "] rows=" + section.Count());
            var cnr1 = CouldNotRunRows(r1.Results);
            foreach (var row in cnr1) _out.WriteLine("COULD-NOT-RUN [" + Cell(row, "Summary") + "]");
            r1.NotRunReason.Should().BeNull();
            r1.Success.Should().BeTrue("the fresh run must succeed: {0}", r1.ErrorMessage ?? "");
            r1.ReusedPreviousExecution.Should().BeFalse("the fresh run's ExecutionTest returns ToRun = 1");
            cnr1.Count.Should().BeGreaterThanOrEqualTo(1, "the seed produced no skipped step (seeds: " + seeds + ")");
            r1.StepsCouldNotRun.Should().Be(cnr1.Count, "the runner's count equals the Could not run rows it read");
            var text = DiagnosticScriptRunner.CouldNotRunText(r1.StepsCouldNotRun);
            text.Should().Be(cnr1.Count + " step(s) could not run");
            var html = await StepsCouldNotRunTests.RenderNote(r1.StepsCouldNotRun);
            html.Should().Contain(text!);

            // Reused: the shipped entry as shipped; its ExecutionTest now returns ToRun = 0.
            var r2 = await runner.ExecuteScriptAsync(Shipped(), Conn(target), target);
            _out.WriteLine("REUSED success=" + r2.Success + " reused=" + r2.ReusedPreviousExecution + " rows=" + r2.RowsAffected
                + " notRun=" + (r2.NotRunReason ?? "") + " error=" + (r2.ErrorMessage ?? ""));
            r2.Success.Should().BeTrue("the reused run must succeed: {0}", r2.ErrorMessage ?? "");
            r2.ReusedPreviousExecution.Should().BeTrue("the shipped ExecutionTest returns ToRun = 0 within a day of the fresh run");
            var cnr2 = CouldNotRunRows(r2.Results);
            r2.StepsCouldNotRun.Should().Be(cnr2.Count, "the reused path counts the rows it read too");
            r2.StepsCouldNotRun.Should().Be(r1.StepsCouldNotRun, "the reused rows are the fresh run's rows");

            _out.WriteLine("RESULT fresh_count=" + r1.StepsCouldNotRun + " fresh_rows=" + cnr1.Count + " reused_count=" + r2.StepsCouldNotRun
                + " reused_rows=" + cnr2.Count + " reused=" + r2.ReusedPreviousExecution + " text=[" + text + "] note=[" + html.Trim() + "]");
        }
    }
}
