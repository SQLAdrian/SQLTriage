/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// D1 (lane collector-cadence-and-report, CC5; Adrian 2026-11-17 "Stricter", Q2 "Accept hourly"). The background deadlock
/// read runs inside the blocking tick, but only on the first tick after start and then when Blocking:DeadlockReadMinutes of
/// WALL time have passed. Decided once per tick, before the server loop: a due tick reads every server, a tick that is not
/// due reads none, the blocking chain is read on every tick, a tick the gate stops reads nothing and moves no clock, and the
/// clock is set after the attempt even when the read throws. The clock is injected (BlockingForensicsService.UtcNowForTests),
/// and the captures are the class's own seams, so no server is contacted.
/// </summary>
public sealed class BlockingDeadlockReadGateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bdrg-" + Guid.NewGuid().ToString("N"));
    private readonly List<BlockingHistoryService> _histories = new();

    public BlockingDeadlockReadGateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var h in _histories) { try { h.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Probe
    {
        public DateTime Now = new(2026, 11, 19, 10, 0, 0, DateTimeKind.Utc);
        public int Blocking;
        public int Deadlocks;
        public bool DeadlockThrows;
        public readonly List<string> DeadlockServers = new();
        public string[]? Only;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private BlockingForensicsService Make(Probe probe, IConfiguration? configuration = null, int servers = 3,
        ServerConnection? registered = null, OwnImpactGovernor? ownImpact = null)
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"server-connections-{Guid.NewGuid():N}.json"));
        if (registered is not null) Assert.True(manager.AddConnection(registered).Succeeded, "the scratch server was not registered");
        var history = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, $"bh-{Guid.NewGuid():N}.db"));
        _histories.Add(history);
        var conn = new ServerConnection { ServerNames = string.Join(",", Enumerable.Range(1, servers).Select(i => $"SRV{i}")) };
        return new BlockingForensicsService(NullLogger<BlockingForensicsService>.Instance, manager, history, configuration, ownImpact: ownImpact)
        {
            CommunityBuildForTests = false,
            UtcNowForTests = () => probe.Now,
            ServersForTests = () => (probe.Only ?? conn.GetServerList().ToArray()).Select(s => (conn, s)),
            BlockingCaptureForTests = (_, _, _) => { probe.Blocking++; return Task.CompletedTask; },
            DeadlockCaptureForTests = (_, server, _) =>
            {
                probe.Deadlocks++;
                probe.DeadlockServers.Add(server);
                return probe.DeadlockThrows ? throw new TimeoutException("planted .xel timeout") : Task.CompletedTask;
            },
        };
    }

    private static async Task Tick(BlockingForensicsService svc, Probe probe, TimeSpan after)
    {
        probe.Now += after;
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "test: no host");
        try { await svc.CollectAllAsync(CancellationToken.None); }
        finally { HostRole.StatusForTests.Value = null; }
    }

    /// <summary>D9 + D11: the first tick reads deadlocks on all three servers; ticks inside the hour read none while the
    /// blocking chain is read every tick; the tick at 60 minutes reads all three again.</summary>
    [Fact]
    public async Task A_due_tick_reads_every_server_and_a_tick_inside_the_hour_reads_none()
    {
        var p = new Probe();
        var svc = Make(p);
        Assert.Equal(TimeSpan.FromMinutes(60), svc.DeadlockReadInterval);

        await Tick(svc, p, TimeSpan.Zero);
        Assert.Equal((3, 3), (p.Blocking, p.Deadlocks));

        for (var minute = 1; minute < 60; minute++) await Tick(svc, p, TimeSpan.FromMinutes(1));
        Assert.Equal(3 * 60, p.Blocking);
        Assert.Equal(3, p.Deadlocks);

        await Tick(svc, p, TimeSpan.FromMinutes(1));
        Assert.Equal(6, p.Deadlocks);
    }

    /// <summary>D8: a read that throws (the .xel timeout the live log showed 57 times a day) still sets the clock, so the
    /// next tick does not try again.</summary>
    [Fact]
    public async Task A_read_that_throws_still_moves_the_clock()
    {
        var p = new Probe { DeadlockThrows = true };
        var svc = Make(p);
        await Tick(svc, p, TimeSpan.Zero);
        Assert.Equal(3, p.Deadlocks);
        await Tick(svc, p, TimeSpan.FromMinutes(1));
        Assert.Equal(3, p.Deadlocks);
    }

    /// <summary>D12: a tick the gate stops (community build, switch off) reads nothing and leaves the clock alone, so the
    /// first allowed tick reads.</summary>
    [Fact]
    public async Task A_tick_the_gate_stops_reads_nothing_and_the_first_allowed_tick_reads()
    {
        var p = new Probe();
        var svc = Make(p);
        svc.CommunityBuildForTests = true;   // no AlertDefinitionService: the community switch fails closed
        await Tick(svc, p, TimeSpan.Zero);
        await Tick(svc, p, TimeSpan.FromMinutes(1));
        Assert.Equal((0, 0), (p.Blocking, p.Deadlocks));
        Assert.True(svc.DeadlockReadDue(p.Now), "a stopped tick must not move the clock");

        svc.CommunityBuildForTests = false;
        await Tick(svc, p, TimeSpan.FromMinutes(1));
        Assert.Equal(3, p.Deadlocks);
    }

    /// <summary>K5: Blocking:CollectSeconds 15 makes the blocking chain run every 15 s; the deadlock read is still hourly,
    /// because the gate reads wall time, not a tick count.</summary>
    [Fact]
    public async Task A_faster_blocking_tick_leaves_the_deadlock_read_hourly()
    {
        var p = new Probe();
        var svc = Make(p, Config(("Blocking:CollectSeconds", "15")), servers: 1);
        Assert.Equal(TimeSpan.FromSeconds(15), svc.LiveTickInterval);
        Assert.Equal(TimeSpan.FromMinutes(60), svc.DeadlockReadInterval);
        await Tick(svc, p, TimeSpan.Zero);
        for (var i = 1; i < 240; i++) await Tick(svc, p, TimeSpan.FromSeconds(15));
        Assert.Equal(240, p.Blocking);
        Assert.Equal(1, p.Deadlocks);
        await Tick(svc, p, TimeSpan.FromSeconds(15));
        Assert.Equal(2, p.Deadlocks);
    }

    /// <summary>K6: a deadlock period shorter than the blocking tick reads on every tick, and the effective period the
    /// page and the report show is the tick's.</summary>
    [Fact]
    public async Task A_deadlock_period_under_the_tick_reads_every_tick()
    {
        var p = new Probe();
        var svc = Make(p, Config(("Blocking:CollectSeconds", "600"), ("Blocking:DeadlockReadMinutes", "5")), servers: 1);
        Assert.Equal(5, svc.DeadlockReadMinutes);
        Assert.Equal(TimeSpan.FromSeconds(600), svc.DeadlockReadInterval);
        await Tick(svc, p, TimeSpan.Zero);
        await Tick(svc, p, TimeSpan.FromSeconds(600));
        await Tick(svc, p, TimeSpan.FromSeconds(600));
        Assert.Equal(3, p.Deadlocks);
    }

    /// <summary>D10 (gate G-8): Pull (the page's Query server now) is not gated and does not move the background clock.
    /// The pulled server is REGISTERED, so Pull resolves it and really reads: it opens a connection to it (a dead loopback
    /// port, refused at once, so the read fails with the SqlException the open throws), half an hour after a due tick.</summary>
    [Fact]
    public async Task Pull_is_not_gated_and_leaves_the_hourly_clock_alone()
    {
        const string deadEndpoint = "127.0.0.1,1";   // nothing listens here: refused, not timed out (AlertBreakerLiveEndpointTests)
        var p = new Probe();
        var registered = new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = deadEndpoint, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        };
        var svc = Make(p, servers: 1, registered: registered);
        await Tick(svc, p, TimeSpan.Zero);
        p.Now += TimeSpan.FromMinutes(30);
        Assert.False(svc.DeadlockReadDue(p.Now));

        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => svc.PullDeadlocksAsync(deadEndpoint));

        Assert.False(svc.DeadlockReadDue(p.Now), "Pull must not reset the hourly clock");
        Assert.True(svc.DeadlockReadDue(p.Now + TimeSpan.FromMinutes(30)), "the background read is still due an hour after the tick, not after the Pull");
    }

    /// <summary>Gate G-7: the deadlocks tab line shows the REAL period (DeadlockReadInterval, which a slower blocking tick
    /// lengthens: K6), not the configured minutes. A source read of the page (a tripwire on its text).</summary>
    [Fact]
    public void The_deadlocks_tab_line_renders_the_real_period()
    {
        var page = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "BlockingForensics.razor"));
        var line = page.Split('\n').Single(l => l.Contains("bf-cadence-line", StringComparison.Ordinal));
        Assert.Contains("@Forensics.DeadlockReadInterval.", line);
        Assert.DoesNotContain("@Forensics.DeadlockReadMinutes", line);
    }

    /// <summary>K1, K3, K4 for Blocking:DeadlockReadMinutes: absent, not a number and under the floor of 5 all read 60.</summary>
    [Theory]
    [InlineData(null, 60)]
    [InlineData("abc", 60)]
    [InlineData("5m", 60)]
    [InlineData("4", 60)]
    [InlineData("0", 60)]
    [InlineData("5", 5)]
    [InlineData("90", 90)]
    public void The_deadlock_period_reads_its_key_with_its_floor(string? value, int expected)
    {
        var configuration = value is null ? Config() : Config(("Blocking:DeadlockReadMinutes", value));
        Assert.Equal(expected, Make(new Probe(), configuration).DeadlockReadMinutes);
        Assert.Equal(60, BlockingForensicsService.DefaultDeadlockReadMinutes);
    }
    // -- Part G, brief 4.3 with C2-17: the own-impact slow-down of the deadlock read ---------------------------------------------

    /// <summary>Row S33 (C2-17): a server whose last deadlock read lies in a slowed hour skips the next due tick's read once and
    /// reads at the one after (read 14:05, skipped 15:05, read 16:05: every 2 hours); a server that is not slowed reads every due
    /// tick; the global D1 clock still moves on every due tick; a read that throws still stamps the server's read clock.</summary>
    [Fact]
    public async Task S33_a_slowed_server_reads_deadlocks_every_second_due_tick()
    {
        var governor = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        var probe = new Probe { Now = new DateTime(2026, 11, 24, 14, 0, 0, DateTimeKind.Utc) };
        var svc = Make(probe, ownImpact: governor);
        foreach (var h in new[] { 14, 15, 16 }) governor.MarkSlowedForTests("SRV1", new DateTime(2026, 11, 24, h, 0, 0, DateTimeKind.Utc));

        await Tick(svc, probe, TimeSpan.FromMinutes(5));    // 14:05: first due tick, every server read
        Assert.Equal(new[] { "SRV1", "SRV2", "SRV3" }, probe.DeadlockServers);
        probe.DeadlockServers.Clear();

        probe.DeadlockThrows = true;
        await Tick(svc, probe, TimeSpan.FromHours(1));      // 15:05: SRV1's read (14:05) is in a slowed hour: skipped once
        Assert.Equal(new[] { "SRV2", "SRV3" }, probe.DeadlockServers);
        Assert.Equal((true, true), svc.DeadlockClocksForTests("SRV1"));
        probe.DeadlockServers.Clear();
        probe.DeadlockThrows = false;

        await Tick(svc, probe, TimeSpan.FromHours(1));      // 16:05: skipped since that read, so it reads
        Assert.Equal(new[] { "SRV1", "SRV2", "SRV3" }, probe.DeadlockServers);
        probe.DeadlockServers.Clear();

        await Tick(svc, probe, TimeSpan.FromHours(1));      // 17:05: its 16:05 read is in a slowed hour: skipped again
        Assert.Equal(new[] { "SRV2", "SRV3" }, probe.DeadlockServers);
        Assert.False(svc.DeadlockReadDue(probe.Now), "the D1 clock must move on every due tick, a skipped server or not");
    }

    /// <summary>C2-17: a server never read is never skipped, and a governor with no slowed hour skips nothing.</summary>
    [Fact]
    public async Task A_governor_with_no_slowed_hour_skips_no_deadlock_read()
    {
        var governor = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        var probe = new Probe();
        var svc = Make(probe, ownImpact: governor);
        for (var i = 0; i < 3; i++) await Tick(svc, probe, TimeSpan.FromHours(1));
        Assert.Equal(9, probe.Deadlocks);
    }

    /// <summary>C2-17: a due tick drops the per-server deadlock clocks of a server it no longer walks.</summary>
    [Fact]
    public async Task A_due_tick_drops_the_deadlock_clocks_of_a_server_no_longer_walked()
    {
        var governor = new OwnImpactGovernor(NullLogger<OwnImpactGovernor>.Instance);
        var probe = new Probe();
        var svc = Make(probe, ownImpact: governor);
        await Tick(svc, probe, TimeSpan.FromMinutes(1));
        Assert.Equal((true, false), svc.DeadlockClocksForTests("SRV3"));
        probe.Only = new[] { "SRV1", "SRV2" };
        await Tick(svc, probe, TimeSpan.FromMinutes(1));     // not due: nothing is dropped yet
        Assert.Equal((true, false), svc.DeadlockClocksForTests("SRV3"));
        await Tick(svc, probe, TimeSpan.FromHours(1));       // due: SRV3 is dropped
        Assert.Equal((false, false), svc.DeadlockClocksForTests("SRV3"));
        Assert.Equal((true, false), svc.DeadlockClocksForTests("SRV1"));
    }
}
