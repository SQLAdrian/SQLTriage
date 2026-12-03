/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Models;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Findings;

/// <summary>
/// Lane framework-m1, item 7(c): every C# producer of a <see cref="CheckResult"/>, enumerated FROM THE COMPILED
/// PRODUCT IL (ProductIl: every <c>newobj CheckResult::.ctor</c>, attributed to its owning method through lambdas and
/// async state machines), pinned as a SET. A CheckResult starts with Passed = false, so every construction site is
/// FAIL-capable unless proved otherwise; the census does not try to tell PASS-only sites apart (a stated over-count).
/// The corpus reader (<see cref="CorpusReader"/>) is the one producer that fills <see cref="CheckResult.Offenders"/>
/// from a check's own output (its plan-probe branch too, ExecutePlanProbeAsync, which fills the result this method made:
/// since lane bundle-our-own-footprint-on-the-client-s-server the plan.warnings evaluator hands FindingRows the column the
/// check's T-SQL would have returned); the two history rehydrations below replay the rows that reader produced (offenders_json,
/// since lane bundle-governance-history-honesty), and they run no check. Red when a site appears (a new producer must say whether it names objects) or
/// disappears (re-pin, and say which stage moved it).
/// Limit: a CheckResult made by reflection or deserialisation (QuickCheckResultStore, imports) is not a producer
/// and does not show; IL owners are configuration-specific in principle, so the set is checked on both profiles.
/// </summary>
// Lane framework-m1 (2026-10-14, item 7c): an IL read of newobj CheckResult sites that asserts a SET of owners only.
[PinsNoProductNumber("pins no number: asserts that the set of methods constructing CheckResult equals a pinned list of owner names, "
    + "both directions (a new site and a vanished site both go red), and that the corpus reader is among them (a presence); "
    + "the count it prints is information. Measured the same 4 owners on Release community and Release full, 2026-10-14.")]
public sealed class CheckResultProducerCensusTests
{
    private readonly ITestOutputHelper _out;
    public CheckResultProducerCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>The corpus verdict-row reader: it reads the `offenders` column (FindingRows).</summary>
    internal const string CorpusReader = "SQLTriage.Data.CheckExecutionService.ExecuteSingleCheckAsync";

    /// <summary>Owner method keys ("Namespace.Type.Method") of every OTHER CheckResult construction site.
    /// Measured 2026-10-14 on Release community and Release full (lane-check lc-3): three. Lane framework-m5 (2026-10-20)
    /// removed CheckClassification.IsScorableHistory's throwaway result (it now classifies the stored verdict directly),
    /// leaving two. Neither runs a check: both rehydrate history rows, and since lane bundle-governance-history-honesty they carry
    /// the stored offenders too.</summary>
    internal static readonly string[] OtherProducers =
    {
        // Data/Services/GovernanceHistoryService.cs:848, history rehydration; carries offenders from offenders_json since lane bundle-governance-history-honesty.
        "SQLTriage.Data.Services.GovernanceHistoryService.LoadLastKnownResults",
        // Data/Services/GovernanceHistoryService.cs:788, history rehydration; carries offenders from offenders_json since lane bundle-governance-history-honesty.
        "SQLTriage.Data.Services.GovernanceHistoryService.LoadLatestCheckResults",
    };

    internal static IReadOnlyList<string> Owners()
    {
        var owners = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                foreach (var c in ProductIl.Callees(m))
                {
                    if (c is not ConstructorInfo || c.DeclaringType != typeof(CheckResult)) continue;
                    var o = ProductIl.OwnerOf(m);
                    var outer = o.Type;
                    while (outer.DeclaringType is not null) outer = outer.DeclaringType;
                    owners.Add(outer.FullName + "." + o.Name);
                }
        return owners.ToList();
    }

    [Fact]
    public void Every_CheckResult_producer_is_pinned()
    {
        var owners = Owners();
        foreach (var o in owners) _out.WriteLine(o);
        _out.WriteLine($"producers: {owners.Count} (corpus reader 1, other {owners.Count(o => o != CorpusReader)})");
        Assert.Contains(CorpusReader, owners);
        var others = owners.Where(o => o != CorpusReader).ToList();
        var added = others.Except(OtherProducers).ToList();
        var gone = OtherProducers.Except(others).ToList();
        Assert.True(added.Count == 0 && gone.Count == 0,
            $"CheckResult producers changed. New (say whether it names objects; framework-m1 stage item): [{string.Join(", ", added)}]. " +
            $"Gone (re-pin): [{string.Join(", ", gone)}].");
    }
}
