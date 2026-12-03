/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L4, the u8-c35 cases (lane licence-leases-and-revocation; Q7 confirmed (a): uncapped raise + reset lease).
/// effectiveNow = max(clock, highWater - 48 h), through LicenseService with a manual clock.
/// </summary>
public sealed class LicenceClockRollbackTests : IDisposable
{
    private readonly LeaseHarness _h = new();
    private static readonly DateTime T0 = LeaseHarness.T0;
    public void Dispose() => _h.Dispose();

    [Fact]
    public void Rollback_within_48h_uses_the_clock()
    {
        _h.Bundle(leaseRequired: null);
        _h.SaveKey();
        _h.Boot();
        _h.Time.Set(T0.AddHours(-24));
        var (svc, _, _) = _h.Boot();
        Assert.Equal(T0.AddHours(-24), svc.LicenceClock.EffectiveNowUtc);
        Assert.False(svc.LicenceClock.IsBehind);
        Assert.Null(svc.LeaseState.ClockNotice);
    }

    [Fact]
    public void Rollback_beyond_48h_is_judged_at_the_mark()
    {
        _h.Bundle(leaseRequired: null, expiryUtc: BundleFixtureFactory.Iso(T0.AddDays(1)));
        _h.SaveKey();
        _h.Time.Set(T0.AddDays(3));
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));
        _h.Time.Set(T0);   // 72 h back
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(T0.AddDays(1), svc.LicenceClock.EffectiveNowUtc);
        Assert.Equal(LeaseWording.ClockBehind(T0.AddDays(3)), svc.LeaseState.ClockNotice);
    }

    [Fact]
    public void Lapse_then_clock_back_is_denied()
    {
        // The C-1 case (critic/clock_model.py): let the lease end, then set the clock back inside it.
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0);
        _h.SaveKey();
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));
        _h.Time.Set(T0.AddDays(30));
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));
        _h.Time.Set(T0.AddDays(1));
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(T0.AddDays(28), svc.LicenceClock.EffectiveNowUtc);
    }

    [Fact]
    public void Forward_glitch_then_reset_lease_is_recovered_and_a_replayed_reset_is_not()
    {
        _h.Bundle(leaseRequired: null, expiryUtc: BundleFixtureFactory.Iso(T0.AddDays(100)));
        _h.SaveKey();
        _h.Time.Set(T0.AddDays(400));   // forward glitch
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));
        _h.Time.Set(T0);                // clock corrected: the mark still remembers
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));

        _h.Lease("reset.lease", "active", T0.AddHours(-1), T0.AddDays(30), graceHours: 0, reset: true);
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));

        // A second glitch: the SAME (older) reset lease, replayed, does nothing.
        _h.Time.Set(T0.AddDays(400));
        _h.Boot();
        _h.Time.Set(T0);
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));
    }

    [Fact]
    public void A_reset_lease_for_a_licence_not_installed_does_nothing()
    {
        _h.Bundle(leaseRequired: null, expiryUtc: BundleFixtureFactory.Iso(T0.AddDays(100)));
        _h.SaveKey();
        _h.Time.Set(T0.AddDays(400));
        _h.Boot();
        _h.Time.Set(T0);
        _h.Lease("reset.lease", "active", T0.AddHours(-1), T0.AddDays(30), graceHours: 0,
            licenseId: LeaseHarness.OtherId, customer: "OTHER", reset: true);
        Assert.False(LeaseHarness.IsFull(_h.Boot().Acc));
    }

    [Fact]
    public void Store_deleted_is_the_signed_floor()
    {
        _h.Bundle(leaseRequired: null, expiryUtc: BundleFixtureFactory.Iso(T0.AddDays(100)));
        _h.SaveKey();
        _h.Time.Set(T0.AddDays(400));
        _h.Boot();
        File.Delete(_h.ClockFile);
        _h.Time.Set(T0);
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));
    }

    [Fact]
    public void Store_corrupt_is_the_floor_and_a_warning()
    {
        _h.Bundle(leaseRequired: null);
        _h.SaveKey();
        File.WriteAllBytes(_h.ClockFile, new byte[] { 9, 9, 9 });
        var (_, acc, log) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.Contains(log.All, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning && l.Text.Contains("could not be read"));
    }

    [Fact]
    public void Effective_now_rule()
    {
        Assert.Equal(TimeSpan.FromHours(48), LicenceClock.RollbackAllowance);
        Assert.Equal(T0, LicenceClock.Effective(T0, DateTime.MinValue));
        Assert.Equal(T0, LicenceClock.Effective(T0, T0.AddHours(47)));
        Assert.Equal(T0.AddHours(2), LicenceClock.Effective(T0, T0.AddHours(50)));
        var raised = LicenceClockRules.Raise(LicenceClockState.Empty with { MarkUtc = T0 }, T0.AddDays(500));
        Assert.Equal(T0.AddDays(500), raised.MarkUtc);   // uncapped
    }
}
