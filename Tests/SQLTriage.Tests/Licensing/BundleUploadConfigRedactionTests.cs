/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// The two types that carry the default drop's token (lane service-first-U6) never print it: anything that
/// interpolates them into a log line, an exception or a page sees presence and the policy name only. Both are classes
/// with a redacting ToString, not records, because a record's generated ToString prints every member.
/// </summary>
public sealed class BundleUploadConfigRedactionTests
{
    private const string Sig = "FAKEsigU6x0000";
    private const string Token = "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=c&sig=" + Sig;

    [Fact]
    public void BundleUploadConfig_ToString_NeverHoldsTheToken()
    {
        var text = new BundleUploadConfig(Token).ToString();
        Assert.DoesNotContain(Token, text);
        Assert.DoesNotContain(Token[..8], text);
        Assert.DoesNotContain(Sig[..8], text);
        Assert.Contains("(present)", text);
        Assert.Contains("sqlt-paid-test", text);
        Assert.Contains("(none)", new BundleUploadConfig(null).ToString());
    }

    [Fact]
    public void ManifestUpload_ToString_NeverHoldsTheToken()
    {
        var text = new ManifestUpload { SasToken = Token }.ToString();
        Assert.DoesNotContain(Token[..8], text);
        Assert.DoesNotContain(Sig[..8], text);
        Assert.Contains("present", text);
        Assert.Contains("absent", new ManifestUpload().ToString());
    }

    [Fact]
    public void TheFeaturesRecord_NeverHoldsTheToken()
    {
        // The token is kept OFF BundleFeatures (a positional record that prints every member).
        var accessor = new BundleAccessor { CommunityBuildForTests = false };
        accessor.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = new ManifestFeatures { Upload = new ManifestUpload { SasToken = Token } } }, Tier.Full));
        Assert.DoesNotContain(Sig[..8], accessor.Features.ToString());
        Assert.NotNull(accessor.UploadConfig);
    }
}
