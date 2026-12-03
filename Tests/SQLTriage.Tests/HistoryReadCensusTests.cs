/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-H2 census (lane bundle-history-stores-honest, critic C7, widened in wave7-queue-fixes; K13 of lane
/// antigravity-waves-1-7-land). INVARIANT: every public read of a persisted HISTORY store returns
/// <c>HistoryRead&lt;T&gt;</c> (or a Task of one), or is in <see cref="Exempt"/> with a true reason. STRUCTURE: the
/// product assembly's IL through <see cref="U3IlGraph"/>. A store type is any type that calls an OPENER
/// (<see cref="IsOpener"/>): <c>SqliteCipherHelper.OpenEncrypted</c>/<c>OpenEncryptedAsync</c>, any product method
/// that RETURNS a <c>SqliteConnection</c> (so <c>liveQueriesCacheStore.CreateExternalConnection</c> and each store's
/// private Open helper count, W7-08), and <c>new SqliteConnection(...)</c>. A read is a public non-void, non-Task
/// method of a store type that reaches an opener, directly or through methods of the same type.
///
/// <para><b>Staleness (W7-10).</b> An <see cref="ExcludedTypes"/> entry must still call an opener. An
/// <see cref="Exempt"/> key must still be found; it is skipped only when its type is absent from this assembly AND,
/// on the community leg, THE ONE RULE (<c>SQLTriage.Tests.Build.CommunityCompiledOut</c>) proves the community build
/// compiles that method out (round A3-6, ruling A36C-3: this census keeps no list of such types). So a renamed type
/// or method goes red instead of leaving its row behind, on every profile.</para>
///
/// <para><b>What it does not cover.</b> JSON files read with JsonSerializer are CONFIG stores (brief R15): their
/// damaged-read rule is ConfigFileHelper's refusal and IsStoreDamaged, not this census. A read that reaches the
/// store only through ANOTHER type's method that does not return a connection is not followed.</para>
/// </summary>
[PinsNoProductNumber("pins no number: dynamically discovers every OpenEncrypted store type in the product assembly "
    + "and asserts every reaching non-void/non-Task public method returns HistoryRead or has a live Exempt entry, "
    + "with both Exempt and ExcludedTypes checked against staleness. Nothing frozen, nothing to invalidate.")]
public sealed class HistoryReadCensusTests
{
    private readonly ITestOutputHelper _out;
    public HistoryReadCensusTests(ITestOutputHelper output) => _out = output;

    private const string WriterBoolOrCountReason =
        "a writer returning a write status or affected-row count, not a history read";
    private const string ThrowOnErrorReason =
        "no catch on read: storage or key failures propagate directly to the caller";

    /// <summary>Non-history-store callers of OpenEncrypted/OpenEncryptedAsync discovered in the product assembly,
    /// each excluded with an explicit boundary reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ExcludedTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.SqliteCipherHelper"] = "the encrypted SQLite opener and key/migration helper itself",
        ["SQLTriage.Data.liveQueriesConnectionFactory"] = "generic encrypted connection factory, not a history store",
        // W7-14: a scope boundary, stated as one. SeatRegister has reads that fold a failure (IsKnownNameOfSeatedInstance
        // returns false from its catch); they are licensing's own fail-closed rules.
        ["SQLTriage.Data.Services.Licensing.SeatRegister"] =
            "restricted area: licensing reads keep their own fail-closed rules; not converted by this lane",
        // W7-13: the OpenEncrypted calls are in RunMaintenance (store maintenance), not a backup or restore.
        ["SQLTriage.Pages.Settings"] =
            "the Settings page's store maintenance action (RunMaintenance opens each store to checkpoint and compact it); "
            + "it shows its own result per store and returns no history",
        // W7-09: what is true of the cache. GetLastRawSampleAsync's catch returns null on ANY read failure, and
        // GetDataTableAsync turns an entry it cannot decrypt into a miss.
        ["SQLTriage.Data.Caching.liveQueriesCacheStore"] =
            "a cache, not a history: by design a failed read is reported as a miss or as not-yet-measured "
            + "(GetLastRawSampleAsync returns null from its catch; GetDataTableAsync treats an undecryptable entry as a miss), "
            + "the caller reads the server again, and the alert rate skips one cycle",
        ["SQLTriage.Data.Services.CheckSearchService"] =
            "an in-memory index (Data Source=:memory:) rebuilt from the check catalogue; nothing is persisted, so there is "
            + "no stored history a failed read could misreport",
        ["SQLTriage.App"] =
            "the desktop host: OnExit checkpoints the cache store's WAL through CreateExternalConnection; it reads no history",
    };

    /// <summary>Methods on store types that reach the opener and do not return HistoryRead, each with its reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.GovernanceHistoryService.RecordGovernanceScore"] = "a writer: returns the new row id, 0 on failure",
        ["SQLTriage.Data.Services.GovernanceHistoryService.RecordBaseline"] = "a writer: returns the new baseline id, 0 on failure",
        ["SQLTriage.Data.Services.GovernanceHistoryService.VerifyIntegrityChain"] =
            "honest through IntegrityBroken = null and IntegrityHeadUnverifiable when the verification could not complete",
        ["SQLTriage.Data.Services.GovernanceHistoryService.LookupActiveBaseline"] =
            "returns BaselineLookup, whose State tells Found, None and CouldNotRead apart (with StoreRefused)",
        ["SQLTriage.Data.Services.GovernanceHistoryService.FreezeFirstBaselineIfNone"] =
            "returns FirstBaselineFreeze, which has its own CouldNotRead and never freezes on a failed read",
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.ComputeDeltaDatabases"] = CodeHotspotsDeltaThrows,
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.ComputeDeltaObjects"] = CodeHotspotsDeltaThrows,
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.ComputeDeltaStatements"] = CodeHotspotsDeltaThrows,
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.ComputeDeltaLeftOut"] = CodeHotspotsDeltaThrows,
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.CaptureSnapshotAsync"] =
            "a writer: returns the rows kept (0 when the DMV returned nothing or the spacing guard skipped the write); a failed "
            + "SQL read or store write throws to its caller (the capture loop logs it and the cycle continues)",
        ["SQLTriage.Data.Services.AlertHistoryService.UpsertAlert"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.AlertHistoryService.GetOpenEpisodes"] =
            "throws on read failure so AlertEvaluationService.RehydrateOpenEpisodes logs and fails toward sending",
        ["SQLTriage.Data.Services.AlertHistoryService.AcknowledgeById"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.AlertHistoryService.AcknowledgeAll"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.AlertHistoryService.AutoAcknowledge"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.BlockingHistoryService.GetEventsWithStatusAsync"] =
            "returns explicit (Events, ReadFailed) tuple used by existing live-sessions-timeline-lanes callers",
        ["SQLTriage.Data.Services.BlockingHistoryService.RecordDeadlockAsync"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.Capacity.ConsolidationHistoryStore.PurgeOlderThan"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.ChangeItemService.LogChange"] = "a writer creating and returning a new ChangeItem",
        ["SQLTriage.Data.Services.ChangeItemService.EvaluateFollowUpsAsync"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.ChangeItemService.HandToVendor"] = "a writer: returns its StoreWriteOutcome (K7a, stage A2 wave 1), not a history read",
        ["SQLTriage.Data.Services.AcceptedFindingsService.Accept"] = "a writer: returns its StoreWriteOutcome (K7a, stage A2 wave 1), not a history read",
        ["SQLTriage.Data.Services.AcceptedFindingsService.Revoke"] = "a writer: returns its StoreWriteOutcome (NothingToWrite when no row matched; K7a, stage A2 wave 1), not a history read",
        ["SQLTriage.Data.Services.ChangedObjectsService.ScanServerAsync"] =
            "a writer/scanner returning ChangedObjectsScanOutcome after persisting snapshot state",
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.MarkApplied"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.GetPlan"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.GetPlans"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.GetCaptures"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.GetCapture"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.GetDue"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.TryClaim"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.Fail"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore.FailStale"] = ThrowOnErrorReason,
        ["SQLTriage.Data.Services.MissingIndexHistoryStore.GetEntriesAsync"] =
            "returns null on read failure, distinct from an empty list, so callers merge and write nothing",
        ["SQLTriage.Data.Services.MissingIndexHistoryStore.SaveAsync"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.MissingIndexHistoryStore.PurgeOlderThan"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.PerformanceBaselineService.LearnBaselineAsync"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.PerformanceBaselineService.LearnAllBaselinesAsync"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.PerformanceBaselineService.DetectAnomaliesAsync"] =
            "returns AnomalyRead whose ReadFailed flag propagates store failures without masking empty points",
        ["SQLTriage.Data.Services.ScheduledTaskHistoryService.InsertExecution"] = WriterBoolOrCountReason,
        ["SQLTriage.Data.Services.ServerConfigBaselineService.CaptureBaselineAsync"] = WriterBoolOrCountReason,
        // Found once IsOpener follows CreateExternalConnection (K13, W7-08).
        ["SQLTriage.Data.Services.BenchmarkService.RunBenchmarkAsync"] =
            "runs a live benchmark on the server and then STORES the run (a writer); its BenchmarkResult carries Success "
            + "and ErrorMessage for the run itself, and it returns no stored history",
    };

    private const string CodeHotspotsDeltaThrows =
        "no catch: a failed read throws to the page's catch, which shows it (CodeHotspots.razor \"Live query failed\", gate F10)";

    /// <summary>An OPENER of a SQLite store (K13, W7-08): the two encrypted openers, <c>new SqliteConnection(...)</c>,
    /// and any PRODUCT method whose return type is a <c>SqliteConnection</c> or a Task of one.</summary>
    internal static bool IsOpener(MethodBase m)
    {
        if (m.DeclaringType == typeof(SqliteCipherHelper) && (m.Name == "OpenEncrypted" || m.Name == "OpenEncryptedAsync"))
            return true;
        if (m is ConstructorInfo && m.DeclaringType == typeof(Microsoft.Data.Sqlite.SqliteConnection))
            return true;
        if (m is MethodInfo mi && mi.Module.Assembly == typeof(SqliteCipherHelper).Assembly)
        {
            var t = mi.ReturnType;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)) t = t.GetGenericArguments()[0];
            return t == typeof(Microsoft.Data.Sqlite.SqliteConnection);
        }
        return false;
    }

    /// <summary>The <see cref="Exempt"/> keys that no longer match (W7-10): a key whose type is present and whose
    /// method the enumerator does not find, and a key whose type is ABSENT and that <paramref name="compiledOutHere"/>
    /// does not excuse. The census passes THE ONE RULE on the community leg and nothing on any other (round A3-6).
    /// Pure, so <see cref="A_renamed_exempt_key_is_stale_and_only_a_named_profile_scoped_type_is_skipped"/> drives it.</summary>
    internal static List<string> StaleExemptKeys(
        IEnumerable<string> exemptKeys,
        ISet<string> typesInAssembly,
        ISet<string> foundReads,
        Func<string, bool> compiledOutHere)
    {
        var stale = new List<string>();
        foreach (var k in exemptKeys)
        {
            var lastDot = k.LastIndexOf('.');
            var declaring = lastDot > 0 ? k[..lastDot] : "";
            if (typesInAssembly.Contains(declaring))
            {
                if (!foundReads.Contains(k)) stale.Add(k + " (its type is here; the enumerator finds no such read)");
            }
            else if (!compiledOutHere(k))
            {
                stale.Add(k + " (its type is not in this assembly, and this build's profile is not what removes it: renamed or removed)");
            }
        }
        return stale;
    }

    private static bool ReachesStore(U3IlGraph g, MethodBase start, Type owner)
    {
        var seen = new HashSet<MethodBase>();
        var todo = new Stack<MethodBase>();
        todo.Push(start);
        while (todo.Count > 0)
        {
            var m = todo.Pop();
            if (!seen.Add(m)) continue;
            foreach (var c in g.BodyCalls(m))
            {
                if (IsOpener(c.Callee)) return true;
                if (c.Callee.DeclaringType != null && U3IlGraph.Root(c.Callee.DeclaringType) == owner) todo.Push(c.Callee);
            }
        }
        return false;
    }

    private static bool ReturnsHistoryRead(MethodInfo m)
    {
        var open = typeof(GovernanceHistoryService).Assembly.GetType("SQLTriage.Data.Services.HistoryRead`1");
        if (open == null) return false;   // the base build: no such type
        var t = m.ReturnType;
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)) t = t.GetGenericArguments()[0];
        return t.IsGenericType && t.GetGenericTypeDefinition() == open;
    }

    [Fact]
    public void Every_history_read_returns_HistoryRead_or_is_exempt_with_a_reason()
    {
        var g = U3IlGraph.Product();
        var openerTypes = g.CallersOf(IsOpener)
            .Where(x => x.Owner.DeclaringType != null)
            .Select(x => U3IlGraph.Root(x.Owner.DeclaringType!))
            .Distinct()
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        var openerTypeNames = openerTypes.Select(t => t.FullName!).ToHashSet(StringComparer.Ordinal);
        var staleExcluded = ExcludedTypes.Keys.Where(k => !openerTypeNames.Contains(k)).ToList();
        Assert.True(staleExcluded.Count == 0, "excluded types no longer calling an opener: " + string.Join(", ", staleExcluded));
        // Liveness of the widened opener (K13, W7-08): the cache store's connection hand-out is an opener, so a type
        // that reaches the store ONLY through it (BenchmarkService, CacheMetricsService) is now a store type.
        var handOut = typeof(SQLTriage.Data.Caching.liveQueriesCacheStore).GetMethod("CreateExternalConnection");
        Assert.NotNull(handOut);
        Assert.True(IsOpener(handOut!), "CreateExternalConnection returns a SqliteConnection and must count as an opener");
        Assert.True(IsOpener(typeof(Microsoft.Data.Sqlite.SqliteConnection).GetConstructor(new[] { typeof(string) })!),
            "new SqliteConnection(string) must count as an opener");
        Assert.All(ExcludedTypes.Values, r => Assert.False(string.IsNullOrWhiteSpace(r)));

        var storeTypes = openerTypes.Where(t => !ExcludedTypes.ContainsKey(t.FullName!)).ToList();

        var reads = new List<MethodInfo>();
        foreach (var t in storeTypes)
            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (m.ReturnType != typeof(void) && m.ReturnType != typeof(Task) && !m.IsSpecialName && ReachesStore(g, m, t))
                    reads.Add(m);

        var names = reads.Select(U3IlGraph.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var m in reads.OrderBy(U3IlGraph.Name, StringComparer.Ordinal))
            _out.WriteLine($"{U3IlGraph.Name(m)} -> {m.ReturnType.Name}{(Exempt.ContainsKey(U3IlGraph.Name(m)) ? " (exempt)" : "")}");

        // Liveness: the walk reaches the store through state machines, private helpers, and newly added stores.
        Assert.Contains("SQLTriage.Data.Services.GovernanceHistoryService.GetTrend", names);
        Assert.Contains("SQLTriage.Data.Services.GovernanceHistoryService.GetLatestHealthScoreAsync", names);
        Assert.Contains("SQLTriage.Data.Services.GovernanceHistoryService.ComputeTransitions", names);
        Assert.Contains("SQLTriage.Data.Services.HistoricalPerformanceService.GetKnownWaitTypes", names);
        Assert.Contains("SQLTriage.Data.Services.PerformanceBaselineService.GetBaseline", names);
        Assert.Contains("SQLTriage.Data.Services.WaitStatsHistoryService.GetWindowTotals", names);
        Assert.Contains("SQLTriage.Data.Services.UptimeTrackerService.GetUptimePercent", names);
        Assert.Contains("SQLTriage.Data.Services.Capacity.ConsolidationHistoryStore.GetServerSummaries", names);
        Assert.Contains("SQLTriage.Data.Services.ServerConfigBaselineService.GetBaselinesAsync", names);
        Assert.Contains("SQLTriage.Data.Services.ScheduledTaskHistoryService.GetRecentExecutions", names);
        Assert.Contains("SQLTriage.Data.Services.ChangedObjectsService.GetChangesAsync", names);
        Assert.Contains("SQLTriage.Data.Services.BlockingHistoryService.GetEventsAsync", names);
        Assert.Contains("SQLTriage.Data.Services.AlertHistoryService.GetActiveAlerts", names);

        var folding = reads.Where(m => !ReturnsHistoryRead(m) && !Exempt.ContainsKey(U3IlGraph.Name(m)))
            .Select(m => $"{U3IlGraph.Name(m)} returns {m.ReturnType}").ToList();

        // W7-10: "present" is asked of the ASSEMBLY, not of the store-type list this census built, so a renamed or
        // removed type cannot hide its rows. Round A3-6 (ruling A36C-3): a key whose type is absent is skipped ONLY
        // on the community leg and only when THE ONE RULE proves the community build compiles that method out
        // (Data\Services\ChangeVerification\**); on full and full+private an absent type's key is stale.
        var typesInAssembly = g.Types.Where(t => t.FullName != null).Select(t => t.FullName!).ToHashSet(StringComparer.Ordinal);
        var stale = StaleExemptKeys(Exempt.Keys, typesInAssembly, names,
            k => BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(k, _out));

        Assert.True(folding.Count == 0, "INV-H2: history reads that can fold a failure into an empty result: " + string.Join("; ", folding));
        Assert.True(stale.Count == 0, "exempt entries the enumerator no longer finds (stale): " + string.Join(", ", stale));
        Assert.All(Exempt.Values, r => Assert.False(string.IsNullOrWhiteSpace(r)));
    }

    /// <summary>The staleness rule itself (K13, W7-10), driven with named sets: a renamed Exempt key goes red. Since
    /// round A3-6 "profile-scoped" is an answer the caller passes in (the census passes THE ONE RULE), not a list.</summary>
    [Fact]
    public void A_renamed_exempt_key_is_stale_and_only_a_named_profile_scoped_type_is_skipped()
    {
        var types = new HashSet<string>(StringComparer.Ordinal) { "N.Store" };
        var found = new HashSet<string>(StringComparer.Ordinal) { "N.Store.Read" };
        Func<string, bool> scoped = k => k == "N.FullOnlyStore.Read";

        // Emptiness assertions only: this type is marked [PinsNoProductNumber] (ProductCountGuardCensusTests).
        Assert.Empty(StaleExemptKeys(new[] { "N.Store.Read" }, types, found, scoped));
        // The method was renamed: its type is here, the read is not found.
        Assert.NotEmpty(StaleExemptKeys(new[] { "N.Store.ReadOld" }, types, found, scoped));
        // The TYPE was renamed: absent, and not profile-scoped. This is the row the old rule skipped.
        Assert.NotEmpty(StaleExemptKeys(new[] { "N.StoreOld.Read" }, types, found, scoped));
        // Absent and excused by the caller's answer: skipped.
        Assert.Empty(StaleExemptKeys(new[] { "N.FullOnlyStore.Read" }, types, found, scoped));
        // Absent, the same type, and the answer does not excuse THIS method (renamed inside a removed type): stale.
        Assert.NotEmpty(StaleExemptKeys(new[] { "N.FullOnlyStore.ReadOld" }, types, found, scoped));
    }

    /// <summary>INV-H2 (lane bundle-code-hotspots-and-plan-viewer): CodeHotspotsCacheService keeps LatestCaptureTimes and
    /// HasDelta as internal test conveniences that fold a failed read into empty / false. No product method may call them:
    /// the page reads ReadCaptureTimes / ReadHasDelta. STRUCTURE: decoded call instructions of the product assembly.</summary>
    [Fact]
    public void No_product_method_calls_the_code_hotspots_folding_wrappers()
    {
        var g = U3IlGraph.Product();
        var callers = g.CallersOf(m => m.DeclaringType == typeof(CodeHotspotsCacheService)
                                       && (m.Name == "LatestCaptureTimes" || m.Name == "HasDelta"))
            .Select(x => $"{U3IlGraph.Name(x.Owner)} calls {x.Call.Callee.Name}")
            .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        // Liveness: the wrappers still exist (the other lane's tests and this lane's call them).
        Assert.NotNull(typeof(CodeHotspotsCacheService).GetMethod("LatestCaptureTimes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.NotNull(typeof(CodeHotspotsCacheService).GetMethod("HasDelta", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.True(callers.Count == 0,
            "product code calls a folding wrapper; call ReadCaptureTimes / ReadHasDelta and show CouldNotRead: " + string.Join("; ", callers));
    }

    [Fact]
    public void The_folding_wrappers_are_gone()
    {
        // R3 and D5: GetWeeklyAverages (no caller) and GetHourlyWaitStats (the folding wrapper) are deleted; C11: so is
        // GetActiveBaseline (its callers read LookupActiveBaseline).
        Assert.Null(typeof(GovernanceHistoryService).GetMethod("GetWeeklyAverages"));
        Assert.Null(typeof(GovernanceHistoryService).GetMethod("GetActiveBaseline"));
        Assert.Null(typeof(HistoricalPerformanceService).GetMethod("GetHourlyWaitStats"));
    }
}
