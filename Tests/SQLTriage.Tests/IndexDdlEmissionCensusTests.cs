/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdlEmissionCensusTests (lane index-ddl-guardrails, 2026-10-07) ──────────────────────
//
// INVARIANT I-0. Every index DDL statement the product OFFERS a user or EXECUTES is built by ONE C#
// builder, SQLTriage.Data.Services.IndexDdl (with its guardrail text, IndexDdlGuardrails). No other
// product code composes index DDL text.
//
// HOW THE SITES ARE ENUMERATED: STRUCTURALLY. Every method body in the PRODUCT assembly, including
// compiler-generated async/iterator state machines, lambdas and Razor component classes, is decoded
// through SQLTriage.Tests.Editions.ProductIl and SessionSafetyAnalyzer.Decode, and every ldstr operand
// is collected and attributed to its owner method (ProductIl.OwnerOf).
//
// HOW A LITERAL IS CLASSIFIED: BY CHARACTERS. ⚠ THIS CENSUS IS A TRIPWIRE ON THE LITERAL SIDE, NOT THE
// GUARANTEE (CLAUDE.md generation rule 2). A literal is index DDL when IndexDdlClassifier matches it
// anywhere. A keyword split across two RUNTIME pieces ("CREATE " + verb + "INDEX") evades it; the
// control Control_a_keyword_split_across_runtime_pieces_is_the_documented_blind_spot asserts that blind
// spot, so this comment cannot drift from what the census really sees.
//
// THE FROZEN LIST is keyed by (Owner.Method, exact literal), so a NEW literal in an allowlisted method
// still fires. Literals longer than 160 characters are keyed by a SHA-256 prefix of the exact text. It is
// asserted in both directions, like SessionSafetyCensusTests.FrozenUnguarded: an unlisted site is new
// debt, and a listed site that is gone must be deleted. It may only shrink.
//
// Two more facts below are TRIPWIRES (character scans), labelled as such: (b) the shipped
// wwwroot/scripts/*.js carry no string or template literal that classifies, and (c) the shipped
// Config/dashboard-config.json carries none outside the one frozen panel.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>The ONE classifier the IL, JS and JSON legs share (critic C8).</summary>
internal static class IndexDdlClassifier
{
    internal static readonly Regex Pattern = new(
        @"\b(CREATE|DROP|ALTER)\s+(UNIQUE\s+)?((NON)?CLUSTERED\s+)?(COLUMNSTORE\s+)?INDEX\b|\bINDEX\s+(\[|\{|IX_)|\bUPDATE\s+STATISTICS\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsIndexDdl(string? literal) => literal is not null && Pattern.IsMatch(literal);

    /// <summary>The frozen-list key of a literal: the literal itself, or a SHA-256 prefix when it is long.</summary>
    internal static string Key(string literal)
        => literal.Length <= 160
            ? literal
            : "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(literal))).Substring(0, 16);
}

/// <summary>Specimens in the TEST assembly, read by the controls through the same IL walk.</summary>
internal static class IndexDdlCensusSpecimens
{
    internal static string InterpolatedDrop(string x, string t) => $"DROP INDEX [{x}] ON {t}";

    internal static string SplitKeyword(string verb, string name) => verb + " " + Middle() + "INDEX " + name;

    private static string Middle() => "";
}

public class IndexDdlEmissionCensusTests
{
    private readonly ITestOutputHelper _out;

    public IndexDdlEmissionCensusTests(ITestOutputHelper output) => _out = output;

    // ── The frozen list ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Literals that classify and are NOT built by IndexDdl, each with its reason. It may only shrink.
    /// </summary>
    internal static readonly Dictionary<(string Owner, string Key), string> Frozen = new()
    {
        // Filled 2026-10-07 from the census's own OFFENDER lines on both profiles (lc-11), each with its
        // reason. Keyed by (Owner.Method, exact literal or its SHA-256 prefix).
        [("SQLTriage.Components.Shared.LiveChipMath..cctor", "ALTER INDEX")] = "A match key for the command column of sys.dm_exec_requests (LiveChipMath.MaintCommands), never DDL the product sends (live timeline chips 4b, SR7).",
        //   ALTER INDEX
        [("SQLTriage.Components.Shared.LiveChipMath..cctor", "CREATE INDEX")] = "A match key for the command column of sys.dm_exec_requests (LiveChipMath.MaintCommands), never DDL the product sends (live timeline chips 4b, SR7).",
        //   CREATE INDEX
        [("SQLTriage.Components.Shared.QueryPlanModal.ExecuteIndexFromOperator", "CREATE NONCLUSTERED INDEX")] = "S16: the plan viewer's backstop shape check and its refusal messages; it classifies the IndexDdl-built statement and composes none (critic C18 (1)).",
        //   CREATE NONCLUSTERED INDEX
        [("SQLTriage.Components.Shared.QueryPlanModal.ExecuteIndexFromOperator", "Rejected: only CREATE NONCLUSTERED INDEX statements can be executed from the plan viewer.")] = "S16: the plan viewer's backstop shape check and its refusal messages; it classifies the IndexDdl-built statement and composes none (critic C18 (1)).",
        //   Rejected: only CREATE NONCLUSTERED INDEX statements can be executed from the plan viewer.
        [("SQLTriage.Components.Shared.QueryPlanModal.ExecuteIndexFromOperator", "Not a single CREATE NONCLUSTERED INDEX statement.")] = "S16: the plan viewer's backstop shape check and its refusal messages; it classifies the IndexDdl-built statement and composes none (critic C18 (1)).",
        //   Not a single CREATE NONCLUSTERED INDEX statement.
        [("SQLTriage.Components.Shared.QueryPlanModal.ExecuteIndexFromOperator", "refused: not a single CREATE NONCLUSTERED INDEX statement")] = "S16: the plan viewer's backstop shape check and its refusal messages; it classifies the IndexDdl-built statement and composes none (critic C18 (1)).",
        //   refused: not a single CREATE NONCLUSTERED INDEX statement
        [("SQLTriage.Components.Shared.QueryPlanModal.ExecuteSingleIndex", "Failed to create index from operator")] = "Prose: a log message, not DDL.",
        //   Failed to create index from operator
        // Re-keyed 2026-11-30 (lane bundle-app-review-verified-fixes): DROP INDEX IF EXISTS idx_baseline_alert_server
        // replaced redundant CREATE INDEX IF NOT EXISTS idx_baseline_alert_server. Same S15 site and count.
        [("SQLTriage.Data.Caching.liveQueriesCacheStore.InitializeSchema", "sha256:9AB06686FE9BD559")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                CREATE TABLE IF NOT EXISTS cache_timeseries (\r\n                    query_id     TE...
        [("SQLTriage.Data.Services.AcceptedFindingsService.InitializeSchema", "sha256:67E1C85AFDDBC5BC")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n\r\n  ...
        [("SQLTriage.Data.Services.AlertHistoryService.InitializeSchema", "sha256:9AA748ADA5D53EEB")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.BenchmarkService.EnsureBenchmarkTables", "sha256:97E02DC2C58DB36E")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    CREATE TABLE IF NOT EXISTS benchmark_runs (\r\n                        run_id   ...
        [("SQLTriage.Data.Services.BlockingHistoryService.InitializeSchema", "sha256:BEEF95C2740E711F")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.CacheMetricsService.EnsureTableExists", "sha256:72924C61885DCFAC")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                CREATE TABLE IF NOT EXISTS cache_metrics (\r\n                    session_id       T...
        [("SQLTriage.Data.Services.Capacity.ConsolidationHistoryStore.InitializeSchema", "sha256:6166F0781FB70759")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                PRAGMA journal_mode=WAL;\r\n                PRAGMA synchronous=NORMAL;\r\n            ...
        [("SQLTriage.Data.Services.ChangeItemService.InitializeSchema", "sha256:8EAF6259225CFB92")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n\r\n  ...
        [("SQLTriage.Data.Services.ChangedObjectsService.InitializeSchema", "sha256:966E34C0448B5E6A")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n\r\n  ...
        [("SQLTriage.Data.Services.CodeHotspotsCacheService.InitializeSchema", "sha256:25837EBB268725D4")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15; re-frozen 2026-10-13 by lane hotspots-own-queries: is_monitoring column, schema v3; re-frozen 2026-10-19 by lane hotspots-cache-key-drops-plans: db_key column and key, schema v4; re-frozen 2026-10-21 by lane hotspots-cache-db-size: auto_vacuum pragma moved before journal_mode, INV-B4, no DDL change).",
        //   \r\n                PRAGMA auto_vacuum=INCREMENTAL;\r\n                PRAGMA journal_mode=WAL;\r\n...
        [("SQLTriage.Data.Services.GovernanceHistoryService.InitializeSchema", "sha256:8E48178BA8F8802B")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.HistoricalPerformanceService.InitializeSchema", "sha256:BBEA6A602E57C74D")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                PRAGMA journal_mode=WAL;\r\n                PRAGMA synchronous=NORMAL;\r\n            ...
        [("SQLTriage.Data.Services.Licensing.SeatRegister.InitializeSchema", "sha256:50FAAD4789E7F826")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n\r\n  ...
        [("SQLTriage.Data.Services.MaintenanceScriptService.GenerateIndexMaintenanceScriptAsync", " UPDATE STATISTICS: ")] = "Prose: the label before the UPDATE STATISTICS rollback sentence in RollbackGuidance; the statement itself is IndexDdl.FormatUpdateStatistics.",
        //   UPDATE STATISTICS:
        [("SQLTriage.Data.Services.MaintenanceScriptService.GenerateStatisticsUpdateScriptAsync", "   UPDATE STATISTICS Script — ")] = "Out of scope (brief section 7: the STATS and CHECKDB maintenance scripts): the statistics script still composes its own UPDATE STATISTICS text. Follow-up.", // voice-lint:allow
        //   UPDATE STATISTICS Script — voice-lint:allow (the exact product literal)
        [("SQLTriage.Data.Services.MaintenanceScriptService.GenerateStatisticsUpdateScriptAsync", "UPDATE STATISTICS ")] = "Out of scope (brief section 7: the STATS and CHECKDB maintenance scripts): the statistics script still composes its own UPDATE STATISTICS text. Follow-up.",
        //   UPDATE STATISTICS
        [("SQLTriage.Data.Services.PerformanceBaselineService.InitializeSchema", "sha256:89CAE5B3077905DD")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                CREATE TABLE IF NOT EXISTS performance_baselines (\r\n                    server_nam...
        [("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "Create index failed")] = "S16: remediation result and rollback messages (prose), not DDL.",
        //   Create index failed
        [("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "Create index failed: ")] = "S16: remediation result and rollback messages (prose), not DDL.",
        //   Create index failed:
        [("SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "Rollback DROP INDEX did not remove the index.")] = "S16: remediation result and rollback messages (prose), not DDL.",
        //   Rollback DROP INDEX did not remove the index.
        [("SQLTriage.Data.Services.Remediation.RemediationOpRenderer.TryRenderForClassification", "CREATE INDEX [ix_remediation_representative] ON [dbo].[t] ([c]);")] = "S16: the classifier's representative literal (pinned by BatchRollbackTests); classified, never offered or executed.",
        //   CREATE INDEX [ix_remediation_representative] ON [dbo].[t] ([c]);
        [("SQLTriage.Data.Services.RemediationFixClassifier..cctor", "AUTO-UPDATE STATISTICS")] = "Prose: a fix-classification label.",
        //   AUTO-UPDATE STATISTICS
        [("SQLTriage.Data.Services.RemediationTemplateStore.SeedShippedTemplates", "sha256:F2632B443F655099")] = "S16: a shipped remediation template description (prose).",
        //   Create a recommended missing index (CREATE INDEX) from a sys.dm_db_missing_index_* candidate. Rollba...
        [("SQLTriage.Data.Services.ScheduledTaskHistoryService.InitializeSchema", "sha256:7E6477949ABD67DD")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.ServerConfigBaselineService.InitializeSchema", "sha256:BB9AEF28DF90F61F")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.UptimeTrackerService.InitializeSchema", "sha256:485AB7EB943F89CF")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                    PRAGMA journal_mode=WAL;\r\n                    PRAGMA synchronous=NORMAL;\r\n    ...
        [("SQLTriage.Data.Services.UptimeTrackerService.InitializeSchema", "sha256:E229012E1531CC8A")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                        DROP TABLE IF EXISTS uptime_events;\r\n                        CREATE TABLE ...
        // Re-keyed 2026-10-09 (lane desktop-service-folder-hang, INV-2e): the schema literal gained the SQLite index
        // idx_wait_history_recorded on wait_stats_history(recorded_at). Same site, same S15 reason; the count is unchanged.
        // Re-keyed 2026-11-19 (lane wait-history-five-minute-sums, D1/D6/F12): the literal gained the covered_seconds column,
        // DROP INDEX IF EXISTS for idx_wait_history_lookup and idx_wait_history_category, and the SQLite index
        // idx_wait_history_server_recorded on wait_stats_history(server_name, recorded_at). Same site, same S15 reason.
        [("SQLTriage.Data.Services.WaitStatsHistoryService.InitializeSchema", "sha256:DA650C3FE5B95C67")] = "S15: the product's own SQLite store schema, never offered to a user (brief section 3 S15).",
        //   \r\n                PRAGMA journal_mode=WAL;\r\n                PRAGMA synchronous=NORMAL;\r\n            ...
        [("SQLTriage.Data.SqlSafetyValidator..cctor", "CREATE INDEX is a write — permitted only via the gated remediation lane")] = "S16: SqlSafetyValidator's refusal messages (prose).", // voice-lint:allow
        //   CREATE INDEX is a write — permitted only via the gated remediation lane voice-lint:allow (the exact product literal)
        [("SQLTriage.Data.SqlSafetyValidator..cctor", "DROP INDEX is a write — permitted only via the gated remediation lane")] = "S16: SqlSafetyValidator's refusal messages (prose).", // voice-lint:allow
        //   DROP INDEX is a write — permitted only via the gated remediation lane voice-lint:allow (the exact product literal)
        [("SQLTriage.Pages.MaintenanceRecommendations.BuildRenderTree", "<span><i class=\"fa-solid fa-chart-bar\"></i> Update Statistics</span>")] = "Prose: a label or section heading of the statistics script.",
        //   <span><i class=\"fa-solid fa-chart-bar\"></i> Update Statistics</span>
        [("SQLTriage.Pages.MaintenanceRecommendations.BuildRenderTree", "<span><i class=\"fa-solid fa-chart-bar\"></i> Update Statistics Script</span>\r\n                ")] = "Prose: a label or section heading of the statistics script.",
        //   <span><i class=\"fa-solid fa-chart-bar\"></i> Update Statistics Script</span>\r\n
        [("SQLTriage.Pages.MaintenanceRecommendations.ExportAll", "-- SECTION 2: Update Statistics")] = "Prose: a label or section heading of the statistics script.",
        //   -- SECTION 2: Update Statistics
        [("SQLTriage.Pages.QuickCheck.BuildRenderTree", "e.g. Missing index on Orders.CustomerId; vendor to deploy CREATE INDEX in the next maintenance window.")] = "Prose: a placeholder example in a rationale box.",
        //   e.g. Missing index on Orders.CustomerId; vendor to deploy CREATE INDEX in the next maintenance windo...
        [("SQLTriage.Pages.Remediation.BuildRenderTree", "sha256:0D507C004352177B")] = "Prose: the Remediation page's description of the gated CREATE INDEX (full profile only).",
        //   <p style=\"color:var(--text-muted);font-size:12px;margin:10px 0;\">\r\n                    Recommendatio... [full only]
    };

    // ── The walk ──────────────────────────────────────────────────────────────────────────────

    internal static IEnumerable<string> LiteralsOf(MethodBase m)
    {
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) yield break;
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            if (ins.Op != OpCodes.Ldstr) continue;
            string? s = null;
            try { s = m.Module.ResolveString(ins.Token); } catch { }
            if (s is not null) yield return s;
        }
    }

    internal sealed record Site(string Owner, Type OwnerType, string Literal);

    /// <summary>Every classified literal in the product assembly, with its owner method.</summary>
    internal static List<Site> ProductSites()
    {
        var sites = new List<Site>();
        var seen = new HashSet<(string, string)>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                foreach (var lit in LiteralsOf(m))
                {
                    if (!IndexDdlClassifier.IsIndexDdl(lit)) continue;
                    var owner = ProductIl.OwnerOf(m);
                    if (seen.Add((owner.Key, lit))) sites.Add(new Site(owner.Key, owner.Type, lit));
                }
        return sites;
    }

    private static bool IsTheBuilder(Type t) => t == typeof(IndexDdl) || t == typeof(IndexDdlGuardrails);

    private static string PasteLine(Site s)
        => $"        [(\"{s.Owner}\", \"{Escape(IndexDdlClassifier.Key(s.Literal))}\")] = \"REASON\",   // {Escape(Excerpt(s.Literal))}";

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string Excerpt(string s) => s.Length <= 100 ? s : s.Substring(0, 100) + "...";

    // ── (a) the IL census ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_index_ddl_literal_in_the_product_is_built_by_IndexDdl_or_frozen()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the Frozen (owner, literal) keys, read off Release IL on 2026-10-07 (lc-11)");
        var sites = ProductSites();
        var offenders = sites
            .Where(s => !IsTheBuilder(s.OwnerType))
            .Where(s => !Frozen.ContainsKey((s.Owner, IndexDdlClassifier.Key(s.Literal))))
            .OrderBy(s => s.Owner, StringComparer.Ordinal)
            .ToList();
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + PasteLine(o));

        offenders.Should().BeEmpty(
            "I-0: index DDL is built by IndexDdl, the one builder. A new literal that reads as CREATE / DROP / "
            + "ALTER INDEX or UPDATE STATISTICS outside it is a second builder. Build it through IndexDdl. If it "
            + "is prose (a label, a message) or the product's own database, it may join Frozen with a reason; "
            + "each offender is printed above as a paste-ready line.");
    }

    [Fact]
    public void The_frozen_list_may_only_shrink()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the Frozen (owner, literal) keys, read off Release IL on 2026-10-07 (lc-11)");
        var sites = ProductSites().Select(s => (s.Owner, IndexDdlClassifier.Key(s.Literal))).ToHashSet();
        var typesPresent = ProductIl.Types(ProductIl.Product).Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);

        var stale = new List<string>();
        var inert = 0;
        foreach (var key in Frozen.Keys)
        {
            // "Type..cctor" / "Type..ctor": cut at the "..", or the type name keeps a trailing dot,
            // is never found, and the entry reads as inert on every profile.
            var cut = key.Owner.Contains("..", StringComparison.Ordinal)
                ? key.Owner.IndexOf("..", StringComparison.Ordinal)
                : key.Owner.LastIndexOf('.');
            var typeName = key.Owner.Substring(0, cut);
            if (!typesPresent.Contains(typeName))
            {
                // A type this profile compiles out (buildprofile.targets). The entry is inert here and
                // judged on the profile that compiles it.
                inert++;
                continue;
            }
            if (!sites.Contains(key)) stale.Add($"{key.Owner} :: {key.Key}");
        }
        _out.WriteLine($"frozen={Frozen.Count} inert-in-this-profile={inert}");
        foreach (var s in stale) _out.WriteLine("STALE " + s);

        stale.Should().BeEmpty(
            "a frozen literal that is gone (fixed, or moved into IndexDdl) must be DELETED from Frozen. The list "
            + "may only shrink, and an entry that forgives nothing would forgive the next literal of that text.");
    }

    [Fact]
    public void Haystack_the_census_sees_the_builder_s_own_literals()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the floor of 5 IndexDdl owner methods carrying classified literals, read off Release IL");
        var mine = ProductSites().Where(s => IsTheBuilder(s.OwnerType)).ToList();
        foreach (var s in mine) _out.WriteLine($"BUILDER {s.Owner} :: {Excerpt(s.Literal)}");
        mine.Select(s => s.Owner).Distinct().Count().Should().BeGreaterThanOrEqualTo(5,
            "a FLOOR, not a pinned count (IL is configuration-specific): the walk must see IndexDdl's CREATE, "
            + "DROP, REBUILD, REORGANIZE and UPDATE STATISTICS builders, or its silence about everything else "
            + "means nothing. WHAT TO CHECK: ProductIl.Product, SessionSafetyAnalyzer.Decode, and the classifier.");
    }

    // ── Controls ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Control_an_interpolated_drop_in_the_test_assembly_is_flagged_by_the_same_walk()
    {
        var m = typeof(IndexDdlCensusSpecimens).GetMethod(nameof(IndexDdlCensusSpecimens.InterpolatedDrop), BindingFlags.Static | BindingFlags.NonPublic)!;
        LiteralsOf(m).Where(IndexDdlClassifier.IsIndexDdl).Should().NotBeEmpty(
            "$\"DROP INDEX [{x}] ON {t}\" compiles to an ldstr \"DROP INDEX [\", and the walk must flag it");
    }

    [Theory]
    [InlineData("SELECT 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(s.name)", true)]
    [InlineData("CREATE NONCLUSTERED INDEX IX_MTab_A, B ON [dbo].[MTab] ([A], [B])", true)]
    [InlineData("create unique clustered columnstore index cci on t", true)]
    [InlineData("ALTER INDEX ", true)]
    [InlineData("UPDATE STATISTICS ", true)]
    [InlineData("INDEX [ix]", true)]
    [InlineData("Index Maintenance Script", false)]
    [InlineData("Copy the drop script, with its guardrail header", false)]
    [InlineData("sys.dm_db_missing_index_details", false)]
    public void Control_the_classifier_reads_the_house_shapes(string literal, bool classified)
        => IndexDdlClassifier.IsIndexDdl(literal).Should().Be(classified, literal);

    [Fact]
    public void Control_a_keyword_split_across_runtime_pieces_is_the_documented_blind_spot()
    {
        var m = typeof(IndexDdlCensusSpecimens).GetMethod(nameof(IndexDdlCensusSpecimens.SplitKeyword), BindingFlags.Static | BindingFlags.NonPublic)!;
        LiteralsOf(m).Should().NotBeEmpty("haystack: the specimen has literals for the walk to read");
        LiteralsOf(m).Where(IndexDdlClassifier.IsIndexDdl).Should().BeEmpty(
            "THE BLIND SPOT, asserted: a keyword split across runtime pieces is invisible to a literal classifier");
        IndexDdlClassifier.IsIndexDdl(IndexDdlCensusSpecimens.SplitKeyword("CREATE", "[x]")).Should().BeTrue(
            "...while the text it builds at run time IS index DDL. That is why this census is a tripwire.");
    }

    // ── (b) TRIPWIRE (character scan): the shipped JS builds no index DDL ─────────────────────

    /// <summary>
    /// TRIPWIRE (character scan). The string and template literals of wwwroot/scripts/*.js (lib/
    /// excluded: vendored), comments stripped, must not classify. A JS builder was the S7 site; the plan
    /// viewer now sends a spec and C# builds the text.
    /// </summary>
    [Fact]
    public void Tripwire_the_shipped_javascript_carries_no_index_ddl_literal()
    {
        var dir = Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot", "scripts");
        var files = Directory.GetFiles(dir, "*.js", SearchOption.TopDirectoryOnly)
            .ToList();
        files.Should().Contain(f => Path.GetFileName(f) == "queryPlanV2.js", "haystack: the plan viewer's script is scanned");

        var hits = new List<string>();
        var literals = 0;
        foreach (var f in files)
            foreach (var lit in JsStringLiterals(File.ReadAllText(f)))
            {
                literals++;
                if (IndexDdlClassifier.IsIndexDdl(lit)) hits.Add($"{Path.GetFileName(f)} :: {Excerpt(lit)}");
            }
        _out.WriteLine($"js files={files.Count} literals={literals}");
        foreach (var h in hits) _out.WriteLine("JS " + h);
        literals.Should().BeGreaterThan(100, "haystack: the scan must actually read literals");
        hits.Should().BeEmpty("the JS layer builds no index DDL text; it sends a spec and C# builds it (I-0)");
    }

    [Fact]
    public void Control_the_js_scan_sees_the_pre_fix_template_and_skips_comments()
    {
        const string preFix = "// CREATE INDEX in a comment is not a literal\n"
            + "/* nor DROP INDEX [x] here */\n"
            + "let ddl = `CREATE NONCLUSTERED INDEX [${idxName}]\\nON ${target}`;\n"
            + "const s = 'it''s fine';";
        var lits = JsStringLiterals(preFix).ToList();
        lits.Where(IndexDdlClassifier.IsIndexDdl).Should().ContainSingle("the pre-fix template literal is flagged, the comments are not");
    }

    /// <summary>String, template and quoted literals of a JS source, comments skipped. A tripwire lexer: regex literals are not modelled.</summary>
    internal static IEnumerable<string> JsStringLiterals(string src)
    {
        var i = 0;
        while (i < src.Length)
        {
            var ch = src[i];
            if (ch == '/' && i + 1 < src.Length && src[i + 1] == '/') { while (i < src.Length && src[i] != '\n') i++; continue; }
            if (ch == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                var end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? src.Length : end + 2;
                continue;
            }
            if (ch is '\'' or '"' or '`')
            {
                var sb = new StringBuilder();
                i++;
                while (i < src.Length && src[i] != ch)
                {
                    if (src[i] == '\\' && i + 1 < src.Length) { sb.Append(src[i]).Append(src[i + 1]); i += 2; continue; }
                    if (ch != '`' && src[i] == '\n') break;
                    sb.Append(src[i]);
                    i++;
                }
                i++;
                yield return sb.ToString();
                continue;
            }
            i++;
        }
    }

    // ── (c) TRIPWIRE (character scan): the shipped dashboard config ───────────────────────────

    /// <summary>The ONE frozen panel: its [Create Script] column is follow-up lane dashboard-liveindexes-create-script (brief S10).
    /// Lane sp-triage-section-18-index-suggestions (2026-11-14) rebuilt that column in the panel's own SQL: one runnable
    /// CREATE NONCLUSTERED INDEX per row (keys by statistics, QUOTENAME, hashed name) or a note, the rule of sp_triage section
    /// 18. It is still index DDL built outside IndexDdl, so the panel stays frozen; moving it into IndexDdl and deleting
    /// FrozenPanel is queue/bundle-finding-detail-every-surface.md, member dashboard-grid-hides-fix-text.</summary>
    private const string FrozenPanel = "liveindexes.high_impact_missing";

    /// <summary>
    /// TRIPWIRE (character scan). Every string value in Config/dashboard-config.json that classifies must sit
    /// inside the one frozen panel. Config/dashboard-config.superseded.json is the migrator's embedded
    /// history (SQLTriage.csproj) and is excluded by name.
    /// </summary>
    [Fact]
    public void Tripwire_the_shipped_dashboard_config_carries_index_ddl_only_in_the_frozen_panel()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var hits = new List<(string Panel, string Path)>();
        var strings = 0;
        Walk(doc.RootElement, "$", null, hits, ref strings);
        foreach (var h in hits) _out.WriteLine($"JSON {h.Panel} :: {h.Path}");

        strings.Should().BeGreaterThan(1000, "haystack: the walk must read the config's strings");
        hits.Where(h => h.Panel != FrozenPanel).Should().BeEmpty(
            "a dashboard panel that offers index DDL text is a site outside IndexDdl (I-0)");
        hits.Should().Contain(h => h.Panel == FrozenPanel,
            "the frozen panel still carries its [Create Script] column. When the follow-up lane fixes it, delete "
            + "FrozenPanel: the list may only shrink.");
    }

    private static void Walk(JsonElement e, string path, string? panel, List<(string, string)> hits, ref int strings)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                if (e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) panel = id.GetString();
                foreach (var p in e.EnumerateObject()) Walk(p.Value, path + "." + p.Name, panel, hits, ref strings);
                break;
            case JsonValueKind.Array:
                var n = 0;
                foreach (var v in e.EnumerateArray()) Walk(v, path + "[" + n++ + "]", panel, hits, ref strings);
                break;
            case JsonValueKind.String:
                strings++;
                if (IndexDdlClassifier.IsIndexDdl(e.GetString())) hits.Add((panel ?? "(no panel)", path));
                break;
        }
    }
}
