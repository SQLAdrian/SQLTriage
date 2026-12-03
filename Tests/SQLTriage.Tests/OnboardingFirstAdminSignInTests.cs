/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane onboarding-localpw: an account that Onboarding reports as ready can sign in. From 2026-08-04
/// (1dfa4de) until this lane, CreateAdmin saved the RBAC configuration without setting
/// <c>LocalPassword.Enabled</c>, so the first admin got a password and a "ready" toast while the sign-in
/// page had no password form. <see cref="RbacService.EnableLocalPasswordSignIn"/> now sets the flag on a
/// COPY and saves that.
///
/// <para>T1 drives the page on a fresh temp store, restarts the service over the same two files and
/// asserts, in this order: (1) the flag reads back on, (2) the sign-in page renders the local password
/// form, (3) the password signs in as Admin. (3) alone passes without the fix, because
/// <see cref="RbacService.ValidateLocalLogin"/> never reads the flag, which is why (1) and (2) come
/// first. T2 drives each of the three refusals and asserts the service, the config file and the toast all
/// stay as they were: a refused save changes nothing, in memory or on disk.</para>
///
/// <para>Temp-file stores only, never the test host's <c>config/</c>. The one refusal that needs a
/// credential failure gets it from <see cref="CredentialProtector.OverridePrimaryForThisAsyncFlow"/>, as
/// <see cref="CredentialRefusalSurfaceTests"/> does.</para>
/// </summary>
public sealed class OnboardingFirstAdminSignInTests
{
    private const string Email = "admin@example.invalid";
    private const string Password = "specimen-password-123";   // a test specimen, not a credential

    private static readonly Func<string, string> AccessDenied =
        _ => throw new UnauthorizedAccessException("specimen: access to the credential key is denied");

    private readonly ITestOutputHelper _out;
    public OnboardingFirstAdminSignInTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void T1_the_admin_onboarding_reports_ready_can_sign_in_after_a_restart()
    {
        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "rbac-config.json");
            var usersPath = Path.Combine(dir, "rbac-users.json");
            var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath);
            Assert.False(rbac.Config.LocalPassword.Enabled);

            var (page, toasts) = NewPage(rbac);
            Invoke(page, "CreateAdmin");

            var error = (string?)Get(page, "_adminError");
            _out.WriteLine("Onboarding error: [" + error + "]");
            Assert.True(string.IsNullOrEmpty(error), "CreateAdmin reported: " + error);
            Assert.Equal(1, (int)Get(page, "_step")!);
            var toast = Assert.Single(toasts);
            Assert.Equal(ToastType.Success, toast.Type);
            Assert.Contains("is ready", toast.Message);

            // The page-made files, printed BEFORE the restart signs in (a sign-in rewrites the users
            // file with LastLogin), so the gate can rebuild exactly what Onboarding wrote from the .trx.
            _out.WriteLine("=== rbac-config.json as Onboarding wrote it ===");
            _out.WriteLine(File.ReadAllText(configPath));
            _out.WriteLine("=== rbac-users.json as Onboarding wrote it ===");
            _out.WriteLine(File.ReadAllText(usersPath));
            _out.WriteLine("=== end ===");

            // A restart: a new service over the same two files, so nothing is read from memory.
            var restarted = new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath);
            var enabled = restarted.Config.LocalPassword.Enabled;
            // On the box: since U8 C7.2 (INV-8f) a network caller on plain HTTP gets no password form.
            var onTheBox = new DefaultHttpContext();
            onTheBox.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            var html = SqlTriageAuth.RenderLoginPage(onTheBox, restarted, null);
            var hasForm = html.Contains("action='/auth/local'");
            var signedIn = restarted.ValidateLocalLogin(Email, Password);
            // All three are observed before any is asserted, so a red run still shows the other two.
            _out.WriteLine($"(1) LocalPassword.Enabled after restart = {enabled}");
            _out.WriteLine($"(2) sign-in page has the local password form = {hasForm}");
            _out.WriteLine($"(3) ValidateLocalLogin = {(signedIn == null ? "null" : signedIn.Email + " / " + signedIn.Role)}");

            Assert.True(enabled,
                "(1) local password sign-in is off after a restart, so the admin Onboarding called ready cannot sign in");
            Assert.True(hasForm, "(2) the sign-in page renders no local password form");
            Assert.NotNull(signedIn);
            Assert.Equal(Email, signedIn!.Email, ignoreCase: true);
            Assert.Equal(AppRoles.Admin, signedIn.Role);

            // The hash is on the stored record, off disk (lane signin-onboarding-followups).
            var stored = Assert.Single(restarted.GetUsers());
            Assert.True(RbacService.VerifyPassword(Password, stored.PasswordHash!), "the stored admin's hash does not verify");
        }
        finally { DeleteQuietly(dir); }
    }

    /// <summary>
    /// ONE write, read from STRUCTURE: <c>Onboarding.CreateAdmin</c>'s IL calls
    /// <c>RbacService.AddLocalUser</c> and neither <c>AddUser</c> nor <c>SetPassword</c>. The old
    /// two-write shape (AddUser, then SetPassword) left an admin with no password when the second
    /// write failed. Decoded with I1ConfigStoreAnalyzer's decoder; measured in the Release build
    /// (IL is configuration-specific). The two-write regression has no behavioural RED: no seam can
    /// fail the second write alone (critic C-18), which is why this fact reads the calls instead.
    /// It calls <see cref="ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn"/>
    /// first, so a Debug build is refused rather than read; <c>ProductCountGuardCensusTests</c> goes
    /// RED if this class stops reaching that guard.
    /// </summary>
    [Fact]
    public void T3_CreateAdmin_writes_the_account_and_its_password_in_one_call()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SQLTriage.Pages.Onboarding).Assembly, _out,
            "the RbacService calls in Onboarding.CreateAdmin's Release IL (AddLocalUser present; "
            + "AddUser and SetPassword absent)");

        var m = typeof(SQLTriage.Pages.Onboarding).GetMethod("CreateAdmin", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(m);
        var il = I1ConfigStoreAnalyzer.IlOf(m!);
        Assert.NotNull(il);
        var calls = new List<string>();
        foreach (var ins in I1ConfigStoreAnalyzer.Decode(il!))
        {
            if (ins.Op != System.Reflection.Emit.OpCodes.Call && ins.Op != System.Reflection.Emit.OpCodes.Callvirt) continue;
            var target = I1ConfigStoreAnalyzer.Resolve(m!.Module, ins.Token, m);
            if (target?.DeclaringType == typeof(RbacService)) calls.Add(target.Name);
        }
        _out.WriteLine("RbacService calls in CreateAdmin: " + string.Join(", ", calls));

        Assert.Contains("AddLocalUser", calls);
        Assert.DoesNotContain("AddUser", calls);
        Assert.DoesNotContain("SetPassword", calls);
    }

    [Theory]
    [InlineData(StoreWriteOutcome.RefusedStoreUnreadable)]
    [InlineData(StoreWriteOutcome.RefusedValueNotProtectable)]
    [InlineData(StoreWriteOutcome.WriteFailed)]
    public void T2_a_refused_switch_on_changes_nothing(StoreWriteOutcome refusal)
    {
        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "rbac-config.json");
            var usersPath = Path.Combine(dir, "rbac-users.json");
            string expectedError;
            switch (refusal)
            {
                case StoreWriteOutcome.RefusedStoreUnreadable:
                    // Truncated mid-token: the file exists and does not parse (RbacDamagedStoreWriteTests).
                    File.WriteAllText(configPath, "{\"enabled\": true, \"windows\": {\"enab");
                    expectedError = "this install's access-control configuration exists and could not be read";
                    break;
                case StoreWriteOutcome.RefusedValueNotProtectable:
                    // A client secret still in plain text on disk is what gives the save something to encrypt.
                    var onDisk = new RbacConfig();
                    onDisk.Google.ClientSecret = "plain-onboarding-secret";
                    File.WriteAllText(configPath, JsonSerializer.Serialize(onDisk));
                    expectedError = "could not be encrypted on this machine";
                    break;
                case StoreWriteOutcome.WriteFailed:
                    // An intact store with local sign-in off, and a directory where the atomic write's
                    // temp file must go (ConfigStoreWriteGuardTests).
                    File.WriteAllText(configPath, JsonSerializer.Serialize(new RbacConfig()));
                    Directory.CreateDirectory(configPath + ".tmp");
                    expectedError = "the access-control configuration could not be written";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null);
            }
            var before = File.ReadAllBytes(configPath);
            // The plain secret on disk is sealed at the first load where protection works (I-S,
            // StoredSecretResealAtLoadTests); this case models a machine where it fails at load as at the save.
            RbacService rbac;
            if (refusal == StoreWriteOutcome.RefusedValueNotProtectable)
            {
                using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
                    rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath);
            }
            else
            {
                rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath);
            }
            Assert.False(rbac.Config.LocalPassword.Enabled);

            var (page, toasts) = NewPage(rbac);
            if (refusal == StoreWriteOutcome.RefusedValueNotProtectable)
            {
                using (CredentialProtector.OverridePrimaryForThisAsyncFlow(AccessDenied))
                    Invoke(page, "CreateAdmin");
            }
            else
            {
                Invoke(page, "CreateAdmin");
            }

            var error = (string?)Get(page, "_adminError");
            _out.WriteLine($"{refusal}: Onboarding error: {error}");
            // Proves this case reached the refusal it is named for, and not some earlier failure.
            Assert.NotNull(error);
            Assert.StartsWith("The account was saved. Local password sign-in could not be switched on:", error);
            Assert.Contains(expectedError, error);

            Assert.False(rbac.Config.LocalPassword.Enabled,
                $"{refusal}: the save was refused and the service now reports local sign-in ON, which the file does not say");
            // The file, not the folder: the unreadable-config path keeps a .rejected- copy beside it.
            Assert.True(File.Exists(configPath), $"{refusal}: the config file is gone");
            Assert.Equal(before, File.ReadAllBytes(configPath));
            Assert.Empty(toasts);
            Assert.Equal(0, (int)Get(page, "_step")!);
        }
        finally { DeleteQuietly(dir); }
    }

    // ── rig (the CredentialRefusalSurfaceTests Onboarding rig, plus Toast) ─────────────────────────────

    private static (SQLTriage.Pages.Onboarding Page, List<ToastNotification> Toasts) NewPage(RbacService rbac)
    {
        var state = new AppUserState(HostEnvironmentInfo.Desktop, rbac,
            new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);
        Assert.True(state.IsAuthorizedWithBreakGlass("settings"),
            "the rig is not authorised for settings, so CreateAdmin would return before any store call");

        // Without Toast the success path dereferences null and lands in "Failed to create admin".
        var toast = new ToastService();
        var toasts = new List<ToastNotification>();
        toast.OnShow += toasts.Add;

        var page = new SQLTriage.Pages.Onboarding();
        Set(page, "RbacService", rbac);
        Set(page, "UserState", state);
        Set(page, "Toast", toast);
        Set(page, "_adminEmail", Email);
        Set(page, "_adminPassword", Password);
        Set(page, "_adminPasswordConfirm", Password);
        return (page, toasts);
    }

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
        var dir = Path.Combine(Path.GetTempPath(), "olp-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteQuietly(string dir) { try { Directory.Delete(dir, true); } catch { } }
}
