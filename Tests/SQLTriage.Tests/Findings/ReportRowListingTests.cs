/* In the name of God, the Merciful, the Compassionate */

// ReportRowListing: the ONE place a licence tier hides check rows from the Audit Assessment PDF
// (lane assessment-pdf-rows-by-tier, 2026-10-19). NOT gated: the policy compiles outside every #if, so
// these run on every profile, CI's community lane included. The rendered-bytes half is
// Gated/AssessmentPdfRowListingTests (the findings PDF is compiled out of community).

#nullable enable

using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Findings;

public class ReportRowListingTests
{
    // The whole decision table, written out by hand: Adrian's ruling 2026-10-19 plus critic ruling C7.
    // Community (FailedOnly) = Fail. Full (FailedAndPartial) = Fail + Warn ("Partial"). Consultant (All) = every state.
    private static readonly Dictionary<(RowListing, FindingState), bool> Expected = new()
    {
        [(RowListing.FailedOnly, FindingState.Pass)] = false,
        [(RowListing.FailedOnly, FindingState.Fail)] = true,
        [(RowListing.FailedOnly, FindingState.Error)] = false,
        [(RowListing.FailedOnly, FindingState.Skipped)] = false,
        [(RowListing.FailedOnly, FindingState.Info)] = false,
        [(RowListing.FailedOnly, FindingState.Accepted)] = false,
        [(RowListing.FailedOnly, FindingState.Warn)] = false,

        [(RowListing.FailedAndPartial, FindingState.Pass)] = false,
        [(RowListing.FailedAndPartial, FindingState.Fail)] = true,
        [(RowListing.FailedAndPartial, FindingState.Error)] = false,
        [(RowListing.FailedAndPartial, FindingState.Skipped)] = false,
        [(RowListing.FailedAndPartial, FindingState.Info)] = false,
        [(RowListing.FailedAndPartial, FindingState.Accepted)] = false,
        [(RowListing.FailedAndPartial, FindingState.Warn)] = true,

        [(RowListing.All, FindingState.Pass)] = true,
        [(RowListing.All, FindingState.Fail)] = true,
        [(RowListing.All, FindingState.Error)] = true,
        [(RowListing.All, FindingState.Skipped)] = true,
        [(RowListing.All, FindingState.Info)] = true,
        [(RowListing.All, FindingState.Accepted)] = true,
        [(RowListing.All, FindingState.Warn)] = true,
    };

    [Fact]
    public void Lists_MatchesTheRuledTable_ForEveryListingAndEveryState()
    {
        // Enumerated from the ENUMS, not from the dictionary: a state or listing added later with no
        // ruling in Expected fails here instead of being silently listed or hidden.
        var mismatches = new List<string>();
        foreach (var listing in Enum.GetValues<RowListing>())
            foreach (var state in Enum.GetValues<FindingState>())
            {
                Assert.True(Expected.ContainsKey((listing, state)), $"no ruling for ({listing}, {state})");
                var got = ReportRowListing.Lists(listing, state);
                if (got != Expected[(listing, state)])
                    mismatches.Add($"({listing}, {state}): expected {Expected[(listing, state)]}, got {got}");
            }
        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));
    }

    [Fact]
    public void Lists_AnUndefinedListing_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReportRowListing.Lists((RowListing)99, FindingState.Fail));
    }

    // The pure resolution table (critic C1): every FullTierState x consultant.
    [Theory]
    [InlineData(FullTierState.NoLicenceUnlocked, false, RowListing.FailedOnly)]
    [InlineData(FullTierState.NoLicenceUnlocked, true,  RowListing.FailedOnly)]
    [InlineData(FullTierState.FreeTier,          false, RowListing.FailedOnly)]
    [InlineData(FullTierState.FreeTier,          true,  RowListing.FailedOnly)]
    [InlineData(FullTierState.DemoLicence,       false, RowListing.FailedOnly)]
    [InlineData(FullTierState.DemoLicence,       true,  RowListing.FailedOnly)]
    [InlineData(FullTierState.Available,         false, RowListing.FailedAndPartial)]
    [InlineData(FullTierState.Available,         true,  RowListing.All)]
    public void Resolve_PureTable(FullTierState state, bool consultant, RowListing expected)
    {
        Assert.Equal(expected, ReportRowListing.Resolve(state, consultant));
    }

    [Fact]
    public void Resolve_PureTable_CoversEveryFullTierState()
    {
        // A FullTierState added later must get both consultant rows in Resolve_PureTable. Reads the
        // theory's own InlineData and the enum, so neither side is a pinned count.
        var rows = typeof(ReportRowListingTests).GetMethod(nameof(Resolve_PureTable))!
            .GetCustomAttributes(typeof(InlineDataAttribute), false).Cast<InlineDataAttribute>()
            .Select(a => a.GetData(null!).Single())
            .Select(d => ((FullTierState)d[0], (bool)d[1]))
            .ToHashSet();
        foreach (var state in Enum.GetValues<FullTierState>())
            foreach (var consultant in new[] { false, true })
                Assert.Contains((state, consultant), rows);
    }

    [Fact]
    public void Resolve_NoAccessor_IsFailedOnly() =>
        Assert.Equal(RowListing.FailedOnly, ReportRowListing.Resolve((IBundleAccessor?)null));

    [Fact]
    public void Resolve_LockedBundle_IsFailedOnly() =>
        Assert.Equal(RowListing.FailedOnly, ReportRowListing.Resolve(new FakeBundleAccessor().SetLocked()));

    [Fact]
    public void Resolve_FreeTier_IsFailedOnly() =>
        Assert.Equal(RowListing.FailedOnly, ReportRowListing.Resolve(new FakeBundleAccessor { Tier = Tier.Free }));

    [Fact]
    public void Resolve_FullTierDemoMint_IsFailedOnly()
    {
        var demo = new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), DemoExpiryUtc: DateTime.UtcNow.AddDays(7)),
        };
        Assert.Equal(FullTierState.DemoLicence, FullTierGate.Evaluate(demo));
        Assert.Equal(RowListing.FailedOnly, ReportRowListing.Resolve(demo));
    }

    // A customer Full licence WITHOUT the signed Consultant claim lists failed and partial on EVERY build,
    // the private one included (lane consultant-tier swapped the interim PerfReport seam to ConsultantTierGate).
    [Fact]
    public void Resolve_CustomerFullLicence_WithoutTheClaim_IsFailedAndPartial_OnEveryBuild()
    {
        var full = new FakeBundleAccessor { Tier = Tier.Full };
        Assert.Equal(FullTierState.Available, FullTierGate.Evaluate(full));
        Assert.False(ReportRowListing.IsConsultant(full));
        Assert.Equal(RowListing.FailedAndPartial, ReportRowListing.Resolve(full));
    }

    // With the claim the listing follows the build: All only where SQLT_CONSULTANT is compiled in (the
    // full+private profile). The const is inlined from the product assembly the test project compiled
    // against; the private arm is exercised by the hand-run full+private leg and the landing's record row.
    [Fact]
    public void Resolve_ConsultantLicence_FollowsTheBuild()
    {
        var consultant = new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), ConsultantClaim: true),
        };
        Assert.Equal(BuildModules.Consultant, ReportRowListing.IsConsultant(consultant));
        Assert.Equal(BuildModules.Consultant ? RowListing.All : RowListing.FailedAndPartial,
                     ReportRowListing.Resolve(consultant));
    }

    [Fact]
    public void IsConsultant_IsFalse_WithoutACustomerLicence()
    {
        Assert.False(ReportRowListing.IsConsultant(null));
        Assert.False(ReportRowListing.IsConsultant(new FakeBundleAccessor { Tier = Tier.Free }));
        Assert.False(ReportRowListing.IsConsultant(new FakeBundleAccessor().SetLocked()));
    }

    private static FindingRow Row(FindingState s, string name) => new() { State = s, Name = name };

    // 3 Pass, 2 Fail, 2 Error, 1 Accepted, 1 Skipped, 1 Info, 1 Warn = 11 rows.
    private static List<FindingRow> Fixture() => new()
    {
        Row(FindingState.Pass, "p1"), Row(FindingState.Fail, "f1"), Row(FindingState.Pass, "p2"),
        Row(FindingState.Error, "e1"), Row(FindingState.Accepted, "a1"), Row(FindingState.Skipped, "s1"),
        Row(FindingState.Info, "i1"), Row(FindingState.Warn, "w1"), Row(FindingState.Fail, "f2"),
        Row(FindingState.Error, "e2"), Row(FindingState.Pass, "p3"),
    };

    [Fact]
    public void Apply_KeepsOnlyListedRows_InTheirIncomingOrder()
    {
        Assert.Equal(new[] { "f1", "f2" },
            ReportRowListing.Apply(Fixture(), RowListing.FailedOnly).Select(r => r.Name));
        Assert.Equal(new[] { "f1", "w1", "f2" },
            ReportRowListing.Apply(Fixture(), RowListing.FailedAndPartial).Select(r => r.Name));
        Assert.Equal(Fixture().Select(r => r.Name),
            ReportRowListing.Apply(Fixture(), RowListing.All).Select(r => r.Name));
    }

    [Fact]
    public void NotListedNote_FailedOnly_NamesEveryHiddenKindWithItsCount()
    {
        Assert.Equal(
            "This report lists failed checks only. Not listed: 3 passed, 2 errors, 1 accepted, 1 skipped, 1 info, 1 partial.",
            ReportRowListing.NotListedNote(Fixture(), RowListing.FailedOnly));
    }

    [Fact]
    public void NotListedNote_FailedAndPartial_NamesEveryHiddenKindWithItsCount()
    {
        Assert.Equal(
            "This report lists failed and partial checks only. Not listed: 3 passed, 2 errors, 1 accepted, 1 skipped, 1 info.",
            ReportRowListing.NotListedNote(Fixture(), RowListing.FailedAndPartial));
    }

    [Fact]
    public void NotListedNote_SingularError_AndZeroKindsOmitted()
    {
        var rows = new List<FindingRow> { Row(FindingState.Fail, "f"), Row(FindingState.Error, "e"), Row(FindingState.Pass, "p") };
        Assert.Equal("This report lists failed checks only. Not listed: 1 passed, 1 error.",
            ReportRowListing.NotListedNote(rows, RowListing.FailedOnly));
    }

    [Fact]
    public void NotListedNote_IsEmpty_WhenNothingIsHidden()
    {
        Assert.Equal("", ReportRowListing.NotListedNote(Fixture(), RowListing.All));
        Assert.Equal("", ReportRowListing.NotListedNote(new[] { Row(FindingState.Fail, "f") }, RowListing.FailedOnly));
        Assert.Equal("", ReportRowListing.NotListedNote(Array.Empty<FindingRow>(), RowListing.FailedOnly));
    }

    [Fact]
    public void ListedPlusHidden_PartitionsEveryRow_ForEveryListing()
    {
        foreach (var listing in Enum.GetValues<RowListing>())
        {
            var listed = ReportRowListing.Apply(Fixture(), listing).Count;
            var hidden = Fixture().Count(r => !ReportRowListing.Lists(listing, r.State));
            Assert.Equal(Fixture().Count, listed + hidden);
        }
    }

    [Fact]
    public void NothingListedLine_NamesTheListedKinds()
    {
        Assert.Equal("No failed checks to list.", ReportRowListing.NothingListedLine(RowListing.FailedOnly));
        Assert.Equal("No failed or partial checks to list.", ReportRowListing.NothingListedLine(RowListing.FailedAndPartial));
    }
}
