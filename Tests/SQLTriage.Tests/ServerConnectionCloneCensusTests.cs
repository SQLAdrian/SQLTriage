/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE CLONE CENSUS (lane change-plan-4, brief R3/M5), by REFLECTION over the type, not a scan of characters: the Servers
/// page's edit dialog edits <see cref="ServerConnection.CloneForEdit"/> and <c>ServerConnectionManager.UpdateConnection</c>
/// stores it whole, so a [JsonPropertyName] property the clone does not copy is reset by every edit-save. Each property is
/// set to a non-default value; the census is RED for any that the clone does not carry and that is not in
/// <see cref="NotCopied"/> with its reason. Mutation m8 (drop XeCapture from the clone) goes RED here. Both profiles: the
/// model is always compiled.
/// <para>Lane servers-edit-save-drops-password-and-hassqlwatch: the clone now carries Password (protected form),
/// HasSqlWatch and MultiSubnetFailover, so <see cref="NotCopied"/> is empty; the save-time password rule
/// (<see cref="ServerConnection.ApplyDialogPassword"/>) is pinned below through the real manager and a reload from disk.
/// Its mutations m1-m3 (drop each copy) go RED in the census, m4-m6 in the Edit_/Add_ tests.</para>
/// </summary>
public sealed class ServerConnectionCloneCensusTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cp4-clone-" + Guid.NewGuid().ToString("N"));
    public ServerConnectionCloneCensusTests(ITestOutputHelper output) { _out = output; Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    /// <summary>The properties the edit copy deliberately leaves out, each with why. EMPTY since lane
    /// servers-edit-save-drops-password-and-hassqlwatch (it held Password, HasSqlWatch and MultiSubnetFailover, all three
    /// reset by every edit-save; MultiSubnetFailover's old reason "unread" was false: GetConnectionString sets it on the
    /// connection). Keep the mechanism: a future exclusion must be named here with its reason.</summary>
    private static readonly Dictionary<string, string> NotCopied = new(StringComparer.Ordinal)
    {
    };

    /// <summary>The properties CredentialPorter deliberately leaves out of a portable .lmcreds bundle, each with why.</summary>
    private static readonly Dictionary<string, string> PorterNotCopied = new(StringComparer.Ordinal)
    {
        [nameof(ServerConnection.TrustServerCertificateReason)] = "INV-8g (G1-05): export carries only the trust flag so an imported trust stays legacy on the target install",
        [nameof(ServerConnection.TrustServerCertificateGrantedUtc)] = "INV-8g (G1-05): operator grant timestamp is local to the originating install, never exported",
        [nameof(ServerConnection.ProfileData)] = "change-plan data-profiling consent is per-install opt-in, given again on the target install",
        [nameof(ServerConnection.XeCapture)] = "change-plan Extended Events capture consent is per-install opt-in, given again on the target install",
        [nameof(ServerConnection.PortalUrgentEvents)] = "client-portal urgent-event emission is per-install opt-in (default off on a new install)",
        [nameof(ServerConnection.IsConnected)] = "live probe state from the exporting machine, not portable configuration",
        [nameof(ServerConnection.LastConnected)] = "live probe timestamp from the exporting machine, not portable configuration",
        [nameof(ServerConnection.SuccessfulServers)] = "live probed server list from the exporting machine, not portable configuration",
    };

    internal static IEnumerable<PropertyInfo> JsonProperties() =>
        typeof(ServerConnection).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonPropertyNameAttribute>() is not null && p.CanWrite);

    internal static object NonDefault(PropertyInfo p) => p.PropertyType switch
    {
        var t when t == typeof(string) => "census-" + p.Name,
        var t when t == typeof(bool) => !(bool)p.GetValue(new ServerConnection())!,
        var t when t == typeof(int) => 4242,
        var t when t == typeof(DateTime?) => new DateTime(2026, 10, 21, 1, 2, 3, DateTimeKind.Utc),
        var t when t == typeof(List<string>) => new List<string> { "census-" + p.Name },
        var t => throw new InvalidOperationException($"the census does not know how to set {p.Name} ({t}); teach it, do not skip it"),
    };

    internal static bool Same(object? a, object? b) =>
        a is IEnumerable x && b is IEnumerable y && a is not string ? x.Cast<object>().SequenceEqual(y.Cast<object>()) : Equals(a, b);

    [Fact]
    public void Every_json_property_is_carried_by_CloneForEdit_or_named_with_a_reason()
    {
        var source = new ServerConnection();
        var props = JsonProperties().ToList();
        Assert.True(props.Count >= 20, $"liveness: reflection found {props.Count} [JsonPropertyName] properties; ServerConnection held 23 on 2026-10-21");
        foreach (var p in props) p.SetValue(source, NonDefault(p));
        var clone = source.CloneForEdit();
        var lost = new List<string>();
        foreach (var p in props)
        {
            var carried = Same(p.GetValue(source), p.GetValue(clone));
            _out.WriteLine($"{p.Name,-34} {(carried ? "copied" : NotCopied.TryGetValue(p.Name, out var why) ? "NOT COPIED: " + why : "LOST")}");
            if (!carried && !NotCopied.ContainsKey(p.Name)) lost.Add(p.Name);
            if (carried && NotCopied.ContainsKey(p.Name)) lost.Add(p.Name + " (now copied: take it off the NotCopied list)");
        }
        Assert.True(lost.Count == 0, "properties the edit copy resets on every save (R3): " + string.Join(", ", lost));
        Assert.NotSame(source.Tags, clone.Tags);
        Assert.NotSame(source.SuccessfulServers, clone.SuccessfulServers);
    }

    [Fact]
    public void Every_json_property_is_carried_by_CredentialPorter_or_named_with_a_reason()
    {
        var source = new ServerConnection();
        var props = JsonProperties().ToList();
        Assert.True(props.Count >= 20, $"liveness: reflection found {props.Count} [JsonPropertyName] properties; ServerConnection held 22 on 2026-10-31");
        foreach (var p in props) p.SetValue(source, NonDefault(p));
        // NonDefault flips UseWindowsAuthentication from true to false, so Export (:53) and Import (:147) run password encryption.
        source.SetPassword(StoredPassword);

        var bundle = CredentialPorter.Export(new[] { source }, "census-bundle-passphrase");
        var imported = Assert.Single(CredentialPorter.Import(bundle, "census-bundle-passphrase"));

        var lost = new List<string>();
        foreach (var p in props)
        {
            var carried = p.Name == nameof(ServerConnection.Password)
                ? Equals(source.GetDecryptedPassword(), imported.GetDecryptedPassword())
                : Same(p.GetValue(source), p.GetValue(imported));
            _out.WriteLine($"{p.Name,-34} {(carried ? "copied" : PorterNotCopied.TryGetValue(p.Name, out var why) ? "NOT COPIED: " + why : "LOST")}");
            if (!carried && !PorterNotCopied.ContainsKey(p.Name)) lost.Add(p.Name);
            if (carried && PorterNotCopied.ContainsKey(p.Name)) lost.Add(p.Name + " (now copied: take it off PorterNotCopied)");
        }
        foreach (var k in PorterNotCopied.Keys.Where(k => props.All(p => p.Name != k)))
            lost.Add(k + " (unknown property on PorterNotCopied)");

        Assert.True(lost.Count == 0, "properties CredentialPorter drops without a declared reason (or stale PorterNotCopied entries): " + string.Join(", ", lost));
    }

    [Fact]
    public void The_two_opt_ins_default_off_and_an_absent_property_is_off()
    {
        var fresh = new ServerConnection();
        Assert.False(fresh.ProfileData);
        Assert.False(fresh.XeCapture);
        var old = JsonSerializer.Deserialize<ServerConnection>("{\"ServerNames\":\"BOX\\\\SQL1\"}")!;
        Assert.False(old.ProfileData);
        Assert.False(old.XeCapture);
        var round = JsonSerializer.Deserialize<ServerConnection>(JsonSerializer.Serialize(new ServerConnection { XeCapture = true, ProfileData = true }))!;
        Assert.True(round.XeCapture && round.ProfileData);
    }

    internal const string StoredPassword = "census-not-a-real-password";
    private const string TypedPassword = "census-typed-not-a-real-password";

    private string StorePath => Path.Combine(_dir, "server-connections.json");
    private ServerConnectionManager Manager() => new(NullLogger<ServerConnectionManager>.Instance, null, StorePath);

    /// <summary>A saved SQL-auth record with a password, SqlWatch and MultiSubnetFailover on, added through the real manager.</summary>
    private (ServerConnectionManager Mgr, string Id) SavedSqlAuthRecord()
    {
        var mgr = Manager();
        var stored = new ServerConnection
        {
            ServerNames = "census-host\\SQL1", UseWindowsAuthentication = false, AuthenticationType = AuthenticationTypes.SqlServer,
            Username = "app_reader", HasSqlWatch = true, MultiSubnetFailover = true,
        };
        stored.SetPassword(StoredPassword);
        Assert.True(mgr.AddConnection(stored).Succeeded);
        Assert.Equal(StoredPassword, mgr.GetConnection(stored.Id)!.GetDecryptedPassword());
        return (mgr, stored.Id);
    }

    /// <summary>The Servers page's edit-save path at unit level (EditConnection, then SaveConnection): CloneForEdit, the
    /// dialog's auth choice synced onto the copy, the one password rule, the trust rule, UpdateConnection; then a reload
    /// from disk by a fresh manager.</summary>
    private ServerConnection EditSave(ServerConnectionManager mgr, string id, string authType, string typed)
    {
        var editing = mgr.GetConnection(id)!.CloneForEdit();
        editing.AuthenticationType = authType;
        editing.UseWindowsAuthentication = authType == AuthenticationTypes.Windows;
        editing.ApplyDialogPassword(typed);
        ServerCertificateTrust.ApplyDialogChoice(editing, mgr.GetConnection(id), DateTime.UtcNow);
        Assert.True(mgr.UpdateConnection(editing).Succeeded);
        return Manager().GetConnection(id)!;
    }

    /// <summary>(a) I-1/I-2: an edit-save with nothing typed keeps the stored password, HasSqlWatch and MultiSubnetFailover.
    /// Until this lane the reloaded record had NO password and HasSqlWatch false (the measured defect).</summary>
    [Fact]
    public void Edit_save_with_no_password_typed_keeps_the_password_and_the_flags()
    {
        var (mgr, id) = SavedSqlAuthRecord();
        var reloaded = EditSave(mgr, id, AuthenticationTypes.SqlServer, typed: "");
        _out.WriteLine($"edit-save, nothing typed: password kept {reloaded.GetDecryptedPassword() == StoredPassword}; HasSqlWatch {reloaded.HasSqlWatch}; MultiSubnetFailover {reloaded.MultiSubnetFailover}");
        Assert.Equal(StoredPassword, reloaded.GetDecryptedPassword());
        Assert.True(reloaded.HasSqlWatch);
        Assert.True(reloaded.MultiSubnetFailover);
    }

    /// <summary>(b) I-2: a typed password replaces the stored one.</summary>
    [Fact]
    public void Edit_save_with_a_typed_password_replaces_the_stored_one()
    {
        var (mgr, id) = SavedSqlAuthRecord();
        var reloaded = EditSave(mgr, id, AuthenticationTypes.SqlServer, typed: TypedPassword);
        _out.WriteLine($"edit-save, new password typed: stored password is the typed one {reloaded.GetDecryptedPassword() == TypedPassword}");
        Assert.Equal(TypedPassword, reloaded.GetDecryptedPassword());
    }

    /// <summary>(c) I-3: switching the auth type to Windows on edit clears the stored password.</summary>
    [Fact]
    public void Edit_save_that_switches_to_Windows_clears_the_password()
    {
        var (mgr, id) = SavedSqlAuthRecord();
        var reloaded = EditSave(mgr, id, AuthenticationTypes.Windows, typed: "");
        _out.WriteLine($"edit-save, switched to Windows: stored password empty {string.IsNullOrEmpty(reloaded.Password)}");
        Assert.True(string.IsNullOrEmpty(reloaded.Password));
    }

    /// <summary>(e) I-3, rule order (critic C1): a typed password plus a non-SQL auth type on save gives a CLEARED password.
    /// The operator can type a password and then pick Windows: SetAuthType never resets the password box.</summary>
    [Fact]
    public void Edit_save_with_a_typed_password_and_Windows_auth_clears_the_password()
    {
        var (mgr, id) = SavedSqlAuthRecord();
        var reloaded = EditSave(mgr, id, AuthenticationTypes.Windows, typed: TypedPassword);
        _out.WriteLine($"edit-save, typed password then Windows: stored password empty {string.IsNullOrEmpty(reloaded.Password)}");
        Assert.True(string.IsNullOrEmpty(reloaded.Password));
    }

    /// <summary>(d) the add path goes through the same rule: a new SQL-auth record with a typed password stores it.</summary>
    [Fact]
    public void Add_of_a_SQL_auth_record_with_a_typed_password_stores_it()
    {
        var mgr = Manager();
        // The add dialog's copy (Servers.razor ShowAddDialog), then SaveConnection's auth sync and the password rule.
        var adding = new ServerConnection { ServerNames = "census-add\\SQL2", Database = "master", ConnectionTimeout = 15 };
        adding.AuthenticationType = AuthenticationTypes.SqlServer;
        adding.UseWindowsAuthentication = false;
        adding.Username = "app_reader";
        adding.ApplyDialogPassword(TypedPassword);
        ServerCertificateTrust.ApplyDialogChoice(adding, stored: null, DateTime.UtcNow);
        Assert.True(mgr.AddConnection(adding).Succeeded);
        var reloaded = Manager().GetConnection(adding.Id)!;
        _out.WriteLine($"add, SQL auth with a typed password: stored password is the typed one {reloaded.GetDecryptedPassword() == TypedPassword}");
        Assert.Equal(TypedPassword, reloaded.GetDecryptedPassword());
    }
}
