/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANTS (lane service-first-U6): the SQLDBA.ORG default drop takes ONLY its token from the bundle, at the
/// moment of use; account, container and prefix are code (SqldbaDefaultUpload). Absence is visible, never a fallback.
/// Tiers never share a container. Every marker-mode upload is ONE Put Blob. The requests asserted here are the ones the
/// real Azure SDK builds, captured by a recording HTTP handler behind the product's transport seam: nothing leaves
/// the box, and every token is synthetic.
/// </summary>
public sealed class SqldbaDefaultUploadTests : IDisposable
{
    private readonly RecordingHandler _http = new();
    private readonly IDisposable _seam;

    public SqldbaDefaultUploadTests() => _seam = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(_http));
    public void Dispose() => _seam.Dispose();

    private static string TempCsv()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "u6-" + Guid.NewGuid().ToString("N") + ".csv");
        System.IO.File.WriteAllText(path, "a,b\n1,2\n");
        return path;
    }

    [Fact]
    public void Container_names_are_the_ruled_ones()
    {
        // Ruled names (Q3-18 a): the same strings are in the Azure setup, the TEST account and the pull script, so a
        // rename in code alone must go red here.
        SqldbaDefaultUpload.PaidContainer.Should().Be("sqlt-paid");
        SqldbaDefaultUpload.CommunityContainer.Should().Be("sqlt-community");
        SqldbaDefaultUpload.Prefix.Should().Be("ready");
        SqldbaDefaultUpload.ProductionAccount.Should().Be("sqldbaorgstorage");
    }

    [Theory]
    [InlineData(FullTierState.Available, "sqlt-paid")]
    [InlineData(FullTierState.FreeTier, "sqlt-community")]
    [InlineData(FullTierState.DemoLicence, "sqlt-community")]
    [InlineData(FullTierState.NoLicenceUnlocked, "sqlt-community")]
    public void ContainerIsKeyedOnTheLicenceState(FullTierState state, string expected)
    {
        SqldbaDefaultUpload.ContainerFor(state).Should().Be(expected);

        // And the service routes there: a demo is Full tier, so keying on Tier == Full would send it to paid.
        var token = expected == "sqlt-paid" ? PaidToken : CommunityToken;
        var svc = MarkerService(Bundle(state, token));
        svc.IsConfigured.Should().BeTrue(svc.UnavailableReason);
        svc.GetDiagnostics()["Container Name"].Should().Be(expected);
    }

    [Fact]
    public void CreateOnlyTokenIsAccepted()
    {
        SqldbaDefaultUpload.TryValidateDropToken(Token("sqlt-paid-test", "c"), "sqlt-paid", out var reason).Should().BeTrue(reason);
        SqldbaDefaultUpload.TryValidateDropToken(Token("sqlt-paid-test", "acw"), "sqlt-paid", out reason).Should().BeTrue(reason);
    }

    [Fact]
    public void PolicyTokenWithNoSpIsAccepted()
    {
        // A policy that holds the permissions makes Azure require sp to be absent: the real W0-10 tokens look like this.
        var token = Token("sqlt-community-test", sp: null);
        token.Should().NotContain("sp=");
        SqldbaDefaultUpload.TryValidateDropToken(token, "sqlt-community", out var reason).Should().BeTrue(reason);
        MarkerService(Bundle(FullTierState.FreeTier, token)).IsConfigured.Should().BeTrue();
    }

    [Theory]
    // Each bad token sits on a valid si for the expected container, so only the named defect differs, and the
    // reason must name THAT defect, never the policy prefix.
    [InlineData("read permission", "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=rcw&sig=FAKEsigU6x0000", "'sp'")]
    [InlineData("list permission", "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=cl&sig=FAKEsigU6x0000", "'sp'")]
    [InlineData("delete permission", "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=cd&sig=FAKEsigU6x0000", "'sp'")]
    [InlineData("no si", "sv=2024-11-04&sr=c&sp=c&sig=FAKEsigU6x0000", "no 'si'")]
    [InlineData("hash", "sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=c&sig=FAKEsigU6x0000#x", "'#'")]
    [InlineData("question mark", "?sv=2024-11-04&si=sqlt-paid-test&sr=c&sp=c&sig=FAKEsigU6x0000", "'?'")]
    [InlineData("whitespace", "sv=2024-11-04&si=sqlt-paid-test&sr=c sp=c&sig=FAKEsigU6x0000", "whitespace")]
    public void RejectsNonDropTokens(string why, string token, string reasonNames)
    {
        SqldbaDefaultUpload.TryValidateDropToken(token, "sqlt-paid", out var reason).Should().BeFalse(why);
        reason.Should().Contain(reasonNames, why).And.NotContain("is not for container", why).And.NotContain(FakeSig);

        var svc = MarkerService(Bundle(FullTierState.Available, token));
        svc.IsConfigured.Should().BeFalse(why);
        svc.UnavailableReason.Should().NotBeNullOrEmpty().And.Contain(reasonNames).And.NotContain(FakeSig);
    }

    [Theory]
    [InlineData(FullTierState.Available, "sqlt-community-drop")]
    [InlineData(FullTierState.FreeTier, "sqlt-paid-drop")]
    [InlineData(FullTierState.FreeTier, "paid-drop")]
    public async Task TokenForTheOtherContainerIsRefused(FullTierState state, string si)
    {
        var svc = MarkerService(Bundle(state, Token(si)));
        svc.IsConfigured.Should().BeFalse();
        svc.UnavailableReason.Should().Contain("si=" + si).And.Contain("is not for container").And.NotContain(FakeSig);

        var csv = TempCsv();
        try
        {
            var r = await svc.UploadLocalCsvAsync(csv);
            r.Success.Should().BeFalse();
        }
        finally { System.IO.File.Delete(csv); }
        _http.Requests.Should().BeEmpty("a token for the other container must never be offered to the service");
    }

    [Fact]
    public async Task NoTokenIsVisiblyUnavailable()
    {
        var log = new RecordingLogger<AzureBlobExportService>();
        var toast = new ToastBroadcast();
        var toasts = 0;
        string? toastText = null;
        toast.OnShow += n => { toasts++; toastText = n.Title + " " + n.Message; };

        var svc = MarkerService(Bundle(FullTierState.FreeTier, null), log, toast);

        svc.IsConfigured.Should().BeFalse();
        svc.AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        svc.UnavailableReason.Should().Be("The SQLDBA.ORG upload token is not in this SQLTriage bundle.");
        log.Entries.Should().Contain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.StartsWith("SQLDBA.ORG upload is unavailable:"),
            "one Warning at load says the drop is unavailable");

        var csv = TempCsv();
        try
        {
            (await svc.UploadLocalCsvAsync(csv)).Success.Should().BeFalse();
            (await svc.ExportRawCsvAsync("a\n1\n", "x")).Message.Should().Contain("not in this SQLTriage bundle");
        }
        finally { System.IO.File.Delete(csv); }
        _http.Requests.Should().BeEmpty("no token means no upload attempt, and there is no constant to fall back to");

        // The shared member the three auto-upload callers call when they skip: one toast per instance, not one per skip.
        svc.NoteSkippedUpload();
        svc.NoteSkippedUpload();
        toasts.Should().Be(1);
        toastText.Should().Contain("not in this SQLTriage bundle");
        log.All.Should().NotContain(FakeSig);

        // Auto-upload off is the user's choice, not a missing token: a skip then raises nothing.
        var quiet = new ToastBroadcast();
        var quietToasts = 0;
        quiet.OnShow += _ => quietToasts++;
        MarkerService(Bundle(FullTierState.FreeTier, null), toast: quiet, autoUpload: false).NoteSkippedUpload();
        quietToasts.Should().Be(0);
    }

    [Fact]
    public async Task MarkerModeUploadReachesTheContainer()
    {
        // With the field deleted, IsConfigured is the only gate: in marker mode the account and SAS fields are empty,
        // so a gate on today's rule would answer "not configured" and no marker upload would ever happen.
        var svc = MarkerService(Bundle(FullTierState.Available, PaidToken));
        svc.IsConfigured.Should().BeTrue(svc.UnavailableReason);
        svc.StorageAccountName.Should().BeNullOrEmpty();

        var csv = TempCsv();
        try
        {
            var r = await svc.UploadLocalCsvAsync(csv, "SRV1");
            r.Success.Should().BeTrue(r.Message);
        }
        finally { System.IO.File.Delete(csv); }
        _http.Requests.Where(q => q.Method == "PUT").Should().HaveCount(1);
    }

    [Theory]
    [InlineData("&x=1")]
    [InlineData("&path=/evil/ready")]
    [InlineData("&u=attacker@evil.example")]
    [InlineData("&sig=SECONDsig")]
    public async Task HostAndPathComeFromCode(string extra)
    {
        var svc = MarkerService(Bundle(FullTierState.Available, Token("sqlt-paid-test", "c", extra)));
        svc.IsConfigured.Should().BeTrue(svc.UnavailableReason);

        var r = await svc.ExportRawCsvAsync("a\n1\n", "exp", 1, "SRV1");

        // Whatever the SDK makes of the extra parameters, a request it sends goes to the code's host, container and
        // prefix; and a token the SDK refuses to parse sends nothing at all.
        foreach (var q in _http.Requests)
        {
            q.Host.Should().Be(SqldbaDefaultUpload.AccountName + ".blob.core.windows.net");
            q.Path.Should().StartWith("/sqlt-paid/ready/");
        }
        if (r.Success)
        {
            _http.Requests.Where(q => q.Method == "PUT").Should().HaveCount(1);
            r.BlobUri.Should().StartWith("https://" + SqldbaDefaultUpload.AccountName + ".blob.core.windows.net/sqlt-paid/ready/");
        }
        else
        {
            _http.Requests.Should().BeEmpty(r.Message);
            r.Message.Should().NotContain(FakeSig).And.NotContain("SECONDsig");
        }
        if (extra != "&sig=SECONDsig")
            r.Success.Should().BeTrue("only the double-sig token may be refused by the SDK itself: " + r.Message);
    }

    [Fact]
    public async Task MarkerUploadIsOnePutBlob()
    {
        // INV-U6-10, measured by the W0-9 drill: a create-only token refuses Put Block (403) and every overwrite. So
        // the options carry the single-shot threshold, and the SDK sends exactly one Put Blob with If-None-Match: *.
        var options = AzureBlobExportService.BuildUploadOptions(true, new BlobHttpHeaders(), new System.Collections.Generic.Dictionary<string, string>());
        options.TransferOptions.InitialTransferSize.Should().Be(SqldbaDefaultUpload.MaxSinglePutBytes,
            "the single-shot threshold is what keeps the SDK from splitting a file into blocks");
        options.Conditions.IfNoneMatch.Should().Be(ETag.All);
        var own = AzureBlobExportService.BuildUploadOptions(false, new BlobHttpHeaders(), new System.Collections.Generic.Dictionary<string, string>());
        own.TransferOptions.InitialTransferSize.Should().BeNull("a user's own storage keeps the SDK defaults");

        var svc = MarkerService(Bundle(FullTierState.FreeTier, CommunityToken));
        var r = await svc.ExportRawCsvAsync(new string('x', 200_000), "big", 1, "SRV1");
        r.Success.Should().BeTrue(r.Message);

        var sent = _http.Requests.ToList();
        sent.Should().ContainSingle().Which.Should().Match<Sent>(q =>
            q.Method == "PUT" && q.Comp == null && q.BlobType == "BlockBlob" && q.IfNoneMatch == "*" && q.Length == 200_000);
        sent.Should().NotContain(q => q.Comp == "block" || q.Comp == "blocklist");
    }

    [Theory]
    [InlineData(FullTierState.Available, "SQLDBA.ORG refused this install's upload token. Ask SQLDBA for a re-issued SQLTriage bundle.")]
    [InlineData(FullTierState.FreeTier, "SQLDBA.ORG refused this install's upload token. Update SQLTriage to get a new one.")]
    [InlineData(FullTierState.NoLicenceUnlocked, "SQLDBA.ORG refused this install's upload token. Update SQLTriage to get a new one.")]
    // A demo token lives in the demo bundle, which an app update does not replace: no update remedy (fix round 1, V-11).
    [InlineData(FullTierState.DemoLicence, "The SQLDBA.ORG upload token in this demo bundle was refused.")]
    public async Task RefusedTokenTextFollowsTheEdition(FullTierState state, string expected)
    {
        // Drill row 7 measured 403 AuthenticationFailed for a deleted policy.
        _http.PutStatus = HttpStatusCode.Forbidden;
        _http.PutErrorCode = "AuthenticationFailed";
        var svc = MarkerService(Bundle(state, state == FullTierState.Available ? PaidToken : CommunityToken));

        var r = await svc.ExportRawCsvAsync("a\n1\n", "exp");
        r.Success.Should().BeFalse();
        r.Message.Should().Be(expected);

        // A name collision under a create-only token (drill rows 5-6: 403 UnauthorizedBlobOverwrite) is never reported
        // as a refused token, and gives no retry advice (fix round 1, V-08/V-09/G-11/V-13, ruled words).
        _http.PutErrorCode = "UnauthorizedBlobOverwrite";
        var collision = await svc.ExportRawCsvAsync("a\n1\n", "exp");
        collision.Message.Should().Be("SQLDBA.ORG storage already holds a file with this name. SQLTriage replaced nothing.");
    }

    [Fact]
    public async Task TwoInstallsNeverShareABlobName()
    {
        // Fix round 1, V-08 (the verifier's probe PB is the specimen): two free installs export a same-named server at
        // the same second into the shared community container. Each upload gets its own name: the local file name with
        // "_" and 8 hex characters before the extension, still under ready/.
        const string leaf = "localhost_Full_Audit_20261008_020000.csv";
        const string named = "localhost_Full_Audit_20261008_020000_[0-9a-f]{8}";
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "u6-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var install in new[] { "installA", "installB" })
            {
                var local = System.IO.Path.Combine(dir, install, leaf);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(local)!);
                System.IO.File.WriteAllText(local, "a,b\n1,2\n");
                var r = await MarkerService(Bundle(FullTierState.FreeTier, CommunityToken)).UploadLocalCsvAsync(local, "localhost");
                r.Success.Should().BeTrue(r.Message);
                r.BlobName.Should().MatchRegex("^ready/" + named + "\\.csv$", "the result names the blob it wrote");
            }

            // Compressed: the suffix sits before .csv, and .gz follows it.
            var again = System.IO.Path.Combine(dir, "installA", leaf);
            (await MarkerService(Bundle(FullTierState.FreeTier, CommunityToken), compress: true).UploadLocalCsvAsync(again, "localhost"))
                .Success.Should().BeTrue();
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { /* best-effort */ } }

        var puts = _http.Requests.Where(q => q.Method == "PUT").Select(q => q.Path).ToList();
        puts.Should().HaveCount(3);
        puts[0].Should().MatchRegex("^/sqlt-community/ready/" + named + "\\.csv$");
        puts[1].Should().MatchRegex("^/sqlt-community/ready/" + named + "\\.csv$");
        puts[2].Should().MatchRegex("^/sqlt-community/ready/" + named + "\\.csv\\.gz$");
        puts.Should().OnlyHaveUniqueItems("two installs must never compete for one blob name in a shared container");

        // The naming rule itself: before the leaf's extension, never inside a folder name; a leaf with none appends.
        SqldbaDefaultUpload.WithUploadSuffix("ready/a.b_x.csv").Should().MatchRegex("^ready/a\\.b_x_[0-9a-f]{8}\\.csv$");
        SqldbaDefaultUpload.WithUploadSuffix("re.ady/noext").Should().MatchRegex("^re\\.ady/noext_[0-9a-f]{8}$");
    }

    [Fact]
    public async Task AFileOverTheCapIsRefusedAndNothingIsSent()
    {
        // INV-U6-10, the refusal half (fix round 1, G-05/V-10): a marker upload one byte over MaxSinglePutBytes is refused
        // with the message, and no request is sent. The file is made with FileStream.SetLength (zeros, uploaded
        // uncompressed so the size holds). Memory: the read costs about three times the cap (a UTF-16 string plus its
        // UTF-8 bytes) while this test runs.
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "u6-cap-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.CreateNew))
                fs.SetLength(SqldbaDefaultUpload.MaxSinglePutBytes + 1);

            var r = await MarkerService(Bundle(FullTierState.FreeTier, CommunityToken)).UploadLocalCsvAsync(path, "SRV1");
            r.Success.Should().BeFalse();
            r.Message.Should().MatchRegex(
                "^u6-cap-[0-9a-f]{32}_[0-9a-f]{8}\\.csv is .+, more than the .+ the SQLDBA\\.ORG upload sends in one request\\. SQLTriage did not upload it\\.$");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { /* best-effort */ }
            GC.Collect();
        }
        _http.Requests.Should().BeEmpty("a file over the cap is refused before any request");
    }
}
