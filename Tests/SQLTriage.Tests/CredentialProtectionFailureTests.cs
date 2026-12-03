/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// secret with an empty or unreadable value because protection failed, and no code path writes a
/// credential under DPAPI CurrentUser.
///
/// <para>Every test drives the primary protection to fail through the seam
/// (<see cref="CredentialProtector.EncryptWith"/> or
/// <see cref="CredentialProtector.OverridePrimaryForThisAsyncFlow"/>), NEVER through the test host's
/// <c>config/.credential-key</c>, which is process-global: rotating it once turned a green run red
/// (CredentialProtectorKeyPostureTests). The OLD behaviour, recorded before the arms were closed at the
/// same seam, was an "enc:" (CurrentUser) value in every one of the first five cases below
/// (<c>C:/temp/sw2f/stageB/old/</c>). Which callers exist is <c>CredentialProtectionCallerCensusTests</c>'
/// job; this class pins what they DO.</para>
/// </summary>
public sealed class CredentialProtectionFailureTests
{
    private readonly ITestOutputHelper _out;
    public CredentialProtectionFailureTests(ITestOutputHelper output) => _out = output;

    private static readonly Func<string, string> KeyRefused =
        _ => throw new KeyAsideRefusedException("specimen: the credential key was deliberately not replaced");
    private static readonly Func<string, string> AccessDenied =
        _ => throw new UnauthorizedAccessException("specimen: access to the credential key is denied");

    private static string Prefix(string? v) => v == null ? "(null)" : v.Length <= 4 ? "'" + v + "'" : v.Substring(0, 4);

    // ── The two arms ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Arm_one_key_refused_throws_and_produces_nothing()
    {
        var ex = Assert.Throws<CredentialProtectionException>(() => CredentialProtector.EncryptWith("S3cret-arm-one", KeyRefused));
        _out.WriteLine("NEW arm one (KeyAsideRefusedException): threw " + ex.GetType().Name + ": " + ex.Message);
        Assert.IsType<KeyAsideRefusedException>(ex.InnerException);
        Assert.Contains("Nothing was saved", ex.Message);
        Assert.DoesNotContain("S3cret-arm-one", ex.Message);
    }

    [Fact]
    public void Arm_two_access_denied_throws_and_produces_nothing()
    {
        var ex = Assert.Throws<CredentialProtectionException>(() => CredentialProtector.EncryptWith("S3cret-arm-two", AccessDenied));
        _out.WriteLine("NEW arm two (UnauthorizedAccessException): threw " + ex.GetType().Name + ": " + ex.Message);
        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
        Assert.Contains("Nothing was saved", ex.Message);
        Assert.DoesNotContain("S3cret-arm-two", ex.Message);
    }

    [Fact]
    public void The_real_primary_still_produces_aes()
    {
        var value = CredentialProtector.Encrypt("still-works");
        _out.WriteLine("NEW real primary: prefix " + Prefix(value));
        Assert.StartsWith("aes:", value);
        Assert.Equal("still-works", CredentialProtector.Decrypt(value));
    }

    // ── What the stores keep ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void SetPassword_with_protection_failing_keeps_the_password_it_had()
    {
        var conn = new ServerConnection();
        conn.SetPassword("old-password");
        var before = conn.Password;
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
            Assert.Throws<CredentialProtectionException>(() => conn.SetPassword("new-password"));
        _out.WriteLine("NEW SetPassword: before " + Prefix(before) + ", after " + Prefix(conn.Password) + ", unchanged " + (before == conn.Password));
        Assert.Equal(before, conn.Password);
        Assert.Equal("old-password", conn.GetDecryptedPassword());
    }

    /// <summary>
    /// THE CASE THAT HAD TO BE PROVED (ConnectionManager's load-time migration). Its catch could never
    /// fire before this lane, because Encrypt never threw: the legacy plaintext became "enc:" (measured
    /// in step 1) or "", and the next save wrote that over the password.
    /// </summary>
    [Fact]
    public void Connection_store_migration_with_protection_failing_keeps_the_legacy_plaintext()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "server-connections.json");
            var legacy = new List<ServerConnection>
            {
                new() { Id = "mig-1", ServerNames = "mig.invalid", UseWindowsAuthentication = false,
                        Username = "mig_login", Password = "Legacy-Plain-P@ss" },
            };
            File.WriteAllText(path, JsonSerializer.Serialize(legacy));
            var bytesBefore = File.ReadAllBytes(path);

            string? kept;
            using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
            {
                var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, path);
                kept = manager.GetConnections()[0].Password;
            }
            _out.WriteLine("NEW migration: legacy plaintext kept " + (kept == "Legacy-Plain-P@ss") + ", prefix " + Prefix(kept));
            Assert.Equal("Legacy-Plain-P@ss", kept);
            Assert.Equal(bytesBefore, File.ReadAllBytes(path));

            // And with protection working again, the same load migrates it exactly once.
            var healed = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, path);
            var migrated = healed.GetConnections()[0];
            _out.WriteLine("NEW migration, protection working: prefix " + Prefix(migrated.Password));
            Assert.StartsWith("aes:", migrated.Password);
            Assert.Equal("Legacy-Plain-P@ss", migrated.GetDecryptedPassword());
        }
        finally { DeleteQuietly(dir); }
    }

    [Fact]
    public void Rbac_secret_save_with_protection_failing_is_refused_and_the_file_is_unchanged()
    {
        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "rbac-config.json");
            var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(dir, "rbac-users.json"));
            var first = new RbacConfig();
            first.Google.ClientSecret = "google-secret-one";
            Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateConfig(first, "test-actor"));
            var bytesAfterFirst = File.ReadAllBytes(configPath);

            var second = new RbacConfig();
            second.Google.ClientSecret = "google-secret-two";
            StoreWriteOutcome secondOutcome;
            using (CredentialProtector.OverridePrimaryForThisAsyncFlow(KeyRefused))
                secondOutcome = rbac.UpdateConfig(second, "test-actor");

            var stored = StoredGoogleSecret(configPath);
            _out.WriteLine($"NEW RBAC: second save {secondOutcome}, file unchanged {BytesEqual(bytesAfterFirst, File.ReadAllBytes(configPath))}, stored prefix {Prefix(stored)}");
            Assert.Equal(StoreWriteOutcome.RefusedValueNotProtectable, secondOutcome);
            Assert.Equal(bytesAfterFirst, File.ReadAllBytes(configPath));
            Assert.Equal("google-secret-one", CredentialProtector.Decrypt(stored));
            Assert.Equal("google-secret-one", CredentialProtector.Decrypt(rbac.Config.Google.ClientSecret));
        }
        finally { DeleteQuietly(dir); }
    }

    [Fact]
    public void A_credential_bundle_import_with_protection_failing_returns_nothing()
    {
        var source = new ServerConnection { Id = "port-1", ServerNames = "port.invalid", UseWindowsAuthentication = false, Username = "u" };
        source.SetPassword("bundle-password");
        var bundle = CredentialPorter.Export(new[] { source }, "bundle-passphrase");

        List<ServerConnection>? imported = null;
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
        {
            var ex = Assert.Throws<CredentialProtectionException>(() => imported = CredentialPorter.Import(bundle, "bundle-passphrase"));
            _out.WriteLine("NEW credential import: threw " + ex.GetType().Name + ", nothing returned " + (imported == null));
        }
        Assert.Null(imported);
    }

    /// <summary>
    /// The notification store's seal, through the ONE sealer that replaced SealForStore (lane
    /// bundle-alert-channels-and-sealed-secrets, ruling R-H6): the same three assertions, plus the refused value kept.
    /// </summary>
    [Fact]
    public void The_stored_secret_sealer_logs_and_rethrows_and_passes_protected_values_through()
    {
        static NotificationChannelConfig With(string slackUrl)
        {
            var c = new NotificationChannelConfig();
            c.Slack.WebhookUrl = slackUrl;
            return c;
        }
        var log = NullLogger.Instance;
        var alreadyProtected = CredentialProtector.Encrypt("already");
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(KeyRefused))
        {
            var plain = With("plain-webhook-url");
            Assert.Throws<CredentialProtectionException>(() => StoredSecretSealer.Seal(plain, log, "Notifications", "notification-channels.json"));
            Assert.Equal("plain-webhook-url", plain.Slack.WebhookUrl);

            var wrapped = With(alreadyProtected);
            StoredSecretSealer.Seal(wrapped, log, "Notifications", "notification-channels.json");
            Assert.Equal(alreadyProtected, wrapped.Slack.WebhookUrl);

            var empty = With("");
            StoredSecretSealer.Seal(empty, log, "Notifications", "notification-channels.json");
            Assert.Equal("", empty.Slack.WebhookUrl);
        }
        _out.WriteLine("NEW stored-secret seal: refused a plain value and kept it, passed a protected one and an empty one through unchanged");
    }

    // ── The interactive surfaces, through the real component methods ────────────────────────────

    [Fact]
    public async Task The_servers_page_save_shows_the_refusal_before_any_store_call()
    {
        var page = new SQLTriage.Pages.Servers();
        Set(page, "EditingConnection", new ServerConnection { ServerNames = "servers-page.invalid", Username = "u" });
        Set(page, "EditingAuthType", AuthenticationTypes.SqlServer);
        Set(page, "EditingPassword", "servers-page-password");

        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(KeyRefused))
            await (Task)Invoke(page, "SaveConnection")!;

        // The injected ConnectionManager is null here, so reaching UpdateConnection or AddConnection
        // would have ended in the generic catch with "Error saving connection: Object reference...".
        var status = (string?)Get(page, "StatusMessage");
        var edited = (ServerConnection)Get(page, "EditingConnection")!;
        _out.WriteLine($"NEW servers page: status '{status}', password stored {edited.Password != null}");
        Assert.Contains("Nothing was saved", status);
        Assert.DoesNotContain("Error saving connection", status);
        Assert.False((bool)Get(page, "IsSuccess")!);
        Assert.Null(edited.Password);
    }

    // ── The legacy read stays ────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_legacy_CurrentUser_value_still_decrypts()
    {
        var wrapped = ProtectedData.Protect(Encoding.UTF8.GetBytes("legacy-enc-secret"),
            Encoding.UTF8.GetBytes("SQLTriage.SQLTriage.v1"), DataProtectionScope.CurrentUser);
        var stored = "enc:" + Convert.ToBase64String(wrapped);
        var read = CredentialProtector.Decrypt(stored);
        _out.WriteLine("legacy enc: read back equal to the original: " + (read == "legacy-enc-secret"));
        Assert.Equal("legacy-enc-secret", read);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────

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

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sw2f-stageB-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteQuietly(string dir) { try { Directory.Delete(dir, true); } catch { } }

    private static bool BytesEqual(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    private static string? StoredGoogleSecret(string configPath)
    {
        static JsonElement Prop(JsonElement e, string name)
        {
            foreach (var p in e.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            throw new InvalidOperationException("no property " + name);
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        return Prop(Prop(doc.RootElement, "Google"), "ClientSecret").GetString();
    }
}
