/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// Every state of <see cref="ConsultantTierGate"/> (lane consultant-tier, C-1), reached through the
/// decision core <c>Decide(compiledIn, bundle)</c> so each state is reachable on community AND full
/// (lane-check builds only those two). The REAL accessor (<see cref="BundleAccessor"/> over a
/// <see cref="VerifiedBundle"/>) is driven wherever the claim matters, so the accessor's mapping of
/// <c>features.consultant</c> to <see cref="BundleFeatures.ConsultantClaim"/> is exercised too.
/// "Evaluate reaches Available under the real const" is the Private/ twin
/// (Tests/SQLTriage.Tests/Private/ConsultantTierPrivateBuildTests.cs), run on the full+private leg.
/// </summary>
public sealed class ConsultantTierGateTests
{
    private static readonly bool CompiledIn = BuildModules.Consultant;

    private static BundleManifest Manifest(bool? consultant, string? demoExpiryUtc = null, string tier = "Full")
    {
        var m = tier == "Full" ? BundleFixtureFactory.MakeFullManifest() : BundleFixtureFactory.MakeFreeManifest();
        return new BundleManifest
        {
            BundleVersion = m.BundleVersion,
            BuildNumber = m.BuildNumber,
            CreatedUtc = m.CreatedUtc,
            ClientName = m.ClientName,
            Tier = m.Tier,
            Features = new ManifestFeatures
            {
                RagEnabled = m.Features.RagEnabled,
                SpBlitzImport = m.Features.SpBlitzImport,
                FullCorpus = m.Features.FullCorpus,
                CheckIds = new List<int>(m.Features.CheckIds),
                DemoExpiryUtc = demoExpiryUtc,
                Consultant = consultant,
            },
            Files = m.Files,
            Corpus = m.Corpus,
        };
    }

    private static BundleAccessor Over(BundleManifest m, Tier tier)
    {
        var acc = new BundleAccessor();
        acc.Replace(VerifiedBundle.ForTests(m, tier));
        return acc;
    }

    [Fact]
    public void Full_bundle_with_the_signed_claim_is_Available_when_compiled_in()
    {
        var acc = Over(Manifest(consultant: true), Tier.Full);
        Assert.True(acc.Features.ConsultantClaim);
        Assert.Equal(ConsultantTierState.Available, ConsultantTierGate.Decide(true, acc));
    }

    [Fact]
    public void Not_compiled_in_is_NotThisBuild_whatever_the_bundle_says()
    {
        // m1: a gate that ignores compiledIn turns this red.
        Assert.Equal(ConsultantTierState.NotThisBuild, ConsultantTierGate.Decide(false, Over(Manifest(true), Tier.Full)));
        Assert.Equal(ConsultantTierState.NotThisBuild, ConsultantTierGate.Decide(false, Over(Manifest(null), Tier.Full)));
        Assert.Equal(ConsultantTierState.NotThisBuild, ConsultantTierGate.Decide(false, null));
    }

    [Fact]
    public void Full_bundle_without_the_claim_is_ClaimAbsent()
    {
        // m2: a gate that ignores the claim turns this red.
        Assert.Equal(ConsultantTierState.ClaimAbsent, ConsultantTierGate.Decide(true, Over(Manifest(null), Tier.Full)));
        // An explicit false is not a grant either (the signer never writes it, but fail closed if one appears).
        Assert.Equal(ConsultantTierState.ClaimAbsent, ConsultantTierGate.Decide(true, Over(Manifest(false), Tier.Full)));
    }

    [Fact]
    public void Demo_with_the_claim_is_DemoLicence()
    {
        // m3: a gate that skips the demo check turns this red. D4: Consultant and Demo are exclusive.
        var acc = Over(Manifest(true, demoExpiryUtc: DateTime.UtcNow.AddDays(7).ToString("o")), Tier.Full);
        Assert.True(acc.IsDemo);
        Assert.True(acc.Features.ConsultantClaim);
        Assert.Equal(ConsultantTierState.DemoLicence, ConsultantTierGate.Decide(true, acc));
    }

    [Fact]
    public void No_bundle_is_NoLicenceUnlocked()
    {
        Assert.Equal(ConsultantTierState.NoLicenceUnlocked, ConsultantTierGate.Decide(true, null));
        Assert.Equal(ConsultantTierState.NoLicenceUnlocked, ConsultantTierGate.Decide(true, new BundleAccessor()));
        Assert.False(new BundleAccessor().Features.ConsultantClaim);   // the no-manifest branch fails closed
    }

    [Fact]
    public void Free_tier_bundle_carrying_the_claim_is_FreeTier()
    {
        // C-16: the free key is derivable from public source, so a Free bundle can carry any JSON. The tier
        // the verify path assigns (from the envelope kind byte) decides, not the claim.
        var acc = Over(Manifest(true, tier: "Free"), Tier.Free);
        Assert.Equal(ConsultantTierState.FreeTier, ConsultantTierGate.Decide(true, acc));
        Assert.False(ConsultantTierGate.IsAvailable(acc));
    }

    [Fact]
    public void Evaluate_follows_the_compiled_const_and_IsAvailable_follows_Evaluate()
    {
        var acc = Over(Manifest(true), Tier.Full);
        Assert.Equal(ConsultantTierGate.Decide(BuildModules.Consultant, acc), ConsultantTierGate.Evaluate(acc));
        Assert.Equal(ConsultantTierGate.Evaluate(acc) == ConsultantTierState.Available, ConsultantTierGate.IsAvailable(acc));
        // Community and plain full builds: dark, whatever the bundle says (I3). The test project does not import
        // buildprofile.targets, so the product const is read at run time (a static copy avoids CS0162).
        if (!CompiledIn)
        {
            Assert.Equal(ConsultantTierState.NotThisBuild, ConsultantTierGate.Evaluate(acc));
            Assert.False(ConsultantTierGate.IsAvailable(acc));
        }
    }

    [Fact]
    public void Absent_claim_in_the_wire_json_maps_to_false_and_present_true_maps_to_true()
    {
        var absent = System.Text.Json.JsonSerializer.Deserialize<ManifestFeatures>("{\"fullCorpus\":true}")!;
        var present = System.Text.Json.JsonSerializer.Deserialize<ManifestFeatures>("{\"fullCorpus\":true,\"consultant\":true}")!;
        Assert.Null(absent.Consultant);
        Assert.True(present.Consultant);
    }
}
