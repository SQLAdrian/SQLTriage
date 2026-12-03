/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>Shared bundle fixtures for the edition tests: real BundleAccessor, real FullTierGate.</summary>
internal static class EditionBundles
{
    public const string Pricing = "Config/sql-licensing-pricing.json";
    public const string Benchmark = "Config/health-benchmark.json";
    public const string AlertText = "Config/alert-resolutions.json";
    public const string Model = "Config/consolidation-model.json";
    public const string FreeFile = "Config/control_mappings.json";

    public static BundleManifest Manifest(string tier, bool demo = false, bool withPaidFiles = true, int? seats = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FreeFile] = "{\"free\":true}",
        };
        if (withPaidFiles)
        {
            files[Pricing] = "{\"pricing\":1}";
            files[Benchmark] = "{\"benchmark\":1}";
            files[AlertText] = "{\"alerts\":1}";
            files[Model] = "{\"model\":1}";
        }
        return new BundleManifest
        {
            BundleVersion = 1,
            BuildNumber = 1,
            CreatedUtc = "2026-05-23T00:00:00Z",
            ClientName = "TEST_CLIENT_NEVER_PROD",
            Tier = tier,
            Features = new ManifestFeatures
            {
                FullCorpus = tier == "Full",
                CheckIds = new List<int>(),
                DemoExpiryUtc = demo ? "2099-01-01T00:00:00Z" : null,
                InstanceSeats = seats,
            },
            Files = files,
        };
    }

    public static BundleAccessor Free(bool withPaidFiles = true)
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Free", withPaidFiles: withPaidFiles), Tier.Free));
        return a;
    }

    public static BundleAccessor Demo(bool withPaidFiles = true)
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Full", demo: true, withPaidFiles: withPaidFiles), Tier.Full));
        return a;
    }

    public static BundleAccessor Full(bool withPaidFiles = true)
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(Manifest("Full", withPaidFiles: withPaidFiles), Tier.Full));
        return a;
    }
}

/// <summary>
/// INV-U5a-1: <see cref="ContentEntitlements.Allows"/> is THE table. Available allows every kind; a
/// demo allows exactly Costing and PeerBenchmark; Free and no licence allow none.
/// </summary>
public sealed class ContentEntitlementsTests
{
    public static IEnumerable<object[]> Cells() =>
        from FullTierState s in Enum.GetValues(typeof(FullTierState))
        from ContentKind k in Enum.GetValues(typeof(ContentKind))
        select new object[] { s, k };

    [Theory]
    [MemberData(nameof(Cells))]
    public void Allows_table(FullTierState state, ContentKind kind)
    {
        bool expected = state switch
        {
            FullTierState.Available => true,
            FullTierState.DemoLicence => kind is ContentKind.Costing or ContentKind.PeerBenchmark,
            _ => false,
        };
        Assert.Equal(expected, ContentEntitlements.Allows(state, kind));
    }

    [Fact]
    public void The_table_has_four_states_and_four_kinds()
    {
        // The theory above enumerates the enums; this pins that it is not vacuous.
        Assert.Equal(16, Cells().Count());
    }

    [Fact]
    public void Full_without_file_is_not_entitled()
    {
        var e = new ContentEntitlements(EditionBundles.Full(withPaidFiles: false));
        Assert.Equal(FullTierState.Available, e.State);
        Assert.False(e.Has(ContentKind.Costing));
        Assert.False(e.Has(ContentKind.PeerBenchmark));
        Assert.True(e.Has(ContentKind.FixSteps));   // tier-only kind
    }

    [Fact]
    public void Full_without_the_model_file_has_no_consolidation_model()
    {
        // V-09: the capacity model is file-backed like costing and benchmarks.
        var m = EditionBundles.Manifest("Full");
        m.Files.Remove(EditionBundles.Model);
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(m, Tier.Full));
        var e = new ContentEntitlements(a);
        Assert.False(e.Has(ContentKind.ConsolidationModel));
        Assert.True(e.Has(ContentKind.Costing));   // the other file-backed kinds are unaffected
        Assert.Equal(EditionBundles.Model, EditionContent.FileFor(ContentKind.ConsolidationModel));
    }

    [Fact]
    public void Full_with_files_has_every_kind()
    {
        var e = new ContentEntitlements(EditionBundles.Full());
        foreach (ContentKind k in Enum.GetValues(typeof(ContentKind)))
            Assert.True(e.Has(k), k.ToString());
    }

    [Fact]
    public void Demo_has_costing_and_benchmarks_only()
    {
        var e = new ContentEntitlements(EditionBundles.Demo());
        Assert.Equal(FullTierState.DemoLicence, e.State);
        Assert.True(e.Has(ContentKind.Costing));
        Assert.True(e.Has(ContentKind.PeerBenchmark));
        Assert.False(e.Has(ContentKind.FixSteps));
        Assert.False(e.Has(ContentKind.ConsolidationModel));
    }

    [Fact]
    public void Free_has_nothing_paid_even_when_the_bundle_carries_the_files()
    {
        var e = new ContentEntitlements(EditionBundles.Free());
        Assert.Equal(FullTierState.FreeTier, e.State);
        foreach (ContentKind k in Enum.GetValues(typeof(ContentKind)))
            Assert.False(e.Has(k), k.ToString());
    }

    [Fact]
    public void Changed_is_raised_on_a_bundle_change()
    {
        var bundle = EditionBundles.Free();
        var e = new ContentEntitlements(bundle);
        int raised = 0;
        e.Changed += (_, _) => raised++;
        bundle.Replace(VerifiedBundle.ForTests(EditionBundles.Manifest("Full"), Tier.Full));
        Assert.Equal(1, raised);
        Assert.True(e.Has(ContentKind.FixSteps));
    }
}

/// <summary>
/// E1 (FC-11): the ONE paid-config list parses strictly, and the list embedded in the built
/// assembly has its four entries (a liveness floor read from the product, not from the source).
/// </summary>
public sealed class PaidConfigListParseTests
{
    private static IReadOnlyDictionary<string, ContentKind> Parse(string text) =>
        PaidConfigList.Parse(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Blank_and_comment_lines_are_ignored()
    {
        var d = Parse("# header\r\n\r\nsql-licensing-pricing.json Costing\r\n   \r\n# x\r\nhealth-benchmark.json PeerBenchmark\r\n");
        Assert.Equal(2, d.Count);
        Assert.Equal(ContentKind.Costing, d["Config/sql-licensing-pricing.json"]);
        Assert.Equal(ContentKind.PeerBenchmark, d["config/HEALTH-BENCHMARK.json"]);   // OrdinalIgnoreCase
    }

    [Fact]
    public void Unknown_kind_throws() =>
        Assert.Throws<FormatException>(() => Parse("a.json NotAKind\r\n"));

    [Fact]
    public void Numeric_kind_throws() =>
        Assert.Throws<FormatException>(() => Parse("a.json 1\r\n"));

    [Fact]
    public void Comma_joined_kind_throws() =>
        // Enum.TryParse ORs "Costing,PeerBenchmark" into the value of ConsolidationModel.
        Assert.Throws<FormatException>(() => Parse("a.json Costing,PeerBenchmark\r\n"));

    [Fact]
    public void Duplicate_name_throws() =>
        Assert.Throws<FormatException>(() => Parse("a.json Costing\r\nA.JSON FixSteps\r\n"));

    [Fact]
    public void Malformed_line_throws() =>
        Assert.Throws<FormatException>(() => Parse("a.json Costing extra\r\n"));

    [Fact]
    public void Empty_list_throws() =>
        Assert.Throws<FormatException>(() => Parse("# only a comment\r\n\r\n"));

    [Fact]
    public void Embedded_list_has_four_entries()
    {
        var map = EditionContent.PaidConfigPaths;
        Assert.Equal(4, map.Count);
        Assert.Equal(ContentKind.Costing, map["Config/sql-licensing-pricing.json"]);
        Assert.Equal(ContentKind.PeerBenchmark, map["Config/health-benchmark.json"]);
        Assert.Equal(ContentKind.FixSteps, map["Config/alert-resolutions.json"]);
        Assert.Equal(ContentKind.ConsolidationModel, map["Config/consolidation-model.json"]);
        Assert.NotNull(typeof(EditionContent).Assembly.GetManifestResourceStream(EditionContent.ResourceName));
    }

    [Fact]
    public void KindForPath_accepts_backslashes_and_rejects_free_files()
    {
        Assert.Equal(ContentKind.Costing, EditionContent.KindForPath(@"Config\sql-licensing-pricing.json"));
        Assert.Null(EditionContent.KindForPath("Config/control_mappings.json"));
    }
}

/// <summary>
/// INV-U5a-2a: <see cref="BundleAccessor.GetText"/> is the chokepoint for paid config text.
/// </summary>
public sealed class EditionContentGateTests
{
    [Fact]
    public void GetText_withholds_paid_files_below_Available()
    {
        var free = EditionBundles.Free();
        Assert.Null(free.GetText(EditionBundles.Pricing));
        Assert.Null(free.GetText(EditionBundles.Benchmark));
        Assert.Null(free.GetText(EditionBundles.AlertText));
        Assert.NotNull(free.GetText(EditionBundles.FreeFile));

        var demo = EditionBundles.Demo();
        Assert.Null(demo.GetText(EditionBundles.AlertText));
        Assert.NotNull(demo.GetText(EditionBundles.Pricing));
        Assert.NotNull(demo.GetText(EditionBundles.Benchmark));
        Assert.NotNull(demo.GetText(EditionBundles.FreeFile));

        var full = EditionBundles.Full();
        Assert.NotNull(full.GetText(EditionBundles.Pricing));
        Assert.NotNull(full.GetText(EditionBundles.Benchmark));
        Assert.NotNull(full.GetText(EditionBundles.AlertText));
        Assert.NotNull(full.GetText(EditionBundles.FreeFile));
    }

    [Fact]
    public void GetBytes_goes_through_the_same_gate()
    {
        Assert.Null(EditionBundles.Free().GetBytes(EditionBundles.Pricing));
        Assert.NotNull(EditionBundles.Full().GetBytes(EditionBundles.Pricing));
    }

    [Fact]
    public void No_bundle_withholds_and_does_not_throw()
    {
        var none = new BundleAccessor();
        Assert.Null(none.GetText(EditionBundles.Pricing));
    }

#if DEBUG
    [Fact]
    public void Gate_runs_before_the_debug_loose_fallback()
    {
        // The repo carries a loose Config/sql-licensing-pricing.json; a Debug build would prefer it.
        Assert.Null(EditionBundles.Free().GetText(EditionBundles.Pricing));
    }
#endif
}
