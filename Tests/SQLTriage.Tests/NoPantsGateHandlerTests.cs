/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>A gate a test opens or closes without writing any profile (critic C5).</summary>
public sealed class FakeNoPantsGate : INoPantsGate
{
    public FakeNoPantsGate(bool open) => IsOpen = open;
    public bool IsOpen { get; set; }
    public string ClosedReason => "closed by FakeNoPantsGate";
    public int Calls { get; private set; }
    /// <summary>
    /// For an EXISTING handler test that exercises what sits BEHIND the gate (RBAC, confirm, target choice): sets every
    /// [Inject] INoPantsGate on the component to an OPEN fake (critic C5). Never relaxes the gate itself; the gate's own
    /// tests are NoPantsGateHandlerTests, Gated.NoPantsGateGatedHandlerTests and NoPantsGateIlCensusTests.
    /// </summary>
    public static void OpenOn(object component)
    {
        foreach (var p in component.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (p.PropertyType == typeof(INoPantsGate)
                && p.GetCustomAttributes(typeof(Microsoft.AspNetCore.Components.InjectAttribute), inherit: true).Length > 0)
                p.SetValue(component, new FakeNoPantsGate(open: true));
    }

    public bool TryPass(string action, out string reason)
    {
        Calls++;
        reason = IsOpen ? string.Empty : $"{action} needs No-Pants mode (fake)";
        return IsOpen;
    }
}

/// <summary>Sets a component's [Inject] properties and calls its private handlers, with no renderer and no DI.</summary>
internal static class ComponentProbe
{
    private const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Inject(object c, string property, object? value)
    {
        var p = c.GetType().GetProperty(property, F) ?? throw new InvalidOperationException($"{c.GetType().Name}.{property} not found");
        p.SetValue(c, value);
    }

    public static object? Field(object c, string name) =>
        (c.GetType().GetField(name, F) ?? throw new InvalidOperationException($"{c.GetType().Name}.{name} not found")).GetValue(c);

    public static void SetField(object c, string name, object? value) =>
        (c.GetType().GetField(name, F) ?? throw new InvalidOperationException($"{c.GetType().Name}.{name} not found")).SetValue(c, value);

    public static Task Call(object c, string method, params object?[] args)
    {
        var m = c.GetType().GetMethod(method, F) ?? throw new InvalidOperationException($"{c.GetType().Name}.{method} not found");
        return (Task)m.Invoke(c, args)!;
    }

    /// <summary>Runs the handler; true when it got past the gate (it then touches a dependency the test left null).</summary>
    public static async Task<bool> WentPastTheGate(Func<Task> handler)
    {
        try { await handler(); return false; }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or TargetInvocationException) { return true; }
    }
}

/// <summary>
/// I1 handler half for the controls that ship in BOTH editions (Benchmark, the dashboard's action and Run Job). With the
/// gate CLOSED the handler returns before it touches any other dependency (every other [Inject] is left null, so a
/// handler that went on would throw), and it says why. With the gate OPEN the same call goes past the gate: the positive
/// control. Gated twins (XEvents, Sessions, Query Executor) are in Gated/NoPantsGateGatedHandlerTests.
/// </summary>
public class NoPantsGateHandlerTests
{
    [Fact]
    public async Task Benchmark_run_with_the_gate_closed_sends_nothing_and_says_why()
    {
        var toast = new ToastService();
        var seen = new List<string>();
        toast.OnShow += t => seen.Add(t.Title);
        var page = new SQLTriage.Pages.Benchmark();
        ComponentProbe.Inject(page, "NoPants", new FakeNoPantsGate(open: false));
        ComponentProbe.Inject(page, "Toast", toast);

        Assert.False(await ComponentProbe.WentPastTheGate(() => ComponentProbe.Call(page, "RunBenchmarkForServer", new SQLTriage.Data.Models.ServerConnection())));
        Assert.False(await ComponentProbe.WentPastTheGate(() => ComponentProbe.Call(page, "RunAllBenchmarks")));
        Assert.Equal(2, seen.Count);
        Assert.All(seen, s => Assert.Contains("No-Pants", s));

        ComponentProbe.Inject(page, "NoPants", new FakeNoPantsGate(open: true));
        Assert.True(await ComponentProbe.WentPastTheGate(() => ComponentProbe.Call(page, "RunBenchmarkForServer", new SQLTriage.Data.Models.ServerConnection())));
    }

    [Fact]
    public async Task Dashboard_action_and_run_job_with_the_gate_closed_return_the_reason()
    {
        var dash = new SQLTriage.Components.Shared.DynamicDashboard();
        ComponentProbe.Inject(dash, "NoPants", new FakeNoPantsGate(open: false));

        var m1 = typeof(SQLTriage.Components.Shared.DynamicDashboard).GetMethod("ExecuteActionSqlAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var r1 = await (Task<(bool, string)>)m1.Invoke(dash, new object?[] { "UPDATE t SET x = 1", CancellationToken.None, null })!;
        Assert.False(r1.Item1);
        Assert.Contains("No-Pants", r1.Item2);

        var m2 = typeof(SQLTriage.Components.Shared.DynamicDashboard).GetMethod("RunAgentJobAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var r2 = await (Task<(bool, string)>)m2.Invoke(dash, new object?[] { "Some job", CancellationToken.None })!;
        Assert.False(r2.Item1);
        Assert.Contains("No-Pants", r2.Item2);

        ComponentProbe.Inject(dash, "NoPants", new FakeNoPantsGate(open: true));
        Assert.True(await ComponentProbe.WentPastTheGate(async () =>
            await (Task<(bool, string)>)m2.Invoke(dash, new object?[] { "Some job", CancellationToken.None })!));
    }

    [Fact]
    public void The_real_gate_follows_the_setting_and_names_the_action()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "npg-gate-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var settings = new UserSettingsService(System.IO.Path.Combine(dir, "user-settings.json"));
            var gate = new NoPantsGate(settings);
            Assert.False(gate.TryPass("Killing a session", out var reason));
            Assert.Contains("Killing a session needs No-Pants mode", reason);
            Assert.Contains(BuildModules.Community ? "full edition" : "Turn it on in Settings", reason);
            Assert.Contains(BuildModules.Community ? "full edition" : "Turn it on in Settings", gate.ClosedReason);

            settings.SetNoPantsMode(true);
            // Community: No-Pants is hard false, so the gate never opens (Benchmark option (a)).
            Assert.Equal(!BuildModules.Community, gate.TryPass("Killing a session", out var reason2));
            Assert.Equal(!BuildModules.Community, gate.IsOpen);
            if (!BuildModules.Community) Assert.Equal(string.Empty, reason2);
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }
}
