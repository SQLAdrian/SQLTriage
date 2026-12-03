/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-U6-11 (lane service-first-U6, stage D): a marker-mode upload goes only to the container the user consented to.
/// When the edition changes after the user agreed (free to customer, or back), or no consent is on record, the upload
/// pauses, nothing is sent, and the reason says where to resume. Only the consent modal's Accept renews the consent;
/// Save, Test Connection and Diagnostics never do. Every request goes to a recording handler behind the product's
/// transport seam, every config write goes to a temporary fixture through the config-path seam (never the runtime
/// copy), and every token is synthetic.
/// </summary>
public sealed class SqldbaConsentTests : IDisposable
{
    // The ruled pause text (E13-C05), literal here on purpose: a reworded product string must go red.
    private const string Paused =
        "The SQLDBA.ORG upload is paused until you agree again. Where uploads go and how long they are kept may have "
        + "changed. Open Settings, Integrations, Azure Blob Export, and choose Review.";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u6-consent-" + Guid.NewGuid().ToString("N"));

    public SqldbaConsentTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best-effort */ } }

    /// <summary>An appsettings.json fixture: marker mode (or the user's own SAS) with the consent key only when given.</summary>
    private string Fixture(string? consent, bool marker = true)
    {
        var path = Path.Combine(_dir, "appsettings.json");
        var section = new Dictionary<string, string>
        {
            ["ConnectionString"] = "", ["SasToken"] = "", ["StorageAccountName"] = "", ["ContainerName"] = "sqltriage",
            ["BlobPrefix"] = "", ["CompressUploads"] = "false", ["UploadMethod"] = "sdk", ["AzCopyPath"] = "",
            ["AutoUploadCsvs"] = "true",
        };
        if (marker) section["AuthMode"] = SqldbaDefaultUpload.AuthModeMarker;
        else
        {
            section["SasToken"] = "sv=2024-11-04&sr=c&sp=c&sig=" + FakeSig;
            section["StorageAccountName"] = "acct";
        }
        if (consent != null) section["SqldbaConsentContainer"] = consent;
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Unrelated"] = new Dictionary<string, string> { ["Keep"] = "yes" },
            ["AzureBlobExport"] = section,
        }));
        return path;
    }

    private static AzureBlobExportService Load(string path, IBundleAccessor bundle) =>
        new(new RecordingLogger<AzureBlobExportService>(), new ConfigurationBuilder().AddJsonFile(path).Build(), null, bundle);

    private static string? ConsentOnDisk(string path) =>
        JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("AzureBlobExport")
            .TryGetProperty("SqldbaConsentContainer", out var v) ? v.GetString() : null;

    private static void AssertPaused(AzureBlobExportService svc)
    {
        svc.IsConfigured.Should().BeFalse();
        svc.SqldbaConsentStale.Should().BeTrue();
        svc.UnavailableReason.Should().Be(Paused).And.Be(AzureBlobExportService.ConsentPausedReason);
    }

    private static async Task AssertSendsNothing(AzureBlobExportService svc, RecordingHandler http)
    {
        var r = await svc.ExportRawCsvAsync("a\n1\n", "u6consent", 1);
        r.Success.Should().BeFalse();
        r.Message.Should().Be(Paused);
        http.Requests.Should().BeEmpty("a paused upload sends nothing");
    }

    private static SQLTriage.Pages.Settings Page(AzureBlobExportService blob)
    {
        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", blob);
        SuppressRender(page);
        return page;
    }

    private static object? Invoke(object page, string handler) =>
        typeof(SQLTriage.Pages.Settings).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

    [Fact]
    public async Task A_licence_change_pauses_the_upload()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));

        // Specimen: the same bundle with the consent for its own container is configured, so the pause below is the
        // consent's alone (the token is valid for the paid container).
        MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.PaidContainer)
            .IsConfigured.Should().BeTrue();

        // Agreed as a free install; the bundle is now a customer one, so uploads would go to the paid container.
        var svc = MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.CommunityContainer);
        AssertPaused(svc);
        await AssertSendsNothing(svc, http);
    }

    [Fact]
    public async Task The_reverse_change_pauses_too()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));
        MarkerService(Bundle(FullTierState.FreeTier, CommunityToken), consent: SqldbaDefaultUpload.CommunityContainer)
            .IsConfigured.Should().BeTrue("specimen: the community token is valid for the community container");

        // Agreed as a customer install; the bundle is now free, so uploads would go to the community container.
        var svc = MarkerService(Bundle(FullTierState.FreeTier, CommunityToken), consent: SqldbaDefaultUpload.PaidContainer);
        AssertPaused(svc);
        await AssertSendsNothing(svc, http);
    }

    [Fact]
    public async Task Agreeing_again_resumes()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));
        var path = Fixture(SqldbaDefaultUpload.CommunityContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path, Bundle(FullTierState.Available, PaidToken));
        AssertPaused(svc);

        // The consent modal's Accept under the new edition.
        svc.UseSqldbaDefault(compress: false, autoUpload: true, recordConsent: true);

        ConsentOnDisk(path).Should().Be(SqldbaDefaultUpload.PaidContainer, "Accept records the container uploads now go to");
        svc.SqldbaConsentStale.Should().BeFalse();
        svc.IsConfigured.Should().BeTrue(svc.UnavailableReason);
        var r = await svc.ExportRawCsvAsync("a\n1\n", "u6consent", 1);
        r.Success.Should().BeTrue(r.Message);
        var sent = http.Requests.Should().ContainSingle("one Put Blob").Subject;
        sent.Method.Should().Be("PUT");
        sent.Comp.Should().BeNull("a Put Blob, never a Put Block");
        sent.Path.Should().StartWith("/" + SqldbaDefaultUpload.PaidContainer + "/");

        // And it survives a restart: a fresh load of the file is not paused.
        Load(path, Bundle(FullTierState.Available, PaidToken)).SqldbaConsentStale.Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_consent_fails_closed()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));

        // The marker on disk with no consent key: only a hand-edited file reaches this, and it is paused.
        var path = Fixture(consent: null);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path, Bundle(FullTierState.Available, PaidToken));
        AssertPaused(svc);
        await AssertSendsNothing(svc, http);

        // The same with an empty value, and with no key in an in-memory config.
        AssertPaused(MarkerService(Bundle(FullTierState.Available, PaidToken), consent: ""));
        AssertPaused(MarkerService(Bundle(FullTierState.FreeTier, CommunityToken), consent: null));
    }

    [Fact]
    public async Task Save_test_and_diagnostics_never_renew_consent()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));
        var path = Fixture(SqldbaDefaultUpload.CommunityContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var blob = Load(path, Bundle(FullTierState.Available, PaidToken));
        AssertPaused(blob);

        var page = Page(blob);
        Set(page, "_azureAuthMode", SqldbaDefaultUpload.AuthModeMarker);
        Set(page, "_azureUploadMethod", "sdk");
        Set(page, "_azureCompress", true);
        Set(page, "_azureAutoUpload", true);

        Invoke(page, "SaveAzureConfig");
        ((string?)Get(page, "_azureResult") ?? "").Should().NotContain("Uploads go", "uploads are paused (re-gate 2, R2-01)");
        ConsentOnDisk(path).Should().Be(SqldbaDefaultUpload.CommunityContainer, "Save re-writes the consent unchanged");
        AssertPaused(blob);

        await (Task)Invoke(page, "TestAzureConnection")!;
        ((string?)Get(page, "_azureResult")).Should().Be(Paused, "Test Connection's message carries the pause");
        ConsentOnDisk(path).Should().Be(SqldbaDefaultUpload.CommunityContainer, "Test Connection saves first and never renews");
        AssertPaused(blob);

        Invoke(page, "ShowAzureDiagnostics");
        ConsentOnDisk(path).Should().Be(SqldbaDefaultUpload.CommunityContainer, "Diagnostics saves first and never renews");
        AssertPaused(blob);

        http.Requests.Should().BeEmpty();
        Load(path, Bundle(FullTierState.Available, PaidToken)).SqldbaConsentStale.Should().BeTrue("a restart reads the same consent");
    }

    [Fact]
    public void Accept_from_own_storage_records_the_edition_container()
    {
        // The user's own storage (sastoken mode, container sqltriage) and a free bundle. Accept must record the
        // container the drop uses for this edition, not the container the install held before the marker.
        var path = Fixture(consent: null, marker: false);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path, Bundle(FullTierState.FreeTier, CommunityToken));
        svc.AuthMode.Should().Be("sastoken", "specimen: the install starts on its own storage");
        svc.ContainerName.Should().Be("sqltriage");

        svc.UseSqldbaDefault(compress: false, autoUpload: true, recordConsent: true);

        ConsentOnDisk(path).Should().Be(SqldbaDefaultUpload.CommunityContainer);
        var reloaded = Load(path, Bundle(FullTierState.FreeTier, CommunityToken));
        reloaded.SqldbaConsentStale.Should().BeFalse();
        reloaded.UnavailableReason.Should().BeNull();
        reloaded.IsConfigured.Should().BeTrue();
        svc.SqldbaConsentStale.Should().BeFalse();
    }

    [Fact]
    public async Task Upload_output_says_paused()
    {
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));
        var blob = MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.CommunityContainer);
        AssertPaused(blob);

        var file = Path.Combine(_dir, "u6-output.csv");
        File.WriteAllText(file, "a,b\n1,2\n");
        var page = Page(blob);
        Set(page, "_outputFiles", new List<string> { file });
        await (Task)Invoke(page, "ConfirmUploadOutput")!;

        ((string?)Get(page, "_azureResult")).Should().Be(blob.UnavailableReason).And.Be(Paused);
        ((bool)Get(page, "_azureSuccess")!).Should().BeFalse();
        http.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Save_while_paused_shows_no_uploads_go_line()
    {
        // Re-gate 2, R2-01 (the gate's R2P02 adopted). Save in marker mode shows no result line of its own: the panel's
        // pause line is the only message, so nothing green says uploads go while they are paused.
        var path = Fixture(SqldbaDefaultUpload.CommunityContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var blob = Load(path, Bundle(FullTierState.Available, PaidToken));
        AssertPaused(blob);

        var page = Page(blob);
        Set(page, "_azureAuthMode", SqldbaDefaultUpload.AuthModeMarker);
        Set(page, "_azureUploadMethod", "sdk");
        Set(page, "_azureCompress", true);
        Set(page, "_azureAutoUpload", true);
        Invoke(page, "SaveAzureConfig");

        var result = (string?)Get(page, "_azureResult");
        (result ?? "").Should().NotContain("Uploads go");
        ((bool)Get(page, "_azureSuccess")! && !string.IsNullOrEmpty(result)).Should().BeFalse("no green line while paused: [" + result + "]");
        AssertPaused(blob);
    }

    [Fact]
    public void Configure_clears_the_consent_so_a_return_without_Accept_is_paused()
    {
        // Re-gate 2, R2-04 (E13 change 1; the gate's R2P06 is the specimen). Configure is the own-storage path and leaves
        // the drop's consent behind, so switching back by Save (never Accept) is paused, live and after a restart.
        var path = Fixture(SqldbaDefaultUpload.PaidContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path, Bundle(FullTierState.Available, PaidToken));
        svc.IsConfigured.Should().BeTrue("specimen: consented to the container this edition uploads to");

        // The page's own-storage Save: written first, then applied.
        var ownSas = "sv=2024-11-04&sr=c&sp=c&sig=" + FakeSig;
        svc.SaveToConfig("", ownSas, "acct", "mine", "", "sdk", "", false, true);
        svc.Configure("", ownSas, "acct", "mine", "");

        // Back to the drop by Save in marker mode.
        svc.UseSqldbaDefault(compress: false, autoUpload: true, recordConsent: false);
        AssertPaused(svc);
        ConsentOnDisk(path).Should().BeNullOrEmpty("the consent left with the drop");
        AssertPaused(Load(path, Bundle(FullTierState.Available, PaidToken)));
    }

    [Fact]
    public void Leaving_marker_mode_drops_the_consent_key_from_the_file()
    {
        // Re-gate 2, R2-04 (E13 change 1; the gate's R2P06 is the specimen). A save to the user's own storage writes no
        // SqldbaConsentContainer key at all, so the consent cannot outlive the drop on disk.
        var path = Fixture(SqldbaDefaultUpload.PaidContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path, Bundle(FullTierState.Available, PaidToken));
        svc.IsConfigured.Should().BeTrue("specimen: consented to the container this edition uploads to");

        svc.SaveToConfig("", "sv=2024-11-04&sr=c&sp=c&sig=" + FakeSig, "acct", "mine", "", "sdk", "", false, true);

        var root = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        var section = root.GetProperty("AzureBlobExport");
        section.TryGetProperty("SqldbaConsentContainer", out _).Should().BeFalse("the key is omitted outside marker mode");
        section.GetProperty("AuthMode").GetString().Should().Be("");
        root.GetProperty("Unrelated").GetProperty("Keep").GetString().Should().Be("yes");
    }
}
