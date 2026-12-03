/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane onboarding-stores-plaintext-sql-password: the first server onboarding adds must reach
/// server-connections.json with its SQL password PROTECTED. Until this lane the page assigned the typed password
/// straight into the record (<c>conn.Password = _sqlPassword</c>), AddConnection saved the store, and the plain text sat
/// in the file until the next save after a load migrated it.
///
/// <para>(a) builds the record through <c>Onboarding.BuildFirstConnection</c>, the SAME method the page calls, adds it
/// through a real <see cref="ServerConnectionManager"/> over a temp store (never the install's Config folder), and reads
/// the bytes written. The marker password is ASCII letters and digits, so its JSON form equals its bytes under the
/// store's default encoder and the byte search cannot pass vacuously. (b) drives the page's own ConfirmAndConnect with
/// protection made to fail through <see cref="CredentialProtector.OverridePrimaryForThisAsyncFlow"/> (never through the
/// test host's credential key): the refusal is shown, nothing is stored and onboarding is not marked complete. The
/// typed catch around the build is ALSO checked structurally by <c>CredentialProtectionCallerCensusTests</c>
/// (ConfirmAndConnect, Interactive); a direct write of the password is caught by
/// <c>ServerConnectionPasswordWriteCensusTests</c>.</para>
/// </summary>
public sealed class OnboardingPasswordProtectionTests : IDisposable
{
    private const string Marker = "PlainPwMarker7Q2xZ9";

    private static readonly Func<string, string> AccessDenied =
        _ => throw new UnauthorizedAccessException("specimen: access to the credential key is denied");

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onb-plainpw-" + Guid.NewGuid().ToString("N"));

    public OnboardingPasswordProtectionTests(ITestOutputHelper output) { _out = output; Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private string StorePath => Path.Combine(_dir, "server-connections.json");

    private bool AnyFileContainsMarker()
    {
        var needle = Encoding.UTF8.GetBytes(Marker);
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(f);
            if (((ReadOnlySpan<byte>)bytes).IndexOf((ReadOnlySpan<byte>)needle) >= 0) { _out.WriteLine("MARKER FOUND IN " + f); return true; }
        }
        return false;
    }

    [Fact]
    public void Onboarding_first_server_is_stored_protected_never_in_plain_text()
    {
        var conn = SQLTriage.Pages.Onboarding.BuildFirstConnection("onb-specimen-server", false, "sqlt_specimen", Marker);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: StorePath);
        var added = manager.AddConnection(conn);
        Assert.True(added.Succeeded, "AddConnection refused the specimen: " + added.Reason);
        Assert.True(File.Exists(StorePath), "AddConnection must have written the temp store");

        var bytes = File.ReadAllBytes(StorePath);
        _out.WriteLine("STORE " + StorePath + " written; marker in any file under the temp folder: " + AnyFileContainsMarker());
        Assert.False(AnyFileContainsMarker(), "the plain-text password reached a file under the store's folder");

        var stored = JsonSerializer.Deserialize<List<ServerConnection>>(bytes)!
            .FirstOrDefault(c => c.ServerNames == "onb-specimen-server");
        Assert.NotNull(stored);
        _out.WriteLine("STORED prefix " + (stored!.Password is { Length: > 4 } p ? p.Substring(0, 4) : "(short)"));
        Assert.NotEqual(Marker, stored.Password);
        Assert.True(CredentialProtector.IsEncrypted(stored.Password), "the stored password is not in a protected form");
        Assert.Equal(Marker, CredentialProtector.Decrypt(stored.Password));
        Assert.Equal("sqlt_specimen", stored.Username);
    }

    [Fact]
    public void Windows_authentication_stores_no_password()
    {
        var conn = SQLTriage.Pages.Onboarding.BuildFirstConnection("onb-specimen-win", true, "ignored", Marker);
        Assert.Null(conn.Password);
        Assert.True(conn.UseWindowsAuthentication);
    }

    [Fact]
    public void A_password_that_cannot_be_protected_is_refused_nothing_is_stored_and_onboarding_is_not_complete()
    {
        // The helper alone: it throws, so no record exists for anyone to store.
        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
            Assert.Throws<CredentialProtectionException>(() =>
                SQLTriage.Pages.Onboarding.BuildFirstConnection("onb-specimen-server", false, "sqlt_specimen", Marker));

        // The page itself, rigged by reflection as CredentialRefusalSurfaceTests rigs it.
        var rbac = new RbacService(NullLogger<RbacService>.Instance, Path.Combine(_dir, "rbac-config.json"),
            Path.Combine(_dir, "rbac-users.json"));
        var state = new AppUserState(HostEnvironmentInfo.Desktop, rbac,
            new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);
        Assert.True(state.IsAuthorizedWithBreakGlass("settings"),
            "the rig is not authorised for settings, so ConfirmAndConnect would return before the build");
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: StorePath);
        var settings = new UserSettingsService(Path.Combine(_dir, "user-settings.json"));
        var toast = new ToastService();
        var shown = new List<ToastNotification>();
        toast.OnShow += shown.Add;

        var page = new SQLTriage.Pages.Onboarding();
        Set(page, "ConnectionManager", manager);
        Set(page, "UserState", state);
        Set(page, "UserSettings", settings);
        Set(page, "Toast", toast);
        Set(page, "_selectedInstance", "onb-specimen-server");
        Set(page, "_useWindowsAuth", false);
        Set(page, "_sqlUsername", "sqlt_specimen");
        Set(page, "_sqlPassword", Marker);
        Set(page, "_runQuickCheck", false);

        using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
        {
            var task = (Task)Invoke(page, "ConfirmAndConnect")!;
            task.GetAwaiter().GetResult();
        }

        foreach (var t in shown) _out.WriteLine($"TOAST {t.Type} '{t.Title}': {t.Message}");
        var refusal = shown.FirstOrDefault(t => t.Title == "Instance not added");
        Assert.NotNull(refusal);
        Assert.Equal(ToastType.Warning, refusal!.Type);
        Assert.StartsWith("The credential could not be encrypted on this machine:", refusal.Message);
        Assert.Contains("Nothing was saved", refusal.Message);
        Assert.DoesNotContain(Marker, refusal.Message);
        Assert.Empty(manager.GetConnections());
        Assert.False(File.Exists(StorePath), "a refused onboarding must not write the connection store");
        Assert.False(AnyFileContainsMarker(), "the plain-text password reached a file under the temp folder");
        // The OnboardingComplete flag was removed 2026-10-26 (lane bundle-dashboard-refresh-default: saved, never
        // read). What is still true and checkable: the refusal wrote no settings file at all. Nothing earlier in this
        // test writes one (the service's constructor never creates a Missing file, INV-D).
        Assert.False(File.Exists(Path.Combine(_dir, "user-settings.json")),
            "a refused first server must not write the settings file");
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
}
