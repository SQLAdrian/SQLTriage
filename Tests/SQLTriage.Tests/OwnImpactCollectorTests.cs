/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, the collector's shape rows (meta
/// BRIEF-2026-11-23-own-impact-part-g.md: S2, S2b, S4 asked once an hour (C2-19); S2c; S10; S10c (C2-08)) and its batch reader,
/// connection string (I3) and stand-down (C2-19), on <see cref="OwnImpactCollectorService"/>. The servers, the batch and the
/// clocks are the class's own seams (the house pattern, ResourceHistoryCollectorTests), so no server is contacted; the store is
/// a scratch governance-history.db. Every held connection is opened through the connection-factory seam OpenForTests (GR-2, row
/// S8c), so opens and open connections are counted there (<see cref="Links"/>), never by a view of the service's own map.
/// Rest stage rows: S8c, S34, S35, S10f.
/// </summary>
public sealed class OwnImpactCollectorTests : IDisposable
{
    private static readonly OwnImpactIdentity Me = new("BOX", 4242);
    private static readonly DateTime H = new(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Login0 = new(2026, 11, 23, 17, 0, 0);
    private static readonly DateTime Start0 = new(2026, 11, 17, 11, 14, 34);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oic-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    public OwnImpactCollectorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Lines : ILogger<OwnImpactCollectorService>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class Clock { public DateTime Now = H.AddSeconds(5); }

    /// <summary>GR-2, S8c: the connection-factory seam's counts. Every open is a <see cref="FakeHeld"/>, open until disposed.</summary>
    private sealed class Links
    {
        public int Opens, Closes;
        public readonly ConcurrentQueue<(ServerConnection Conn, string Server)> Opened = new();
        /// <summary>Held connections opened and not yet closed.</summary>
        public int Live => Volatile.Read(ref Opens) - Volatile.Read(ref Closes);
        public Task<DbConnection> Open(ServerConnection conn, string server, CancellationToken ct)
        {
            Interlocked.Increment(ref Opens);
            Opened.Enqueue((conn, server));
            return Task.FromResult<DbConnection>(new FakeHeld(this));
        }
    }

    private sealed class FakeHeld : DbConnection
    {
        private readonly Links _links;
        private ConnectionState _state = ConnectionState.Open;
        private int _disposed;
        public FakeHeld(Links links) => _links = links;
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "master";
        public override string DataSource => "fake";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _state = ConnectionState.Closed;
                Interlocked.Increment(ref _links.Closes);
            }
            base.Dispose(disposing);
        }
    }

    private (OwnImpactCollectorService Svc, HistoricalPerformanceService Store, Lines Log, Clock Clock, Links Links) Make(params string[] servers)
        => MakeWith(null, servers);

    private (OwnImpactCollectorService Svc, HistoricalPerformanceService Store, Lines Log, Clock Clock, Links Links) MakeWith(
        OwnImpactGovernor? governor, params string[] servers)
    {
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance,
            dbPath: Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db"));
        _owned.Add(store);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        var log = new Lines();
        var clock = new Clock();
        var links = new Links();
        var conn = new ServerConnection { ServerNames = string.Join(",", servers) };
        var svc = new OwnImpactCollectorService(log, manager, store, governor: governor)
        {
            CommunityBuildForTests = false,
            ServersForTests = () => conn.GetServerList().Select(s => (conn, s)),
            UtcNowForTests = () => clock.Now,
            IdentityForTests = Me,
            OpenForTests = links.Open,
        };
        _owned.Add(svc);
        return (svc, store, log, clock, links);
    }

    private static async Task Run(OwnImpactCollectorService svc)
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");
        try { await svc.CollectAllAsync(CancellationToken.None); }
        finally { HostRole.StatusForTests.Value = null; }
    }

    /// <summary>A measurable sample at the server clock <paramref name="now"/>: process CPU and one SQLTriage session move
    /// with the clock.</summary>
    private static OwnImpactSample Good(DateTime now)
    {
        var k = (long)(now - H).TotalSeconds;
        return new OwnImpactSample(3, 16, now, true, true, 200_000 + 4 * k, 100_000 + 2 * k, Start0,
            new[] { new OwnImpactSessionRow(51, Login0, "BOX", 4242, "SQLTriage", k / 10, 0, 0, 0, null, null) },
            Array.Empty<OwnImpactRequestRow>());
    }

    private static OwnImpactSample SetOneOnly(DateTime now, int ee, int? major, bool canRead)
        => new(ee, major, now, canRead, false, null, null, null, Array.Empty<OwnImpactSessionRow>(), Array.Empty<OwnImpactRequestRow>());

    private static OwnImpactHourRow HourRow(HistoricalPerformanceService store, string server, DateTime hour)
    {
        var read = store.TryGetOwnImpactHours(server, hour, hour);
        Assert.False(read.CouldNotRead);
        return Assert.Single(read.Value);
    }

    /// <summary>S2, S2b, S4 (C2-19): a standing answer closes the connection, records "not measured: reason" for its hour, and
    /// is asked again once an hour, not on every sample.</summary>
    [Theory]
    [InlineData(5, 16, true, "not measured: Azure SQL Database")]
    [InlineData(3, 12, true, "not measured: needs SQL Server 2016 or later")]
    [InlineData(3, 16, false, "not measured: needs VIEW SERVER STATE")]
    public async Task S2_S2b_S4_a_standing_answer_is_asked_once_an_hour(int ee, int? major, bool canRead, string status)
    {
        var (svc, store, log, clock, links) = Make("SRV");
        var calls = 0;
        svc.SampleForTests = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(SetOneOnly(clock.Now, ee, major, canRead)); };
        for (; clock.Now < H.AddHours(1).AddSeconds(5); clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(1, calls);
        Assert.Equal(1, links.Opens);   // S8c: the first ask opened one; the standing answer closed it and the hour opens none
        Assert.Equal(0, links.Live);
        await Run(svc);   // H+1:00:05, an hour after the first ask
        Assert.Equal(2, calls);
        Assert.Equal(2, links.Opens);
        Assert.Equal(0, links.Live);
        var row = HourRow(store, "SRV", H);
        Assert.Equal(status, row.Status);
        Assert.Equal(0, row.Samples);
        Assert.True(row.Partial);
        Assert.Null(row.ComputerCpuMs);
        Assert.Single(log.All, l => l.Level == LogLevel.Warning);
    }

    /// <summary>S2c, S10 (C2-08): the permission is there but a DMV throws: "not measured: SQL error n", ONE Warning per change
    /// of reason, the server is not tried again for 60 s, the hour's row is written either way, and a server that answers
    /// again says so once.</summary>
    [Fact]
    public async Task S2c_a_failing_DMV_is_not_measured_with_its_error_one_warning_per_change()
    {
        var (svc, store, log, clock, _) = Make("SRV");
        var calls = 0;
        var failing = true;
        svc.SampleForTests = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return failing ? Task.FromException<OwnImpactSample>(ServerAnswerClassifierTests.MakeSqlException((297, 16))) : Task.FromResult(Good(clock.Now));
        };
        for (; clock.Now < H.AddMinutes(10); clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(10, calls);   // one attempt a minute
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("SQL error 297", StringComparison.Ordinal));

        clock.Now = H.AddHours(1).AddSeconds(5);   // closes hour H
        await Run(svc);
        var row = HourRow(store, "SRV", H);
        Assert.Equal("not measured: SQL error 297", row.Status);
        Assert.Equal(0, row.Samples);

        failing = false;
        clock.Now = clock.Now.AddMinutes(1);
        var before = calls;
        await Run(svc);
        Assert.Equal(before + 1, calls);
        Assert.Single(log.All, l => l.Level == LogLevel.Information && l.Text.Contains("measures SRV again", StringComparison.Ordinal));
    }

    /// <summary>S10c (C2-08): ten servers, one down for the hour: each healthy server's row has at least 330 samples (10 s
    /// cadence) and is not partial; the down server costs one attempt a minute and writes not measured.</summary>
    [Fact]
    public async Task S10c_one_server_down_for_the_hour_does_not_thin_the_others()
    {
        var servers = Enumerable.Range(1, 10).Select(i => $"SRV{i:00}").ToArray();
        var (svc, store, _, clock, _) = Make(servers);
        clock.Now = H;
        var downAttempts = 0;
        svc.SampleForTests = (server, _) =>
        {
            if (server != "SRV07") return Task.FromResult(Good(clock.Now));
            Interlocked.Increment(ref downAttempts);
            return Task.FromException<OwnImpactSample>(new TimeoutException("down"));
        };
        for (; clock.Now <= H.AddHours(1); clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.InRange(downAttempts, 60, 61);
        foreach (var server in servers.Where(s => s != "SRV07"))
        {
            var row = HourRow(store, server, H);
            Assert.True(row.Samples >= 330, $"{server}: {row.Samples} samples");
            Assert.Equal(OwnImpactMath.Measured, row.Status);
            Assert.Equal(3590, row.CoveredSeconds);
            Assert.False(row.Partial);
        }
        var down = HourRow(store, "SRV07", H);
        Assert.Equal("not measured: TimeoutException", down.Status);
        Assert.Equal(0, down.Samples);
        Assert.True(down.Partial);
    }

    /// <summary>C2-04: at an hour close the collector asks the governor FIRST and stores the row with the state it returns, so
    /// both hosts read the state from the store. A 20% / 2%-of-one-core hour is over the 5% / 1% ceiling: stored slowed, and the
    /// governor slows the server; without a governor the same hour is stored normal.</summary>
    [Fact]
    public async Task C2_04_the_collector_stores_the_governors_state_after()
    {
        OwnImpactSample Busy(DateTime now)
        {
            var k = (long)(now - H).TotalSeconds;
            return new OwnImpactSample(3, 16, now, true, true, 200 * k, 100 * k, Start0,
                new[] { new OwnImpactSessionRow(51, Login0, "BOX", 4242, "SQLTriage", 20 * k, 0, 0, 0, null, null) },
                Array.Empty<OwnImpactRequestRow>(), CpuCount: 1);
        }

        var governor = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        foreach (var (g, expected) in new[] { (governor, OwnImpactMath.StateSlowed), ((OwnImpactGovernor?)null, OwnImpactMath.StateNormal) })
        {
            var (svc, store, _, clock, _) = MakeWith(g, "SRV");
            clock.Now = H;
            svc.SampleForTests = (_, _) => Task.FromResult(Busy(clock.Now));
            for (; clock.Now <= H.AddHours(1); clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
            var row = HourRow(store, "SRV", H);
            Assert.Equal(OwnImpactMath.Measured, row.Status);
            Assert.False(row.Partial);
            Assert.Equal(expected, row.StateAfter);
        }
        Assert.True(governor.IsSlowed("SRV"));
        Assert.True(governor.WasSlowedAt("SRV", H.AddHours(1).AddMinutes(5)));
    }

    /// <summary>C2-19: a host that stands down (OnDeferred) holds nothing and drops every server's state, so the next sample
    /// is a first sample (S8) and the hour in progress before the deferral is not written by this host.</summary>
    [Fact]
    public async Task OnDeferred_drops_every_server_state_so_the_next_sample_is_a_first_sample()
    {
        var (svc, store, _, clock, links) = Make("SRV");
        svc.SampleForTests = (_, _) => Task.FromResult(Good(clock.Now));
        for (var i = 0; i < 3; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(1, links.Live);
        svc.OnDeferred();
        Assert.Equal(1, links.Opens);   // S8c: OnDeferred opens none and closes the one it held
        Assert.Equal(0, links.Live);
        for (var i = 0; i < 3; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(2, links.Opens);   // resumed: one new held connection
        clock.Now = H.AddHours(1).AddSeconds(5);
        await Run(svc);
        var row = HourRow(store, "SRV", H);
        Assert.Equal(3, row.Samples);            // only the samples after the deferral
        Assert.Equal(20, row.CoveredSeconds);    // a baseline, then two windows
    }

    /// <summary>RB1-4 (rows S17c, S17e): the collector tells the governor whether this process measures: true after a tick whose
    /// gate is open, false when the gate closes and when the host stands down (OnDeferred), so the governor re-reads the store
    /// only in a process that does not measure.</summary>
    [Fact]
    public async Task RB1_4_the_collector_tells_the_governor_whether_this_process_measures()
    {
        var governor = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        var (svc, _, _, clock, _) = MakeWith(governor, "SRV");
        svc.SampleForTests = (_, _) => Task.FromResult(Good(clock.Now));
        Assert.False(governor.MeasuresHere);
        await Run(svc);
        Assert.True(governor.MeasuresHere);
        svc.CommunityBuildForTests = true;   // the gate closes
        await Run(svc);
        Assert.False(governor.MeasuresHere);
        svc.CommunityBuildForTests = false;
        await Run(svc);
        Assert.True(governor.MeasuresHere);
        svc.OnDeferred();
        Assert.False(governor.MeasuresHere);
    }

    /// <summary>INV-N1: a community build with "Watch my servers" off sends no batch.</summary>
    [Fact]
    public async Task A_community_build_with_the_switch_off_sends_no_batch()
    {
        var (svc, _, _, clock, links) = Make("SRV");
        var calls = 0;
        svc.SampleForTests = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(Good(clock.Now)); };
        svc.CommunityBuildForTests = true;   // no AlertDefinitionService: the community switch fails closed
        Assert.False(svc.MayRunNow);
        await Run(svc);
        Assert.Equal(0, calls);
        Assert.Equal(0, links.Opens);   // S8c: a gate-closed tick opens nothing
        svc.CommunityBuildForTests = false;
        await Run(svc);
        Assert.Equal(1, calls);
    }

    /// <summary>S8c (GR-2): the normal path opens ONE held connection through the factory seam and reuses it, so the seam's
    /// open count is not vacuous; with no seen handle no statement-stats read is sent (SB9-a).</summary>
    [Fact]
    public async Task S8c_the_normal_path_opens_one_held_connection_and_reuses_it()
    {
        var (svc, _, _, clock, links) = Make("SRV");
        var statementReads = 0;
        svc.SampleForTests = (_, _) => Task.FromResult(Good(clock.Now));
        svc.StatementsForTests = (_, _, _) => { Interlocked.Increment(ref statementReads); return Task.FromResult<IReadOnlyList<OwnImpactStatRow>>(Array.Empty<OwnImpactStatRow>()); };
        for (var i = 0; i < 5; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(1, links.Opens);
        Assert.Equal(1, links.Live);
        Assert.Equal("SRV", Assert.Single(links.Opened).Server);
        Assert.Equal(0, statementReads);
    }

    /// <summary>S8c (GR-2, C2-19): a gate-closed tick on a host that holds a connection closes it, drops the state and opens
    /// nothing.</summary>
    [Fact]
    public async Task S8c_a_gate_closed_tick_closes_the_held_connection_and_opens_none()
    {
        var (svc, _, _, clock, links) = Make("SRV");
        var calls = 0;
        svc.SampleForTests = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(Good(clock.Now)); };
        for (var i = 0; i < 2; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(1, links.Live);
        svc.CommunityBuildForTests = true;   // the gate closes
        await Run(svc);
        Assert.Equal(2, calls);
        Assert.Equal(1, links.Opens);
        Assert.Equal(0, links.Live);
        Assert.Equal((false, false, false, false), svc.EntriesForTests("SRV"));
    }

    /// <summary>S34 (GR-3): a server removed (or disabled) between ticks: on the next allowed tick its held connection is
    /// closed and its four per-server entries are dropped; the server still configured keeps its own.</summary>
    [Fact]
    public async Task S34_a_removed_server_is_closed_and_forgotten_on_the_next_tick()
    {
        var (svc, _, _, clock, links) = Make("A");
        var conn = new ServerConnection { ServerNames = "A,B,C" };
        var current = new List<string> { "A", "B", "C" };
        svc.ServersForTests = () => current.Select(s => (conn, s)).ToList();
        svc.SampleForTests = (server, _) => server == "C"
            ? Task.FromException<OwnImpactSample>(new TimeoutException("down"))
            : Task.FromResult(Good(clock.Now));
        await Run(svc);
        Assert.Equal((true, true, false, false), svc.EntriesForTests("B"));   // held, state
        Assert.Equal((false, true, true, true), svc.EntriesForTests("C"));    // state, next attempt, last failure
        Assert.Equal(3, links.Opens);
        Assert.Equal(2, links.Live);   // C's was closed by its failure

        current = new List<string> { "A" };
        clock.Now = clock.Now.AddSeconds(10);
        await Run(svc);
        Assert.Equal((false, false, false, false), svc.EntriesForTests("B"));
        Assert.Equal((false, false, false, false), svc.EntriesForTests("C"));
        Assert.Equal((true, true, false, false), svc.EntriesForTests("A"));
        Assert.Equal(3, links.Opens);
        Assert.Equal(1, links.Live);   // B's connection is closed
    }

    /// <summary>S35 (GR-4): the same server string in two connection records (any case, any surrounding spaces) is sampled
    /// once per tick, through the FIRST record.</summary>
    [Fact]
    public async Task S35_the_same_server_in_two_records_is_sampled_once_first_record_wins()
    {
        var (svc, store, _, clock, links) = Make("SRV");
        var first = new ServerConnection { ServerNames = "SRV" };
        var second = new ServerConnection { ServerNames = "srv" };
        svc.ServersForTests = () => new[] { (first, "SRV"), (second, "srv"), (first, " SRV ") };
        var sampled = new ConcurrentQueue<string>();
        svc.SampleForTests = (server, _) => { sampled.Enqueue(server); return Task.FromResult(Good(clock.Now)); };
        for (var i = 0; i < 3; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        Assert.Equal(new[] { "SRV", "SRV", "SRV" }, sampled.ToArray());
        var opened = Assert.Single(links.Opened);
        Assert.Same(first, opened.Conn);
        clock.Now = H.AddHours(1).AddSeconds(5);
        await Run(svc);
        Assert.Equal(3, HourRow(store, "SRV", H).Samples);
    }

    /// <summary>S10f (GR-6, SB-6): a host that STOPS mid-hour writes no row for the hour in progress, even if a tick runs
    /// after the stop; its held connection is closed.</summary>
    [Fact]
    public async Task S10f_a_host_that_stops_mid_hour_writes_no_row_for_that_hour()
    {
        var (svc, store, _, clock, links) = Make("SRV");
        svc.SampleForTests = (_, _) => Task.FromResult(Good(clock.Now));
        for (var i = 0; i < 3; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        svc.Stop();
        Assert.Equal(0, links.Live);
        clock.Now = H.AddHours(1).AddSeconds(5);
        await Run(svc);
        var read = store.TryGetOwnImpactHours("SRV", H, H);
        Assert.False(read.CouldNotRead);
        Assert.Empty(read.Value);
    }

    /// <summary>S10f (GR-6, SB-6): a host that DEFERS mid-hour and does not resume in that hour writes no row for it.</summary>
    [Fact]
    public async Task S10f_a_host_that_defers_mid_hour_writes_no_row_for_that_hour()
    {
        var (svc, store, _, clock, _) = Make("SRV");
        svc.SampleForTests = (_, _) => Task.FromResult(Good(clock.Now));
        for (var i = 0; i < 3; i++, clock.Now = clock.Now.AddSeconds(10)) await Run(svc);
        svc.OnDeferred();
        clock.Now = H.AddHours(1).AddSeconds(5);
        await Run(svc);
        var read = store.TryGetOwnImpactHours("SRV", H, H);
        Assert.False(read.CouldNotRead);
        Assert.Empty(read.Value);
    }

    /// <summary>I3, C2-08: the sampler's connection: the record's own string for ONE server in master, named
    /// SQLTriage-OwnImpact, not pooled, Connect Timeout 5.</summary>
    [Fact]
    public void The_sampler_connection_is_named_unpooled_and_times_out_in_5_s()
    {
        var conn = new ServerConnection { ServerNames = @"tcp:db01,1433", UseWindowsAuthentication = true, TrustServerCertificate = true };
        var b = new SqlConnectionStringBuilder(OwnImpactCollectorService.ConnectionStringFor(conn, @"tcp:db01,1433"));
        Assert.Equal("SQLTriage-OwnImpact", b.ApplicationName);
        Assert.False(b.Pooling);
        Assert.Equal(5, b.ConnectTimeout);
        Assert.Equal(@"tcp:db01,1433", b.DataSource);
        Assert.Equal("master", b.InitialCatalog);
        Assert.Equal(5, OwnImpactCollectorService.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(60), OwnImpactCollectorService.RetryAfterFailure);
        Assert.Equal(TimeSpan.FromHours(1), OwnImpactCollectorService.RetryAfterStandingReason);
    }

    /// <summary>The batch reader: result set 1 alone (a standing answer) and all four sets (a measurable server).</summary>
    [Fact]
    public async Task The_sample_reader_maps_set_1_alone_and_all_four_sets()
    {
        static DataTable Set1(int ee, object major, int can)
        {
            var t = new DataTable();
            t.Columns.Add("engine_edition", typeof(int));
            t.Columns.Add("major", typeof(int));
            t.Columns.Add("now_utc", typeof(DateTime));
            t.Columns.Add("can_read", typeof(int));
            t.Rows.Add(ee, major, new DateTime(2026, 11, 23, 6, 5, 7, DateTimeKind.Unspecified), can);
            return t;
        }

        var alone = await OwnImpactCollectorService.MapSampleAsync(new DataTableReader(Set1(5, 12, 1)), CancellationToken.None);
        Assert.False(alone.SetsRead);
        Assert.Equal(5, alone.EngineEdition);
        Assert.Equal(DateTimeKind.Utc, alone.NowUtc.Kind);
        Assert.Equal(OwnImpactMath.ReasonAzureSqlDatabase, OwnImpactMath.StandingReason(alone.EngineEdition, alone.Major, alone.CanRead));

        var nullMajor = await OwnImpactCollectorService.MapSampleAsync(new DataTableReader(Set1(3, DBNull.Value, 0)), CancellationToken.None);
        Assert.Null(nullMajor.Major);
        Assert.False(nullMajor.CanRead);

        var cpu = new DataTable();
        cpu.Columns.Add("sched_cpu_ms", typeof(long));
        cpu.Columns.Add("process_cpu_ms", typeof(long));
        cpu.Columns.Add("sqlserver_start_time", typeof(DateTime));
        cpu.Columns.Add("cpu_count", typeof(int));
        cpu.Rows.Add(111_362_958L, 69_412_937L, Start0, 8);
        var sessions = new DataTable();
        foreach (var (name, type) in new[] { ("session_id", typeof(short)), ("login_time", typeof(DateTime)), ("host_name", typeof(string)),
                     ("host_process_id", typeof(int)), ("program_name", typeof(string)), ("cpu_time", typeof(long)), ("logical_reads", typeof(long)),
                     ("total_elapsed_time", typeof(long)), ("tempdb_pages", typeof(long)), ("granted_kb", typeof(long)), ("most_recent_sql_handle", typeof(byte[])) })
            sessions.Columns.Add(name, type);
        sessions.Rows.Add((short)52, Login0, "MSI", 9600, "SQLTriage", 16L, 212L, 9L, 8L, DBNull.Value, new byte[] { 2, 0, 0, 1 });
        sessions.Rows.Add((short)82, Login0, DBNull.Value, DBNull.Value, "SQLTriage-HealthCheck", 0L, 0L, 1L, 0L, 1024L, DBNull.Value);
        var requests = new DataTable();
        requests.Columns.Add("session_id", typeof(short));
        requests.Columns.Add("sql_handle", typeof(byte[]));
        requests.Columns.Add("statement_start_offset", typeof(int));
        requests.Columns.Add("statement_end_offset", typeof(int));
        requests.Columns.Add("cpu_time", typeof(long));
        requests.Rows.Add((short)52, new byte[] { 2, 0, 0, 9 }, 0, -1, 3L);

        var all = await OwnImpactCollectorService.MapSampleAsync(new DataTableReader(new[] { Set1(3, 17, 1), cpu, sessions, requests }), CancellationToken.None);
        Assert.True(all.SetsRead);
        Assert.Null(OwnImpactMath.StandingReason(all.EngineEdition, all.Major, all.CanRead));
        Assert.Equal(111_362_958L, all.SchedCpuMs);
        Assert.Equal(69_412_937L, all.ProcessCpuMs);
        Assert.Equal(Start0, all.StartTime);
        Assert.Equal(8, all.CpuCount);   // SB-11
        Assert.Null(alone.CpuCount);
        Assert.Equal(2, all.Sessions.Count);
        Assert.Equal(new OwnImpactSessionRow(52, Login0, "MSI", 9600, "SQLTriage", 16, 212, 9, 8, null, all.Sessions[0].RecentHandle), all.Sessions[0]);
        Assert.Equal(new byte[] { 2, 0, 0, 1 }, all.Sessions[0].RecentHandle);
        Assert.Null(all.Sessions[1].HostName);
        Assert.Null(all.Sessions[1].HostProcessId);
        Assert.Equal(1024L, all.Sessions[1].GrantedKb);
        Assert.Null(all.Sessions[1].RecentHandle);
        var req = Assert.Single(all.Requests);
        Assert.Equal(52, req.SessionId);
        Assert.Equal(new byte[] { 2, 0, 0, 9 }, req.SqlHandle);
    }
}
