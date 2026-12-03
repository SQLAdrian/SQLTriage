/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Components.Shared;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The SITE tests of lane antigravity-waves-1-7-land, stage A2, wave 2, group p4 (Components, wwwroot, BPScripts,
/// ConfigScripts). Each fact is red on the stage base 4159bd87 and green once the group's site fixes are in. The
/// censuses stay the guarantee for the whole tree (CancelledReadLoggedAsFailureCensusTests,
/// EventSubscriptionDispatcherCensusTests, CssSvgInvariantCultureTests, MachineReadDateFormatCensusTests,
/// SqlFailureSurfaceFixHintCensusTests, SessionSafetyCensusTests, CpuRingReaderCensusTests); these facts hold the SAME
/// rules, through the censuses' own detectors, to this group's files only, so the group can be judged before the
/// other groups merge.
///
/// <para>Components are read as the C# the Razor generator wrote for them (<see cref="ProductSyntaxTrees"/>; no
/// <c>.razor</c> text is read), so these facts need the Release build the censuses need. A component this build
/// profile does not compile is skipped; a fact that found none of its files fails.</para>
///
/// <para>The facts named "source text" read characters of one shipped script or style file: each is a TRIPWIRE, not a
/// guarantee, and exists only because the line it checks is a comment or a SQL literal no test can reach.</para>
/// </summary>
public sealed class A2SitesP4Tests
{
    private readonly ITestOutputHelper _out;

    public A2SitesP4Tests(ITestOutputHelper output) => _out = output;

    private const string WhatIsRead =
        "the components of group p4, read from the Razor-generated documents (embedded in a Release build only)";

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private static string Root => RawPassedScan.RepoRoot().FullName;

    private static string Source(string relative) => File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private IReadOnlyList<ProductTree> ComponentTrees()
        => ProductSyntaxTrees.Load(_out, WhatIsRead)
            .Where(t => t.IsRazor || t.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>The trees of the named components this build profile compiles. A component with no generated document
    /// is left out ONLY when THE ONE RULE (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build
    /// removes it (round A3-6, ruling A36C-3); any other missing component fails and is named. Fails when it finds none.</summary>
    private List<ProductTree> Present(IReadOnlyList<ProductTree> trees, params string[] razorPaths)
    {
        var found = new List<ProductTree>();
        foreach (var path in razorPaths)
        {
            var tree = ProductSyntaxTrees.Razor(trees, path);
            if (tree != null) { found.Add(tree); continue; }
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out),
                path + " has no generated document in this build, and the community build is not what removes it (renamed, moved or deleted)");
        }

        Assert.True(found.Count > 0, "liveness: none of these components was read: " + string.Join(", ", razorPaths));
        return found;
    }

    private static MethodDeclarationSyntax Method(ProductTree tree, string name)
    {
        var methods = tree.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name).ToList();
        Assert.True(methods.Count == 1, $"{tree.Path}: expected one method named {name}, found {methods.Count}");
        return methods[0];
    }

    // ── K5 ───────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] CatchFiles =
    {
        "Components/Dashboards/PainNowPanel.razor",
        "Components/Shared/CommandPalette.razor",
        "Components/Shared/DataGrid.razor",
        "Components/Shared/DynamicDashboard.razor",
        "Components/Shared/QueryPlanModal.razor",
    };

    /// <summary>
    /// The three clauses this group did NOT guard, with the reason (each needs an Exempt row in the K5 census, which
    /// the registry builder owns). All three are WRITE paths (brief ruling W1R1: on a path that changes a client
    /// server a cancel is recorded, never dropped). DataGrid.ExecuteRunJob's only token is its own 30 s budget, so its
    /// firing is a timeout to report. QueryPlanModal.ExecuteSingleIndex creates an index: its cancel clause journals
    /// Cancelled and tells the operator with a toast, and its failure clause journals Failed.
    /// </summary>
    private static readonly string[] WritePathsLeftAsTheyAre =
    {
        "DataGrid.ExecuteRunJob [Exception]",
        "QueryPlanModal.ExecuteSingleIndex [Exception]",
        "QueryPlanModal.ExecuteSingleIndex [OperationCanceledException]",
    };

    [Fact]
    public void K5_the_only_unguarded_failure_catches_left_in_this_groups_components_are_the_three_write_paths()
    {
        var trees = Present(ComponentTrees(), CatchFiles);
        var reds = trees.SelectMany(CatchCensus.CancelFindings).Where(f => f.Red).ToList();
        foreach (var f in reds) _out.WriteLine($"{f.Where} [{f.CaughtType}] {f.Detail}");

        var left = reds.Select(f => $"{f.Member} [{f.CaughtType}]").Distinct(StringComparer.Ordinal)
            .OrderBy(m => m, StringComparer.Ordinal).ToList();
        var expected = WritePathsLeftAsTheyAre
            .Where(m => trees.Any(t => t.Path.EndsWith("/" + m.Substring(0, m.IndexOf('.')) + ".razor", StringComparison.Ordinal)))
            .OrderBy(m => m, StringComparer.Ordinal).ToList();

        Assert.True(expected.SequenceEqual(left, StringComparer.Ordinal),
            "K5: a catch in this group's components can report a cancelled read as a failure (no "
            + "CancellationClassifier.IsCancelled guard before it, or a guard the census refuses), or a write path "
            + "named in WritePathsLeftAsTheyAre changed.\nexpected: " + string.Join("; ", expected)
            + "\nfound:\n" + string.Join("\n", reds.Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}")));
    }

    [Fact]
    public void K5_the_dashboard_has_no_classifier_of_its_own()
    {
        Assert.True(
            typeof(DynamicDashboard).GetMethod("IsCancellationException", BindingFlags.NonPublic | BindingFlags.Static) == null,
            "DynamicDashboard.IsCancellationException is back: every catch decides through CancellationClassifier.IsCancelled (K5)");
    }

    // ── K6, stage A ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K6_no_empty_catch_in_this_groups_components_is_without_a_reason()
    {
        var empties = Present(ComponentTrees(), CatchFiles)
            .SelectMany(CatchCensus.SilenceFindings)
            .Where(c => c.Class == CatchCensus.EmptyNoReason)
            .Select(c => $"{c.Where} [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(empties.Count == 0, "K6: an empty catch with no reason comment:\n" + string.Join("\n", empties));
    }

    // ── R4 (W1-04) ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Ruling R4: a confirmed SQL write is never cancelled by leaving the page. The same rule as
    /// LifecycleAndSwitchHygieneTests.DataGrid_Dispose_does_not_cancel_a_confirmed_action_in_flight, held here so this
    /// group is judged without the other rows of that class.
    /// </summary>
    [Fact]
    public void R4_DataGrid_Dispose_leaves_a_confirmed_action_running()
    {
        var grid = new DataGrid();
        var field = typeof(DataGrid).GetField("_actionCts", Private);
        Assert.True(field != null, "DataGrid._actionCts (the per-row action tokens) is not declared under that name any more");
        var actions = (Dictionary<int, CancellationTokenSource>)field!.GetValue(grid)!;
        using var confirmedWrite = new CancellationTokenSource();
        var token = confirmedWrite.Token;
        actions[0] = confirmedWrite;

        ((IDisposable)grid).Dispose();

        Assert.False(token.IsCancellationRequested,
            "leaving the page cancelled a confirmed action part-way through (ruling R4: Dispose cancels reads only)");
    }

    // ── K16 ──────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] DispatcherFiles =
    {
        "Components/Layout/NavMenu.razor",
        "Components/Shared/CaptureOverheadBanner.razor",
        "Components/Shared/CommandPalette.razor",
        "Components/Shared/DonutChart.razor",
        "Components/Shared/DynamicDashboard.razor",
        "Components/Shared/HistoryLaneChart.razor",
        "Components/Shared/HorizontalBarChart.razor",
        "Components/Shared/TimeSeriesChart.razor",
    };

    [Fact]
    public void K16_no_handler_in_this_groups_components_changes_render_state_off_the_dispatcher()
    {
        var trees = ComponentTrees();
        Present(trees, DispatcherFiles);
        var mine = new HashSet<string>(DispatcherFiles, StringComparer.OrdinalIgnoreCase);

        var offences = DispatcherCensus.Over(trees).Offences.Where(o => mine.Contains(o.File))
            .OrderBy(o => o.File, StringComparer.Ordinal).ThenBy(o => o.Line)
            .Select(o => $"{o.File}:{o.Line} ({o.Member}) [{o.Kind}] {o.What}: {o.Statement}")
            .ToList();

        Assert.True(offences.Count == 0,
            "K16: render state is changed outside InvokeAsync in an event handler of this group's components:\n" + string.Join("\n", offences));
    }

    /// <summary>
    /// The census checks that a generation counter is DECLARED (a tripwire on names). This fact reads the load itself:
    /// after its first await it compares the generation it captured with the field and returns when a newer load began.
    /// </summary>
    [Theory]
    [InlineData("Components/Layout/PowerChip.razor", "Load", "_loadGen")]
    [InlineData("Components/Layout/NavMenu.razor", "RefreshDbFlags", "_dbFlagsGen")]
    public void K16_a_load_a_server_switch_restarts_drops_the_older_answer(string razorPath, string loadMethod, string generationField)
    {
        var tree = Present(ComponentTrees(), razorPath).Single();
        var method = Method(tree, loadMethod);

        var firstAwait = method.DescendantNodes().OfType<AwaitExpressionSyntax>().FirstOrDefault();
        Assert.True(firstAwait != null, $"{razorPath}: {loadMethod} awaits nothing, so this fact reads the wrong method");

        var captured = method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Any(v => v.SpanStart < firstAwait!.SpanStart && v.Initializer != null
                && v.Initializer.Value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == generationField));
        Assert.True(captured, $"{razorPath}: {loadMethod} does not capture {generationField} before its first await");

        var dropsTheOlder = method.DescendantNodes().OfType<IfStatementSyntax>()
            .Any(i => i.SpanStart > firstAwait!.SpanStart
                && i.Statement is ReturnStatementSyntax
                && i.Condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == generationField));
        Assert.True(dropsTheOlder,
            $"K16: {razorPath} {loadMethod} writes its answer without testing {generationField} after the await, so a slow read for "
            + "the previous server can land under the new one");
    }

    [Fact]
    public void K16_the_only_unguarded_server_switch_load_left_in_this_groups_components_is_the_pain_panel()
    {
        var trees = ComponentTrees();
        var mine = Present(trees, "Components/Dashboards/PainNowPanel.razor", "Components/Layout/NavMenu.razor", "Components/Layout/PowerChip.razor")
            .Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // PainNowPanel needs no generation: its switch handler takes the tick's own path, which asks the refresh gate
        // first, so two samples never overlap, and the subtitle names an instance mismatch (SelectionNote). It gets a
        // row in EventSubscriptionDispatcherCensusTests.ExemptLoadRace, which the registry builder owns.
        var unguarded = DispatcherCensus.Over(trees).ServerSwitchLoads
            .Where(s => !s.Guarded && mine.Contains(s.Site.File))
            .Select(s => s.Site.Member).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToList();
        var expected = mine.Any(p => p.EndsWith("/PainNowPanel.razor", StringComparison.OrdinalIgnoreCase))
            ? new List<string> { "PainNowPanel" }
            : new List<string>();

        Assert.True(expected.SequenceEqual(unguarded, StringComparer.Ordinal),
            "K16: a component of this group reloads on a server switch with no stale-load guard: " + string.Join(", ", unguarded));
    }

    // ── K2 ───────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] StyleFiles =
    {
        "Components/Layout/DashboardToolbar.razor",
        "Components/Shared/BlockingTreeViewer.razor",
        "Components/Shared/DataGrid.razor",
        "Components/Shared/GovernanceTimeline.razor",
        "Components/Shared/LiveLanes.razor",
        "Components/Shared/PageLoadingSpinner.razor",
        "Components/Shared/SessionBubbleView.razor",
        "Components/Shared/Sparkline.razor",
        "Components/Shared/WelcomeTourOverlay.razor",
    };

    [Fact]
    public void K2_no_number_in_a_style_or_svg_attribute_of_this_groups_components_is_written_with_the_ui_culture()
    {
        var sources = PageCsvCellCensusTests.ProductSources(_out, out var razorPaths);
        Assert.True(StyleFiles.Any(razorPaths.Contains), "liveness: none of this group's style files was read");
        var mine = new HashSet<string>(StyleFiles, StringComparer.Ordinal);

        // A value the census cannot type from syntax (a string-typed record member, a colour) is the registry
        // builder's exempt row, not a number: only the typed integers and reals are this group's sites.
        var typed = StyleSvgNumberCensus.Over(sources).Attributes(new SortedDictionary<string, int>(StringComparer.Ordinal))
            .Where(f => mine.Contains(f.File) && !f.What.StartsWith("a value the census cannot type", StringComparison.Ordinal))
            .Select(f => f.ToString()).ToList();

        Assert.True(typed.Count == 0, "K2: a number that is not CssSvgNum.F in a style or SVG attribute:\n" + string.Join("\n", typed));
    }

    [Theory]
    [InlineData("Components/Layout/DashboardToolbar.razor")]
    [InlineData("Components/Shared/QueryPlanModal.razor")]
    public void K2_a_file_stamp_in_this_groups_components_is_written_with_the_invariant_culture(string razorPath)
    {
        var sources = PageCsvCellCensusTests.ProductSources(_out, out var razorPaths);
        if (!razorPaths.Contains(razorPath))
        {
            // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(razorPath, _out),
                razorPath + " has no generated document in this build, and the community build is not what removes it (renamed, moved or deleted)");
            return;
        }

        var stamps = new List<string>();
        foreach (var (path, text, symbols) in sources.Where(s => s.Path == razorPath))
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
                stamps.AddRange(MachineReadDateFormatCensusTests
                    .Scan(path, root, "machine-stamp", MachineReadDateFormatCensusTests.IsMachineShaped).Select(s => s.ToString()));

        Assert.True(stamps.Count == 0, "K2: a file or key stamp that follows the UI culture:\n" + string.Join("\n", stamps));
    }

    // ── K8 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K8_the_panel_editors_test_query_words_a_SqlException_with_a_context()
    {
        const string RazorPath = "Components/Shared/PanelEditorModal.razor";
        var sources = PageCsvCellCensusTests.ProductSources(_out, out var razorPaths);
        Assert.True(razorPaths.Contains(RazorPath), "liveness: " + RazorPath + " was not read");

        var silent = new List<string>();
        foreach (var (path, text, symbols) in sources.Where(s => s.Path == RazorPath))
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
                silent.AddRange(SqlFailureSurfaceFixHintCensusTests.SilentSqlCatches(path, root).Select(s => s.ToString()));

        Assert.True(silent.Count == 0,
            "K8: a SqlException catch that shows text and passes no FixContext (a timeout cannot be worded as a connect or a query timeout):\n"
            + string.Join("\n", silent));
    }

    // ── K10 and K7 on the dashboard ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("LoadQueryStoreDatabases")]
    [InlineData("ShowJobDetails")]
    public void K10_the_dashboards_own_reads_on_a_monitored_server_carry_the_session_safety_prefix(string readMethod)
    {
        var tree = Present(ComponentTrees(), "Components/Shared/DynamicDashboard.razor").Single();
        var prefixed = Method(tree, readMethod).DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Any(m => m.Name.Identifier.ValueText == "DefaultPrefix" && m.Expression.ToString().EndsWith("SqlSessionSafety", StringComparison.Ordinal));

        Assert.True(prefixed, $"K10: DynamicDashboard.{readMethod} reads a monitored server without SqlSessionSafety.DefaultPrefix");
    }

    [Fact]
    public void K7_a_job_history_read_that_failed_says_so_in_the_modal()
    {
        var tree = Present(ComponentTrees(), "Components/Shared/DynamicDashboard.razor").Single();
        var saysSo = Method(tree, "ShowJobDetails").DescendantNodes().OfType<CatchClauseSyntax>()
            .Any(c => c.Block.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Any(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "_jobDetailsRefusal" }));

        Assert.True(saysSo,
            "K7: when the job history read fails, ShowJobDetails leaves _jobDetailsRefusal empty and the modal says \"No job history found\"");
    }

    // ── source text (TRIPWIRES on one shipped file each) ──────────────────────────────────────────────────

    [Fact]
    public void K3_source_text_the_power_estimate_script_filters_SystemHealth_right_after_the_ring_type()
    {
        var sql = Source("BPScripts/Estimate server power and tuning headroom.sql");
        Assert.Matches(new Regex(@"ring_buffer_type\s*=\s*N'RING_BUFFER_SCHEDULER_MONITOR'\s+AND\s+record\s+LIKE\s+N'%<SystemHealth>%'", RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void W5_07_source_text_the_hardening_scripts_header_matches_its_profile()
    {
        var sql = Source("ConfigScripts/Server Configuration and Hardening.sql");
        Assert.Contains("The 6 flags marked SAFE-ON", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("The 7 flags marked SAFE-ON", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("Apply calculated max degree of parallelism", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void W5_14_source_text_no_comment_describes_the_removed_plan_renderer()
    {
        Assert.DoesNotContain("legacy queryPlanInterop renderer", Source("wwwroot/scripts/queryPlanV2.js"), StringComparison.Ordinal);
        Assert.DoesNotContain("queryPlan.js", Source("wwwroot/css/qp.css"), StringComparison.Ordinal);
    }
}
