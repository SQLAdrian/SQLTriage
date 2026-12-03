/* In the name of God, the Merciful, the Compassionate */

// MissingIndexSnapshotCollectorTests (lane missing-index-dmv-snapshots-survive-restart, proof row PR-C).
// The collector's tick through its own seams (the servers, the read, the first-read delay; the house pattern of
// ResourceHistoryCollectorTests), so no server is contacted: rows M2-8, M2-10, M2-17b, M2-19, C-1a, C-1b, C-3, C-4, C-5,
// and the order gate -> licence before the first read. The store is a scratch file under this class's own temp folder.
// The host lease is pinned to "no host" (HostRole.StatusForTests) so this box's own service never defers the tick.
// Only both-edition types are named here.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

public sealed class MissingIndexSnapshotCollectorTests : IDisposable
{
    private const string RunA = "2026-11-20T08:00:00.000|123456789";
    private const string RunB = "2026-11-25T09:30:00.000|987654321";
    // The fixture clock is today (UTC), never a literal date: the first tick runs the 30-day purge against the real clock,
    // so a fixed date makes the stored entry purge itself 30 days later.
    private static readonly DateTime T0 = DateTime.UtcNow.Date;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mi-collector-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    public MissingIndexSnapshotCollectorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        HostRole.StatusForTests.Value = null;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private sealed class Lines : ILogger<MissingIndexSnapshotCollector>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Enqueue((logLevel, formatter(state, exception)));
        public int Warnings(string needle) => All.Count(l => l.Level == LogLevel.Warning && l.Text.Contains(needle, StringComparison.Ordinal));
    }

    private static MissingIndexSnapshotRow Row(string table) => new()
    {
        Database = "Sales",
        Schema = "dbo",
        Table = table,
        EqualityColumns = new List<string> { "CustomerId" },
        UserSeeks = 10,
        AvgImpact = 50,
        AvgTotalUserCost = 2,
        Score = 1000,
    };

    private static MissingIndexSnapshot Snap(string? run, params string[] tables) =>
        new(run, T0.AddDays(-1), 1440, T0, tables.Length, 0, tables.Length, 1000, tables.Select(Row).ToList());

    private sealed class Rig
    {
        public required MissingIndexSnapshotCollector Collector { get; init; }
        public required MissingIndexHistoryStore Store { get; init; }
        public required Lines Log { get; init; }
        public readonly ConcurrentQueue<string> Reads = new();
        public int LicenceCalls;
    }

    /// <summary>A collector over <paramref name="records"/> (each a ServerNames value of its own connection record), a
    /// scratch store, the read seam answering <paramref name="read"/>, and the first read pushed out of the test's way.</summary>
    private Rig Make(Func<string, MissingIndexSnapshot> read, string[] records, bool community = false, Func<bool>? licensed = null,
        AlertDefinitionService? definitions = null, string? storePath = null, bool noLicence = false)
    {
        var store = new MissingIndexHistoryStore(NullLogger<MissingIndexHistoryStore>.Instance,
            storePath ?? Path.Combine(_dir, $"mih-{Guid.NewGuid():N}.db"));
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        var log = new Lines();
        var conns = records.Select(r => new ServerConnection { ServerNames = r }).ToList();
        Rig? rig = null;
        Func<bool>? licence = noLicence ? null : () => { Interlocked.Increment(ref rig!.LicenceCalls); return (licensed ?? (() => true))(); };
        var collector = new MissingIndexSnapshotCollector(log, manager, store, configuration: null, alertDefinitions: definitions, licensed: licence)
        {
            CommunityBuildForTests = community,
            StartDelayForTests = TimeSpan.FromDays(1),
            ServersForTests = () => conns.SelectMany(c => c.GetServerList().Select(s => (c, s))),
        };
        _owned.Add(collector);
        rig = new Rig { Collector = collector, Store = store, Log = log };
        var r = rig;
        collector.ReadForTests = (server, _, _) => { r.Reads.Enqueue(server); return Task.FromResult(read(server)); };
        return rig;
    }

    private static void NoHost() =>
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");

    private AlertDefinitionService Watch(bool on)
    {
        var path = Path.Combine(_dir, $"alert-definitions-{Guid.NewGuid():N}.json");
        U3DefinitionsFiles.Write(path, new AlertGlobalDefaults { CommunityAlertChecks = on });
        return new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, path);
    }

    // ── the tick ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tick_reads_each_server_merges_and_a_restart_keeps_the_history()
    {
        NoHost();
        var run = RunA;
        var tables = new[] { "Orders", "Invoices" };
        var rig = Make(_ => Snap(run, tables), new[] { "SQL01" });

        await rig.Collector.TickAsync(CancellationToken.None);
        Assert.Equal(2, (await rig.Store.GetEntriesAsync("SQL01"))!.Count);

        // I1: the instance restarts (RunB) and the DMVs are empty: both suggestions stay stored.
        run = RunB;
        tables = Array.Empty<string>();
        await rig.Collector.TickAsync(CancellationToken.None);
        var kept = (await rig.Store.GetEntriesAsync("SQL01"))!;
        Assert.Equal(2, kept.Count);
        Assert.All(kept, e => Assert.Equal(RunA, e.CurStartRaw));
    }

    [Fact]
    public async Task M2_8_a_failed_read_stores_nothing_logs_once_per_change_and_the_next_server_still_runs()
    {
        NoHost();
        var rig = Make(server => server == "BAD" ? throw new InvalidOperationException("login refused") : Snap(RunA, "Orders"),
            new[] { "BAD,GOOD" });

        await rig.Collector.TickAsync(CancellationToken.None);
        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Equal(new[] { "BAD", "GOOD", "BAD", "GOOD" }, rig.Reads.ToArray());
        Assert.Empty((await rig.Store.GetEntriesAsync("BAD"))!);
        Assert.Single((await rig.Store.GetEntriesAsync("GOOD"))!);
        Assert.Equal(1, rig.Log.Warnings("BAD (InvalidOperationException)"));
    }

    [Fact]
    public async Task M2_10_two_records_naming_one_server_in_different_case_are_read_once()
    {
        NoHost();
        var rig = Make(_ => Snap(RunA, "Orders"), new[] { "sql01", "SQL01" });

        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Equal(new[] { "sql01" }, rig.Reads.ToArray());
        Assert.Single((await rig.Store.GetEntriesAsync("SQL01"))!);
    }

    [Fact]
    public async Task M2_19_an_unreadable_run_id_is_a_failed_read_no_merge_no_write()
    {
        NoHost();
        var rig = Make(server => server == "NORUN" ? Snap(null, "Orders") : Snap(RunA, "Orders"), new[] { "NORUN,GOOD" });

        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Empty((await rig.Store.GetEntriesAsync("NORUN"))!);
        Assert.Single((await rig.Store.GetEntriesAsync("GOOD"))!);
        Assert.Equal(1, rig.Log.Warnings("run id unreadable"));
    }

    [Fact]
    public async Task M2_17b_a_store_that_cannot_be_read_writes_nothing_and_the_next_server_still_runs()
    {
        NoHost();
        var broken = Path.Combine(_dir, "no-such-folder", "missing-index-history.db");
        var rig = Make(_ => Snap(RunA, "Orders"), new[] { "ONE,TWO" }, storePath: broken);

        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Equal(new[] { "ONE", "TWO" }, rig.Reads.ToArray());   // the read ran for both servers
        Assert.Equal(1, rig.Log.Warnings("ONE (history store unreadable)"));
        Assert.Equal(1, rig.Log.Warnings("TWO (history store unreadable)"));
        Assert.Equal(0, rig.Log.Warnings("history store write failed"));   // no write was attempted
        Assert.False(File.Exists(broken));
    }

    // ── the stops ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task C_1a_community_with_Watch_off_opens_nothing_and_never_asks_the_licence()
    {
        NoHost();
        var rig = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, community: true, definitions: Watch(false));
        Assert.False(rig.Collector.MayRunNow);

        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Empty(rig.Reads);
        Assert.Equal(0, rig.LicenceCalls);   // the gate comes first
        Assert.Empty((await rig.Store.GetEntriesAsync("SQL01"))!);
    }

    [Fact]
    public async Task C_1b_community_with_Watch_on_opens_the_gate_and_stops_at_the_licence_before_the_stamp()
    {
        NoHost();
        var rig = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, community: true, definitions: Watch(true), noLicence: true);
        Assert.True(rig.Collector.MayRunNow);
        var name = typeof(MissingIndexSnapshotCollector).FullName!;
        var before = HostRole.LiveTicksSnapshot().TryGetValue(name, out var t) ? t.LastLiveTickUtc : (DateTime?)null;

        await rig.Collector.TickAsync(CancellationToken.None);

        Assert.Empty(rig.Reads);
        Assert.Empty((await rig.Store.GetEntriesAsync("SQL01"))!);
        var after = HostRole.LiveTicksSnapshot().TryGetValue(name, out var t2) ? t2.LastLiveTickUtc : (DateTime?)null;
        Assert.Equal(before, after);   // returned at the licence stop, before StampLiveTick
    }

    [Fact]
    public async Task C_5_a_full_build_without_the_licence_opens_no_server_and_leaves_the_store()
    {
        NoHost();
        var refused = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, licensed: () => false);
        await refused.Collector.TickAsync(CancellationToken.None);
        Assert.Empty(refused.Reads);
        Assert.Equal(1, refused.LicenceCalls);
        Assert.Empty((await refused.Store.GetEntriesAsync("SQL01"))!);

        var throwing = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, licensed: () => throw new InvalidOperationException("no capability"));
        await throwing.Collector.TickAsync(CancellationToken.None);
        Assert.Empty(throwing.Reads);

        // Positive control: the same rig with the licence granted reads.
        var granted = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, licensed: () => true);
        await granted.Collector.TickAsync(CancellationToken.None);
        Assert.Equal(new[] { "SQL01" }, granted.Reads.ToArray());
    }

    [Fact]
    public async Task C_5b_a_licence_check_that_throws_opens_no_server_warns_once_per_change_and_says_when_it_works_again()
    {
        NoHost();
        var answers = new Queue<Func<bool>>(new Func<bool>[]
        {
            () => throw new InvalidOperationException("no capability"),
            () => throw new InvalidOperationException("no capability"),
            () => throw new KeyNotFoundException("no capability"),
            () => true,
        });
        var rig = Make(_ => Snap(RunA, "Orders"), new[] { "SQL01" }, licensed: () => answers.Dequeue()());

        await rig.Collector.TickAsync(CancellationToken.None);
        await rig.Collector.TickAsync(CancellationToken.None);
        Assert.Empty(rig.Reads);   // not licensed while it throws: no server opened
        Assert.Equal(1, rig.Log.Warnings("licence check failed (InvalidOperationException)"));   // once, naming the cause

        await rig.Collector.TickAsync(CancellationToken.None);   // a new cause is a change of state
        Assert.Empty(rig.Reads);
        Assert.Equal(1, rig.Log.Warnings("licence check failed (KeyNotFoundException)"));

        await rig.Collector.TickAsync(CancellationToken.None);   // it answers again: one Information line, and the read runs
        Assert.Equal(new[] { "SQL01" }, rig.Reads.ToArray());
        Assert.Equal(1, rig.Log.All.Count(l => l.Level == LogLevel.Information
            && l.Text.Contains("licence check answers again (it was failing: KeyNotFoundException)", StringComparison.Ordinal)));
        Assert.Equal(2, rig.Log.Warnings("licence check failed"));
        Assert.Equal(4, rig.LicenceCalls);
    }

    // ── the cadence ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 6)]
    [InlineData("0", 1)]
    [InlineData("999", 24)]
    [InlineData("not a number", 6)]
    [InlineData("12", 12)]
    public void C_3_the_cadence_key_is_read_clamped_1_to_24_hours(string? value, int hours)
    {
        var data = new Dictionary<string, string?>();
        if (value != null) data["MissingIndexHistory:CadenceHours"] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(data).Build();
        Assert.Equal(TimeSpan.FromHours(hours), MissingIndexSnapshotCollector.ConfiguredCadenceInterval(configuration));
    }

    [Fact]
    public async Task C_4_the_first_read_runs_after_the_start_delay_without_waiting_a_cadence()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), MissingIndexSnapshotCollector.StartDelay);
        Assert.True(MissingIndexSnapshotCollector.StartDelay < TimeSpan.FromHours(MissingIndexSnapshotCollector.MinCadenceHours));

        NoHost();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Make(_ => { read.TrySetResult(); return Snap(RunA, "Orders"); }, new[] { "SQL01" });
        Assert.Equal(TimeSpan.FromHours(6), rig.Collector.LiveTickInterval);
        // The constructor already scheduled the first read (the host pin set above flows into it); the wait re-reads its
        // delay every second, so the shorter delay set after construction is seen. No TickAsync call is made here.
        rig.Collector.StartDelayForTests = TimeSpan.FromMilliseconds(100);

        var done = await Task.WhenAny(read.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(done == read.Task, "the first read did not run within 30 s of the collector being built");
    }
}
