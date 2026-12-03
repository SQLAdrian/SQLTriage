/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-B (lane bundle-dashboard-refresh-default, 2026-10-26): no panel or component that queries a monitored server
/// runs its own timer faster than the install-wide refresh setting unless a named exception says why, and every timer
/// a Razor component constructs is classified in ONE list, <see cref="ComponentTimers"/>.
///
/// <para><b>STRUCTURAL: it reads the compiled product assembly's IL</b> on <see cref="I1ConfigStoreAnalyzer"/>'s
/// decoder (one decoder, not two), attributing nested and compiler-generated types (closures, lambdas, async state
/// machines) to their outermost declaring type, as <see cref="DashboardInitGateIlCensusTests"/> does. Three facts:</para>
/// <list type="number">
/// <item>Every method in the assembly that reads <see cref="PanelDefinition.RefreshIntervalSeconds"/> (a call,
///   callvirt, ldftn or ldvirtftn of its getter) is on <see cref="PanelRefreshReaders"/>, the copy/clone methods,
///   and every allowlisted reader still exists. The per-panel value is INERT: every panel reloads on the one
///   AutoRefreshService tick, so no scheduling code may read it. (System.Text.Json reads it by reflection to
///   round-trip stored configs; there is no source-generated serializer for DashboardConfig.)</item>
/// <item>Every <c>newobj</c> of <see cref="System.Threading.Timer"/>, <see cref="System.Timers.Timer"/> or
///   <see cref="System.Threading.PeriodicTimer"/> inside a type deriving from <see cref="ComponentBase"/> is a row
///   of <see cref="ComponentTimers"/>, keyed by the SET (component full name AS A STRING, timer type): no count is
///   pinned (this class's [PinsNoProductNumber] mark, read by ProductCountGuardCensusTests, says exactly that). An unlisted
///   timer is RED; a listed row whose component is in this profile's assembly but which no longer constructs that
///   timer type is RED; a row is "gone" (RED) only when its component is absent from the assembly of a profile the row names
///   (<c>SQLTriage.Pages.EnvironmentView</c> is Content-Removed from community by design, buildprofile.targets).</item>
/// <item><c>DynamicDashboard.InitializeDashboard</c>'s state machine calls <c>ApplySavedAutoRefresh</c> (INV-C:
///   the remembered pause is applied before the timer is armed; ToolbarAutoRefreshMemoryTests drives the method).</item>
/// </list>
///
/// <para><b>Its limits, stated.</b> The census proves ENUMERATION: every timer construction in a component is
/// listed and every listed one exists. It does NOT prove the PERIOD or the TICK TARGET: the period is a constructor
/// argument and the target a delegate, so those two columns are REVIEWED FACTS written in the table (re-derived at
/// f74a83de by reading; the tick targets read two levels deep, "(BELIEVE, read 2 levels)"). Not seen at all:
/// <c>Task.Delay</c> polling loops (<c>Pages/Sessions.razor</c>'s refresh loop, the NAMED EXCEPTION of INV-A with its
/// own <c>SessionsRefreshInterval</c>, default 5 s; <c>Pages/VulnerabilityAssessment.razor.cs</c>'s 500 ms
/// <c>while (!assessmentTask.IsCompleted) await Task.Delay(500)</c> UI progress poll), and timers built in
/// NON-component services: background services (health checks, alert evaluation) run their own cadences against
/// monitored servers and are OUT OF SCOPE of INV-B. Subscriptions to the shared AutoRefreshService tick are the
/// twin of this census and are pinned by <see cref="PeriodicRefreshGateSiteTests"/> (a character tripwire, as its
/// own comment says). It pins NO number: it asserts a set, presences and emptinesses; the per-component
/// construction counts it prints are information.</para>
///
/// <para>NON-Gated: it compiles and runs on community and full (rows are strings, never <c>typeof</c>).</para>
/// </summary>
// Lane bundle-dashboard-refresh-default (2026-10-26, INV-B/INV-C): the IL census of component timers and panel-refresh readers.
[PinsNoProductNumber("pins no number: asserts SETS (the methods reading PanelDefinition.RefreshIntervalSeconds equal a pinned list of "
    + "copy/clone methods, both directions; the (component, timer type) pairs constructed by components equal the "
    + "ComponentTimers rows present in this profile, both directions), a PRESENCE (InitializeDashboard calls "
    + "ApplySavedAutoRefresh) and EMPTINESSES (no unresolved newobj token); the construction counts it prints are information.")]
public class DashboardRefreshCensusTests
{
    private readonly ITestOutputHelper _out;

    public DashboardRefreshCensusTests(ITestOutputHelper output) => _out = output;

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private const string BothProfiles = "community,full";
    private const string FullOnly = "full";

    /// <summary>One component's timers of one type: what it is, where it ships, how often, and what a tick calls.</summary>
    public sealed record TimerRow(string Component, string TimerType, string Profiles, string Period, string Tick);

    /// <summary>
    /// THE ONE LIST of timers Razor components construct. None of the eight queries a monitored server on its tick
    /// (critic CR-21, BELIEVE, read 2 levels): each is in-process state, a UI re-render, or a schedule due-check.
    /// A new row whose tick queries a monitored server faster than the refresh setting needs a named reason here.
    /// </summary>
    public static readonly TimerRow[] ComponentTimers =
    {
        new("SQLTriage.Components.Shared.HealthBadge", "System.Threading.Timer", BothProfiles, "30 s",
            "ExecutiveHealthService.GetAllHealthScoresAsync: the in-memory HealthCheckService and CheckExecutionService "
            + "results, the SQLite BlockingHistoryService and GovernanceHistoryService; in-process (BELIEVE, read 2 levels)"),
        new("SQLTriage.Components.Layout.MainLayout", "System.Timers.Timer", BothProfiles, "30 s",
            "ChannelService.GetAlertWindows: maintenance-window state; in-process (BELIEVE, read 2 levels)"),
        new("SQLTriage.Components.Shared.RateLimitBadge", "System.Threading.Timer", BothProfiles, "5 s",
            "RateLimiter flags; in-process (BELIEVE, read 2 levels)"),
        new("SQLTriage.Pages.AppMetrics", "System.Threading.Timer", BothProfiles, "5 s",
            "Process, GC and cache counts, Connections.GetConnections().Count; in-process (BELIEVE, read 2 levels)"),
        new("SQLTriage.Pages.EnvironmentView", "System.Threading.Timer", FullOnly, "500 ms",
            "StateHasChanged only: UI progress (BELIEVE, read 2 levels)"),
        new("SQLTriage.Pages.FullAudit", "System.Threading.PeriodicTimer", BothProfiles, "1 s",
            "StateHasChanged only: UI progress (BELIEVE, read 2 levels)"),
        new("SQLTriage.Pages.DiagnosticsRoadmap", "System.Timers.Timer", BothProfiles, "60 s",
            "A due-check over the UserSettings roadmap schedule; when due (daily, weekly or monthly) it exports a PDF "
            + "from state already in memory (BELIEVE, read 2 levels; the export not followed further)"),
        new("SQLTriage.Pages.VulnerabilityAssessment", "System.Timers.Timer", BothProfiles, "60 s",
            "A due-check over the UserSettings VA schedule; when due it exports from state already in memory "
            + "(BELIEVE, read 2 levels; the export not followed further)"),
    };

    /// <summary>The only methods allowed to read the inert per-panel refresh value: copies and clones.</summary>
    public static readonly string[] PanelRefreshReaders =
    {
        "SQLTriage.Components.Shared.DynamicDashboard.MaximizePanel",
        "SQLTriage.Components.Shared.PanelEditorModal.Clone",
        "SQLTriage.Components.Shared.SectionEditorModal.ClonePanel",
    };

    private static readonly string[] TimerTypes =
    {
        "System.Threading.Timer", "System.Timers.Timer", "System.Threading.PeriodicTimer",
    };

    private static Assembly Product => typeof(SQLTriage.Data.AutoRefreshService).Assembly;

    private static string ThisProfile => SQLTriage.Data.BuildModules.Community ? "community" : "full";

    private static Type Outer(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    private static IEnumerable<(Type Type, MethodBase Method, byte[] Il)> Bodies(Func<Type, bool> outerFilter)
    {
        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(Product))
        {
            if (!outerFilter(Outer(t))) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il != null) yield return (t, m, il);
            }
        }
    }

    [Fact]
    public void Only_the_copy_methods_read_the_inert_per_panel_refresh_value()
    {
        var getter = typeof(PanelDefinition).GetProperty(nameof(PanelDefinition.RefreshIntervalSeconds))?.GetMethod;
        Assert.True(getter != null, "PanelDefinition.RefreshIntervalSeconds has no getter; the census cannot see its readers.");

        var readers = new SortedSet<string>(StringComparer.Ordinal);
        int decoded = 0;
        foreach (var (t, m, il) in Bodies(_ => true))
        {
            if (m.Module != getter!.Module) continue;
            decoded++;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (x.Op.OperandType != OperandType.InlineMethod) continue;
                // Same module, non-generic declaring type: a reference to the getter is its own MethodDef token, so
                // no resolution is needed and no token can be dropped as unresolvable.
                if (x.Token != getter.MetadataToken) continue;
                var owner = Outer(t);
                var name = owner == t ? $"{t.FullName}.{m.Name}" : $"{owner.FullName}.{m.Name} (in {t.Name})";
                readers.Add(name);
            }
        }

        foreach (var r in readers) _out.WriteLine("READER " + r);
        _out.WriteLine($"method bodies decoded in the product module: {decoded}");
        Assert.True(decoded > 0, "No method body was decoded; the census is not reading the product assembly.");

        var unlisted = readers.Except(PanelRefreshReaders, StringComparer.Ordinal).ToList();
        Assert.True(unlisted.Count == 0,
            "These methods read PanelDefinition.RefreshIntervalSeconds, a value NO CODE SCHEDULES ON: every panel "
            + "reloads on the one AutoRefreshService tick, whose interval is the install's refresh setting (INV-A). "
            + "A scheduling read would make the inert value live again behind the operator's back. Only copies and "
            + "clones may read it:\n  " + string.Join("\n  ", unlisted));

        var gone = PanelRefreshReaders.Except(readers, StringComparer.Ordinal).ToList();
        Assert.True(gone.Count == 0,
            "These allowlisted readers no longer read the value (renamed or removed). Remove them from "
            + "PanelRefreshReaders, or the list stops describing the code:\n  " + string.Join("\n  ", gone));
    }

    [Fact]
    public void Every_timer_a_component_constructs_is_classified_in_the_one_list()
    {
        var component = typeof(ComponentBase);
        var found = new Dictionary<(string Component, string Timer), int>();
        var unresolved = new List<string>();
        int decoded = 0;

        foreach (var (t, m, il) in Bodies(o => component.IsAssignableFrom(o)))
        {
            decoded++;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (x.Op != OpCodes.Newobj) continue;
                var ctor = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                if (ctor == null)
                {
                    unresolved.Add($"{t.FullName}.{m.Name} +0x{x.Offset:X4} newobj token 0x{x.Token:X8}");
                    continue;
                }
                var timer = ctor.DeclaringType?.FullName;
                if (timer == null || !TimerTypes.Contains(timer, StringComparer.Ordinal)) continue;
                var key = (Outer(t).FullName!, timer);
                found[key] = found.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }

        foreach (var ((c, tt), n) in found.OrderBy(k => k.Key.Component, StringComparer.Ordinal))
            _out.WriteLine($"TIMER {c} {tt} x{n}");
        foreach (var u in unresolved) _out.WriteLine("UNRESOLVED " + u);
        _out.WriteLine($"profile {ThisProfile}; component method bodies decoded: {decoded}");

        Assert.True(decoded > 0, "No component method body was decoded; the census is not reading the components. "
            + "(The specimen check is the GONE rule below: every listed row present in this profile must be found.)");
        Assert.True(unresolved.Count == 0,
            "These newobj tokens in components could not be resolved, so the census cannot say whether they build a "
            + "timer. A green over a dropped token would be a false green:\n  " + string.Join("\n  ", unresolved));

        var problems = new List<string>();
        foreach (var ((c, tt), n) in found)
        {
            var row = ComponentTimers.SingleOrDefault(r => r.Component == c && r.TimerType == tt);
            if (row == null)
                problems.Add($"UNLISTED: {c} constructs {tt} (x{n}, information). Classify it in ComponentTimers with "
                             + "its period and what each tick calls; if a tick queries a monitored server faster than the "
                             + "refresh setting (default 5 min), it needs a named reason (INV-B).");
        }

        foreach (var row in ComponentTimers)
        {
            var profiles = row.Profiles.Split(',');
            var present = Product.GetType(row.Component) != null;
            if (!present)
            {
                if (profiles.Contains(ThisProfile, StringComparer.Ordinal))
                    problems.Add($"GONE: {row.Component} is not in the {ThisProfile} assembly, and its row says it ships "
                                 + $"in {row.Profiles}. Remove or correct the row.");
                continue;
            }
            if (!profiles.Contains(ThisProfile, StringComparer.Ordinal))
                problems.Add($"PROFILE: {row.Component} IS in the {ThisProfile} assembly; its row says {row.Profiles} only.");
            if (!found.ContainsKey((row.Component, row.TimerType)))
                problems.Add($"GONE: {row.Component} no longer constructs a {row.TimerType}. Remove the row.");
        }

        Assert.True(problems.Count == 0,
            "The component timer list (INV-B) does not match the compiled code:\n  " + string.Join("\n  ", problems));
    }

    [Fact]
    public void InitializeDashboard_applies_the_remembered_pause()
    {
        var root = typeof(DynamicDashboard);
        var apply = root.GetMethod("ApplySavedAutoRefresh", BindingFlags.NonPublic | BindingFlags.Instance);
        var init = root.GetMethod("InitializeDashboard", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(apply != null && init != null,
            "DynamicDashboard.ApplySavedAutoRefresh or InitializeDashboard was not found by name; a rename goes RED here.");

        var sm = init!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.True(sm != null, "InitializeDashboard is no longer async; re-point this census at its body.");
        var moveNext = sm!.GetMethod("MoveNext", All);
        var il = moveNext == null ? null : I1ConfigStoreAnalyzer.IlOf(moveNext);
        Assert.True(il != null, "InitializeDashboard's state machine body could not be read.");

        var calls = I1ConfigStoreAnalyzer.Decode(il!)
            .Count(x => (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt) && x.Token == apply!.MetadataToken);
        _out.WriteLine($"calls to ApplySavedAutoRefresh in {sm.Name}.MoveNext: {calls}");
        Assert.True(calls >= 1,
            "InitializeDashboard no longer calls ApplySavedAutoRefresh, so a dashboard ignores the remembered pause "
            + "(INV-C) and arms the timer even when the operator paused it.");
    }
}
