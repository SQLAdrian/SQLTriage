/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Save = SQLTriage.Pages.Settings.RequireHttpsSave;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I4 (lane bundle-u8-lan-sign-in): Settings > Security's "Require HTTPS from other machines" switch. Admin only,
    /// audited, never written over plain HTTP from another machine; it shows the FILE's value; every other key of
    /// config\appsettings.json survives its write, and its key survives the page's other writers.
    /// </summary>
    public sealed class RequireHttpsSwitchTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_require_https_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        private string AppSettings(string? content)
        {
            var path = Path.Combine(NewDir(), "appsettings.json");
            if (content != null) File.WriteAllText(path, content);
            return path;
        }

        // ── The handler's decision ───────────────────────────────────────────────

        public static IEnumerable<object[]> HandlerRows()
        {
            // shape, authorised for settings, loopback, https, expected
            yield return new object[] { "admin on the server, http", true, true, false, Save.Write };
            yield return new object[] { "admin from another machine, https", true, false, true, Save.Write };
            yield return new object[] { "admin from another machine, plain http (running setting off)", true, false, false, Save.RefuseTransport };
            yield return new object[] { "the desktop window (IsLoopback and IsHttps true there)", true, true, true, Save.Write };
            foreach (var loopback in new[] { false, true })
            foreach (var https in new[] { false, true })
                yield return new object[] { $"not authorised (operator, viewer, break-glass) loopback={loopback} https={https}", false, loopback, https, Save.RefuseNotAuthorised };
        }

        [Theory]
        [MemberData(nameof(HandlerRows))]
        public void DecideRequireHttpsSave_matches_the_table(string shape, bool authorised, bool loopback, bool https, object expected)
            => Assert.True(Equals(expected, SQLTriage.Pages.Settings.DecideRequireHttpsSave(authorised, loopback, https)), shape);   // object: Settings.RequireHttpsSave is internal, and a public theory may not take it (CS0051)

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            public FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        /// <summary>
        /// The break-glass row: a proved administrator on the server while access control is Lapsed reaches the recovery
        /// surfaces (IsAuthorizedWithBreakGlass) but NOT IsAuthorized("settings"), which the switch and its handler read,
        /// so the switch is not rendered and the handler refuses.
        /// </summary>
        [Fact]
        public async Task A_break_glass_caller_is_not_authorised_to_change_the_setting()
        {
            var dir = NewDir();
            File.WriteAllText(Path.Combine(dir, "rbac-config.json"), JsonSerializer.Serialize(new RbacConfig { Enabled = true }));
            var rbac = new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
            Assert.Equal(RbacService.PostureKind.Lapsed, rbac.DescribeEnforcementPosture().Kind);

            var principal = new ClaimsPrincipal(new ClaimsIdentity());
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "true") }));
            principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-5-5-5-500", rbac)));
            var services = new ServiceCollection();
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            var state = new AppUserState(HostEnvironmentInfo.HeadlessService, rbac, services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();

            Assert.True(state.IsAuthorizedWithBreakGlass("settings"), "precondition: break-glass reaches the recovery surfaces");
            Assert.False(state.IsAuthorized("settings"));
            Assert.Equal(Save.RefuseNotAuthorised, SQLTriage.Pages.Settings.DecideRequireHttpsSave(state.IsAuthorized("settings"), state.IsLoopback, state.IsHttps));
        }

        // ── The handler, driven (fix round 1, rows R-a to R-e) ─────────────────────
        // Settings.ApplyRequireHttpsToggle is the switch handler's whole body; the page's handler passes it the page's
        // AuditLog and Toast. Each row drives it with a real AppUserState (through InitAsync), a temp appsettings.json and
        // recording delegates.

        private const string Text4 = "Change this setting from the server itself, or over HTTPS.";
        private const string ValidSettings = "{\"RequireHttpsFromOtherMachines\":false,\"Updates\":{\"Enabled\":true},\"Other\":{\"Untouched\":42}}";
        private const string AdminEmail = "admin@example.com";
        private const string ViewerEmail = "viewer@example.com";

        private sealed class Recorded
        {
            public readonly List<(string Previous, string Next, string Actor)> Audits = new();
            public readonly List<string> Successes = new();
            public readonly List<(string Message, Exception? Error)> Errors = new();
        }

        private static bool Apply(AppUserState state, string path, bool previous, bool wanted, Recorded r)
            => SQLTriage.Pages.Settings.ApplyRequireHttpsToggle(state, path, previous, wanted,
                (p, n, a) => r.Audits.Add((p, n, a)), m => r.Successes.Add(m), (m, e) => r.Errors.Add((m, e)));

        /// <summary>An enforcing store (temp paths) holding one enabled Local admin and one enabled Local viewer.</summary>
        private RbacService RbacWithAdminAndViewer()
        {
            var dir = NewDir();
            File.WriteAllText(Path.Combine(dir, "rbac-config.json"), JsonSerializer.Serialize(new RbacConfig { Enabled = true }));
            File.WriteAllText(Path.Combine(dir, "rbac-users.json"), JsonSerializer.Serialize(new[]
            {
                new RbacUser { Email = AdminEmail, DisplayName = "Admin", Provider = AuthProviders.Local, Role = AppRoles.Admin, Enabled = true },
                new RbacUser { Email = ViewerEmail, DisplayName = "Viewer", Provider = AuthProviders.Local, Role = AppRoles.Viewer, Enabled = true },
            }));
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        /// <summary>A circuit signed in as <paramref name="email"/> (a session from the SHIPPED builder) with the given transport facts.</summary>
        private static async Task<AppUserState> SignedInAsync(RbacService rbac, string email, string role, bool loopback, bool https)
        {
            var principal = new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, email, email, role, AuthProviders.Local));
            principal.AddIdentity(new ClaimsIdentity(new[]
            {
                new Claim(SqlTriageAuthClaims.Loopback, loopback ? "true" : "false"),
                new Claim(SqlTriageAuthClaims.Https, https ? "true" : "false"),
            }));
            var services = new ServiceCollection();
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            var state = new AppUserState(HostEnvironmentInfo.HeadlessService, rbac, services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            Assert.Equal(loopback, state.IsLoopback);
            Assert.Equal(https, state.IsHttps);
            return state;
        }

        /// <summary>R-a: an admin from another machine over plain HTTP: refused with text 4, nothing written or audited.</summary>
        [Fact]
        public async Task Handler_R_a_refuses_an_admin_from_another_machine_over_plain_http_and_leaves_the_file()
        {
            var state = await SignedInAsync(RbacWithAdminAndViewer(), AdminEmail, AppRoles.Admin, loopback: false, https: false);
            Assert.True(state.IsAuthorized("settings"), "precondition: the admin holds settings");
            var path = AppSettings(ValidSettings);
            var before = File.ReadAllBytes(path);
            var r = new Recorded();

            Assert.False(Apply(state, path, previous: false, wanted: true, r));

            Assert.Equal(before, File.ReadAllBytes(path));
            var shown = Assert.Single(r.Errors);
            Assert.Equal(Text4, shown.Message);
            Assert.Null(shown.Error);   // the refusal toast, not the failed-save toast
            Assert.Empty(r.Successes);
            Assert.Empty(r.Audits);
        }

        private async Task AssertWrittenAsync(bool loopback, bool https)
        {
            var state = await SignedInAsync(RbacWithAdminAndViewer(), AdminEmail, AppRoles.Admin, loopback, https);
            var path = AppSettings(ValidSettings);
            var r = new Recorded();

            Assert.True(Apply(state, path, previous: false, wanted: true, r));

            Assert.True(SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path));
            using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.True(doc.RootElement.GetProperty("Updates").GetProperty("Enabled").GetBoolean());
                Assert.Equal(42, doc.RootElement.GetProperty("Other").GetProperty("Untouched").GetInt32());
            }
            var audit = Assert.Single(r.Audits);
            Assert.Equal(("False", "True", state.AuditActor), audit);
            Assert.NotEqual("not signed in", audit.Actor);
            Assert.Equal(new[] { "Saved. Restart SQLTriage to apply it." }, r.Successes);
            Assert.Empty(r.Errors);
        }

        /// <summary>R-b: an admin on the server over plain HTTP: written (every other key kept), audited once, confirmed.</summary>
        [Fact]
        public Task Handler_R_b_writes_audits_and_confirms_for_an_admin_on_the_server_over_http()
            => AssertWrittenAsync(loopback: true, https: false);

        /// <summary>R-c: an admin from another machine over HTTPS: written, audited once, confirmed.</summary>
        [Fact]
        public Task Handler_R_c_writes_audits_and_confirms_for_an_admin_from_another_machine_over_https()
            => AssertWrittenAsync(loopback: false, https: true);

        /// <summary>R-d: a caller not authorised for settings, on every transport: nothing written, shown or audited.</summary>
        [Fact]
        public async Task Handler_R_d_does_nothing_for_a_caller_not_authorised_for_settings_on_any_transport()
        {
            var rbac = RbacWithAdminAndViewer();
            foreach (var loopback in new[] { false, true })
            foreach (var https in new[] { false, true })
            {
                var shape = $"viewer loopback={loopback} https={https}";
                var state = await SignedInAsync(rbac, ViewerEmail, AppRoles.Viewer, loopback, https);
                Assert.False(state.IsAuthorized("settings"), "precondition: " + shape);
                var path = AppSettings(ValidSettings);
                var before = File.ReadAllBytes(path);
                var r = new Recorded();

                Assert.False(Apply(state, path, previous: false, wanted: true, r), shape);

                Assert.True(Convert.ToBase64String(before) == Convert.ToBase64String(File.ReadAllBytes(path)), shape + ": the file changed");
                Assert.True(r.Errors.Count == 0 && r.Successes.Count == 0, shape + ": a toast was shown");
                Assert.True(r.Audits.Count == 0, shape + ": audited");
            }
        }

        /// <summary>R-e: an admin on the server, the file is not JSON: unchanged, the failed-save error with its exception, no audit.</summary>
        [Fact]
        public async Task Handler_R_e_reverts_and_shows_the_error_when_the_file_is_not_JSON()
        {
            var state = await SignedInAsync(RbacWithAdminAndViewer(), AdminEmail, AppRoles.Admin, loopback: true, https: false);
            var path = AppSettings("{ this is not json");
            var previous = SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path);
            var r = new Recorded();

            Assert.Equal(previous, Apply(state, path, previous, wanted: !previous, r));

            Assert.Equal("{ this is not json", File.ReadAllText(path));
            var shown = Assert.Single(r.Errors);
            Assert.Equal("Failed to save the HTTPS setting", shown.Message);
            Assert.NotNull(shown.Error);
            Assert.Empty(r.Successes);
            Assert.Empty(r.Audits);
        }

        // ── The reader: the FILE's value ─────────────────────────────────────────

        [Theory]
        [InlineData(null, false)]                                                          // no file
        [InlineData("{ this is not json", false)]                                          // not JSON
        [InlineData("{}", false)]                                                          // key absent
        [InlineData("{\"RequireHttpsFromOtherMachines\": false}", false)]
        [InlineData("{\"RequireHttpsFromOtherMachines\": true}", true)]
        [InlineData("{\"RequireHttpsFromOtherMachines\": \"yes\"}", false)]               // unparsable is OFF
        public void The_reader_reads_the_file_and_fails_off(string? content, bool expected)
            => Assert.Equal(expected, SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(AppSettings(content)));

        // ── The writer ─────────────────────────────────────────────────────────

        [Fact]
        public void The_writer_changes_only_its_root_key()
        {
            var path = AppSettings("{\"ServicePort\":5155,\"Updates\":{\"Enabled\":true},\"Other\":{\"Untouched\":42}}");

            SQLTriage.Pages.Settings.WriteRequireHttpsToAppSettings(path, true);
            Assert.True(SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path));
            using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.Equal(5155, doc.RootElement.GetProperty("ServicePort").GetInt32());
                Assert.True(doc.RootElement.GetProperty("Updates").GetProperty("Enabled").GetBoolean());
                Assert.Equal(42, doc.RootElement.GetProperty("Other").GetProperty("Untouched").GetInt32());
            }

            SQLTriage.Pages.Settings.WriteRequireHttpsToAppSettings(path, false);
            Assert.False(SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path));
        }

        [Fact]
        public void The_writer_refuses_a_file_that_is_not_JSON_and_leaves_it_unchanged()
        {
            var path = AppSettings("{ this is not json");
            Assert.ThrowsAny<Exception>(() => SQLTriage.Pages.Settings.WriteRequireHttpsToAppSettings(path, true));
            Assert.Equal("{ this is not json", File.ReadAllText(path));
        }

        /// <summary>C3-10: the setting survives the page's other writer and the recovery-password writer.</summary>
        [Fact]
        public void The_setting_survives_the_other_writers()
        {
            var path = AppSettings("{\"RequireHttpsFromOtherMachines\": true, \"Updates\": {\"Enabled\": true}}");

            SQLTriage.Pages.Settings.WriteUpdatesEnabledToAppSettings(path, true);
            Assert.True(SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path), "lost to WriteUpdatesEnabledToAppSettings");

            var (hash, salt) = AdminAuthService.HashPassword("recovery-pass-123");
            AdminAuthService.PersistToAppSettings(hash, salt, path);
            Assert.True(SQLTriage.Pages.Settings.ReadRequireHttpsFromAppSettings(path), "lost to AdminAuthService.PersistToAppSettings");
        }
    }
}
