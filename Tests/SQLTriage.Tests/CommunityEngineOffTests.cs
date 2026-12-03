/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T15 (lane service-first-U3, INV-N1). The engine, driven through <c>EvaluateAllAsync</c> with the community build
/// forced (<c>CommunityBuildForTests</c>): with the switch undecided no alert query runs at all; switched on, it runs,
/// and every pop-up it raises ends with the line that says how to switch it off.
/// </summary>
public sealed class CommunityEngineOffTests
{
    private static AlertDefinition Probe() => U3EngineHarness.Standard("u3_community_probe");

    private static U3EngineHarness Harness(bool? flag)
    {
        var h = new U3EngineHarness(new AlertGlobalDefaults { CommunityAlertChecks = flag }, U3EngineHarness.WebhookOnly(),
            alerts: new[] { Probe() });
        h.Connections.AddConnection(new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = @"U3-COMMUNITY\SQL1", UseWindowsAuthentication = true,
            ConnectionTimeout = 2, IsEnabled = true,
        });
        h.Engine.CommunityBuildForTests = true;
        return h;
    }

    [Fact]
    public async Task Undecided_noAlertQueryRuns()
    {
        using var h = Harness(null);
        var queries = 0;
        h.Engine.StandardQueryOverrideForTests = (_, _) => { Interlocked.Increment(ref queries); return Task.FromResult<object?>(25.0); };

        await h.Engine.EvaluateAllAsync();

        Assert.Equal(0, queries);
        Assert.Empty(h.Engine.ActiveAlerts);
    }

    [Fact]
    public async Task SwitchedOn_theQueryRuns_andThePopUpSaysHowToSwitchItOff()
    {
        using var h = Harness(true);
        var queries = 0;
        h.Engine.StandardQueryOverrideForTests = (_, _) => { Interlocked.Increment(ref queries); return Task.FromResult<object?>(25.0); };

        await h.Engine.EvaluateAllAsync();
        await h.Engine.LastFiringDispatch;

        Assert.True(queries > 0, "switched on, the engine must run its alert queries");
        List<ToastNotification> toasts;
        lock (h.Toasts) toasts = h.Toasts.ToList();
        var toast = Assert.Single(toasts, t => t.Title.StartsWith(Probe().Name, StringComparison.Ordinal));
        Assert.EndsWith(AlertEngineGate.CommunitySwitchOffLine, toast.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFullBuild_popUpCarriesNoSwitchLine()
    {
        using var h = Harness(null);
        h.Engine.CommunityBuildForTests = false;
        h.Engine.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(25.0);
        await h.Engine.EvaluateAllAsync();
        List<ToastNotification> toasts;
        lock (h.Toasts) toasts = h.Toasts.ToList();
        Assert.DoesNotContain(toasts, t => t.Message.Contains(AlertEngineGate.CommunitySwitchOffLine, StringComparison.Ordinal));
        Assert.NotEmpty(toasts);
    }
}
