/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8c (lane service-first-u8-stage2, ruling R5 / critics A-15, B-07, B-10): every path that sends a script file to
    /// a monitored server calls <see cref="DdlJournal.RecordAttempt"/> before the first send. STRUCTURE (IL over the
    /// built product assembly, async-aware: a compiler state machine's <c>MoveNext</c>, a lambda and a local function are
    /// mapped back to the member that owns them by <see cref="ProductIl.OwnerOf"/>).
    ///
    /// <para><b>A sender</b> is an owner whose bodies BOTH call a <see cref="DbCommand"/> Execute* method AND call
    /// <see cref="SqlGoBatchSplitter.Split"/> or a "batch producer": a product method that reaches Split through calls
    /// without itself executing a command (BestPracticeBatchBuilder.Build, OlaHeaderBinder.Build,
    /// MaintenanceSolutionOpRenderer.RenderInstallApplyBatches, ServerConfigScriptService.SplitOnGo ...). INV-8p (one
    /// splitter) is what makes this enumeration complete: a sender cannot split without reaching Split.</para>
    ///
    /// <para>The census asserts the JOURNALED set exactly ({runner, BestPractice.ExecuteScript,
    /// ScheduledTasks.DeployOlaMaintenanceAsync} on full; {runner} on community), so an empty walk fails, and that every
    /// other sender is a row of Tests/SQLTriage.Tests/script-install-surfaces.tsv, so a new unjournaled sender fails
    /// until somebody writes its row. A row's status is OWN-AUDIT (the sender itself calls an AuditLogService method,
    /// checked here from the IL; the row cites file:line) or UNJOURNALED (reported to the orchestrator, who rules it).
    /// There is no NOT-A-SENDER status: the orchestrator rules those, not the census.</para>
    /// </summary>
    public class ScriptInstallSurfaceCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ScriptInstallSurfaceCensusTests(ITestOutputHelper output) => _out = output;

        internal sealed record OwnerFacts(string Key, bool Executes, bool Splits, bool Journals, bool Audits);

        internal static IReadOnlyList<OwnerFacts> Census()
        {
            var splitMethod = typeof(SqlGoBatchSplitter).GetMethod(nameof(SqlGoBatchSplitter.Split))!;
            var recordAttempt = typeof(DdlJournal).GetMethod(nameof(DdlJournal.RecordAttempt))!;
            var all = ProductIl.Types(ProductIl.Product).SelectMany(ProductIl.Methods).ToList();

            static bool IsExecute(MethodBase c) =>
                c.DeclaringType is { } t && typeof(DbCommand).IsAssignableFrom(t) && c.Name.StartsWith("Execute", StringComparison.Ordinal);

            var executes = new HashSet<MethodBase>(all.Where(m => ProductIl.Callees(m).Any(IsExecute)));

            // Producers: reach Split through calls without executing a command themselves (fixed point).
            var producers = new HashSet<MethodBase>(all.Where(m => !executes.Contains(m) && ProductIl.Callees(m).Any(c => c == splitMethod)));
            bool grew;
            do
            {
                grew = false;
                foreach (var m in all)
                {
                    if (producers.Contains(m) || executes.Contains(m)) continue;
                    if (ProductIl.Callees(m).Any(c => producers.Contains(c)))
                    {
                        producers.Add(m);
                        grew = true;
                    }
                }
            } while (grew);

            return all.GroupBy(m => ProductIl.OwnerOf(m).Key)
                .Select(g => new OwnerFacts(
                    g.Key,
                    Executes: g.Any(executes.Contains),
                    Splits: g.SelectMany(ProductIl.Callees).Any(c => c == splitMethod || producers.Contains(c)),
                    Journals: g.SelectMany(ProductIl.Callees).Any(c => c == recordAttempt),
                    Audits: g.SelectMany(ProductIl.Callees).Any(c => c.DeclaringType == typeof(AuditLogService))))
                .ToList();
        }

        internal sealed record Row(string Sender, string Status, string Profile, string Evidence);

        internal static IReadOnlyList<Row> Rows()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "script-install-surfaces.tsv");
            return File.ReadAllLines(path)
                .Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                .Skip(1) // header
                .Select(l => l.Split('\t'))
                .Select(p => new Row(p[0], p[1], p[2], p.Length > 3 ? p[3] : ""))
                .ToList();
        }

        private static bool Premium()
        {
            var f = typeof(BuildModules).GetField("Premium", BindingFlags.Public | BindingFlags.Static)!;
            return (bool)f.GetRawConstantValue()!;
        }

        [Fact]
        public void Every_script_sender_journals_before_the_first_send_or_has_a_row()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: the journaled set is asserted by NAME per profile, and the TSV rows by name; no count is frozen");
            var premium = Premium();
            var senders = Census().Where(o => o.Executes && o.Splits).ToList();
            foreach (var s in senders.OrderBy(s => s.Key, StringComparer.Ordinal))
                _out.WriteLine($"SENDER {s.Key} journals={s.Journals} audits={s.Audits}");

            var expectedJournaled = premium
                ? new[] { "SQLTriage.Data.DiagnosticScriptRunner.ExecuteScriptAsync", "SQLTriage.Pages.BestPractice.ExecuteScript",
                          "SQLTriage.Pages.ScheduledTasks.DeployOlaMaintenanceAsync" }
                : new[] { "SQLTriage.Data.DiagnosticScriptRunner.ExecuteScriptAsync" };
            senders.Where(s => s.Journals).Select(s => s.Key).Should().BeEquivalentTo(expectedJournaled,
                "the journaled script senders are exactly these on this profile (A-15). An empty walk fails here.");

            var rows = Rows().Where(r => premium || r.Profile == "both").ToList();
            var unjournaled = senders.Where(s => !s.Journals).Select(s => s.Key).ToList();
            unjournaled.Should().BeEquivalentTo(rows.Select(r => r.Sender),
                "every script sender that does not call DdlJournal.RecordAttempt is a row of script-install-surfaces.tsv, and "
                + "every row is still a sender. A NEW sender: journal it (INV-8c) or write its row and report it.");

            foreach (var r in rows)
            {
                r.Status.Should().BeOneOf(new[] { "OWN-AUDIT", "UNJOURNALED" }, $"row {r.Sender}");
                r.Evidence.Should().NotBeNullOrWhiteSpace($"row {r.Sender} cites its evidence");
                if (r.Status == "OWN-AUDIT")
                    senders.Single(s => s.Key == r.Sender).Audits.Should().BeTrue(
                        $"{r.Sender} is OWN-AUDIT, so its own body must call an AuditLogService method ({r.Evidence})");
            }
        }
    }

    /// <summary>
    /// Every journal surface has its own Change Ledger label (lane service-first-u8-stage2, R5, critic B-16). STRUCTURE:
    /// reflection over every public const of <see cref="AuditLogService.DdlSurfaces"/>; DdlJournal.DescribeSurface must
    /// not fall back to the bare "{surface}: {operation}" for any of them, and every Full Diagnostics surface says so.
    /// </summary>
    public class DdlSurfaceDescribeCensusTests
    {
        [Fact]
        public void Every_surface_has_a_label()
        {
            var surfaces = typeof(AuditLogService.DdlSurfaces)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (Name: f.Name, Value: (string)f.GetRawConstantValue()!))
                .ToList();
            surfaces.Select(s => s.Value).Should().Contain(new[] { "ddl.diagnostic-install", "ddl.diagnostic-restore" }, "liveness");
            foreach (var (name, value) in surfaces)
            {
                var label = DdlJournal.DescribeSurface(value, "op");
                label.Should().NotBe($"{value}: op", $"DdlSurfaces.{name} needs its own DescribeSurface case");
                if (value.StartsWith("ddl.diagnostic-", StringComparison.Ordinal))
                    label.Should().StartWith("Full Diagnostics", $"B-16: DdlSurfaces.{name} is a Full Diagnostics surface");
            }
            DdlJournal.DescribeSurface("ddl.diagnostic-install", "install").Should().Be("Full Diagnostics: install");
            DdlJournal.DescribeSurface("ddl.diagnostic-install", "run").Should().Be("Full Diagnostics: run");
            DdlJournal.DescribeSurface("ddl.diagnostic-restore", "restore").Should().Be("Full Diagnostics restore: restore");
        }
    }

    /// <summary>
    /// C4.1 wiring (R5, B-10, A-09): DiagnosticScriptRunner.ExecuteScriptAsync journals an "install" pair around the batch
    /// loop and a "run" pair around the EXEC step on DdlSurfaces.DiagnosticInstall, with a manifest and a hash source.
    /// STRUCTURE (IL of the method and its state machine): the calls and the operation literals are present. The live
    /// proof is FullDiagnosticsLiveTests.All_five_journal (gate, AG2).
    /// </summary>
    public class DiagnosticScriptRunnerJournalTests
    {
        private readonly ITestOutputHelper _out;
        public DiagnosticScriptRunnerJournalTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void ExecuteScriptAsync_journals_install_and_run_with_a_manifest()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: pins call and literal PRESENCES in ExecuteScriptAsync's state machine");
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var bodies = ProductIl.WithStateMachine(m).ToList();
            var callees = bodies.SelectMany(ProductIl.Callees).ToList();
            var literals = bodies.SelectMany(Literals).ToList();
            _out.WriteLine($"callees={callees.Count} literals={literals.Count}");

            callees.Count(c => ProductIl.Is(c, typeof(DdlJournal), nameof(DdlJournal.RecordAttempt))).Should().BeGreaterThanOrEqualTo(2,
                "two attempts: the install before the first batch, the run before the EXEC (a floor, not a frozen count)");
            callees.Should().Contain(c => ProductIl.Is(c, typeof(DdlJournal), nameof(DdlJournal.RecordOutcomeAsync)));
            callees.Should().Contain(c => ProductIl.Is(c, typeof(ScriptManifest), nameof(ScriptManifest.For)));
            callees.Should().Contain(c => ProductIl.Is(c, typeof(ScriptHashSource), nameof(ScriptHashSource.For)));
            literals.Should().Contain(AuditLogService.DdlSurfaces.DiagnosticInstall);
            literals.Should().Contain("install").And.Contain("run");
        }

        private static IEnumerable<string> Literals(MethodBase m)
        {
            byte[]? il = null;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
            if (il is not { Length: > 0 }) yield break;
            foreach (var ins in SessionSafetyAnalyzer.Decode(il))
            {
                if (ins.Op.OperandType != OperandType.InlineString) continue;
                string? s = null;
                try { s = m.Module.ResolveString(ins.Token); } catch { }
                if (s is not null) yield return s;
            }
        }

        [Fact]
        public void The_manifest_identifies_a_release_script_and_stores_an_edited_one_in_full()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var text = File.ReadAllText(Path.Combine(root, "scripts", "sp_PerfCheck.sql"));
            var batches = SqlGoBatchSplitter.Split(text);
            var sent = batches.Count(b => !string.IsNullOrWhiteSpace(b));

            var release = ScriptManifest.For("sp_PerfCheck.sql", batches, text, null, ScriptHashSource.Release);
            var lines = release.Statement.Split('\n');
            lines[0].Should().Be($"-- script sp_PerfCheck.sql sha256={ScriptHash.Of(text)} bytes={new System.Text.UTF8Encoding(false).GetByteCount(text)} batches={sent}");
            lines[1].Should().StartWith("-- app version ").And.NotContain("build", "the line is never called a build number");
            lines[2].Should().Be("-- source release");
            lines[3].Should().StartWith("-- installs: ").And.Contain("dbo.sp_PerfCheck (Procedure)");
            release.Statement.Length.Should().BeLessThan(2000, "a release script is identified, not copied");
            release.RunStatement("EXEC dbo.sp_PerfCheck;").Should().Be(string.Join("\n", lines.Take(3)) + "\nEXEC dbo.sp_PerfCheck;");

            var edited = text + "\n-- operator edit\n";
            var op = ScriptManifest.For("sp_PerfCheck.sql", SqlGoBatchSplitter.Split(edited), edited, null,
                ScriptHashSource.For("scripts/sp_PerfCheck.sql", ScriptHash.Of(edited)));
            op.Statement.Split('\n')[2].Should().Be("-- source operator-supplied");
            op.Statement.Should().EndWith(edited, "an operator-supplied script is stored in full (B-20)");
        }

        [Fact]
        public void Details_carry_the_active_setting_changes_and_web_requests()
        {
            // The check-606 shape (removed from the shipped stpChecklist on 2026-10-10) is the fixture.
            var text = RawDiagnosticsDisclosureTests.Check606Shape;
            var m = ScriptManifest.For("check606.sql", SqlGoBatchSplitter.Split(text), text, "EXEC dbo.stpSecurity_Checklist", ScriptHashSource.Release);
            m.Details.Should().Contain("Ole Automation Procedures -> 1");
            m.Details.Should().Contain("web request from the SQL Server to http://sqlserverbuilds.blogspot.com/");
        }
    }
}
