/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Build
{
    /// <summary>
    /// The specimens of <see cref="CommunityCompiledOut"/>, one per input shape (brief shape table rows A-P, lane
    /// community-ci-red-five-census-tests; rows Q-Y, the .razor path adapter, lane antigravity-waves-1-7-land round A3-6). Source-only: the rule never reads a loaded assembly, so every fact here gives
    /// the same answer on the full and the community leg. POSITIVE specimens assert the REASON names the right removal;
    /// NEGATIVE ones assert WHY the name is not excused, so a ghost cannot pass as "present" or the reverse. Every gated
    /// name below is a STRING LITERAL (never typeof or nameof): this file compiles in the community build too.
    /// Real-tree specimens go through <c>CommunityCompiledOut.IsCompiledOutOfCommunity</c>; source-text specimens build a
    /// <c>CommunityCompiledOut.Model</c> over hand-made inputs for the shapes the tree does not hold today.
    /// </summary>
    public sealed class CommunityCompiledOutTests
    {
        private readonly ITestOutputHelper _out;
        public CommunityCompiledOutTests(ITestOutputHelper output) => _out = output;

        private (bool Out, string Reason) Ask(string name)
        {
            var o = CommunityCompiledOut.IsCompiledOutOfCommunity(name, out var reason);
            _out.WriteLine($"{(o ? "EXCUSED" : "NOT EXCUSED")}: {name} -> {reason}");
            return (o, reason);
        }

        private void Excused(string name, string reasonFragment)
        {
            var (o, reason) = Ask(name);
            o.Should().BeTrue($"{name} is compiled out of community ({reason})");
            reason.Should().Contain(reasonFragment, $"the reason for {name} names the removal");
        }

        private void NotExcused(string name, string reasonFragment)
        {
            var (o, reason) = Ask(name);
            o.Should().BeFalse($"{name} must not be excused ({reason})");
            reason.Should().Contain(reasonFragment, $"the reason {name} is not excused");
        }

        private const string Absent = "is declared in no source the full build compiles";
        private const string Present = "present in community";

        // ── POSITIVE ───────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void B_a_type_and_its_members_in_a_compile_removed_folder_are_excused()
        {
            const string removal = @"<Compile Remove=""Data\Services\Remediation\**\*.cs"">";
            Excused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor", removal);
            Excused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.PreviewAsync", removal);
            Excused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteViaDbatoolsAsync", removal);
            Excused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteViaDbatoolsAsync",
                "removes Data/Services/Remediation/DbatoolsRemediationExecutor.cs");
        }

        [Fact]
        public void C_a_content_removed_page_is_excused_by_its_path()
        {
            Excused("SQLTriage.Pages.EnvironmentView", @"page Pages/EnvironmentView.razor removed by <Content Remove=""Pages\EnvironmentView.razor"">");
            Excused("SQLTriage.Pages.ServerConfiguration", @"page Pages/ServerConfiguration.razor removed by <Content Remove=""Pages\ServerConfiguration.razor"">");
        }

        [Fact]
        public void N_a_bare_page_name_is_excused_only_when_it_resolves_to_exactly_one_removed_page()
        {
            Excused("ServerConfiguration", "page Pages/ServerConfiguration.razor removed");
            NotExcused("NoSuchPageAnywhereInThisRepo", "no .razor page is named NoSuchPageAnywhereInThisRepo");
            NotExcused("FullAudit", Present);   // one page, kept in community

            // Two pages share the simple name: ambiguous, never excused (no such pair exists in the tree today).
            var model = Synthetic(pages: new[]
            {
                new CommunityCompiledOut.Page("Pages/Dup.razor", true, false, @"<Content Remove=""Pages\Dup.razor"">"),
                new CommunityCompiledOut.Page("Components/Dup.razor", true, false, @"<Content Remove=""Components\Dup.razor"">"),
                new CommunityCompiledOut.Page("Pages/Solo.razor", true, false, @"<Content Remove=""Pages\Solo.razor"">"),
            });
            model.IsCompiledOut("Dup", out var dup).Should().BeFalse(dup);
            dup.Should().Contain("ambiguous");
            model.IsCompiledOut("Solo", out var solo).Should().BeTrue("the harness control: one removed page resolves (" + solo + ")");
        }

        [Fact]
        public void D_a_member_fenced_by_an_SQLT_symbol_is_excused_naming_the_directive_and_the_file()
        {
            Excused("SQLTriage.Data.Services.ReportBundleService.BuildDbaHandoffPdfAsync",
                "#if !SQLT_NO_REPORT_DBA_HANDOFF in Data/Services/ReportBundleService.cs");
        }

        [Fact]
        public void E_a_test_type_in_a_removed_root_test_file_is_excused()
        {
            Excused("SQLTriage.Tests.RemediationCreditLedgerWriterIlTests",
                @"<Compile Remove=""RemediationCreditLedgerWriterIlTests.cs""> in Tests/SQLTriage.Tests/SQLTriage.Tests.csproj");
        }

        [Fact]
        public void E_a_test_type_in_a_removed_subfolder_test_file_is_excused()
        {
            Excused("SQLTriage.Tests.Gated.VaPdfPassRateWiringCensusTests",
                @"<Compile Remove=""Gated/**/*.cs""> in Tests/SQLTriage.Tests/SQLTriage.Tests.csproj removes Tests/SQLTriage.Tests/Gated/VaPdfPassRateWiringCensusTests.cs");
        }

        [Fact]
        public void J_a_wildcard_over_a_removed_type_is_excused_and_over_a_kept_type_is_not()
        {
            Excused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.*",
                "every member of SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor");
            NotExcused("SQLTriage.Data.Services.ReportBundleService.*", Present);
            NotExcused("SQLTriage.Data.Services.NoSuchTypeAnywhere.*", "is declared in no source the full build compiles");
        }

        [Fact]
        public void O_a_member_of_a_removed_page_is_excused_by_the_page()
        {
            Excused("SQLTriage.Pages.EnvironmentView.ExportPngAsync", "member not checked: page removed");
        }

        // ── NEGATIVE ───────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void A_a_name_present_in_community_is_not_excused()
        {
            NotExcused("SQLTriage.Data.Services.HostProbe.HostProbeService.RunGatedProbeAsync", Present);
            NotExcused("SQLTriage.Data.Services.ReportBundleService.GatherEstateRollup", Present);
            NotExcused("SQLTriage.Data.Services.ReportBundleService", Present);
            // A TEST type compiled in community (CI run 41788749017 ran this class there): without it, a rule that never
            // collected test declarations on the community leg passed every specimen (gate mutant g5).
            NotExcused("SQLTriage.Tests.Build.CommunityCompiledOutTests", Present);
        }

        [Fact]
        public void F_a_ghost_is_not_excused()
        {
            NotExcused("SQLTriage.Data.Services.ReportBundleService.BuildDbaHandoffPdfAsyncX", Absent);
            NotExcused("SQLTriage.Tests.Gated.NoSuchCensusTests", Absent);
        }

        [Fact]
        public void G_a_removed_name_whose_declaration_was_renamed_is_not_excused()
        {
            // Real tree: a name under the community-removed Remediation folder that no file declares.
            NotExcused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutorV2", Absent);
            NotExcused("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.PreviewAsyncOld", Absent);

            // Source text: the old name is gone, the new one is in a community-removed file.
            var model = Synthetic(sources: new[]
            {
                Src("Data/Gone/Renamed.cs", "namespace X.Gone { public sealed class NewName { public void Run() { } } }", inCommunity: false),
            });
            model.IsCompiledOut("X.Gone.NewName", out var now).Should().BeTrue("the harness control (" + now + ")");
            model.IsCompiledOut("X.Gone.OldName", out var old).Should().BeFalse(old);
            old.Should().Contain(Absent);
            model.IsCompiledOut("X.Gone.NewName.RunOld", out var oldMember).Should().BeFalse(oldMember);
        }

        [Fact]
        public void H_a_partial_type_with_a_part_in_a_kept_file_is_not_excused()
        {
            NotExcused("SQLTriage.Data.ServiceCollectionExtensions", Present);
            NotExcused("SQLTriage.Data.ServiceCollectionExtensions.AddGatedEngineServices", Present);

            var model = Synthetic(sources: new[]
            {
                Src("Data/Kept.cs", "namespace X; public static partial class Split { public static void Kept() { } }", inCommunity: true),
                Src("Data/Removed/Part.cs", "namespace X; public static partial class Split { public static void OnlyHere() { } }", inCommunity: false),
            });
            model.IsCompiledOut("X.Split", out var type).Should().BeFalse(type);
            type.Should().Contain(Present);
            model.IsCompiledOut("X.Split.OnlyHere", out var member).Should().BeTrue("the removed part's own member is out (" + member + ")");
        }

        [Fact]
        public void I_nesting_resolves_by_dot_and_by_plus()
        {
            NotExcused("SQLTriage.Data.Services.SqlAssessmentService.MergeEntry.ToResult", Present);
            NotExcused("SQLTriage.Data.Services.SqlAssessmentService+MergeEntry.ToResult", Present);
            NotExcused("SQLTriage.Data.Services.SqlAssessmentService+MergeEntry", Present);
        }

        [Fact]
        public void L_a_member_fenced_on_a_non_profile_symbol_is_not_excused()
        {
            // #if DEBUG: both legs carry the same non-profile symbols, so the declaration is on neither.
            NotExcused("SQLTriage.Data.Services.Licensing.BundleAccessor.DevLooseSource", Absent);

            var model = Synthetic(sources: new[]
            {
                Src("Data/Dbg.cs", "namespace X { public class Dbg {\r\n#if DEBUG\r\n public void Trace() { }\r\n#endif\r\n#if ENABLE_MCP\r\n public void Mcp() { }\r\n#endif\r\n public void Kept() { }\r\n } }", inCommunity: true),
            });
            model.IsCompiledOut("X.Dbg.Trace", out var dbg).Should().BeFalse(dbg);
            model.IsCompiledOut("X.Dbg.Mcp", out var mcp).Should().BeFalse(mcp);
            model.IsCompiledOut("X.Dbg.Kept", out var kept).Should().BeFalse(kept);
            kept.Should().Contain(Present, "the harness control: the unfenced member resolves");
        }

        [Fact]
        public void M_a_name_removed_from_the_full_build_too_is_not_excused()
        {
            NotExcused("SQLTriage.Pages.Documentation", "is removed from the full build too");
            NotExcused("SQLTriage.Pages.EngineBooster", "is removed from the full build too");
            NotExcused("SQLTriage.Data.Services.DocumentationService", Absent);
            NotExcused("SQLTriage.Data.Services.Updates.ScriptUpdateService", Absent);
            NotExcused("SQLTriage.Tests.Private.EngineBoosterAccessTests", Absent);
        }

        [Fact]
        public void O_a_member_of_a_kept_page_is_not_excused()
        {
            NotExcused("SQLTriage.Pages.FullAudit.ExportSummaryCsvAsync", "which this rule does not prove compiled out");
        }

        [Fact]
        public void P_a_member_declared_on_both_legs_is_not_excused_even_when_its_body_is_fenced()
        {
            NotExcused("SQLTriage.Data.Services.Licensing.Canary.CorpusDecoyFilter.DecoyCorpusKeys", Present);
            NotExcused("SQLTriage.Data.Services.HaDrPostureReportService.BuildPdfAsync", Present);
            NotExcused("SQLTriage.Data.BuildModules.Portal", Present);   // declared in both #if/#else arms

            var model = Synthetic(sources: new[]
            {
                Src("Data/Arms.cs", "namespace X { public static class Arms {\r\n#if SQLT_NO_P\r\n public const bool On = false;\r\n#else\r\n public const bool On = true;\r\n#endif\r\n#if !SQLT_NO_P\r\n public static void Gone() { }\r\n#endif\r\n } }", inCommunity: true),
            });
            model.IsCompiledOut("X.Arms.On", out var arms).Should().BeFalse(arms);
            arms.Should().Contain(Present);
            model.IsCompiledOut("X.Arms.Gone", out var gone).Should().BeTrue("the harness control: a fenced member is out (" + gone + ")");
            gone.Should().Be("#if !SQLT_NO_P in Data/Arms.cs");
        }

        // ── A row keyed by a .razor PATH: ExcuseRazorPath (rows Q to Y, round A3-6 ruling A36C-1) ──────

        [Fact]
        public void Q_R_V_a_razor_path_of_a_page_the_community_build_removes_is_excused()
        {
            CommunityCompiledOut.ExcuseRazorPath("Pages/AlertsNoc.razor", _out)
                .Should().BeTrue("Q: a Content-Removed page (the operations module)");
            CommunityCompiledOut.ExcuseRazorPath("Pages/Portal/PortalStatus.razor", _out)
                .Should().BeTrue("R: the page is Content-Removed and its code-behind is Compile-Removed too");
            CommunityCompiledOut.ExcuseRazorPath(@"Pages\AlertsNoc.razor", _out)
                .Should().BeTrue("V: a backslash path names the same page as Q");

            // The reason names the removal (the adapter asks the rule for the path-derived type name).
            Excused("SQLTriage.Pages.AlertsNoc", "page Pages/AlertsNoc.razor removed by");
            Excused("SQLTriage.Pages.Portal.PortalStatus", "page Pages/Portal/PortalStatus.razor removed by");
        }

        [Fact]
        public void S_T_U_Y_a_razor_path_that_is_kept_absent_removed_from_full_too_or_miscased_is_not_excused()
        {
            CommunityCompiledOut.ExcuseRazorPath("Pages/Health.razor", _out)
                .Should().BeFalse("S: the page is present in community");
            NotExcused("SQLTriage.Pages.Health", Present);

            CommunityCompiledOut.ExcuseRazorPath("Pages/NoSuchPageAnywhere.razor", _out)
                .Should().BeFalse("T: no such file is on disk, so a deleted or renamed page stays a failure");
            NotExcused("SQLTriage.Pages.NoSuchPageAnywhere", Absent);

            CommunityCompiledOut.ExcuseRazorPath("Pages/Documentation.razor", _out)
                .Should().BeFalse("U: the page is removed from the full build too, so community is not what removes it");
            NotExcused("SQLTriage.Pages.Documentation", "is removed from the full build too");

            CommunityCompiledOut.ExcuseRazorPath("pages/alertsnoc.razor", _out)
                .Should().BeFalse("Y: a mis-cased path names no page; the rule fails closed");
            NotExcused("SQLTriage.pages.alertsnoc", Absent);
        }

        [Fact]
        public void W_X_a_path_that_does_not_end_in_razor_is_never_excused()
        {
            CommunityCompiledOut.ExcuseRazorPath("Pages/Portal/PublishToPortal.razor.cs", _out)
                .Should().BeFalse("W: a code-behind is a .cs file, read from disk on every profile");
            CommunityCompiledOut.ExcuseRazorPath("Components/Dashboards/PainNowPanel.razor.css", _out)
                .Should().BeFalse("X: a stylesheet is not a page");
        }

        // ── The rule reads the real inputs (a guard on the guard) ─────────────────────────────────

        [Fact]
        public void The_rule_reads_the_real_compile_sets_and_both_legs_symbols()
        {
            var inputs = CommunityCompiledOut.InputsFromRepo(RawPassedScan.RepoRoot());
            var product = inputs.Sources.Where(s => !s.IsTest).ToList();
            var tests = inputs.Sources.Where(s => s.IsTest).ToList();
            _out.WriteLine($"product sources={product.Count} (full {product.Count(s => s.InFull)}, community {product.Count(s => s.InCommunity)}); "
                + $"test sources={tests.Count} (full {tests.Count(s => s.InFull)}, community {tests.Count(s => s.InCommunity)}); pages={inputs.Pages.Count}");

            product.Count(s => s.InFull).Should().BeGreaterThan(300, "the full build compiles hundreds of product files");
            product.Count(s => s.InCommunity).Should().BeLessThan(product.Count(s => s.InFull), "community compiles fewer files than full");
            tests.Count(s => s.InCommunity).Should().BeLessThan(tests.Count(s => s.InFull), "community compiles fewer test files than full");
            product.Should().NotContain(s => s.Rel.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase), "Tests/ is a DefaultItemExclude of SQLTriage.csproj");
            product.Should().NotContain(s => s.Rel.StartsWith("tools/", StringComparison.OrdinalIgnoreCase), "tools/ is a DefaultItemExclude of SQLTriage.csproj");
            product.Should().NotContain(s => s.Rel.StartsWith("Data/Services/Analysis/", StringComparison.OrdinalIgnoreCase),
                "SQLTriage.csproj Compile-Removes Data/Services/Analysis/**");
            product.Should().NotContain(s => s.Rel == "Data/Services/DocumentationService.cs", "the Preview module is removed from BOTH profiles");
            inputs.CommunitySymbols.Should().Contain("SQLT_COMMUNITY").And.Contain("SQLT_NO_REPORT_DBA_HANDOFF");
            inputs.FullSymbols.Should().NotContain("SQLT_COMMUNITY").And.NotContain("SQLT_NO_REPORT_DBA_HANDOFF");
            inputs.FullSymbols.Should().NotContain("SQLT_PERFREPORT", "the plain full build is not the private build");
            inputs.TestSymbols.Should().NotContain(s => s.StartsWith("SQLT_", StringComparison.Ordinal), "the test project defines no profile symbol");
        }

        // ── Source-text harness ────────────────────────────────────────────────────────────────────

        private static CommunityCompiledOut.Source Src(string rel, string text, bool inCommunity) =>
            new(rel, text, InFull: true, InCommunity: inCommunity, IsTest: false,
                RemovedBy: inCommunity ? null : "<Compile Remove=\"" + rel + "\"> (specimen)");

        private static CommunityCompiledOut.Model Synthetic(
            IReadOnlyList<CommunityCompiledOut.Source>? sources = null, IReadOnlyList<CommunityCompiledOut.Page>? pages = null) =>
            new(new CommunityCompiledOut.Inputs(
                sources ?? Array.Empty<CommunityCompiledOut.Source>(),
                pages ?? Array.Empty<CommunityCompiledOut.Page>(),
                FullSymbols: CommunityCompiledOut.ReleaseSymbols,
                CommunitySymbols: CommunityCompiledOut.ReleaseSymbols.Concat(new[] { "SQLT_COMMUNITY", "SQLT_NO_P" }).ToList(),
                TestSymbols: CommunityCompiledOut.ReleaseSymbols));
    }
}
