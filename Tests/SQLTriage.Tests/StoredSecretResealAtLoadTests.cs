/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (I-S, lane bundle-alert-channels-and-sealed-secrets, member S2): a stored secret left in plain text on
/// disk (written by hand, or by a build that did not seal that field) is sealed at the store's first clean load, not at
/// the next save someone happens to make. One case per re-sealing store (S2-1 notification channels, S2-2 RBAC, S2-3
/// Azure blob export), then S2-4..S2-8 on the notification store, through the ONE shared shape
/// <see cref="StoredSecretSealer.ResealAtLoad{T}"/>. The save-time half is StoredSecretCensusTests.
///
/// <para>Every case drives the REAL load path: the service's constructor (RBAC, Azure) or its private LoadConfig on a
/// repointed file (notification channels, the seam every channel test uses), and reads the file back. Protection is
/// made to fail only through <see cref="CredentialProtector.OverridePrimaryForThisAsyncFlow"/>, never the test host's
/// key file.</para>
/// </summary>
public sealed class StoredSecretResealAtLoadTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stored-secret-reseal-" + Guid.NewGuid().ToString("N"));

    public StoredSecretResealAtLoadTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private static readonly Func<string, string> Denied =
        _ => throw new UnauthorizedAccessException("specimen: access to the credential key is denied");

    private string NotificationPath => Path.Combine(_dir, "notification-channels.json");

    /// <summary>A notification-channels.json as an earlier build or a hand edit leaves it: the password in plain text.</summary>
    private void WritePlainNotificationFile(string password)
    {
        var config = new NotificationChannelConfig();
        config.Smtp.Enabled = true;
        config.Smtp.Host = "smtp.example.invalid";
        config.Smtp.Password = password;
        File.WriteAllText(NotificationPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? StoredSmtpPassword(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("smtp").GetProperty("password").GetString();
    }

    private NotificationChannelService LoadNotificationStore(ILogger<NotificationChannelService> log)
    {
        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(_dir, "alert-templates.json"));
        var svc = new NotificationChannelService(log, templates);
        var f = typeof(NotificationChannelService).GetField("_configFilePath", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(f);
        f!.SetValue(svc, NotificationPath);
        Reload(svc);
        return svc;
    }

    private static void Reload(NotificationChannelService svc)
    {
        var load = typeof(NotificationChannelService).GetMethod("LoadConfig", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(load);
        load!.Invoke(svc, null);
    }

    // ── One case per re-sealing store ───────────────────────────────────────────────────────────

    /// <summary>S2-1. RED on the base: LoadConfig read the plain password and left the file as it was.</summary>
    [Fact]
    public void S2_1_a_plain_smtp_password_in_the_notification_file_is_sealed_at_load()
    {
        WritePlainNotificationFile("s2-1-plain-password-4be1");
        var log = new StoredSecretCensusTests.LineLogger<NotificationChannelService>();
        var svc = LoadNotificationStore(log);

        var stored = StoredSmtpPassword(NotificationPath);
        foreach (var l in log.Lines) _out.WriteLine("LOG " + l);
        _out.WriteLine($"S2-1 stored password sealed={CredentialProtector.IsEncrypted(stored)}");
        Assert.True(CredentialProtector.IsEncrypted(stored), "the plain password on disk is sealed at the first load");
        Assert.Equal("s2-1-plain-password-4be1", CredentialProtector.Decrypt(stored));
        Assert.DoesNotContain("s2-1-plain-password-4be1", File.ReadAllText(NotificationPath), StringComparison.Ordinal);
        Assert.Contains(log.Lines, l => l.Contains("[Notifications]", StringComparison.Ordinal) && l.Contains("Smtp.Password", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains("s2-1-plain-password-4be1", StringComparison.Ordinal));
        Assert.Equal("s2-1-plain-password-4be1", CredentialProtector.Decrypt(svc.Config.Smtp.Password));
        Assert.False(svc.IsStoreDamaged);
    }

    /// <summary>S2-2: rbac-config.json with a plain Google client secret is sealed through the RBAC chokepoint.</summary>
    [Fact]
    public void S2_2_a_plain_google_client_secret_in_the_rbac_file_is_sealed_at_load()
    {
        var configPath = Path.Combine(_dir, "rbac-config.json");
        var config = new RbacConfig();
        config.Google.Enabled = true;
        config.Google.ClientId = "s2-2-client-id";
        config.Google.ClientSecret = "s2-2-plain-google-secret-8c0d";
        File.WriteAllText(configPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));

        var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(_dir, "rbac-users.json"));

        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        var stored = doc.RootElement.GetProperty("google").GetProperty("clientSecret").GetString();
        _out.WriteLine($"S2-2 stored client secret sealed={CredentialProtector.IsEncrypted(stored)}");
        Assert.True(CredentialProtector.IsEncrypted(stored), "the plain client secret on disk is sealed at the first load");
        Assert.Equal("s2-2-plain-google-secret-8c0d", CredentialProtector.Decrypt(stored));
        Assert.Equal("s2-2-client-id", doc.RootElement.GetProperty("google").GetProperty("clientId").GetString());
        Assert.Equal("s2-2-plain-google-secret-8c0d", CredentialProtector.Decrypt(rbac.Config.Google.ClientSecret));
    }

    /// <summary>S2-3: the Azure blob export's FILE holds its SAS token in plain text; it is sealed on disk at load.</summary>
    [Fact]
    public void S2_3_a_plain_sas_token_in_the_azure_export_file_is_sealed_at_load()
    {
        var path = WriteAzureFixture(sasToken: "sv=2026-02-06&sr=c&sig=s2-3-plain-sig-0a7e");
        using (AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path))
        {
            var svc = new AzureBlobExportService(NullLogger<AzureBlobExportService>.Instance,
                new ConfigurationBuilder().AddJsonFile(path).Build());
            Assert.True(svc.IsConfigured);
        }

        var text = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(text);
        var section = doc.RootElement.GetProperty("AzureBlobExport");
        var stored = section.GetProperty("SasToken").GetString();
        _out.WriteLine($"S2-3 stored SAS sealed={CredentialProtector.IsEncrypted(stored)}");
        Assert.True(CredentialProtector.IsEncrypted(stored), "the plain SAS token on disk is sealed at the first load");
        Assert.Equal("sv=2026-02-06&sr=c&sig=s2-3-plain-sig-0a7e", CredentialProtector.Decrypt(stored));
        Assert.DoesNotContain("s2-3-plain-sig-0a7e", text, StringComparison.Ordinal);
        Assert.Equal("s23account", section.GetProperty("StorageAccountName").GetString());
        Assert.Equal("s23container", section.GetProperty("ContainerName").GetString());
        Assert.Equal("yes", doc.RootElement.GetProperty("Unrelated").GetProperty("Keep").GetString());
    }

    /// <summary>S2-3, the R-H5 boundary: a value that came only from an environment variable is never written.</summary>
    [Fact]
    public void S2_3b_an_azure_secret_that_is_not_in_the_file_is_never_written()
    {
        var path = WriteAzureFixture(sasToken: "");
        var before = File.ReadAllBytes(path);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(path)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AzureBlobExport:SasToken"] = "sv=2026&sig=s2-3b-env-only-11f4" })
            .Build();
        using (AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path))
            _ = new AzureBlobExportService(NullLogger<AzureBlobExportService>.Instance, configuration);

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    private string WriteAzureFixture(string sasToken)
    {
        var path = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Unrelated = new { Keep = "yes" },
            AzureBlobExport = new
            {
                ConnectionString = "", SasToken = sasToken, StorageAccountName = "s23account", ContainerName = "s23container",
                BlobPrefix = "", CompressUploads = "false", UploadMethod = "sdk", AzCopyPath = "", AutoUploadCsvs = "false",
            },
        }));
        return path;
    }

    // ── Fix round 1 (GATE-2, GATE-3): the Azure re-seal rewrites ONLY ConnectionString and SasToken ──────────────────
    // Rows S2-3c..S2-3g of the brief's "Fix round 1 rows". Before this round the re-seal went through SaveToConfig, which
    // rewrites the whole section from the IConfiguration-derived values, so an override of any key was written over the
    // file's own value, an unknown key was dropped and a "container/path" ContainerName was split. Mutants: M-G2 (the
    // re-seal through SaveToConfig again) turns S2-3c RED; M-G3 (FileHoldsPlainSecret ignores ConnectionString) turns
    // S2-3g RED.

    /// <summary>An appsettings.json whose AzureBlobExport section is exactly <paramref name="section"/>, beside an unrelated section.</summary>
    private string WriteAzureSection(Dictionary<string, string> section)
    {
        var path = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Unrelated"] = new { Keep = "yes" },
            ["AzureBlobExport"] = section,
        }));
        return path;
    }

    /// <summary>The AzureBlobExport section on disk, every key to its string value.</summary>
    private static Dictionary<string, string?> AzureSectionOnDisk(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("yes", doc.RootElement.GetProperty("Unrelated").GetProperty("Keep").GetString());
        return doc.RootElement.GetProperty("AzureBlobExport").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText(), StringComparer.Ordinal);
    }

    private static void LoadAzure(string path, IConfiguration configuration)
    {
        using (AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path))
            _ = new AzureBlobExportService(NullLogger<AzureBlobExportService>.Instance, configuration);
    }

    /// <summary>Every key but SasToken is still the file's own value; SasToken is sealed and reads back to <paramref name="plainSas"/>.</summary>
    private void AssertOnlyTheSasTokenChanged(string path, Dictionary<string, string> fileValues, string plainSas)
    {
        var onDisk = AzureSectionOnDisk(path);
        foreach (var l in onDisk) _out.WriteLine($"ON DISK {l.Key}={(l.Key == "SasToken" ? "(sealed=" + CredentialProtector.IsEncrypted(l.Value) + ")" : l.Value)}");
        Assert.Equal(fileValues.Keys.OrderBy(k => k, StringComparer.Ordinal), onDisk.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var kv in fileValues.Where(kv => kv.Key != "SasToken"))
            Assert.True(kv.Value == onDisk[kv.Key], $"AzureBlobExport:{kv.Key} on disk is '{onDisk[kv.Key]}', the file held '{kv.Value}'");
        Assert.True(CredentialProtector.IsEncrypted(onDisk["SasToken"]), "the plain SAS token on disk is sealed at the first load");
        Assert.Equal(plainSas, CredentialProtector.Decrypt(onDisk["SasToken"]));
        Assert.DoesNotContain(plainSas, File.ReadAllText(path), StringComparison.Ordinal);
    }

    private static Dictionary<string, string> AzureFileValues(string sasToken) => new(StringComparer.Ordinal)
    {
        ["AuthMode"] = "", ["ConnectionString"] = "", ["SasToken"] = sasToken, ["StorageAccountName"] = "s23cfileacct",
        ["ContainerName"] = "s23cfilecont", ["BlobPrefix"] = "s23c-file-prefix", ["CompressUploads"] = "false",
        ["UploadMethod"] = "sdk", ["AzCopyPath"] = @"C:\file\azcopy.exe", ["AutoUploadCsvs"] = "false",
    };

    /// <summary>S2-3c: overrides of every non-credential key (an environment variable, the command line) are never written.</summary>
    [Fact]
    public void S2_3c_an_override_of_a_non_credential_key_is_never_written_over_the_file_at_load()
    {
        const string sas = "sv=2026-02-06&sr=c&sig=s2-3c-plain-sig-5d21";
        var fileValues = AzureFileValues(sas);
        var path = WriteAzureSection(fileValues);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(path)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureBlobExport:StorageAccountName"] = "s23cenvacct", ["AzureBlobExport:ContainerName"] = "s23cenvcont",
                ["AzureBlobExport:BlobPrefix"] = "s23c-env-prefix", ["AzureBlobExport:CompressUploads"] = "true",
                ["AzureBlobExport:UploadMethod"] = "azcopy", ["AzureBlobExport:AzCopyPath"] = @"C:\env\azcopy.exe",
                ["AzureBlobExport:AutoUploadCsvs"] = "true",
            })
            .Build();

        LoadAzure(path, configuration);

        AssertOnlyTheSasTokenChanged(path, fileValues, sas);
    }

    /// <summary>S2-3d: a key SaveToConfig does not write is kept.</summary>
    [Fact]
    public void S2_3d_a_key_the_settings_writer_does_not_know_is_kept_at_load()
    {
        const string sas = "sv=2026-02-06&sr=c&sig=s2-3d-plain-sig-91be";
        var fileValues = AzureFileValues(sas);
        fileValues["S23dFutureSetting"] = "s2-3d-keep-me";
        var path = WriteAzureSection(fileValues);

        LoadAzure(path, new ConfigurationBuilder().AddJsonFile(path).Build());

        AssertOnlyTheSasTokenChanged(path, fileValues, sas);
    }

    /// <summary>S2-3e: a ContainerName in "container/path" form is kept as the file had it (never split at load).</summary>
    [Fact]
    public void S2_3e_a_container_path_container_name_is_kept_as_the_file_had_it_at_load()
    {
        const string sas = "sv=2026-02-06&sr=c&sig=s2-3e-plain-sig-03fa";
        var fileValues = AzureFileValues(sas);
        fileValues["ContainerName"] = "s23econt/sub/path";
        fileValues["BlobPrefix"] = "s23e-prefix";
        var path = WriteAzureSection(fileValues);

        LoadAzure(path, new ConfigurationBuilder().AddJsonFile(path).Build());

        AssertOnlyTheSasTokenChanged(path, fileValues, sas);
    }

    /// <summary>S2-3f: the SQLDBA.ORG marker and the consent container are kept; the token is sealed.</summary>
    [Fact]
    public void S2_3f_the_auth_mode_marker_and_the_consent_container_are_kept_and_the_token_sealed_at_load()
    {
        const string sas = "sv=2026-02-06&sr=c&sig=s2-3f-plain-sig-7c44";
        var fileValues = AzureFileValues(sas);
        fileValues["AuthMode"] = SqldbaDefaultUpload.AuthModeMarker;
        fileValues["SqldbaConsentContainer"] = "s23f-consent-container";
        var path = WriteAzureSection(fileValues);

        LoadAzure(path, new ConfigurationBuilder().AddJsonFile(path).Build());

        AssertOnlyTheSasTokenChanged(path, fileValues, sas);
    }

    /// <summary>S2-3g (GATE-3): a plain ConnectionString alone is sealed at load, and a SasToken the file does not have stays absent.</summary>
    [Fact]
    public void S2_3g_a_plain_connection_string_alone_in_the_azure_export_file_is_sealed_at_load()
    {
        const string key = "czIzZy1wbGFpbi1hY2NvdW50LWtleS1lNmQx";
        var connection = $"DefaultEndpointsProtocol=https;AccountName=s23gacct;AccountKey={key};EndpointSuffix=core.windows.net";
        var fileValues = AzureFileValues("");
        fileValues.Remove("SasToken");
        fileValues["ConnectionString"] = connection;
        var path = WriteAzureSection(fileValues);

        LoadAzure(path, new ConfigurationBuilder().AddJsonFile(path).Build());

        var text = File.ReadAllText(path);
        var onDisk = AzureSectionOnDisk(path);
        _out.WriteLine($"S2-3g stored connection string sealed={CredentialProtector.IsEncrypted(onDisk["ConnectionString"])}");
        Assert.True(CredentialProtector.IsEncrypted(onDisk["ConnectionString"]), "the plain connection string on disk is sealed at the first load");
        Assert.Equal(connection, CredentialProtector.Decrypt(onDisk["ConnectionString"]));
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.False(onDisk.ContainsKey("SasToken"), "a SasToken the file did not have stays absent");
        foreach (var kv in fileValues.Where(kv => kv.Key != "ConnectionString"))
            Assert.Equal(kv.Value, onDisk[kv.Key]);
    }

    // ── S2-4..S2-8 on the notification store ────────────────────────────────────────────────────

    /// <summary>S2-4: every field already sealed: no write at all.</summary>
    [Fact]
    public void S2_4_a_file_with_every_secret_already_sealed_is_not_written()
    {
        WritePlainNotificationFile(CredentialProtector.Encrypt("s2-4-sealed-password"));
        var bytes = File.ReadAllBytes(NotificationPath);
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(NotificationPath, stamp);

        LoadNotificationStore(NullLogger<NotificationChannelService>.Instance);

        Assert.Equal(bytes, File.ReadAllBytes(NotificationPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(NotificationPath));
    }

    /// <summary>S2-5: protection throws: the value is kept as it was, a warning names the field, and the store still works.</summary>
    [Fact]
    public void S2_5_when_protection_fails_the_value_is_kept_and_the_warning_names_the_field()
    {
        WritePlainNotificationFile("s2-5-plain-password-c3a9");
        var bytes = File.ReadAllBytes(NotificationPath);
        var log = new StoredSecretCensusTests.LineLogger<NotificationChannelService>();
        NotificationChannelService svc;
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(Denied))
            svc = LoadNotificationStore(log);

        foreach (var l in log.Lines) _out.WriteLine("LOG " + l);
        Assert.Equal(bytes, File.ReadAllBytes(NotificationPath));
        Assert.Equal("s2-5-plain-password-c3a9", svc.Config.Smtp.Password);
        Assert.Contains(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("Smtp.Password", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains("s2-5-plain-password-c3a9", StringComparison.Ordinal));
        Assert.False(svc.IsStoreDamaged);

        // Still usable: with protection back, an ordinary save seals it.
        var next = svc.Config;
        next.Smtp.Host = "smtp2.example.invalid";
        Assert.Equal(StoreWriteOutcome.Saved, svc.UpdateConfig(next));
        Assert.True(CredentialProtector.IsEncrypted(StoredSmtpPassword(NotificationPath)));
    }

    /// <summary>S2-6: the write fails (a read-only file): the in-memory config is restored and the log names the store and path.</summary>
    [Fact]
    public void S2_6_when_the_write_fails_the_in_memory_config_is_restored_and_the_log_says_so()
    {
        WritePlainNotificationFile("s2-6-plain-password-1e88");
        var bytes = File.ReadAllBytes(NotificationPath);
        File.SetAttributes(NotificationPath, FileAttributes.ReadOnly);
        var log = new StoredSecretCensusTests.LineLogger<NotificationChannelService>();
        NotificationChannelService svc;
        try
        {
            svc = LoadNotificationStore(log);
        }
        finally
        {
            File.SetAttributes(NotificationPath, FileAttributes.Normal);
        }

        foreach (var l in log.Lines) _out.WriteLine("LOG " + l);
        Assert.Equal(bytes, File.ReadAllBytes(NotificationPath));
        Assert.Equal("s2-6-plain-password-1e88", svc.Config.Smtp.Password);
        Assert.Contains(log.Lines, l => l.Contains("[Notifications]", StringComparison.Ordinal)
                                        && l.Contains(NotificationPath, StringComparison.Ordinal)
                                        && l.Contains("could not be written", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains("s2-6-plain-password-1e88", StringComparison.Ordinal));
    }

    /// <summary>S2-7: a second load in the same process makes no second attempt.</summary>
    [Fact]
    public void S2_7_a_second_load_in_the_same_process_makes_no_second_attempt()
    {
        WritePlainNotificationFile("s2-7-plain-password-77d2");
        NotificationChannelService svc;
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(Denied))
            svc = LoadNotificationStore(NullLogger<NotificationChannelService>.Instance);
        Assert.Equal("s2-7-plain-password-77d2", StoredSmtpPassword(NotificationPath));

        Reload(svc);

        Assert.Equal("s2-7-plain-password-77d2", StoredSmtpPassword(NotificationPath));
    }

    /// <summary>S2-8: no file: nothing is written and nothing is logged about sealing.</summary>
    [Fact]
    public void S2_8_an_absent_file_is_not_written_and_nothing_is_logged()
    {
        var log = new StoredSecretCensusTests.LineLogger<NotificationChannelService>();
        LoadNotificationStore(log);

        foreach (var l in log.Lines) _out.WriteLine("LOG " + l);
        Assert.False(File.Exists(NotificationPath));
        Assert.DoesNotContain(log.Lines, l => l.Contains("plain text", StringComparison.Ordinal));
    }
}
