/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// Adrian 2026-12-03 ("Code gate"): a community build never uploads to the SQLDBA drop, even though the free bundle it
/// ships carries the community upload token. <see cref="BundleAccessor.UploadConfig"/> is the one reader of that token.
/// </summary>
public sealed class CommunityBuildHasNoUploadTokenTests
{
    private const string Sig = "FAKEsigA7up0000";
    private const string Token = "sv=2024-11-04&si=sqlt-community-test&sr=c&sp=c&sig=" + Sig;

    private static BundleAccessor WithToken(bool? community)
    {
        var a = new BundleAccessor { CommunityBuildForTests = community };
        a.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = new ManifestFeatures { Upload = new ManifestUpload { SasToken = Token } } }, Tier.Free));
        return a;
    }

    [Fact]
    public void Community_build_reads_no_upload_token_from_a_bundle_that_has_one() =>
        Assert.Null(WithToken(community: true).UploadConfig);

    [Fact]
    public void Full_build_reads_the_same_bundle_token_as_before()
    {
        var cfg = WithToken(community: false).UploadConfig;
        Assert.NotNull(cfg);
        Assert.Equal(Token, cfg!.Token);
    }

    [Fact]
    public void This_binary_follows_its_own_profile()
    {
        var cfg = WithToken(community: null).UploadConfig;
        if (SQLTriage.Data.BuildModules.Community) Assert.Null(cfg); else Assert.NotNull(cfg);
    }
}
