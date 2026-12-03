/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Invariant I3 (lane server-capture-nopants-gate, 2026-10-09): a capture the product started is noticed ("may cause
/// unexpected overhead") until it stops, across a restart; the Kill control's UI half (critic C15). Registry:
/// <see cref="CaptureOverheadRegistry"/>; banner: <see cref="CaptureOverheadBanner"/>.
/// </summary>
public class CaptureOverheadNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "npg-captures-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, CaptureOverheadRegistry.FileName);

    public CaptureOverheadNoticeTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void A_started_capture_is_kept_across_a_restart_and_dropped_when_it_stops()
    {
        var r = new CaptureOverheadRegistry(FilePath);
        r.Add("SRV1", "ErrorMonitor");
        r.Add("SRV1", "ErrorMonitor");             // idempotent
        r.Add("SRV2", "DeadlockMonitor");
        Assert.Equal(2, r.Captures.Count);

        var afterRestart = new CaptureOverheadRegistry(FilePath);
        Assert.Equal(2, afterRestart.Captures.Count);

        afterRestart.Remove("srv1", "errormonitor"); // server and session names compare case-insensitively
        Assert.Single(afterRestart.Captures);
        Assert.Single(new CaptureOverheadRegistry(FilePath).Captures);
    }

    [Fact]
    public void Reconcile_drops_what_the_server_no_longer_runs_and_never_adds()
    {
        var r = new CaptureOverheadRegistry(FilePath);
        r.Add("SRV1", "ErrorMonitor");
        r.Add("SRV1", "DeadlockMonitor");
        r.Add("SRV2", "ErrorMonitor");

        r.Reconcile("SRV1", new[] { "DeadlockMonitor", "system_health", "BlockingAndDeadlocks" });
        var left = r.Captures;
        Assert.Equal(2, left.Count);
        Assert.Contains(left, c => c.Server == "SRV1" && c.SessionName == "DeadlockMonitor");
        Assert.Contains(left, c => c.Server == "SRV2");                       // another server is untouched
        Assert.DoesNotContain(left, c => c.SessionName == "system_health"); // never added by a read
        Assert.DoesNotContain(left, c => c.SessionName == "BlockingAndDeadlocks"); // C9: baseline sessions stay out
    }

    [Fact]
    public async Task The_banner_renders_one_line_per_running_capture_and_nothing_without_one()
    {
        var r = new CaptureOverheadRegistry(FilePath);
        var empty = await RenderAsync<CaptureOverheadBanner>(r, new Dictionary<string, object?>());
        Assert.DoesNotContain("unexpected overhead", empty);

        r.Add("SRV1", "ErrorMonitor");
        var html = await RenderAsync<CaptureOverheadBanner>(r, new Dictionary<string, object?>());
        Assert.Contains("ErrorMonitor", html);
        Assert.Contains("SRV1", html);
        Assert.Contains("may cause unexpected overhead", html);
        Assert.Contains("Stop it on the Extended Events page.", html);
        Assert.DoesNotContain("href=\"/xevents\"", html);   // dead in community (NavigationRouteCensusTests)
    }

    [Fact]
    public async Task The_kill_button_shows_only_when_the_gate_is_open()
    {
        var session = new SessionInfo { SPID = 77, BlockingSessionId = 5 };
        var r = new CaptureOverheadRegistry(FilePath);
        Assert.True(session.IsBlocked, "the specimen must be a session the panel offers to kill");
        var closed = await RenderAsync<SessionDetailPanel>(r, new Dictionary<string, object?>
        {
            ["Session"] = session, ["KillAllowed"] = false, ["KillBlockedReason"] = "closed reason",
        });
        Assert.DoesNotContain("fa-skull", closed);
        Assert.Contains("Kill needs No-Pants mode", closed);
        Assert.Contains("closed reason", closed);

        var open = await RenderAsync<SessionDetailPanel>(r, new Dictionary<string, object?>
        {
            ["Session"] = session, ["KillAllowed"] = true,
        });
        Assert.Contains("fa-skull", open);
    }

    private static async Task<string> RenderAsync<T>(CaptureOverheadRegistry registry, Dictionary<string, object?> parameters) where T : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        services.AddSingleton(registry);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }
}
