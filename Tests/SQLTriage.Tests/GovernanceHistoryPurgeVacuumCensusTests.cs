/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Data.Sqlite;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-5 (lane desktop-service-folder-hang, 2026-10-09), widened to INV-H1 (lane bundle-history-stores-honest,
/// 2026-11-15, critic C8): every DELETE-based retention purge in an ENCRYPTED STORE (a type that calls
/// <see cref="SqliteCipherHelper.OpenEncrypted"/> or <see cref="SqliteCipherHelper.OpenEncryptedAsync"/>) is followed
/// by the ONE incremental-vacuum helper, <see cref="SqliteIncrementalVacuum"/>, and no such store issues
/// <c>PRAGMA incremental_vacuum</c> itself. The helper's EFFECT is proved in <c>SqliteIncrementalVacuumTests</c> and,
/// store by store, in <c>StoreIncrementalFormatTests</c> (row P1).
///
/// <para><b>What is structure and what is a tripwire</b> (CLAUDE.md generation rule 2(b)). The STORES are enumerated
/// from the product IL (call instructions resolved to the two openers) and so are the helper calls. But a site is
/// RECOGNISED as a purge by the value of a string-literal operand (<c>ldstr</c> beginning <c>DELETE FROM</c>), and the
/// "no second copy" half matches literal operands containing <c>incremental_vacuum</c>: those two halves read
/// characters, so they are TRIPWIRES. A DELETE whose SQL text is assembled from non-literal parts, or a store that
/// reaches the opener through another type, escapes them.</para>
/// </summary>
[PinsNoProductNumber("pins no number: asserts that every DELETE site in a type that calls OpenEncrypted or "
    + "OpenEncryptedAsync calls SqliteIncrementalVacuum or is on a keyed allow-list with a reason, that named purge "
    + "sites are present, and that no such type loads its own incremental_vacuum literal (named sets and emptiness, "
    + "never a total). Nothing frozen, nothing to invalidate.")]
public sealed class GovernanceHistoryPurgeVacuumCensusTests
{
    private readonly ITestOutputHelper _out;
    public GovernanceHistoryPurgeVacuumCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();

    /// <summary>DELETE sites that are NOT retention purges, each with its reason (critic C8).</summary>
    private static readonly Dictionary<string, string> AllowList = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.GovernanceHistoryService.PurgeLegacyOffsetRows"] =
            "one-time DE-C2 cleanup of legacy '+00:00' rows, guarded by _legacy_offset_purge_marker: runs once per " +
            "install, frees a bounded set of pages that the next retention purge's vacuum then returns",

        // Lane live-timeline-drive-capture-4c (step 4c): not a purge. Both DELETE literals load inside WriteDriveSample itself.
        ["SQLTriage.Data.Services.HistoricalPerformanceService.WriteDriveSample"] =
            "replaces one server's drive baseline rows and its folder-to-volume map rows inside the write's own transaction; " +
            "the rows are written back at once, so no page is freed for long (the retention deletes are in PurgeAsync, before the helper)",

        // liveQueriesCacheStore (SQLTriage-cache.db): row replacement and cache eviction. The freed pages are returned
        // by RunMaintenanceAsync's bounded helper call (every maintenance cycle) and by ReclaimFreePagesAsync (over the
        // size cap), both through SqliteIncrementalVacuum under _globalWriteLock.
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.UpsertTimeSeriesAsync"] = Upsert,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.UpsertBarGaugeAsync"] = Upsert,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.UpsertCheckStatusAsync"] = Upsert,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.EvictOlderThanCore"] = CacheEviction,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.PurgeOlderThanCore"] = CacheEviction,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.TrimTimeSeriesAsync"] = CacheEviction,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.PruneMetricHistoryAsync"] = CacheEviction,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.ClearMetricHistoryAsync"] = CacheEviction,
        ["SQLTriage.Data.Caching.liveQueriesCacheStore.InvalidateAllCore"] = CacheEviction,

        ["SQLTriage.Data.Services.AcceptedFindingsService.Revoke"] =
            "an operator revokes one acceptance: a single-row delete, not a retention purge",
        ["SQLTriage.Data.Services.CodeHotspotsCacheService.WriteSnapshot"] =
            "INV-B1 keeps two snapshots per server in the insert's transaction; the store releases the excess over its " +
            "free-page reserve through SqliteIncrementalVacuum.Run(conn, maxPages) (INV-B3)",
        // Lane wait-history-five-minute-sums (F9): the compaction's DELETE of a bucket's 30 s rows.
        ["SQLTriage.Data.Services.WaitStatsHistoryService.CompactOld"] =
            "compaction replaces 30-second rows by 5-minute rows; the pages are returned by the purge's helper call in the " +
            "same rollup run (HistoricalPerformanceService.RunRollupAsync compacts, then PurgeAsync calls SqliteIncrementalVacuum)",
        ["SQLTriage.Data.Services.ChangedObjectsService.ReplaceBaselineAsync"] =
            "a diff delete inside the baseline replacement's transaction: the rows are written back at once, so " +
            "the pages are reused, never given the helper (critic C8)",
        // Lane missing-index-dmv-snapshots-survive-restart (D5): the per-poll retire and cap delete.
        ["SQLTriage.Data.Services.MissingIndexHistoryStore.SaveAsync"] =
            "a retire or cap delete of a few rows inside the poll's own transaction; the next polls' upserts reuse the " +
            "pages and PurgeOlderThan's vacuum returns the rest",
    };

    private const string Upsert =
        "an upsert replaces the rows it deletes in the same call, so the pages are reused, not left free";

    private const string CacheEviction =
        "cache eviction: the pages are returned later by the store's own SqliteIncrementalVacuum calls " +
        "(RunMaintenanceAsync, ReclaimFreePagesAsync) under _globalWriteLock";

    /// <summary>The encrypted stores: every product type (folded to its outermost type) with a call instruction that
    /// resolves to OpenEncrypted or OpenEncryptedAsync. SqliteCipherHelper itself is the opener, not a store.</summary>
    private static HashSet<Type> StoreTypes() =>
        G.CallersOf(m => m.DeclaringType == typeof(SqliteCipherHelper)
                         && (m.Name == nameof(SqliteCipherHelper.OpenEncrypted) || m.Name == nameof(SqliteCipherHelper.OpenEncryptedAsync)))
            .Select(x => U3IlGraph.Root(x.Owner.DeclaringType!))
            .Where(t => t != typeof(SqliteCipherHelper))
            .ToHashSet();

    private static IEnumerable<string> Literals(MethodBase m)
    {
        var il = I1ConfigStoreAnalyzer.IlOf(m);
        if (il == null || il.Length == 0) yield break;
        foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
        {
            if (ins.Op.Value != OpCodes.Ldstr.Value) continue;
            string? s;
            try { s = m.Module.ResolveString(ins.Token); } catch (ArgumentException) { s = null; }
            if (s != null) yield return s;
        }
    }

    /// <summary>Every product method (folded to its owner) with every literal it loads.</summary>
    private static List<(MethodBase Owner, string Literal)> AllLiterals()
    {
        var list = new List<(MethodBase, string)>();
        foreach (var t in G.Types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                foreach (var s in Literals(m))
                    list.Add((G.OwnerOf(m), s));
        return list;
    }

    private static bool IsHelper(MethodBase m) =>
        m.DeclaringType == typeof(SqliteIncrementalVacuum) && (m.Name == "Run" || m.Name == "RunAsync");

    [Fact]
    public void Every_governance_history_purge_calls_the_one_incremental_vacuum_helper()
    {
        // The name is kept (other censuses and notes cite it); the scope is every encrypted store since 2026-11-15.
        var lits = AllLiterals();
        var storeTypes = StoreTypes();
        _out.WriteLine("encrypted stores (call OpenEncrypted/OpenEncryptedAsync): " + string.Join(", ", storeTypes.Select(t => t.FullName).OrderBy(n => n)));
        Assert.Contains(typeof(GovernanceHistoryService), storeTypes);                       // liveness: the walk sees the openers
        Assert.Contains(typeof(SQLTriage.Data.Caching.liveQueriesCacheStore), storeTypes);  // and the async opener's callers

        var sites = lits
            .Where(x => storeTypes.Contains(U3IlGraph.Root(x.Owner.DeclaringType!)))
            .Where(x => x.Literal.TrimStart().StartsWith("DELETE FROM", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Owner).Distinct().ToList();

        var missing = new List<string>();
        foreach (var s in sites.OrderBy(U3IlGraph.Name, StringComparer.Ordinal))
        {
            var name = U3IlGraph.Name(s);
            var calls = G.BodyCalls(s).Any(c => IsHelper(c.Callee));
            _out.WriteLine($"{name}: helper={calls}{(AllowList.ContainsKey(name) ? " (allow-listed)" : "")}");
            if (!calls && !AllowList.ContainsKey(name)) missing.Add(name);
        }

        var names = sites.Select(U3IlGraph.Name).ToHashSet();
        Assert.NotEmpty(sites); // liveness: a blind walk finds nothing
        foreach (var expected in new[]
                 {
                     "SQLTriage.Data.Services.WaitStatsHistoryService.PurgeOld",
                     "SQLTriage.Data.Services.HistoricalPerformanceService.PurgeAsync",
                     "SQLTriage.Data.Services.GovernanceHistoryService.PurgeOldRecords",
                     // D3 (lane bundle-history-stores-honest): the other stores' retention purges.
                     "SQLTriage.Data.Services.AlertHistoryService.PurgeOldRecords",
                     "SQLTriage.Data.Services.BlockingHistoryService.PurgeOldRecords",
                     "SQLTriage.Data.Services.ScheduledTaskHistoryService.PurgeOldRecords",
                     "SQLTriage.Data.Services.Capacity.ConsolidationHistoryStore.PurgeOlderThan",
                     "SQLTriage.Data.Services.MissingIndexHistoryStore.PurgeOlderThan",
                     "SQLTriage.Data.Services.ServerConfigBaselineService.PurgeOldBaselines",
                     "SQLTriage.Data.Services.AcceptedFindingsService.PruneExpired",
                     "SQLTriage.Data.Services.CodeHotspotsCacheService.PruneOld",
                 })
            Assert.Contains(expected, names);
        Assert.All(AllowList.Keys, k => Assert.Contains(k, names)); // a stale allow-list entry is a defect
        Assert.True(missing.Count == 0, "purge sites that skip SqliteIncrementalVacuum: " + string.Join(", ", missing));
    }

    /// <summary>
    /// S29 (lane wait-history-five-minute-sums, gate G2): every page return on governance-history.db goes through the
    /// guarded overload <c>SqliteIncrementalVacuum.Run(SqliteConnection, string, Func&lt;string, long&gt;)</c> (invariant
    /// stated at <see cref="SqliteIncrementalVacuum"/>). The FILE is recognised by a string-literal operand
    /// (<c>ldstr "governance-history.db"</c> anywhere in the type): that half reads characters, so it is a TRIPWIRE (a type
    /// that reaches the file through a path built elsewhere escapes it). The CALLS are read from the IL (structure).
    /// </summary>
    [Fact]
    public void Every_page_return_on_governance_history_db_goes_through_the_guarded_overload()
    {
        var types = AllLiterals()
            .Where(x => x.Literal == "governance-history.db")
            .Select(x => U3IlGraph.Root(x.Owner.DeclaringType!)).ToHashSet();
        _out.WriteLine("types naming governance-history.db: " + string.Join(", ", types.Select(t => t.FullName).OrderBy(n => n)));
        foreach (var t in new[] { typeof(GovernanceHistoryService), typeof(WaitStatsHistoryService), typeof(HistoricalPerformanceService) })
            Assert.Contains(t, types);                                                    // liveness: the walk sees the openers

        var guarded = new List<string>();
        var unguarded = new List<string>();
        foreach (var (owner, call) in G.CallersOf(IsHelper))
        {
            if (!types.Contains(U3IlGraph.Root(owner.DeclaringType!))) continue;
            var ps = call.Callee.GetParameters();
            var isGuarded = ps.Length == 3 && ps[1].ParameterType == typeof(string);
            (isGuarded ? guarded : unguarded).Add(U3IlGraph.Name(owner) + " -> " + call.Callee);
        }
        foreach (var g in guarded) _out.WriteLine("guarded: " + g);
        foreach (var expected in new[]
                 {
                     "SQLTriage.Data.Services.GovernanceHistoryService.PurgeOldRecords",
                     "SQLTriage.Data.Services.WaitStatsHistoryService.PurgeOld",
                     "SQLTriage.Data.Services.HistoricalPerformanceService.PurgeAsync",
                 })
            Assert.Contains(guarded, g => g.StartsWith(expected + " ", StringComparison.Ordinal));
        Assert.True(unguarded.Count == 0, "page returns on governance-history.db outside the guarded overload: " + string.Join("; ", unguarded));
    }

    [Fact]
    public void No_governance_history_store_issues_incremental_vacuum_itself()
    {
        // Every encrypted store since 2026-11-15 (critic C8): the alert, blocking and scheduled-task history and the
        // live-queries cache gave up their own copies for the one helper (D3).
        var lits = AllLiterals();
        var storeTypes = StoreTypes();
        Assert.NotEmpty(storeTypes);
        var copies = lits
            .Where(x => storeTypes.Contains(U3IlGraph.Root(x.Owner.DeclaringType!)))
            .Where(x => x.Literal.Contains("incremental_vacuum", StringComparison.OrdinalIgnoreCase))
            .Select(x => U3IlGraph.Name(x.Owner)).Distinct()
            .Where(n => !n.StartsWith(typeof(SqliteIncrementalVacuum).FullName + ".", StringComparison.Ordinal))
            .ToList();
        Assert.True(copies.Count == 0, "second copies of PRAGMA incremental_vacuum in an encrypted store: " + string.Join(", ", copies));
    }
}
