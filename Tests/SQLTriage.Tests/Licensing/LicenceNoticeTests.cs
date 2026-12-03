/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// Stage 2 C (lane licence-leases-and-revocation): AlertEvaluationService.NotifyLicence sends each of a leased licence's
/// three transitions once, through the configured channels, across restarts, from the one host that runs alerts. The
/// status is a REAL LicenseService over LeaseHarness (its sent markers live in licence-clock.dat); the engine is
/// U3EngineHarness with a webhook channel. Modelled on EngineHealthNoticeTests.
/// </summary>
public sealed class LicenceNoticeTests : IDisposable
{
    private static readonly DateTime T0 = LeaseHarness.T0;
    private readonly LeaseHarness _h = new();
    private readonly List<IDisposable> _dispose = new();

    public void Dispose()
    {
        HostRole.StatusForTests.Value = null;
        foreach (var d in _dispose) { try { d.Dispose(); } catch { /* best effort */ } }
        _h.Dispose();
    }

    private const string Ending = AlertEvaluationService.LicenceEndingTitle;
    private const string Stopped = AlertEvaluationService.LicenceKeyRemovedTitle;
    private const string Hold = AlertEvaluationService.LicenceHoldTitle;

    private U3EngineHarness Engine(ILicenceLeaseStatus? status, string hostKind = "service")
    {
        // No host lease unless a test sets one: the decision never reads this box's real service lease.
        HostRole.StatusForTests.Value ??= Lapsed;
        var e = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly(), hostKind: hostKind, leaseStatus: status);
        _dispose.Add(e);
        return e;
    }

    private static int Notices(U3EngineHarness e, string title) { lock (e.Toasts) return e.Toasts.Count(t => t.Title == title); }

    private static string MessageOf(U3EngineHarness e, string title) { lock (e.Toasts) return e.Toasts.Single(t => t.Title == title).Message; }

    private static async Task Tick(U3EngineHarness e)
    {
        e.Engine.NotifyLicenceForTests();
        await e.Engine.LastLicenceDispatch;
    }

    /// <summary>A leased bundle, its lease ending T0 + 10 d with 168 h grace (stops T0 + 17 d), the key saved, booted.</summary>
    private LicenseService Leased()
    {
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc), "HARNESS: the leased bundle is Full");
        return svc;
    }

    private static HostLeaseStatus Verified() => new(LeaseVerdict.Verified, new HostEngineLease
    {
        Pid = 1, HostKind = HostEngineLease.KindService, ExePath = "x", Build = 1, HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 3600 }, StringComparer.Ordinal),
    }, "test: verified");

    private static readonly HostLeaseStatus Lapsed = new(LeaseVerdict.NotHeld, null, "test: the service stopped");

    [Fact]
    public async Task Each_phase_fires_once()
    {
        var svc = Leased();
        var e = Engine(svc);

        await Tick(e);                                   // T0: 10 days out, before the 7-day window
        Assert.Equal(0, e.WebhookPosts);

        _h.Time.Advance(TimeSpan.FromDays(4));           // 6 days before notAfterUtc
        await Tick(e);
        await Tick(e);
        Assert.Equal(1, Notices(e, Ending));
        Assert.Equal(1, e.WebhookPosts);
        Assert.Equal(LeaseWording.EndingSoon(T0.AddDays(10), T0.AddDays(17)), MessageOf(e, Ending));

        _h.Time.Advance(TimeSpan.FromDays(13) + TimeSpan.FromHours(1));   // past the stop time: the wipe hold starts
        Assert.True(svc.RecheckLeaseNow());
        await Tick(e);
        await Tick(e);
        Assert.Equal(1, Notices(e, Hold));
        Assert.Equal(1, Notices(e, Ending));
        Assert.Equal(2, e.WebhookPosts);
        Assert.Equal(LeaseWording.LapseHold, MessageOf(e, Hold));

        _h.Time.Advance(TimeSpan.FromHours(24));         // the hold runs out: the key is removed
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(_h.KeySaved);
        await Tick(e);
        await Tick(e);
        Assert.Equal(1, Notices(e, Stopped));
        Assert.Equal(1, Notices(e, Hold));
        Assert.Equal(3, e.WebhookPosts);
        Assert.Equal(LeaseWording.Revoked, MessageOf(e, Stopped));
    }

    [Fact]
    public async Task The_ending_soon_window_opens_seven_days_before_notAfter()
    {
        var svc = Leased();
        var e = Engine(svc);
        _h.Time.Advance(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(1));   // 7 d + 1 min before notAfterUtc
        await Tick(e);
        Assert.Equal(0, e.WebhookPosts);
        _h.Time.Advance(TimeSpan.FromMinutes(2));                           // 7 d - 1 min before
        await Tick(e);
        Assert.Equal(1, Notices(e, Ending));
        Assert.Equal(1, e.WebhookPosts);
    }

    [Fact]
    public async Task A_restart_does_not_refire()
    {
        var svc = Leased();
        _h.Time.Advance(TimeSpan.FromDays(4));
        var first = Engine(svc);
        await Tick(first);
        Assert.Equal(1, first.WebhookPosts);

        // A new process: a new LicenseService and a new engine over the same licence-clock.dat.
        var (svc2, _, _) = _h.Boot();
        var second = Engine(svc2);
        await Tick(second);
        Assert.Equal(0, second.WebhookPosts);
        Assert.Equal(0, Notices(second, Ending));

        // The next transition still fires once on the restarted host.
        _h.Time.Advance(TimeSpan.FromDays(13) + TimeSpan.FromHours(1));
        Assert.True(svc2.RecheckLeaseNow());
        await Tick(second);
        await Tick(second);
        Assert.Equal(1, Notices(second, Hold));
        Assert.Equal(1, second.WebhookPosts);
    }

    /// <summary>INV-L12 (fix brief v3, gate finding 3): the key-removed notice is rebuilt from the store's wipe record, so
    /// a process that wiped the key and stopped before its watchdog tick still sends it once from the next process,
    /// and a third process sends nothing (the claim marker, keyed by the record's time).</summary>
    [Fact]
    public async Task A_Stop_notice_survives_a_restart_before_the_watchdog_tick()
    {
        var svc = Leased();
        _h.Time.Advance(TimeSpan.FromDays(17) + TimeSpan.FromHours(1));   // past the stop time: the hold starts
        Assert.True(svc.RecheckLeaseNow());
        _h.Time.Advance(TimeSpan.FromHours(24));                         // the hold runs out: the key is removed
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(_h.KeySaved);
        // No tick ran in that process. A new process: a new LicenseService and a new engine over the same store.
        var (svc2, _, _) = _h.Boot();
        var second = Engine(svc2);
        await Tick(second);
        await Tick(second);
        Assert.Equal(1, Notices(second, Stopped));
        Assert.Equal(1, second.WebhookPosts);
        Assert.Equal(LeaseWording.Revoked, MessageOf(second, Stopped));

        var (svc3, _, _) = _h.Boot();
        var third = Engine(svc3);
        await Tick(third);
        Assert.Equal(0, third.WebhookPosts);
    }

    /// <summary>g15 (fix brief v3): the engine gets the licence status through the REAL registration. The real
    /// AddSharedServices graph, with the engine's own required dependencies replaced by the harness's scratch ones (the
    /// shipped ones read this PC's files) and its optional ones removed so their constructors never run; the
    /// AlertEvaluationService, LicenseService and ILicenceLeaseStatus registrations are the shipped ones.</summary>
    [Fact]
    public void The_real_registration_gives_the_engine_the_licence_status()
    {
        var scratch = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly());
        _dispose.Add(scratch);
        IConfiguration configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddSharedServices(configuration);

        // Last registration wins: scratch instances for the engine's required dependencies and the settings file.
        services.AddSingleton(_h.Settings());
        services.AddSingleton(scratch.Definitions);
        services.AddSingleton(scratch.History);
        services.AddSingleton(new AlertingService(Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertingService>.Instance,
            System.IO.Path.Combine(scratch.Dir, "alert-thresholds.json")));
        services.AddSingleton(scratch.Connections);
        services.AddSingleton(scratch.Toast);
        services.AddSingleton(scratch.Channels);
        services.AddSingleton((SQLTriage.Data.Caching.liveQueriesCacheStore)typeof(U3EngineHarness)
            .GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scratch)!);
        services.AddSingleton<SQLTriage.Data.Scheduling.IQueryOrchestrator>(new U3InlineOrchestrator());
        services.RemoveAll<AlertBaselineService>();
        services.RemoveAll<ConnectionHealthService>();
        services.RemoveAll<SqlConnectionPoolService>();
        services.RemoveAll<ServerCircuitBreakerService>();
        services.RemoveAll<AuditLogService>();

        using var provider = services.BuildServiceProvider();
        var engine = provider.GetRequiredService<AlertEvaluationService>();
        var status = typeof(AlertEvaluationService).GetField("_leaseStatus", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(engine);
        Assert.NotNull(status);
        Assert.Same(provider.GetRequiredService<LicenseService>(), status);
    }

    [Fact]
    public async Task A_deferred_desktop_is_silent_and_claims_nothing()
    {
        var svc = Leased();
        _h.Time.Advance(TimeSpan.FromDays(4));
        var desktop = Engine(svc, hostKind: "desktop");
        HostRole.StatusForTests.Value = Verified();
        await Tick(desktop);
        Assert.Equal(0, desktop.WebhookPosts);
        Assert.Equal(0, Notices(desktop, Ending));
        Assert.Empty(new LicenceClockStore(_h.SettingsDir).Load().Notices ?? Array.Empty<LicenceNoticeMarker>());

        HostRole.StatusForTests.Value = Lapsed;          // the service stopped: this window runs alerts again
        await Tick(desktop);
        Assert.Equal(1, desktop.WebhookPosts);
    }

    [Fact]
    public async Task Community_with_the_switch_off_is_silent()
    {
        var svc = Leased();
        _h.Time.Advance(TimeSpan.FromDays(4));
        var e = Engine(svc);
        e.Engine.CommunityBuildForTests = true;           // the switch is undecided in the default AlertGlobalDefaults
        await Tick(e);
        Assert.Equal(0, e.WebhookPosts);
        Assert.Equal(0, Notices(e, Ending));
        Assert.Empty(new LicenceClockStore(_h.SettingsDir).Load().Notices ?? Array.Empty<LicenceNoticeMarker>());
    }

    [Fact]
    public async Task A_null_status_is_silent()
    {
        var e = Engine(null);
        await Tick(e);
        Assert.Equal(0, e.WebhookPosts);
        lock (e.Toasts) Assert.Empty(e.Toasts);
    }

    [Fact]
    public void The_store_claims_a_notice_once_and_keeps_it_across_instances()
    {
        var store = new LicenceClockStore(_h.SettingsDir);
        Assert.True(store.TryClaimNotice(LeaseHarness.Id, LicenceNoticePhase.EndingSoon, T0));
        Assert.False(store.TryClaimNotice(LeaseHarness.Id, LicenceNoticePhase.EndingSoon, T0));
        Assert.False(new LicenceClockStore(_h.SettingsDir).TryClaimNotice(LeaseHarness.Id, LicenceNoticePhase.EndingSoon, T0));
        // Another phase, another key, another id: each its own first time.
        Assert.True(store.TryClaimNotice(LeaseHarness.Id, LicenceNoticePhase.Stopped, T0));
        Assert.True(store.TryClaimNotice(LeaseHarness.Id, LicenceNoticePhase.EndingSoon, T0.AddDays(180)));
        Assert.True(store.TryClaimNotice(LeaseHarness.OtherId, LicenceNoticePhase.EndingSoon, T0));
        Assert.Equal(4, store.Load().Notices!.Count);
    }
}
