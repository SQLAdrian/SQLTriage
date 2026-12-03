/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using System.Text.Json;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;

namespace SQLTriage.Tests;

/// <summary>
/// T3 (lane desktop-defers-to-service, F4, F10, F14): the host side of the lease, in a temp folder. Acquire takes the lock
/// and writes the lease with no ports (phase one); the heartbeat carries every twin's live tick MEASURED (F1, S2-1); SetPorts fills
/// what Kestrel bound (phase two); Dispose removes the lease and releases the lock, once. A second host cannot take a held
/// lock. And the writer and the desktop's reader agree: a lease this writer wrote verifies through HostRole.Evaluate for
/// a different process of the same install, and stops verifying the moment the writer is disposed. The ORDER in the real
/// host (acquire before the engines start, release after they stop, on the failed-start path too) is read from the IL by
/// DesktopDefersCensusTests.TheHostTakesTheLeaseBeforeItsEnginesAndReleasesItAfter.
/// </summary>
public sealed class HostEngineLeaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ddts-lease-" + Guid.NewGuid().ToString("N"));
    private const string Exe = @"C:\Program Files\SQLTriage\SQLTriage.exe";
    private const int Build = 4400;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private HostEngineLease Read() => JsonSerializer.Deserialize<HostEngineLease>(File.ReadAllText(Path.Combine(_dir, HostRole.LeaseFileName)))!;

    private HostLeaseStatus EvaluateAsAnotherProcess(DateTime now)
        => HostRole.Evaluate(new LeaseProbeInputs(_dir, Exe, Environment.ProcessId + 1, Build, now, HostRole.ProbeLockFile, () => null));

    private static IReadOnlyDictionary<string, TwinLiveTick> AllLive(DateTime at)
        => HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = at, TickSeconds = 30 }, StringComparer.Ordinal);

    private static bool DefersAny(HostLeaseStatus s)
        => HostRole.TwinSet.Any(n => !HostRole.DecideTwin(n, s));

    [Fact]
    public void Acquire_writesPhaseOne_holdsTheLock_andDisposeReleasesBoth()
    {
        using var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, "Full");
        Assert.NotNull(w);
        var lease = Read();
        Assert.Equal(Environment.ProcessId, lease.Pid);
        Assert.Equal(HostEngineLease.KindServer, lease.HostKind);
        Assert.Equal(Exe, lease.ExePath);
        Assert.Equal(Build, lease.Build);
        Assert.Equal("Full", lease.LicenceTier);
        Assert.Null(lease.HttpPort);   // F10 phase one: no ports before Kestrel binds
        Assert.True(lease.LiveTicks == null || lease.LiveTicks.Count == 0);   // nothing measured yet: a desktop must not defer to it
        Assert.Equal(HostRole.TwinSet.OrderBy(x => x, StringComparer.Ordinal), lease.HostRuns!);
        Assert.Equal(LockProbe.Held, HostRole.ProbeLockFile(Path.Combine(_dir, HostRole.LockFileName)));

        w!.Dispose();
        Assert.False(File.Exists(Path.Combine(_dir, HostRole.LeaseFileName)));
        Assert.NotEqual(LockProbe.Held, HostRole.ProbeLockFile(Path.Combine(_dir, HostRole.LockFileName)));
        w.Dispose();   // idempotent: the stop hook and the finally both call it
    }

    [Fact]
    public void Heartbeat_carriesTheMeasuredEngine_andSetPorts_fillsPhaseTwo()
    {
        using var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindService, Exe, Build, null)!;
        var tick = new DateTime(2026, 10, 8, 1, 0, 0, DateTimeKind.Utc);
        w.StartHeartbeat(() => new Dictionary<string, TwinLiveTick> { ["SQLTriage.Data.Services.WaitStatsService"] = new() { LastLiveTickUtc = tick, TickSeconds = 30 } },
                         every: TimeSpan.FromHours(1));
        w.Beat(tick.AddSeconds(5));
        var lease = Read();
        Assert.Equal(tick, lease.LiveTicks!["SQLTriage.Data.Services.WaitStatsService"].LastLiveTickUtc);
        Assert.Equal(30, lease.LiveTicks!["SQLTriage.Data.Services.WaitStatsService"].TickSeconds);
        Assert.Single(lease.LiveTicks!);   // only what was measured: no other twin is live
        Assert.Equal(tick.AddSeconds(5), lease.HeartbeatUtc);

        w.SetPorts(new[] { "http://[::]:5250", "https://localhost:5251" });
        lease = Read();
        Assert.Equal(5250, lease.HttpPort);
        Assert.Equal(5251, lease.HttpsPort);
    }

    [Fact]
    public void AnEngineThatCannotBeRead_publishesNotRunning()
    {
        using var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, null)!;
        var fail = false;
        w.StartHeartbeat(() => fail ? throw new InvalidOperationException("boom") : AllLive(DateTime.UtcNow), every: TimeSpan.FromHours(1));
        w.Beat();
        Assert.NotEmpty(Read().LiveTicks!);   // HARNESS: a readable beat publishes the ticks
        fail = true;
        w.Beat();
        Assert.Null(Read().LiveTicks);   // fail toward watching: an unreadable beat publishes no live twin
    }

    [Fact]
    public void ASecondHost_cannotTakeAHeldLock()
    {
        using var first = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, null);
        Assert.NotNull(first);
        var second = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, null);
        Assert.Null(second);
        Assert.Equal(Environment.ProcessId, Read().Pid);   // the first host's lease stands
    }

    [Fact]
    public void WriterAndReader_agree_andDisposeEndsTheDeferral()
    {
        var now = DateTime.UtcNow;
        var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindService, Exe, Build, "Free")!;
        var phaseOne = EvaluateAsAnotherProcess(now);
        Assert.False(DefersAny(phaseOne), "Phase one (no twin has ticked yet) must defer nothing: " + phaseOne.Verdict);
        w.StartHeartbeat(() => AllLive(now), every: TimeSpan.FromHours(1));
        w.Beat(now);
        var verified = EvaluateAsAnotherProcess(now);
        Assert.True(verified.Verdict == LeaseVerdict.Verified, verified.Verdict + ": " + verified.Reason);
        Assert.True(HostRole.TwinSet.All(n => !HostRole.DecideTwin(n, verified)), "Every twin the host stamped is deferred.");
        // S2-5 (probe P1): the real writer's lease read by THIS process is never trusted (own pid).
        Assert.Equal(LeaseVerdict.OwnPid, HostRole.Evaluate(new LeaseProbeInputs(_dir, Exe, Environment.ProcessId, Build, now, HostRole.ProbeLockFile, () => null)).Verdict);

        w.Dispose();
        Assert.Equal(LeaseVerdict.NoLease, EvaluateAsAnotherProcess(now).Verdict);
    }

    [Fact]
    public void ALeaseLeftByACrashedHost_doesNotVerify()
    {
        // A crash leaves the lease file but the OS releases the lock: model it by writing the lease and closing the lock.
        var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindService, Exe, Build, null)!;
        var now = DateTime.UtcNow;
        w.StartHeartbeat(() => AllLive(now), every: TimeSpan.FromHours(1));
        w.Beat(now);
        var leaseJson = File.ReadAllText(Path.Combine(_dir, HostRole.LeaseFileName));
        w.Dispose();
        File.WriteAllText(Path.Combine(_dir, HostRole.LeaseFileName), leaseJson);
        File.WriteAllText(Path.Combine(_dir, HostRole.LockFileName), "");
        Assert.Equal(LeaseVerdict.NotHeld, EvaluateAsAnotherProcess(now).Verdict);
    }

    // ── lane desktop-borrows-service-licence-tier: the licence fields (W1-W3, INV-B2, INV-B3) ───────────────────────

    /// <summary>INV-B2: the lease carries exactly these properties. A new one (a key, a token, a bundle path, a licence id,
    /// a client name, seat data) crossing accounts goes red here first.</summary>
    [Fact]
    public void TheLeaseCarriesExactlyTheseProperties()
    {
        var expected = new[] { "SchemaVersion", "Pid", "HostKind", "ExePath", "Build", "StartedUtc", "HeartbeatUtc", "HttpPort",
                               "HttpsPort", "LicenceTier", "HostRuns", "LiveTicks", "LicenceState" };
        var actual = typeof(HostEngineLease).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal), actual.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>W1 and the producer: the host's own bundle, as the two names the lease carries. No accessor: both null.</summary>
    [Fact]
    public void TheLicenceProducer_namesTheHostsOwnState()
    {
        Assert.Equal(((string?)null, (string?)null), HostEngineLeaseWriter.LicenceOf(null));
        Assert.Equal(("Full", "Available"), HostEngineLeaseWriter.LicenceOf(new FakeBundleAccessor { Tier = Tier.Full }));
        var demo = new FakeBundleAccessor { Tier = Tier.Full, Features = new BundleFeatures(false, true, true, Array.Empty<int>()) { DemoExpiryUtc = DateTime.UtcNow.AddDays(3) } };
        Assert.Equal(("Full", "DemoLicence"), HostEngineLeaseWriter.LicenceOf(demo));
        Assert.Equal(("Free", "FreeTier"), HostEngineLeaseWriter.LicenceOf(new FakeBundleAccessor { Tier = Tier.Free }));
        Assert.Equal(("Full", "NoLicenceUnlocked"), HostEngineLeaseWriter.LicenceOf(new FakeBundleAccessor { Tier = Tier.Full }.SetLocked()));
    }

    /// <summary>W1 at acquire: a host with no bundle writes neither field, so no window can borrow from it.</summary>
    [Fact]
    public void Acquire_writesTheStateItWasGiven()
    {
        using (var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, "Full", "Available")!)
        {
            Assert.Equal("Available", Read().LicenceState);
            Assert.Equal("Full", Read().LicenceTier);
        }
        var none = HostEngineLeaseWriter.LicenceOf(null);
        using var w2 = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, none.Tier, none.State)!;
        Assert.Null(Read().LicenceState);
        Assert.Null(Read().LicenceTier);
    }

    /// <summary>W2 (INV-B3): the service's licence changes after acquire (Available -> FreeTier); the next beat publishes it,
    /// the page signature changes (so HostRole.StateChanged fires) and the window's borrow ends.</summary>
    [Fact]
    public void W2_TheHeartbeat_refreshesTheLicence_andTheBorrowEnds()
    {
        var now = DateTime.UtcNow;
        var bundle = new FakeBundleAccessor { Tier = Tier.Full };
        var start = HostEngineLeaseWriter.LicenceOf(bundle);
        using var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, start.Tier, start.State)!;
        w.StartHeartbeat(() => AllLive(now), every: TimeSpan.FromHours(1), licence: () => HostEngineLeaseWriter.LicenceOf(bundle));
        w.Beat(now);
        var before = EvaluateAsAnotherProcess(now);
        Assert.Equal(LeaseVerdict.Verified, before.Verdict);
        // The Full-build borrow rules on both test axes (the Community build borrows nothing; BorrowedLicenceTests S0).
        HostRole.CommunityBuildForTests.Value = false;
        Assert.Equal(ServiceTier.FullService, HostRole.DecideBorrow(before, FullTierState.FreeTier));   // HARNESS: a borrow to end

        bundle.Tier = Tier.Free;   // deactivated in the service
        w.Beat(now);
        Assert.Equal("Free", Read().LicenceTier);
        Assert.Equal("FreeTier", Read().LicenceState);
        var after = EvaluateAsAnotherProcess(now);
        Assert.NotEqual(HostRole.Signature(before), HostRole.Signature(after));
        Assert.Null(HostRole.DecideBorrow(after, FullTierState.FreeTier));
    }

    /// <summary>W3: a licence reader that throws publishes NEITHER field (fail toward no borrow), and the next readable beat
    /// publishes them again.</summary>
    [Fact]
    public void W3_AnUnreadableLicence_publishesNoTierAndNoState()
    {
        var now = DateTime.UtcNow;
        var fail = false;
        using var w = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, "Full", "Available")!;
        w.StartHeartbeat(() => AllLive(now), every: TimeSpan.FromHours(1),
                         licence: () => fail ? throw new InvalidOperationException("boom") : ("Full", "DemoLicence"));
        w.Beat(now);
        Assert.Equal("DemoLicence", Read().LicenceState);   // HARNESS: a readable beat refreshes
        fail = true;
        w.Beat(now);
        Assert.Null(Read().LicenceState);
        Assert.Null(Read().LicenceTier);
        Assert.Null(HostRole.DecideBorrow(EvaluateAsAnotherProcess(now), FullTierState.FreeTier));
        fail = false;
        w.Beat(now);
        Assert.Equal("DemoLicence", Read().LicenceState);
        Assert.Equal("Full", Read().LicenceTier);
    }
}
