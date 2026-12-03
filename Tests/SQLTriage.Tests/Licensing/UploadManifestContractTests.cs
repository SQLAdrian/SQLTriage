/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using System.Text.Json;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// The additive manifest contract for the default upload drop's token (lane service-first-U6): the corpus mint writes
/// <c>features.upload.sasToken</c> (corpus BundleManifest.BundleUpload), and the app reads it through
/// <see cref="IBundleAccessor.UploadConfig"/>. Additive like the seat fields (SeatManifestContractTests): absent is
/// the legacy shape and reads as null, and the manifest's default options ignore unknown fields. Tokens are synthetic.
/// </summary>
public sealed class UploadManifestContractTests
{
    private const string Token = "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=c&sig=FAKEsigU6x0000";

    private static ManifestFeatures Parse(string json) => JsonSerializer.Deserialize<ManifestFeatures>(json)!;

    [Fact]
    public void UploadBlock_Parses()
    {
        var f = Parse("{\"upload\":{\"sasToken\":\"" + Token + "\"}}");
        Assert.NotNull(f.Upload);
        Assert.Equal(Token, f.Upload!.SasToken);
    }

    [Fact]
    public void AbsentUploadBlock_ParsesAsNull_AndTheAccessorReadsNull()
    {
        var f = Parse("""{"ragEnabled":true,"fullCorpus":true}""");
        Assert.Null(f.Upload);

        var accessor = new BundleAccessor();
        accessor.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = f }, Tier.Full));
        Assert.Null(accessor.UploadConfig);
    }

    [Fact]
    public void UnknownFieldsInsideTheBlock_AreIgnored()
    {
        var f = Parse("{\"upload\":{\"sasToken\":\"" + Token + "\",\"account\":\"evil\",\"container\":\"evil\"}}");
        Assert.Equal(Token, f.Upload!.SasToken);
    }

    [Fact]
    public void TheAccessorReadsTheTokenVerbatim_AndAnEmptyBlockAsNull()
    {
        var accessor = new BundleAccessor { CommunityBuildForTests = false };
        accessor.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = Parse("{\"upload\":{\"sasToken\":\" " + Token + " \"}}") }, Tier.Full));
        Assert.NotNull(accessor.UploadConfig);
        Assert.True(accessor.UploadConfig!.HasToken);
        Assert.Equal(Token, accessor.UploadConfig.Token);
        Assert.Equal("sqlt-paid-test", accessor.UploadConfig.PolicyName);

        accessor.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = Parse("""{"upload":{"sasToken":""}}""") }, Tier.Full));
        Assert.Null(accessor.UploadConfig);

        // The test double mirrors it.
        var fake = new FakeBundleAccessor();
        fake.Replace(new BundleManifest { Features = Parse("{\"upload\":{\"sasToken\":\"" + Token + "\"}}") }, Tier.Full);
        Assert.Equal(Token, fake.UploadConfig!.Token);
    }
}
