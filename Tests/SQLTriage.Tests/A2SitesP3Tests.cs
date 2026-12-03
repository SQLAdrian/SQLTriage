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
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The SITE tests of lane antigravity-waves-1-7-land, stage A2, wave 2, group p3 (Pages R to Z). Each fact is red on
/// the stage base 4159bd87 and green once the group's site fixes are in. The censuses stay the guarantee for the
/// whole tree (CancelledReadLoggedAsFailureCensusTests, EventSubscriptionDispatcherCensusTests,
/// MachineReadDateFormatCensusTests, CssSvgInvariantCultureTests, SettingsSaveOutcomeCensusTests); these facts hold the
/// SAME rules to this group's files only, so the group can be judged before the other groups merge, and they add the
/// by-name rows no census sees (W2-06, W2-07, W2-10, W5-05, W6-01, W7-06).
///
/// <para><b>How the sources are read.</b> STRUCTURE: the syntax trees of the group's <c>.cs</c> files from disk and of
/// its Razor pages from the Razor-generated C# (ProductSyntaxTrees.Load; no <c>.razor</c> text is read). A page the
/// build profile does not compile (a full-edition page on community) has no tree; a fact about that page then says
/// so and passes, and the full profile is where it is judged. Facts that look for a NAME inside a method
/// (an identifier, an invoked member) do not bind symbols: each is a TRIPWIRE on that name over a structural walk,
/// and says so where it matters.</para>
///
/// <para>Members this stage adds are reached by reflection, and no full-edition page type is named at compile time,
/// so this file compiles on the base and on every profile.</para>
/// </summary>
public sealed class A2SitesP3Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-a2-p3-" + Guid.NewGuid().ToString("N"));

    public A2SitesP3Tests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { /* test cleanup: a temp folder left behind fails no fact */ }
    }

    private const string WhatIsRead = "the syntax trees of the group p3 pages (the Razor half is embedded in a Release build only)";

    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>The files group p3 owns (a2/owned.json).</summary>
    private static readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pages/Remediation.razor", "Pages/RemediationLab.razor", "Pages/RemediationTuner.razor", "Pages/ReplicationMap.razor",
        "Pages/ReplicationMap.razor.cs", "Pages/ReportBundles.razor", "Pages/RiskReport.razor", "Pages/ScheduledTasks.razor",
        "Pages/SchedulerHealth.razor", "Pages/ServerComparison.razor", "Pages/ServerConfigDiff.razor", "Pages/ServerConfiguration.razor",
        "Pages/ServerDocs.razor", "Pages/Servers.razor", "Pages/ServiceManagement.razor", "Pages/Services.razor", "Pages/Sessions.razor",
        "Pages/SessionsTimeline.razor", "Pages/Settings.razor", "Pages/Settings.razor.cs", "Pages/SodMatrix.razor", "Pages/TestPlan.razor",
        "Pages/TopQueries.razor", "Pages/VulnerabilityAssessment.razor", "Pages/VulnerabilityAssessment.razor.cs", "Pages/WaitEvents.razor",
        "Pages/XEvents.razor",
    };

    private static bool Mine(string path) => Files.Contains(path.Replace('\\', '/'));

    private static IReadOnlyList<ProductTree>? s_all;

    private IReadOnlyList<ProductTree> AllTrees() => s_all ??= ProductSyntaxTrees.Load(_out, WhatIsRead);

    /// <summary>The group's trees. Liveness: the two pages every profile compiles are among them.</summary>
    private IReadOnlyList<ProductTree> Trees()
    {
        var mine = AllTrees().Where(t => Mine(t.Path)).ToList();
        Assert.Contains(mine, t => t.Path.Equals("Pages/Settings.razor.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mine, t => t.Path.Equals("Pages/SessionsTimeline.razor", StringComparison.OrdinalIgnoreCase));
        return mine;
    }

    /// <summary>One page's tree, or null (with a COMMUNITY-REMOVED line in the output) when THE ONE RULE
    /// (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build removes the page. Any other page that
    /// is not found FAILS here and is named, so a caller's <c>is not { } tree) return;</c> skips nothing else
    /// (round A3-6, ruling A36C-3).</summary>
    private ProductTree? Page(string path)
    {
        var tree = Trees().FirstOrDefault(t => t.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (tree == null)
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out),
                path + " was not found among the parsed sources, and the community build is not what removes it (renamed, moved or deleted)");
        return tree;
    }

    private static List<MethodDeclarationSyntax> Methods(ProductTree tree, string name) =>
        tree.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name).ToList();

    private static MethodDeclarationSyntax Method(ProductTree tree, string name)
    {
        var found = Methods(tree, name);
        Assert.True(found.Count == 1, $"{tree.Path}: expected one method named {name}, found {found.Count}");
        return found[0];
    }

    private static bool Names(SyntaxNode node, string identifier) =>
        node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(i => i.Identifier.ValueText == identifier);

    private static string InvokedName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => "",
    };

    private static List<InvocationExpressionSyntax> Calls(SyntaxNode node, string name) =>
        node.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i => InvokedName(i) == name).ToList();

    /// <summary>How many comparisons in <paramref name="node"/> name both identifiers (a generation test).</summary>
    private static int Comparisons(SyntaxNode node, string left, string right) =>
        node.DescendantNodes().OfType<BinaryExpressionSyntax>()
            .Count(b => (b.IsKind(SyntaxKind.NotEqualsExpression) || b.IsKind(SyntaxKind.EqualsExpression))
                        && Names(b, left) && Names(b, right));

    private static Type? PageType(string fullName) => typeof(UserSettingsService).Assembly.GetType(fullName);

    // ── K5: a cancelled read is not a failure ────────────────────────────────────────────────────────

    [Fact]
    public void K5_no_failure_catch_in_this_groups_files_can_report_a_cancelled_read_as_a_failure()
    {
        var reds = Trees().SelectMany(CatchCensus.CancelFindings).Where(f => f.Red)
            .Select(f => $"{f.File}:{f.Line} ({f.Member}) [{f.CaughtType}] {f.Detail}")
            .ToList();

        Assert.True(reds.Count == 0,
            "K5: each catch below can report a cancelled read as a failure (no CancellationClassifier.IsCancelled guard before it, "
            + "or a guard the census refuses):\n" + string.Join("\n", reds));
    }

    // ── K6, stage A: an empty catch says why ─────────────────────────────────────────────────────────

    [Fact]
    public void K6_no_empty_catch_in_this_groups_files_is_without_a_reason()
    {
        var empties = Trees().SelectMany(CatchCensus.SilenceFindings)
            .Where(c => c.Class == CatchCensus.EmptyNoReason)
            .Select(c => $"{c.File}:{c.Line} ({c.Member}) [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(empties.Count == 0, "K6: an empty catch with no reason comment:\n" + string.Join("\n", empties));
    }

    // ── K16: render state on the dispatcher, and no stale load ───────────────────────────────────────

    private DispatcherCensus.Result Dispatcher() =>
        DispatcherCensus.Over(AllTrees().Where(t => t.IsRazor || t.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase)).ToList());

    [Fact]
    public void K16_no_off_dispatcher_code_in_this_groups_pages_writes_render_state_outside_InvokeAsync()
    {
        var offences = Dispatcher().Offences.Where(o => Mine(o.File))
            .Select(o => $"{o.File}:{o.Line} ({o.Member}) [{o.Kind}] {o.What}: {o.Statement}")
            .ToList();

        Assert.True(offences.Count == 0, "K16: render state is changed off the dispatcher:\n" + string.Join("\n", offences));
    }

    [Fact]
    public void K16_every_page_of_this_group_that_reloads_on_a_server_switch_declares_a_stale_load_guard()
    {
        var unguarded = Dispatcher().ServerSwitchLoads.Where(s => !s.Guarded && Mine(s.Site.File))
            .Select(s => $"{s.Site.File}:{s.Site.Line} ({s.Site.Member}) reloads on {s.Site.Statement}: {s.Site.What}")
            .ToList();

        Assert.True(unguarded.Count == 0, "K16: a server switch can show the old server's answer:\n" + string.Join("\n", unguarded));
    }

    /// <summary>
    /// The census above sees only that a guard is DECLARED. These rows see that it is USED: each load compares the
    /// generation it took with the field after its await. TRIPWIRE on the two names inside the method.
    /// </summary>
    [Theory]
    [InlineData("Pages/ServerConfigDiff.razor", "OnServerChanged", "myGen", "_loadGen", 1)]
    [InlineData("Pages/ServerConfigDiff.razor", "CaptureAsync", "myGen", "_loadGen", 2)]
    [InlineData("Pages/ServerConfigDiff.razor", "CompareAsync", "myGen", "_loadGen", 2)]
    [InlineData("Pages/ServerDocs.razor", "LoadCurrentViewAsync", "myGen", "_loadGen", 3)]
    [InlineData("Pages/Remediation.razor", "ReseedRecommendationsAsync", "myGen", "_reseedGen", 1)]
    public void K16_a_load_drops_its_result_when_the_generation_moved(string page, string method, string taken, string field, int atLeast)
    {
        if (Page(page) is not { } tree) return;
        var comparisons = Comparisons(Method(tree, method), taken, field);

        Assert.True(comparisons >= atLeast,
            $"K16: {page} {method} compares the generation it took ({taken}) with {field} {comparisons} time(s); "
            + $"it needs at least {atLeast}, one after each await whose result it stores.");
    }

    // ── K2: machine-read dates and the numbers a browser parses ──────────────────────────────────────

    [Fact]
    public void K2_no_machine_read_date_in_this_groups_files_follows_the_UI_culture()
    {
        var reds = Trees()
            .SelectMany(t => MachineReadDateFormatCensusTests.Scan(t.Path, t.Root, "machine-stamp", MachineReadDateFormatCensusTests.IsMachineShaped))
            .Where(s => !MachineReadDateFormatCensusTests.Exempt.ContainsKey(s.Key))
            .Select(s => s.ToString())
            .ToList();

        Assert.True(reds.Count == 0,
            "K2 (K1-G07): a file stamp or an ISO date a machine reads is written with the UI culture:\n" + string.Join("\n", reds));
    }

    [Fact]
    public void K2_no_style_or_number_input_attribute_in_this_groups_pages_writes_a_culture_formatted_number()
    {
        var census = StyleSvgNumberCensus.Over(PageCsvCellCensusTests.ProductSources(_out, out _));
        var reds = census.Attributes(new SortedDictionary<string, int>(StringComparer.Ordinal))
            .Where(f => Mine(f.File) && !CssSvgInvariantCultureTests.Exempt.ContainsKey(f.Key))
            // The census also lists values it cannot type (a colour string): those are the registry's exempt rows, not this rule.
            .Where(f => !f.What.StartsWith("a value the census cannot type", StringComparison.Ordinal))
            .Select(f => f.ToString())
            .ToList();

        Assert.True(reds.Count == 0, "K2: a number that is not CssSvgNum.F reaches a style or a number input:\n" + string.Join("\n", reds));
    }

    // ── K7a: a save that failed is never shown as saved ──────────────────────────────────────────────

    /// <summary>The product methods that return StoreWriteOutcome on the three stores these pages save through.</summary>
    private static HashSet<string> OutcomeMethods()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var store in new[] { typeof(UserSettingsService), typeof(AzureBlobExportService), typeof(RemediationWeightStore) })
            foreach (var m in store.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.ReturnType == typeof(StoreWriteOutcome)) names.Add(m.Name);
        return names;
    }

    /// <summary>
    /// STRUCTURE (statement shape) with a TRIPWIRE on the member name: no statement in this group's pages is a bare
    /// call of a store method that returns StoreWriteOutcome. A bare call throws the outcome away, so the page
    /// cannot know the save failed (A1-G02). The IL census is SettingsSaveOutcomeCensusTests.
    /// </summary>
    [Fact]
    public void K7a_no_page_of_this_group_throws_a_StoreWriteOutcome_away()
    {
        var names = OutcomeMethods();
        Assert.Contains("SetUpdateProxyUrl", names);
        Assert.Contains("SetOverride", names);
        Assert.Contains("SaveToConfig", names);

        var receivers = new HashSet<string>(StringComparer.Ordinal) { "UserSettings", "BlobExport", "Weights" };
        var dropped = new List<string>();
        foreach (var tree in Trees())
            foreach (var statement in tree.Root.DescendantNodes().OfType<ExpressionStatementSyntax>())
            {
                if (statement.Expression is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call) continue;
                if (!names.Contains(access.Name.Identifier.ValueText)) continue;
                if (access.Expression is not IdentifierNameSyntax receiver || !receivers.Contains(receiver.Identifier.ValueText)) continue;
                dropped.Add($"{tree.Path}:{tree.LineOf(call)} {receiver.Identifier.ValueText}.{access.Name.Identifier.ValueText}");
            }

        Assert.True(dropped.Count == 0,
            "K7a: each call below saves and throws the StoreWriteOutcome away, so a failed save looks like a saved one:\n"
            + string.Join("\n", dropped));
    }

    /// <summary>W6-01: SaveUpdateProxy reads the setter's outcome in an <c>if</c> that returns, and only after that
    /// <c>if</c> tells the updater. STRUCTURE (statement order in the one method).</summary>
    [Fact]
    public void W6_01_SaveUpdateProxy_reads_the_outcome_before_it_tells_the_updater()
    {
        var method = Method(Page("Pages/Settings.razor.cs")!, "SaveUpdateProxy");
        var save = Calls(method, "SetUpdateProxyUrl").Single();
        var apply = Calls(method, "SetManualProxyUrl").Single();

        var gate = save.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault(i => i.Condition.Span.Contains(save.Span));
        Assert.True(gate != null, "W6-01: SetUpdateProxyUrl's outcome is not the condition of an if");
        Assert.True(gate!.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any(),
            "W6-01: the if that reads the outcome does not return on a failed save");
        Assert.True(apply.SpanStart > gate.Span.End,
            "W6-01: UpdateService.SetManualProxyUrl runs before the save's outcome is read");
        Assert.True(Calls(method, "LogConfigurationChange").Single().SpanStart > gate.Span.End,
            "W6-01: the audit row is written before the save's outcome is read");
    }

    /// <summary>
    /// W6-01, BEHAVIOUR (K7a shape row: read-only file -> WriteFailed -> "could not save", no "saved" toast, no audit
    /// row). The page has a real UserSettingsService over a read-only file and NO updater and NO audit log: a handler
    /// that goes on past the failed save touches one of them and throws.
    /// </summary>
    [Fact]
    public void W6_01_a_proxy_save_that_fails_shows_could_not_save_and_goes_no_further()
    {
        var dir = Path.Combine(_root, "proxy");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "user-settings.json");
        var settings = new UserSettingsService(path);
        settings.SaveSettings();
        Assert.True(File.Exists(path), "precondition: the settings file exists");

        var toast = new ToastService();
        var shown = new List<ToastNotification>();
        toast.OnShow += t => shown.Add(t);

        var pageType = PageType("SQLTriage.Pages.Settings");
        Assert.True(pageType != null, "SQLTriage.Pages.Settings is not in the product assembly");
        var page = Activator.CreateInstance(pageType!)!;
        ComponentProbe.Inject(page, "UserSettings", settings);
        ComponentProbe.Inject(page, "Toast", toast);
        ComponentProbe.SetField(page, "_updateProxyUrl", "http://proxy.example:8080");

        File.SetAttributes(path, FileAttributes.ReadOnly);
        Exception? thrown = null;
        try
        {
            pageType!.GetMethod("SaveUpdateProxy", Any)!.Invoke(page, null);
        }
        catch (TargetInvocationException ex) { thrown = ex.InnerException ?? ex; }
        finally { File.SetAttributes(path, FileAttributes.Normal); }

        Assert.True(thrown == null,
            "W6-01: after a save that FAILED the handler went on to the updater or the audit log (both are absent here): " + thrown?.GetType().Name);
        Assert.Null(settings.GetUpdateProxyUrl());
        Assert.DoesNotContain(shown, t => t.Type == ToastType.Success);
        var error = Assert.Single(shown, t => t.Type == ToastType.Error);
        Assert.StartsWith("Could not save", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The page's one sentence per outcome (K7a shape rows). Reached by reflection: absent on the base.</summary>
    [Fact]
    public void K7a_the_Settings_page_words_each_outcome_and_NothingToWrite_is_not_a_failure()
    {
        var pageType = PageType("SQLTriage.Pages.Settings")!;
        var text = pageType.GetMethod("SettingsSaveFailure", Any);
        Assert.True(text != null, "Settings.SettingsSaveFailure(StoreWriteOutcome) is not declared (K7a)");
        string? For(StoreWriteOutcome outcome) => (string?)text!.Invoke(null, new object[] { outcome });

        Assert.Null(For(StoreWriteOutcome.Saved));
        Assert.Null(For(StoreWriteOutcome.NothingToWrite));
        Assert.Equal("Could not save: the settings file (user-settings.json) could not be read.", For(StoreWriteOutcome.RefusedStoreUnreadable));
        Assert.Equal("Could not save the settings file (user-settings.json). Check the log for the reason, then try again.", For(StoreWriteOutcome.WriteFailed));

        // K7: the lines a failed save writes are drawn in the error colour, never the success colour.
        var failed = pageType.GetMethod("SaysItFailed", Any);
        Assert.True(failed != null, "Settings.SaysItFailed(string) is not declared (K7)");
        Assert.True((bool)failed!.Invoke(null, new object?[] { For(StoreWriteOutcome.WriteFailed) })!);
        Assert.True((bool)failed.Invoke(null, new object?[] { For(StoreWriteOutcome.RefusedStoreUnreadable) })!);
        Assert.False((bool)failed.Invoke(null, new object?[] { "Saved." })!);
        Assert.False((bool)failed.Invoke(null, new object?[] { null })!);
    }

    /// <summary>
    /// A3 gate MUT-06 (W2R2 add), BEHAVIOUR. Shape row: Accept, UseSqldbaDefault -> NothingToWrite (no appsettings.json
    /// to rewrite): the result line adds "There was no settings file to update." and the audit row says the setting
    /// holds for this run only, never "updated". RED on 3f2f263d: the line was the bare success text and the audit row
    /// said "updated". The Saved row (unchanged) is SettingsSqldbaDefaultRenderTests'. Everything is written under this
    /// test's own temp folder; the config path seam points at a file that does not exist.
    /// </summary>
    [Fact]
    public void MUT_06_accepting_the_SQLDBA_default_with_no_settings_file_says_so_and_audits_this_run_only()
    {
        var dir = Path.Combine(_root, "sqldba-default");
        Directory.CreateDirectory(dir);
        var missing = Path.Combine(dir, "appsettings.json");
        Assert.False(File.Exists(missing), "fixture: there must be no settings file");

        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(missing);
        var blob = new AzureBlobExportService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureBlobExportService>.Instance,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        using var audit = new AuditLogService(Path.Combine(dir, "audit"), startFlushTimer: false);

        var pageType = PageType("SQLTriage.Pages.Settings");
        Assert.True(pageType != null, "SQLTriage.Pages.Settings is not in the product assembly");
        var page = Activator.CreateInstance(pageType!)!;
        SqldbaUploadTestKit.Set(page, "BlobExport", blob);
        SqldbaUploadTestKit.Set(page, "AuditLog", audit);
        SqldbaUploadTestKit.Set(page, "UserState", new AppUserState(HostEnvironmentInfo.Desktop,
            new RbacService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RbacService>.Instance,
                Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json")),
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                new Microsoft.Extensions.DependencyInjection.ServiceCollection()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AppUserState>.Instance));
        SqldbaUploadTestKit.Set(page, "_showSqldbaConsent", true);
        SqldbaUploadTestKit.SuppressRender(page);

        pageType!.GetMethod("ApplySqldbaDefaults", Any)!.Invoke(page, null);

        Assert.False(File.Exists(missing), "fixture: the handler must not have created a settings file");
        Assert.Equal(SqldbaDefaultUpload.AuthModeMarker, blob.AuthMode);   // in force for this run, as before
        Assert.Equal("Uploads go to SQLDBA.ORG storage. There was no settings file to update.",
            (string?)SqldbaUploadTestKit.Get(page, "_azureResult"));

        audit.Flush();
        var rows = audit.ReadEntries(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), AuditEventType.ConfigurationChange).Entries
            .Where(e => e.Details.TryGetValue("ConfigType", out var t) && t == "Settings").ToList();
        var row = Assert.Single(rows);
        Assert.NotEqual("updated", row.Details["Action"]);
        Assert.Contains("this run only", row.Details["Action"], StringComparison.Ordinal);
    }

    /// <summary>The tuner writes an override in ONE place, which tests the outcome; its two handlers go through it.
    /// TRIPWIRE on the names inside the three methods.</summary>
    [Fact]
    public void K7a_the_tuner_shows_success_only_after_the_weight_store_said_it_wrote()
    {
        if (Page("Pages/RemediationTuner.razor") is not { } tree) return;

        foreach (var handler in new[] { "OnEdit", "OnReset" })
        {
            var method = Method(tree, handler);
            Assert.True(Calls(method, "SetOverride").Count == 0, $"K7a: {handler} still writes the override itself");
            Assert.True(Calls(method, "TryStoreOverride").Count == 1, $"K7a: {handler} does not go through TryStoreOverride");
        }

        var store = Method(tree, "TryStoreOverride");
        Assert.True(Calls(store, "SetOverride").Count == 1, "K7a: TryStoreOverride does not write the override");
        Assert.True(Names(store, "WriteFailed"), "K7a: TryStoreOverride does not test the outcome for WriteFailed");
        Assert.True(Calls(store, "ShowError").Count == 1, "K7a: TryStoreOverride says nothing when the write failed");
    }

    // ── W7-06: an unreadable history is never drawn as "Never" or "No execution history yet." ─────────

    [Fact]
    public void W7_06_scheduled_tasks_keeps_could_not_read_in_the_body()
    {
        if (Page("Pages/ScheduledTasks.razor") is not { } tree) return;

        var loadData = Method(tree, "LoadData");
        Assert.True(Calls(loadData, "Add").Any(c => Names(c, "_lastExecutionUnread")),
            "W7-06: LoadData does not record the tasks whose last run could not be read");
        var loadHistory = Method(tree, "LoadHistory");
        Assert.True(loadHistory.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => Names(a.Left, "_executionsNote")),
            "W7-06: LoadHistory does not keep the note of an unreadable history");

        var render = Method(tree, "BuildRenderTree");
        Assert.True(Names(render, "_lastExecutionUnread") && Names(render, "LastRunCouldNotBeRead"),
            "W7-06: the Last Run cell still falls back to \"Never\" when the history could not be read");
        Assert.True(Names(render, "_executionsNote"),
            "W7-06: the history tab still says \"No execution history yet.\" when the history could not be read");
    }

    // ── W2-06 and W2-07: XEvents ─────────────────────────────────────────────────────────────────────

    /// <summary>W2-06: each action reads _loadGen before its first await and passes both its result and its error
    /// through LabelIfOvertaken. STRUCTURE (order inside the method) with a TRIPWIRE on the two names.</summary>
    [Theory]
    [InlineData("StartSession")]
    [InlineData("StopSession")]
    [InlineData("DropSession")]
    [InlineData("CreateSession")]
    public void W2_06_an_XEvents_action_reads_the_generation_before_it_awaits_and_labels_what_comes_back(string handler)
    {
        if (Page("Pages/XEvents.razor") is not { } tree) return;
        var method = Method(tree, handler);

        var firstAwait = method.DescendantNodes().OfType<AwaitExpressionSyntax>().First();
        var taken = method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .FirstOrDefault(v => v.Initializer != null && Names(v.Initializer.Value, "_loadGen"));
        Assert.True(taken != null && taken.SpanStart < firstAwait.SpanStart,
            $"W2-06: {handler} does not read _loadGen into a local before its first await");
        Assert.True(Calls(method, "LabelIfOvertaken").Count == 2,
            $"W2-06: {handler} must pass its result AND its error through LabelIfOvertaken");
    }

    /// <summary>W2-06 shape rows: same generation -> the result as it is; the generation moved -> the result with its
    /// server, and still starting with "Error" when it is one (the box picks its colour from that word).</summary>
    [Fact]
    public void W2_06_a_result_that_comes_back_after_the_generation_moved_carries_its_server()
    {
        var pageType = PageType("SQLTriage.Pages.XEvents");
        if (pageType == null)
        {
            // Round A3-6 (ruling A36C-3): absent is accepted ONLY when THE ONE RULE proves the community build removes it.
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Pages.XEvents", _out),
                "SQLTriage.Pages.XEvents is missing from the product assembly, and the community build is not what removes it");
            return;
        }
        var label = pageType.GetMethod("LabelIfOvertaken", Any);
        Assert.True(label != null, "XEvents.LabelIfOvertaken is not declared (W2-06)");
        string Run(string result, long started, long current, string? server) =>
            (string)label!.Invoke(null, new object?[] { result, started, current, server })!;

        Assert.Equal("Session 'x' started", Run("Session 'x' started", 3, 3, "SQL01"));
        Assert.Equal("Session 'x' started (on SQL01)", Run("Session 'x' started", 3, 4, "SQL01"));
        Assert.Equal("Error: it failed (on SQL01)", Run("Error: it failed", 3, 5, "SQL01"));
        Assert.Equal("Error: it failed", Run("Error: it failed", 3, 5, null));
    }

    /// <summary>W2-06: a server switch clears both action messages. W2-07: a superseded load's real failure leaves a
    /// Debug line with its generation. TRIPWIRE on the names inside the methods.</summary>
    [Fact]
    public void W2_06_W2_07_a_switch_clears_the_action_messages_and_a_superseded_failure_is_logged()
    {
        if (Page("Pages/XEvents.razor") is not { } tree) return;

        foreach (var handler in new[] { "OnServerSelected", "OnXeServerChanged" })
        {
            var assigned = Method(tree, handler).DescendantNodes().OfType<AssignmentExpressionSyntax>().ToList();
            Assert.True(assigned.Any(a => Names(a.Left, "SessionActionMessage")) && assigned.Any(a => Names(a.Left, "CreateMessage")),
                $"W2-06: {handler} leaves an action message of the server the operator left");
        }

        var load = Method(tree, "LoadSessions");
        var catches = load.DescendantNodes().OfType<CatchClauseSyntax>().ToList();
        Assert.True(catches.Count >= 2, "W2-07: LoadSessions has no guard and failure catch pair");
        Assert.True(Calls(catches[^1], "LogSupersededRead").Count == 1,
            "W2-07: the failure catch drops a superseded load's real failure without a log line");
        var line = Method(tree, "LogSupersededRead");
        Assert.True(Calls(line, "LogDebug").Count == 1 && Names(line, "generation"),
            "W2-07: the superseded-read line is not a Debug line that carries the generation");
    }

    // ── W2-10: the VA failure log line carries the server ────────────────────────────────────────────

    [Fact]
    public void W2_10_the_VA_page_calls_the_progress_overload_that_logs_the_server()
    {
        var tree = Page("Pages/VulnerabilityAssessment.razor.cs")!;
        var call = Calls(tree.Root, "DescribeServerProgress").Single();
        var arguments = call.ArgumentList.Arguments;

        Assert.True(arguments.Count == 4 && arguments[1].Expression is IdentifierNameSyntax { Identifier.ValueText: "Logger" },
            "W2-10: the page must call DescribeServerProgress(p, Logger, out failureContext, out isAuthoredSentence); it passes: " + call.ArgumentList);
    }

    // ── W5-05: a ruled refusal is shown as a refusal ─────────────────────────────────────────────────

    [Fact]
    public void W5_05_remediation_counts_parse_failures_and_ruled_refusals_apart()
    {
        if (Page("Pages/Remediation.razor") is not { } tree) return;
        var render = Method(tree, "BuildRenderTree");

        Assert.True(Names(render, "CorpusParseFailureCount") && Names(render, "CorpusRuledRefusalCount"),
            "W5-05: the summary line does not tell a block that did not parse from a fix refused by ruling");
        Assert.False(Names(render, "CorpusMalformedCount"),
            "W5-05: the summary line still counts a ruled refusal as a fix block that \"did not parse\"");
        Assert.True(Calls(render, "IsCorpusRuledRefusal").Count >= 1,
            "W5-05: a ruled refusal's row is drawn with the parse-failure wording");
    }
}
