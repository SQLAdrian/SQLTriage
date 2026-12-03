/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANTS I1 and I2 of lane bundle-private-tier-gating (2026-10-27), held STRUCTURALLY over the
/// <c>buildprofile.targets</c> XML item tree (generation-discipline rule 2b: an XDocument walk of elements and their
/// Condition attributes, not a scan of the file's characters).
///
/// <para><b>I1, the build boundary.</b> A private-only module symbol reaches the compiler only under THE PRIVATE CONDITION
/// <c>'$(SQLTriagePrivate)' == 'true' AND '$(SQLTriageProfile)' != 'community'</c>, whatever <c>-p:</c> a build passes.
/// <b>I2, the source boundary.</b> Every private module's Removes key on that condition's exact negation, DIRECTLY, never on
/// an intermediate property (a global <c>-p:</c> overrides every property the file sets; that is how a plain full build
/// compiled the performance report and the script updater at e7860ecd).</para>
///
/// <para>What it holds, each fact one clause: (i) the <c>_SQLTPrivateSymbol</c> declaration equals the set of SQLT_ symbols
/// added under the private condition, both ways, and no private symbol is added under any other condition; (ii) no
/// Condition anywhere reads a retired switch, no element sets one, and each <c>_SQLTRetiredPrivateSwitch</c> item carries
/// <c>Value="$(itself)"</c>; (iii) the Removes of each private module (the ItemGroup that FOLLOWS its DefineConstants
/// PropertyGroup: the module-to-files map is read from the XML, not a hand list) key on <c>!(private condition)</c> with no
/// item-level Condition, no such group is orphaned, and no other Remove names the same files; (iv) the guard target
/// <c>SQLTriagePrivateBoundaryGuard</c> exists, runs <c>BeforeTargets="CoreCompile"</c> with no Condition (the WPF
/// <c>_wpftmp</c> inner build included), reads both
/// item lists and the marker, and every error it raises carries code SQLT0901; (v) <c>SQLT_PROFILE_EVALUATED</c> is appended
/// unconditionally; (vi) the test project's symbol-to-const map (<see cref="ProductBuildProfile.PrivateModuleConsts"/>) equals
/// the declaration, and every private const on the LOADED product equals the private condition read off its stamp.</para>
///
/// <para>⚠ What it cannot see: MSBuild semantics this walk does not model (an Import that re-adds a symbol, a property
/// function inside a condition). The guard target is the run-time half; the packet's live builds prove it fires (code
/// SQLT0901 grepped from each build log). Runs in every profile (main test folder).</para>
/// </summary>
public sealed class PrivateModuleBoundaryCensusTests
{
    private readonly ITestOutputHelper _out;
    public PrivateModuleBoundaryCensusTests(ITestOutputHelper output) => _out = output;

    internal const string PrivateCondition = "'$(SQLTriagePrivate)' == 'true' AND '$(SQLTriageProfile)' != 'community'";
    internal const string NegatedPrivateCondition = "!(" + PrivateCondition + ")";
    private const string GuardName = "SQLTriagePrivateBoundaryGuard";
    private const string Marker = "SQLT_PROFILE_EVALUATED";
    /// <summary>The guard's symbol items: DefineConstants unescaped and split on every separator Csc splits on, as Csc sees
    /// it. This exact pin IS the separator-set census: it names ';' ',' and space and nothing else, the set measured by
    /// reflection over every ASCII punctuation and whitespace character (meta evidence/bundle-private-tier-gating-2026-10-27/
    /// round2/separator-probe/csc-split-r2.out.txt). Mutation m4 reverts it to the raw property, m5 to the round-1 form.</summary>
    private const string GuardDefinedInclude = "$([MSBuild]::Unescape($([MSBuild]::Unescape('$(DefineConstants)').Replace(',', ';').Replace(' ', ';'))))";

    private static readonly Regex PropertyRef = new(@"\$\((?<name>[A-Za-z_][A-Za-z0-9_]*)\)", RegexOptions.Compiled);

    private static string Norm(string? s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();

    private static bool IsPrivate(string? condition) => Norm(condition) == Norm(PrivateCondition);
    private static bool IsNegatedPrivate(string? condition) => Norm(condition) == Norm(NegatedPrivateCondition);

    private static XElement Root()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "buildprofile.targets");
        Assert.True(File.Exists(path), "buildprofile.targets is missing at " + path + "; this census must fail, not pass over nothing");
        return XDocument.Load(path, LoadOptions.SetLineInfo).Root!;
    }

    private static int Line(XObject x) => ((IXmlLineInfo)x).LineNumber;

    private static IEnumerable<string> Pieces(string? list) =>
        (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The ONE declaration: <c>_SQLTPrivateSymbol</c> items in unconditioned top-level ItemGroups.</summary>
    internal static IReadOnlyList<string> DeclaredPrivateSymbols(XElement root, List<string>? problems = null)
    {
        var list = new List<string>();
        foreach (var ig in root.Elements("ItemGroup"))
            foreach (var item in ig.Elements("_SQLTPrivateSymbol"))
            {
                if (ig.Attribute("Condition") != null || item.Attribute("Condition") != null)
                    problems?.Add($"line {Line(item)}: the _SQLTPrivateSymbol declaration is conditioned; it must be unconditional");
                list.AddRange(Pieces(item.Attribute("Include")?.Value));
            }
        return list;
    }

    private static IReadOnlyList<(string Name, string? Value, int Line, bool Conditioned)> DeclaredRetiredSwitches(XElement root) =>
        root.Elements("ItemGroup")
            .SelectMany(ig => ig.Elements("_SQLTRetiredPrivateSwitch")
                .Select(i => (i.Attribute("Include")?.Value ?? "", i.Attribute("Value")?.Value, Line(i),
                              ig.Attribute("Condition") != null || i.Attribute("Condition") != null)))
            .ToList();

    /// <summary>Every top-level DefineConstants addition: its symbols (no <c>$(...)</c>), its effective condition, its group.</summary>
    private static IEnumerable<(XElement Group, string Condition, IReadOnlyList<string> Symbols, int Line)> DefineAdds(XElement root)
    {
        foreach (var pg in root.Elements("PropertyGroup"))
            foreach (var dc in pg.Elements("DefineConstants"))
            {
                var cond = string.Join(" AND ", new[] { pg.Attribute("Condition")?.Value, dc.Attribute("Condition")?.Value }
                    .Where(c => !string.IsNullOrWhiteSpace(c)));
                var syms = Pieces(dc.Value).Where(p => !p.StartsWith("$(", StringComparison.Ordinal)).ToList();
                yield return (pg, cond, syms, Line(dc));
            }
    }

    /// <summary>Each private module: its DefineConstants PropertyGroup and the ItemGroup that follows it, if it removes.</summary>
    private static IReadOnlyList<(string Symbol, XElement Group, XElement? Removes)> PrivateModules(XElement root, IReadOnlyCollection<string> declared)
    {
        var modules = new List<(string, XElement, XElement?)>();
        foreach (var (group, cond, syms, _) in DefineAdds(root))
        {
            if (!IsPrivate(cond)) continue;
            foreach (var s in syms.Where(x => declared.Contains(x)))
            {
                var next = group.ElementsAfterSelf().FirstOrDefault();
                var removes = next is { Name.LocalName: "ItemGroup" } && next.Elements().Any(e => e.Attribute("Remove") != null) ? next : null;
                modules.Add((s, group, removes));
            }
        }
        return modules;
    }

    // ── (i) the declaration equals what the private condition adds ─────────────────────────────

    [Fact]
    public void Every_private_symbol_added_under_the_private_condition_is_declared_and_only_there()
    {
        var root = Root();
        var problems = new List<string>();
        var declared = DeclaredPrivateSymbols(root, problems).ToHashSet(StringComparer.Ordinal);
        _out.WriteLine("declared _SQLTPrivateSymbol: " + string.Join(", ", declared.OrderBy(s => s, StringComparer.Ordinal)));
        Assert.True(declared.Count > 0, "no _SQLTPrivateSymbol declaration was read out of buildprofile.targets");

        var addedUnderPrivate = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, cond, syms, line) in DefineAdds(root))
        {
            foreach (var s in syms)
            {
                if (IsPrivate(cond))
                {
                    addedUnderPrivate.Add(s);
                    if (!declared.Contains(s))
                        problems.Add($"line {line}: {s} is added under the private condition but is not in the _SQLTPrivateSymbol declaration, so the guard cannot see it leak");
                }
                else if (declared.Contains(s))
                    problems.Add($"line {line}: private symbol {s} is added under '{Norm(cond)}', not under exactly the private condition");
            }
        }
        foreach (var s in declared.Where(s => !addedUnderPrivate.Contains(s)))
            problems.Add($"{s} is declared private but no PropertyGroup adds it under the private condition (a stale declaration)");

        Assert.True(problems.Count == 0, "I1 (the private symbol list):\n  " + string.Join("\n  ", problems));
    }

    // ── (ii) the retired switches decide nothing ───────────────────────────────────────────────

    [Fact]
    public void No_condition_or_property_reads_or_sets_a_retired_private_switch()
    {
        var root = Root();
        var retired = DeclaredRetiredSwitches(root);
        Assert.True(retired.Count > 0, "no _SQLTRetiredPrivateSwitch declaration was read out of buildprofile.targets");
        var names = retired.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();

        foreach (var r in retired)
        {
            if (r.Conditioned) problems.Add($"line {r.Line}: the {r.Name} declaration is conditioned; it must be unconditional");
            if (r.Value != "$(" + r.Name + ")")
                problems.Add($"line {r.Line}: {r.Name} carries Value=\"{r.Value}\", not \"$({r.Name})\", so the guard cannot see -p:{r.Name}=true");
        }

        foreach (var el in root.DescendantsAndSelf())
        {
            if (names.Contains(el.Name.LocalName) && el.Parent?.Name.LocalName == "PropertyGroup")
                problems.Add($"line {Line(el)}: <{el.Name.LocalName}> SETS a retired switch; a property a -p: can override must not decide a private module");
            var cond = el.Attribute("Condition")?.Value;
            if (cond == null) continue;
            foreach (Match m in PropertyRef.Matches(cond))
                if (names.Contains(m.Groups["name"].Value))
                    problems.Add($"line {Line(el)}: a Condition reads $({m.Groups["name"].Value}), a retired switch: '{Norm(cond)}'");
        }

        Assert.True(problems.Count == 0, "I2 (retired switches):\n  " + string.Join("\n  ", problems));
    }

    // ── (iii) the Removes key on the negated private condition, directly ───────────────────────

    [Fact]
    public void Private_module_removes_key_only_on_the_negated_private_condition()
    {
        var root = Root();
        var declared = DeclaredPrivateSymbols(root).ToHashSet(StringComparer.Ordinal);
        var modules = PrivateModules(root, declared);
        var problems = new List<string>();
        var privatePatterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedGroups = new HashSet<XElement>();

        foreach (var (symbol, _, removes) in modules)
        {
            if (removes == null) { _out.WriteLine($"{symbol}: no Removes (compiles nothing of its own)"); continue; }
            ownedGroups.Add(removes);
            if (!IsNegatedPrivate(removes.Attribute("Condition")?.Value))
                problems.Add($"line {Line(removes)}: {symbol}'s Removes are keyed on '{Norm(removes.Attribute("Condition")?.Value)}', not on '{NegatedPrivateCondition}'");
            foreach (var item in removes.Elements().Where(e => e.Attribute("Remove") != null))
            {
                if (item.Attribute("Condition") != null)
                    problems.Add($"line {Line(item)}: {symbol}'s Remove of {item.Attribute("Remove")!.Value} carries its own Condition '{Norm(item.Attribute("Condition")!.Value)}'");
                foreach (var p in Pieces(item.Attribute("Remove")!.Value)) privatePatterns.Add(p.Replace('/', '\\'));
            }
            _out.WriteLine($"{symbol}: {string.Join(", ", removes.Elements().Select(e => e.Attribute("Remove")?.Value))}");
        }

        // Liveness: the three modules that compile files of their own today must be found by the walk.
        foreach (var s in new[] { "SQLT_PERFREPORT", "SQLT_SCRIPT_UPDATE", "SQLT_BOOSTER" })
            Assert.True(modules.Any(m => m.Symbol == s && m.Removes != null),
                $"liveness: the walk found no Removes for {s}; it must find them before an empty offender list means anything");

        foreach (var ig in root.Elements("ItemGroup"))
        {
            var cond = ig.Attribute("Condition")?.Value;
            if (IsNegatedPrivate(cond) && !ownedGroups.Contains(ig))
                problems.Add($"line {Line(ig)}: an ItemGroup keyed on the negated private condition follows no private module's DefineConstants PropertyGroup (an orphan: whose files are these?)");
            if (ownedGroups.Contains(ig)) continue;
            foreach (var item in ig.Elements().Where(e => e.Attribute("Remove") != null))
                foreach (var p in Pieces(item.Attribute("Remove")!.Value))
                    if (privatePatterns.Contains(p.Replace('/', '\\')))
                        problems.Add($"line {Line(item)}: {p} is a private module's file but is ALSO removed under '{Norm(cond)}'; a private module's Removes key only on the private condition");
        }

        Assert.True(problems.Count == 0, "I2 (private module Removes):\n  " + string.Join("\n  ", problems));
    }

    // ── (iv) the guard ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_boundary_guard_runs_before_CoreCompile_and_reads_both_lists()
    {
        var root = Root();
        var guards = root.Elements("Target").Where(t => t.Attribute("Name")?.Value == GuardName).ToList();
        Assert.True(guards.Count == 1, $"buildprofile.targets must declare exactly one {GuardName} target; found {guards.Count}");
        var g = guards[0];
        var problems = new List<string>();

        if (g.Attribute("BeforeTargets")?.Value != "CoreCompile")
            problems.Add($"BeforeTargets is '{g.Attribute("BeforeTargets")?.Value}', not 'CoreCompile'");
        // No Condition at all: the WPF _wpftmp inner build is the FIRST CoreCompile and compiles the same leaked symbols,
        // and design-time builds are not exempted either (the comment at the target says why).
        if (g.Attribute("Condition") != null)
            problems.Add($"the target carries Condition '{Norm(g.Attribute("Condition")!.Value)}'; it must run in every build of the project, the _wpftmp inner build included");

        var items = g.Descendants().Where(e => e.Parent?.Name.LocalName == "ItemGroup").ToList();
        if (!items.Any(e => e.Attribute("Include")?.Value == "@(_SQLTPrivateSymbol)"))
            problems.Add("the guard never reads @(_SQLTPrivateSymbol)");
        // The guard reads DefineConstants as Csc sees it, UNESCAPED: a global -p:DefineConstants=A%3BB stays escaped in the
        // raw property, so Include="$(DefineConstants)" makes ONE item "A;B" and clauses (a) and (c) misjudge it
        // (fix round 1, 2026-10-28; probe in meta evidence/bundle-private-tier-gating-2026-10-27/round1/unescape-probe/).
        // It also splits on ',' and space, the other two separators Csc splits on: "RELEASE%2CSQLT_CONSULTANT" is one
        // ';'-item but two Csc symbols (fix round 2, 2026-10-28; round2/separator-probe/). The second Unescape is
        // load-bearing: MSBuild re-escapes a .Replace result, so without it the whole set is ONE item.
        var defined = items.Where(e => e.Name.LocalName == "_SQLTGuardDefined").ToList();
        if (defined.Count != 1)
            problems.Add($"the guard must build _SQLTGuardDefined exactly once; found {defined.Count}");
        else if (defined[0].Attribute("Include")?.Value != GuardDefinedInclude)
            problems.Add($"line {Line(defined[0])}: _SQLTGuardDefined Include is '{defined[0].Attribute("Include")?.Value}', not {GuardDefinedInclude} (the final DefineConstants, unescaped and split on ';' ',' space as Csc splits it)");
        if (!items.Any(e => (e.Attribute("Condition")?.Value ?? "").Contains("'" + Marker + "'", StringComparison.Ordinal)))
            problems.Add($"the guard never looks for {Marker}");

        var errors = g.Elements("Error").ToList();
        if (errors.Count == 0) problems.Add("the guard raises no Error");
        foreach (var e in errors)
        {
            if (e.Attribute("Code")?.Value != "SQLT0901") problems.Add($"line {Line(e)}: an Error without Code=\"SQLT0901\"");
            if (!(e.Attribute("Text")?.Value ?? "").Contains(GuardName, StringComparison.Ordinal))
                problems.Add($"line {Line(e)}: an Error whose text does not name {GuardName}");
        }
        var conds = errors.Select(e => Norm(e.Attribute("Condition")?.Value)).ToList();
        if (!conds.Any(c => c.StartsWith(Norm(NegatedPrivateCondition) + " AND ", StringComparison.Ordinal) && c.Contains("@(_SQLTGuardPrivateLeaked)")))
            problems.Add("no clause (a): an Error under the negated private condition on a leaked private symbol");
        if (!conds.Any(c => c.StartsWith(Norm(NegatedPrivateCondition) + " AND ", StringComparison.Ordinal) && c.Contains("%(_SQLTRetiredPrivateSwitch.Value)")))
            problems.Add("no clause (b): an Error under the negated private condition on a retired switch's Value");
        if (!conds.Any(c => c.Contains("@(_SQLTGuardMarker)") && !c.Contains("SQLTriagePrivate")))
            problems.Add($"no clause (c): an Error in EVERY profile when {Marker} is missing");

        // The guard's own decisions must read items or the two inputs, never a property this file sets.
        foreach (var e in g.Descendants().Where(x => x.Attribute("Condition") != null))
            foreach (Match m in PropertyRef.Matches(e.Attribute("Condition")!.Value))
                if (m.Groups["name"].Value is not ("SQLTriagePrivate" or "SQLTriageProfile"))
                    problems.Add($"line {Line(e)}: the guard decides on $({m.Groups["name"].Value}); only the two profile inputs and items may decide");

        Assert.True(problems.Count == 0, GuardName + ":\n  " + string.Join("\n  ", problems));
    }

    /// <summary>(iv-d) The profile value is EXACT (lane bundle-community-public-download A2, 2026-12-02): the guard holds an
    /// SQLT0901 Error that fires unless SQLTriageProfile equals 'full' or 'community' ORDINALLY. MSBuild conditions compare
    /// case-insensitively, so 'Community' built as community and 'community ' built full while each stamped its own
    /// spelling. Read from the XML (structure); the behaviour half is Build.ProfileValueExactGuardTests.</summary>
    [Fact]
    public void The_boundary_guard_refuses_a_profile_that_is_not_exactly_full_or_community()
    {
        const string full = "!$([System.String]::Equals('$(SQLTriageProfile)', 'full', StringComparison.Ordinal))";
        const string community = "!$([System.String]::Equals('$(SQLTriageProfile)', 'community', StringComparison.Ordinal))";
        var g = Root().Elements("Target").Single(t => t.Attribute("Name")?.Value == GuardName);
        var hits = g.Elements("Error").Where(e =>
        {
            var c = Norm(e.Attribute("Condition")?.Value);
            return c == Norm(full + " AND " + community) || c == Norm(community + " AND " + full);
        }).ToList();
        Assert.True(hits.Count == 1,
            $"{GuardName} must hold exactly one Error conditioned on {full} AND {community} (found {hits.Count}); without it a profile spelled 'Community', 'community ' or 'free' builds as whatever MSBuild's case-insensitive conditions make of it");
        Assert.Equal("SQLT0901", hits[0].Attribute("Code")?.Value);
        Assert.Contains("[$(SQLTriageProfile)]", hits[0].Attribute("Text")?.Value ?? "", StringComparison.Ordinal);
    }

    // ── (v) the marker ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_profile_evaluated_marker_is_appended_in_every_profile()
    {
        var adds = DefineAdds(Root()).Where(a => a.Symbols.Contains(Marker)).ToList();
        Assert.True(adds.Count > 0, $"no PropertyGroup appends {Marker}; guard clause (c) would fail every build");
        Assert.All(adds, a => Assert.True(a.Condition.Length == 0,
            $"line {a.Line}: {Marker} is appended under '{a.Condition}'; it must be unconditional, or clause (c) fails that profile"));
    }

    // ── (vi) the oracle map, and the product against its stamp ─────────────────────────────────

    [Fact]
    public void The_symbol_to_const_map_matches_the_declaration_and_the_product_consts_follow_its_stamp()
    {
        var declared = DeclaredPrivateSymbols(Root()).ToHashSet(StringComparer.Ordinal);
        var mapped = ProductBuildProfile.PrivateModuleConsts.Keys.ToHashSet(StringComparer.Ordinal);
        Assert.True(declared.SetEquals(mapped),
            "ProductBuildProfile.PrivateModuleConsts must name exactly the declared private symbols. Declared only: ["
            + string.Join(", ", declared.Except(mapped)) + "]; mapped only: [" + string.Join(", ", mapped.Except(declared)) + "]");

        _out.WriteLine(ProductBuildProfile.Describe() + "; edition " + ProductBuildProfile.Edition);
        var mismatches = ProductBuildProfile.PrivateModuleMismatches();
        Assert.True(mismatches.Count == 0,
            "I1: a private module const disagrees with the private condition read off the product's own stamp ("
            + ProductBuildProfile.Describe() + "): " + string.Join("; ", mismatches));
    }
}
