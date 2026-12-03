/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// INV-U5a-3, STRUCTURAL (IL over the built product assembly, both profiles; ProductIl). UNIVERSE:
/// every method body whose IL calls a getter of RecommendedAction, Eli5Remediation or
/// DetailedRemediation DECLARED ON SqlCheck or CheckResult (other same-named properties, e.g. on
/// FindingTranslation, PlaybookCheck or BlitzCatalogEntry, do not count; the declaring type is read
/// from the member reference). Lambdas, display classes and async state machines count, mapped back to
/// their owning member; Razor pages are their generated classes. RULE: each owning member ALSO calls
/// FixStepsPresenter.For, FixStepsPresenter.TextOrNotice or IContentEntitlements.Has, or it is on
/// <see cref="Residual"/> with its reason. ⚠ IL is configuration-specific: this pins ZERO offenders
/// and a liveness floor (at least one presenter caller), never a count. QuickCheckResultStore.WriteRun
/// serialises by reflection, so it is outside this census by construction (the INV-U5a-3 exception:
/// the per-server results JSON omits withheld fix text).
/// presenter once AND shows a raw getter's value elsewhere in the same body passes. The census cannot tell which read
/// reaches the screen or an export. No per-page render test covers that case today; it is a recorded residual.
/// </summary>
public sealed class FixTextCensusTests
{
    private readonly ITestOutputHelper _out;

    public FixTextCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>Readers that do not display or export fix text, each with its reason (the brief's E7 list).</summary>
    internal static readonly IReadOnlyDictionary<string, string> Residual = new Dictionary<string, string>
    {
        ["SQLTriage.Data.CheckExecutionService.ExecuteSingleCheckAsync"] =
            "copies catalogue text into the result; the catalogue is stripped upstream (CatalogueFixStripTests)",
        ["SQLTriage.Data.Services.ImportResultsService.EnrichResults"] =
            "fills an imported result from the catalogue; stripped upstream",
        ["SQLTriage.Data.Services.ImportResultsService.NeedsEnrichment"] =
            "reads only to decide whether a result needs filling from the catalogue; displays nothing",
        ["SQLTriage.Pages.Playbooks.MapToPlaybook"] =
            "copies catalogue text (stripped upstream); the page shows the notice when fix steps are not included",
    };

    private static readonly HashSet<Type> FixTextOwners = new() { typeof(SqlCheck), typeof(CheckResult) };
    private static readonly HashSet<string> FixTextGetters = new(StringComparer.Ordinal)
    {
        "get_" + nameof(SqlCheck.RecommendedAction),
        "get_" + nameof(SqlCheck.Eli5Remediation),
        "get_" + nameof(SqlCheck.DetailedRemediation),
        // Lane sqltriage-fix-text-for-named-objects (I-6): composed per-object fixes are fix-step content too. Both are
        // declared on CheckResult only; the producer fills them only when FixStepsPresenter.Allows (FixTextProducerTests).
        "get_" + nameof(CheckResult.ObjectFixes),
        "get_" + nameof(CheckResult.ObjectFixUnavailable),
    };

    private static bool IsFixGetter(MethodBase c) =>
        c.DeclaringType is { } d && FixTextOwners.Contains(d) && FixTextGetters.Contains(c.Name);

    private static bool IsPresenter(MethodBase c) =>
        (c.DeclaringType == typeof(FixStepsPresenter) && c.Name is nameof(FixStepsPresenter.For) or nameof(FixStepsPresenter.TextOrNotice)
            or nameof(FixStepsPresenter.Allows) or nameof(FixStepsPresenter.ListFor))
        || (c.DeclaringType == typeof(IContentEntitlements) && c.Name == nameof(IContentEntitlements.Has));

    private static Dictionary<string, (bool Reads, bool Presents)> Census()
    {
        var byOwner = new Dictionary<string, (bool Reads, bool Presents)>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
            {
                var callees = ProductIl.Callees(m);
                bool reads = callees.Any(IsFixGetter);
                bool presents = callees.Any(IsPresenter);
                if (!reads && !presents) continue;
                var key = ProductIl.OwnerOf(m).Key;
                byOwner.TryGetValue(key, out var v);
                byOwner[key] = (v.Reads || reads, v.Presents || presents);
            }
        return byOwner;
    }

    [Fact]
    public void Every_fix_text_reader_goes_through_the_presenter()
    {
        var census = Census();
        var offenders = census.Where(kv => kv.Value.Reads && !kv.Value.Presents && !Residual.ContainsKey(kv.Key))
                              .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0,
            "These members read SQLTriage fix text and show or export it without FixStepsPresenter. Route the "
            + "value through FixStepsPresenter.For/TextOrNotice (or gate on IContentEntitlements.Has), or add "
            + "the member to FixTextCensusTests.Residual with the reason it displays nothing:\n  "
            + string.Join("\n  ", offenders));
    }

    /// <summary>Liveness for the widened getters: at least one product member reads ObjectFixes (the /audit page, the API
    /// row), so a census that stopped seeing them would go red here instead of passing on nothing.</summary>
    [Fact]
    public void The_object_fix_getter_has_a_product_reader()
    {
        var readers = new List<string>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                if (ProductIl.Callees(m).Any(c => c.DeclaringType == typeof(CheckResult) && c.Name == "get_" + nameof(CheckResult.ObjectFixes)))
                    readers.Add(ProductIl.OwnerOf(m).Key);
        foreach (var r in readers.Distinct()) _out.WriteLine("ObjectFixes reader: " + r);
        Assert.True(readers.Count > 0, "liveness: no product member reads CheckResult.ObjectFixes, so the census sees nothing");
    }

    [Fact]
    public void The_census_is_live_and_its_residual_is_current()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the liveness floors of the fix-text census (2026-09-30, Release)");
        var census = Census();
        Assert.True(census.Count(kv => kv.Value.Presents) >= 1, "liveness floor: no presenter caller found in the product IL");
        Assert.True(census.Count(kv => kv.Value.Reads) >= 1, "liveness floor: no fix-text reader found in the product IL");
        // A Residual entry that no longer reads fix text is stale.
        var stale = Residual.Keys.Where(k => !census.TryGetValue(k, out var v) || !v.Reads).ToList();
        Assert.Empty(stale);
    }
}
