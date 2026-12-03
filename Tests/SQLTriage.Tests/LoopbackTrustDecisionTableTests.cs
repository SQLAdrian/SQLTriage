/* In the name of God, the Merciful, the Compassionate */

// ── INV-8h: a loopback-only privilege needs a PROVED local administrator on a browser host ────────────
//
// Lane service-first-u8-stage4, stage 4a (C12). The pure decision LoopbackTrust.Qualifies, its whole
// input space against the table in the brief (section 3.1), the host statics, and the three consumers
// it feeds that are not covered elsewhere: admission under desktop server mode (a real socket), the
// REST API's tier-3 hatch (ApiAuthorization.Evaluate), and break-glass in every posture (AppUserState
// built from a principal carrying the stamped proof and NO HttpContext, ruling SC-05).

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class LoopbackTrustDecisionTableTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "sqlt-loopbacktrust-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        // ── 3.1: the table, copied from the brief ────────────────────────────

        /// <summary>(loopback, provenAdmin, requiresAdmin) -> result. Brief section 3.1, 8 rows.</summary>
        private static readonly (bool Loopback, bool ProvenAdmin, bool RequiresAdmin, bool Result)[] Table =
        {
            (false, false, false, false),
            (false, false, true,  false),
            (false, true,  false, false),
            (false, true,  true,  false),
            (true,  false, false, true),
            (true,  false, true,  false),   // THE row C12 adds: loopback alone is not enough on a browser host
            (true,  true,  false, true),
            (true,  true,  true,  true),
        };

        [Fact]
        public void Qualifies_matches_the_table()
        {
            var seen = 0;
            foreach (var loopback in new[] { false, true })
            foreach (var proven in new[] { false, true })
            foreach (var requires in new[] { false, true })
            {
                var host = new HostEnvironmentInfo { IsBrowserHosted = true, LoopbackRequiresLocalAdministrator = requires };
                var expected = Array.Find(Table, r => r.Loopback == loopback && r.ProvenAdmin == proven && r.RequiresAdmin == requires);
                Assert.Equal(expected.Result, LoopbackTrust.Qualifies(loopback, proven, host));
                seen++;
            }
            Assert.Equal(Table.Length, seen);
        }

        [Fact]
        public void Host_statics_carry_the_flag()
        {
            void Is(HostEnvironmentInfo h, bool browser, bool requires, bool shares)
            {
                Assert.Equal(browser, h.IsBrowserHosted);
                Assert.Equal(requires, h.LoopbackRequiresLocalAdministrator);
                Assert.Equal(shares, h.SharesProcessWithDesktopWindow);
            }

            Is(HostEnvironmentInfo.Desktop, browser: false, requires: false, shares: false);
            Is(HostEnvironmentInfo.BrowserHosted, browser: true, requires: false, shares: false);
            Is(HostEnvironmentInfo.HeadlessService, browser: true, requires: true, shares: false);
            Is(HostEnvironmentInfo.DesktopServerMode, browser: true, requires: true, shares: true);
        }

        // ── Admission under desktop server mode (real socket) ────────────────

        private static HttpRequestMessage Navigation(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            return request;
        }

        /// <summary>
        /// Desktop server mode, loopback, unconfigured install: without the proof the document is NOT
        /// served (302 to the sign-in page); with it, it is. The registration itself is pinned by
        /// HostFlagCensusTests (the shipped ServerModeService registers DesktopServerMode).
        /// </summary>
        [Fact]
        public async Task Desktop_server_mode_loopback_needs_a_local_administrator()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.DesktopServerMode);

            using (var anonymous = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase))
            using (var refused = await anonymous.SendAsync(Navigation("/")))
            {
                Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
                Assert.StartsWith(InteractiveAppAdmission.SignInPath, refused.Headers.Location?.OriginalString ?? "", StringComparison.Ordinal);
            }

            using var withProof = InteractiveAppAdmissionHost.CookieClient(host.LoopbackBase);
            using (var minted = await withProof.GetAsync(InteractiveAppAdmissionHost.TestProofPath))
                Assert.Equal(HttpStatusCode.OK, minted.StatusCode);

            using var admitted = await withProof.SendAsync(Navigation("/"));
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            Assert.Contains(InteractiveAppAdmissionHost.InteractiveAppMarker, await admitted.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // ── The REST API's tier-3 hatch (SB-27) ──────────────────────────────

        private RbacService OffRbac()
        {
            var dir = NewDir();
            return new RbacService(NullLogger<RbacService>.Instance,
                Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        private DefaultHttpContext LoopbackApiRequest(bool proof)
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Request.Path = "/api/v1/status";
            // I3 (2d): the stamp is built from a proof issued by the shipped builder, never by hand.
            if (proof) ctx.User.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-1-2-3-500", OffRbac())));
            return ctx;
        }

        [Fact]
        public void Api_loopback_hatch_needs_a_local_administrator()
        {
            var rbac = OffRbac();
            Assert.Equal(RbacService.PostureKind.Off, rbac.DescribeEnforcementPosture().Kind);

            Assert.Equal(ApiAuthorization.ApiAuthOutcome.Unauthenticated,
                ApiAuthorization.Evaluate(LoopbackApiRequest(proof: false), rbac, HostEnvironmentInfo.DesktopServerMode, "view_results", failClosedWithoutApiKey: false));
            Assert.Equal(ApiAuthorization.ApiAuthOutcome.Allowed,
                ApiAuthorization.Evaluate(LoopbackApiRequest(proof: true), rbac, HostEnvironmentInfo.DesktopServerMode, "view_results", failClosedWithoutApiKey: false));
            Assert.Equal(ApiAuthorization.ApiAuthOutcome.Unauthenticated,
                ApiAuthorization.Evaluate(LoopbackApiRequest(proof: false), rbac, HostEnvironmentInfo.HeadlessService, "view_results", failClosedWithoutApiKey: false));

            // The test-only model with no requirement keeps today's behaviour: the flag decides.
            Assert.Equal(ApiAuthorization.ApiAuthOutcome.Allowed,
                ApiAuthorization.Evaluate(LoopbackApiRequest(proof: false), rbac, HostEnvironmentInfo.BrowserHosted, "view_results", failClosedWithoutApiKey: false));
        }

        // ── Break-glass in every posture, from a principal with NO HttpContext (SC-05) ──

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            public FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        /// <summary>
        /// The principal a live circuit holds: what the per-request middleware built for the /_blazor
        /// request. <paramref name="sessionIdentityKey"/> non-null adds an authenticated session identity
        /// FIRST (the primary identity), as the cookie handler would. I3 (2d): the session identity and the proof
        /// come from the shipped builders (SqlTriageAuth.NewSessionIdentity, LocalAdministratorProof.NewTicket), stamped
        /// in <paramref name="rbac"/>'s sign-out store; a hand-built one would be signed out at the first read.
        /// </summary>
        private static ClaimsPrincipal CircuitPrincipal(RbacService rbac, bool proof, string? sessionIdentityKey = null)
        {
            var principal = sessionIdentityKey == null
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, sessionIdentityKey, sessionIdentityKey,
                    SQLTriage.Data.Models.AppRoles.Viewer, AuthProviders.Windows));
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "true") }));
            if (proof) principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-1-2-3-500", rbac)));
            return principal;
        }

        private static async Task<AppUserState> CircuitAsync(RbacService rbac, ClaimsPrincipal principal, AdminAuthService? adminAuth)
        {
            var services = new ServiceCollection();
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            if (adminAuth != null) services.AddSingleton(adminAuth);
            var state = new AppUserState(HostEnvironmentInfo.HeadlessService, rbac, services.BuildServiceProvider(),
                NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            return state;
        }

        private static IConfiguration AdminAuthConfig(string? hash = null, string? salt = null) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AdminAuth:Hash"] = hash ?? "",
                ["AdminAuth:Salt"] = salt ?? "",
            }).Build();

        private AdminAuthService NoPassword() => new(AdminAuthConfig(), new InstallProvenanceService(NewDir()));

        private AdminAuthService WithPassword()
        {
            var (hash, salt) = AdminAuthService.HashPassword("recovery-pass-123");
            return new AdminAuthService(AdminAuthConfig(hash, salt), new InstallProvenanceService(NewDir()));
        }

        private RbacService RbacIn(string? configJson, string? usersJson)
        {
            var dir = NewDir();
            if (configJson != null) File.WriteAllText(Path.Combine(dir, "rbac-config.json"), configJson);
            if (usersJson != null) File.WriteAllText(Path.Combine(dir, "rbac-users.json"), usersJson);
            return new RbacService(NullLogger<RbacService>.Instance,
                Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        private IEnumerable<(string Name, Func<RbacService> Make)> Postures()
        {
            var enabled = new RbacConfig { Enabled = true };
            enabled.Windows.Enabled = true;
            var enabledJson = JsonSerializer.Serialize(enabled);

            yield return ("Off", () => RbacIn(null, null));
            yield return ("Lapsed (store damaged)", () => RbacIn(enabledJson, "[{\"email\": \"x@contoso.com\", \"ro"));
            yield return ("ConfigDidNotLoad", () => RbacIn("{ this is not json", null));
            yield return ("Enforcing with no usable admin", () => RbacIn(enabledJson, "[]"));
        }

        [Fact]
        public async Task Break_glass_reaches_recovery_with_proof_in_every_posture()
        {
            foreach (var (name, make) in Postures())
            {
                var rbac = make();

                // Proof, no recovery password: the recovery surface opens.
                var open = await CircuitAsync(rbac, CircuitPrincipal(rbac, proof: true), NoPassword());
                Assert.True(open.IsLoopback, name);
                Assert.True(open.IsLoopbackTrusted, name);
                Assert.True(open.IsAuthorizedWithBreakGlass("settings"), $"{name}: proof, no password -> recovery");
                Assert.NotEqual(AppUserState.BreakGlassPosture.NotEligible, open.BreakGlassState);

                // Proof, recovery password set and not unlocked: gated by the password.
                var locked = await CircuitAsync(rbac, CircuitPrincipal(rbac, proof: true), WithPassword());
                if (rbac.DescribeEnforcementPosture().Kind != RbacService.PostureKind.Off)
                {
                    Assert.False(locked.IsAuthorizedWithBreakGlass("settings"), $"{name}: proof + locked password");
                    Assert.Equal(AppUserState.BreakGlassPosture.LockedNeedsPassword, locked.BreakGlassState);
                }

                // No proof: loopback alone reaches nothing on this host.
                var bare = await CircuitAsync(rbac, CircuitPrincipal(rbac, proof: false), NoPassword());
                Assert.True(bare.IsLoopback, name);
                Assert.False(bare.IsLoopbackTrusted, name);
                Assert.False(bare.IsBootstrapEligible, name);
                Assert.False(bare.IsAuthorizedWithBreakGlass("settings"), $"{name}: no proof -> nothing");
                Assert.Equal(AppUserState.BreakGlassPosture.NotEligible, bare.BreakGlassState);
            }
        }

        /// <summary>
        /// SB-02: a SESSION for a principal the store does not know (signed in, then removed, or a
        /// store that refuses everyone) does not stop the proof reaching break-glass.
        /// </summary>
        [Fact]
        public async Task A_session_the_store_does_not_know_still_reaches_break_glass_with_the_proof()
        {
            var enabled = new RbacConfig { Enabled = true };
            enabled.Windows.Enabled = true;
            var rbac = RbacIn(JsonSerializer.Serialize(enabled), "[{\"email\": \"x@contoso.com\", \"ro");

            var state = await CircuitAsync(rbac, CircuitPrincipal(rbac, proof: true, sessionIdentityKey: @"BOX\stranger"), NoPassword());

            Assert.True(state.IsAuthenticated);
            Assert.True(state.IsLoopbackTrusted);
            Assert.True(state.IsAuthorizedWithBreakGlass("settings"));
        }
    }
}
