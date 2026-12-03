/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// INVARIANT I1, the app's clause (lane bundle-our-own-footprint-on-the-client-s-server, ruling C3-01): every statement the
/// app sends to a client's server that references a plan source (<c>sys.dm_exec_query_plan</c>,
/// <c>sys.dm_exec_text_query_plan</c>, <c>sys.dm_exec_query_plan_stats</c>, <c>sys.dm_exec_query_statistics_xml</c>) or
/// applies an xml method to plan xml asks for NO memory grant, so it cannot queue on RESOURCE_SEMAPHORE when the client is
/// short of memory (measured 2026-10-16 on OLD2017: 69.6 s and 79.7 s waits in a T-SQL plan parse).
///
/// <para><b>The set, enumerated from the code.</b> (i) Every string literal (plain, verbatim, raw, and the text parts of an
/// interpolated string) in <c>Data/**/*.cs</c>, read from each file's Roslyn syntax tree, that names a plan source or calls
/// <c>.exist/.value/.nodes/.query</c> on a <c>*plan*</c> column; a site is the member that holds it. (ii) Every string in
/// <c>Config/alert-definitions.json</c> and <c>Config/dashboard-config.json</c> (parsed JSON; an array element is named by its
/// <c>id</c>) that does the same: the alert queries and the panels' <c>query.sqlServer</c>/<c>query.sqlServerLegacy</c>.
/// (iv) (brief row C3-01 (iv), gate finding R4) Every script file the app sends whole to a client's server: each
/// <c>ScriptPath</c> of <c>Config/script-configurations.json</c> (parsed JSON, disabled entries too;
/// <c>DiagnosticScriptRunner</c> reads <c>scripts/&lt;ScriptPath&gt;</c> and sends its batches), and each
/// <c>BPScripts/*.sql</c> (the folder <c>BPScriptService.SyncScriptsFromFolder</c> lists; Pages/BestPractice.razor sends its
/// batches): a file whose text names a plan source or applies an xml method to plan xml is the site <c>scripts/&lt;file&gt;</c>
/// or <c>BPScripts/&lt;file&gt;</c>; a ScriptPath whose file is missing cannot be read, so it is a site too (fail closed). Each
/// site must have a row in <see cref="Table"/> by kind: GRANT-SAFE (the lane's D1 showplan driver proved GrantedMemory 0 on its
/// plan-content statements), DBA-SCRIPT (text emitted for a person to run, never executed by the app: proved from the call
/// graph, and its member creates no command), RUN-ON-REQUEST (the app runs it on a client's server only on a user's explicit
/// action: proved from the call graph, and its reason names the page, the handler and the method), or QUEUED (the reason is
/// the queue item that fixes it). An unlisted site fails; a row with no site (stale) fails.</para>
///
/// <para><b>⚠ A TRIPWIRE, NOT THE GUARANTEE.</b> It finds plan-source NAMES in literal text: a name built by concatenating
/// two literals, read at run time from a file other than the script files of input (iv), or sent from outside <c>Data/</c>
/// is not seen, and a listed site's grant is not measured here. The guarantee for a GRANT-SAFE row is the D1 showplan run named in its reason
/// (<c>phase2/d1_showplan.py</c> in the lane's evidence); a QUEUED row has no guarantee until its queue item lands.</para>
///
/// <para>It reads no product IL or PE metadata, so it is outside ProductCountGuardCensusTests' population (no mark).
/// Proof row M1-R5: <see cref="A_planted_unlisted_plan_read_and_a_stale_row_are_both_red"/> is its planted negative
/// control; <see cref="A_planted_script_list_entry_that_reads_a_plan_is_unlisted"/> is input (iv)'s.</para>
/// </summary>
public sealed class AppPlanReadCensusTests
{
    internal enum Kind { GrantSafe, DbaScript, Queued, RunOnRequest }

    internal sealed record Row(string Site, Kind Kind, string Reason);

    private const string MonitoringQueue = "queue/app-monitoring-plan-reads-grant-safe.md";

    private const string HintScript =
        "the script HintOverrideScriptService.Render returns as HintOverrideResult.Script; its only reader, "
        + "Components/Dashboards/HintOverrideScriptPanel.razor, shows it, copies it to the clipboard or downloads it; the app's "
        + "own SQL in that service is the read-only constants ReadFactsAsync runs (call graph read 2026-11-25, footprint lane part 1b)";

    private const string DiagnosticRun =
        "run only on a user's request: Pages/FullAudit.razor, its Run Selected, per-script Run and Run against all servers "
        + "buttons (RunSelectedScripts, RunScript, RequestRunAllServers) park the run in AskThenRun; only the "
        + "FullDiagnosticsConfirm dialog's Install and run (OnConfirmInstallAndRun, INV-8q) starts RunSelectedScriptsConfirmed, "
        + "RunScriptConfirmed, RunAgainstAllServersConfirmed or RunAgainstAllServersParallelConfirmed, the only product callers "
        + "of DiagnosticScriptRunner.ExecuteScriptAsync, which sends the file's batches; DiagnosticScriptRunner."
        + "ExecuteAllEnabledScriptsAsync has no product caller (call graph read 2026-11-25, footprint lane part 1b fix round 1)";

    private const string BestPracticeRun =
        "run only on a user's request: Pages/BestPractice.razor, its Run Selected Scripts button (RunSelected) calls "
        + "ExecuteScript, the only member that sends a BPScripts file's batches; BPScriptService only lists, reads and saves "
        + "the files (call graph read 2026-11-25, footprint lane part 1b fix round 1)";

    /// <summary>THE table: one row per site, by kind. Change a kind only with its proof.</summary>
    internal static readonly Row[] Table =
    {
        new("Data/Services/PlanProbe/PlanCacheReader.cs::PlanCacheReader.Sql", Kind.GrantSafe,
            "D1 showplan driver: both plan-text statements GrantedMemory 1024 KB -> 0 and no Sort, NEW2022 2026-11-25 (small build "
            + "logs/d1-reader-NEW2022.log) and OLD2017 (main loop, logs/main-loop-OLD2017.log); re-proved after set B gained its "
            + "no_whole_plan flag (brief row W1): GrantedMemory 0 and no memory operator on both plan-text statements, NEW2022 "
            + "(max server memory 2,048 MB before and after) and OLD2017 (798 MB), part 1b fix round 1 logs/d1-reader-fix.log"),
        new("Data/Services/AlertSubjectResolver.cs::AlertSubjectResolver.PlanConvertSql", Kind.Queued, MonitoringQueue),
        new("Data/Services/LiveSessionSampler.cs::LiveSessionSampler.CardPlanSql", Kind.Queued, MonitoringQueue),
        new("Data/Services/QueryContext/QueryContextSql.cs::QueryContextSql.PlanTail", Kind.Queued, MonitoringQueue),
        new("Data/SessionDataService.cs::SessionDataService.LivePlanForSpidSql", Kind.Queued, MonitoringQueue),
        new("Config/alert-definitions.json::alerts[implicit_column_conversions].query", Kind.Queued, MonitoringQueue),
        new("Config/dashboard-config.json::dashboards[livequerystats].panels[livequerystats.top_cpu].query.sqlServer", Kind.Queued, MonitoringQueue),
        new("Config/dashboard-config.json::dashboards[livequerystats].panels[livequerystats.top_io].query.sqlServer", Kind.Queued, MonitoringQueue),
        new("Config/dashboard-config.json::dashboards[livequerystats].panels[livequerystats.top_duration].query.sqlServer", Kind.Queued, MonitoringQueue),
        new("Data/Services/HintOverrideScriptService.cs::HintOverrideScriptService.AppendExistingGuideCheck", Kind.DbaScript, HintScript),
        new("Data/Services/HintOverrideScriptService.cs::HintOverrideScriptService.AppendPlanGuideSections", Kind.DbaScript, HintScript),
        new("Data/Services/HintOverrideScriptService.cs::HintOverrideScriptService.AppendQueryStoreHintSections", Kind.DbaScript, HintScript),
        new("scripts/sp_Blitz.sql", Kind.RunOnRequest, DiagnosticRun),
        new("scripts/SQLDBA.ORG.sp_triage.sql", Kind.RunOnRequest, DiagnosticRun),
        new("scripts/Check_BP_Servers.sql", Kind.RunOnRequest, "disabled in the shipped list; when a user enables it, " + DiagnosticRun),
        new("BPScripts/Install-All-Scripts.sql", Kind.RunOnRequest, BestPracticeRun),
    };

    private static readonly Regex PlanSource = new(
        @"dm_exec_query_plan|dm_exec_text_query_plan|dm_exec_query_plan_stats|dm_exec_query_statistics_xml", RegexOptions.IgnoreCase);

    private static readonly Regex XmlMethodOverPlan = new(@"\b\w*plan\w*\s*\.\s*(exist|value|nodes|query)\s*\(", RegexOptions.IgnoreCase);

    internal static bool ReadsPlan(string text) => PlanSource.IsMatch(text) || XmlMethodOverPlan.IsMatch(text);

    private static readonly SyntaxKind[] StringTokens =
    {
        SyntaxKind.StringLiteralToken, SyntaxKind.InterpolatedStringTextToken, SyntaxKind.SingleLineRawStringLiteralToken,
        SyntaxKind.MultiLineRawStringLiteralToken, SyntaxKind.Utf8StringLiteralToken, SyntaxKind.Utf8SingleLineRawStringLiteralToken,
        SyntaxKind.Utf8MultiLineRawStringLiteralToken,
    };

    // ───────── the enumerators ─────────

    /// <summary>The plan-read sites of one C# file: "<paramref name="relPath"/>::Type.Member" per member holding such a literal,
    /// with the member's syntax (for the DBA-SCRIPT check).</summary>
    internal static IEnumerable<(string Site, SyntaxNode Member)> CSharpSites(string relPath, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in root.DescendantTokens())
        {
            if (!StringTokens.Contains(token.Kind()) || !ReadsPlan(token.ValueText)) continue;
            var member = token.Parent!.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().First();
            var types = member.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText);
            var name = member switch
            {
                FieldDeclarationSyntax f => (token.Parent!.AncestorsAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault()
                                             ?? f.Declaration.Variables[0]).Identifier.ValueText,
                MethodDeclarationSyntax md => md.Identifier.ValueText,
                PropertyDeclarationSyntax p => p.Identifier.ValueText,
                ConstructorDeclarationSyntax => ".ctor",
                BaseTypeDeclarationSyntax => "(type)",
                _ => member.Kind().ToString(),
            };
            var site = relPath + "::" + string.Join(".", member is BaseTypeDeclarationSyntax ? types : types.Append(name));
            if (seen.Add(site)) yield return (site, member);
        }
    }

    /// <summary>The plan-read sites of one JSON file: "<paramref name="relPath"/>::path" per string value that reads a plan; an
    /// array element is named by its <c>id</c> when it has one, else by its index.</summary>
    internal static IEnumerable<string> JsonSites(string relPath, string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var found = new List<string>();
        void Walk(JsonElement e, string path)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name);
                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in e.EnumerateArray())
                    {
                        var id = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String
                            ? idv.GetString() : i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        Walk(item, path + "[" + id + "]");
                        i++;
                    }
                    break;
                case JsonValueKind.String:
                    if (ReadsPlan(e.GetString() ?? "")) found.Add(relPath + "::" + path);
                    break;
            }
        }
        Walk(doc.RootElement, "");
        return found.Distinct(StringComparer.Ordinal).ToList();
    }

    internal static readonly string[] JsonFiles = { "Config/alert-definitions.json", "Config/dashboard-config.json" };

    /// <summary>Input (iv): the list DiagnosticScriptRunner reads, and the folder its scripts are read from.</summary>
    internal const string ScriptConfigFile = "Config/script-configurations.json";

    internal const string ScriptsFolder = "scripts";

    /// <summary>Input (iv): the folder BPScriptService lists (<c>*.sql</c>, top level).</summary>
    internal const string BPScriptsFolder = "BPScripts";

    /// <summary>
    /// Input (iv): the plan-read sites of the scripts DiagnosticScriptRunner sends, from the script list
    /// (<paramref name="configJson"/>, parsed; every entry, enabled or not). <paramref name="readScript"/> returns a
    /// ScriptPath's text, or null when its file is missing: such an entry is a site (it cannot be read, so it cannot be
    /// cleared).
    /// </summary>
    internal static IEnumerable<string> ScriptRunnerSites(string configJson, Func<string, string?> readScript)
    {
        using var doc = JsonDocument.Parse(configJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var found = new List<string>();
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var sp = entry.EnumerateObject().FirstOrDefault(p => p.Name.Equals("ScriptPath", StringComparison.OrdinalIgnoreCase));
            if (sp.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sp.Value.GetString())) continue;
            var path = sp.Value.GetString()!;
            var site = ScriptsFolder + "/" + path.Replace('\\', '/');
            var text = readScript(path);
            if (text is null) found.Add(site + " (file not found: unread, so it counts)");
            else if (ReadsPlan(text)) found.Add(site);
        }
        return found.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Every site in the product tree under <paramref name="root"/>, plus any planted (path, text) inputs and any
    /// planted script list (input (iv): the list's JSON and the script files it names, by ScriptPath).</summary>
    internal static List<(string Site, SyntaxNode? Member)> AllSites(string root, IEnumerable<(string Path, string Text)>? planted = null,
        (string Json, IReadOnlyDictionary<string, string> Files)? plantedScripts = null)
    {
        var sites = new List<(string Site, SyntaxNode? Member)>(TreeSites(root));
        foreach (var (path, text) in planted ?? Enumerable.Empty<(string, string)>())
            sites.AddRange(path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? JsonSites(path, text).Select(s => (s, (SyntaxNode?)null))
                : CSharpSites(path, text).Select(s => (s.Site, (SyntaxNode?)s.Member)));
        if (plantedScripts is { } ps)
            sites.AddRange(ScriptRunnerSites(ps.Json, p => ps.Files.TryGetValue(p, out var t) ? t : null).Select(s => (s, (SyntaxNode?)null)));
        return sites;
    }

    private static readonly Dictionary<string, List<(string Site, SyntaxNode? Member)>> TreeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The real tree's sites, walked once per test run (every test of this class reads the same tree).</summary>
    private static List<(string Site, SyntaxNode? Member)> TreeSites(string root)
    {
        lock (TreeCache)
        {
            if (TreeCache.TryGetValue(root, out var cached)) return cached;
            var walked = WalkTree(root);
            TreeCache[root] = walked;
            return walked;
        }
    }

    private static List<(string Site, SyntaxNode? Member)> WalkTree(string root)
    {
        var sites = new List<(string, SyntaxNode?)>();
        var data = Path.Combine(root, "Data");
        foreach (var file in Directory.EnumerateFiles(data, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            sites.AddRange(CSharpSites(rel, File.ReadAllText(file)).Select(s => (s.Site, (SyntaxNode?)s.Member)));
        }
        foreach (var rel in JsonFiles)
            sites.AddRange(JsonSites(rel, File.ReadAllText(Path.Combine(root, rel))).Select(s => (s, (SyntaxNode?)null)));
        sites.AddRange(ScriptRunnerSites(File.ReadAllText(Path.Combine(root, ScriptConfigFile)), p =>
        {
            var file = Path.Combine(root, ScriptsFolder, p);
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }).Select(s => (s, (SyntaxNode?)null)));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, BPScriptsFolder), "*.sql", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
            if (ReadsPlan(File.ReadAllText(file))) sites.Add((BPScriptsFolder + "/" + Path.GetFileName(file), null));
        return sites;
    }

    /// <summary>Every failure of the census over <paramref name="sites"/> against <paramref name="table"/>: UNLISTED, STALE,
    /// a DBA-SCRIPT member that creates or runs a command, a QUEUED row whose reason is not a queue item, a row with no reason.</summary>
    internal static List<string> Judge(IReadOnlyList<(string Site, SyntaxNode? Member)> sites, IReadOnlyList<Row> table)
    {
        var failures = new List<string>();
        var bySite = table.ToDictionary(r => r.Site, StringComparer.Ordinal);
        foreach (var (site, member) in sites)
        {
            if (!bySite.TryGetValue(site, out var row))
            {
                failures.Add("UNLISTED " + site + ": a statement the app sends that reads a plan, with no row. Prove it grant-free with the D1 "
                             + "driver (GRANT-SAFE), prove from the call graph that the app never runs it (DBA-SCRIPT), or add it to "
                             + MonitoringQueue + " (QUEUED)");
                continue;
            }
            if (row.Kind == Kind.DbaScript && member != null)
            {
                var runs = member.DescendantNodes().OfType<IdentifierNameSyntax>().Select(n => n.Identifier.ValueText)
                    .FirstOrDefault(n => n is "SqlCommand" or "ExecuteReaderAsync" or "ExecuteReader" or "ExecuteNonQuery"
                                         or "ExecuteNonQueryAsync" or "ExecuteScalar" or "ExecuteScalarAsync" or "CreateCommand");
                if (runs != null) failures.Add("DBA-SCRIPT " + site + " names " + runs + ": a script the app runs is not a DBA script");
            }
        }
        var found = new HashSet<string>(sites.Select(s => s.Site), StringComparer.Ordinal);
        foreach (var row in table)
        {
            if (!found.Contains(row.Site)) failures.Add("STALE " + row.Site + ": the row names no plan-reading site any more; delete it");
            if (string.IsNullOrWhiteSpace(row.Reason)) failures.Add("NO REASON " + row.Site);
            if (row.Kind == Kind.Queued && !(row.Reason.StartsWith("queue/", StringComparison.Ordinal) && row.Reason.EndsWith(".md", StringComparison.Ordinal)))
                failures.Add("QUEUED " + row.Site + " must name its queue item (queue/<slug>.md), not '" + row.Reason + "'");
            if (row.Kind == Kind.RunOnRequest && !row.Reason.Contains(".razor", StringComparison.Ordinal))
                failures.Add("RUN-ON-REQUEST " + row.Site + " must name the page that runs it on a user's request (Pages/<page>.razor), the handler and the method");
        }
        return failures;
    }

    private static string Root() => RawPassedScan.RepoRoot().FullName;

    // ───────── the census ─────────

    [Fact]
    public void Every_app_statement_that_reads_a_plan_has_a_row_by_kind_and_every_row_a_site()
    {
        var sites = AllSites(Root());
        // Liveness: the walker sees the audit's own plan read and a JSON site, or its silence means nothing.
        Assert.Contains(sites, s => s.Site == "Data/Services/PlanProbe/PlanCacheReader.cs::PlanCacheReader.Sql");
        Assert.Contains(sites, s => s.Site.StartsWith("Config/alert-definitions.json::", StringComparison.Ordinal));
        var failures = Judge(sites, Table);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>The audit's own plan read is the one site this lane makes GRANT-SAFE (member 1d); every monitoring site is
    /// QUEUED on one item until it is fixed.</summary>
    [Fact]
    public void The_audit_plan_read_is_grant_safe_and_the_monitoring_reads_are_queued_on_one_item()
    {
        Assert.Equal(new[] { "Data/Services/PlanProbe/PlanCacheReader.cs::PlanCacheReader.Sql" },
            Table.Where(r => r.Kind == Kind.GrantSafe).Select(r => r.Site));
        Assert.All(Table.Where(r => r.Kind == Kind.Queued), r => Assert.Equal(MonitoringQueue, r.Reason));
        Assert.Equal(Table.Length, Table.Select(r => r.Site).Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// Proof row M1-R5, the planted negative control: the same walk and judge over the real tree PLUS a planted C# file whose
    /// literal reads a plan and a planted alert file whose query applies an xml method to plan xml: both are UNLISTED. A row
    /// for a site that does not exist is STALE; a DBA-SCRIPT member that creates a command is red; a QUEUED row must name its
    /// queue item. Each control first shows the clean tree is green, so the red is the plant's.
    /// </summary>
    [Fact]
    public void A_planted_unlisted_plan_read_and_a_stale_row_are_both_red()
    {
        var root = Root();
        Assert.Empty(Judge(AllSites(root), Table));   // control: green without the plants

        var plantedCs = ("Data/Planted/PlantedPlanRead.cs",
            "namespace P { internal static class PlantedPlanRead { internal const string Sql = \"SELECT p.query_plan FROM sys.dm_exec_requests r \" + \"CROSS APPLY sys.dm_exec_query_plan(r.plan_handle) p;\"; } }");
        var plantedJson = ("Config/planted-alerts.json",
            "{ \"alerts\": [ { \"id\": \"planted_xml\", \"query\": \"SELECT COUNT(*) FROM #p WHERE p.query_plan.exist('//Warnings') = 1\" } ] }");
        var failures = Judge(AllSites(root, new[] { plantedCs, plantedJson }), Table);
        Assert.Contains(failures, f => f.StartsWith("UNLISTED Data/Planted/PlantedPlanRead.cs::PlantedPlanRead.Sql:", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.StartsWith("UNLISTED Config/planted-alerts.json::alerts[planted_xml].query", StringComparison.Ordinal));

        var stale = Table.Append(new Row("Data/Gone.cs::Gone.Sql", Kind.GrantSafe, "x")).ToArray();
        Assert.Contains(Judge(AllSites(root), stale), f => f.StartsWith("STALE Data/Gone.cs::Gone.Sql", StringComparison.Ordinal));

        var runner = ("Data/Planted/RunsIt.cs",
            "namespace P { internal static class RunsIt { static void Go(object cn) { var cmd = new SqlCommand(\"SELECT * FROM sys.dm_exec_query_plan(0x00)\"); } } }");
        var withRunner = Table.Append(new Row("Data/Planted/RunsIt.cs::RunsIt.Go", Kind.DbaScript, "x")).ToArray();
        Assert.Contains(Judge(AllSites(root, new[] { runner }), withRunner), f => f.StartsWith("DBA-SCRIPT Data/Planted/RunsIt.cs::RunsIt.Go names SqlCommand", StringComparison.Ordinal));

        var badQueue = Table.Select(r => r.Kind == Kind.Queued ? r with { Reason = "later" } : r).ToArray();
        Assert.Contains(Judge(AllSites(root), badQueue), f => f.StartsWith("QUEUED ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Brief row C3-01 (iv) (gate finding R4), its planted control: a planted script list whose DISABLED entry points at a
    /// planted plan-reading .sql, and whose other entry points at a file that does not exist, gives two UNLISTED sites; an
    /// entry whose script reads no plan is no site; a RUN-ON-REQUEST row whose reason names no page is red. The control first
    /// shows the clean tree is green and that the real list's plan-reading scripts are sites.
    /// </summary>
    [Fact]
    public void A_planted_script_list_entry_that_reads_a_plan_is_unlisted()
    {
        var root = Root();
        var real = AllSites(root);
        Assert.Empty(Judge(real, Table));   // control: green without the plants
        Assert.Contains(real, s => s.Site == "scripts/sp_Blitz.sql");
        Assert.Contains(real, s => s.Site == "BPScripts/Install-All-Scripts.sql");

        var list = "[ { \"Name\": \"planted\", \"ScriptPath\": \"planted-plan-read.sql\", \"Enabled\": false },"
                   + " { \"Name\": \"gone\", \"ScriptPath\": \"no-such-script.sql\", \"Enabled\": true },"
                   + " { \"Name\": \"quiet\", \"ScriptPath\": \"planted-quiet.sql\", \"Enabled\": true } ]";
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["planted-plan-read.sql"] = "CREATE PROCEDURE dbo.p AS SELECT qp.query_plan FROM sys.dm_exec_query_stats qs\r\nCROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) qp;",
            ["planted-quiet.sql"] = "SELECT plan_handle FROM sys.dm_exec_query_stats;",
        };
        var failures = Judge(AllSites(root, null, (list, files)), Table);
        Assert.Contains(failures, f => f.StartsWith("UNLISTED scripts/planted-plan-read.sql:", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.StartsWith("UNLISTED scripts/no-such-script.sql (file not found", StringComparison.Ordinal));
        Assert.DoesNotContain(failures, f => f.Contains("planted-quiet", StringComparison.Ordinal));

        var noPage = Table.Select(r => r.Kind == Kind.RunOnRequest ? r with { Reason = "a user runs it" } : r).ToArray();
        Assert.Contains(Judge(real, noPage), f => f.StartsWith("RUN-ON-REQUEST scripts/sp_Blitz.sql must name the page", StringComparison.Ordinal));
    }

    /// <summary>The literal kinds the walker reads, each proved on a planted file: plain, verbatim, interpolated text, raw.</summary>
    [Theory]
    [InlineData("class C { const string S = \"x dm_exec_text_query_plan(h, 0, -1)\"; }", "C.S")]
    [InlineData("class C { const string S = @\"x\r\nsys.dm_exec_query_statistics_xml(1)\"; }", "C.S")]
    [InlineData("class C { string M(int s) => $\"SELECT * FROM sys.dm_exec_query_plan_stats({s})\"; }", "C.M")]
    [InlineData("class C { const string S = \"\"\"\n  SELECT x.plan_xml.value('a', 'int')\n  \"\"\"; }", "C.S")]
    [InlineData("class C { class D { void M() { var q = \"OUTER APPLY sys.dm_exec_query_plan(p)\"; } } }", "C.D.M")]
    public void The_walker_reads_every_literal_kind(string source, string member)
    {
        Assert.Equal(new[] { "X.cs::" + member }, CSharpSites("X.cs", source).Select(s => s.Site));
    }

    [Theory]
    [InlineData("class C { const string S = \"SELECT plan_handle FROM sys.dm_exec_query_stats\"; }")]
    [InlineData("class C { // sys.dm_exec_query_plan in a comment is trivia\n const string S = \"x\"; }")]
    public void Text_that_reads_no_plan_is_no_site(string source) => Assert.Empty(CSharpSites("X.cs", source));
}
