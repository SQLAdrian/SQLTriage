/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Globalization;
using System.Text.Json;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Tests;

/// <summary>
/// T16 (lane service-first-U3, INV-M1, ALR-5 minimal). The engine says when it was not running (an unclean gap longer
/// than GapWorthNotifying, found at start) and when it has stalled (no finished cycle for StallAfter), once each, through
/// the clock seam <c>EngineHealthClockForTests</c>. Each host keeps its own heartbeat file (r6, B-16).
/// </summary>
public sealed class EngineHealthNoticeTests
{
    private static readonly DateTime T0 = new(2026, 9, 29, 6, 0, 0, DateTimeKind.Utc);

    private static void Heartbeat(string dir, string host, DateTime lastTick, bool clean)
        => File.WriteAllText(Path.Combine(dir, $"alert-engine-heartbeat.{host}.json"),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["lastTickUtc"] = lastTick.ToString("o", CultureInfo.InvariantCulture),
                ["cleanStop"] = clean,
            }));

    private static int Notices(U3EngineHarness h, string title) { lock (h.Toasts) return h.Toasts.Count(t => t.Title == title); }

    private const string NotRunning = "SQLTriage alert checks were not running";
    private const string Stalled = "SQLTriage alert checks have stalled";

    [Theory]
    [InlineData(20, false, 1)]    // unclean, 20 minutes: said once
    [InlineData(20, true, 0)]     // a clean stop: nothing
    [InlineData(10, false, 0)]    // unclean but short: nothing
    public async Task AGapAtStart(int minutesAgo, bool clean, int expected)
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly(), hostKind: "service");
        h.Engine.EngineHealthClockForTests = () => T0;
        Heartbeat(h.Dir, "service", T0.AddMinutes(-minutesAgo), clean);

        h.Engine.CheckForUncleanGapForTests();
        await h.Engine.LastEngineHealthDispatch;

        Assert.Equal(expected, Notices(h, NotRunning));
        Assert.Equal(expected, h.WebhookPosts);
    }

    /// <summary>GATE-U3-2 (fix round 1): in the free edition with "Watch my servers and pop up alerts" undecided, the
    /// AlertEngineGate.MayRun gate in NotifyEngineHealth holds an unclean gap's notice back: no pop-up and no channel.
    /// AGapAtStart(20, false, 1) is the same gap on a full build, where it is said. Red specimen: gate mutation G13.</summary>
    [Fact]
    public async Task Community_switchUndecided_anUncleanGap_saysNothing()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly(), hostKind: "service");
        h.Engine.CommunityBuildForTests = true;
        h.Engine.EngineHealthClockForTests = () => T0;
        Heartbeat(h.Dir, "service", T0.AddMinutes(-20), clean: false);

        h.Engine.CheckForUncleanGapForTests();
        await h.Engine.LastEngineHealthDispatch;

        Assert.Equal(0, Notices(h, NotRunning));
        Assert.Equal(0, h.WebhookPosts);
    }

    [Fact]
    public async Task AStall_isSaidOnce_untilChecksResume()
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly());
        var now = T0;
        h.Engine.EngineHealthClockForTests = () => now;
        h.Engine.MarkRunningForTests();

        now = T0 + h.Engine.StallAfter - TimeSpan.FromMinutes(1);
        h.Engine.CheckStallForTests();
        Assert.Equal(0, Notices(h, Stalled));

        now = T0 + h.Engine.StallAfter + TimeSpan.FromMinutes(1);
        h.Engine.CheckStallForTests();
        h.Engine.CheckStallForTests();
        await h.Engine.LastEngineHealthDispatch;
        Assert.Equal(1, Notices(h, Stalled));
        Assert.Equal(1, h.WebhookPosts);

        h.Engine.CompleteTickForTests();                       // resumed
        Assert.Contains(h.Log.All(), l => l.StartsWith("Alert checks resumed", StringComparison.Ordinal));
        now += h.Engine.StallAfter + TimeSpan.FromMinutes(1);
        h.Engine.CheckStallForTests();
        Assert.Equal(2, Notices(h, Stalled));
    }

    /// <summary>B-16: both hosts share one folder; a desktop's clean close must not mask the service's unclean gap.</summary>
    [Fact]
    public async Task ADesktopCleanStop_doesNotMaskTheServicesUncleanGap()
    {
        var shared = Path.Combine(Path.GetTempPath(), "u3-hosts-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(shared);
            using var service = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly(), hostKind: "service", evalDir: shared);
            using var desktop = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.WebhookOnly(), hostKind: "desktop", evalDir: shared);
            service.Engine.EngineHealthClockForTests = () => T0;
            desktop.Engine.EngineHealthClockForTests = () => T0;

            Heartbeat(shared, "service", T0.AddMinutes(-30), clean: false);
            desktop.Engine.WriteCleanStopForTests();             // the desktop closes cleanly in the same folder

            service.Engine.CheckForUncleanGapForTests();
            await service.Engine.LastEngineHealthDispatch;
            Assert.Equal(1, Notices(service, NotRunning));
        }
        finally
        {
            try { Directory.Delete(shared, recursive: true); } catch { /* best effort */ }
        }
    }
}
