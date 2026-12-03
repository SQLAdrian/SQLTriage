/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// The Settings page's SQLDBA.ORG default drop (lane service-first-U6, E6): the token never reaches page state or
/// markup, the panel's copy is the ruled sentence and names no storage tier, and the consent modal states the
/// retention promise for the install's edition, in Adrian's words, verbatim. The two components are rendered on the
/// house HtmlRenderer (the precedent is Gated/PainNowPanelRenderTests); the Settings page itself is not rendered (its
/// DI graph is too wide), so the Accept handler is driven directly. Deliberately NOT under Gated\: both profiles.
/// Every token here is synthetic.
/// </summary>
public sealed class SettingsSqldbaDefaultRenderTests : IDisposable
{
    // Adrian's words (Q5-7 a, 2026-09-29; the 90-day figure 2026-10-07 answer 3; the paid sentence narrowed 2026-10-08). Literal here on purpose: a reworded
    // product string must go red.
    private const string Paid = "Uploaded files are kept 12 months. Findings drawn from them stay in SQLDBA.ORG's database until you ask for them to be deleted. Only Adrian Sullivan reads them. Ask the support address to delete them at any time.";
    private const string Free = "Kept 90 days. Only Adrian Sullivan reads them. Deleted sooner on request to the support address.";
    private const string PanelSentence =
        "Uploads go to SQLDBA.ORG storage. Your SQLTriage bundle supplies the upload token, and this page never shows it.";

    // A paid install uploads to the paid container, so no SQLDBA.ORG copy names a storage tier (B-13 for the panel; fix
    // round 1, G-04/V-05, for the consent modal).
    private static readonly string[] TierWords = { "community", "paid", "free", "premium", "full tier" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u6-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsSqldbaDefaultRenderTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best-effort */ } }

    private static async Task<string> RenderAsync<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        await using var provider = services.BuildServiceProvider();
        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        await using var renderer = new HtmlRenderer(provider, loggerFactory);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
        return WebUtility.HtmlDecode(html);
    }

    private static Task<string> Panel(string container, string? unavailable) => RenderAsync<SqldbaDefaultPanel>(new()
    {
        [nameof(SqldbaDefaultPanel.Account)] = "acct",
        [nameof(SqldbaDefaultPanel.Container)] = container,
        [nameof(SqldbaDefaultPanel.Prefix)] = SqldbaDefaultUpload.Prefix,
        [nameof(SqldbaDefaultPanel.UnavailableReason)] = unavailable,
    });

    [Fact]
    public async Task The_panel_says_the_ruled_sentence_and_names_no_storage_tier()
    {
        // A neutral container value, so the tier check reads the panel's own copy, not a parameter.
        var html = await Panel("box", null);
        html.Should().Contain(PanelSentence);
        html.Should().Contain("Switch to my own storage");
        html.Should().NotContain("data-sqldba-unavailable");
        var copy = html.ToLowerInvariant();
        foreach (var tier in TierWords)
            copy.Should().NotContain(tier, "a paid install uploads to the paid container, so the copy names no tier");
        Regex.IsMatch(html, "(?i)licen[cs]e").Should().BeFalse("the language gate: the copy says 'SQLTriage bundle'");

        var unavailable = await Panel("box", "The SQLDBA.ORG upload token is not in this SQLTriage bundle.");
        unavailable.Should().Contain("data-sqldba-unavailable").And.Contain("The SQLDBA.ORG upload token is not in this SQLTriage bundle.");
    }

    [Theory]
    [InlineData(FullTierState.Available, Paid, Free)]
    [InlineData(FullTierState.FreeTier, Free, Paid)]
    [InlineData(FullTierState.DemoLicence, Free, Paid)]
    [InlineData(FullTierState.NoLicenceUnlocked, Free, Paid)]
    public async Task The_consent_modal_states_the_retention_promise_for_the_edition(FullTierState edition, string shown, string hidden)
    {
        // Keyed on the licence state, the same key as SqldbaDefaultUpload.ContainerFor: a demo is Full tier and still
        // uploads to the community container, so it gets the 90-day sentence.
        var html = await RenderAsync<SqldbaConsentModal>(new()
        {
            [nameof(SqldbaConsentModal.Visible)] = true,
            [nameof(SqldbaConsentModal.Edition)] = edition,
        });
        html.Should().Contain(shown).And.NotContain(hidden);
        html.Should().Contain("Server names, database names, and schema details");
        html.Should().Contain("Accept & Apply");

        // The heading and the first sentence name no tier, for every edition (fix round 1, ruled words).
        // The modal's styles live in SqldbaConsentModal.razor.css (U6 landing fix round 1), so CSS isolation stamps a
        // scope attribute (b-<id>) on every element it renders, <strong> included. The words stay pinned exactly; only
        // the tag may carry attributes.
        html.Should().Contain("Use SQLDBA.ORG Storage").And.MatchRegex(@"<strong[^>]*>SQLDBA\.ORG</strong> storage account\.");
        var copy = html.ToLowerInvariant();
        foreach (var tier in TierWords)
            copy.Should().NotContain(tier, $"the consent modal for {edition} names no storage tier");

        var closed = await RenderAsync<SqldbaConsentModal>(new()
        {
            [nameof(SqldbaConsentModal.Visible)] = false,
            [nameof(SqldbaConsentModal.Edition)] = edition,
        });
        closed.Should().NotContain("Kept ");
    }

    [Fact]
    public async Task Accept_and_apply_puts_no_token_in_page_state_on_disk_or_in_markup()
    {
        // The old handler copied the shipped token into _azureSasToken and saved it. Now the page sets the marker
        // only; the bundle's token is read at upload. The write goes to a fixture through the config-path seam.
        var path = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            AzureBlobExport = new
            {
                ConnectionString = "", SasToken = "", StorageAccountName = "", ContainerName = "sqltriage",
                BlobPrefix = "", CompressUploads = "false", UploadMethod = "sdk", AzCopyPath = "", AutoUploadCsvs = "false",
            },
        }));
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var bundle = Bundle(FullTierState.Available, PaidToken);
        var blob = new AzureBlobExportService(new RecordingLogger<AzureBlobExportService>(), new ConfigurationBuilder().Build(), null, bundle);

        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", blob);
        Set(page, "_showSqldbaConsent", true);
        SuppressRender(page);
        typeof(SQLTriage.Pages.Settings).GetMethod("ApplySqldbaDefaults", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

        ((string?)Get(page, "_azureResult")).Should().Be("Uploads go to SQLDBA.ORG storage.");
        ((bool)Get(page, "_azureSuccess")!).Should().BeTrue();
        ((bool)Get(page, "_showSqldbaConsent")!).Should().BeFalse();
        ((string?)Get(page, "_azureAuthMode")).Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        ((string?)Get(page, "_azureSasToken")).Should().BeNullOrEmpty("the page never holds an upload token for the default drop");

        // No string field of the page holds the token, its first 8 characters or its signature.
        var head = PaidToken[..8];
        var leaks = typeof(SQLTriage.Pages.Settings).GetFields(AllMembers)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => (f.Name, Value: (string?)f.GetValue(page)))
            .Where(f => f.Value is { } v && (v.Contains(head) || v.Contains(FakeSig)))
            .Select(f => f.Name).ToList();
        leaks.Should().BeEmpty();

        blob.AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        blob.IsConfigured.Should().BeTrue(blob.UnavailableReason);
        var section = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("AzureBlobExport");
        section.GetProperty("AuthMode").GetString().Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        section.GetProperty("SasToken").GetString().Should().Be("");
        File.ReadAllText(path).Should().NotContain(FakeSig);

        // The panel the page renders after Accept, with the values the page passes it.
        var html = await Panel(SqldbaDefaultUpload.ContainerFor(blob.SqldbaDefaultEdition), blob.UnavailableReason);
        html.Should().Contain(PanelSentence).And.Contain("sqlt-paid").And.NotContain(FakeSig).And.NotContain(head);
    }

    /// <summary>A Settings page over <paramref name="blob"/> with a real audit log and a desktop user (role viewer).</summary>
    private SQLTriage.Pages.Settings PageWithAudit(AzureBlobExportService blob, SQLTriage.Data.AuditLogService audit)
    {
        var rbacDir = Path.Combine(_dir, "rbac");
        Directory.CreateDirectory(rbacDir);
        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", blob);
        Set(page, "AuditLog", audit);
        Set(page, "UserState", new AppUserState(HostEnvironmentInfo.Desktop,
            new RbacService(NullLogger<RbacService>.Instance, Path.Combine(rbacDir, "rbac-config.json"), Path.Combine(rbacDir, "rbac-users.json")),
            new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance));
        SuppressRender(page);
        return page;
    }

    private static List<SQLTriage.Data.AuditLogEntry> SettingsRows(SQLTriage.Data.AuditLogService audit)
    {
        audit.Flush();
        return audit.ReadEntries(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), SQLTriage.Data.AuditEventType.ConfigurationChange).Entries
            .Where(e => e.Details.TryGetValue("ConfigType", out var t) && t == "Settings").ToList();
    }

    private string AzureFixture(string uploadMethod, string? authMode = null, string? consent = null)
    {
        var path = Path.Combine(_dir, "appsettings.json");
        var section = new Dictionary<string, string>
        {
            ["ConnectionString"] = "", ["SasToken"] = "", ["StorageAccountName"] = "", ["ContainerName"] = "sqltriage",
            ["BlobPrefix"] = "", ["CompressUploads"] = "false", ["UploadMethod"] = uploadMethod, ["AzCopyPath"] = "",
            ["AutoUploadCsvs"] = "false",
        };
        if (authMode != null) section["AuthMode"] = authMode;
        if (consent != null) section["SqldbaConsentContainer"] = consent;
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["AzureBlobExport"] = section }));
        return path;
    }

    [Fact]
    public async Task Accept_from_an_azcopy_install_sets_the_builtin_uploader_and_is_audited()
    {
        // Fix round 1, V-04 (the verifier's probe PA is the specimen) and G-03/V-06. An install whose upload method is
        // azcopy accepts: the drop uses the built-in uploader only, so Accept sets sdk in the page, the service and the
        // file, and the next export reaches the drop. Accept is the consent that starts sending data to SQLDBA.ORG, so it
        // writes the CC8.2 audit line a saved Azure config writes.
        var http = new RecordingHandler();
        using var transport = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));
        var path = AzureFixture("azcopy");
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var blob = new AzureBlobExportService(new RecordingLogger<AzureBlobExportService>(),
            new ConfigurationBuilder().AddJsonFile(path).Build(), null, Bundle(FullTierState.Available, PaidToken));
        blob.UploadMethod.Should().Be("azcopy", "specimen: the install starts on azcopy");

        using var audit = new SQLTriage.Data.AuditLogService(Path.Combine(_dir, "audit"), startFlushTimer: false);
        var page = PageWithAudit(blob, audit);
        Set(page, "_azureUploadMethod", "azcopy");
        Set(page, "_showSqldbaConsent", true);
        typeof(SQLTriage.Pages.Settings).GetMethod("ApplySqldbaDefaults", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

        ((string?)Get(page, "_azureResult")).Should().Be("Uploads go to SQLDBA.ORG storage.");
        ((string?)Get(page, "_azureUploadMethod")).Should().Be("sdk");
        blob.UploadMethod.Should().Be("sdk");
        JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("AzureBlobExport").GetProperty("UploadMethod")
            .GetString().Should().Be("sdk", "UseSqldbaDefault persists the method the page set first");

        var r = await blob.ExportRawCsvAsync("a\n1\n", "accept", 1);
        r.Success.Should().BeTrue(r.Message);
        http.Requests.Where(q => q.Method == "PUT").Should().HaveCount(1);

        var row = SettingsRows(audit).Should().ContainSingle("Accept writes one configuration-change audit line").Subject;
        row.Details["OldValue"].Should().StartWith("AuthMode=").And.Contain("Method=azcopy");
        row.Details["NewValue"].Should().Be($"AuthMode={SqldbaDefaultUpload.AuthModeMarker},Method=sdk,Compress=True,AutoUpload=True");
        row.Details["NewValue"].Should().NotContain(FakeSig);
    }

    [Fact]
    public void Save_in_marker_mode_keeps_the_marker_in_the_service_and_the_file()
    {
        // Fix round 1, G-06: Save (and Test Connection, which saves first) in marker mode calls UseSqldbaDefault and never
        // Configure, so the install stays on the SQLDBA.ORG drop. The fixture carries the consent a shipped build writes
        // with the marker (stage D, INV-U6-11); without it the drop is paused (SqldbaConsentTests.A_missing_consent_fails_closed).
        var path = AzureFixture("sdk", SqldbaDefaultUpload.AuthModeMarker, SqldbaDefaultUpload.PaidContainer);
        using var seam = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var blob = new AzureBlobExportService(new RecordingLogger<AzureBlobExportService>(),
            new ConfigurationBuilder().AddJsonFile(path).Build(), null, Bundle(FullTierState.Available, PaidToken));
        blob.AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker, "specimen: the install starts on the drop");

        using var audit = new SQLTriage.Data.AuditLogService(Path.Combine(_dir, "audit"), startFlushTimer: false);
        var page = PageWithAudit(blob, audit);
        Set(page, "_azureAuthMode", SqldbaDefaultUpload.AuthModeMarker);
        Set(page, "_azureUploadMethod", "sdk");
        Set(page, "_azureCompress", true);
        Set(page, "_azureAutoUpload", true);
        typeof(SQLTriage.Pages.Settings).GetMethod("SaveAzureConfig", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

        // Re-gate 2, R2-01: Save in marker mode shows no result line of its own; the panel carries the drop's state.
        ((string?)Get(page, "_azureResult")).Should().BeNull();
        blob.AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        blob.IsConfigured.Should().BeTrue(blob.UnavailableReason);
        var section = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("AzureBlobExport");
        section.TryGetProperty("AuthMode", out var mode).Should().BeTrue("the file keeps the marker");
        mode.GetString().Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        File.ReadAllText(path).Should().NotContain(FakeSig);
    }

    [Fact]
    public async Task A_stale_consent_shows_the_reason_and_Review()
    {
        // INV-U6-11 (stage D): consent on record for the community container, and the bundle is now a customer one. The
        // panel gets the values Settings passes it (UnavailableReason and SqldbaConsentStale off the real service) and a
        // neutral container value, so the word checks read the panel's own copy and the pause text.
        var blob = MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.CommunityContainer);
        blob.SqldbaConsentStale.Should().BeTrue("specimen: the consent is for another container");
        var html = await RenderAsync<SqldbaDefaultPanel>(new()
        {
            [nameof(SqldbaDefaultPanel.Account)] = "acct",
            [nameof(SqldbaDefaultPanel.Container)] = "box",
            [nameof(SqldbaDefaultPanel.Prefix)] = SqldbaDefaultUpload.Prefix,
            [nameof(SqldbaDefaultPanel.UnavailableReason)] = blob.UnavailableReason,
            [nameof(SqldbaDefaultPanel.ConsentStale)] = blob.SqldbaConsentStale,
        });
        html.Should().Contain("The SQLDBA.ORG upload is paused until you agree again. Where uploads go and how long they are kept "
            + "may have changed. Open Settings, Integrations, Azure Blob Export, and choose Review.");
        html.Should().MatchRegex("<button[^>]*data-sqldba-review[^>]*>Review</button>");
        var copy = html.ToLowerInvariant();
        foreach (var tier in TierWords)
            copy.Should().NotContain(tier, "the paused panel names no storage tier");
        Regex.IsMatch(html, "(?i)licen[cs]e").Should().BeFalse("the language gate: the pause names no gated word");

        // Review opens the modal for the CURRENT edition, so it shows the retention sentence that now applies.
        var modal = await RenderAsync<SqldbaConsentModal>(new()
        {
            [nameof(SqldbaConsentModal.Visible)] = true,
            [nameof(SqldbaConsentModal.Edition)] = blob.SqldbaDefaultEdition,
        });
        modal.Should().Contain(Paid).And.NotContain(Free);

        // Not stale: no Review button.
        (await Panel("box", null)).Should().NotContain("data-sqldba-review");
    }

    /// <summary>
    /// Runs the page's OnInitialized with the few services the Azure load reads (the page is not rendered: its DI graph is
    /// too wide). The gate's probe R2P01 (re-gate 2) is the specimen.
    /// </summary>
    private SQLTriage.Pages.Settings Initialized(AzureBlobExportService blob)
    {
        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", blob);
        Set(page, "Configuration", new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build());
        Set(page, "UserSettings", new SQLTriage.Data.UserSettingsService(Path.Combine(_dir, "user-settings.json")));
        Set(page, "UpdateService", RuntimeHelpers.GetUninitializedObject(typeof(SQLTriage.Data.AutoUpdateService)));
        Set(page, "RbacService", new RbacService(NullLogger<RbacService>.Instance, Path.Combine(_dir, "rbac-config.json"), Path.Combine(_dir, "rbac-users.json")));
        SuppressRender(page);
        Action init = () => typeof(SQLTriage.Pages.Settings)
            .GetMethod("OnInitialized", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null)!
            .Invoke(page, null);
        init.Should().NotThrow("OnInitialized runs to the end with these services");
        return page;
    }

    [Fact]
    public async Task The_consent_window_opens_on_load_only_while_paused()
    {
        // Re-gate 2, R2-09 (E13 change 4; the gate's R2P01 adopted). While the drop is paused for a new consent, the
        // consent window opens on every visit; consented, or on the user's own storage, it does not.
        var stale = MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.CommunityContainer);
        stale.SqldbaConsentStale.Should().BeTrue("specimen: the consent is for another container");
        var consented = MarkerService(Bundle(FullTierState.Available, PaidToken));
        consented.SqldbaConsentStale.Should().BeFalse("specimen: consented to the container this edition uploads to");
        var own = new AzureBlobExportService(new RecordingLogger<AzureBlobExportService>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), null, Bundle(FullTierState.Available, PaidToken));

        ((bool)Get(Initialized(stale), "_showSqldbaConsent")!).Should().BeTrue("paused: the window opens on load");
        ((bool)Get(Initialized(consented), "_showSqldbaConsent")!).Should().BeFalse("consented: no window");
        ((bool)Get(Initialized(own), "_showSqldbaConsent")!).Should().BeFalse("own storage: no window");

        // The window it opens is the current edition's: the retention sentence that now applies.
        var modal = await RenderAsync<SqldbaConsentModal>(new()
        {
            [nameof(SqldbaConsentModal.Visible)] = true,
            [nameof(SqldbaConsentModal.Edition)] = stale.SqldbaDefaultEdition,
        });
        modal.Should().Contain(Paid).And.NotContain(Free);
    }
}
