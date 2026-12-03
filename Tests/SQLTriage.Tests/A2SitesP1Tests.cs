/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The SITE tests of lane antigravity-waves-1-7-land, stage A2, wave 2, group p1 (Pages A to F). Each fact is red on
/// the stage base 4159bd87 and green once the group's site fixes are in. The censuses stay the guarantee for the whole
/// tree (CancelledReadLoggedAsFailureCensusTests, EventSubscriptionDispatcherCensusTests, SettingsSaveOutcomeCensusTests,
/// SqlFailureSurfaceFixHintCensusTests, VolumeStatsPerFolderCensusTests, CssSvgInvariantCultureTests); these facts hold
/// the SAME rules to this group's pages only, so the group can be judged before the other groups merge.
///
/// <para>STRUCTURE facts read the C# the Razor compiler generated for a page (ProductSyntaxTrees, the embedded PDB),
/// with the censuses' own detectors where one exists. A page with no generated document is skipped ONLY on the
/// community leg and only when THE ONE RULE (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build
/// removes it (round A3-6, ruling A36C-3); any other missing page fails and is named.</para>
///
/// <para>The facts named "source text" read characters of one <c>.razor</c> file: each is a TRIPWIRE, not a guarantee.
/// They exist for pages a full build does not compile (Capacity Consolidation, Best Practice outside Premium) and for
/// attribute text the structural census of that class already proves tree-wide.</para>
/// </summary>
public sealed class A2SitesP1Tests
{
    private readonly ITestOutputHelper _out;

    public A2SitesP1Tests(ITestOutputHelper output) => _out = output;

    private const string WhatIsRead = "the catch clauses, handlers and statements of the Pages A to F site fixes (stage A2, group p1)";

    private static readonly object Gate = new();
    private static IReadOnlyList<ProductTree>? _trees;

    private IReadOnlyList<ProductTree> Trees()
    {
        lock (Gate) return _trees ??= ProductSyntaxTrees.Load(_out, WhatIsRead);
    }

    /// <summary>The generated tree of one page, or null (with a COMMUNITY-REMOVED line in the output) when THE ONE RULE
    /// proves the community build removes the page. Any other page with no generated document FAILS here, so the
    /// callers' <c>if (page == null) return;</c> skips nothing else (round A3-6, ruling A36C-3).</summary>
    private ProductTree? Page(string razorPath)
    {
        var page = ProductSyntaxTrees.Razor(Trees(), razorPath);
        if (page == null)
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(razorPath, _out),
                razorPath + " has no generated document in this build, and the community build is not what removes it (renamed, moved or deleted)");
        return page;
    }

    private static string Source(string relative) =>
        File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static MethodDeclarationSyntax Method(ProductTree page, string name)
    {
        var found = page.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name).ToList();
        Assert.True(found.Count == 1, $"{page.Path}: expected one method named {name}, found {found.Count}");
        return found[0];
    }

    private static string Name(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        IdentifierNameSyntax id => id.Identifier.ValueText,
        _ => "",
    };

    // ── Liveness ─────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] StructurePages =
    {
        "Pages/Alerts.razor", "Pages/AppMetrics.razor", "Pages/BlockingForensics.razor", "Pages/ChangeLedger.razor",
        "Pages/CheckValidator.razor", "Pages/CioDashboard.razor", "Pages/CodeHotspots.razor", "Pages/DbaTools.razor",
        "Pages/DiagnosticsRoadmap.razor", "Pages/DiskIo.razor", "Pages/EditAuditScripts.razor", "Pages/EnvironmentView.razor",
        "Pages/FullAudit.razor",
    };

    [Fact]
    public void Liveness_the_structure_facts_read_pages_in_this_build()
    {
        var missing = StructurePages.Where(p => ProductSyntaxTrees.Razor(Trees(), p) == null).ToList();
        var read = StructurePages.Length - missing.Count;
        _out.WriteLine($"pages of this group with a generated document in this build: {read} of {StructurePages.Length}");

        // Round A3-6 (ruling A36C-3): a missing page is accepted ONLY when THE ONE RULE proves the community build
        // removes it. Measured on the community leg of landing run 1 (f2a54c97): 9 of 13 are read.
        var unexplained = missing
            .Where(p => !(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(p, _out)))
            .ToList();
        Assert.True(unexplained.Count == 0,
            "these pages of the group have no generated document, and the community build is not what removes them: " + string.Join(", ", unexplained));
        Assert.True(read >= 6,
            $"only {read} of {StructurePages.Length} pages of this group have a generated document: the structure facts read almost nothing");
    }

    // ── K5: a cancelled read is not a failure ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Pages/CheckValidator.razor")]
    [InlineData("Pages/CodeHotspots.razor")]
    [InlineData("Pages/DbaTools.razor")]
    [InlineData("Pages/DiskIo.razor")]
    [InlineData("Pages/EnvironmentView.razor")]
    public void K5_no_failure_catch_on_this_page_can_report_a_cancelled_read_as_a_failure(string razorPath)
    {
        var page = Page(razorPath);
        if (page == null) return;

        var reds = CatchCensus.CancelFindings(page).Where(f => f.Red).Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}").ToList();

        Assert.True(reds.Count == 0,
            "K5: each catch below can report a cancelled read as a failure (no CancellationClassifier.IsCancelled guard before it, "
            + "or a guard the census refuses):\n" + string.Join("\n", reds));
    }

    // ── K6, stage A: every empty catch says why ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Pages/AppMetrics.razor")]
    [InlineData("Pages/CodeHotspots.razor")]
    [InlineData("Pages/DbaTools.razor")]
    [InlineData("Pages/DiagnosticsRoadmap.razor")]
    [InlineData("Pages/EnvironmentView.razor")]
    [InlineData("Pages/FullAudit.razor")]
    public void K6_no_empty_catch_on_this_page_is_without_a_reason(string razorPath)
    {
        var page = Page(razorPath);
        if (page == null) return;

        var empties = CatchCensus.SilenceFindings(page)
            .Where(c => c.Class == CatchCensus.EmptyNoReason)
            .Select(c => $"{c.Where} [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(empties.Count == 0, "K6: an empty catch with no reason comment:\n" + string.Join("\n", empties));
    }

    // ── K16: render state is written on the dispatcher ───────────────────────────────────────────────────

    [Theory]
    [InlineData("Pages/Alerts.razor")]              // OnEngineChanged: the engine raises it on its own thread
    [InlineData("Pages/CioDashboard.razor")]        // the power roll-up, inside Task.Run
    [InlineData("Pages/DiagnosticsRoadmap.razor")]  // the per-server levels, inside Task.Run
    public void K16_off_dispatcher_code_on_this_page_writes_render_state_only_through_InvokeAsync(string razorPath)
    {
        var page = Page(razorPath);
        if (page == null) return;

        var offences = DispatcherCensus.Over(new[] { page }).Offences
            .Select(o => $"{o.File}:{o.Line} ({o.Member}) [{o.Kind}] {o.What}: {o.Statement}")
            .ToList();

        Assert.True(offences.Count == 0,
            "K16: a timer, Task.Run or event handler writes a member the markup reads, outside InvokeAsync:\n" + string.Join("\n", offences));
    }

    /// <summary>
    /// A1-G12: Blocking Forensics. In the two methods that query a server, every write to page state that follows an
    /// await sits behind a test of <c>_queryGen</c> made after that await (or under one), and the server switch bumps
    /// the generation. A query that was in flight when the operator switched server then lands nothing.
    /// STRUCTURE (the generated C#); red on the base, where no generation exists.
    /// </summary>
    [Fact]
    public void G12_a_blocking_query_in_flight_never_lands_after_a_server_switch()
    {
        var page = Page("Pages/BlockingForensics.razor");
        if (page == null) return;

        static bool TestsGeneration(SyntaxNode condition) =>
            condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "_queryGen");

        var landed = new HashSet<string>(StringComparer.Ordinal)
        {
            "_liveBlocking", "_qsWaits", "_events", "_offenders", "_deadlocks", "_hasQueried", "_hasQueriedHistory",
            "_historyNote", "_statusMsg", "_busy", "_lastQueryLocal",
        };

        var unguarded = new List<string>();
        var guarded = 0;
        foreach (var name in new[] { "QueryServerNowAsync", "LoadHistoryInternal", "LoadAsync" })
        {
            var method = Method(page, name);
            var awaits = method.DescendantNodes().OfType<AwaitExpressionSyntax>().ToList();
            var tests = method.DescendantNodes().OfType<IfStatementSyntax>().Where(i => TestsGeneration(i.Condition)).ToList();

            foreach (var write in method.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (write.Left is not IdentifierNameSyntax target || !landed.Contains(target.Identifier.ValueText)) continue;

                var lastAwait = awaits.Where(a => a.Span.End <= write.SpanStart).OrderBy(a => a.SpanStart).LastOrDefault();
                if (lastAwait == null) continue;   // nothing was in flight yet: the write belongs to the click itself

                var underATest = write.Ancestors().OfType<IfStatementSyntax>().Any(i => TestsGeneration(i.Condition));
                var afterATest = tests.Any(i => i.SpanStart >= lastAwait.Span.End && i.Span.End <= write.SpanStart);
                if (underATest || afterATest) guarded++;
                else unguarded.Add($"{page.Path}:{page.LineOf(write)} ({name}) {CatchCensus.Normalize(write.ToString())}");
            }
        }

        Assert.True(unguarded.Count == 0,
            "A1-G12: a write to page state follows an await with no test of _queryGen between them, so a query that was in "
            + "flight when the server was switched lands the old server's result:\n" + string.Join("\n", unguarded));
        Assert.True(guarded > 0, "liveness: no guarded write was found in the Blocking Forensics query methods; the fact reads nothing");

        var bumps = Method(page, "OnServerChanged").DescendantNodes()
            .Where(n => n is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax)
            .Count(n => n.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == "_queryGen"));
        Assert.True(bumps == 1, "A1-G12: OnServerChanged must bump _queryGen exactly once, so every query in flight goes stale");
    }

    // ── K7a: a save's outcome is read before the page says anything ──────────────────────────────────────

    [Theory]
    // RE-KEYED in round A3-4 (row A3-4-R3): these two handlers save ONE field through AlertDefinitionService.UpdateAlertField
    // now (they sent the whole definition through UpdateAlert). Same fact: the outcome of the save is read.
    [InlineData("Pages/Alerts.razor", "OnSeverityChanged", "UpdateAlertField")]               // W6-02
    [InlineData("Pages/CheckValidator.razor", "EditAlertRow", "UpdateAlertField")]
    [InlineData("Pages/EditAuditScripts.razor", "SaveScript", "SaveScriptConfigurations")]
    [InlineData("Pages/EditAuditScripts.razor", "SaveAll", "SaveScriptConfigurations")]
    [InlineData("Pages/ChangeLedger.razor", "ConfirmHand", "HandToVendor")]
    public void K7a_the_handler_reads_the_outcome_of_its_save(string razorPath, string handler, string save)
    {
        var page = Page(razorPath);
        if (page == null) return;

        var calls = Method(page, handler).DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => Name(c) == save).ToList();
        Assert.True(calls.Count > 0, $"liveness: {razorPath} {handler} no longer calls {save}; point this row at the save it makes");

        // A call whose value is thrown away is a statement on its own (or the operand of an await that is one).
        var dropped = calls.Where(c =>
        {
            SyntaxNode node = c;
            while (node.Parent is AwaitExpressionSyntax or ParenthesizedExpressionSyntax) node = node.Parent!;
            return node.Parent is ExpressionStatementSyntax
                || node.Parent is AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "_" } };
        }).Select(c => $"{razorPath}:{page.LineOf(c)} ({handler}) {CatchCensus.Normalize(c.ToString())}").ToList();

        Assert.True(dropped.Count == 0,
            "K7a: the page saves and throws the StoreWriteOutcome away, so a failed save looks like a saved one:\n" + string.Join("\n", dropped));
    }

    // ── K8: a SQL failure on a surface is worded through FixHints, with the context ──────────────────────

    [Fact]
    public void K8_the_alert_test_query_words_a_sql_failure_with_the_connection_state()
    {
        var page = Page("Pages/Alerts.razor");
        if (page == null) return;

        var silent = SqlFailureSurfaceFixHintCensusTests.SilentSqlCatches(page.Path, page.Root).Select(s => s.ToString()).ToList();
        Assert.True(silent.Count == 0,
            "K8: a SqlException catch that words the failure with no FixContext (a command timeout then reads \"could not reach the server\"):\n"
            + string.Join("\n", silent));

        // The context is not a constant: TestQuery knows whether the connection had opened, and says so.
        var testQuery = Method(page, "TestQuery");
        var opened = testQuery.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Count(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "connectionOpened" });
        Assert.True(opened == 1, "K8: TestQuery must record that its connection opened (connectionOpened = true after OpenAsync)");
        var contexts = testQuery.DescendantNodes().OfType<CatchClauseSyntax>()
            .Count(c => c.ToString().Contains("connectionOpened ? FixContext.OwnLimitQuery : FixContext.CheckRun", StringComparison.Ordinal));
        Assert.True(contexts == 2, "K8: both catches of TestQuery pass the context that says whether the connection was open");
    }

    // ── K9: the capacity page reads each volume once per folder, from an ONLINE representative ───────────

    [Fact]
    public void K9_the_capacity_planning_disk_read_uses_the_shared_folder_representatives()
    {
        var type = typeof(VolumeStatsSql).Assembly.GetType("SQLTriage.Pages.CapacityPlanning");
        if (type == null)
        {
            // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Pages.CapacityPlanning", _out),
                "SQLTriage.Pages.CapacityPlanning is missing from the product assembly, and the community build is not what removes it");
            return;
        }

        var field = type.GetField("DiskVolumesSql", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(field != null,
            "K9: Pages/CapacityPlanning.razor has no DiskVolumesSql constant: its disk read is still its own text, picking a folder's "
            + "representative from every file whatever its state (W4-01)");
        var sql = (string)field!.GetRawConstantValue()!;

        Assert.Contains("WITH " + VolumeStatsSql.FolderRepresentativesCte, sql, StringComparison.Ordinal);
        Assert.Contains("FROM vols v", sql, StringComparison.Ordinal);
        Assert.Equal(1, Count(sql, "sys.dm_os_volume_stats"));
        Assert.Equal(0, Count(sql.Replace(VolumeStatsSql.FolderRepresentativesCte, ""), "REVERSE("));
    }

    private static int Count(string text, string token)
    {
        int n = 0, at = 0;
        while ((at = text.IndexOf(token, at, StringComparison.Ordinal)) >= 0) { n++; at += token.Length; }
        return n;
    }

    // ── Source text (TRIPWIRES; see the class comment) ───────────────────────────────────────────────────

    /// <summary>W7-05, source text (tripwire): Capacity Consolidation shows the collector's State and note, offers
    /// Retry, and reads the per-server switches through the read that carries the could-not-read flag.</summary>
    [Fact]
    public void W7_05_source_text_the_consolidation_page_shows_the_collector_state_and_its_note()
    {
        var text = Source("Pages/CapacityConsolidation.razor");

        Assert.Contains("Collector.State", text, StringComparison.Ordinal);
        Assert.Contains("Collector.StateNote", text, StringComparison.Ordinal);
        Assert.Contains("Collector.RetryConfigRead()", text, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"RetryConfigRead\"", text, StringComparison.Ordinal);
        Assert.Contains("disabled=\"@CollectorUnknown\"", text, StringComparison.Ordinal);
        Assert.Contains("Collector.GetServerFlags()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Collector.IsServerEnabled(", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Collector.IsEnabled ? \"Running\" : \"Stopped\"", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// UI-03 (A3 gate, K7b), source text (TRIPWIRE: it reads characters of the one <c>.razor</c> file). The reason,
    /// corrected by re-gate A3R-MUT-7: a full build DOES compile this page; only the community build removes it
    /// (buildprofile.targets, SQLTExcludePremium). The fact reads text because this class is compiled in every profile
    /// and mounts no page, so it binds no page type; no fact here drives the page with a summaries read that failed.
    /// Shape rows: GetSummaries() could not be read -> the note stands in the status
    /// line in place of "No samples collected yet."; read worked, no rows -> that sentence as before. RED on 3f2f263d:
    /// the page sent the note to a toast only and drew the empty-state sentence whatever the read said.
    /// </summary>
    [Fact]
    public void UI_03_source_text_the_consolidation_status_line_keeps_a_could_not_read_note_standing()
    {
        var text = string.Join(" ", Source("Pages/CapacityConsolidation.razor").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        // The call site: the note of a failed read is kept for the body.
        Assert.Contains("_summariesNote = summaryRead.CouldNotRead ? (summaryRead.NoteText ?? SQLTriage.Data.Services.HistoryRead.CouldNotReadText) : null;",
            text, StringComparison.Ordinal);

        // The empty-state sentence is drawn only when no note is held.
        const string none = "<span>No samples collected yet.</span>";
        var at = text.IndexOf(none, StringComparison.Ordinal);
        Assert.True(at > 0, "the status line's empty-state sentence was not found");
        Assert.True(text.IndexOf(none, at + none.Length, StringComparison.Ordinal) < 0, "the empty-state sentence is drawn in two places");
        Assert.True(text.Substring(0, at).EndsWith("else if (_summariesNote is null) { ", StringComparison.Ordinal),
            "UI-03: \"No samples collected yet.\" is drawn without asking whether the sample history could be read");

        // The note stands in the body, and a server's chip does not say "no samples yet" for a history nobody could read.
        Assert.Contains("@if (_summariesNote is { } summariesNote)", text, StringComparison.Ordinal);
        Assert.Contains("</i> @summariesNote</span>", text, StringComparison.Ordinal);
        Assert.Contains("summ is null ? (_summariesNote ?? \"no samples yet\")", text, StringComparison.Ordinal);
    }

    /// <summary>W6-03, source text (tripwire): the Best Practice editor and the Enabled tick work on a copy and read
    /// the save's outcome; the live script is never bound to an input.</summary>
    [Fact]
    public void W6_03_source_text_the_best_practice_editor_works_on_a_copy()
    {
        var text = Source("Pages/BestPractice.razor");

        Assert.Contains("BPService.GetScriptForEdit(script.Id)", text, StringComparison.Ordinal);
        Assert.Contains("BPService.UpdateScriptChecked(_editingScript) != StoreWriteOutcome.Saved", text, StringComparison.Ordinal);
        Assert.DoesNotContain("_editingScript = script;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("@bind=\"script.Enabled\"", text, StringComparison.Ordinal);
        // K8: a batch that failed on the open connection words a timeout as the server not answering in time.
        Assert.Contains("failedBatch is null ? FixContext.CheckRun : FixContext.OwnLimitQuery", text, StringComparison.Ordinal);
    }

    /// <summary>K2 and K1-G06, source text (tripwire; CssSvgInvariantCultureTests and PageCsvGroupedNumberCensusTests are
    /// the structural censuses): the culture-variant text is gone from each site and the shared form is there.</summary>
    [Theory]
    [InlineData("Pages/Benchmark.razor", "@(_progressPercent)%", "CssSvgNum.F(_progressPercent)")]
    [InlineData("Pages/CheckValidator.razor", "ProgressPct.ToString(\"F0\")", "CssSvgNum.F(ProgressPct, \"F0\")")]
    [InlineData("Pages/CioDashboard.razor", "bottom:@(lo)%", "bottom:@(CssSvgNum.F(lo))%")]
    [InlineData("Pages/CioDashboard.razor", "{nowUtc:yyyy", "FileNameStamp.Utc(nowUtc, \"yyyyMMdd_HHmmss\")")]
    [InlineData("Pages/CodeHotspots.razor", "--w: @PctOfMaxDb(db)%", "CssSvgNum.F(PctOfMaxDb(db))")]
    [InlineData("Pages/ComplianceMap.razor", "Percent.ToString(\"F0\"))%\"", "CssSvgNum.F(fs.Percent, \"F0\")")]
    [InlineData("Pages/ComplianceMap.razor", "{nowUtc:yyyy", "FileNameStamp.Utc(nowUtc, \"yyyyMMdd_HHmmss\")")]
    [InlineData("Pages/DiagnosticsRoadmap.razor", "width:@(_overallScore)%", "CssSvgNum.F(_overallScore)")]
    [InlineData("Pages/DiagnosticsRoadmap.razor", "\"N0\") + \"%\"", "PageCsv.Number(level.PassRate, \"0\") + \"%\"")]
    [InlineData("Pages/DiagnosticsRoadmap.razor", "{_reportGeneratedUtc:yyyy", "FileNameStamp.Utc(_reportGeneratedUtc, \"yyyyMMdd_HHmmss\")")]
    [InlineData("Pages/DiskIo.razor", "string.Format(\"width:{0:F1}%\"", "CssSvgNum.F(drive.PctUsed, \"F1\")")]
    [InlineData("Pages/DiskIo.razor", "string.Format(\"--w:{0:F1}%", "CssSvgNum.F(widthPct, \"F1\")")]
    [InlineData("Pages/FullAudit.razor", "width: @ProgressPercent%", "CssSvgNum.F(ProgressPercent)")]
    [InlineData("Pages/FullAudit.razor", "DateTime.Now.ToString(\"yyyyMMdd_HHmmss\")", "DateTime.Now.ToString(\"yyyyMMdd_HHmmss\", System.Globalization.CultureInfo.InvariantCulture)")]
    [InlineData("Pages/AppMetrics.razor", "{DateTime.Now:yyyyMMdd-HHmmss}", "DateTime.Now.ToString(\"yyyyMMdd-HHmmss\", System.Globalization.CultureInfo.InvariantCulture)")]
    [InlineData("Pages/AuditLogViewer.razor", "HHmmssZ}", "FileNameStamp.Utc(utcNow, \"yyyyMMdd_HHmmss\")")]
    [InlineData("Pages/EnvironmentView.razor", "{DateTime.Now:yyyyMMdd}", "DateTime.Now.ToString(\"yyyyMMdd\", System.Globalization.CultureInfo.InvariantCulture)")]
    public void K2_source_text_a_machine_read_number_or_date_is_written_invariant(string razorPath, string gone, string present)
    {
        var text = Source(razorPath);

        Assert.DoesNotContain(gone, text, StringComparison.Ordinal);
        Assert.Contains(present, text, StringComparison.Ordinal);
    }
}
