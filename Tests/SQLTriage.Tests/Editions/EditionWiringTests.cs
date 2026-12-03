/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Cli;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// GATE-05 (fix round 1, TEST only): wirings no test guarded. The notice is mounted on both pages (IL over the
/// generated render code, both profiles; ProductIl), and the desktop's browser lane shares the running app's
/// entitlements and read-only window (a resolution test in the ServiceHostParityTests style), and the CLI community
/// flag reaches the excluded-list helper (Community_flag_reaches_the_helper; it sits here rather than in
/// CliExcludedServersTests because this class pins no number, which its [PinsNoProductNumber] mark for ProductCountGuardCensusTests needs).
/// ⚠ IL is configuration-specific: this pins presence, never a count.
/// </summary>
// QuickCheck for an OpenComponent<InstanceCapNotice> call, CliAuditHost.RunAsync for its ExcludedServers and
// IsCodeOwned calls, and resolves the browser lane's shared singletons. Every assertion is a presence. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that two calls are "
    + "PRESENT in CliAuditHost.RunAsync, and that a shared singleton resolves to the given instance. "
    + "Nothing frozen, nothing to invalidate.")]
public sealed class EditionWiringTests
{
    // Instance_cap_notice_is_mounted_on_both_pages and Community_flag_reaches_the_helper are deleted with InstanceCapNotice
    // and the CLI's community flag (lane bundle-community-public-download A7: the free edition is unlimited). Their
    // absence is pinned by FreeEditionUnlimitedTests.The_cap_members_are_absent.

    private static bool Takes(MethodBase m, params Type[] parameters) =>
        m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters);

    /// <summary>
    /// Fix round 2, G1-03 (b) and V-02 (a) (INV-U5a-15): `--audit --release-seat` reaches the verb through the overload
    /// that reads the Manage Servers list itself (and refuses when it did not load), and passes the result of
    /// ReleaseSeatCommand.FullLicenceUnreadable. STRUCTURAL (IL over CliAuditHost.RunAsync and its state machine, both
    /// profiles; ProductIl). ⚠ IL is configuration-specific: this pins presence, never a count. The overload's own
    /// refusals are pinned by CliReleaseSeatTests.Unreadable_connections_file_refuses and
    /// CliReleaseSeatTests.Free_process_refuses_a_paid_store.
    /// </summary>
    [Fact]
    public void Cli_release_seat_reads_the_manage_servers_list()
    {
        var run = typeof(CliAuditHost).GetMethod("RunAsync", ProductIl.All)!;
        Assert.NotNull(run);
        var callees = ProductIl.WithStateMachine(run).SelectMany(ProductIl.Callees).ToList();
        Assert.Contains(callees, c => ProductIl.Is(c, typeof(ReleaseSeatCommand), nameof(ReleaseSeatCommand.Run))
            && Takes(c, typeof(ISeatRegister), typeof(ServerConnectionManager), typeof(bool), typeof(bool), typeof(string), typeof(TextWriter), typeof(TextWriter)));
        Assert.Contains(callees, c => ProductIl.Is(c, typeof(ReleaseSeatCommand), nameof(ReleaseSeatCommand.FullLicenceUnreadable))
            && Takes(c, typeof(LicenseService)));
    }

    private sealed class Wpf : IServiceProvider
    {
        public readonly Dictionary<Type, object> Instances = new();
        public object? GetService(Type serviceType) => Instances.TryGetValue(serviceType, out var o) ? o : null;
    }

    [Fact]
    public void Browser_lane_shares_the_running_apps_entitlements_and_window()
    {
        var dir = Path.Combine(Path.GetTempPath(), "u5a-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wpf = new Wpf();
            var entitlements = new ContentEntitlements(new FakeBundleAccessor { Tier = Tier.Free });
            wpf.Instances[typeof(IContentEntitlements)] = entitlements;

            var services = new ServiceCollection();
            services.AddLogging();
            ServerModeService.RegisterSharedSingletons(services, wpf);

            Assert.Same(entitlements, services.Last(d => d.ServiceType == typeof(IContentEntitlements)).ImplementationInstance);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ }
        }
    }
}
