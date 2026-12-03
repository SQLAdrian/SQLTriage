/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I2 (lane bundle-u8-lan-sign-in): the header's user button, and every record of a role, names the role the
    /// caller's rights ACTUALLY come from. RbacService.EffectiveRole is Admin exactly when IsAuthorized grants EVERY
    /// permission (the same decision), and AppUserState.DisplayRole hands it the same term IsAuthorized does.
    /// </summary>
    public sealed class EffectiveRoleTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_effective_role_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        /// <summary>
        /// The product's permissions, copied from RbacService.HasPermission's switch (TRIPWIRE: a hand list; a permission
        /// added there must be added here), plus one unknown name (admin-only by default).
        /// </summary>
        private static readonly string[] Permissions =
        {
            "settings", "manage_servers", "manage_users", "manage_alerts",
            "execute_checks", "run_scripts", "export_data", "acknowledge_alerts",
            "view_dashboard", "view_results", "view_audit_log",
            "an_unknown_permission",
        };

        private static readonly RbacUser[] Users =
        {
            new() { Email = "admin@example.com", DisplayName = "Admin", Provider = AuthProviders.Local, Role = AppRoles.Admin, Enabled = true },
            new() { Email = "operator@example.com", DisplayName = "Operator", Provider = AuthProviders.Local, Role = AppRoles.Operator, Enabled = true },
            new() { Email = "viewer@example.com", DisplayName = "Viewer", Provider = AuthProviders.Local, Role = AppRoles.Viewer, Enabled = true },
            new() { Email = @"BOX\admin", DisplayName = "Windows Admin", Provider = AuthProviders.Windows, Role = AppRoles.Admin, Enabled = true },
        };

        private RbacService Posture(string posture)
        {
            var dir = NewDir();
            var config = Path.Combine(dir, "rbac-config.json");
            var users = Path.Combine(dir, "rbac-users.json");
            switch (posture)
            {
                case "Off":
                    File.WriteAllText(users, JsonSerializer.Serialize(Users));
                    break;
                case "Enforcing":
                    var enforcing = new RbacConfig { Enabled = true };
                    enforcing.Windows.Enabled = true;
                    File.WriteAllText(config, JsonSerializer.Serialize(enforcing));
                    File.WriteAllText(users, JsonSerializer.Serialize(Users));
                    break;
                case "Lapsed":
                    File.WriteAllText(config, JsonSerializer.Serialize(new RbacConfig { Enabled = true }));
                    break;
                case "ConfigDidNotLoad":
                    File.WriteAllText(config, "{ this is not json");
                    File.WriteAllText(users, JsonSerializer.Serialize(Users));
                    break;
            }
            var rbac = new RbacService(NullLogger<RbacService>.Instance, config, users);
            var kind = rbac.DescribeEnforcementPosture().Kind.ToString();
            Assert.True(kind == posture || (posture == "Enforcing" && rbac.IsRbacEnforced()), $"precondition: posture {posture}, got {kind}");
            return rbac;
        }

        public static IEnumerable<object[]> Rows()
        {
            foreach (var posture in new[] { "Off", "Enforcing", "Lapsed", "ConfigDidNotLoad" })
            foreach (var role in new[] { AppRoles.Admin, AppRoles.Operator, AppRoles.Viewer })
            foreach (var proof in new[] { "minted", "none", "forged" })
                yield return new object[] { posture, role, proof };
        }

        /// <summary>
        /// The service-level table: for every posture, stored role and proof, EffectiveRole is Admin exactly when
        /// IsAuthorized grants every permission, and otherwise it is the stored role.
        /// </summary>
        [Theory]
        [MemberData(nameof(Rows))]
        public void EffectiveRole_is_Admin_exactly_when_IsAuthorized_grants_every_permission(string posture, string role, string proof)
        {
            var rbac = Posture(posture);
            var token = proof switch
            {
                "minted" => BootstrapProofForTests.Minted,
                "forged" => BootstrapProofForTests.Forged,
                _ => null,
            };

            var effective = rbac.EffectiveRole(role, token);
            var grantsAll = Permissions.All(p => rbac.IsAuthorized(role, p, token));

            Assert.Equal(grantsAll, effective == AppRoles.Admin);
            if (effective != AppRoles.Admin) Assert.Equal(role, effective);
            // The rows the brief names: posture Off with the minted proof reads Admin for every stored role;
            // a problem posture never does unless the stored role is admin.
            if (posture == "Off" && proof == "minted") Assert.Equal(AppRoles.Admin, effective);
            if (posture is "Lapsed" or "ConfigDidNotLoad" && role != AppRoles.Admin) Assert.Equal(role, effective);
        }

        // ── The circuit rows (AppUserState.DisplayRole) ─────────────────────────────

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            public FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        private static ClaimsPrincipal Principal(RbacService rbac, string? sessionKey, bool loopback, bool proof)
        {
            var principal = sessionKey == null
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, sessionKey, sessionKey, AppRoles.Viewer, AuthProviders.Local));
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, loopback ? "true" : "false") }));
            if (proof) principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-3-3-3-500", rbac)));
            return principal;
        }

        private static async Task<AppUserState> Circuit(HostEnvironmentInfo host, RbacService rbac, ClaimsPrincipal principal)
        {
            var services = new ServiceCollection();
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            var state = new AppUserState(host, rbac, services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            return state;
        }

        public static IEnumerable<object[]> CircuitRows()
        {
            // posture, session key (null = none), loopback, proof, expected DisplayRole
            yield return new object[] { "Off", null!, true, true, AppRoles.Admin };                       // row 2: proved administrator on the server
            yield return new object[] { "Enforcing", null!, true, true, AppRoles.Viewer };                // row 4
            yield return new object[] { "Lapsed", null!, true, true, AppRoles.Viewer };                   // row 5
            yield return new object[] { "ConfigDidNotLoad", null!, true, true, AppRoles.Viewer };         // row 5
            yield return new object[] { "Enforcing", "operator@example.com", false, false, AppRoles.Operator };   // row 6
            yield return new object[] { "Enforcing", "removed@example.com", false, false, AppRoles.Viewer };      // row 7
            yield return new object[] { "Off", "operator@example.com", true, true, AppRoles.Admin };      // row 8
            yield return new object[] { "Off", "viewer@example.com", false, false, AppRoles.Viewer };     // row 9
        }

        [Theory]
        [MemberData(nameof(CircuitRows))]
        public async Task DisplayRole_names_the_role_the_rights_come_from(string posture, string? sessionKey, bool loopback, bool proof, string expected)
        {
            var rbac = Posture(posture);
            var state = await Circuit(HostEnvironmentInfo.HeadlessService, rbac, Principal(rbac, sessionKey, loopback, proof));

            Assert.Equal(expected, state.DisplayRole);
            Assert.Equal(expected == AppRoles.Admin, Permissions.All(state.IsAuthorized));
        }

        [Fact]
        public async Task DisplayRole_in_the_desktop_window_is_Admin()
        {
            var rbac = Posture("Enforcing");
            var state = new AppUserState(HostEnvironmentInfo.Desktop, rbac, new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            Assert.Equal(AppRoles.Admin, state.DisplayRole);
        }

        /// <summary>
        /// C3-03 row: on a HeadlessService host, posture Off, the proof and no session, a record names WHO as
        /// "this machine (break-glass), not signed in" and the ROLE as Admin.
        /// </summary>
        [Fact]
        public async Task A_proved_administrator_with_no_session_is_recorded_as_break_glass_with_the_Admin_role()
        {
            var rbac = Posture("Off");
            var state = await Circuit(HostEnvironmentInfo.HeadlessService, rbac, Principal(rbac, null, loopback: true, proof: true));

            Assert.Equal("this machine (break-glass), not signed in", state.AuditActor);
            Assert.Equal(AppRoles.Admin, state.DisplayRole);
        }

        // ── The header, rendered (P18) ───────────────────────────────────────────────

        private static string HeaderLabel(string html)
        {
            var m = Regex.Match(html, "user-profile-btn[\\s\\S]*?<span[^>]*>([^<]*)</span>");
            Assert.True(m.Success, "no user button label in the rendered layout");
            return m.Groups[1].Value.Trim();
        }

        [Fact]
        public async Task The_header_reads_Admin_for_the_proved_administrator_and_Viewer_for_a_viewer()
        {
            var dir = NewDir();
            File.WriteAllText(Path.Combine(dir, "rbac-users.json"), JsonSerializer.Serialize(Users));
            var rbac = new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
            Assert.Equal(RbacService.PostureKind.Off, rbac.DescribeEnforcementPosture().Kind);

            var navigation = new MainLayoutRenderHarness.RecordingNavigationManager("/about");
            await using (var provider = MainLayoutRenderHarness.Build(dir, rbac, HostEnvironmentInfo.HeadlessService,
                             Principal(rbac, null, loopback: true, proof: true), navigation))
            {
                using var scope = provider.CreateScope();
                Assert.Equal("Admin", HeaderLabel(await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider)));
            }

            await using (var provider = MainLayoutRenderHarness.Build(dir, rbac, HostEnvironmentInfo.HeadlessService,
                             Principal(rbac, "viewer@example.com", loopback: false, proof: false), navigation))
            {
                using var scope = provider.CreateScope();
                Assert.Equal("Viewer", HeaderLabel(await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider)));
            }
        }
    }
}
