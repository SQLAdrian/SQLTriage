/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Editions;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>INV-L7 (lane licence-leases-and-revocation): the recheck is serialised, quiet when nothing changed, and
/// stopped by Dispose; only the two long-running hosts start it.</summary>
public sealed class LeaseRecheckTimerTests : IDisposable
{
    private readonly LeaseHarness _h = new();
    private static readonly DateTime T0 = LeaseHarness.T0;
    public void Dispose() => _h.Dispose();

    private (LicenseService Svc, BundleAccessor Acc) FullLeased()
    {
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        return (svc, acc);
    }

    [Fact]
    public void A_no_change_recheck_fires_no_BundleStateChanged()
    {
        var (svc, acc) = FullLeased();
        var events = 0;
        acc.BundleStateChanged += (_, _) => Interlocked.Increment(ref events);
        _h.Time.Advance(TimeSpan.FromHours(1));
        Assert.False(svc.RecheckLeaseNow());
        Assert.False(svc.Recheck(TimeSpan.Zero));
        Assert.Equal(0, events);

        // Something changed (a new lease file): the pass runs.
        _h.Lease("b.lease", "active", T0, T0.AddDays(200));
        Assert.True(svc.RecheckLeaseNow());
        Assert.True(events > 0);
    }

    [Fact]
    public void A_recheck_after_the_stop_time_runs_the_pass()
    {
        var (svc, acc) = FullLeased();
        _h.Time.Advance(TimeSpan.FromDays(200));
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(LeaseHarness.IsFull(acc));
    }

    [Fact]
    public void Deactivate_during_a_recheck_ends_Free()
    {
        var (svc, acc) = FullLeased();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 1;
        svc.InsideUnlockPassForTests = () =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        };
        _h.Lease("b.lease", "active", T0, T0.AddDays(200));   // a change, so the recheck runs a pass
        var recheck = Task.Run(() => svc.RecheckLeaseNow());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var deactivate = Task.Run(() => svc.Deactivate());
        Assert.False(deactivate.Wait(TimeSpan.FromMilliseconds(300)), "Deactivate must wait for the running pass");
        release.Set();
        Assert.True(recheck.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(deactivate.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.False(_h.KeySaved);
    }

    [Fact]
    public void The_timer_ticks_and_Dispose_stops_it()
    {
        var (svc, _) = FullLeased();
        svc.StartLeaseRecheck(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var sw = Stopwatch.StartNew();
        while (svc.RecheckTicksForTests == 0 && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(10);
        Assert.True(svc.RecheckTicksForTests > 0, "StartLeaseRecheck started no timer");
        svc.Dispose();
        var after = svc.RecheckTicksForTests;
        Thread.Sleep(300);
        Assert.InRange(svc.RecheckTicksForTests, after, after + 1);
        svc.Dispose();   // idempotent
        Assert.Equal(TimeSpan.FromHours(1), LicenseService.LeaseRecheckPeriod);
    }

    [Fact]
    public void Only_the_long_running_hosts_start_the_recheck()
    {
        var start = typeof(LicenseService).GetMethod(nameof(LicenseService.StartLeaseRecheck), Type.EmptyTypes)!;
        var owners = ProductIl.AllCalls()
            .Where(c => c.Callee is System.Reflection.MethodInfo mi && mi == start)
            .Select(c => ProductIl.OwnerOf(c.Caller).Type.Name)
            .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        // A SET, not a count: exactly the desktop host and the Windows-service host (never a CLI host).
        Assert.Equal(new[] { "App", "WindowsServiceHost" }, owners.ToArray());
    }
}
