/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;

namespace SQLTriage.Tests;

/// <summary>
/// Lane desktop-borrows-service-licence-tier: the borrow, row by row. One test per row of the brief's authoritative shape
/// table (S1-S13), driven through the pure core <see cref="HostRole.DecideBorrow"/> (the state names are the
/// <see cref="FullTierState"/> names <c>HostEngineLeaseWriter.LicenceOf</c> writes), then the every-call path
/// <see cref="HostRole.BorrowedServiceTier"/> through the AsyncLocal seam, the wording per tier and host kind
/// (<see cref="ServiceTierCopy"/>, INV-B6) and INV-B5: with a verified Full host present, every own-licence answer of a
/// Free window is exactly what it is with no host. The writer rows W1-W3 and the property list (INV-B2) are in
/// HostEngineLeaseTests; the render rows in DesktopDefersRenderTests; the boundary (INV-B1) in
/// BorrowedLicenceReaderCensusTests.
/// </summary>
public sealed class BorrowedLicenceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 10, 1, 0, 0, DateTimeKind.Utc);
    private const string Exe = @"C:\Program Files\SQLTriage\SQLTriage.exe";
    private const int Build = 4400;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "borrow-" + Guid.NewGuid().ToString("N"));

    public BorrowedLicenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        HostRole.StatusForTests.Value = null;
        HostRole.CommunityBuildForTests.Value = null;
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static HostEngineLease Lease(string? state = "Available", string? tier = "Full", string kind = HostEngineLease.KindService,
                                         DateTime? beat = null) => new()
    {
        Pid = 777, HostKind = kind, ExePath = Exe, Build = Build, StartedUtc = Now.AddHours(-1),
        HeartbeatUtc = beat ?? Now.AddSeconds(-5), LicenceTier = tier, LicenceState = state,
        HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = Now.AddSeconds(-5), TickSeconds = 30 }, StringComparer.Ordinal),
    };

    /// <summary>A verified status. Also pins the FULL-build borrow rules for this flow (HostRole.CommunityBuildForTests =
    /// false): this file tests the borrow as a Full build makes it, on both test axes. The Community build borrows
    /// nothing (lane bundle-community-public-download A3); S0 below holds that.</summary>
    private static HostLeaseStatus Verified(HostEngineLease? lease)
    {
        HostRole.CommunityBuildForTests.Value = false;
        return new(LeaseVerdict.Verified, lease, "test", Now);
    }

    /// <summary>The borrow under the Full-build rules (see <see cref="Verified"/>).</summary>
    private static ServiceTier? Borrow(HostLeaseStatus s, FullTierState own = FullTierState.FreeTier)
    {
        HostRole.CommunityBuildForTests.Value = false;
        return HostRole.DecideBorrow(s, own);
    }

    /// <summary>S0 (lane bundle-community-public-download A3, orchestrator ruling): the Community build ignores every Full
    /// licence, the host service's included, so a Free window beside a verified, fresh Full host borrows NOTHING, and
    /// the window's badge shows no borrowed label.</summary>
    [Fact]
    public void S0_TheCommunityBuild_borrowsNothing()
    {
        Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease())));   // HARNESS: the same lease lends in a Full build
        HostRole.CommunityBuildForTests.Value = true;
        Assert.Null(HostRole.DecideBorrow(new HostLeaseStatus(LeaseVerdict.Verified, Lease(), "test", Now), FullTierState.FreeTier));
        Assert.Null(HostRole.DecideBorrow(new HostLeaseStatus(LeaseVerdict.Verified, Lease("DemoLicence"), "test", Now), FullTierState.FreeTier));
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, Lease(), "test", Now);
        HostRole.CommunityBuildForTests.Value = true;
        Assert.Null(HostRole.BorrowedServiceTier(FullTierState.FreeTier, out _));
    }

    // ── the shape table ────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void S1_AFreeWindow_besideAVerifiedFullHost_borrowsFullService()
        => Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease())));

    [Fact]
    public void S3_ADemoHost_isNeverACustomerLicence()
        => Assert.Equal(ServiceTier.FullDemoService, Borrow(Verified(Lease("DemoLicence"))));

    /// <summary>S2, S7, S8: the borrow is for a FreeTier window ONLY. A window with no bundle keeps its own error labels
    /// (H3), and a window with its own Full or demo licence keeps its own. Every other own state, from the enum.</summary>
    public static IEnumerable<object[]> EveryOwnStateButFree
        => Enum.GetValues<FullTierState>().Where(s => s != FullTierState.FreeTier).Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(EveryOwnStateButFree))]
    public void S2_S7_S8_OnlyAFreeWindowBorrows(FullTierState own)
    {
        Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease())));   // HARNESS: this lease borrows for a Free window
        Assert.Null(Borrow(Verified(Lease()), own));
    }

    [Theory]
    [InlineData("FreeTier")]
    [InlineData("NoLicenceUnlocked")]
    public void S4_AHostWithoutAFullLicence_lendsNothing(string state) => Assert.Null(Borrow(Verified(Lease(state))));

    [Fact]
    public void S5_ALeaseWithNoState_lendsNothing() => Assert.Null(Borrow(Verified(Lease(state: null))));

    /// <summary>S6: EXACT ordinal names only. Enum.TryParse would take "3", "available" and padded names.</summary>
    [Theory]
    [InlineData("available")]
    [InlineData("AVAILABLE")]
    [InlineData("3")]
    [InlineData("Full")]
    [InlineData("")]
    [InlineData(" Available")]
    [InlineData("Available ")]
    [InlineData("demolicence")]
    public void S6_AStateThatIsNotExactlyAName_lendsNothing(string state) => Assert.Null(Borrow(Verified(Lease(state))));

    /// <summary>S9: every verdict but Verified, enumerated from the enum (a verdict added later is covered).</summary>
    public static IEnumerable<object[]> EveryVerdictButVerified
        => Enum.GetValues<LeaseVerdict>().Where(v => v != LeaseVerdict.Verified).Select(v => new object[] { v.ToString() });

    [Theory]
    [MemberData(nameof(EveryVerdictButVerified))]
    public void S9_OnlyAVerifiedHostLends(string verdict)
    {
        Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease())));   // HARNESS: the same lease, verified, lends
        Assert.Null(Borrow(new HostLeaseStatus(Enum.Parse<LeaseVerdict>(verdict), Lease(), "test", Now)));
    }

    [Fact]
    public void S10_AVerifiedStatusWithNoLease_lendsNothing() => Assert.Null(Borrow(Verified(null)));

    /// <summary>S11 (M2): Evaluate never reads the heartbeat, so the borrow does. Stale past MinStaleWindow or ahead past
    /// FutureTolerance: nothing; exactly at either bound: still lent (the bounds are the existing constants, by name).</summary>
    [Fact]
    public void S11_AStaleOrFutureHeartbeat_lendsNothing()
    {
        Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease(beat: Now - HostRole.MinStaleWindow))));
        Assert.Equal(ServiceTier.FullService, Borrow(Verified(Lease(beat: Now + HostRole.FutureTolerance))));
        Assert.Null(Borrow(Verified(Lease(beat: Now - HostRole.MinStaleWindow - TimeSpan.FromSeconds(1)))));
        Assert.Null(Borrow(Verified(Lease(beat: Now + HostRole.FutureTolerance + TimeSpan.FromSeconds(1)))));
        Assert.Null(Borrow(Verified(Lease(beat: default(DateTime)))));   // a lease with no heartbeat at all
    }

    /// <summary>S12: the state and the tier must agree; a Full state beside any tier but "Full" is not believed.</summary>
    [Theory]
    [InlineData("Available", null)]
    [InlineData("Available", "Free")]
    [InlineData("Available", "full")]
    [InlineData("Available", "Full ")]
    [InlineData("DemoLicence", null)]
    [InlineData("DemoLicence", "Free")]
    public void S12_AFullStateBesideANonFullTier_lendsNothing(string state, string? tier)
        => Assert.Null(Borrow(Verified(Lease(state, tier))));

    /// <summary>S13: a lease whose LicenceState is a JSON number does not parse, so it is Corrupt: no borrow and no
    /// deferral. The same lease with the string name verifies and lends (harness).</summary>
    [Fact]
    public void S13_ANumericStateInTheLeaseJson_isCorrupt_andLendsNothing()
    {
        var good = JsonSerializer.Serialize(Lease());
        Assert.Contains("\"LicenceState\":\"Available\"", good, StringComparison.Ordinal);
        HostLeaseStatus Eval(string json)
        {
            File.WriteAllText(Path.Combine(_dir, HostRole.LeaseFileName), json);
            return HostRole.Evaluate(new LeaseProbeInputs(_dir, Exe, 4242, Build, Now, _ => LockProbe.Held, () => null));
        }

        var harness = Eval(good);
        Assert.Equal(LeaseVerdict.Verified, harness.Verdict);
        Assert.Equal(ServiceTier.FullService, Borrow(harness));

        var bad = Eval(good.Replace("\"LicenceState\":\"Available\"", "\"LicenceState\":3", StringComparison.Ordinal));
        Assert.Equal(LeaseVerdict.Corrupt, bad.Verdict);
        Assert.False(bad.Defers);
        Assert.Null(Borrow(bad));
    }

    // ── the every-call path and the host kind ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(HostEngineLease.KindService)]
    [InlineData(HostEngineLease.KindServer)]
    public void BorrowedServiceTier_readsTheStatusThisWindowSees_andNamesItsHost(string kind)
    {
        HostRole.StatusForTests.Value = Verified(Lease(kind: kind));
        Assert.Equal(ServiceTier.FullService, HostRole.BorrowedServiceTier(FullTierState.FreeTier, out var hostKind));
        Assert.Equal(kind, hostKind);

        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, Lease(kind: kind), "test", Now);
        Assert.Null(HostRole.BorrowedServiceTier(FullTierState.FreeTier, out _));
    }

    [Fact]
    public void ServiceTierOf_mapsOnlyTheTwoFullNames()
    {
        Assert.Equal(ServiceTier.FullService, HostRole.ServiceTierOf(Lease("Available")));
        Assert.Equal(ServiceTier.FullDemoService, HostRole.ServiceTierOf(Lease("DemoLicence")));
        foreach (var other in Enum.GetNames<FullTierState>().Where(n => n is not ("Available" or "DemoLicence")))
            Assert.Null(HostRole.ServiceTierOf(Lease(other)));
        Assert.Null(HostRole.ServiceTierOf(null));
    }

    /// <summary>H2: the page signature carries the verified host's state, so StateChanged fires when it changes; a
    /// non-verified status keeps the old signature shape (its state is never shown).</summary>
    [Fact]
    public void TheSignature_followsTheVerifiedHostsState()
    {
        Assert.NotEqual(HostRole.Signature(Verified(Lease("Available"))), HostRole.Signature(Verified(Lease("FreeTier"))));
        Assert.NotEqual(HostRole.Signature(Verified(Lease("Available"))), HostRole.Signature(Verified(Lease("DemoLicence"))));
        var notHeld = new HostLeaseStatus(LeaseVerdict.NotHeld, Lease("Available"), "test", Now);
        Assert.Equal(HostRole.Signature(notHeld), HostRole.Signature(notHeld with { Lease = Lease("FreeTier") }));
    }

    /// <summary>Fix round 1 (gate G-1, live run f3-pre): EVERY input of the borrowed label changes the page signature, so a
    /// page re-renders when the borrow starts or ends. W4: a hung host still holds its lock (Verified, same twins live) but
    /// its beat goes stale. W5: the tier changes while the state does not (S12 and back). W6: a beat that only moves, both
    /// fresh, changes nothing, so a page does not re-render every heartbeat.</summary>
    [Fact]
    public void W4_W5_W6_TheSignature_followsEveryInputOfTheLabel_andNothingElse()
    {
        var fresh = Verified(Lease());
        var stale = Verified(Lease(beat: Now - HostRole.MinStaleWindow - TimeSpan.FromSeconds(1)));
        Assert.Equal(ServiceTier.FullService, Borrow(fresh));
        Assert.Null(Borrow(stale));
        Assert.NotEqual(HostRole.Signature(fresh), HostRole.Signature(stale));                                    // W4
        Assert.NotEqual(HostRole.Signature(Verified(Lease("Available", tier: "Free"))), HostRole.Signature(fresh)); // W5
        Assert.Equal(HostRole.Signature(Verified(Lease(beat: Now.AddSeconds(-20)))), HostRole.Signature(fresh));    // W6
    }

    // ── the wording (INV-B6, H5) ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheWording_namesTheHost_andSaysDemoForADemo()
    {
        const string Svc = HostEngineLease.KindService, Srv = HostEngineLease.KindServer;
        Assert.Equal("Full (service)", ServiceTierCopy.BadgeText(ServiceTier.FullService, Svc));
        Assert.Equal("Full demo (service)", ServiceTierCopy.BadgeText(ServiceTier.FullDemoService, Svc));
        Assert.Equal("Full (server console)", ServiceTierCopy.BadgeText(ServiceTier.FullService, Srv));
        // A7 (lane bundle-community-public-download): "for one SQL instance" is dropped, the free edition is unlimited
        // (TEXT T3, approved by Adrian 2026-12-03).
        Assert.Equal("The SQLTriage service on this PC is licensed Full. This window shows its results. Audits you start here use your own Free licence.",
            ServiceTierCopy.BadgeTitle(ServiceTier.FullService, Svc));
        Assert.Equal("A SQLTriage server console (--server) on this PC is running a Full demo licence. This window shows its results. Audits you start here use your own Free licence.",
            ServiceTierCopy.BadgeTitle(ServiceTier.FullDemoService, Srv));
        Assert.Equal("The SQLTriage service on this PC runs the Full audit. Its results show here. Audits you start in this window use your own Free licence (12 checks).",
            ServiceTierCopy.PillText(ServiceTier.FullService, Svc, 12));
        Assert.Equal("The SQLTriage service on this PC runs the Full audit on a demo licence. Its results show here. Audits you start in this window use your own Free licence.",
            ServiceTierCopy.PillText(ServiceTier.FullDemoService, Svc, 0));   // count unknown: no number is invented
        Assert.Equal("A SQLTriage server console (--server) on this PC is licensed Full. Activating here licenses your own Windows account only.",
            ServiceTierCopy.CardLine(ServiceTier.FullService, Srv));
        // D5/D6: the hidden-instance count line is deleted (A7: the free edition hides no instance).
        Assert.Equal(" It runs at the Full tier.", ServiceTierCopy.NoticeClause(ServiceTier.FullService));
        Assert.Equal(" It runs a Full demo licence.", ServiceTierCopy.NoticeClause(ServiceTier.FullDemoService));
    }

    // ── D1-D10 (the free hidden-instance count line) are deleted with the count (lane bundle-community-public-download A7).

    private SQLTriage.Data.ServerConnectionManager Manager(IBundleAccessor bundle, string[] servers)
    {
        var name = Guid.NewGuid().ToString("N");
        var seats = new SeatRegister(bundle, Microsoft.Extensions.Logging.Abstractions.NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
        return new SQLTriage.Data.ServerConnectionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<SQLTriage.Data.ServerConnectionManager>.Instance,
            seats, WriteServers(servers));
    }

    /// <summary>One record per name; a leading '-' writes the record disabled.</summary>
    private string WriteServers(params string[] servers)
    {
        var list = servers.Select(s => new SQLTriage.Data.Models.ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = s.TrimStart('-'), UseWindowsAuthentication = true, ConnectionTimeout = 2,
            IsEnabled = !s.StartsWith('-'),
        }).ToList();
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-server-connections.json");
        File.WriteAllText(path, JsonSerializer.Serialize(list));
        return path;
    }

    /// <summary>A register whose edition read throws (D9).</summary>
    private sealed class ThrowingCapRegister : ISeatRegister
    {
        public bool IsSeated(string instanceName) => true;
        public SeatFilter Filter(IEnumerable<string> instanceNames) => new(instanceNames.ToList(), Array.Empty<string>());
        public SeatSummary Status() => throw new NotSupportedException();
        public SeatDecision ClaimOnProbe(InstanceFingerprint fingerprint, string instanceName) => throw new NotSupportedException();
        public SeatDecision Release(string fingerprint) => throw new NotSupportedException();
        public SeatDecision ReleaseInstance(string instanceName, IReadOnlyCollection<string>? stillConfigured = null, bool honourLock = false) => throw new NotSupportedException();
        public SeatDecision CanAdmit(int resultingInstanceCount) => new(true, null);
        public bool IsLocked => false;
        public string? VerifyChain() => null;
        public event Action? SeatsChanged { add { } remove { } }
        public bool MayCollect(string instanceName) => true;
        public SeatAdmissionResult AdmitProbed(InstanceFingerprint fingerprint, string instanceName) => throw new NotSupportedException();
    }

    // ── INV-B5: the window's own audits ────────────────────────────────────────────────────────────────────────────

    /// <summary>Every own-licence answer that is a pure function of the accessor, as one string.</summary>
    private static string OwnAnswers(IBundleAccessor b)
    {
        var state = FullTierGate.Evaluate(b);
        var ent = new ContentEntitlements(b);
        return string.Join("|",
            "tier=" + b.Tier, "unlocked=" + b.IsUnlocked, "state=" + state, "available=" + FullTierGate.IsAvailable(b),
            "codeOwned=" + CommunityInstanceCap.IsCodeOwned(b), "seats=" + CommunityInstanceCap.EffectiveSeats(b),
            "entState=" + ent.State,
            "allows=" + string.Join(",", Enum.GetValues<ContentKind>().Select(k => ContentEntitlements.Allows(state, k))),
            "has=" + string.Join(",", Enum.GetValues<ContentKind>().Select(ent.Has)),
            "permitted=" + string.Join(",", new[] { 1, 2, 99 }.Select(b.IsCheckPermitted)));
    }

    [Fact]
    public void INV_B5_AFreeWindow_answersEveryOwnQuestionTheSame_withAVerifiedFullHostPresent()
    {
        var free = new FakeBundleAccessor { Tier = Tier.Free, IsUnlocked = true, Features = new BundleFeatures(false, false, false, new[] { 1, 2 }) };
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NoLease, null, "test", Now);
        var alone = OwnAnswers(free);

        HostRole.StatusForTests.Value = Verified(Lease());
        Assert.Equal(ServiceTier.FullService, HostRole.BorrowedServiceTier(FullTierGate.Evaluate(free), out _));   // HARNESS: the borrow is live
        Assert.Equal(alone, OwnAnswers(free));
        Assert.Equal(FullTierState.FreeTier, FullTierGate.Evaluate(free));
        Assert.True(CommunityInstanceCap.IsCodeOwned(free));
        Assert.Null(CommunityInstanceCap.EffectiveSeats(free));   // A7: the free edition is unlimited
        Assert.All(Enum.GetValues<ContentKind>(), k => Assert.False(new ContentEntitlements(free).Has(k)));
    }
}
