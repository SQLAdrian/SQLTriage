/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane sweep2-sec1 stage B2: what a person SEES once a save is refused because a credential could not
/// be protected on this machine. Stage B made that refusal reachable, and
/// <see cref="CredentialProtectionFailureTests"/> pins what the stores keep. This class pins the page
/// surfaces that then report it: the Settings RBAC save and the Onboarding admin step must name the
/// protection failure (not a full disk), the Settings Azure Blob save must leave the running
/// instance holding what it held, because it now saves BEFORE it applies, and the Settings credential
/// import must say the import failed and nothing was saved (not "wrong passphrase").
///
/// <para>Failures are driven through <see cref="CredentialProtector.OverridePrimaryForThisAsyncFlow"/>,
/// NEVER through the test host's <c>config/.credential-key</c> (CredentialProtectorKeyPostureTests).
/// Every store is a temp file, except the Azure save's appsettings.json, which that service hard-codes
/// under the test host's base directory; the refusal throws before the file is looked for, and the test
/// asserts its bytes (or its absence) are unchanged.</para>
/// </summary>
public sealed class CredentialRefusalSurfaceTests
{
    private readonly ITestOutputHelper _out;
    public CredentialRefusalSurfaceTests(ITestOutputHelper output) => _out = output;

    private static readonly Func<string, string> KeyRefused =
        _ => throw new KeyAsideRefusedException("specimen: the credential key was deliberately not replaced");
    private static readonly Func<string, string> AccessDenied =
        _ => throw new UnauthorizedAccessException("specimen: access to the credential key is denied");

    [Fact]
    public void Settings_rbac_save_names_the_protection_failure_not_the_disk()
    {
        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "rbac-config.json");
            var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(dir, "rbac-users.json"));
            var first = new RbacConfig();
            first.Google.ClientSecret = "google-secret-one";
            Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateConfig(first, "test-actor"));
            var before = File.ReadAllBytes(configPath);

            var page = new SQLTriage.Pages.Settings();
            Set(page, "RbacService", rbac);
            // The save names its actor (RbacService audits it), so the rig needs a circuit.
            Set(page, "UserState", new AppUserState(HostEnvironmentInfo.Desktop, rbac,
                new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance));
            Set(page, "Configuration", new ConfigurationBuilder().Build());
            Invoke(page, "LoadRbacSettings");
            Set(page, "_rbacGoogleClientSecret", "google-secret-two");

            // SaveOAuthConfig, not SaveRbacConfig: it is the caller that prints "OAuth config saved."
            // after SaveRbacConfig returns, so it also proves that line stays suppressed.
            using (CredentialProtector.OverridePrimaryForThisAsyncFlow(KeyRefused))
                Invoke(page, "SaveOAuthConfig");

            var message = (string?)Get(page, "_rbacMessage");
            _out.WriteLine("Settings RBAC message: " + message);
            Assert.NotNull(message);
            Assert.StartsWith("Nothing was saved.", message);
            Assert.Contains("could not be encrypted on this machine", message);
            Assert.Contains(configPath, message);
            Assert.DoesNotContain("disk is full", message);
            Assert.DoesNotContain("saved.", message.Replace("Nothing was saved.", ""));
            Assert.False((bool)Get(page, "_rbacSuccess")!);
            Assert.Equal(before, File.ReadAllBytes(configPath));
        }
        finally { DeleteQuietly(dir); }
    }

    [Fact]
    public void Onboarding_names_the_protection_failure_when_local_sign_in_cannot_be_switched_on()
    {
        var dir = NewTempDir();
        try
        {
            // A client secret still in plain text on disk (a hand-edited file) is what makes the
            // onboarding step's UpdateConfig need to encrypt anything at all. Since I-S the first load
            // seals it where protection works (StoredSecretResealAtLoadTests), so the store is loaded on
            // the machine this case models: protection fails at load as it does at the save.
            var configPath = Path.Combine(dir, "rbac-config.json");
            var onDisk = new RbacConfig();
            onDisk.Google.ClientSecret = "plain-onboarding-secret";
            File.WriteAllText(configPath, JsonSerializer.Serialize(onDisk));
            var before = File.ReadAllBytes(configPath);
            RbacService rbac;
            using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
                rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(dir, "rbac-users.json"));
            Assert.False(rbac.Config.LocalPassword.Enabled);

            var state = new AppUserState(HostEnvironmentInfo.Desktop, rbac,
                new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            Assert.True(state.IsAuthorizedWithBreakGlass("settings"),
                "the rig is not authorised for settings, so CreateAdmin would return before any store call");

            var page = new SQLTriage.Pages.Onboarding();
            Set(page, "RbacService", rbac);
            Set(page, "UserState", state);
            Set(page, "_adminEmail", "admin@example.invalid");
            Set(page, "_adminPassword", "specimen-password-123");
            Set(page, "_adminPasswordConfirm", "specimen-password-123");

            using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
                Invoke(page, "CreateAdmin");

            var error = (string?)Get(page, "_adminError");
            _out.WriteLine("Onboarding error: " + error);
            Assert.NotNull(error);
            // Fix round 1: the account and its password WERE saved; only the access-control
            // configuration was not written. The old wording said "nothing was saved", which is false,
            // and used "but" (dev/VOICE_GUIDE.md sentence rules). Both are pinned so neither returns.
            Assert.StartsWith("The account was saved. Local password sign-in could not be switched on:", error);
            Assert.Contains("could not be encrypted on this machine, so that configuration was not written", error);
            Assert.DoesNotContain("nothing was saved", error);
            Assert.DoesNotContain(" but ", error);
            Assert.DoesNotContain("could not be written", error);
            Assert.DoesNotContain("Failed to create admin", error);
            Assert.Equal(0, (int)Get(page, "_step")!);
            Assert.Equal(before, File.ReadAllBytes(configPath));
        }
        finally { DeleteQuietly(dir); }
    }

    [Fact]
    public void Settings_azure_save_refused_leaves_the_running_instance_unchanged()
    {
        var service = new AzureBlobExportService(NullLogger<AzureBlobExportService>.Instance,
            new ConfigurationBuilder().Build());
        var changes = 0;
        service.OnConfigChanged += () => changes++;
        var authBefore = service.AuthMode;
        var containerBefore = service.ContainerName;
        var accountBefore = service.StorageAccountName;
        Assert.False(service.IsConfigured);

        // The path comes from the product, not from this test: naming the runtime config folder here is what
        // ShippedConfigResolutionCensusTests forbids, and it would drift from the service besides.
        var appSettings = AzureBlobExportService.ConfigFilePath;
        var appSettingsBefore = File.Exists(appSettings) ? File.ReadAllBytes(appSettings) : null;

        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", service);
        Set(page, "_azureAuthMode", "sastoken");
        Set(page, "_azureSasToken", "sv=2024-01-01&sig=specimen");
        Set(page, "_azureAccountName", "specimenaccount");
        Set(page, "_azureContainer", "specimen-container");

        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
            InvokeIgnoringUnattachedRender(page, "SaveAzureConfig");

        var result = (string?)Get(page, "_azureResult");
        _out.WriteLine($"Azure: result '{result}', configured {service.IsConfigured}, auth {service.AuthMode}, "
            + $"container {service.ContainerName}, change events {changes}, appsettings present {appSettingsBefore != null}");
        Assert.False((bool)Get(page, "_azureSuccess")!);
        Assert.NotNull(result);
        Assert.StartsWith("Failed to save: ", result);
        Assert.Contains("Nothing was saved", result);
        Assert.DoesNotContain("configuration saved", result);
        Assert.False(service.IsConfigured);
        Assert.Equal(authBefore, service.AuthMode);
        Assert.Equal(containerBefore, service.ContainerName);
        Assert.Equal(accountBefore, service.StorageAccountName);
        Assert.Equal(0, changes);
        if (appSettingsBefore == null) Assert.False(File.Exists(appSettings));
        else Assert.Equal(appSettingsBefore, File.ReadAllBytes(appSettings));

        // Specimen control: the same probes DO see a change when one is applied, so the assertions above
        // are not reading fields that nothing can move.
        service.Configure(null, "sv=2024-01-01&sig=specimen", "specimenaccount", "specimen-container");
        Assert.True(service.IsConfigured);
        Assert.Equal("sastoken", service.AuthMode);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Configure_still_splits_container_and_path_after_the_resolve_refactor()
    {
        var service = new AzureBlobExportService(NullLogger<AzureBlobExportService>.Instance,
            new ConfigurationBuilder().Build());
        service.Configure(null, null, " SpecimenAccount ", "/cont/sub/path/", "pre");
        _out.WriteLine($"container {service.ContainerName}, prefix {service.BlobPrefix}, account {service.StorageAccountName}");
        Assert.Equal("cont", service.ContainerName);
        Assert.Equal("sub/path/pre", service.BlobPrefix);

        service.Configure(null, null, null, "", null);
        Assert.Equal(AzureBlobExportService.DefaultContainerName, service.ContainerName);
        Assert.Equal("", service.BlobPrefix);
        Assert.False(service.IsConfigured);
    }

    [Fact]
    public void Settings_credential_import_refused_says_it_failed_and_nothing_was_saved()
    {
        // The bundle is built with the real protector, so its password is sealed normally. Only the
        // import's re-protection is refused.
        var source = new ServerConnection { Id = "import-1", ServerNames = "import.invalid", UseWindowsAuthentication = false, Username = "u" };
        source.SetPassword("bundle-password");
        var bundle = CredentialPorter.Export(new[] { source }, "bundle-passphrase");

        var page = new SQLTriage.Pages.Settings();
        Set(page, "_credsFileContent", bundle);
        Set(page, "_credsImportPassphrase", "bundle-passphrase");

        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
            ((System.Threading.Tasks.Task)Invoke(page, "ImportCredentials")!).GetAwaiter().GetResult();

        var message = (string?)Get(page, "_credsMessage");
        _out.WriteLine("Settings import message: " + message);
        Assert.NotNull(message);
        Assert.StartsWith("Import failed: ", message);
        Assert.Contains("could not be encrypted on this machine", message);
        Assert.Contains("Nothing was saved", message);
        Assert.DoesNotContain("passphrase", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Import complete", message);
        Assert.False((bool)Get(page, "_credsSuccess")!);
    }

    // helpers

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object? Get(object target, string name)
    {
        var t = target.GetType();
        var f = t.GetField(name, Any);
        if (f != null) return f.GetValue(target);
        var p = t.GetProperty(name, Any) ?? throw new MissingMemberException(t.Name, name);
        return p.GetValue(target);
    }

    private static void Set(object target, string name, object? value)
    {
        var t = target.GetType();
        var f = t.GetField(name, Any);
        if (f != null) { f.SetValue(target, value); return; }
        var p = t.GetProperty(name, Any) ?? throw new MissingMemberException(t.Name, name);
        p.SetValue(target, value);
    }

    private static object? Invoke(object target, string name, params object[] args)
    {
        var m = target.GetType().GetMethod(name, Any) ?? throw new MissingMethodException(target.GetType().Name, name);
        try { return m.Invoke(target, args); }
        catch (TargetInvocationException tie) when (tie.InnerException != null) { throw tie.InnerException; }
    }

    /// <summary>
    /// SaveAzureConfig ends with StateHasChanged, which throws on a component no renderer attached. That
    /// throw comes after the handler has set its result fields, so it is the only one tolerated.
    /// </summary>
    private static void InvokeIgnoringUnattachedRender(object target, string name)
    {
        try { Invoke(target, name); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("render handle", StringComparison.OrdinalIgnoreCase)) { }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sw2f-stageB2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteQuietly(string dir) { try { Directory.Delete(dir, true); } catch { } }
}
