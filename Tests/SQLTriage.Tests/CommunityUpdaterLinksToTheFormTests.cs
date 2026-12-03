/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (I1, lane bundle-community-public-download A6, twin 1): <b>the Community build's updater downloads
/// nothing.</b> The only way to the Community build is the sqldba.org form, and the public GitHub releases carry no
/// binary any more, so a newer release is shown with the form's page (<c>AutoUpdateService.CommunityGetItUrl</c>) and
/// no download URL, and <c>DownloadUpdateAsync</c> refuses before any request. A check that fails (GitHub unreachable)
/// is reported exactly as in the Full build. One fact per shape row of brief section 8, twin 1; the Full-build rows
/// beside them are the control that the same release JSON reaches the same branch today. The build is chosen by the
/// <c>AutoUpdateService.CommunityBuildForTests</c> seam, so every row runs on both test axes.
/// </summary>
public sealed class CommunityUpdaterLinksToTheFormTests
{
    private const string Newer = "v999.0.0-build999999";

    private static string Release(bool withAssets) => withAssets
        ? "{\"tag_name\":\"" + Newer + "\",\"body\":\"notes\",\"assets\":["
          + "{\"name\":\"SQLTriage-" + Newer + "-community-win-x64.zip\",\"browser_download_url\":\"https://example.invalid/a.zip\"},"
          + "{\"name\":\"SQLTriage-" + Newer + "-community-win-x64.zip.sig\",\"browser_download_url\":\"https://example.invalid/a.zip.sig\"}]}"
        : "{\"tag_name\":\"" + Newer + "\",\"body\":\"notes\",\"assets\":[]}";

    private static AutoUpdateService Make(bool community, Func<string, Task<string>> release) =>
        new(NullLogger<AutoUpdateService>.Instance)
        {
            CommunityBuildForTests = community,
            ReleaseJsonForTests = release,
        };

    [Theory]
    [InlineData(false)]   // the latest release has no zip (what publish-public leaves after A6)
    [InlineData(true)]    // a release that still carries a zip and its signature: the Community build downloads nothing either way
    public async Task Community_shows_the_form_link_and_no_download_for_a_newer_release(bool withAssets)
    {
        var svc = Make(community: true, _ => Task.FromResult(Release(withAssets)));
        var (available, info) = await svc.CheckForUpdatesAsync();

        Assert.True(available);
        Assert.NotNull(info);
        Assert.Equal(AutoUpdateService.CommunityGetItUrl, info!.GetFromPageUrl);
        Assert.Equal("", info.DownloadUrl);
        Assert.Equal("", info.SignatureUrl);
        Assert.Equal(UpdateCheckState.UpdateAvailable, svc.LastCheckState);
    }

    [Fact]
    public async Task Full_build_keeps_the_release_download_as_today()
    {
        var svc = Make(community: false, _ => Task.FromResult(Release(withAssets: true)));
        var (available, info) = await svc.CheckForUpdatesAsync();

        Assert.True(available);
        Assert.Equal("https://example.invalid/a.zip", info!.DownloadUrl);
        Assert.Equal("https://example.invalid/a.zip.sig", info.SignatureUrl);
        Assert.Equal("", info.GetFromPageUrl);
    }

    [Fact]
    public async Task Community_download_is_refused_before_any_request()
    {
        var svc = Make(community: true, _ => throw new InvalidOperationException("no release read is expected"));
        var staged = await svc.DownloadUpdateAsync("https://example.invalid/a.zip", "https://example.invalid/a.zip.sig");

        Assert.False(staged);
        Assert.False(svc.HasStagedUpdate);
        Assert.Equal(AutoUpdateService.CommunityGetItText + " " + AutoUpdateService.CommunityGetItUrl, svc.LastCheckError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GitHub_unreachable_is_reported_as_today_in_both_builds(bool community)
    {
        var svc = Make(community, _ => throw new HttpRequestException("No such host is known."));
        var (available, info) = await svc.CheckForUpdatesAsync();

        Assert.False(available);
        Assert.Null(info);
        Assert.Equal(UpdateCheckState.Failed, svc.LastCheckState);
        Assert.False(string.IsNullOrEmpty(svc.LastCheckError));
        Assert.DoesNotContain("sqldba.org", svc.LastCheckError!, StringComparison.Ordinal);
    }
}
