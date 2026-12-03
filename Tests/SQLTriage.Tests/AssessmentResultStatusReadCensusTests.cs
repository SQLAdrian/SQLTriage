/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// built product assembly (<see cref="ProductIl"/>), the way <c>CheckBadgeClassificationTests</c> and
/// <c>DeliverableMapperCensusTests</c> read it, so a Razor page's markup (compiled into its BuildRenderTree) is seen
/// exactly like a .cs file. UNIVERSE: every owning member (lambdas, display classes and async state machines mapped back
/// to their owner) whose body calls <c>AssessmentResult.get_Status</c>. RULE: each carries a
/// <see cref="ReadsAssessmentStatusAttribute"/> mark with its reason (on the member, or on its class), read through
/// <see cref="CensusMarkers"/> (reflection over custom attribute data, never a hand list), or the census is RED. THE INVARIANT IT GUARDS (L2): every place that turns an Assessment row into pass / finding /
/// informational / not-run calls <see cref="AssessmentResultClassifier.BucketOf"/>, never a Status compare of its own.
///
/// <para>WHAT IT CANNOT SEE, said here so nobody reads more into a green run: a read through reflection or
/// <c>dynamic</c>; a Status COPIED into another type first (<c>BundleFinding.Status</c>, <c>FindingRow.State</c>) and
/// compared there; a compare in the test assembly. It is a MEMBER LIST, never a count (IL is configuration-specific).</para>
/// </summary>
public sealed class AssessmentResultStatusReadCensusTests
{
    private readonly ITestOutputHelper _out;

    public AssessmentResultStatusReadCensusTests(ITestOutputHelper output) => _out = output;

    private const string Svc = "SQLTriage.Data.Services.";

    /// <summary>The allowance read from the marks. Member marks (method, constructor, property accessor, or a class mark
    /// with Target TypeInitializer / Markup) cover one owner key (type full name with '+' as '.', then member name).
    /// A plain class mark covers the class's OWN members: an owner whose type IS the class, not a type nested in it.</summary>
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

        foreach (var (site, data) in CensusMarkers.Find(ProductIl.Product, typeof(ReadsAssessmentStatusAttribute).FullName!))
        {
            var where = CensusMarkers.Describe(site);
            var why = CensusMarkers.Arg(data, 0) as string ?? "";
            if (string.IsNullOrWhiteSpace(why)) failures.Add($"MARK-WHY {where}: [ReadsAssessmentStatus] needs a reason");
            var target = CensusMarkers.Named(data, nameof(ReadsAssessmentStatusAttribute.Target)) is int t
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

    private static bool IsStatusGetter(MethodBase callee) =>
        callee.DeclaringType == typeof(AssessmentResult) && callee.Name == "get_Status";

    private static string Normal(ProductIl.Owner o) => TypeKey(o.Type) + "." + o.Name;

    private static string TypeKey(Type t) => (t.FullName ?? t.Name).Replace('+', '.');

    /// <summary>ONE rule for allowed and for stale: a member mark covers its key; a class mark covers an owner whose
    /// type IS the class (not a type nested in it).</summary>
    private static bool IsAllowed(string key, string ownerType) =>
        Marks.Value.Members.ContainsKey(key) || Marks.Value.Classes.ContainsKey(ownerType);

    private void Guard(string what) =>
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, what + " (assessment-low-info-scoring 2026-10-27, Release)");

    /// <summary>Owner key -> (how many reads its bodies make, printed and never asserted as a number; the owner's type key).</summary>
    private static SortedDictionary<string, (int Reads, string OwnerType)> Census()
    {
        var readers = new SortedDictionary<string, (int Reads, string OwnerType)>(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            if (!IsStatusGetter(callee)) continue;
            var owner = ProductIl.OwnerOf(caller);
            var key = Normal(owner);
            readers[key] = (readers.TryGetValue(key, out var n) ? n.Reads + 1 : 1, TypeKey(owner.Type));
        }
        return readers;
    }

    [Fact]
    public void Every_read_of_an_assessment_rows_status_is_the_classifier_or_a_named_exemption()
    {
        Guard("the AssessmentResult.Status read census (zero offenders)");
        var census = Census();
        var marks = Marks.Value;
        foreach (var kv in marks.Members.OrderBy(k => k.Key, StringComparer.Ordinal))
            _out.WriteLine($"MARK {kv.Key} | - | - | - | {kv.Value}");
        foreach (var kv in marks.Classes.OrderBy(k => k.Key, StringComparer.Ordinal))
            _out.WriteLine($"MARK {kv.Key}.* | - | - | - | {kv.Value}");
        foreach (var kv in census)
            _out.WriteLine($"reads AssessmentResult.Status: {kv.Key} ({kv.Value.Reads} call site(s)) "
                         + (IsAllowed(kv.Key, kv.Value.OwnerType) ? "allowed" : "OFFENDER"));

        Assert.True(marks.Failures.Count == 0, "[ReadsAssessmentStatus] marks the census cannot honour:\n" + string.Join("\n", marks.Failures));
        var offenders = census.Where(kv => !IsAllowed(kv.Key, kv.Value.OwnerType)).Select(kv => kv.Key).ToList();
        Assert.True(offenders.Count == 0,
            "a member reads AssessmentResult.Status outside the classifier (L2: route it through "
            + "AssessmentResultClassifier.BucketOf / IsFinding / StatusCss / MatchesStatusFilter, or mark it with the reason "
            + "it is a serialiser, a copy or corpus-only: [ReadsAssessmentStatus(\"<why>\")] on the member (ONE overload), "
            + "or on the class with Target = CensusMarkTarget.TypeInitializer for a static field initializer, or in a "
            + ".razor file @attribute [SQLTriage.Data.ReadsAssessmentStatus(\"<why>\", Target = SQLTriage.Data.CensusMarkTarget.Markup)] "
            + "for markup):\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Liveness_the_census_sees_the_classifier_and_the_vulnerability_assessment_page_reads_none()
    {
        Guard("the AssessmentResult.Status read census liveness floor");
        var census = Census();

        // The walk works: it sees the one function that must read the Status.
        Assert.True(census.ContainsKey(Svc + "Assessment.AssessmentResultClassifier.BucketOf"),
            "liveness: the census did not see AssessmentResultClassifier.BucketOf read AssessmentResult.Status; the IL walk "
            + "or the owner mapping is broken, so a green offender list proves nothing");

        // The page that before this lane compared Status in four .cs members and three markup expressions reads none.
        var page = census.Keys.Where(k => k.StartsWith("SQLTriage.Pages.VulnerabilityAssessment.", StringComparison.Ordinal)).ToList();
        Assert.True(page.Count == 0, "the VA page reads AssessmentResult.Status itself:\n" + string.Join("\n", page));

        // The page calls the shared function (a page that stopped counting would also read none).
        var callers = ProductIl.AllCalls()
            .Where(c => c.Callee.DeclaringType == typeof(AssessmentResultClassifier)
                     && c.Callee.Name == nameof(AssessmentResultClassifier.BucketOf))
            .Select(c => Normal(ProductIl.OwnerOf(c.Caller)))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var c in callers.OrderBy(x => x, StringComparer.Ordinal)) _out.WriteLine("calls BucketOf: " + c);
        Assert.Contains("SQLTriage.Data.Services.AssessmentSummary.FromResults", callers);
        Assert.Contains(callers, c => c.StartsWith("SQLTriage.Pages.VulnerabilityAssessment.", StringComparison.Ordinal));
    }

    [Fact]
    public void No_allow_list_entry_is_stale()
    {
        Guard("the AssessmentResult.Status read census stale-entry check");
        var census = Census();
        var marks = Marks.Value;
        // The SAME rule as IsAllowed: a member mark is live when its key reads; a class mark is live when an owner whose
        // type IS the class reads. A member compiled out of a leg (BuildDbaHandoffPdfAsync under
        // #if !SQLT_NO_REPORT_DBA_HANDOFF on community) is absent there WITH its mark, so it needs no excuse.
        var stale = marks.Members.Keys.Where(k => !census.ContainsKey(k))
            .Concat(marks.Classes.Keys.Where(c => !census.Values.Any(v => v.OwnerType == c)).Select(c => c + ".*"))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        Assert.True(stale.Count == 0,
            "[ReadsAssessmentStatus] marks on sites that no longer read the Status (remove the mark):\n" + string.Join("\n", stale));
    }
}
