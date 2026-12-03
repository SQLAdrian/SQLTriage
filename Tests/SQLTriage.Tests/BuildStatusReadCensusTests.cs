/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane patch-currency (2026-11-10; brief C12), STRUCTURAL: IL over the built product assembly (<see cref="ProductIl"/>),
/// in the <c>AssessmentResultStatusReadCensusTests</c> shape, so a Razor page's markup (compiled into its BuildRenderTree)
/// is seen exactly like a .cs file. THE INVARIANT IT GUARDS: every surface that reports a SQL Server patch level or
/// support status gets its sentence from <see cref="BuildCatalogueService.Describe"/> (or the helpers that type owns).
/// UNIVERSE: every owning member (lambdas, display classes and async state machines mapped back to their owner) whose body
/// calls a property getter of a lookup-result type (<see cref="BuildStatus"/>, <see cref="MissedUpdate"/>,
/// <see cref="MissedFix"/>). RULE: the owner is <see cref="BuildCatalogueService"/> (or a type nested in it), or carries a
/// <see cref="ReadsBuildStatusAttribute"/> mark with its reason, read through <see cref="CensusMarkers"/> (reflection over
/// custom attribute data, never a hand list). No marks are in use at the lane's close: the Servers card, its modal and the
/// SQL Assessment LatestCU row all read <see cref="BuildDescription"/>, the words Describe produced.
///
/// <para>WHAT IT CANNOT SEE: a read through reflection or <c>dynamic</c>; a value COPIED out of a result into another type
/// and printed there; a patch-level sentence composed from scratch without touching a result at all. The last is what the
/// companion phrase TRIPWIRE below is for, and it is only a tripwire. It is a MEMBER LIST, never a count.</para>
/// </summary>
public sealed class BuildStatusReadCensusTests
{
    private readonly ITestOutputHelper _out;

    public BuildStatusReadCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly Type[] ResultTypes = { typeof(BuildStatus), typeof(MissedUpdate), typeof(MissedFix) };

    private sealed record Allowance(Dictionary<string, string> Members, Dictionary<string, string> Classes, List<string> Failures);

    private static readonly Lazy<Allowance> Marks = new(ReadMarks);

    private static Allowance ReadMarks()
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                    | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = new List<string>();
        void Add(Dictionary<string, string> into, string key, string why, string where)
        {
            if (!into.TryAdd(key, why))
                failures.Add($"DUPLICATE-MARK {key}: marked twice (again on {where}); overloads share one key, mark ONE");
        }

        foreach (var (site, data) in CensusMarkers.Find(ProductIl.Product, typeof(ReadsBuildStatusAttribute).FullName!))
        {
            var where = CensusMarkers.Describe(site);
            var why = CensusMarkers.Arg(data, 0) as string ?? "";
            if (string.IsNullOrWhiteSpace(why)) failures.Add($"MARK-WHY {where}: [ReadsBuildStatus] needs a reason");
            var target = CensusMarkers.Named(data, nameof(ReadsBuildStatusAttribute.Target)) is int t
                ? (CensusMarkTarget)t : CensusMarkTarget.Members;
            switch (site)
            {
                case Type type when target == CensusMarkTarget.Members:
                    Add(classes, TypeKey(type), why, where);
                    break;
                case Type type when target == CensusMarkTarget.TypeInitializer:
                    Add(members, type.TypeInitializer is { } cctor ? Normal(ProductIl.OwnerOf(cctor)) : TypeKey(type) + "..cctor", why, where);
                    break;
                case Type type:
                    var render = type.GetMethods(Declared).FirstOrDefault(m => m.Name == "BuildRenderTree");
                    Add(members, render is not null ? Normal(ProductIl.OwnerOf(render)) : TypeKey(type) + ".BuildRenderTree", why, where);
                    break;
                case MethodBase m:
                    if (target != CensusMarkTarget.Members) failures.Add($"MARK-TARGET {where}: Target is for class marks only");
                    Add(members, Normal(ProductIl.OwnerOf(m)), why, where);
                    break;
                case PropertyInfo p:
                    foreach (var accessor in new[] { p.GetGetMethod(true), p.GetSetMethod(true) })
                        if (accessor is not null) Add(members, Normal(ProductIl.OwnerOf(accessor)), why, where);
                    break;
            }
        }
        return new Allowance(members, classes, failures);
    }

    private static bool IsResultGetter(MethodBase callee) =>
        callee.Name.StartsWith("get_", StringComparison.Ordinal) && ResultTypes.Contains(callee.DeclaringType);

    private static string Normal(ProductIl.Owner o) => TypeKey(o.Type) + "." + o.Name;

    private static string TypeKey(Type t) => (t.FullName ?? t.Name).Replace('+', '.');

    /// <summary>The owner is the service itself or a type declared inside it (its Wording helpers).</summary>
    private static bool IsService(Type t)
    {
        for (Type? x = t; x is not null; x = x.DeclaringType)
            if (x == typeof(BuildCatalogueService)) return true;
        return false;
    }

    private static bool IsAllowed(string key, Type ownerType) =>
        IsService(ownerType) || Marks.Value.Members.ContainsKey(key) || Marks.Value.Classes.ContainsKey(TypeKey(ownerType));

    private void Guard(string what) =>
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, what + " (patch-currency 2026-11-10, Release)");

    private static SortedDictionary<string, (int Reads, Type OwnerType)> Census()
    {
        var readers = new SortedDictionary<string, (int Reads, Type OwnerType)>(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            if (!IsResultGetter(callee)) continue;
            var owner = ProductIl.OwnerOf(caller);
            // A result type's own compiler-generated members (none today: plain auto-properties) are not readers.
            if (ResultTypes.Contains(owner.Type)) continue;
            var key = Normal(owner);
            readers[key] = (readers.TryGetValue(key, out var n) ? n.Reads + 1 : 1, owner.Type);
        }
        return readers;
    }

    [Fact]
    public void Every_reader_of_a_patch_level_result_is_describe_or_a_named_exemption()
    {
        Guard("the BuildStatus read census (zero offenders)");
        var census = Census();
        foreach (var kv in census)
            _out.WriteLine($"reads a patch-level result: {kv.Key} ({kv.Value.Reads} call site(s)) "
                         + (IsAllowed(kv.Key, kv.Value.OwnerType) ? "allowed" : "OFFENDER"));
        Assert.True(Marks.Value.Failures.Count == 0, "[ReadsBuildStatus] marks the census cannot honour:\n" + string.Join("\n", Marks.Value.Failures));
        var offenders = census.Where(kv => !IsAllowed(kv.Key, kv.Value.OwnerType)).Select(kv => kv.Key).ToList();
        Assert.True(offenders.Count == 0,
            "a member reads a patch-level lookup result outside BuildCatalogueService.Describe. Take the words from "
            + "BuildCatalogueService.Describe / DescribeServer (BuildDescription), or mark the member with the reason it must read "
            + "the raw result: [ReadsBuildStatus(\"<why>\")] (in a .razor file @attribute [SQLTriage.Data.ReadsBuildStatus(\"<why>\", "
            + "Target = SQLTriage.Data.CensusMarkTarget.Markup)] for markup):\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Liveness_the_census_sees_describe_read_the_result_and_the_servers_page_reads_none()
    {
        Guard("the BuildStatus read census liveness floor");
        var census = Census();
        Assert.True(census.ContainsKey("SQLTriage.Data.Services.BuildCatalogueService.Describe"),
            "liveness: the census did not see BuildCatalogueService.Describe read BuildStatus; the IL walk or the owner mapping is "
            + "broken, so a green offender list proves nothing");
        var page = census.Keys.Where(k => k.StartsWith("SQLTriage.Pages.Servers.", StringComparison.Ordinal)).ToList();
        Assert.True(page.Count == 0, "the Servers page reads a patch-level result itself:\n" + string.Join("\n", page));

        // The page and the assessment row take their words from Describe (a page that stopped showing patch level would
        // also read none).
        var callers = ProductIl.AllCalls()
            .Where(c => c.Callee.DeclaringType == typeof(BuildCatalogueService)
                     && (c.Callee.Name == nameof(BuildCatalogueService.DescribeServer) || c.Callee.Name == nameof(BuildCatalogueService.Describe)))
            .Select(c => TypeKey(ProductIl.OwnerOf(c.Caller).Type))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var c in callers.OrderBy(x => x, StringComparer.Ordinal)) _out.WriteLine("calls Describe: " + c);
        Assert.Contains("SQLTriage.Pages.Servers", callers);
        Assert.Contains("SQLTriage.Data.Services.SqlAssessmentService", callers);
    }

    [Fact]
    public void No_mark_is_stale()
    {
        Guard("the BuildStatus read census stale-mark check");
        var census = Census();
        var stale = Marks.Value.Members.Keys.Where(k => !census.ContainsKey(k))
            .Concat(Marks.Value.Classes.Keys.Where(c => !census.Values.Any(v => TypeKey(v.OwnerType) == c)).Select(c => c + ".*"))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        Assert.True(stale.Count == 0, "[ReadsBuildStatus] marks on sites that no longer read a patch-level result (remove the mark):\n"
            + string.Join("\n", stale));
    }

    // ── The phrase TRIPWIRE ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Retired patch-level phrases (brief Q3: "updates behind", never "CUs behind"; C7: "Build is current" and a
    /// bare "Current" said what nobody could know).</summary>
    internal static readonly string[] RetiredPhrases = { "CUs behind", "cumulative updates", "Build is current" };

    private static IEnumerable<(string Owner, string Literal)> ProductLiterals()
    {
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
            {
                byte[]? il = null;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                if (il is not { Length: > 0 }) continue;
                foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                {
                    if (ins.Op != OpCodes.Ldstr) continue;
                    string? s = null;
                    try { s = m.Module.ResolveString(ins.Token); } catch { }
                    if (s is not null) yield return (TypeKey(ProductIl.OwnerOf(m).Type), s);
                }
            }
    }

    /// <summary>
    /// ⚠ A TRIPWIRE, NOT THE GUARANTEE (CLAUDE.md generation rule 2(b)): it scans the CHARACTERS of every string literal
    /// (ldstr) in the product assembly for the retired phrases, plus a literal that is exactly "Current" on the Servers
    /// page. A sentence built from other words, or split across literals, passes it. The guarantee is the IL census
    /// above: patch-level words come from BuildCatalogueService.Describe.
    /// </summary>
    [Fact]
    public void Tripwire_no_product_string_says_cus_behind_or_build_is_current()
    {
        var literals = ProductLiterals().ToList();
        // Liveness: the scan reads Describe's own wording.
        Assert.Contains(literals, l => l.Owner.StartsWith("SQLTriage.Data.Services.BuildCatalogueService", StringComparison.Ordinal)
                                       && l.Literal.Contains("update behind", StringComparison.Ordinal));
        var offenders = literals
            .Where(l => RetiredPhrases.Any(p => l.Literal.Contains(p, StringComparison.OrdinalIgnoreCase))
                     || (l.Owner == "SQLTriage.Pages.Servers" && l.Literal.Trim() == "Current"))
            .Select(l => $"{l.Owner}: \"{l.Literal.Trim()}\"")
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        Assert.True(offenders.Count == 0,
            "a product string carries a retired patch-level phrase; take the words from BuildCatalogueService.Describe "
            + "(\"updates behind\", \"no newer update known as of ...\"):\n" + string.Join("\n", offenders));
    }
}
