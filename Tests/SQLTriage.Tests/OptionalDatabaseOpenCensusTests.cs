/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;
using K = SQLTriage.Tests.OptionalDatabaseOpenAnalyzer.Kind;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (I1 and I3, lane dashboards-sqlwatch-absent-db, 2026-09-30): no connection SQLTriage opens
/// names an initial database the instance does not have or this login cannot open. SQL Server refuses such
/// a login and writes <c>Login failed ... Failed to open the explicitly specified database</c> (18456 state
/// 38) into the client's error log; a client with no SQLWATCH saw exactly that. So every call that SETS an
/// initial database must name a system database (<c>master</c>, <c>msdb</c>, <c>tempdb</c>, <c>model</c>),
/// or sit inside <see cref="OptionalDatabaseGuard"/> (which sets it only after its <c>master</c> read said
/// yes), or pass its own parameter through (its callers are then judged), or be a NAMED exemption below with
/// its reason. Anything else is red.
///
/// <para><b>How.</b> <see cref="OptionalDatabaseOpenAnalyzer"/> reads the compiled product assembly of the
/// profile under test: the sinks, the abstract values and what it cannot see are stated at its declaration.
/// It pins ZERO unexplained sites and no count, because an IL count differs by build configuration. The
/// specimen controls at the bottom prove each direction it claims on code compiled into this assembly.</para>
///
/// <para><b>Scope A (Adrian, 2026-09-30, ruling 2026-09-30-0300).</b> This lane guards the initial
/// databases SQLTriage CHOOSES: config <c>defaultDatabase</c>/<c>requiresDatabase</c>, the old HasSqlWatch
/// default, <c>CurrentServer.Database</c>, the SQLWATCH discovery probe. A database the USER picked (from a
/// live <c>sys.databases</c> list, a typed name, a scheduled task's saved database) is a named exemption
/// below, never silently outside the set, and is a queued follow-up lane.</para>
///
/// <para><b>TRIPWIRES, named as such</b> (a CHARACTER scan cannot be the guarantee: formatting alone defeats
/// it, measured 2026-09-11). <see cref="No_string_literal_names_an_optional_database_as_a_connection_key"/> and
/// <see cref="A_connection_string_repointed_by_text_is_a_named_exemption"/> scan <c>ldstr</c> operands. A
/// connection STRING built or passed elsewhere and opened here (<c>AgentMailChainProbe</c>,
/// <c>ServerConfigScriptService</c> take one as a parameter) is judged only where it was built.</para>
/// </summary>
// Walks the product IL (on SessionSafetyAnalyzer's decoder) for every call that sets a connection's
// INITIAL DATABASE (lane dashboards-sqlwatch-absent-db, I3): builder InitialCatalog and indexer, the
// record and factory builders, ChangeDatabase, and every pass-through derived from them. Every assertion
// is a presence or an emptiness: the root sinks resolve, the guard, system and pass-through sites are
// present, the unexplained-site list and the stale-exemption list are empty, the fixpoint converged,
// and each specimen is or is not flagged. Site counts are printed, never asserted. Not under Gated\.
[PinsNoProductNumber("pins no number: asserts that the root sinks resolve, that guard, system and pass-through sites are "
    + "present, that the unexplained-site and stale-exemption lists are empty, that the fixpoint converged, "
    + "plus specimen presence checks. Counts are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public sealed class OptionalDatabaseOpenCensusTests
{
    private readonly ITestOutputHelper _out;

    public OptionalDatabaseOpenCensusTests(ITestOutputHelper output) => _out = output;

    private static Assembly Product => typeof(ServerConnection).Assembly;

    /// <summary>
    /// The named exemptions: authored method (root type full name + method) and why its initial database is
    /// allowed to be something other than a system literal. Every one is a database the user or a finding chose, or one a
    /// live sys.databases sweep lists, never a name SQLTriage configures (scope A; the follow-up lane owns them), or a
    /// measured non-login path. An entry whose type is compiled in this
    /// profile but no longer has such a site is STALE and fails <see cref="Every_exemption_still_names_a_real_site"/>.
    /// </summary>
    internal static readonly Dictionary<string, string> Exemptions = new(StringComparer.Ordinal)
    {
        // Every entry below was MEASURED as a site by this census (lane-check lc-2, 2026-09-30) and every one is a
        // database the user or a finding chose, or one a live sys.databases sweep lists (AccessSurfaceCollector,
        // BlockingForensicsService), never one SQLTriage configures (brief C3, scope A). Queued follow-up lane. For that
        // lane: the BlockingForensicsService list (:194-195) filters ONLINE + Query Store, not HAS_DBACCESS.
        ["SQLTriage.Components.Shared.PanelEditorModal.TestQuery"] =
            "User-chosen: the panel editor's Test Query runs in the database the operator picked in the editor.",
        ["SQLTriage.Components.Shared.PanelEditorModal.DetectColumns"] =
            "User-chosen: the panel editor's column detection runs in the database the operator picked.",
        ["SQLTriage.Components.Shared.QueryPlanModal.ExecuteSingleIndex"] =
            "User-chosen: DatabaseName is the database of the plan row the operator acted on, else master (QueryPlanModal.razor:495).",
        ["SQLTriage.Data.Services.AccessSurfaceCollector.SweepOneDatabaseAsync"] =
            "A user database from this login's own live sys.databases read, one per sweep (AccessSurfaceCollector.cs:220).",
        ["SQLTriage.Data.Services.BlockingForensicsService.GetQueryStoreLockWaitsAsync"] =
            "A user database from a live list, iterated for Query Store lock waits (BlockingForensicsService.cs:225).",
        ["SQLTriage.Data.Services.ChangedObjectsService.CollectDatabaseInventoryAsync"] =
            "A user database from a list already filtered by HAS_DBACCESS (ChangedObjectsService.cs:147-158, :376).",
        ["SQLTriage.Data.Services.ConsolidationAnalysisService.GatherWorkloadTelemetryAsync"] =
            "ChangeDatabase to a user database from a live list, on an already-open connection (ConsolidationAnalysisService.cs:194). "
            + "ChangeDatabase is not a login; whether it writes 18456 is measured live by OptionalDatabaseLiveTests (brief C14).",
        ["SQLTriage.Data.Services.GuardedCapture.SqlProfilingServer.SwitchToAsync"] =
            "ChangeDatabase on the already-open profiling session to a database named by the DBA's saved change plan, only after "
            + "OptionalDatabaseGuard.Shared.CheckAsync says Available (ProfilingServer.cs SwitchToAsync, the one switch for ListColumnsAsync and MeasureAsync; one session so the pass's own CPU is "
            + "measured). ChangeDatabase is not a login (precedent ConsolidationAnalysisService, OptionalDatabaseLiveTests). Lane change-plan-4 landing fix.",
        ["SQLTriage.Data.Services.HintOverrideScriptService.GenerateAsync"] =
            "User-chosen: the database the operator typed into the FAST n script builder on the Query Store page (HintOverrideScriptPanel).",
        ["SQLTriage.Data.Services.IndexAnalysisService.ScanOneDatabaseAsync"] =
            "A user database chosen on the Index Analysis page, through the WithDatabase pass-through (IndexAnalysisService.cs:1141, :1159).",
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateIndexMaintenanceScriptAsync"] =
            "A user database chosen for an index maintenance script (MaintenanceScriptService.cs:134).",
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateStatisticsUpdateScriptAsync"] =
            "A user database chosen for a statistics update script (MaintenanceScriptService.cs:273).",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteBackupDatabaseNowAsync"] =
            "The remediation step's database (spec.Database, a SqlSafeIdentifier from the finding), through ResolveConnectionString (DbatoolsRemediationExecutor.cs:2648).",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.PreviewBackupDatabaseNowAsync"] =
            "The remediation step's database (spec.Database), through ResolveConnectionString.",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteCheckDbNowAsync"] =
            "The remediation step's database (spec.Database), through ResolveConnectionString.",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.PreviewCheckDbNowAsync"] =
            "The remediation step's database (spec.Database), through ResolveConnectionString.",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteCreateIndexAsync"] =
            "The remediation step's database (spec.Database), through ResolveConnectionString.",
        ["SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.PreviewCreateIndexAsync"] =
            "The remediation step's database (spec.Database), through ResolveConnectionString.",
        ["SQLTriage.Data.Services.ScheduledTaskEngine.ExecuteOnServerAsync"] =
            "The database the operator saved on a scheduled task (task.Database, ScheduledTaskEngine.cs:1080), run on a timer; the follow-up lane owns the timer case.",
        ["SQLTriage.Pages.QueryExecutor.ExecuteQuery"] =
            "User-typed database on the ad-hoc Query Executor page (Pages/QueryExecutor.razor:132).",
    };

    /// <summary>Tripwire exemptions: a method that re-points a connection string at a database by TEXT.</summary>
    internal static readonly Dictionary<string, string> ReplaceExemptions = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.MaintenanceScriptService.GenerateIndexMaintenanceScriptAsync"] =
            "String.Replace of Database=master with the user's maintenance database (MaintenanceScriptService.cs:130). Its result is "
            + "unused today (the connection is built from the InitialCatalog builder two lines on, which is the exempt IL site).",
    };

    private static bool NeedsJustifying(OptionalDatabaseOpenAnalyzer.Site s) =>
        !s.Guarded && (s.Database == K.Literal || s.Database == K.Unknown);

    // An exemption forgives only a site whose database is NOT a literal. A literal optional-database name is always
    // SQLTriage's own choice (scope A), so it is never exempt, even inside an exempt method: before this, adding
    // CreateConnection("PerformanceMonitor") inside ScheduledTaskEngine.ExecuteOnServerAsync stayed green
    // (gate finding G-1, 2026-09-30; its mutation is in the lane's gate-mutations.json).
    private static bool IsExempt(OptionalDatabaseOpenAnalyzer.Site s) =>
        s.Database != K.Literal && Exemptions.ContainsKey(s.Method);

    private OptionalDatabaseOpenAnalyzer.Report Run()
    {
        var report = OptionalDatabaseOpenAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(Product));
        _out.WriteLine($"methods with IL {report.MethodsWithIl}, passes {report.Passes}, converged {report.Converged}");
        foreach (var sink in report.Sinks.OrderBy(s => s.Name, StringComparer.Ordinal))
            _out.WriteLine((sink.Derived ? "DERIVED SINK " : "ROOT SINK ") + sink.Name + " db-param=" + sink.DbParameter);
        foreach (var site in report.Sites.OrderBy(s => s.Method, StringComparer.Ordinal).ThenBy(s => s.Offset))
            _out.WriteLine("SITE " + site + (NeedsJustifying(site)
                ? (IsExempt(site) ? "  [EXEMPT]" : "  [OFFENDER]") : ""));
        return report;
    }

    [Fact]
    public void Every_initial_database_is_a_system_name_the_guard_a_pass_through_or_a_named_exemption()
    {
        var report = Run();
        Assert.True(report.Converged, $"the derived-sink fixpoint did not converge in {report.Passes} passes");

        var offenders = report.Sites.Where(NeedsJustifying).Where(s => !IsExempt(s)).ToList();
        Assert.True(offenders.Count == 0,
            "These calls set a connection's INITIAL DATABASE to something that is not a system database, outside "
            + "OptionalDatabaseGuard, with no named exemption. On an instance that does not have that database, or "
            + "for a login that cannot open it, each open is a login failure (18456 state 38) in the client's error "
            + "log. WHAT TO DO: open it through SqlServerConnectionFactory.OpenForDatabaseAsync or "
            + "OptionalDatabaseGuard.Shared.OpenAsync (the guard asks master first), or pass a system database. "
            + "Add an exemption ONLY for a database the user chose, with the reason:\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void The_census_sees_its_sinks_the_guard_and_the_system_sites()
    {
        var report = Run();
        var roots = OptionalDatabaseOpenAnalyzer.RootSinks().Select(s => s.Name).ToList();
        Assert.Contains("ServerConnection.GetConnectionString(String, String)", roots);
        Assert.Contains("SqlServerConnectionFactory.CreateConnection(String)", roots);

        // A census that sees nothing reports nothing: each kind it claims must be present in the product.
        Assert.Contains(report.Sites, s => s.Guarded && s.Sink.EndsWith(".set_InitialCatalog", StringComparison.Ordinal));
        Assert.Contains(report.Sites, s => s.Database == K.System && s.Sink.StartsWith("ServerConnection.GetConnectionString", StringComparison.Ordinal));
        Assert.Contains(report.Sites, s => s.Database == K.System && s.Sink.StartsWith("SqlServerConnectionFactory.CreateConnection", StringComparison.Ordinal));
        Assert.Contains(report.Sites, s => s.Database == K.Param && s.Method == "SQLTriage.Data.Models.ServerConnection.GetConnectionString");
        Assert.Contains(report.Sites, s => s.Sink.Contains("ChangeDatabase", StringComparison.Ordinal));
    }

    [Fact]
    public void The_SQLWATCH_discovery_probe_and_the_panel_opener_name_no_optional_database_themselves()
    {
        var report = Run();
        var qe = report.Sites.Where(s => s.Method.StartsWith("SQLTriage.Data.QueryExecutor.", StringComparison.Ordinal)).ToList();
        Assert.All(qe, s => Assert.Equal(K.System, s.Database));
        Assert.Contains(qe, s => s.Method == "SQLTriage.Data.QueryExecutor.GetSqlWatchInstanceNamesAsync");
        Assert.DoesNotContain(report.Sites, s => s.Text != null && s.Text.Equals("SQLWATCH", StringComparison.OrdinalIgnoreCase) && !s.Guarded);
    }

    [Fact]
    public void Every_exemption_still_names_a_real_site()
    {
        var report = Run();
        var needing = report.Sites.Where(NeedsJustifying).Select(s => s.Method).ToHashSet(StringComparer.Ordinal);
        var stale = new List<string>();
        foreach (var key in Exemptions.Keys)
        {
            var typeName = key.Substring(0, key.LastIndexOf('.'));
            if (Product.GetType(typeName) == null) { _out.WriteLine("NOT IN THIS PROFILE " + key); continue; }
            if (!needing.Contains(key)) stale.Add(key);
        }
        Assert.True(stale.Count == 0,
            "These exemptions forgive a site that is no longer there (fixed, renamed or moved). Delete or re-point "
            + "them: an exemption that forgives nothing will forgive the next thing that lands under its name:\n  "
            + string.Join("\n  ", stale));
    }

    /// <summary>TRIPWIRE (a character scan over string literals, not the guarantee).</summary>
    [Fact]
    public void No_string_literal_names_an_optional_database_as_a_connection_key()
    {
        var hits = OptionalDatabaseOpenAnalyzer.LiteralCatalogs(SessionSafetyAnalyzer.TypesOf(Product));
        foreach (var h in hits) _out.WriteLine("LITERAL " + h.Method + " : " + h.Literal);
        Assert.True(hits.Count == 0,
            "A string literal names a non-system database as Database= or Initial Catalog=. A connection built from "
            + "it opens that database at login with no check: " + string.Join("; ", hits.Select(h => h.Method)));
    }

    /// <summary>TRIPWIRE (a character scan near String.Replace, not the guarantee).</summary>
    [Fact]
    public void A_connection_string_repointed_by_text_is_a_named_exemption()
    {
        var hits = OptionalDatabaseOpenAnalyzer.CatalogReplaces(SessionSafetyAnalyzer.TypesOf(Product));
        foreach (var h in hits) _out.WriteLine("REPLACE " + h.Method + " : " + h.Literal);
        var unexplained = hits.Where(h => !ReplaceExemptions.ContainsKey(h.Method)).ToList();
        Assert.True(unexplained.Count == 0,
            "These re-point a connection string at a database by text, which the IL census cannot follow: "
            + string.Join("; ", unexplained.Select(h => h.Method)));
        foreach (var key in ReplaceExemptions.Keys)
        {
            var typeName = key.Substring(0, key.LastIndexOf('.'));
            if (Product.GetType(typeName) == null) continue;
            Assert.True(hits.Any(h => h.Method == key), "stale Replace exemption: " + key);
        }
    }

    // ── Specimen controls: the analyser's claims, measured on code compiled into this assembly ───────

    private static OptionalDatabaseOpenAnalyzer.Report Specimens()
    {
        var all = new List<Type>();
        void Add(Type t)
        {
            all.Add(t);
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Add(n);
        }
        Add(typeof(Specimen));
        return OptionalDatabaseOpenAnalyzer.Analyze(all);
    }

    [Fact]
    public void Specimens_that_name_an_optional_database_are_flagged()
    {
        var report = Specimens();
        foreach (var s in report.Sites) _out.WriteLine("SPECIMEN " + s);
        foreach (var name in new[]
        {
            nameof(Specimen.Offender_factory_literal),
            nameof(Specimen.Offender_record_literal),
            nameof(Specimen.Offender_builder_initial_catalog),
            nameof(Specimen.Offender_builder_indexer),
            nameof(Specimen.Offender_ternary_default),
            nameof(Specimen.Offender_through_a_pass_through_helper),
            nameof(Specimen.Offender_change_database_variable),
            nameof(Specimen.Offender_field_value),
            nameof(Specimen.Offender_async_hoisted),
        })
            Assert.True(report.Sites.Any(s => s.Method.EndsWith("." + name, StringComparison.Ordinal) && NeedsJustifying(s)),
                $"specimen {name} names a non-system initial database and the census must flag it. WHAT TO CHECK: "
                + "the sink matching and the abstract values in OptionalDatabaseOpenAnalyzer.");
    }

    [Fact]
    public void Specimens_that_are_safe_are_seen_and_passed()
    {
        var report = Specimens();
        foreach (var name in new[]
        {
            nameof(Specimen.Clean_factory_master),
            nameof(Specimen.Clean_record_msdb),
            nameof(Specimen.Clean_change_database_master),
            nameof(Specimen.Clean_indexer_data_source),
            nameof(Specimen.Clean_through_the_guard),
            nameof(Specimen.Clean_pass_through_helper),
            nameof(Specimen.Clean_helper_called_with_master),
        })
            Assert.False(report.Sites.Any(s => s.Method.EndsWith("." + name, StringComparison.Ordinal) && NeedsJustifying(s)),
                $"specimen {name} names only system databases (or goes through the guard) and must not be flagged.");

        // Seen, not merely absent: the system sites are REPORTED as system.
        Assert.Contains(report.Sites, s => s.Method.EndsWith("." + nameof(Specimen.Clean_factory_master), StringComparison.Ordinal) && s.Database == K.System);
        Assert.Contains(report.Sites, s => s.Method.EndsWith("." + nameof(Specimen.Clean_pass_through_helper), StringComparison.Ordinal) && s.Database == K.Param);
        Assert.Contains(report.Sinks, s => s.Derived && s.Method.Name == nameof(Specimen.Clean_pass_through_helper));
        // The guard route is not a site at all.
        Assert.DoesNotContain(report.Sites, s => s.Method.EndsWith("." + nameof(Specimen.Clean_through_the_guard), StringComparison.Ordinal));
    }

    /// <summary>Compiled, never run. Each method is one shape the analyser claims to classify.</summary>
    private static class Specimen
    {
        private static string _field = "SQLWATCH";

        public static IDbConnection Offender_factory_literal(SqlServerConnectionFactory f) => f.CreateConnection("SQLWATCH");
        public static string Offender_record_literal(ServerConnection c, string server) => c.GetConnectionString(server, "PerformanceMonitor");
        public static string Offender_builder_initial_catalog(string cs) => new SqlConnectionStringBuilder(cs) { InitialCatalog = "SQLWATCH" }.ConnectionString;
        public static string Offender_builder_indexer(string cs)
        {
            var b = new SqlConnectionStringBuilder(cs);
            b["Database"] = "distribution";
            return b.ConnectionString;
        }
        public static string Offender_ternary_default(ServerConnection c, string server, bool has) =>
            c.GetConnectionString(server, has ? "SQLWATCH" : "master");
        public static string Offender_through_a_pass_through_helper(ServerConnection c, string server) =>
            Clean_pass_through_helper(c, server, "SQLWATCH");
        public static void Offender_change_database_variable(SqlConnection c, System.Data.DataTable t) =>
            c.ChangeDatabase((string)t.Rows[0][0]);
        public static IDbConnection Offender_field_value(SqlServerConnectionFactory f) => f.CreateConnection(_field);
        public static async Task<string> Offender_async_hoisted(ServerConnection c, string server, string db)
        {
            await Task.Yield();
            return c.GetConnectionString(server, db);
        }

        public static IDbConnection Clean_factory_master(SqlServerConnectionFactory f) => f.CreateConnection("master");
        public static string Clean_record_msdb(ServerConnection c, string server) => c.GetConnectionString(server, "msdb");
        public static void Clean_change_database_master(SqlConnection c) => c.ChangeDatabase("master");
        public static string Clean_indexer_data_source(string cs)
        {
            var b = new SqlConnectionStringBuilder(cs);
            b["Data Source"] = "elsewhere";
            return b.ConnectionString;
        }
        public static Task<SqlConnection> Clean_through_the_guard(string cs) => OptionalDatabaseGuard.Shared.OpenAsync(cs, "SQLWATCH");
        public static string Clean_pass_through_helper(ServerConnection c, string server, string database) =>
            c.GetConnectionString(server, string.IsNullOrWhiteSpace(database) ? "master" : database);
        public static string Clean_helper_called_with_master(ServerConnection c, string server) =>
            Clean_pass_through_helper(c, server, "master");
    }
}
