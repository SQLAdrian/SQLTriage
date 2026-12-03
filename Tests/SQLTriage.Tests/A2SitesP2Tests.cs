/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The SITE tests of lane antigravity-waves-1-7-land, stage A2, wave 2, group p2 (Pages G to Q). Each fact is red on the
/// stage base 4159bd87 and green once the group's site fixes are in. The censuses stay the guarantee for the whole tree
/// (CancelledReadLoggedAsFailureCensusTests, EventSubscriptionDispatcherCensusTests, MachineReadDateFormatCensusTests,
/// CssSvgInvariantCultureTests, SqlFailureSurfaceFixHintCensusTests); these facts hold the SAME rules, through the same
/// enumerators, to this group's pages only, so the group can be judged before the other groups merge.
///
/// <para><b>HOW THE PAGES ARE READ.</b> From syntax trees: the C# the Razor generator wrote for each page (through
/// <see cref="ProductSyntaxTrees.Load"/>, which reads the embedded PDB of a Release build and fails, never skips, on a
/// Debug build) and the one code-behind file from disk. No <c>.razor</c> text is read.</para>
///
/// <para><b>WHAT THESE FACTS ARE NOT.</b> No fact here renders a page: the test project has no component host. The
/// "by name" facts read the STRUCTURE of one member (which fields it assigns, whether a result is used, whether a
/// generation is compared before a field is written). They prove the statement is there and where; they do not run
/// it. Pages/PerformanceReport.razor is in the private profile only: it is REQUIRED where the product's own stamp
/// says full+private (ProductBuildProfile.PrivateCondition) and its fact is not asserted on any other profile.</para>
///
/// <para><b>ROUND A3-6 (rulings A36C-6, A36C-7).</b> The two facts that read Pages/PerformanceTrends.razor, which the
/// community build removes (K16_a_superseded_trend_load_stops_before_it_writes_a_field and
/// K7b_a_baseline_that_could_not_be_read_is_said_in_the_anomaly_panel_and_never_replaces_the_trend_chart), live in
/// Gated/A2SitesP2GatedTests.cs and call this class's helpers, which are internal static for that. The group
/// liveness (<c>Mine</c>) accepts a missing file ONLY when it is a page this build removes; any other missing
/// file fails and is named.</para>
/// </summary>
public sealed class A2SitesP2Tests
{
    private readonly ITestOutputHelper _out;

    public A2SitesP2Tests(ITestOutputHelper output) => _out = output;

    private const string WhatIsRead =
        "the pages of group p2 (Pages G to Q), read from the Razor-generated documents (embedded in a Release build only)";

    private const string Health = "Pages/Health.razor";
    private const string IndexAnalysis = "Pages/IndexAnalysis.razor";
    private const string InstallationHelper = "Pages/InstallationHelper.razor";
    private const string OffboardingTrace = "Pages/OffboardingTrace.razor";
    private const string Onboarding = "Pages/Onboarding.razor";
    private const string PerformanceReport = "Pages/PerformanceReport.razor";
    internal const string PerformanceTrends = "Pages/PerformanceTrends.razor";
    private const string PublishToPortalCode = "Pages/Portal/PublishToPortal.razor.cs";
    private const string QueryExecutor = "Pages/QueryExecutor.razor";
    private const string QuickCheck = "Pages/QuickCheck.razor";

    /// <summary>Every file this group changed.</summary>
    private static readonly string[] Changed =
    {
        Health, IndexAnalysis, InstallationHelper, OffboardingTrace, Onboarding, PerformanceReport, PerformanceTrends,
        PublishToPortalCode, QueryExecutor, QuickCheck,
    };

    /// <summary>
    /// The one failure catch this group did NOT guard, with the reason (it needs an Exempt row in the K5 census, which
    /// the registry builder owns): PublishToPortal.GenerateManifestAsync hands the export CancellationToken.None, so
    /// no caller can cancel it and there is no cancellation to classify.
    /// </summary>
    private const string NoCallerToken = "PublishToPortal.GenerateManifestAsync";

    private static readonly object Gate = new();
    private static IReadOnlyList<ProductTree>? _all;

    internal static IReadOnlyList<ProductTree> All(ITestOutputHelper output)
    {
        lock (Gate) return _all ??= ProductSyntaxTrees.Load(output, WhatIsRead);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Every file of <see cref="Changed"/> FOUND among the parsed sources. LIVENESS (round A3-6, ruling A36C-6): a file
    /// that is NOT found must be a <c>.razor</c> page this build removes
    /// (<see cref="InjectedServiceIl.RemovedPagesInThisBuild"/>, read only after the page was not found, as its own
    /// comment requires); any other missing file fails and is named. Where the product's stamp says full+private,
    /// Pages/PerformanceReport.razor must be found. Measured: community finds 5 (Health, IndexAnalysis, Onboarding,
    /// QuickCheck, and the code-behind Pages/Portal/PublishToPortal.razor.cs, read from disk on every profile); full
    /// finds 8 (no InstallationHelper, no PerformanceReport); full+private finds 9 (no InstallationHelper).
    /// </summary>
    private List<ProductTree> Mine()
    {
        var mine = All(_out).Where(t => Changed.Any(c => Same(c, t.Path))).ToList();
        var unexplained = Changed
            .Where(c => !mine.Any(t => Same(t.Path, c)))
            .Where(c => !(c.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) && InjectedServiceIl.RemovedPagesInThisBuild().Contains(c)))
            .ToList();
        Assert.True(unexplained.Count == 0,
            "liveness: these files of the group were not found among the parsed sources, and this build's profile does not remove them ("
            + mine.Count + " of " + Changed.Length + " found): " + string.Join(", ", unexplained));
        if (ProductBuildProfile.PrivateCondition)
            Assert.True(mine.Any(t => Same(t.Path, PerformanceReport)),
                "liveness: " + PerformanceReport + " was not found among the parsed sources of a full+private build");
        return mine;
    }

    internal static ProductTree? PageOrNull(ITestOutputHelper output, string path) => All(output).FirstOrDefault(t => Same(t.Path, path));

    internal static ProductTree Page(ITestOutputHelper output, string path)
    {
        var tree = PageOrNull(output, path);
        Assert.True(tree != null, path + " was not found among the parsed sources of this build profile");
        return tree!;
    }

    internal static MethodDeclarationSyntax Method(ProductTree tree, string name)
    {
        var method = tree.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.ValueText == name);
        Assert.True(method != null, tree.Path + " declares no method " + name);
        return method!;
    }

    internal static bool Names(SyntaxNode node, string identifier)
        => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == identifier);

    /// <summary>Does <paramref name="scope"/> step <paramref name="counter"/> with ++ (prefix or postfix)?</summary>
    internal static bool Bumps(SyntaxNode scope, string counter)
        => scope.DescendantNodes().Any(n =>
            (n is PrefixUnaryExpressionSyntax pre && pre.IsKind(SyntaxKind.PreIncrementExpression) && Names(pre.Operand, counter))
            || (n is PostfixUnaryExpressionSyntax post && post.IsKind(SyntaxKind.PostIncrementExpression) && Names(post.Operand, counter)));

    /// <summary>Does <paramref name="scope"/> hold <c>if (x != counter) return;</c>: a superseded load that stops before it writes?</summary>
    internal static bool ReturnsWhenSuperseded(SyntaxNode scope, string counter)
        => scope.DescendantNodes().OfType<IfStatementSyntax>().Any(i =>
            i.Condition is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.NotEqualsExpression) && Names(b, counter)
            && i.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any());

    internal static bool Assigns(SyntaxNode scope, string field)
        => scope.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => CatchCensus.LastIdentifier(a.Left) == field);

    /// <summary>Reads of <c>source.Token</c> in <paramref name="scope"/> that are NOT the initialiser of a local (the capture).</summary>
    private static List<string> TokenReadsOfTheField(SyntaxNode scope, string source)
        => scope.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(m => m.Name.Identifier.ValueText == "Token" && m.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == source)
            .Where(m => !(m.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax }))
            .Select(m => CatchCensus.Normalize(m.Parent?.ToString() ?? m.ToString()))
            .ToList();

    // ── K5 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K5_no_failure_catch_in_this_groups_pages_can_report_a_cancelled_run_as_a_failure()
    {
        var reds = Mine().SelectMany(CatchCensus.CancelFindings)
            .Where(f => f.Red && f.Member != NoCallerToken)
            .Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}")
            .ToList();

        Assert.True(reds.Count == 0,
            "K5: each catch below can report a cancelled run as a failure (no CancellationClassifier.IsCancelled guard before it, "
            + "or a guard the census refuses):\n" + string.Join("\n", reds));
    }

    [Fact]
    public void K5_the_guards_ask_a_token_captured_in_a_local_never_the_field_a_later_run_replaces()
    {
        // Shape row "field replaced before the catch runs -> local captured first" (brief K5, C2-06).
        var reads = TokenReadsOfTheField(Method(Page(_out, Onboarding), "RunQuickCheckAsync"), "_cts")
            .Concat(TokenReadsOfTheField(Method(Page(_out, PublishToPortalCode), "RunInternalAsync"), "_cts"))
            .ToList();

        Assert.True(reads.Count == 0,
            "K5: these calls read the token from the field again after it was captured; a later run replaces the field:\n"
            + string.Join("\n", reads));
    }

    [Fact]
    public void K5_the_private_only_performance_report_page_keeps_its_runs_token_in_a_local_and_stops_on_dispose()
    {
        var page = PageOrNull(_out, PerformanceReport);
        if (page == null)
        {
            // Private only (round A3-6, ruling A36C-3 (ii)): REQUIRED where the product's own stamp says full+private,
            // not asserted on any other profile.
            Assert.False(ProductBuildProfile.PrivateCondition,
                PerformanceReport + " was not found among the parsed sources of a full+private build (renamed, moved or removed)");
            _out.WriteLine(PerformanceReport + " is not in this build profile (private only): not asserted here.");
            return;
        }

        var generate = Method(page, "Generate");
        var reads = TokenReadsOfTheField(generate, "_cts");
        Assert.True(reads.Count == 0, "K5: Generate reads _cts.Token after the capture:\n" + string.Join("\n", reads));

        var reds = CatchCensus.CancelFindings(page).Where(f => f.Red).Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}").ToList();
        Assert.True(reds.Count == 0, "K5: " + string.Join("\n", reds));

        var empties = CatchCensus.SilenceFindings(page).Where(c => c.Class == CatchCensus.EmptyNoReason).Select(c => c.Where).ToList();
        Assert.True(empties.Count == 0, "K6: an empty catch with no reason: " + string.Join(", ", empties));

        // K21 (W1-08): leaving the page cancels the run.
        var dispose = Method(page, "Dispose");
        Assert.True(dispose.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => CatchCensus.InvokedName(i) == "Cancel"),
            "K21: PerformanceReport.Dispose does not cancel the run's token source");
    }

    // ── K6, stage A ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K6_no_empty_catch_in_this_groups_pages_is_without_a_reason()
    {
        var empties = Mine().SelectMany(CatchCensus.SilenceFindings)
            .Where(c => c.Class == CatchCensus.EmptyNoReason)
            .Select(c => $"{c.Where} [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(empties.Count == 0, "K6: an empty catch with no reason comment:\n" + string.Join("\n", empties));
    }

    // ── K16 ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K16_this_groups_components_change_render_state_only_on_the_dispatcher_and_guard_a_server_switch()
    {
        var census = DispatcherCensus.Over(Mine().Where(t => t.IsRazor || t.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase)));

        Assert.True(census.Roots.Count > 0, "liveness: no off-dispatcher root was found in this group's components");

        var offences = census.Offences
            .Where(o => !EventSubscriptionDispatcherCensusTests.Exempt.ContainsKey(o.Key))
            .OrderBy(o => o.File, StringComparer.Ordinal).ThenBy(o => o.Line)
            .Select(o => $"{o.File}:{o.Line} ({o.Member}) [{o.Kind}] {o.What}: {o.Statement}")
            .ToList();
        Assert.True(offences.Count == 0,
            "K16: render state is changed off the dispatcher (outside InvokeAsync):\n" + string.Join("\n", offences));

        var unguarded = census.ServerSwitchLoads
            .Where(s => !s.Guarded && !EventSubscriptionDispatcherCensusTests.ExemptLoadRace.ContainsKey(s.Site.Key))
            .Select(s => $"{s.Site.File}:{s.Site.Line} ({s.Site.Member}): {s.Site.What}")
            .ToList();
        Assert.True(unguarded.Count == 0,
            "K16: a component reloads on a server switch with no stale-load guard:\n" + string.Join("\n", unguarded));
    }

    [Fact]
    public void K16_an_index_analysis_still_in_flight_cannot_land_after_a_server_switch()
    {
        // A1-G12: the switch handler clears the page; the load it interrupts must not write its answer afterwards.
        var page = Page(_out, IndexAnalysis);

        Assert.True(Bumps(Method(page, "OnServerChanged"), "_loadGen"),
            "IndexAnalysis.OnServerChanged does not move the generation on, so a load in flight still lands under the new server");

        var refresh = Method(page, "RefreshAll");
        Assert.True(Bumps(refresh, "_loadGen"), "IndexAnalysis.RefreshAll does not take a generation (++_loadGen)");
        Assert.True(ReturnsWhenSuperseded(refresh, "_loadGen"),
            "IndexAnalysis.RefreshAll does not return when its generation was superseded (if (myGen != _loadGen) return;)");
    }

    // ── K2 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K2_every_machine_read_date_in_this_groups_pages_is_written_with_the_invariant_culture()
    {
        var sites = Mine()
            .SelectMany(t => MachineReadDateFormatCensusTests.Scan(t.Path, t.Root, "machine-stamp", MachineReadDateFormatCensusTests.IsMachineShaped))
            .Where(s => !MachineReadDateFormatCensusTests.Exempt.ContainsKey(s.Key))
            .Select(s => s.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(sites.Count == 0,
            "K2: a date a machine reads (a file stamp, a report's generated-at) follows the UI culture:\n" + string.Join("\n", sites));
    }

    [Fact]
    public void K2_the_three_progress_and_trend_bar_styles_write_their_number_through_CssSvgNum_F()
    {
        var styled = new[] { Health, Onboarding, QuickCheck };
        var census = StyleSvgNumberCensus.Over(PageCsvCellCensusTests.ProductSources(_out, out _));
        var found = census.Attributes(new SortedDictionary<string, int>(StringComparer.Ordinal));

        Assert.True(styled.All(census.HasSource), "liveness: the style census did not read " + string.Join(", ", styled.Where(p => !census.HasSource(p))));

        var red = found
            .Where(f => styled.Any(p => Same(p, f.File)) && !CssSvgInvariantCultureTests.Exempt.ContainsKey(f.Key))
            .Select(f => f.ToString())
            .ToList();

        Assert.True(red.Count == 0,
            "K2: a number in a style attribute is not written through CssSvgNum.F:\n" + string.Join("\n", red));
    }

    // ── K8 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K8_the_index_analysis_SqlException_catch_words_the_failure_with_a_stated_FixContext()
    {
        var page = Page(_out, IndexAnalysis);
        var silent = SqlFailureSurfaceFixHintCensusTests.SilentSqlCatches(page.Path, page.Root)
            .Where(s => !SqlFailureSurfaceFixHintCensusTests.ExemptCatches.ContainsKey(s.Key))
            .Select(s => $"{s.File}:{s.Line} [{s.Member}] {s.Kind}: {s.Text}")
            .ToList();

        Assert.True(silent.Count == 0,
            "K8: a SqlException catch shows a failure with no FixContext (a command timeout would read as a connect failure by default):\n"
            + string.Join("\n", silent));
    }

    // ── K7 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K7a_the_quick_check_page_reads_the_outcome_of_each_store_write_before_it_says_it_worked()
    {
        var page = Page(_out, QuickCheck);
        var writes = page.Root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => (CatchCensus.InvokedName(i) == "HandToVendor" && CatchCensus.ReceiverName(i) == "ChangeItems")
                || (CatchCensus.InvokedName(i) is "Accept" or "Revoke" && CatchCensus.ReceiverName(i) == "AcceptedFindings"))
            .ToList();

        Assert.True(writes.Count == 3, $"liveness: expected the three store writes (HandToVendor, Accept, Revoke), found {writes.Count}");

        var discarded = writes
            .Where(i => i.Parent is AwaitExpressionSyntax { Parent: ExpressionStatementSyntax } || i.Parent is ExpressionStatementSyntax)
            .Select(i => $"{page.Path}:{page.LineOf(i)} {CatchCensus.MemberOf(i)}: {CatchCensus.InvokedName(i)} drops its StoreWriteOutcome")
            .ToList();
        Assert.True(discarded.Count == 0,
            "K7a: a store write whose outcome is thrown away, so the success toast follows a failed save:\n" + string.Join("\n", discarded));

        // Each outcome is compared with StoreWriteOutcome.Saved in the member that made the call.
        var blind = writes
            .Select(i => i.Ancestors().OfType<MethodDeclarationSyntax>().First())
            .Where(m => !m.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(a => a.Name.Identifier.ValueText == "Saved" && CatchCensus.LastIdentifier(a.Expression) == "StoreWriteOutcome"))
            .Select(m => m.Identifier.ValueText)
            .ToList();
        Assert.True(blind.Count == 0, "K7a: these members never compare the outcome with StoreWriteOutcome.Saved: " + string.Join(", ", blind));
    }

    [Fact]
    public void K7b_the_health_page_asks_whether_the_trend_read_failed_before_it_uses_the_rows()
    {
        var refresh = Method(Page(_out, Health), "RefreshHealth");
        Assert.True(refresh.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(m => m.Name.Identifier.ValueText == "CouldNotRead"),
            "K7b: Health.RefreshHealth uses GetHealthScoreTrend's rows without reading CouldNotRead");
    }

    // ── K11 (R17) ────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void R17_the_installation_helper_sample_row_gives_version_aware_MAXDOP_advice()
    {
        // Source text of one constant row (a TRIPWIRE on its words, read from the string literals of the generated C#).
        // The Installation Helper is a PREVIEW-MODULE page (buildprofile.targets, SQLTExcludePreview): no default build of
        // any profile compiles it, so there is no generated document to read. Then the same words are read from the
        // source file's lines (one row is one line there). Either way this is a tripwire on the row's words.
        List<string> literals;
        if (PageOrNull(_out, InstallationHelper) is { } compiled)
        {
            literals = compiled.Root.DescendantTokens()
                .Where(t => t.IsKind(SyntaxKind.StringLiteralToken))
                .Select(t => t.ValueText)
                .Where(t => t.Contains("MAXDOP", StringComparison.Ordinal))
                .ToList();
        }
        else
        {
            var source = System.IO.Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "InstallationHelper.razor");
            Assert.True(System.IO.File.Exists(source), source + " is not in the tree");
            literals = System.IO.File.ReadAllLines(source).Where(l => l.Contains("MAXDOP", StringComparison.Ordinal)).ToList();
            _out.WriteLine("Pages/InstallationHelper.razor is not compiled in this build (Preview module): read from its source lines");
        }

        Assert.True(literals.Count > 0, "liveness: no MAXDOP text was found in the Installation Helper page");
        Assert.DoesNotContain(literals, t => t.Contains("max 8", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(literals, t => t.Contains("SQL Server 2014", StringComparison.Ordinal) && t.Contains("SQL Server 2016", StringComparison.Ordinal));
    }
}
