/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Writes the inventory of every ARMED live test in this assembly, read from the BUILT CODE, for the weekly armed run
/// (meta tools/live-armed/, package bundle-test-and-landing-reliability member armed-live-test-classes-run-routinely,
/// hub ruling 2026-11-12 01:31: "the armed-test list comes from the built dll, never a hand list").
///
/// <para><b>Which tests.</b> The tests <see cref="LiveHarnessArmingIlCensusTests"/>' census gives a gate (<c>ArmingCensus.Run</c>,
/// an IL walk): a Fact-family attribute that computes Skip, or a constant Skip on a test that reads the environment. For each,
/// the variables are the string constructor arguments of that gating attribute, minus ArmedLiveFact's requirement prose (<see cref="CustomAttributeData"/>,
/// structure, not text). A gate that takes no arguments (a nested attribute reading constants) is listed with an
/// empty variable list; the weekly report calls it RED unless meta tools/live-armed/recipes.json names its class.</para>
///
/// <para>Armed by <c>SQLT_ARMED_INVENTORY_OUT</c> (a folder); it reads no SQL and writes only
/// <c>inventory.json</c> in that folder. It is itself in the inventory it writes.</para>
/// </summary>
public sealed class LiveHarnessInventoryTests
{
    private const string OutVar = "SQLT_ARMED_INVENTORY_OUT";

    /// <summary>
    /// Every variable the lister reads is an environment variable NAME, never a gate's prose (gate finding F1, 2026-11-12:
    /// <c>ArmedLiveFactAttribute(environmentVariable, requirement)</c>'s second argument is a sentence for a person, and the
    /// lister had listed it as a variable, so two ruled-unsafe classes reached the report as RED-unregistered instead of
    /// UNTESTED-unsafe). Unarmed: it runs in every suite, so the lister cannot regress unseen.
    /// </summary>
    [Fact]
    public void Every_listed_variable_is_an_environment_variable_name()
    {
        var rows = BuildRows(typeof(LiveHarnessInventoryTests).Assembly, out _);
        Assert.NotEmpty(rows);
        var bad = rows.SelectMany(r => ((List<string>)r["vars"]).Where(v => !System.Text.RegularExpressions.Regex.IsMatch(v, "^[A-Za-z_][A-Za-z0-9_]*$"))
                .Select(v => (string)r["test"] + ": " + v)).ToList();
        Assert.True(bad.Count == 0, "not an environment variable name: " + string.Join("; ", bad));
    }

    [LiveFact(OutVar)]
    public void Writes_every_armed_test_with_its_arming_variables()
    {
        var asm = typeof(LiveHarnessInventoryTests).Assembly;
        var rows = BuildRows(asm, out var gatedByCensus);
        Assert.NotEmpty(rows);
        Assert.Contains(rows, r => (string)r["method"] == nameof(Writes_every_armed_test_with_its_arming_variables));

        var dir = Environment.GetEnvironmentVariable(OutVar)!;
        Directory.CreateDirectory(dir);
        var doc = new Dictionary<string, object>
        {
            ["schema"] = "sqltriage.live-armed.inventory/1",
            ["assembly"] = asm.Location,
            ["gated_by_census"] = gatedByCensus,
            ["listed"] = rows.Count,
            ["tests"] = rows,
        };
        File.WriteAllText(Path.Combine(dir, "inventory.json"),
            JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>The armed tests and their variables, read from <paramref name="asm"/> (see the class summary).</summary>
    internal static List<Dictionary<string, object>> BuildRows(Assembly asm, out int gatedByCensus)
    {
        var census = LiveHarnessArmingIlCensusTests.ArmingCensus.Run(asm);
        var gates = census.Tests.Where(t => t.Gate != null && (t.ReadsEnv || t.Gate.Contains("computes Skip", StringComparison.Ordinal)))
            .GroupBy(t => t.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Gate!, StringComparer.Ordinal);
        gatedByCensus = gates.Count;

        var rows = new List<Dictionary<string, object>>();
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                               | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in I1ConfigStoreAnalyzer.TypesOf(asm))
        {
            foreach (var m in type.GetMethods(all))
            {
                var facts = m.GetCustomAttributesData()
                    .Where(a => typeof(FactAttribute).IsAssignableFrom(a.AttributeType)).ToList();
                if (facts.Count == 0) continue;
                var outer = type;
                while (outer.DeclaringType != null) outer = outer.DeclaringType;
                var key = outer.Name + "." + m.Name;
                if (!gates.TryGetValue(key, out var gate)) continue;
                var vars = new List<string>();
                foreach (var a in facts)
                {
                    var ps = a.Constructor.GetParameters();
                    for (var i = 0; i < a.ConstructorArguments.Count; i++)
                    {
                        // ArmedLiveFactAttribute(environmentVariable, requirement): the second argument is prose for a person.
                        if (ps[i].Name == "requirement") continue;
                        var arg = a.ConstructorArguments[i];
                        if (arg.Value is string s && !string.IsNullOrWhiteSpace(s)) vars.Add(s);
                        else if (arg.Value is ReadOnlyCollection<CustomAttributeTypedArgument> items)
                            vars.AddRange(items.Select(x => x.Value).OfType<string>().Where(v => !string.IsNullOrWhiteSpace(v)));
                    }
                }
                rows.Add(new Dictionary<string, object>
                {
                    ["test"] = (type.FullName ?? type.Name) + "." + m.Name,   // the VSTest FullyQualifiedName: a nested class keeps its +
                    ["class"] = (outer.FullName ?? outer.Name),
                    ["declaring"] = (type.FullName ?? type.Name),
                    ["method"] = m.Name,
                    ["gate"] = gate,
                    ["skip_const"] = gate.Contains("Skip = const", StringComparison.Ordinal),
                    ["vars"] = vars.Distinct(StringComparer.Ordinal).ToList(),
                });
            }
        }
        return rows.OrderBy(r => (string)r["test"], StringComparer.Ordinal).ToList();
    }
}
