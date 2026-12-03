/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
/// Lane resource-history-capture, shape rows E1, S1 and S2 (brief section 5) on <see cref="ResourceHistoryCollectorService"/>.
/// The servers and the batch are the class's own seams (the house pattern, BlockingDeadlockReadGateTests), so no server is
/// contacted; the batch a seam returns is the REAL `.` records of <see cref="CpuRingRecordTests"/>. The store is a scratch
/// governance-history.db.
/// </summary>
public sealed class ResourceHistoryCollectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rhc-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    public ResourceHistoryCollectorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Lines : ILogger<ResourceHistoryCollectorService>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Enqueue((logLevel, formatter(state, exception)));
    }

    private (ResourceHistoryCollectorService Svc, HistoricalPerformanceService Store, Lines Log) Make(params string[] servers)
    {
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance,
            dbPath: Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db"));
        _owned.Add(store);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        var log = new Lines();
        var conn = new ServerConnection { ServerNames = string.Join(",", servers) };
        var svc = new ResourceHistoryCollectorService(log, manager, store)
        {
            CommunityBuildForTests = false,
            ServersForTests = () => conn.GetServerList().Select(s => (conn, s)),
            // Step 4c: a tick sends the drive batch first. The default seam answers with a drive read that found no file,
            // five minutes after the last one, so no test here contacts a server; the drive tests set their own.
            ReadDriveBatchForTests = (_, _, _, _) => Task.FromResult(QuietDrive()),
        };
        _owned.Add(svc);
        return (svc, store, log);
    }

    private int _driveReads;

    /// <summary>Step 4c: a drive batch that answered and found no file. Its server clock is years past the CPU batches'
    /// (which carry the recorded DotUtcNow), so on every tick of the tests written before step 4c the CPU read is due.</summary>
    private DriveBatch QuietDrive() => Drive(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(5 * Interlocked.Increment(ref _driveReads)));

    private static DriveBatch Drive(DateTime utc, IReadOnlyList<LiveFileCounters>? files = null, IReadOnlyList<LiveVolRow>? vols = null,
        LiveTileReadStatus io = LiveTileReadStatus.Read, LiveTileReadStatus vol = LiveTileReadStatus.Read, int? ioError = null) =>
        new(utc, null, DotRun, io, ioError, vol, null, 0, 1, files ?? Array.Empty<LiveFileCounters>(), vols ?? Array.Empty<LiveVolRow>());

    /// <summary>A run id as statement 1 of the batch builds it (sqlserver_start_time, 126 style | its ms_ticks).</summary>
    private const string DotRun = "2026-11-17T02:14:31.120|11327";

    /// <summary>The real `.` batch (two records), shifted forward by <paramref name="minutes"/> as a later read would see it;
    /// <paramref name="clockStepSeconds"/> moves only the server's clock (ms_ticks and the ring unchanged).</summary>
    private static CpuRingBatch DotBatch(int minutes = 0, int clockStepSeconds = 0) => new(
        CpuRingRecordTests.DotUtcNow.AddMinutes(minutes).AddSeconds(clockStepSeconds), CpuRingRecordTests.DotMsTicks + minutes * 60_000L, false, DotRun,
        new (long, string?)[]
        {
            (CpuRingRecordTests.Dot2602Timestamp, CpuRingRecordTests.Dot2602),
            (CpuRingRecordTests.Dot2601Timestamp, CpuRingRecordTests.Dot2601),
        });

    private static async Task Run(ResourceHistoryCollectorService svc)
    {
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");
        try { await svc.CollectAllAsync(CancellationToken.None); }
        finally { HostRole.StatusForTests.Value = null; }
    }

    private static long Rows(HistoricalPerformanceService store, string server)
        => store.TryGetCpuHistory(server, CpuRingRecordTests.DotUtcNow.AddDays(-6), CpuRingRecordTests.DotUtcNow.AddDays(1)).Value.Sum(p => p.Samples);

    /// <summary>E1: a refused or failing batch stores no row and logs ONE line per server per CHANGE of state, not per read;
    /// the other server is still collected on every run; a server that answers again says so once.</summary>
    [Fact]
    public async Task E1_a_failing_server_logs_once_per_change_and_the_others_still_collect()
    {
        var (svc, store, log) = Make("BAD", "GOOD");
        var failure = (Exception)new InvalidOperationException("planted: VIEW SERVER STATE denied");
        svc.ReadBatchForTests = (_, server, _) => server == "BAD" ? Task.FromException<CpuRingBatch>(failure) : Task.FromResult(DotBatch());

        for (var i = 0; i < 3; i++) await Run(svc);
        Assert.Equal(2, Rows(store, "GOOD"));
        Assert.Equal(0, Rows(store, "BAD"));
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("BAD", StringComparison.Ordinal));

        failure = new TimeoutException("planted: timeout");
        await Run(svc);
        await Run(svc);
        Assert.Equal(2, log.All.Count(l => l.Level == LogLevel.Warning && l.Text.Contains("BAD", StringComparison.Ordinal)));

        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(DotBatch());
        await Run(svc);
        await Run(svc);
        Assert.Single(log.All, l => l.Level == LogLevel.Information && l.Text.Contains("reads BAD again", StringComparison.Ordinal));
        Assert.Equal(2, Rows(store, "BAD"));
        Assert.DoesNotContain(log.All, l => l.Level >= LogLevel.Warning && l.Text.Contains("GOOD", StringComparison.Ordinal));
    }

    /// <summary>C3 through the collector: a just-restarted server sends no ring rows; no row, no log line at all.</summary>
    [Fact]
    public async Task C3_no_ring_rows_store_nothing_and_say_nothing()
    {
        var (svc, store, log) = Make("FRESH");
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(new CpuRingBatch(DateTime.UtcNow, 1000, false, DotRun, Array.Empty<(long, string?)>()));
        await Run(svc);
        Assert.Equal(0, Rows(store, "FRESH"));
        Assert.Empty(log.All);
    }

    /// <summary>C4/C12 through the collector: a second run over the same records, a minute later, adds nothing.</summary>
    [Fact]
    public async Task A_second_read_of_the_same_ring_adds_nothing()
    {
        var (svc, store, _) = Make("SRV");
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(DotBatch());
        await Run(svc);
        var outcome = await svc.CollectServerAsync(new ServerConnection { ServerNames = "SRV" }, "SRV", CancellationToken.None);
        Assert.Equal(0, outcome.Written);
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(DotBatch(minutes: 1));   // the same two records, read 60 s later
        outcome = await svc.CollectServerAsync(new ServerConnection { ServerNames = "SRV" }, "SRV", CancellationToken.None);
        Assert.Equal(0, outcome.Written);
        Assert.Equal(2, Rows(store, "SRV"));
    }

    /// <summary>C13 through the collector (gate round 1, G1): the batch's run id reaches the store's mark, so a second read
    /// of the same ring whose server clock stepped 300 s forward stores nothing twice.</summary>
    [Fact]
    public async Task C13_a_server_clock_stepped_forward_stores_nothing_twice()
    {
        var (svc, store, _) = Make("SRV");
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(DotBatch());
        await Run(svc);
        Assert.Equal(2, Rows(store, "SRV"));
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(DotBatch(clockStepSeconds: 300));
        var outcome = await svc.CollectServerAsync(new ServerConnection { ServerNames = "SRV" }, "SRV", CancellationToken.None);
        Assert.Equal(2, outcome.Records);
        Assert.Equal(0, outcome.Written);
        Assert.Equal(2, Rows(store, "SRV"));
    }

    /// <summary>G4 of gate round 1 (C5 and the run id): the batch reader keeps the SERVER's clock, ms_ticks and Linux flag
    /// from statement 1, the run id (null when NULL or empty, C16), and the ring rows with a NULL record text as null. The
    /// reader is a DataTableReader over the two result sets' shapes; mutant g03 (the app's clock) turns this red.</summary>
    [Fact]
    public async Task The_batch_reader_keeps_the_servers_clock_ticks_platform_and_run_id()
    {
        static DataTableReader Reader(DateTime utc, long msTicks, int linux, object runId, params (long T, string? R)[] rows)
        {
            var info = new DataTable();
            info.Columns.Add("utc", typeof(DateTime));
            info.Columns.Add("ms_ticks", typeof(long));
            info.Columns.Add("linux", typeof(int));
            info.Columns.Add("run", typeof(string));
            info.Rows.Add(utc, msTicks, linux, runId);
            var ring = new DataTable();
            ring.Columns.Add("timestamp", typeof(long));
            ring.Columns.Add("record", typeof(string));
            foreach (var (t, r) in rows) ring.Rows.Add(t, (object?)r ?? DBNull.Value);
            return new DataTableReader(new[] { info, ring });
        }
        var fixedClock = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var batch = await ResourceHistoryCollectorService.MapBatchAsync(
            Reader(fixedClock, 987_654_321L, 1, DotRun, (987_600_000L, CpuRingRecordTests.Dot2602), (987_540_000L, null)), CancellationToken.None);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), batch.UtcNow);
        Assert.Equal(DateTimeKind.Utc, batch.UtcNow.Kind);
        Assert.Equal(987_654_321L, batch.MsTicks);
        Assert.True(batch.IsLinux);
        Assert.Equal(DotRun, batch.RunId);
        Assert.Equal<(long, string?)>(new (long, string?)[] { (987_600_000L, CpuRingRecordTests.Dot2602), (987_540_000L, null) }, batch.Rows);

        foreach (var noRun in new object[] { DBNull.Value, "" })
        {
            var b = await ResourceHistoryCollectorService.MapBatchAsync(Reader(fixedClock, 5L, 0, noRun), CancellationToken.None);
            Assert.Null(b.RunId);
            Assert.False(b.IsLinux);
            Assert.Empty(b.Rows);
        }
    }

    /// <summary>S2 (R5, INV-N1): a community build with "Watch my servers" off sends no batch and stores nothing; the same
    /// service in a full build reads.</summary>
    [Fact]
    public async Task S2_community_build_with_the_switch_off_sends_no_batch()
    {
        var (svc, store, _) = Make("SRV");
        var calls = 0;
        svc.ReadBatchForTests = (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult(DotBatch()); };
        svc.CommunityBuildForTests = true;   // no AlertDefinitionService: the community switch fails closed
        Assert.False(svc.MayRunNow);
        await Run(svc);
        Assert.Equal(0, calls);
        Assert.Equal(0, Rows(store, "SRV"));

        svc.CommunityBuildForTests = false;
        await Run(svc);
        Assert.Equal(1, calls);
    }

    /// <summary>S1: a process that lives under one period still collects: the start read runs about 2 minutes after Start,
    /// never one period later. Driven with the start delay shortened by its seam; the period stays the 60-minute default.</summary>
    [Fact]
    public async Task S1_the_start_read_runs_before_the_first_period()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), ResourceHistoryCollectorService.StartDelay);
        Assert.True(ResourceHistoryCollectorService.StartDelay < TimeSpan.FromMinutes(ResourceHistoryCollectorService.CpuReadFloorMinutes));

        var (svc, store, _) = Make("SRV");
        Assert.Equal(TimeSpan.FromMinutes(5), svc.LiveTickInterval);    // step 4c: the loop's tick is the drive period
        Assert.Equal(TimeSpan.FromMinutes(60), svc.CpuReadInterval);   // and the CPU read runs on the tick when it is due
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.StartDelayForTests = TimeSpan.FromMilliseconds(100);
        svc.ReadBatchForTests = (_, _, _) => { read.TrySetResult(); return Task.FromResult(DotBatch()); };
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");
        try
        {
            svc.Start();
            var done = await Task.WhenAny(read.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(done == read.Task, "the start read did not run within 30 s of Start");
            for (var i = 0; i < 100 && Rows(store, "SRV") < 2; i++) await Task.Delay(100);
        }
        finally
        {
            svc.Stop();
            HostRole.StatusForTests.Value = null;
        }
        Assert.Equal(2, Rows(store, "SRV"));
    }

    // ── Step 4c (lane live-timeline-drive-capture-4c): the tick, the CPU due rule and the drive read ──

    private static readonly DateTime Tick0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>A CPU batch whose server clock is <paramref name="utc"/> (the real `.` records).</summary>
    private static CpuRingBatch CpuAt(DateTime utc, bool rows = true) => new(utc, CpuRingRecordTests.DotMsTicks, false, DotRun,
        rows ? new (long, string?)[] { (CpuRingRecordTests.Dot2602Timestamp, CpuRingRecordTests.Dot2602), (CpuRingRecordTests.Dot2601Timestamp, CpuRingRecordTests.Dot2601) }
             : Array.Empty<(long, string?)>());

    /// <summary>S20 (design ruling C2-9): ONE rule of how many ticks lie between two CPU reads. Rows: CPU minutes, drive
    /// minutes, the interval the read runs at.</summary>
    [Theory]
    [InlineData(60, 5, 60)]
    [InlineData(60, 1, 60)]
    [InlineData(60, 60, 60)]
    [InlineData(7, 5, 10)]       // rounded up to whole ticks
    [InlineData(5, 60, 60)]      // never under one tick
    [InlineData(240, 55, 220)]   // 275 would pass the ring's 256 minutes: capped at the last tick inside 250
    [InlineData(240, 60, 240)]
    public void S20_the_cpu_read_runs_every_whole_number_of_ticks_inside_the_ring(int cpuMinutes, int driveMinutes, int runsEveryMinutes)
    {
        var tick = TimeSpan.FromMinutes(driveMinutes);
        var ticks = ResourceHistoryCollectorService.CpuTicksPerRead(TimeSpan.FromMinutes(cpuMinutes), tick);
        Assert.Equal(TimeSpan.FromMinutes(runsEveryMinutes), TimeSpan.FromTicks(tick.Ticks * ticks));
    }

    /// <summary>S20: the CPU read is due with no stored read, at the interval minus 30 s of timer slack, when one more tick
    /// would pass the ring's reach, and when the stored time lies in the future; else it is skipped.</summary>
    [Fact]
    public void S20_the_cpu_due_rule()
    {
        var hour = TimeSpan.FromMinutes(60);
        var five = TimeSpan.FromMinutes(5);
        Assert.True(ResourceHistoryCollectorService.CpuDue(null, Tick0, hour, five));
        Assert.True(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(59).AddSeconds(40), hour, five));
        Assert.False(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(59).AddSeconds(20), hour, five));
        Assert.False(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(30), hour, five));
        Assert.True(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(60), hour, five));
        // 240 and 60: a throttled read at 237 minutes must not wait for 297.
        Assert.True(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(237), TimeSpan.FromMinutes(240), hour));
        Assert.False(ResourceHistoryCollectorService.CpuDue(Tick0, Tick0.AddMinutes(180), TimeSpan.FromMinutes(240), hour));
        Assert.True(ResourceHistoryCollectorService.CpuDue(Tick0.AddMinutes(10), Tick0, hour, five));   // the server's clock went back
    }

    /// <summary>S30, S31 and C1-5: per server per tick the drive batch goes FIRST and its clock is "now"; the CPU batch
    /// follows only when due. A CPU batch that answered with no new sample still counts (the next is an hour later); one
    /// that failed is retried on the next tick.</summary>
    [Fact]
    public async Task S30_S31_a_tick_sends_the_drive_batch_first_and_the_cpu_batch_only_when_due()
    {
        var (svc, _, _) = Make("SRV");
        var now = Tick0;
        var sent = new List<string>();
        Exception? cpuFails = null;
        var cpuRows = true;
        svc.ReadDriveBatchForTests = (_, _, _, _) => { sent.Add("drive"); return Task.FromResult(Drive(now)); };
        svc.ReadBatchForTests = (_, _, _) => { sent.Add("cpu"); return cpuFails != null ? Task.FromException<CpuRingBatch>(cpuFails) : Task.FromResult(CpuAt(now, cpuRows)); };

        async Task<string> Tick(double minute) { sent.Clear(); now = Tick0.AddMinutes(minute); await Run(svc); return string.Join(",", sent); }

        cpuFails = new TimeoutException("planted");
        Assert.Equal("drive,cpu", await Tick(0));        // no stored CPU read: due
        Assert.Equal("drive,cpu", await Tick(5));        // the CPU batch failed: retried on the next tick
        cpuFails = null;
        cpuRows = false;
        Assert.Equal("drive,cpu", await Tick(10));       // answered, with no sample at all
        Assert.Equal("drive", await Tick(15));           // S30: so it is NOT due again five minutes later
        Assert.Equal("drive", await Tick(65));
        cpuRows = true;
        Assert.Equal("drive,cpu", await Tick(69.7));     // S31: 59 min 42 s after the read at minute 10: inside the 30 s slack
        Assert.Equal("drive", await Tick(75));
    }

    /// <summary>S20f (C2-21): a tick whose drive batch threw has no server clock, so the CPU read is judged on the app's
    /// clock against the app-clock stamp of the last CPU read; the CPU read still runs when due.</summary>
    [Fact]
    public async Task S20f_when_the_drive_batch_throws_the_cpu_read_is_judged_on_the_app_clock()
    {
        var (svc, store, _) = Make("SRV");
        var app = new DateTime(2026, 12, 1, 23, 0, 0, DateTimeKind.Utc);   // the app's clock: 13 hours from the server's
        var cpuReads = 0;
        svc.AppUtcNowForTests = () => app;
        svc.ReadDriveBatchForTests = (_, _, _, _) => Task.FromException<DriveBatch>(new TimeoutException("planted"));
        svc.ReadBatchForTests = (_, _, _) => { cpuReads++; return Task.FromResult(CpuAt(Tick0)); };

        await Run(svc);
        Assert.Equal(1, cpuReads);                                         // drive failed, CPU due: the CPU read runs
        Assert.Equal((DateTime?)app, store.ReadDriveServerState("SRV").CpuReadAppUtc);
        app = app.AddMinutes(5);
        await Run(svc);
        Assert.Equal(1, cpuReads);                                         // five app minutes later: not due
        app = app.AddMinutes(55);
        await Run(svc);
        Assert.Equal(2, cpuReads);
    }

    private static readonly LiveVolRow[] OneDrive = { new(5, 1, "ROWS", @"C:\DATA", true, "vol", @"C:\", null, 500_000, 200_000) };
    private static LiveFileCounters[] OneFile(long reads) => new[] { new LiveFileCounters(5, 1, reads, reads, reads * 8192, reads * 8192, reads * 2, reads * 2, 7000) };

    private static IReadOnlyList<string> DriveVolumesOf(HistoricalPerformanceService store, string server) =>
        store.TryGetDriveVolumes(server, Tick0.AddDays(-1), Tick0.AddDays(1)).Value.Volumes;

    /// <summary>E1's drive twin (C2-18) and I1: a drive batch that throws stores NO row and logs ONE Warning per server per
    /// change of reason, beside a CPU read that keeps working without a line; a server that answers again says so once.</summary>
    [Fact]
    public async Task E1_a_failing_drive_read_logs_once_per_change_and_stores_no_row()
    {
        var (svc, store, log) = Make("BAD", "GOOD");
        var now = Tick0;
        var reads = 100L;
        Exception? failure = new InvalidOperationException("planted: connection refused");
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(CpuAt(now));
        svc.ReadDriveBatchForTests = (_, server, _, _) => server == "BAD" && failure != null
            ? Task.FromException<DriveBatch>(failure)
            : Task.FromResult(Drive(now, OneFile(reads), OneDrive));

        async Task Tick() { now = now.AddMinutes(5); reads += 10; await Run(svc); }
        for (var i = 0; i < 3; i++) await Tick();
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("Drive history cannot read BAD", StringComparison.Ordinal));
        Assert.Empty(DriveVolumesOf(store, "BAD"));                        // could not read is never a zero row
        Assert.Single(DriveVolumesOf(store, "GOOD"));
        Assert.DoesNotContain(log.All, l => l.Text.Contains("CPU history cannot read", StringComparison.Ordinal));

        failure = new TimeoutException("planted: timeout");
        await Tick();
        await Tick();
        Assert.Equal(2, log.All.Count(l => l.Level == LogLevel.Warning && l.Text.Contains("Drive history cannot read BAD", StringComparison.Ordinal)));

        failure = null;
        for (var i = 0; i < 3; i++) await Tick();
        Assert.Single(log.All, l => l.Level == LogLevel.Information && l.Text.Contains("Drive history reads BAD again", StringComparison.Ordinal));
        Assert.Single(DriveVolumesOf(store, "BAD"));
        Assert.DoesNotContain(log.All, l => l.Level >= LogLevel.Warning && l.Text.Contains("GOOD", StringComparison.Ordinal));
    }

    /// <summary>S14 through the collector (I1): io_status 2 (the login lacks VIEW SERVER STATE) writes no row, keeps the
    /// baselines and logs once with the error number; S14b: vol_status 4 logs once as "not permitted".</summary>
    [Fact]
    public async Task S14_a_refused_io_read_stores_no_row_and_is_logged_once_with_its_error_number()
    {
        var (svc, store, log) = Make("SRV");
        var now = Tick0;
        var io = LiveTileReadStatus.Read;
        var vol = LiveTileReadStatus.Read;
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(CpuAt(now));
        svc.ReadDriveBatchForTests = (_, _, _, _) => Task.FromResult(io == LiveTileReadStatus.Read
            ? Drive(now, OneFile(100 + (long)(now - Tick0).TotalMinutes), vol == LiveTileReadStatus.Read ? OneDrive : null, vol: vol)
            : Drive(now, null, OneDrive, io: io, ioError: 300));
        async Task Tick() { now = now.AddMinutes(5); await Run(svc); }

        await Tick();
        io = LiveTileReadStatus.Failed;
        await Tick();
        await Tick();
        Assert.Empty(DriveVolumesOf(store, "SRV"));
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("Drive history cannot read SRV (SQL error 300)", StringComparison.Ordinal));
        io = LiveTileReadStatus.Read;
        await Tick();                                                       // one row covering the 15 minutes since the last good read
        Assert.Single(DriveVolumesOf(store, "SRV"));
        Assert.Equal(15, store.TryGetDriveHistory("SRV", @"C:\", Tick0.AddDays(-1), Tick0.AddDays(1)).Value.Single().Reads);

        vol = LiveTileReadStatus.NotPermitted;
        await Tick();
        await Tick();
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("Drive history cannot read SRV (not permitted)", StringComparison.Ordinal));
        Assert.Equal((int?)4, store.TryGetDriveVolumes("SRV", Tick0.AddDays(-1), Tick0.AddDays(1)).Value.VolStatus);
    }

    /// <summary>S16b (C2-20): a span over 3 x the period restarts the baselines, writes no row and says so ONCE, at
    /// Information, until a row is written again.</summary>
    [Fact]
    public async Task S16b_a_gap_over_three_periods_is_logged_once_and_writes_no_row()
    {
        var (svc, store, log) = Make("SRV");
        var now = Tick0;
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(CpuAt(now));
        svc.ReadDriveBatchForTests = (_, _, _, _) => Task.FromResult(Drive(now, OneFile(100 + (long)(now - Tick0).TotalMinutes), OneDrive));
        await Run(svc);
        now = Tick0.AddMinutes(16);      // 960 s, over the 900 s limit of the 5-minute default
        await Run(svc);
        now = Tick0.AddMinutes(40);      // again over it
        await Run(svc);
        Assert.Empty(DriveVolumesOf(store, "SRV"));
        var line = Assert.Single(log.All, l => l.Text.Contains("Drive history for SRV restarted", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("960 s since the last read, over the 900 s limit", line.Text, StringComparison.Ordinal);
        now = Tick0.AddMinutes(45);
        await Run(svc);
        Assert.Equal(5, store.TryGetDriveHistory("SRV", @"C:\", Tick0.AddDays(-1), Tick0.AddDays(1)).Value.Single().Reads);
    }

    /// <summary>C2-2: the cursor the store holds is the @vol_skip the next drive batch is sent.</summary>
    [Fact]
    public async Task The_stored_cursor_is_sent_as_vol_skip()
    {
        var (svc, _, _) = Make("SRV");
        var now = Tick0;
        var sent = new List<int>();
        var vols = Enumerable.Range(0, 10).Select(i => new LiveVolRow(30 + i, 1, "ROWS", $@"E:\F{i}", true, "vol", @"E:\", null, 1, 1)).ToArray();
        svc.ReadBatchForTests = (_, _, _) => Task.FromResult(CpuAt(now));
        svc.ReadDriveBatchForTests = (_, _, skip, _) => { sent.Add(skip); return Task.FromResult(Drive(now, null, vols)); };
        for (var i = 0; i < 3; i++) { now = now.AddMinutes(5); await Run(svc); }
        Assert.Equal(new[] { 0, 8, 6 }, sent);
    }
}
