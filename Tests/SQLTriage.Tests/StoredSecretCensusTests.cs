/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (I-S, lane bundle-alert-channels-and-sealed-secrets, member S1): no config store keeps a secret in plain
/// text on disk. Every stored secret field is sealed at save, whoever wrote it.
///
/// <para><b>How, from STRUCTURE.</b> (a) CLASSIFICATION: reflection walks every config type reachable from each WALKED
/// store root (<see cref="WalkedRoots"/>) through its class-typed properties; every public <c>string</c> and
/// <c>List&lt;string&gt;</c> property on those types carries <see cref="StoredSecretAttribute"/> or sits in
/// <see cref="NotSecret"/> with its reason, and a property of any other shape the sealer cannot walk goes red. (b)
/// BEHAVIOUR: for each walked root, a plain value is put in every marked property (found by THIS census's own walk, not
/// the sealer's), the store's real save path writes it, and the file is read back: every marked field is sealed and
/// decrypts to what was put in, and no plain value appears in the file's bytes. (c) every product type declaring a
/// <see cref="StoredSecretAttribute"/> property is reachable from a walked root, so a mark on an unregistered type goes
/// red. <see cref="NotWalked"/> names the three stores this census does not walk, each with its reason and its own
/// guard. The load-time half of I-S is StoredSecretResealAtLoadTests.</para>
///
/// <para><b>Blind spots, declared.</b> A secret held outside a string property (a byte array, a dictionary) is not
/// classified: the walk refuses such a property as unclassifiable rather than passing it. A store whose config is not a
/// typed object (the Azure blob export's appsettings.json section) cannot be walked and is a <see cref="NotWalked"/>
/// row. Pins no number: every assertion is a set, a presence or an emptiness.</para>
/// </summary>
public sealed class StoredSecretCensusTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stored-secret-census-" + Guid.NewGuid().ToString("N"));

    public StoredSecretCensusTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── The store table ──────────────────────────────────────────────────────────────────────────

    /// <summary>The WALKED store roots (ruling R-H5): a typed config object, saved whole through one chokepoint.</summary>
    internal static readonly (Type Root, string Store, string SavedBy)[] WalkedRoots =
    {
        (typeof(NotificationChannelConfig), "notification channels", "NotificationChannelService.SaveConfig (via UpdateConfig)"),
        (typeof(RbacConfig), "RBAC", "RbacService.UpdateConfig (UpdateConfigCore)"),
    };

    /// <summary>
    /// Stores that hold a stored secret and are NOT walked here, each with the reason and the guards that hold it
    /// instead (ruling R-H5). At least one guard per row must be compiled in this profile.
    /// </summary>
    internal static readonly (string Store, string Why, string[] Guards)[] NotWalked =
    {
        ("connections",
            "a LIST of ServerConnection, not a config root; Password is sealed by ServerConnection.SetPassword at every "
            + "write and migrated at load by ServerConnectionManager.LoadConnections (PersistMigratedPasswords)",
            new[] { "CredentialProtectionCallerCensusTests", "ConnectionStoreLegacyPlaintextMigrationTests" }),
        ("portal intake SAS (covers the enrolment SAS)",
            "PortalLocalSettings.DailyIntakeSasProtected is sealed by PortalPublishRunner.ProtectIntakeSas and re-sealed at "
            + "load by ReprotectPlaintextIntakeSasOncePerProcess; the enrolment SAS is stored through the same seam",
            new[] { "IntakeSasCredentialTests", "CredentialProtectionCallerCensusTests" }),
        ("Azure blob export",
            "an untyped appsettings.json section (AzureBlobExport:ConnectionString, SasToken), so there is no config type "
            + "to walk; sealed by AzureBlobExportService.SaveToConfig and re-sealed at load by ResealFileCredentials "
            + "(called from LoadConfiguration), which rewrites only those two keys",
            new[] { "StoredSecretResealAtLoadTests", "AzureBlobExportSecretTwinTests", "CredentialProtectionCallerCensusTests" }),
    };

    /// <summary>
    /// Every public string or <c>List&lt;string&gt;</c> property on a walked config type that is NOT a stored secret,
    /// keyed <c>Type.Property</c>, with the reason. A key that no longer exists goes red (stale), and so does a key that
    /// also carries the mark (a contradiction).
    /// </summary>
    internal static readonly Dictionary<string, string> NotSecret = new(StringComparer.Ordinal)
    {
        ["SmtpChannelConfig.Host"] = "the SMTP server's name, shown on the page; addresses a server, grants nothing",
        ["SmtpChannelConfig.Username"] = "the SMTP sign-in name; it identifies an account and is useless without the sealed Password",
        ["SmtpChannelConfig.FromAddress"] = "the sender address printed on every email",
        ["SmtpChannelConfig.FromName"] = "the sender display name printed on every email",
        ["SmtpChannelConfig.ReplyToAddress"] = "the reply-to address printed on every email",
        ["SmtpChannelConfig.ToAddresses"] = "recipient addresses printed on every email",
        ["SmtpChannelConfig.MinimumSeverity"] = "a routing setting: info, warning or critical",
        ["SmtpChannelConfig.TenantId"] = "the Azure AD tenant id; public, discoverable from the tenant's domain",
        ["SmtpChannelConfig.ClientId"] = "the app registration's client id; public, useless without the sealed ClientSecret",
        ["TeamsWebhookChannelConfig.MinimumSeverity"] = "a routing setting: info, warning or critical",
        ["SlackChannelConfig.Channel"] = "the Slack channel name the post goes to",
        ["SlackChannelConfig.Username"] = "the display name Slack shows on the post",
        ["SlackChannelConfig.MinimumSeverity"] = "a routing setting: info, warning or critical",
        ["WebhookChannelConfig.MinimumSeverity"] = "a routing setting: info, warning or critical",
        ["PagerDutyChannelConfig.MinimumSeverity"] = "a routing setting: warning or critical",
        ["ServiceNowChannelConfig.InstanceUrl"] = "the ServiceNow instance address; addresses a server, grants nothing (the credentials are sealed)",
        ["ServiceNowChannelConfig.Table"] = "the table incidents are written to",
        ["ServiceNowChannelConfig.AssignmentGroup"] = "the assignment group written on each incident",
        ["ServiceNowChannelConfig.CallerId"] = "the caller written on each incident",
        ["ServiceNowChannelConfig.MinimumSeverity"] = "a routing setting: warning or critical",
        ["WhatsAppChannelConfig.PhoneNumberId"] = "the sending number's id in the Meta dashboard; useless without the sealed AccessToken",
        ["WhatsAppChannelConfig.RecipientNumbers"] = "the phone numbers alerts are sent to",
        ["WhatsAppChannelConfig.TemplateName"] = "the pre-approved message template's name",
        ["WhatsAppChannelConfig.TemplateLanguage"] = "the template's language code",
        ["WhatsAppChannelConfig.MinimumSeverity"] = "a routing setting: warning or critical",
        ["AlertTimeWindow.StartTime"] = "a time of day for the alert window",
        ["AlertTimeWindow.EndTime"] = "a time of day for the alert window",
        ["RbacConfig.DefaultRole"] = "the role name a new user gets",
        ["OAuthProviderConfig.ClientId"] = "the OAuth client id; public, sent in every sign-in redirect",
        ["OAuthProviderConfig.AllowedDomain"] = "the email domain allowed to sign in",
        ["WindowsAuthConfig.AllowedDomains"] = "the Windows domain or machine names allowed to sign in",
    };

    // ── (a) Classification ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_string_property_of_every_walked_config_type_is_a_stored_secret_or_says_why_not()
    {
        var unwalkable = new List<string>();
        var types = WalkedRoots.SelectMany(r => Census.Reachable(r.Root, unwalkable)).Distinct().ToList();
        foreach (var r in WalkedRoots) _out.WriteLine($"ROOT {r.Root.Name} ({r.Store}), saved by {r.SavedBy}");
        foreach (var t in types) _out.WriteLine("REACHABLE " + t.FullName);

        types.Should_Contain(typeof(SmtpChannelConfig), "the walk must reach the SMTP config through NotificationChannelConfig.Smtp");
        types.Should_Contain(typeof(OAuthProviderConfig), "the walk must reach the OAuth provider config through RbacConfig.Google");

        var result = Census.Classify(types, NotSecret);
        foreach (var s in result.Secrets) _out.WriteLine("SECRET " + s);
        foreach (var s in result.Declared) _out.WriteLine("NOT SECRET " + s);
        result.Secrets.Should_NotBeEmpty("the walked config types carry stored secrets, so finding no [StoredSecret] mark means the walk is blind");

        Assert.True(unwalkable.Count == 0,
            "these properties of walked config types have a shape the sealer cannot walk (a collection of objects, a "
            + "dictionary, an array): " + string.Join(" | ", unwalkable) + ". WHAT TO CHECK: whether a secret can be held "
            + "there; if not, make it a string, a List<string> or a nested config object, or teach StoredSecretSealer to walk it.");
        Assert.True(result.Unclassified.Count == 0,
            "these public string properties of a walked config type are neither [StoredSecret] nor in this census's "
            + "not-secret table: " + string.Join(" | ", result.Unclassified) + ". WHAT TO CHECK, for each: can it hold a "
            + "password, token, key, webhook URL or a header? Then mark it [StoredSecret] (the sealer seals it at every save "
            + "and the first load). If not, add it to NotSecret with the reason.");
        Assert.True(result.Contradictions.Count == 0,
            "these properties carry [StoredSecret] AND sit in the not-secret table: " + string.Join(" | ", result.Contradictions)
            + ". WHAT TO CHECK: which is true, and delete the other.");
        Assert.True(result.Misshapen.Count == 0,
            "these [StoredSecret] properties are not a publicly settable string, so the sealer cannot seal them: "
            + string.Join(" | ", result.Misshapen) + ".");
        Assert.True(result.Stale.Count == 0,
            "these not-secret entries name no property on a walked config type: " + string.Join(" | ", result.Stale)
            + ". WHAT TO CHECK: whether the property was renamed (classify the new name) or removed (delete the entry).");
    }

    /// <summary>S1-7, the instrument's control: an unclassified string on a walked type is found, a marked one is not.</summary>
    [Fact]
    public void The_classification_flags_an_unclassified_string_and_a_mark_outside_every_root()
    {
        var unwalkable = new List<string>();
        var types = Census.Reachable(typeof(SpecimenRoot), unwalkable);
        var result = Census.Classify(types, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SpecimenChannel.Host"] = "specimen: declared not secret",
            ["SpecimenChannel.Gone"] = "specimen: a stale entry",
        });
        _out.WriteLine("SPECIMEN unclassified: " + string.Join(", ", result.Unclassified));
        Assert.Contains("SpecimenChannel.Unclassified", result.Unclassified);
        Assert.DoesNotContain("SpecimenChannel.Token", result.Unclassified);
        Assert.DoesNotContain("SpecimenChannel.Host", result.Unclassified);
        Assert.Contains("SpecimenChannel.Token", result.Secrets);
        Assert.Contains("SpecimenChannel.Gone", result.Stale);
        Assert.Contains(unwalkable, u => u.StartsWith("SpecimenChannel.Bag", StringComparison.Ordinal));

        var outside = Census.MarkedOutside(new[] { typeof(SpecimenChannel), typeof(SpecimenOrphan) }, types.ToHashSet());
        Assert.Contains(typeof(SpecimenOrphan).FullName!, outside);
        Assert.DoesNotContain(typeof(SpecimenChannel).FullName!, outside);
    }

    // ── (c) Every mark is on a walked type ──────────────────────────────────────────────────────

    [Fact]
    public void Every_type_declaring_a_stored_secret_is_reachable_from_a_walked_root()
    {
        var reachable = WalkedRoots.SelectMany(r => Census.Reachable(r.Root, new List<string>())).ToHashSet();
        var product = typeof(StoredSecretAttribute).Assembly;
        Type[] all;
        try { all = product.GetTypes(); }
        catch (ReflectionTypeLoadException e) { all = e.Types.Where(t => t != null).Select(t => t!).ToArray(); }
        var marked = all.Where(Census.DeclaresAMark).ToList();
        foreach (var t in marked) _out.WriteLine("DECLARES [StoredSecret] " + t.FullName);
        Assert.True(marked.Count > 0, "the product declares [StoredSecret] properties, so finding none means the scan is blind");

        var outside = Census.MarkedOutside(all, reachable);
        Assert.True(outside.Count == 0,
            "these product types declare a [StoredSecret] property and no walked store root reaches them: "
            + string.Join(" | ", outside) + ". A mark there is sealed by nothing this census proves. WHAT TO CHECK: which "
            + "store saves the type; add its root to WalkedRoots (with a behaviour proof below), or, for an untyped store, "
            + "a NotWalked row with its own guard.");
    }

    [Fact]
    public void Every_store_this_census_does_not_walk_names_its_reason_and_a_compiled_guard()
    {
        var testTypes = typeof(StoredSecretCensusTests).Assembly.GetTypes().Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (store, why, guards) in NotWalked)
        {
            Assert.False(string.IsNullOrWhiteSpace(why), $"NOT WALKED row '{store}' needs its reason");
            var present = guards.Where(testTypes.Contains).ToList();
            foreach (var g in guards.Except(present)) _out.WriteLine($"NOT COMPILED IN THIS PROFILE: {store} guard {g}");
            _out.WriteLine($"NOT WALKED {store}: {why}. Guards compiled: {string.Join(", ", present)}");
            Assert.True(present.Count > 0, $"NOT WALKED row '{store}' names guards [{string.Join(", ", guards)}] and none "
                + "is compiled in this profile, so nothing here holds that store's secrets.");
        }
    }

    // ── (b) Behaviour through each store's real save path ──────────────────────────────────────

    [Fact]
    public void Every_stored_secret_of_the_notification_store_is_sealed_on_disk_after_a_save()
    {
        var config = new NotificationChannelConfig();
        var planted = Census.PlantPlainSecrets(config, "notif");
        _out.WriteLine("PLANTED " + string.Join(", ", planted.Keys));
        Assert.Contains("Smtp.ClientSecret", planted.Keys);
        Assert.Contains("Webhook.CustomHeaders", planted.Keys);

        var store = NotificationStore(_dir);
        Assert.Equal(StoreWriteOutcome.Saved, store.UpdateConfig(config));
        AssertSealedOnDisk(Path.Combine(_dir, "notification-channels.json"), typeof(NotificationChannelConfig), planted);
    }

    [Fact]
    public void Every_stored_secret_of_the_rbac_store_is_sealed_on_disk_after_a_save()
    {
        var config = new RbacConfig();
        var planted = Census.PlantPlainSecrets(config, "rbac");
        _out.WriteLine("PLANTED " + string.Join(", ", planted.Keys));
        Assert.Contains("Google.ClientSecret", planted.Keys);
        Assert.Contains("Microsoft.ClientSecret", planted.Keys);

        var configPath = Path.Combine(_dir, "rbac-config.json");
        var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(_dir, "rbac-users.json"));
        Assert.Equal(StoreWriteOutcome.Saved, rbac.UpdateConfig(config, "stored-secret-census"));
        AssertSealedOnDisk(configPath, typeof(RbacConfig), planted);
    }

    private void AssertSealedOnDisk(string path, Type root, IReadOnlyDictionary<string, string> planted)
    {
        var bytes = File.ReadAllText(path, Encoding.UTF8);
        var leaked = planted.Where(p => bytes.Contains(p.Value, StringComparison.Ordinal)).Select(p => p.Key).ToList();
        var back = JsonSerializer.Deserialize(bytes, root)!;
        var onDisk = Census.MarkedValues(back);
        var notSealed = planted.Keys.Where(k => !onDisk.TryGetValue(k, out var v) || !CredentialProtector.IsEncrypted(v)).ToList();
        var wrong = planted.Where(p => onDisk.TryGetValue(p.Key, out var v) && CredentialProtector.IsEncrypted(v)
                                       && CredentialProtector.Decrypt(v) != p.Value).Select(p => p.Key).ToList();
        foreach (var k in planted.Keys)
            _out.WriteLine($"ON DISK {k}: sealed={(onDisk.TryGetValue(k, out var v) && CredentialProtector.IsEncrypted(v))}");
        Assert.True(leaked.Count == 0, "these stored secrets appear in plain text in " + Path.GetFileName(path) + ": "
            + string.Join(", ", leaked) + ". WHAT TO CHECK: that the store's save path calls StoredSecretSealer.Seal on the "
            + "whole config, and that the sealer walks nested config objects.");
        Assert.True(notSealed.Count == 0, "these [StoredSecret] fields are not sealed on disk: " + string.Join(", ", notSealed));
        Assert.True(wrong.Count == 0, "these sealed fields do not decrypt to the value saved: " + string.Join(", ", wrong));
    }

    // ── The S1 rows through SaveConfig (not the page) ───────────────────────────────────────────

    /// <summary>S1-1. RED on the base: only the page sealed ClientSecret, and SaveConfig wrote it as given.</summary>
    [Fact]
    public void S1_1_a_plain_smtp_client_secret_saved_through_SaveConfig_is_sealed_on_disk()
    {
        const string plain = "s1-1-plain-client-secret-7f3a";
        var config = new NotificationChannelConfig();
        config.Smtp.ClientSecret = plain;
        var store = NotificationStore(_dir);
        Assert.Equal(StoreWriteOutcome.Saved, store.UpdateConfig(config));

        var text = File.ReadAllText(Path.Combine(_dir, "notification-channels.json"));
        var stored = SmtpField(text, "clientSecret");
        _out.WriteLine($"S1-1 stored clientSecret sealed={CredentialProtector.IsEncrypted(stored)}, plain bytes present={text.Contains(plain, StringComparison.Ordinal)}");
        Assert.DoesNotContain(plain, text, StringComparison.Ordinal);
        Assert.True(CredentialProtector.IsEncrypted(stored), "Smtp.ClientSecret must be stored sealed whoever saved it");
        Assert.Equal(plain, CredentialProtector.Decrypt(stored));
    }

    /// <summary>S1-2 (no double seal) and S1-3 (empty and null stay so).</summary>
    [Fact]
    public void S1_2_and_S1_3_a_sealed_value_is_not_sealed_again_and_an_empty_one_stays_empty()
    {
        var sealedSecret = CredentialProtector.Encrypt("s1-2-already-sealed");
        var config = new NotificationChannelConfig();
        config.Smtp.ClientSecret = sealedSecret;
        config.Smtp.Password = "";
        config.Webhook.AuthToken = null!;
        var store = NotificationStore(_dir);
        Assert.Equal(StoreWriteOutcome.Saved, store.UpdateConfig(config));

        var text = File.ReadAllText(Path.Combine(_dir, "notification-channels.json"));
        Assert.Equal(sealedSecret, SmtpField(text, "clientSecret"));
        Assert.Equal("", SmtpField(text, "password"));
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("webhook").GetProperty("authToken").ValueKind);
    }

    /// <summary>S1-4: CustomHeaders sealed whole, and the send path still adds both headers.</summary>
    [Fact]
    public async Task S1_4_custom_headers_are_sealed_whole_and_the_webhook_still_sends_both()
    {
        const string headers = "Authorization=Bearer s1-4-token-91c2\nX-Trace=s1-4-trace-55e0";
        var config = new NotificationChannelConfig();
        config.Webhook.Enabled = true;
        config.Webhook.Url = "https://hooks.example.invalid/s1-4";
        config.Webhook.CustomHeaders = headers;
        var store = NotificationStore(_dir);
        var handler = new HeaderCapturingHandler();
        Repoint(store, "_httpClient", new HttpClient(handler));
        Assert.Equal(StoreWriteOutcome.Saved, store.UpdateConfig(config));

        var text = File.ReadAllText(Path.Combine(_dir, "notification-channels.json"));
        using (var doc = JsonDocument.Parse(text))
        {
            var stored = doc.RootElement.GetProperty("webhook").GetProperty("customHeaders").GetString();
            Assert.True(CredentialProtector.IsEncrypted(stored), "CustomHeaders is stored sealed, as one string");
            Assert.Equal(headers, CredentialProtector.Decrypt(stored));
        }
        Assert.DoesNotContain("s1-4-token-91c2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("s1-4-trace-55e0", text, StringComparison.Ordinal);

        var (ok, _) = await store.TestWebhookAsync();
        var sent = Assert.Single(handler.Requests);
        _out.WriteLine("S1-4 sent headers: " + string.Join(", ", sent.Keys));
        Assert.True(ok);
        Assert.Equal("Bearer s1-4-token-91c2", sent["Authorization"]);
        Assert.Equal("s1-4-trace-55e0", sent["X-Trace"]);
    }

    /// <summary>S1-6: one value cannot be protected, so the save is refused, the file is unchanged and the log names the field only.</summary>
    [Fact]
    public void S1_6_a_value_that_cannot_be_protected_refuses_the_save_and_the_log_names_the_field_not_the_value()
    {
        var log = new LineLogger<NotificationChannelService>();
        var store = NotificationStore(_dir, log);
        var first = new NotificationChannelConfig();
        first.Smtp.Password = "s1-6-first-password";
        Assert.Equal(StoreWriteOutcome.Saved, store.UpdateConfig(first));
        var path = Path.Combine(_dir, "notification-channels.json");
        var before = File.ReadAllBytes(path);

        // Every value already sealed except one, so only that one reaches the (failing) protection.
        var second = new NotificationChannelConfig();
        second.Smtp.Password = CredentialProtector.Encrypt("s1-6-second-password");
        second.Webhook.CustomHeaders = "X-Api-Key=s1-6-unprotectable-3d9b";
        StoreWriteOutcome outcome;
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(_ => throw new UnauthorizedAccessException("specimen: key denied")))
            outcome = store.UpdateConfig(second);

        var lines = log.Lines.ToList();
        foreach (var l in lines) _out.WriteLine("LOG " + l);
        Assert.Equal(StoreWriteOutcome.RefusedValueNotProtectable, outcome);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Contains(lines, l => l.Contains("Webhook.CustomHeaders", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("s1-6-unprotectable-3d9b", StringComparison.Ordinal));
        Assert.Equal("s1-6-first-password", CredentialProtector.Decrypt(store.Config.Smtp.Password));
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────

    private static string? SmtpField(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("smtp").GetProperty(name).GetString();
    }

    private static NotificationChannelService NotificationStore(string dir, ILogger<NotificationChannelService>? log = null)
    {
        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(dir, "alert-templates.json"));
        var svc = new NotificationChannelService(log ?? NullLogger<NotificationChannelService>.Instance, templates);
        Repoint(svc, "_configFilePath", Path.Combine(dir, "notification-channels.json"));
        var load = typeof(NotificationChannelService).GetMethod("LoadConfig", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(load);
        load!.Invoke(svc, null);
        return svc;
    }

    private static void Repoint(object target, string field, object value)
    {
        var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(f);
        f!.SetValue(target, value);
    }

    private sealed class HeaderCapturingHandler : HttpMessageHandler
    {
        private readonly List<Dictionary<string, string>> _requests = new();
        public List<Dictionary<string, string>> Requests { get { lock (_requests) return _requests.ToList(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            lock (_requests) _requests.Add(headers);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }

    internal sealed class LineLogger<T> : ILogger<T>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(logLevel + " " + formatter(state, exception));
    }

    // ── Specimens for the instrument's control. Never saved; only their shape is read. ─────────

    public sealed class SpecimenRoot
    {
        public SpecimenChannel Channel { get; set; } = new();
    }

    public sealed class SpecimenChannel
    {
        [StoredSecret] public string Token { get; set; } = "";
        public string Host { get; set; } = "";
        public string Unclassified { get; set; } = "";
        public List<SpecimenOrphan> Bag { get; set; } = new();
    }

    public sealed class SpecimenOrphan
    {
        [StoredSecret] public string Key { get; set; } = "";
    }

    // ── The census's own walk (deliberately NOT the sealer's, so a sealer that stops walking is caught) ──

    internal static class Census
    {
        internal sealed record Classification(List<string> Secrets, List<string> Declared, List<string> Unclassified,
                                              List<string> Contradictions, List<string> Misshapen, List<string> Stale);

        private static IEnumerable<PropertyInfo> Props(Type t) =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
             .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
             .OrderBy(p => p.MetadataToken);

        private static bool IsStringLike(Type t) => t == typeof(string) || t == typeof(List<string>);

        private static bool IsScalar(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u.IsPrimitive || u.IsEnum || u == typeof(decimal) || u == typeof(DateTime) || u == typeof(DateTimeOffset)
                || u == typeof(TimeSpan) || u == typeof(Guid);
        }

        /// <summary>A nested config object, read from the type: a class that is not a string and not a collection.</summary>
        private static bool IsConfigObject(Type t) => t.IsClass && t != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(t);

        /// <summary>Every config type reachable from <paramref name="root"/> through class-typed properties, root included.</summary>
        internal static List<Type> Reachable(Type root, List<string> unwalkable)
        {
            var seen = new List<Type>();
            var queue = new Queue<Type>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var t = queue.Dequeue();
                if (seen.Contains(t)) continue;
                seen.Add(t);
                foreach (var p in Props(t))
                {
                    var pt = p.PropertyType;
                    if (IsStringLike(pt) || IsScalar(pt)) continue;
                    if (IsConfigObject(pt)) { queue.Enqueue(pt); continue; }
                    unwalkable.Add($"{t.Name}.{p.Name} ({pt.Name})");
                }
            }
            return seen;
        }

        internal static Classification Classify(IEnumerable<Type> types, IReadOnlyDictionary<string, string> notSecret)
        {
            var r = new Classification(new(), new(), new(), new(), new(), new());
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in types)
                foreach (var p in Props(t))
                {
                    var key = t.Name + "." + p.Name;
                    var marked = p.IsDefined(typeof(StoredSecretAttribute), inherit: true);
                    if (marked && (p.PropertyType != typeof(string) || p.SetMethod?.IsPublic != true)) r.Misshapen.Add(key);
                    if (!IsStringLike(p.PropertyType)) continue;
                    seenKeys.Add(key);
                    var declared = notSecret.ContainsKey(key);
                    if (marked && declared) r.Contradictions.Add(key);
                    else if (marked) r.Secrets.Add(key);
                    else if (declared) r.Declared.Add(key);
                    else r.Unclassified.Add(key);
                }
            r.Stale.AddRange(notSecret.Keys.Where(k => !seenKeys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal));
            return r;
        }

        internal static bool DeclaresAMark(Type t)
        {
            try
            {
                return t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Any(p => p.IsDefined(typeof(StoredSecretAttribute), inherit: false));
            }
            catch (Exception ex) when (ex is TypeLoadException or FileNotFoundException) { return false; }
        }

        internal static List<string> MarkedOutside(IEnumerable<Type> candidates, ISet<Type> reachable) =>
            candidates.Where(DeclaresAMark).Where(t => !reachable.Contains(t) && !reachable.Any(r => t.IsAssignableFrom(r)))
                      .Select(t => t.FullName ?? t.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Puts a distinct plain value in every [StoredSecret] property under <paramref name="root"/>, creating a nested
        /// config object where one is null, and returns path -> value. Its own walk, by type, through every class-typed
        /// property (settable or not), so a nested object the sealer skipped still gets a value.
        /// </summary>
        internal static Dictionary<string, string> PlantPlainSecrets(object root, string tag)
        {
            var planted = new Dictionary<string, string>(StringComparer.Ordinal);
            Plant(root, "", tag, planted, 0);
            return planted;
        }

        private static void Plant(object node, string prefix, string tag, Dictionary<string, string> planted, int depth)
        {
            foreach (var p in Props(node.GetType()))
            {
                var path = prefix + p.Name;
                if (p.IsDefined(typeof(StoredSecretAttribute), inherit: true) && p.PropertyType == typeof(string) && p.CanWrite)
                {
                    var value = $"plain-{tag}-{path.Replace('.', '-')}-{Guid.NewGuid():N}".ToLowerInvariant();
                    p.SetValue(node, value);
                    planted[path] = value;
                }
                else if (IsConfigObject(p.PropertyType) && depth < 8)
                {
                    var child = p.GetValue(node);
                    if (child == null && p.CanWrite)
                    {
                        child = Activator.CreateInstance(p.PropertyType);
                        p.SetValue(node, child);
                    }
                    if (child != null) Plant(child, path + ".", tag, planted, depth + 1);
                }
            }
        }

        /// <summary>path -> value of every [StoredSecret] property under <paramref name="root"/>, by this census's own walk.</summary>
        internal static Dictionary<string, string?> MarkedValues(object root)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            Read(root, "", values, 0);
            return values;
        }

        private static void Read(object node, string prefix, Dictionary<string, string?> values, int depth)
        {
            foreach (var p in Props(node.GetType()))
            {
                var path = prefix + p.Name;
                if (p.IsDefined(typeof(StoredSecretAttribute), inherit: true) && p.PropertyType == typeof(string))
                    values[path] = (string?)p.GetValue(node);
                else if (IsConfigObject(p.PropertyType) && depth < 8 && p.GetValue(node) is { } child)
                    Read(child, path + ".", values, depth + 1);
            }
        }
    }
}

/// <summary>Two assertion helpers with a reason, kept local so this census carries no FluentAssertions dependency.</summary>
internal static class StoredSecretCensusAssert
{
    internal static void Should_Contain(this List<Type> types, Type expected, string because) =>
        Assert.True(types.Contains(expected), because + ". Reached: " + string.Join(", ", types.Select(t => t.Name)));

    internal static void Should_NotBeEmpty(this List<string> items, string because) => Assert.True(items.Count > 0, because);
}
