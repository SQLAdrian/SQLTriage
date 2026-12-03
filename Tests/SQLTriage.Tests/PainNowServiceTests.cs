/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// <see cref="PainNowService"/> (lane live-pain-now, R-M4 and INV-P4): per-server previous sample, a shared
/// result under 5 s old, single-flight sampling, and the measured window between its OWN samples.
/// </summary>
public sealed class PainNowServiceTests
{
    private sealed class Rig
    {
        public DateTime Now = new(2026, 9, 27, 10, 0, 0, DateTimeKind.Utc);
        public string Server = @"MSI\NEW2022";
        public int Samples;
        public TaskCompletionSource<bool>? Hold;

        public PainNowService Build() => new(
            () => new PainNowProbe(Server, async ct =>
            {
                Interlocked.Increment(ref Samples);
                if (Hold != null) await Hold.Task;
                return new PainNowSnapshot { Server = Server, SampledUtc = Now, Workers = new WorkerRow(0, 4, 0), Tempdb = new TempdbRow(0), HadrEnabled = false };
            }),
            () => Now,
            NullLogger<PainNowService>.Instance);
    }

    [Fact]
    public async Task A_result_under_five_seconds_old_is_shared_and_not_resampled()
    {
        var rig = new Rig();
        var svc = rig.Build();

        var first = await svc.GetAsync();
        rig.Now = rig.Now.AddSeconds(4.9);
        var second = await svc.GetAsync();

        second.Should().BeSameAs(first);
        rig.Samples.Should().Be(1);
    }

    [Fact]
    public async Task The_second_sample_after_the_cache_expires_measures_the_window_between_the_two()
    {
        var rig = new Rig();
        var svc = rig.Build();

        var first = await svc.GetAsync();
        first.WindowSeconds.Should().BeNull();
        first.WarmingUp.Should().Contain(PainSignal.Waits);

        rig.Now = rig.Now.AddSeconds(15);
        var second = await svc.GetAsync();

        rig.Samples.Should().Be(2);
        second.WindowSeconds.Should().Be(15);
        second.Server.Should().Be(@"MSI\NEW2022");
    }

    [Fact]
    public async Task Each_server_keeps_its_own_previous_sample()
    {
        var rig = new Rig();
        var svc = rig.Build();

        await svc.GetAsync();
        rig.Server = @"MSI\OLD2017";
        rig.Now = rig.Now.AddSeconds(20);
        var other = await svc.GetAsync();

        other.WindowSeconds.Should().BeNull("OLD2017 has no previous sample of its own; NEW2022's must not be used");
        other.Server.Should().Be(@"MSI\OLD2017");
    }

    [Fact]
    public async Task Concurrent_callers_for_one_server_sample_once()
    {
        var rig = new Rig { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var svc = rig.Build();

        var calls = Enumerable.Range(0, 4).Select(_ => Task.Run(() => svc.GetAsync())).ToList();
        await Task.Delay(200);
        rig.Hold.SetResult(true);
        var results = await Task.WhenAll(calls);

        rig.Samples.Should().Be(1);
        results.Distinct().Should().ContainSingle();
    }

    // ── INV-F3 (fix round 1, 2026-09-28): the panel samples what the dashboard beneath it queries ──────────────

    private const string CurrentHost = "sqltriage-lpn-f4-no-such-host-current";
    private const string PickedHost = "sqltriage-lpn-f4-no-such-host-picked";

    /// <summary>
    /// Two enabled records, the CURRENT one on <see cref="CurrentHost"/> and another on <see cref="PickedHost"/>,
    /// and a real <see cref="GlobalInstanceSelector"/> (the fake part is only that neither host exists: nothing
    /// connects). Returns the factory the app registers, built over both.
    /// </summary>
    private static SqlServerConnectionFactory Factory(string dir, string? selected)
    {
        System.IO.Directory.CreateDirectory(dir);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
            seats: null, connectionsFilePath: System.IO.Path.Combine(dir, "connections.json"));
        var current = new ServerConnection { ServerNames = CurrentHost, UseWindowsAuthentication = true };
        var picked = new ServerConnection { ServerNames = PickedHost, UseWindowsAuthentication = true };
        manager.AddConnection(current).Succeeded.Should().BeTrue();
        manager.AddConnection(picked).Succeeded.Should().BeTrue();
        manager.SetCurrentServer(current.Id, ConnectionRetargetGrant.Establish);
        var selector = new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance);
        if (selected != null)
        {
            using var harness = new RbacRound8GateHarness();
            selector.SetSelectedInstance(selected, ConnectionRetargetGrant.ForCaller(harness.Circuit(AppRoles.Operator), "run_scripts"))
                .Should().BeTrue();
        }
        return new SqlServerConnectionFactory(manager, selector, fallbackConnectionString: null);
    }

    /// <summary>
    /// The demo (C:/temp/lpn-demo/shots/05-live-blocking-ag2.png) showed the panel naming one server while the
    /// dashboard's selector named another. The panel must reach the server the dashboard's own panels reach:
    /// QueryExecutor opens each one with <c>SqlServerConnectionFactory.OpenForDatabaseAsync(defaultDatabase)</c> (the same
    /// <c>GetCurrentConnectionString</c> resolution as <c>CreateConnection(database)</c>), which
    /// puts the selector's pick (owned by an enabled record) FIRST and the current record second. So with the
    /// current record on one host and the selector on another, the probe names the SELECTED host, the same one a
    /// panel connection names. Mutation f4 (resolve via the current record, SqlServerConnectionFactory.ServerName)
    /// turns this red.
    /// </summary>
    [Fact]
    public void The_panel_samples_the_instance_the_selector_picked_not_the_current_record()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lpn-f4-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var factory = Factory(dir, PickedHost);
            using var panelConnection = factory.CreateConnection("master");
            using var probe = PainNowSampler.Open(factory);

            probe.Server.Should().Be(PickedHost);
            probe.Server.Should().Be(((Microsoft.Data.SqlClient.SqlConnection)panelConnection).DataSource,
                "the panel and the dashboard's panels resolve through the same call");
            PainNowAnalyzer.SelectionNote(PickedHost, probe.Server).Should().BeNull();

            // "ALL": no record lists it, so both fall to the current record, and the subtitle says so.
            var all = Factory(dir + "-all", "ALL");
            using var allPanel = all.CreateConnection("master");
            using var allProbe = PainNowSampler.Open(all);
            allProbe.Server.Should().Be(CurrentHost);
            allProbe.Server.Should().Be(((Microsoft.Data.SqlClient.SqlConnection)allPanel).DataSource);
            PainNowAnalyzer.SelectionNote("ALL", allProbe.Server).Should().Be($"(all instances selected; showing {CurrentHost})");
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ }
            try { System.IO.Directory.Delete(dir + "-all", recursive: true); } catch { /* test cleanup */ }
        }
    }
}
