/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE RULE (lane dashboards-sqlwatch-absent-db, critic C4): a panel whose DISTINCT database requirement (a
/// <c>requiresDatabase</c> that is not its dashboard's) is known unmet does not run; it renders the I6 text.
/// Before this lane the schema accepted a distinct panel requirement and the dashboard ignored it. The pure
/// rule is <see cref="PanelDatabaseGate"/>; <c>DynamicDashboard.razor</c> calls it, and the structural test at
/// the bottom holds that wiring in the compiled component, because a rule nobody calls is not a gate.
/// </summary>
// Decodes the compiled DynamicDashboard component (lane dashboards-sqlwatch-absent-db) and asserts that
// five resolved call targets are PRESENT (the panel-level database gate is wired), the haystack asserted
// non-empty first. Same shape as CheckBadgeClassificationTests: a set, not a count.
[PinsNoProductNumber("pins no number: asserts that resolved call targets are PRESENT in the compiled DynamicDashboard, "
    + "with a non-empty haystack asserted first. Nothing frozen, nothing to invalidate.")]
public sealed class PanelDatabaseGateTests
{
    private static bool? Unknown(string _) => null;

    [Fact]
    public void A_distinct_panel_requirement_known_unmet_blocks_the_panel_whatever_the_dashboard_says()
    {
        Assert.False(PanelDatabaseGate.IsAvailable("SQLWATCH", null, null, db => db == "SQLWATCH" ? false : null));
        Assert.False(PanelDatabaseGate.IsAvailable("SQLWATCH", null, true, db => false));
        Assert.False(PanelDatabaseGate.IsAvailable("SQLWATCH", "PerformanceMonitor", true, db => false));
    }

    [Fact]
    public void A_distinct_panel_requirement_known_met_or_pending_lets_the_panel_run()
    {
        Assert.True(PanelDatabaseGate.IsAvailable("SQLWATCH", null, null, db => true));
        Assert.True(PanelDatabaseGate.IsAvailable("SQLWATCH", null, null, Unknown));   // fail-open while pending
    }

    [Fact]
    public void An_inherited_requirement_follows_the_dashboard_answer_only()
    {
        Assert.False(PanelDatabaseGate.IsAvailable(null, "SQLWATCH", false, db => true));
        Assert.True(PanelDatabaseGate.IsAvailable(null, "SQLWATCH", true, db => false));
        Assert.True(PanelDatabaseGate.IsAvailable(null, "SQLWATCH", null, db => false));
        // The same name repeated on the panel is the dashboard's requirement, not a distinct one.
        Assert.False(PanelDatabaseGate.IsAvailable("sqlwatch", "SQLWATCH", false, db => true));
        Assert.False(PanelDatabaseGate.IsDistinctPanelRequirement("sqlwatch", "SQLWATCH"));
    }

    [Fact]
    public void An_opted_out_panel_and_a_panel_with_no_requirement_always_run()
    {
        Assert.True(PanelDatabaseGate.IsAvailable("", "PerformanceMonitor", false, db => false));
        Assert.True(PanelDatabaseGate.IsAvailable(null, null, false, db => false));
        Assert.Null(PanelDatabaseGate.RequirementOf("", "PerformanceMonitor"));
        Assert.Equal("PerformanceMonitor", PanelDatabaseGate.RequirementOf(null, "PerformanceMonitor"));
    }

    [Fact]
    public void Distinct_requirements_are_listed_once_each()
    {
        var panels = new List<PanelDefinition>
        {
            new() { Id = "a", RequiresDatabase = "SQLWATCH" },
            new() { Id = "b", RequiresDatabase = "sqlwatch" },
            new() { Id = "c", RequiresDatabase = null },
            new() { Id = "d", RequiresDatabase = "" },
            new() { Id = "e", RequiresDatabase = "distribution" },
        };
        var got = PanelDatabaseGate.DistinctPanelRequirements(panels, "distribution");
        Assert.Equal(new[] { "SQLWATCH" }, got);
    }

    [Fact]
    public void The_I6_text_says_what_was_read_and_never_not_installed_alone()
    {
        var text = OptionalDatabaseGuard.UnavailableText("SQLWATCH");
        Assert.Equal("SQLWATCH is not on this instance, or this login cannot open it.", text);
        Assert.DoesNotContain("not installed", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── The wiring, in the compiled component (a presence of resolved call targets, never a count) ─────

    [Fact]
    public void The_dashboard_calls_the_rule_resolves_panel_requirements_through_the_guard_and_renders_the_I6_text()
    {
        var component = typeof(SqlServerConnectionFactory).Assembly.GetType("SQLTriage.Components.Shared.DynamicDashboard");
        Assert.NotNull(component);

        var calls = CallsByOrigin(component!);
        Assert.NotEmpty(calls);   // the haystack first: a walk that decodes nothing proves nothing

        AssertCalls(calls, "PanelDatabaseAvailable", typeof(PanelDatabaseGate), nameof(PanelDatabaseGate.IsAvailable));
        AssertCalls(calls, "CheckPanelDatabasesAsync", typeof(SqlServerConnectionFactory), nameof(SqlServerConnectionFactory.GetDatabaseStateAsync));
        AssertCalls(calls, "LoadDataCore", component!, "CheckPanelDatabasesAsync");
        AssertCalls(calls, "RefreshPanelCaches", typeof(PanelDatabaseGate), nameof(PanelDatabaseGate.IsDistinctPanelRequirement));
        AssertCalls(calls, "BuildRenderTree", typeof(OptionalDatabaseGuard), nameof(OptionalDatabaseGuard.UnavailableText));
    }

    private static void AssertCalls(Dictionary<string, HashSet<(Type, string)>> calls, string origin, Type owner, string method)
    {
        Assert.True(calls.TryGetValue(origin, out var set), $"no method '{origin}' was decoded in DynamicDashboard");
        Assert.True(set!.Contains((owner, method)),
            $"DynamicDashboard.{origin} no longer calls {owner.Name}.{method}. The panel-level database gate is wired "
            + "there (lane dashboards-sqlwatch-absent-db, C4); without the call the rule exists and nothing runs it.");
    }

    /// <summary>Every resolved call target, grouped by the authored method (async machines and lambdas folded in).</summary>
    private static Dictionary<string, HashSet<(Type, string)>> CallsByOrigin(Type root)
    {
        var result = new Dictionary<string, HashSet<(Type, string)>>(StringComparer.Ordinal);
        void Walk(Type t)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                 | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var m in t.GetMethods(F).Cast<MethodBase>().Concat(t.GetConstructors(F)))
            {
                byte[]? il;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { continue; }
                if (il == null) continue;
                var origin = OptionalDatabaseOpenAnalyzer.OriginName(m);
                if (!result.TryGetValue(origin, out var set)) result[origin] = set = new HashSet<(Type, string)>();
                foreach (var x in SessionSafetyAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt && x.Op != OpCodes.Ldftn) continue;
                    var called = SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m);
                    if (called?.DeclaringType != null) set.Add((called.DeclaringType, called.Name));
                }
            }
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Walk(n);
        }
        Walk(root);
        return result;
    }
}
