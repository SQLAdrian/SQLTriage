/* In the name of God, the Merciful, the Compassionate */

// MissingIndexHistoryTests (lane missing-index-dmv-snapshots-survive-restart, proof row PR-A).
// One test per shape row of the brief's section 4 that the pure merge (MissingIndexHistory.Apply) or the store
// (MissingIndexHistoryStore) decides: M2-1..M2-7, M2-6c, M2-9, M2-12..M2-23 (M2-14b, M2-14c included), M2-15b, M2-17b.
// M2-6b and M2-6d are the reader's (MissingIndexSnapshotReaderTests). Every store is a scratch file under
// this class's own temp folder. Only both-edition types are named here, so the class runs on every profile.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class MissingIndexHistoryTests : IDisposable
{
    private const string Server = "SQL01";
    private const string RunA = "2026-11-20T08:00:00.000|123456789";
    private const string RunB = "2026-11-25T09:30:00.000|987654321";
    private static readonly DateTime T0 = new(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mi-history-tests-" + Guid.NewGuid().ToString("N"));

    public MissingIndexHistoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private static MissingIndexSnapshotRow Row(string table, long seeks = 10, long scans = 0, double impact = 50, double cost = 2,
        string db = "Sales", string schema = "dbo", string[]? eq = null, string[]? ineq = null, string[]? incl = null) => new()
    {
        Database = db,
        Schema = schema,
        Table = table,
        EqualityColumns = (eq ?? new[] { "CustomerId" }).ToList(),
        InequalityColumns = (ineq ?? Array.Empty<string>()).ToList(),
        IncludedColumns = (incl ?? Array.Empty<string>()).ToList(),
        UserSeeks = seeks,
        UserScans = scans,
        AvgImpact = impact,
        AvgTotalUserCost = cost,
        Score = cost * impact * (seeks + scans),
    };

    /// <summary>A read. Complete unless told otherwise; <paramref name="full"/> makes RawRowCount equal ReadTop (M2-6c).</summary>
    private static MissingIndexSnapshot Snap(string? run, DateTime now, IEnumerable<MissingIndexSnapshotRow> rows,
        bool full = false, int unresolved = 0)
    {
        var list = rows.ToList();
        const int top = 1000;
        return new MissingIndexSnapshot(run, now.AddDays(-1), 1440, now, list.Count, unresolved,
            full ? top : list.Count, top, list);
    }

    private static MissingIndexHistoryEntry Stored(MissingIndexSnapshotRow row, string run, DateTime first, DateTime last,
        int polls = 3, int starts = 1, long priorSeeks = 0, long priorScans = 0) => new()
    {
        Key = MissingIndexKey.Of(Server, row),
        FirstSeenUtc = first,
        LastSeenUtc = last,
        Polls = polls,
        StartsSeen = starts,
        CurStartRaw = run,
        CurSeeks = row.UserSeeks,
        CurScans = row.UserScans,
        PriorSeeks = priorSeeks,
        PriorScans = priorScans,
        AvgImpact = row.AvgImpact,
        AvgTotalUserCost = row.AvgTotalUserCost,
        LastScore = row.Score,
    };

    private MissingIndexHistoryStore NewStore(string? name = null) =>
        new(NullLogger<MissingIndexHistoryStore>.Instance, Path.Combine(_dir, name ?? "missing-index-history.db"));

    // ── the merge ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void M2_1_a_new_key_is_inserted_with_one_poll_one_start_and_no_prior()
    {
        var m = MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, T0, new[] { Row("Orders", 12, 3) }));

        Assert.Empty(m.Deletes);
        var e = Assert.Single(m.Upserts);
        Assert.Equal(MissingIndexKey.Of(Server, Row("Orders")), e.Key, MissingIndexKey.Comparer);
        Assert.Equal(T0, e.FirstSeenUtc);
        Assert.Equal(T0, e.LastSeenUtc);
        Assert.Equal(1, e.Polls);
        Assert.Equal(1, e.StartsSeen);
        Assert.Equal(RunA, e.CurStartRaw);
        Assert.Equal(12, e.CurSeeks);
        Assert.Equal(3, e.CurScans);
        Assert.Equal(0, e.PriorSeeks);
        Assert.Equal(0, e.PriorScans);
    }

    [Fact]
    public void M2_2_same_start_higher_counters_move_the_open_segment_only()
    {
        var stored = Stored(Row("Orders", 10, 2), RunA, T0.AddDays(-3), T0.AddHours(-6), polls: 4, starts: 2, priorSeeks: 100, priorScans: 7);
        var m = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(RunA, T0, new[] { Row("Orders", 15, 2) }));

        Assert.Empty(m.Deletes);
        var e = Assert.Single(m.Upserts);
        Assert.Equal(T0.AddDays(-3), e.FirstSeenUtc);
        Assert.Equal(T0, e.LastSeenUtc);
        Assert.Equal(5, e.Polls);
        Assert.Equal(2, e.StartsSeen);
        Assert.Equal(15, e.CurSeeks);
        Assert.Equal(2, e.CurScans);
        Assert.Equal(100, e.PriorSeeks);
        Assert.Equal(7, e.PriorScans);
        Assert.Equal(115, e.TotalSeeks);

        // An idle poll (equal counters, same start) is M2-2 too: the open segment stays open, Prior unchanged.
        var idle = Assert.Single(MissingIndexHistory.Apply(Server, new[] { stored }, Snap(RunA, T0, new[] { Row("Orders", 10, 2) })).Upserts);
        Assert.Equal(5, idle.Polls);
        Assert.Equal(2, idle.StartsSeen);
        Assert.Equal(10, idle.CurSeeks);
        Assert.Equal(2, idle.CurScans);
        Assert.Equal(100, idle.PriorSeeks);
        Assert.Equal(7, idle.PriorScans);
        Assert.Equal(T0, idle.LastSeenUtc);
    }

    [Fact]
    public void M2_3_same_start_lower_counters_close_the_segment_into_prior()
    {
        var stored = Stored(Row("Orders", 40, 5), RunA, T0.AddDays(-2), T0.AddHours(-6), polls: 2);
        var m = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(RunA, T0, new[] { Row("Orders", 3, 1) }));

        var e = Assert.Single(m.Upserts);
        Assert.Equal(40, e.PriorSeeks);
        Assert.Equal(5, e.PriorScans);
        Assert.Equal(3, e.CurSeeks);
        Assert.Equal(1, e.CurScans);
        Assert.Equal(3, e.Polls);
        Assert.Equal(1, e.StartsSeen);
        Assert.Equal(43, e.TotalSeeks);
    }

    [Fact]
    public void M2_4_a_restart_with_the_key_in_the_read_closes_the_segment_and_counts_a_start()
    {
        var stored = Stored(Row("Orders", 40, 5), RunA, T0.AddDays(-2), T0.AddHours(-6), polls: 2, starts: 1);
        var m = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(RunB, T0, new[] { Row("Orders", 50, 9) }));

        Assert.Empty(m.Deletes);
        var e = Assert.Single(m.Upserts);
        Assert.Equal(RunB, e.CurStartRaw);
        Assert.Equal(2, e.StartsSeen);
        Assert.Equal(3, e.Polls);
        Assert.Equal(40, e.PriorSeeks);
        Assert.Equal(5, e.PriorScans);
        Assert.Equal(50, e.CurSeeks);
        Assert.Equal(9, e.CurScans);
        Assert.Equal(T0.AddDays(-2), e.FirstSeenUtc);
    }

    [Fact]
    public void M2_5_absent_from_a_complete_read_in_the_same_start_is_deleted()
    {
        var gone = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var m = MissingIndexHistory.Apply(Server, new[] { gone }, Snap(RunA, T0, new[] { Row("Invoices") }));

        var k = Assert.Single(m.Deletes);
        Assert.Equal(gone.Key, k, MissingIndexKey.Comparer);
        Assert.DoesNotContain(m.Upserts, u => MissingIndexKey.Comparer.Equals(u.Key, gone.Key));
    }

    [Fact]
    public void M2_6_absent_from_a_read_that_is_not_complete_is_kept_unchanged()
    {
        var kept = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var snap = Snap(RunA, T0, new[] { Row("Invoices") }, full: true);
        Assert.False(snap.Complete);

        var m = MissingIndexHistory.Apply(Server, new[] { kept }, snap);

        Assert.Empty(m.Deletes);
        Assert.DoesNotContain(m.Upserts, u => MissingIndexKey.Comparer.Equals(u.Key, kept.Key));
    }

    [Fact]
    public void M2_6c_a_read_of_exactly_ReadTop_rows_is_not_complete_and_one_less_is()
    {
        var rows = new[] { Row("Orders") };
        Assert.False(new MissingIndexSnapshot(RunA, null, 10, T0, 1, 0, 1000, 1000, rows).Complete);
        Assert.True(new MissingIndexSnapshot(RunA, null, 10, T0, 1, 0, 999, 1000, rows).Complete);
        Assert.False(new MissingIndexSnapshot(null, null, 10, T0, 1, 0, 1, 1000, rows).Complete);
        Assert.False(new MissingIndexSnapshot("", null, 10, T0, 1, 0, 1, 1000, rows).Complete);
    }

    [Fact]
    public void M2_7_absent_across_a_restart_is_kept_unchanged()
    {
        var kept = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var snap = Snap(RunB, T0, new[] { Row("Invoices") });
        Assert.True(snap.Complete);

        var m = MissingIndexHistory.Apply(Server, new[] { kept }, snap);

        Assert.Empty(m.Deletes);
        Assert.DoesNotContain(m.Upserts, u => MissingIndexKey.Comparer.Equals(u.Key, kept.Key));
    }

    [Fact]
    public void M2_9_an_empty_read_after_a_restart_keeps_every_entry()
    {
        var stored = new[] { "Orders", "Invoices", "Lines" }
            .Select(t => Stored(Row(t), RunA, T0.AddDays(-2), T0.AddHours(-6))).ToArray();
        var m = MissingIndexHistory.Apply(Server, stored, Snap(RunB, T0, Array.Empty<MissingIndexSnapshotRow>()));

        Assert.True(m.IsEmpty);
    }

    [Fact]
    public void M2_12_an_equal_run_id_is_the_same_start()
    {
        // The run id compares by value: a separately built equal string is the same start.
        var sameRun = string.Concat("2026-11-20T08:00:00.000|", "123456789");
        var stored = Stored(Row("Orders", 10), RunA, T0.AddDays(-1), T0.AddHours(-6), starts: 1);
        var m = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(sameRun, T0, new[] { Row("Orders", 11) }));

        var e = Assert.Single(m.Upserts);
        Assert.Equal(1, e.StartsSeen);
        Assert.Equal(0, e.PriorSeeks);

        var gone = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(sameRun, T0, Array.Empty<MissingIndexSnapshotRow>()));
        Assert.Single(gone.Deletes);
    }

    [Fact]
    public void M2_13_a_renamed_database_retires_the_old_key_and_inserts_the_new()
    {
        var old = Stored(Row("Orders", db: "Sales"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var m = MissingIndexHistory.Apply(Server, new[] { old }, Snap(RunA, T0, new[] { Row("Orders", db: "Sales2026") }));

        Assert.Equal(old.Key, Assert.Single(m.Deletes), MissingIndexKey.Comparer);
        var e = Assert.Single(m.Upserts);
        Assert.Equal("Sales2026", e.Key.Database);
        Assert.Equal(1, e.Polls);
    }

    [Fact]
    public void M2_14_a_database_restart_with_the_instance_up_reads_as_a_table_change_KNOWN_LIMIT()
    {
        // The instance's run id holds; database Sales went OFFLINE then ONLINE, so its suggestions are gone from a complete
        // read of the same start. That is indistinguishable from a table change: its entries are deleted.
        var sales = Stored(Row("Orders", db: "Sales"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var hr = Stored(Row("People", db: "HR"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var m = MissingIndexHistory.Apply(Server, new[] { sales, hr }, Snap(RunA, T0, new[] { Row("People", db: "HR") }));

        Assert.Equal(sales.Key, Assert.Single(m.Deletes), MissingIndexKey.Comparer);
        Assert.Equal("HR", Assert.Single(m.Upserts).Key.Database);
    }

    [Fact]
    public void M2_14b_an_index_rebuild_with_the_instance_up_reads_as_a_table_change_KNOWN_LIMIT()
    {
        // A nightly rebuild clears the table's missing-index requests (believed; hand-checked in the live probe): the next
        // complete read of the same start lacks it, so it is deleted; suggested again later, it starts over as new.
        var orders = Stored(Row("Orders", 40, 5), RunA, T0.AddDays(-9), T0.AddHours(-6), polls: 12, priorSeeks: 300);
        var afterRebuild = MissingIndexHistory.Apply(Server, new[] { orders }, Snap(RunA, T0, Array.Empty<MissingIndexSnapshotRow>()));
        Assert.Equal(orders.Key, Assert.Single(afterRebuild.Deletes), MissingIndexKey.Comparer);

        var back = Assert.Single(MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(),
            Snap(RunA, T0.AddHours(6), new[] { Row("Orders", 2, 0) })).Upserts);
        Assert.Equal(T0.AddHours(6), back.FirstSeenUtc);
        Assert.Equal(1, back.Polls);
        Assert.Equal(0, back.PriorSeeks);
    }

    [Fact]
    public void M2_14c_an_index_created_after_a_restart_is_never_retired_and_stays_history_only_KNOWN_LIMIT()
    {
        // Last seen in RunA; the DBA restarted (RunB) and then created the index, so no read of RunB ever has it.
        // I3 never retires across a start change: it stays stored (history-only, never appliable: I4) until the purge.
        var made = Stored(Row("Orders"), RunA, T0.AddDays(-3), T0.AddDays(-1));
        foreach (var hours in new[] { 0, 6, 12 })
        {
            var m = MissingIndexHistory.Apply(Server, new[] { made }, Snap(RunB, T0.AddHours(hours), new[] { Row("Invoices") }));
            Assert.DoesNotContain(m.Deletes, k => MissingIndexKey.Comparer.Equals(k, made.Key));
            Assert.DoesNotContain(m.Upserts, u => MissingIndexKey.Comparer.Equals(u.Key, made.Key));
        }
    }

    [Fact]
    public void M2_16_over_the_cap_the_oldest_keys_not_in_the_read_go_first_and_keys_in_the_read_stay()
    {
        var max = MissingIndexHistory.MaxEntriesPerServer;
        // max stored entries, all from an earlier start (so none retires); entry i last seen i minutes after the oldest.
        // Entry 0 (the oldest of all) is in the read, so it must stay.
        var stored = Enumerable.Range(0, max)
            .Select(i => Stored(Row("T" + i), RunA, T0.AddDays(-5), T0.AddDays(-4).AddMinutes(i)))
            .ToList();
        var read = new[] { Row("T0"), Row("New1"), Row("New2"), Row("New3") };

        var m = MissingIndexHistory.Apply(Server, stored, Snap(RunB, T0, read));

        // 3 inserts over the cap: the 3 oldest NOT in the read (T1, T2, T3) are evicted.
        Assert.Equal(new[] { "T1", "T2", "T3" }, m.Deletes.Select(k => k.Table).ToArray());
        Assert.Contains(m.Upserts, u => u.Key.Table == "T0");
        Assert.DoesNotContain(m.Deletes, k => k.Table == "T0");
        Assert.Equal(max, stored.Count - m.Deletes.Count + m.Upserts.Count(u => u.Key.Table.StartsWith("New", StringComparison.Ordinal)));

        // Exactly at the cap after the merge nothing is evicted: 1,996 stored (T4..) plus 4 inserts (T0, New1..New3).
        var under = MissingIndexHistory.Apply(Server, stored.Skip(4), Snap(RunB, T0, read));
        Assert.Empty(under.Deletes);
    }

    [Fact]
    public void M2_19_an_unreadable_run_id_merges_nothing()
    {
        var stored = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        foreach (var run in new[] { null, "" })
        {
            var m = MissingIndexHistory.Apply(Server, new[] { stored }, Snap(run, T0, new[] { Row("Invoices") }));
            Assert.True(m.IsEmpty, $"run id '{run ?? "NULL"}' must merge nothing");
        }
    }

    [Fact]
    public void M2_20_rows_of_one_read_that_share_a_key_fold_into_one_entry()
    {
        // A case-sensitive database: two DMV rows whose names differ only by case are ONE suggestion here.
        var high = Row("Orders", seeks: 30, scans: 1, impact: 80, cost: 5);
        var low = Row("ORDERS", seeks: 4, scans: 2, impact: 10, cost: 1, schema: "DBO");
        var m = MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, T0, new[] { low, high }));

        var e = Assert.Single(m.Upserts);
        Assert.Equal(34, e.CurSeeks);
        Assert.Equal(3, e.CurScans);
        Assert.Equal(80, e.AvgImpact);
        Assert.Equal(5, e.AvgTotalUserCost);
        Assert.Equal(high.Score, e.LastScore);
        Assert.Equal("Orders", e.Key.Table);   // the higher Score's spelling
        Assert.Equal(1, e.Polls);
    }

    [Fact]
    public void M2_21_an_unresolved_row_makes_the_read_not_complete_so_nothing_retires()
    {
        var kept = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        var snap = Snap(RunA, T0, new[] { Row("Invoices") }, unresolved: 1);
        Assert.False(snap.Complete);

        var m = MissingIndexHistory.Apply(Server, new[] { kept }, snap);

        Assert.Empty(m.Deletes);
        Assert.Contains(m.Upserts, u => u.Key.Table == "Invoices");
    }

    [Fact]
    public void M2_22_a_row_with_zero_impact_and_cost_is_stored_and_counted()
    {
        var zero = Row("Orders", seeks: 7, scans: 0, impact: 0, cost: 0);
        Assert.Equal(0, zero.Score);
        var m = MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, T0, new[] { zero }));

        var e = Assert.Single(m.Upserts);
        Assert.Equal(0, e.LastScore);
        Assert.Equal(7, e.CurSeeks);
        Assert.Equal(1, e.Polls);
    }

    [Fact]
    public void M2_23_a_run_id_that_comes_back_counts_a_start_each_time_KNOWN_LIMIT()
    {
        var e = Assert.Single(MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, T0, new[] { Row("Orders", 10) })).Upserts);
        e = Assert.Single(MissingIndexHistory.Apply(Server, new[] { e }, Snap(RunB, T0.AddHours(6), new[] { Row("Orders", 20) })).Upserts);
        e = Assert.Single(MissingIndexHistory.Apply(Server, new[] { e }, Snap(RunA, T0.AddHours(12), new[] { Row("Orders", 30) })).Upserts);

        Assert.Equal(3, e.StartsSeen);   // two distinct starts, counted three times
        Assert.Equal(3, e.Polls);
        Assert.Equal(60, e.TotalSeeks);  // 10 + 20 closed, 30 open
    }

    [Fact]
    public void The_key_ignores_case_on_every_part_and_keeps_the_column_order()
    {
        var a = new MissingIndexKey("sql01", "sales", "DBO", "orders", "a,b", "", "c");
        var b = new MissingIndexKey("SQL01", "Sales", "dbo", "Orders", "A,B", "", "C");
        Assert.True(MissingIndexKey.Comparer.Equals(a, b));
        Assert.Equal(MissingIndexKey.Comparer.GetHashCode(a), MissingIndexKey.Comparer.GetHashCode(b));
        Assert.False(MissingIndexKey.Comparer.Equals(a, new MissingIndexKey("sql01", "sales", "DBO", "orders", "b,a", "", "c")));
        Assert.False(MissingIndexKey.Comparer.Equals(a, new MissingIndexKey("sql01", "sales", "DBO", "orders", "a,b", "c", "")));
        Assert.Equal("CustomerId,OrderDate",
            MissingIndexKey.Of(Server, Row("Orders", eq: new[] { "CustomerId", "OrderDate" })).EqualityColumns);
    }

    // ── the store ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task M2_17_a_missing_store_file_is_created_and_reads_empty()
    {
        var path = Path.Combine(_dir, "missing-index-history.db");
        Assert.False(File.Exists(path));
        var store = NewStore();
        Assert.True(File.Exists(path));

        var entries = await store.GetEntriesAsync(Server);
        Assert.NotNull(entries);
        Assert.Empty(entries!);
    }

    [Fact]
    public async Task A_merge_round_trips_through_the_store_and_a_restart_keeps_history_only_entries()
    {
        var store = NewStore();
        var first = MissingIndexHistory.Apply(Server, await store.GetEntriesAsync(Server),
            Snap(RunA, T0, new[] { Row("Orders", 12, 3, incl: new[] { "Total" }), Row("Invoices", 5, 1) }));
        Assert.True(await store.SaveAsync(first));

        var loaded = (await store.GetEntriesAsync("sql01"))!;   // NOCASE on the server
        Assert.Equal(2, loaded.Count);
        var orders = loaded.Single(e => e.Key.Table == "Orders");
        Assert.Equal(first.Upserts.Single(u => u.Key.Table == "Orders"), orders);
        Assert.Equal(DateTimeKind.Utc, orders.FirstSeenUtc.Kind);
        Assert.Equal("Total", orders.Key.IncludedColumns);

        // I1: a restart (RunB) with an empty DMV keeps both.
        var afterRestart = MissingIndexHistory.Apply(Server, loaded, Snap(RunB, T0.AddHours(6), Array.Empty<MissingIndexSnapshotRow>()));
        Assert.True(await store.SaveAsync(afterRestart));
        Assert.Equal(2, (await store.GetEntriesAsync(Server))!.Count);

        // I3: in RunA's start a complete read without Invoices retires Invoices through the store.
        var retire = MissingIndexHistory.Apply(Server, (await store.GetEntriesAsync(Server))!,
            Snap(RunA, T0.AddHours(1), new[] { Row("Orders", 14, 3, incl: new[] { "Total" }) }));
        Assert.True(await store.SaveAsync(retire));
        var left = (await store.GetEntriesAsync(Server))!;
        Assert.Equal("Orders", Assert.Single(left).Key.Table);
        Assert.Equal(2, left[0].Polls);
    }

    [Fact]
    public async Task A_key_spelled_in_another_case_replaces_its_row_instead_of_adding_one()
    {
        var store = NewStore();
        Assert.True(await store.SaveAsync(MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, T0, new[] { Row("orders") }))));
        var stored = (await store.GetEntriesAsync(Server))!;
        Assert.True(await store.SaveAsync(MissingIndexHistory.Apply(Server, stored, Snap(RunA, T0.AddHours(1), new[] { Row("Orders", 20) }))));

        var e = Assert.Single((await store.GetEntriesAsync(Server))!);
        Assert.Equal(2, e.Polls);
    }

    [Fact]
    public async Task M2_15_an_entry_last_seen_over_30_days_ago_is_purged()
    {
        var store = NewStore();
        var now = DateTime.UtcNow;
        var merge = new MissingIndexMerge(new[]
        {
            Stored(Row("Old"), RunA, now.AddDays(-60), now.AddDays(-31)),
            Stored(Row("Fresh"), RunA, now.AddDays(-60), now.AddDays(-29)),
        }, Array.Empty<MissingIndexKey>());
        Assert.True(await store.SaveAsync(merge));

        Assert.Equal(1, store.PurgeOlderThan(MissingIndexHistoryStore.RetentionDays));
        Assert.Equal("Fresh", Assert.Single((await store.GetEntriesAsync(Server))!).Key.Table);

        // The clamp: 0 or a negative reads as 1 day, so an entry seen an hour ago survives and the store is never emptied.
        var clamp = NewStore("clamp.db");
        Assert.True(await clamp.SaveAsync(new MissingIndexMerge(new[] { Stored(Row("Hour"), RunA, now.AddHours(-2), now.AddHours(-1)) },
            Array.Empty<MissingIndexKey>())));
        Assert.Equal(0, clamp.PurgeOlderThan(0));
        Assert.Equal(0, clamp.PurgeOlderThan(-5));
        Assert.Equal("Hour", Assert.Single((await clamp.GetEntriesAsync(Server))!).Key.Table);
    }

    [Fact]
    public async Task M2_17b_a_store_that_cannot_be_read_returns_null_and_the_merge_does_nothing()
    {
        // A store whose folder does not exist: SQLite cannot open (or create) the file, so the read fails.
        var path = Path.Combine(_dir, "no-such-folder", "missing-index-history.db");
        var store = new MissingIndexHistoryStore(NullLogger<MissingIndexHistoryStore>.Instance, path);
        Assert.False(File.Exists(path));

        var entries = await store.GetEntriesAsync(Server);
        Assert.Null(entries);

        // Null is unknown, not empty: nothing is inserted as new (which would reset first seen), nothing is retired.
        var snap = Snap(RunA, T0, new[] { Row("Orders"), Row("Invoices") });
        Assert.True(MissingIndexHistory.Apply(Server, entries, snap).IsEmpty);
        // Control: the same read over an EMPTY store inserts both.
        Assert.Equal(2, MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), snap).Upserts.Count);
    }

    [Fact]
    public async Task M2_15b_an_unread_server_or_a_server_clock_far_behind_loses_its_entries_at_the_purge_KNOWN_LIMIT()
    {
        var store = NewStore();
        var now = DateTime.UtcNow;
        // Server GONE has not been read for 40 days; nothing touches its entries but the purge.
        var gone = Stored(Row("Orders"), RunA, now.AddDays(-50), now.AddDays(-40)) with
        {
            Key = MissingIndexKey.Of("GONE", Row("Orders")),
        };
        Assert.True(await store.SaveAsync(new MissingIndexMerge(new[] { gone }, Array.Empty<MissingIndexKey>())));
        // Server SKEW was read just now, but its clock is 31 days behind: LastSeenUtc is the server's clock.
        Assert.True(await store.SaveAsync(MissingIndexHistory.Apply("SKEW", Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, now.AddDays(-31), new[] { Row("Lines") }))));
        Assert.True(await store.SaveAsync(MissingIndexHistory.Apply(Server, Array.Empty<MissingIndexHistoryEntry>(), Snap(RunA, now, new[] { Row("Kept") }))));

        Assert.Equal(2, store.PurgeOlderThan(MissingIndexHistoryStore.RetentionDays));
        Assert.Empty((await store.GetEntriesAsync("GONE"))!);
        Assert.Empty((await store.GetEntriesAsync("SKEW"))!);
        Assert.Single((await store.GetEntriesAsync(Server))!);
    }

    [Fact]
    public async Task M2_18_a_write_that_throws_returns_false_and_keeps_the_prior_state()
    {
        var store = NewStore();
        var kept = Stored(Row("Orders"), RunA, T0.AddDays(-2), T0.AddHours(-6));
        Assert.True(await store.SaveAsync(new MissingIndexMerge(new[] { kept }, Array.Empty<MissingIndexKey>())));

        // The delete of Orders runs first, then an upsert with no run id throws: the whole transaction must roll back.
        var broken = Stored(Row("Invoices"), RunA, T0, T0) with { CurStartRaw = null! };
        var ok = await store.SaveAsync(new MissingIndexMerge(new[] { broken }, new[] { kept.Key }));

        Assert.False(ok);
        var left = (await store.GetEntriesAsync(Server))!;
        Assert.Equal(kept, Assert.Single(left));
    }
}
