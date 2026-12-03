/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// The per-customer watermark derivations (lane licence-watermark-per-customer, ruling H2) are compiled into a build exactly
// when the Premium module is: buildprofile.targets' premium group Compile-Removes Data\Services\Licensing\Canary\Premium\**
// and .handoff/.publicignore denies the folder. Same reading as CommunitySurfaceCensusTests.Premium_engine_absent_from_community:
// reflection over the LOADED product assembly on both legs, the leg read off the product's BuildModules.Premium constant,
// never skipped. On community the facade's members must be no-ops (no decoy excluded, no marker written).

using System.Reflection;
using SQLTriage.Data.Services.Licensing.Canary;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class CanaryProfileGatingTests
{
    private const string PremiumNs = "SQLTriage.Data.Services.Licensing.Canary.Premium";
    private static readonly string[] Named = { PremiumNs + ".DecoyIdDerivation", PremiumNs + ".LicenceMarkerCodec" };

    private readonly ITestOutputHelper _out;
    public CanaryProfileGatingTests(ITestOutputHelper output) => _out = output;

    private static bool PremiumLeg()
    {
        var field = typeof(SQLTriage.Data.BuildModules).GetField("Premium", BindingFlags.Public | BindingFlags.Static);
        Assert.True(field is { IsLiteral: true } && field.GetRawConstantValue() is bool,
            "BuildModules.Premium must be a literal bool on the loaded product assembly");
        return (bool)field!.GetRawConstantValue()!;
    }

    [Fact]
    public void Watermark_derivations_are_absent_from_community_and_present_in_full()
    {
        var premium = PremiumLeg();
        var product = typeof(SQLTriage.Data.BuildModules).Assembly;
        Type[] all;
        try { all = product.GetTypes(); }
        catch (ReflectionTypeLoadException e) { all = e.Types.Where(t => t is not null).ToArray()!; }
        var inNs = all.Where(t => t.Namespace == PremiumNs).Select(t => t.FullName!).ToList();
        var present = Named.Where(n => product.GetType(n) is not null).ToList();
        _out.WriteLine($"Premium={premium}; {PremiumNs} types={inNs.Count}; named present={present.Count}/{Named.Length}");
        if (premium)
            Assert.Equal(Named, present);
        else
        {
            Assert.Empty(inNs);
            Assert.Empty(present);
        }
    }

    [Fact]
    public void The_community_facade_excludes_nothing_and_marks_nothing()
    {
        if (PremiumLeg()) return;   // the full leg's behaviour is pinned by the Gated classes (DecoyIdTwinVectorsTests, LicenceMarkerCodecTests)
        const string id = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
        Assert.Empty(CorpusDecoyFilter.DecoyCorpusKeys(id));
        using (LicenceMarker.UseLicenseIdForTests(id))
        {
            Assert.Null(LicenceMarker.CurrentToken());
            Assert.Null(LicenceMarker.ZipComment());
            Assert.Equal(string.Empty, LicenceMarker.HtmlMetaTag());
            Assert.Equal("k", LicenceMarker.AppendToKeywords("k"));
            Assert.False(LicenceMarker.TryDecode("R1-EY18CNDY5N070PDZ79YRG16PH4C", out _));
        }
    }
}
