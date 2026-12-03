/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane toast-broadcast-to-every-circuit (2026-10-27): what the two toast routes DO, driven directly. Each
/// <see cref="ToastService"/> here stands for one circuit; one <see cref="ToastBroadcast"/> stands for the process's engine
/// bus. INV-T1: a circuit's own toast never reaches another circuit. INV-T2: an engine toast reaches every circuit the ONE
/// audience method admits, and no other. The structure (who may call what) is <c>ToastRoutingCensusTests</c>; the three
/// real host containers are <c>ToastRoutingHostDiTests</c>.
/// </summary>
public sealed class ToastRoutingBehaviourTests
{
    private static (ToastService Circuit, List<ToastNotification> Seen) Circuit(ToastBroadcast bus, Func<bool>? admits = null)
    {
        var circuit = admits == null ? new ToastService(bus) : new ToastService(bus, admits);
        var seen = new List<ToastNotification>();
        circuit.OnShow += n => seen.Add(n);
        return (circuit, seen);
    }

    [Fact]
    public void A_circuits_own_toast_is_painted_in_that_circuit_only()
    {
        var bus = new ToastBroadcast();
        var (a, seenA) = Circuit(bus);
        var (_, seenB) = Circuit(bus);

        a.ShowSuccess("Forced GC", "Reclaimed 1 MB");
        a.ShowError("Save failed", "disk full");

        Assert.Equal(2, seenA.Count);
        Assert.Empty(seenB);
    }

    [Fact]
    public void An_engine_toast_reaches_every_admitting_circuit_and_no_denying_one()
    {
        var bus = new ToastBroadcast();
        var (_, seenA) = Circuit(bus, () => true);
        var (_, seenB) = Circuit(bus, () => true);
        var (_, seenDenied) = Circuit(bus, () => false);

        bus.ShowError("Nightly CHECKDB", "Failed on SQL1: timeout", 6000);

        Assert.Single(seenA);
        Assert.Single(seenB);
        Assert.Empty(seenDenied);
        Assert.Equal("Nightly CHECKDB", seenA[0].Title);
        Assert.Equal("Failed on SQL1: timeout", seenA[0].Message);
        Assert.Equal(ToastType.Error, seenA[0].Type);
        Assert.Equal(6000, seenA[0].Duration);
    }

    [Fact]
    public void Each_circuit_composes_its_own_copy_of_an_engine_toast()
    {
        var bus = new ToastBroadcast();
        ToastNotification? raw = null;
        bus.OnShow += n => raw = n;
        var (_, seenA) = Circuit(bus);
        var (_, seenB) = Circuit(bus);

        bus.ShowAlert("Blocking", "spid 58 blocked 12 sessions", critical: true);

        Assert.NotNull(raw);
        Assert.Single(seenA);
        Assert.Single(seenB);
        Assert.NotSame(seenA[0], seenB[0]);
        Assert.NotSame(raw, seenA[0]);
        Assert.NotEqual(seenA[0].Id, seenB[0].Id);
        Assert.True(seenA[0].IsAlert);
        seenA[0].IsVisible = true;
        Assert.False(seenB[0].IsVisible, "one circuit showing or dismissing its copy must not change another's");
    }

    [Fact]
    public void A_disposed_circuit_no_longer_hears_the_broadcast()
    {
        var bus = new ToastBroadcast();
        var (a, seenA) = Circuit(bus);
        var (_, seenB) = Circuit(bus);

        a.Dispose();
        bus.ShowInfo("Restore-verify", "Verified 3 backups");

        Assert.Empty(seenA);
        Assert.Single(seenB);
        a.Dispose();   // idempotent: DI may dispose twice in odd teardown orders
    }

    [Fact]
    public void A_circuit_whose_handler_throws_does_not_stop_the_others_or_the_engine()
    {
        var bus = new ToastBroadcast();
        var (broken, _) = Circuit(bus);
        broken.OnShow += _ => throw new InvalidOperationException("a torn-down renderer");
        var (_, seenB) = Circuit(bus);

        var thrown = Record.Exception(() => bus.ShowWarning("Scheduled report", "Nothing to send"));

        Assert.Null(thrown);
        Assert.Single(seenB);
    }

    [Fact]
    public void An_audience_check_that_throws_answers_no()
    {
        var bus = new ToastBroadcast();
        var (c, seen) = Circuit(bus, () => throw new ObjectDisposedException("AppUserState"));

        Assert.False(c.AdmitsBroadcast());
        bus.ShowError("engine", "x");
        Assert.Empty(seen);
    }

    [Fact]
    public void A_circuit_built_without_a_user_admits_and_a_hand_built_one_has_its_own_bus()
    {
        var bus = new ToastBroadcast();
        var withNoUser = new ToastService(bus, (SQLTriage.Data.Services.AppUserState?)null);
        Assert.True(withNoUser.AdmitsBroadcast());

        // The parameterless constructor (57 test sites) is a circuit with a private bus: it hears no other bus.
        var standalone = new ToastService();
        var seen = new List<ToastNotification>();
        standalone.OnShow += n => seen.Add(n);
        bus.ShowError("engine", "x");
        Assert.Empty(seen);
        standalone.ShowSuccess("own", "toast");
        Assert.Single(seen);
    }

    /// <summary>Critic C4: the Notifications switch is the admin's INSTALL setting, so it reaches every circuit.</summary>
    [Fact]
    public void The_notifications_switch_is_install_wide()
    {
        var bus = new ToastBroadcast();
        var (a, _) = Circuit(bus);
        var (b, seenB) = Circuit(bus);

        a.Enabled = false;

        Assert.False(bus.Enabled);
        Assert.False(b.Enabled);
        b.ShowSuccess("Forced GC", "Reclaimed 1 MB");
        bus.ShowInfo("engine info", "x");
        Assert.Empty(seenB);
        b.ShowError("Save failed", "errors survive the switch");
        Assert.Single(seenB);

        a.Enabled = true;
        b.ShowSuccess("Forced GC", "Reclaimed 1 MB");
        Assert.Equal(2, seenB.Count);
    }

    /// <summary>Critic C4, live L4 unit-proved: one circuit's flood mute does not mute another circuit.</summary>
    [Fact]
    public void One_circuits_flood_mute_does_not_mute_another()
    {
        var bus = new ToastBroadcast();
        var (a, seenA) = Circuit(bus);
        var (b, seenB) = Circuit(bus);
        var aMuteEvents = 0;
        var bMuteEvents = 0;
        a.MuteStateChanged += () => aMuteEvents++;
        b.MuteStateChanged += () => bMuteEvents++;

        a.MuteFor(5);
        bus.ShowAlert("CPU high", "92%");

        Assert.True(a.IsMuted);
        Assert.False(b.IsMuted);
        Assert.Empty(seenA);
        Assert.Equal(1, a.SuppressedAlertCount);
        Assert.Single(seenB);
        Assert.Equal(0, b.SuppressedAlertCount);
        Assert.Equal(2, aMuteEvents);   // engaged, then one alert dropped
        Assert.Equal(0, bMuteEvents);
    }
}
