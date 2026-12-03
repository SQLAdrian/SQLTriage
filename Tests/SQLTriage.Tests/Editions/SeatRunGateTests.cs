/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>A counting ISeatRegister for the run-gate tests: every decision admitted, every call counted.</summary>
internal sealed class CountingSeatRegister : ISeatRegister
{
    public bool ClaimAllowed { get; set; } = true;
    public int AdmitProbedCalls;
    public int ClaimCalls;

    public bool IsSeated(string instanceName) => true;
    public SeatFilter Filter(IEnumerable<string> instanceNames) => new(instanceNames.ToList(), Array.Empty<string>());
    public SeatSummary Status() => throw new NotSupportedException();
    public SeatDecision ClaimOnProbe(InstanceFingerprint fingerprint, string instanceName)
    {
        Interlocked.Increment(ref ClaimCalls);
        return new SeatDecision(ClaimAllowed, ClaimAllowed ? null : "no");
    }
    public SeatDecision Release(string fingerprint) => throw new NotSupportedException();
    public SeatDecision ReleaseInstance(string instanceName, IReadOnlyCollection<string>? stillConfigured = null, bool honourLock = false) => throw new NotSupportedException();
    public SeatDecision CanAdmit(int resultingInstanceCount) => new(true, null);
    public bool IsLocked => false;
    public string? VerifyChain() => null;
    public event Action? SeatsChanged { add { } remove { } }
    public bool MayCollect(string instanceName) => true;
    public SeatAdmissionResult AdmitProbed(InstanceFingerprint fingerprint, string instanceName)
    {
        Interlocked.Increment(ref AdmitProbedCalls);
        return new SeatAdmissionResult(true, SeatRefusal.None, null, null);
    }
}

/// <summary>Captures every formatted log line.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public readonly ConcurrentQueue<string> Lines = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Enqueue(formatter(state, exception));
}

internal static class Offline
{
    /// <summary>Nothing listens on 127.0.0.1,1: refused at once, so a probe returns null quickly.</summary>
    public const string Server = "tcp:127.0.0.1,1";
    public const string ConnectionString = "Data Source=tcp:127.0.0.1,1;Initial Catalog=master;Integrated Security=true;Connect Timeout=1;Encrypt=false;Pooling=false";

    public static ServerConnection Connection() => new()
    {
        Id = "offline",
        ServerNames = Server,
        UseWindowsAuthentication = true,
        ConnectionTimeout = 1,
    };
}

/// <summary>
/// Fix round 1, R3 (INV-U5a-5 r7, INV-U5a-9, INV-U5a-10, AC-14): SeatRunGate.AdmitAsync probes first, then decides by
/// the probed fingerprint. Decide and DecideGuarded are driven with constructed FingerprintProbeResults (the seam R3
/// gives), over a REAL SeatRegister wherever the decision is the register's.
/// </summary>
public sealed class SeatRunGateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-gate-" + Guid.NewGuid().ToString("N"));
    private int _seq;

    public SeatRunGateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static SQLTriage.Tests.Licensing.FakeBundleAccessor Bundle(Tier tier, int? seats = null) => new()
    {
        Tier = tier,
        Features = new BundleFeatures(false, true, tier == Tier.Full, Array.Empty<int>(), InstanceSeats: seats),
    };

    private SeatRegister Register(SQLTriage.Tests.Licensing.FakeBundleAccessor bundle)
    {
        var name = "seats-" + Guid.NewGuid().ToString("N");
        return new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
    }

    private InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_seq),
    };

    private static InstanceFingerprintProbe.FingerprintProbeResult Probed(InstanceFingerprint fp) => new(fp, null);

    // A7 (lane bundle-community-public-download): the free edition is unlimited, so the gate refuses nothing. These rows
    // replace the free refusal facts (probe failure, other instance, next holder, read-only window), deleted with them.
    [Fact]
    public async Task Free_probe_failure_is_admitted_and_records_nothing()
    {
        var free = Register(Bundle(Tier.Free));
        Assert.Null(await SeatRunGate.AdmitAsync(free, Offline.ConnectionString, "X", communityOnly: false, CancellationToken.None));
        Assert.Empty(free.Status().Rows);

        var paid = new CountingSeatRegister();
        Assert.Null(await SeatRunGate.AdmitAsync(paid, Offline.ConnectionString, "X", communityOnly: false, CancellationToken.None));
    }

    [Fact]
    public void Free_another_instance_is_admitted_and_seated()
    {
        var free = Register(Bundle(Tier.Free));
        Assert.True(free.ClaimOnProbe(Fp("A"), "A").Allowed);
        var fpB = Fp("B");
        Assert.Null(SeatRunGate.Decide(free, Probed(fpB), "B", null));
        Assert.Equal(SeatState.Seated, free.Status().Rows.Single(r => r.Fingerprint == fpB.Hash).State);
        Assert.True(free.IsSeated("B"));
    }

    [Fact]
    public void Paid_over_seat_alias_and_failover_run()
    {
        var paid = Register(Bundle(Tier.Full, seats: 1));
        var fpA = Fp("PROD01");
        Assert.True(paid.ClaimOnProbe(fpA, "PROD01").Allowed);

        Assert.Null(SeatRunGate.Decide(paid, Probed(fpA), "prod01.corp.example", null));
        var rows = paid.Status().Rows;
        Assert.Single(rows);
        Assert.Equal("prod01.corp.example", rows[0].Alias);   // the rename is recorded

        var fpB = Fp("PROD01-B");
        Assert.Null(SeatRunGate.Decide(paid, Probed(fpB), "PROD01", null));   // INV-U5a-10: never refused
        Assert.Equal(SeatState.OverAllocated, paid.Status().Rows.Single(r => r.Fingerprint == fpB.Hash).State);
    }

    [Fact]
    public async Task Paid_communityOnly_never_probes()
    {
        var paid = new CountingSeatRegister();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        // A probe would throw OperationCanceledException here: the communityOnly test must come first.
        Assert.Null(await SeatRunGate.AdmitAsync(paid, Offline.ConnectionString, "X", communityOnly: true, cancelled.Token));
        Assert.Equal(0, paid.AdmitProbedCalls);
        Assert.Equal(0, paid.ClaimCalls);
    }

    [Fact]
    public async Task No_register_admits()
    {
        Assert.Null(await SeatRunGate.AdmitAsync(null, Offline.ConnectionString, "X", communityOnly: false, CancellationToken.None));
    }
}

/// <summary>E14 (INV-U5a-5, B-12) and fix round 1 (AC-06): a refused instance is never queried.</summary>
public sealed class CheckExecutionCapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-cap-exec-" + Guid.NewGuid().ToString("N"));

    public CheckExecutionCapTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private (CheckExecutionService Exec, CapturingLogger<CheckExecutionService> Log) Executor(ISeatRegister seats)
    {
        var configuration = new ConfigurationBuilder().Build();
        var connMgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-connections.json"));
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration);
        repo.AddCheck(new SqlCheck { Id = "SQLT-TEST-00001", Name = "t", Category = "Performance", Severity = "Low", Enabled = true, SqlQuery = "SELECT 1" });
        var log = new CapturingLogger<CheckExecutionService>();
        return (new CheckExecutionService(log, repo, connMgr, configuration, seats: seats), log);
    }

    // Refused_instance_is_not_queried is deleted with the free refusal (A7: no edition is refused).

    [Fact]
    public async Task Paid_over_allocation_runs_as_before()
    {
        var seats = new CountingSeatRegister();
        var (exec, _) = Executor(seats);
        string? paidReason = null;
        try { paidReason = (await exec.ExecuteChecksAsync(Offline.Connection(), Offline.Server, CancellationToken.None)).NotRunReason; }
        catch (Exception) { /* the dead endpoint failed the run itself: it was admitted */ }
        Assert.Null(paidReason);   // INV-U5a-10: a paid null probe runs as before
    }
}

/// <summary>E13 (INV-U5a-6): a cap never blocks an edit that does not grow the estate.</summary>
public sealed class ConnectionManagerCapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-cap-conn-" + Guid.NewGuid().ToString("N"));

    public ConnectionManagerCapTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private SeatRegister FreeRegister() =>
        new(new SQLTriage.Tests.Licensing.FakeBundleAccessor { Tier = Tier.Free },
            NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, "seats.db"), keyPath: Path.Combine(_dir, "seats.key"));

    private static ServerConnection Conn(string id, string server) =>
        new() { Id = id, ServerNames = server, UseWindowsAuthentication = true };

    private SeatRegister At(string store, Tier tier, int? seats = null) =>
        new(new SQLTriage.Tests.Licensing.FakeBundleAccessor
            {
                Tier = tier,
                Features = new BundleFeatures(false, true, tier == Tier.Full, Array.Empty<int>(), InstanceSeats: seats),
            },
            NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, store + ".db"), keyPath: Path.Combine(_dir, store + ".key"));

    private static InstanceFingerprint Fp(string machine, int minute) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minute),
    };

    private static SeatState State(SeatRegister seats, InstanceFingerprint fp) =>
        seats.Status().Rows.Single(r => r.Fingerprint == fp.Hash).State;

    [Fact]
    public void Add_beyond_one_is_admitted_in_community()
    {
        // A7 (lane bundle-community-public-download): the free edition is unlimited; this was the one-instance refusal.
        var mgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, FreeRegister(),
            Path.Combine(_dir, "c1.json"));
        Assert.True(mgr.AddConnection(Conn("one", "SRV1")).Succeeded);
        Assert.True(mgr.AddConnection(Conn("two", "SRV2")).Succeeded);
        Assert.True(mgr.AddConnection(Conn("three", "SRV3")).Succeeded);
    }

    [Fact]
    public void Edit_that_does_not_grow_is_allowed_over_the_cap()
    {
        // A three-instance estate that predates the cap (written with no register), then opened free.
        var path = Path.Combine(_dir, "c2.json");
        var legacy = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);
        Assert.True(legacy.AddConnection(Conn("a", "SRV1")).Succeeded);
        Assert.True(legacy.AddConnection(Conn("b", "SRV2")).Succeeded);
        Assert.True(legacy.AddConnection(Conn("c", "SRV3")).Succeeded);

        var mgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, FreeRegister(), path);
        var edited = Conn("b", "SRV2");
        edited.ConnectionTimeout = 30;
        Assert.True(mgr.UpdateConnection(edited).Succeeded);

        // A7: growing the estate is admitted too (the free edition is unlimited).
        var grown = Conn("c", "SRV3,SRV4");
        Assert.True(mgr.UpdateConnection(grown).Succeeded);
    }

    /// <summary>
    /// Fix round 2, E2's twin (C-01; INV-U5a-10, INV-U5a-11): the V-01 early return is keyed on honourLock, so a Manage
    /// Servers remove (honourLock false) still releases the extra of a name configured nowhere, as before round 2. X
    /// reaches NODE1's seated instance through an older alias and also a held extra; removing X frees the extra.
    /// </summary>
    [Fact]
    public void Removing_a_kept_alias_still_releases_its_extra()
    {
        var store = "kept-" + Guid.NewGuid().ToString("N");
        var unlimited = At(store, Tier.Full);
        var fpA = Fp("NODE1", 1);
        var fpB = Fp("NODE2", 2);
        Assert.True(unlimited.ClaimOnProbe(fpA, "NODE1").Allowed);
        Assert.True(unlimited.ClaimOnProbe(fpA, "X").Allowed);
        Assert.True(unlimited.ClaimOnProbe(fpB, "X").Allowed);

        var path = Path.Combine(_dir, "c-kept.json");
        var legacy = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);
        Assert.True(legacy.AddConnection(Conn("p1", "NODE1")).Succeeded);
        Assert.True(legacy.AddConnection(Conn("p2", "X")).Succeeded);

        var free = At(store, Tier.Free);
        var mgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, free, path);
        Assert.True(mgr.RemoveConnection("p2").Succeeded);

        Assert.Equal(SeatState.Seated, State(free, fpA));
        Assert.Equal(SeatState.Released, State(free, fpB));
    }

    /// <summary>
    /// Fix round 2, G1-03 (a) and V-03 (INV-U5a-11 at the Manage Servers remove site): removing an ALIAS profile keeps
    /// the seat a still-configured name of the same instance reaches, because ReleaseSeatsNoLongerConfigured passes
    /// ConfiguredServerStrings() to the release.
    /// </summary>
    [Fact]
    public void Removing_an_alias_profile_keeps_the_seat_a_listed_name_reaches()
    {
        var seats = At("alias-" + Guid.NewGuid().ToString("N"), Tier.Full, seats: 2);
        var mgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats,
            Path.Combine(_dir, "c-alias.json"));
        Assert.True(mgr.AddConnection(Conn("p1", "NODE1")).Succeeded);
        Assert.True(mgr.AddConnection(Conn("p2", "AGL")).Succeeded);
        var fpA = Fp("NODE1", 1);
        Assert.True(seats.ClaimOnProbe(fpA, "NODE1").Allowed);
        Assert.True(seats.AdmitProbed(fpA, "AGL").Admitted);

        Assert.True(mgr.RemoveConnection("p2").Succeeded);

        Assert.Equal(SeatState.Seated, State(seats, fpA));
        Assert.True(seats.IsSeated("NODE1"));
    }
}
