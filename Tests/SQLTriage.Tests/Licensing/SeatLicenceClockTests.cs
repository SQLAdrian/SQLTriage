/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// M1 (lane bundle-licence-seats): the seat register judges time on the LICENCE clock (IBundleAccessor.LicenceNowUtc,
/// = max(PC clock, high-water - 48 h)), and its seat-event stamp is floored at max(licence now, high-water, the latest
/// stamp in the log), because that stamp orders the seats.
///
/// <para>Every "set back" clock in these tests is the REAL PC clock and the licence clock's mark sits AHEAD of it, so a
/// mutation that puts a bare DateTime.UtcNow back into a compare or a stamp reads the set-back time and goes red.</para>
/// Census twin: LicenceClockReadCensusTests (the allow-list holds no SeatRegister member any more).
/// </summary>
public sealed class SeatLicenceClockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "m1-seat-clock-" + Guid.NewGuid().ToString("N"));
    private int _seq;

    public SeatLicenceClockTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static FakeBundleAccessor Bundle(Tier tier, int? seats = null) => new()
    {
        IsUnlocked = true,
        Tier = tier,
        Features = new BundleFeatures(false, true, tier == Tier.Full, Array.Empty<int>(), InstanceSeats: seats),
    };

    private static void SetState(FakeBundleAccessor b, Tier tier, int? seats = null)
    {
        b.Tier = tier;
        b.IsUnlocked = true;
        b.Features = new BundleFeatures(false, true, tier == Tier.Full, Array.Empty<int>(), InstanceSeats: seats);
        b.RaiseStateChanged();
    }

    private SeatRegister RegisterAt(string name, IBundleAccessor bundle) =>
        new(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));

    private InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_seq),
    };

    // The community read-only window and its three clock facts are deleted with the window (lane
    // bundle-community-public-download A7: the free edition is unlimited).

    /// <summary>Done (c): a claim appended with the clock set back does not sort ahead of a seat already held, now or
    /// after a restart. Mutation m1c: AppendEvent stamps the bare DateTime.UtcNow. A test cannot move the bare clock, so the
    /// order alone cannot catch that (both bare stamps run forward in real time; window 12 measured it GREEN); the STAMPS can:
    /// both events must carry licence time (A at the licence clock, ten days past the PC; B floored at A's stamp), which the
    /// restart reads back from event_utc. Under m1c both stamps are the PC clock, ten days early: red.</summary>
    [Fact]
    public void A_claim_made_with_the_clock_set_back_does_not_sort_ahead_of_the_held_seat()
    {
        var pc = DateTime.UtcNow;
        var bundle = Bundle(Tier.Full, seats: 1);
        var clock = bundle.UseManualClock(pc.AddDays(10));
        var name = "order-" + Guid.NewGuid().ToString("N");
        var seats = RegisterAt(name, bundle);

        Assert.True(seats.ClaimOnProbe(Fp("A"), "A").Allowed);
        clock.Set(pc);   // set back 10 days, to the PC clock
        Assert.False(seats.ClaimOnProbe(Fp("B"), "B").Allowed);

        void AssertOrder(SeatSummary s)
        {
            var a = s.Rows.Single(r => r.Alias == "A");
            var b = s.Rows.Single(r => r.Alias == "B");
            Assert.Equal(SeatState.Seated, a.State);
            Assert.Equal(SeatState.OverAllocated, b.State);
            Assert.True(b.ClaimedUtc >= a.ClaimedUtc, $"B stamped {b.ClaimedUtc:o} before A {a.ClaimedUtc:o}");
            // The stamps are licence time, not the PC clock (pc). Nine days leaves room for any effective-now rule of the clock.
            Assert.True(a.ClaimedUtc >= pc.AddDays(9), $"A stamped {a.ClaimedUtc:o}: the PC clock, not the licence clock ({pc.AddDays(10):o})");
            Assert.True(b.ClaimedUtc >= pc.AddDays(9), $"B stamped {b.ClaimedUtc:o}: the set-back PC clock, not floored at A's stamp");
        }

        AssertOrder(seats.Status());
        AssertOrder(RegisterAt(name, bundle).Status());   // a restart deals the seats from the stamps
        Assert.True(seats.IsSeated("A"));
        Assert.False(seats.IsSeated("B"));
    }

    /// <summary>The first claim on an empty log is floored at the high-water mark, not only at earlier stamps.</summary>
    [Fact]
    public void A_first_claim_is_stamped_no_earlier_than_the_high_water_mark()
    {
        var pc = DateTime.UtcNow;
        var bundle = Bundle(Tier.Full, seats: 2);
        bundle.UseManualClock(pc);
        var mark = pc.AddHours(30);
        bundle.PublishHighWater(mark);
        var seats = RegisterAt("mark-" + Guid.NewGuid().ToString("N"), bundle);

        Assert.True(seats.ClaimOnProbe(Fp("A"), "A").Allowed);

        Assert.Equal(mark, seats.Status().Rows.Single().ClaimedUtc);
    }

    /// <summary>
    /// The stated limit of the seam: until LicenseService is constructed the accessor holds a FRESH licence clock (the PC
    /// clock, no mark). A register built before it reads LicenseService's shared clock from then on, because it reads
    /// IBundleAccessor.LicenceNowUtc at call time (LicenseService replaces BundleAccessor.LicenceClock in its constructor).
    /// </summary>
    [Fact]
    public void A_register_built_before_LicenseService_reads_the_shared_clock_once_it_exists()
    {
        var acc = new BundleAccessor();   // no bundle: the free edition
        var seats = RegisterAt("shared-" + Guid.NewGuid().ToString("N"), acc);

        // Before LicenseService: the fresh clock (the PC clock, no high-water mark). This is the window that stays open.
        IBundleAccessor view = acc;
        var before = DateTime.UtcNow;
        var fresh = view.LicenceNowUtc;
        Assert.InRange(fresh, before.AddSeconds(-5), DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(DateTime.MinValue, view.LicenceHighWaterUtc);

        using var h = new LeaseHarness(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc));
        using var svc = new LicenseService(new LeaseLog(), h.Settings(), acc)
        { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */,
            InstallDirOverrideForTests = h.InstallDir,
            SigningKeysForTests = BundleFixtureFactory.TestSigningKeys,
            TimeProviderForTests = h.Time,
        };

        Assert.Same(svc.LicenceClock, acc.LicenceClock);
        Assert.Equal(h.Time.Now.UtcDateTime, view.LicenceNowUtc);

        // The register, built first, now stamps on the shared clock: a claim (the free edition still records fingerprints,
        // A7) is stamped at 2031.
        Assert.True(seats.ClaimOnProbe(Fp("A"), "A").Allowed);
        Assert.Equal(h.Time.Now.UtcDateTime, seats.Status().Rows.Single().ClaimedUtc);
    }
}
