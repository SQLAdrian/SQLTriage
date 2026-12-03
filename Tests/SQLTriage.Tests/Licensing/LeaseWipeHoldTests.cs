/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// time Full stops at once; the saved key goes only after 24 h of SQLTriage RUNNING time with the condition holding.
/// A renewed or reset lease cancels it; a clock leap picks the "mystical" sentence; OK only hides the message; a
/// revocation still wipes at once (LeaseUnlockTests.Revoked_lease_is_Community_and_the_saved_licence_is_gone_at_once).
/// </summary>
public sealed class LeaseWipeHoldTests : IDisposable
{
    private readonly LeaseHarness _h = new();
    private static readonly DateTime T0 = LeaseHarness.T0;
    public void Dispose() => _h.Dispose();

    /// <summary>A leased bundle whose lease stopped one hour ago (notAfter T0 - 1 h, no grace).</summary>
    private (LicenseService Svc, BundleAccessor Acc, LeaseLog Log) Lapsed()
    {
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddHours(-1), graceHours: 0);
        _h.SaveKey();
        return _h.Boot();
    }

    private static LicenceClockState Store(LeaseHarness h) => new LicenceClockStore(h.SettingsDir).Load();

    [Fact]
    public void The_hold_starts_at_the_stop_time_and_Full_is_off()
    {
        var (svc, acc, _) = Lapsed();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseExpired, svc.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.LapseHold, svc.LastFullFailure.Message);
        Assert.True(svc.LeaseState.HoldActive);
        Assert.True(_h.KeySaved);
        Assert.Equal(LeaseHarness.Id, Store(_h).Hold!.LicenseId);
    }

    [Fact]
    public void Twenty_three_hours_running_keeps_the_key_and_twenty_four_wipes_it()
    {
        var (svc, acc, _) = Lapsed();
        _h.Time.Advance(TimeSpan.FromHours(23));
        svc.RecheckLeaseNow();
        Assert.True(_h.KeySaved);
        Assert.InRange(Store(_h).Hold!.AccumulatedSeconds, 23 * 3600 - 1, 23 * 3600 + 1);

        _h.Time.Advance(TimeSpan.FromHours(1));
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(_h.KeySaved);
        Assert.Equal(LeaseWording.Revoked, svc.LastFullFailure!.Message);
        Assert.Null(Store(_h).Hold);
        Assert.False(LeaseHarness.IsFull(acc));
    }

    [Fact]
    public void Wall_time_alone_does_not_run_the_hold()
    {
        var (svc, _, _) = Lapsed();
        _h.Time.Set(T0.AddDays(30));   // the wall clock moves a month; SQLTriage did not run
        svc.RecheckLeaseNow();
        Assert.True(_h.KeySaved);
        Assert.True(Store(_h).Hold!.AccumulatedSeconds < 1);
    }

    [Fact]
    public void The_hold_carries_across_a_restart()
    {
        var (svc, _, _) = Lapsed();
        _h.Time.Advance(TimeSpan.FromHours(20));
        svc.RecheckLeaseNow();
        svc.Dispose();

        // A new process: the time it was not running adds nothing, what the hold accumulated is on disk.
        _h.Time.Set(_h.Time.Now.UtcDateTime.AddHours(5));
        var (svc2, _, _) = _h.Boot();
        Assert.True(_h.KeySaved);
        _h.Time.Advance(TimeSpan.FromHours(4));
        svc2.RecheckLeaseNow();
        Assert.False(_h.KeySaved);
    }

    [Fact]
    public void A_renewed_lease_inside_the_hold_cancels_it()
    {
        var (svc, acc, _) = Lapsed();
        _h.Time.Advance(TimeSpan.FromHours(10));
        svc.RecheckLeaseNow();
        _h.Lease("b-renewed.lease", "active", _h.Time.Now.UtcDateTime, T0.AddDays(200));
        Assert.True(svc.RecheckLeaseNow());
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.Null(Store(_h).Hold);
        _h.Time.Advance(TimeSpan.FromHours(30));
        svc.RecheckLeaseNow();
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void A_reset_lease_after_a_clock_leap_cancels_it_with_the_mystical_sentence_first()
    {
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0);
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));

        // The wall clock leaps a year in two minutes of running time.
        _h.Time.Advance(TimeSpan.FromMinutes(2));
        _h.Time.Set(_h.Time.Now.UtcDateTime.AddDays(365));
        svc.RecheckLeaseNow();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.True(Store(_h).Hold!.JumpSeen);
        Assert.Equal(LeaseWording.ClockJumpHold, svc.LastFullFailure!.Message);

        // Fixing the clock alone does not cancel: the strict mark remembers.
        _h.Time.Set(T0.AddMinutes(3));
        svc.RecheckLeaseNow();
        Assert.NotNull(Store(_h).Hold);

        // Support's reset lease does.
        _h.Lease("b-reset.lease", "active", T0, T0.AddDays(10), graceHours: 0, reset: true);
        svc.RecheckLeaseNow();
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
        Assert.Null(Store(_h).Hold);
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void OK_hides_the_message_and_leaves_the_hold_running()
    {
        var (svc, _, _) = Lapsed();
        Assert.True(svc.AcknowledgeWipeHold());
        Assert.True(svc.LeaseState.HoldAcknowledged);
        Assert.True(Store(_h).Hold!.Acknowledged);
        _h.Time.Advance(TimeSpan.FromHours(24));
        svc.RecheckLeaseNow();
        Assert.False(_h.KeySaved);
    }
}
