/* In the name of God, the Merciful, the Compassionate */

using System;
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

namespace SQLTriage.Tests
{
    public class AppUserStateTests
    {
        private AppUserState NewState(HostEnvironmentInfo? host = null, RbacService? rbac = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "aus-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            rbac ??= new RbacService(NullLogger<RbacService>.Instance,
                Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));

            // Empty provider — AppUserState resolves AuthenticationStateProvider and
            // IHttpContextAccessor optionally, so an empty container exercises the
            // no-signal path (which must fail CLOSED, not open).
            var services = new ServiceCollection().BuildServiceProvider();

            return new AppUserState(
                host ?? HostEnvironmentInfo.BrowserHosted,
                rbac,
                services,
                NullLogger<AppUserState>.Instance);
        }

        // ── T9: default role is Viewer (most-restrictive default) ────────

        [Fact]
        public void DefaultRole_IsViewer_BeforeInitAsync()
        {
            // Arrange + Act: construct fresh AppUserState (no InitAsync called)
            var state = NewState();

            // Assert: Role defaults to Viewer (prevents privilege-escalation race in server mode)
            Assert.Equal(AppRoles.Viewer, state.Role);
            Assert.False(state.IsAdmin);
            Assert.False(state.IsOperator);
        }

        [Fact]
        public void SetRole_ToAdmin_UpdatesRole()
        {
            var state = NewState();

            state.SetRole(AppRoles.Admin);

            Assert.Equal(AppRoles.Admin, state.Role);
            Assert.True(state.IsAdmin);
        }

        [Fact]
        public void SetRole_ToOperator_IsNotAdmin()
        {
            var state = NewState();

            state.SetRole(AppRoles.Operator);

            Assert.Equal(AppRoles.Operator, state.Role);
            Assert.False(state.IsAdmin);
            Assert.True(state.IsOperator);
        }

        // ── I3 (lane bundle-u8-lan-sign-in): the live circuit after a sign-out in another browser ──
        // No clock: the store is bumped and the circuit read at once (Admits is checked on EVERY read).

        private const string ProofSid = "S-1-5-21-7-7-7-500";

        private sealed class FixedAuthState : AuthenticationStateProvider
        {
            private readonly ClaimsPrincipal _principal;
            public FixedAuthState(ClaimsPrincipal principal) => _principal = principal;
            public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_principal));
        }

        /// <summary>An RbacService over a temp dir whose store holds one enabled Local admin, admin@example.com.</summary>
        private static RbacService RbacWithLocalAdmin(bool enabled = false)
        {
            var dir = Path.Combine(Path.GetTempPath(), "aus-i3-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "rbac-config.json"), JsonSerializer.Serialize(new RbacConfig { Enabled = enabled }));
            File.WriteAllText(Path.Combine(dir, "rbac-users.json"), JsonSerializer.Serialize(new[]
            {
                new RbacUser { Email = "admin@example.com", DisplayName = "Admin", Provider = AuthProviders.Local, Role = AppRoles.Admin, Enabled = true },
            }));
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        /// <summary>
        /// The principal the per-request middleware builds for /_blazor: an optional session identity (from the SHIPPED
        /// builder), the loopback fact, and an optional proof stamp (from a proof the shipped builder issued).
        /// </summary>
        private static ClaimsPrincipal Circuit(RbacService rbac, string? sessionKey, bool loopback, string? proofSid)
        {
            var principal = sessionKey == null
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, sessionKey, sessionKey, AppRoles.Viewer, AuthProviders.Local));
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, loopback ? "true" : "false") }));
            if (proofSid != null)
                principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket(proofSid, rbac)));
            return principal;
        }

        private static async Task<AppUserState> ResolvedAsync(HostEnvironmentInfo host, RbacService rbac, ClaimsPrincipal principal)
        {
            var services = new ServiceCollection();
            services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(principal));
            var state = new AppUserState(host, rbac, services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            await state.InitAsync();
            return state;
        }

        /// <summary>
        /// P12: a session circuit whose user signed out in another browser reads as viewer and revoked at once, and STAYS
        /// so after a store refresh (the store still says Active for that user).
        /// </summary>
        [Fact]
        public async Task A_signed_out_session_circuit_drops_at_once_and_stays_dropped_after_a_store_refresh()
        {
            var rbac = RbacWithLocalAdmin();
            var state = await ResolvedAsync(HostEnvironmentInfo.BrowserHosted, rbac, Circuit(rbac, "admin@example.com", loopback: false, proofSid: null));
            Assert.Equal(AppRoles.Admin, state.Role);
            Assert.False(state.IsSignedOut);
            Assert.Equal("admin@example.com", state.ApprovingPrincipal);

            rbac.SignOutGenerations.Bump(new[] { "id:admin@example.com" });

            Assert.Equal(AppRoles.Viewer, state.Role);
            Assert.True(state.IsPrincipalRevoked);
            Assert.Null(state.ApprovingPrincipal);
            Assert.False(state.IsAuthorized("settings"));
            Assert.True(state.IsSignedOut);

            state.ExpireStoreCacheForTests();
            Assert.Equal(AppRoles.Viewer, state.Role);
            Assert.True(state.IsPrincipalRevoked);
            Assert.True(state.IsSignedOut);
        }

        /// <summary>
        /// P13: a proof circuit (shipped host, posture Off) whose proof holder signed out elsewhere loses the loopback hatch
        /// at once: IsLoopbackTrusted false, IsBootstrapEligible false, IsSignedOut true.
        /// </summary>
        [Fact]
        public async Task A_signed_out_proof_circuit_loses_the_loopback_hatch_at_once()
        {
            var rbac = RbacWithLocalAdmin();
            Assert.Equal(RbacService.PostureKind.Off, rbac.DescribeEnforcementPosture().Kind);
            var state = await ResolvedAsync(HostEnvironmentInfo.HeadlessService, rbac, Circuit(rbac, null, loopback: true, proofSid: ProofSid));
            Assert.True(state.IsLoopbackTrusted);
            Assert.True(state.IsBootstrapEligible);
            Assert.False(state.IsSignedOut);

            rbac.SignOutGenerations.Bump(new[] { "sid:" + ProofSid });

            Assert.False(state.IsLoopbackTrusted);
            Assert.False(state.IsBootstrapEligible);
            Assert.False(state.IsAuthorized("settings"));
            Assert.True(state.IsSignedOut);
        }

        /// <summary>IsSignedOut RUNS both re-checks: read FIRST after the bump, it is already true.</summary>
        [Fact]
        public async Task IsSignedOut_read_first_after_the_sign_out_is_true()
        {
            var rbac = RbacWithLocalAdmin();
            var proof = await ResolvedAsync(HostEnvironmentInfo.HeadlessService, rbac, Circuit(rbac, null, loopback: true, proofSid: ProofSid));
            var session = await ResolvedAsync(HostEnvironmentInfo.BrowserHosted, rbac, Circuit(rbac, "admin@example.com", loopback: false, proofSid: null));

            rbac.SignOutGenerations.Bump(new[] { "sid:" + ProofSid, "id:admin@example.com" });

            Assert.True(proof.IsSignedOut, "proof circuit: IsSignedOut read first");
            Assert.True(session.IsSignedOut, "session circuit: IsSignedOut read first");
        }

        /// <summary>
        /// A loopback circuit holding a local session AND another person's Windows proof: the two latches are separate,
        /// and the merged principal's PrimarySid is never the proof's (the stamp carries it under a private type).
        /// </summary>
        [Fact]
        public async Task A_session_and_a_proof_on_one_circuit_sign_out_separately()
        {
            var rbac = RbacWithLocalAdmin();

            var principal = Circuit(rbac, "admin@example.com", loopback: true, proofSid: ProofSid);
            Assert.Null(principal.FindFirstValue(ClaimTypes.PrimarySid));
            var sessionOut = await ResolvedAsync(HostEnvironmentInfo.HeadlessService, rbac, principal);
            Assert.True(sessionOut.IsLoopbackTrusted);
            rbac.SignOutGenerations.Bump(new[] { "id:admin@example.com" });
            Assert.Equal(AppRoles.Viewer, sessionOut.Role);
            Assert.True(sessionOut.IsSignedOut);
            Assert.True(sessionOut.IsLoopbackTrusted, "the session's sign-out took the other person's proof");

            var rbac2 = RbacWithLocalAdmin();
            var proofOut = await ResolvedAsync(HostEnvironmentInfo.HeadlessService, rbac2, Circuit(rbac2, "admin@example.com", loopback: true, proofSid: ProofSid));
            rbac2.SignOutGenerations.Bump(new[] { "sid:" + ProofSid });
            Assert.False(proofOut.IsLoopbackTrusted);
            Assert.Equal(AppRoles.Admin, proofOut.Role);   // the session is untouched
            Assert.True(proofOut.IsSignedOut);
        }

        /// <summary>
        /// C3-01 row: an authenticated circuit principal whose session identity carries no SignOutGeneration claim (only a
        /// hand-built principal can: the cookie event refuses it at the request) is signed out at the first read.
        /// </summary>
        [Fact]
        public async Task A_hand_built_session_identity_with_no_stamp_is_signed_out_at_the_first_read()
        {
            var rbac = RbacWithLocalAdmin();
            var handBuilt = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(SqlTriageAuthClaims.IdentityKey, "admin@example.com"),
                new Claim(SqlTriageAuthClaims.Provider, AuthProviders.Local),
            }, "Cookies"));
            var state = await ResolvedAsync(HostEnvironmentInfo.BrowserHosted, rbac, handBuilt);

            Assert.Equal(AppRoles.Viewer, state.Role);
            Assert.True(state.IsPrincipalRevoked);
            Assert.True(state.IsSignedOut);
        }

        /// <summary>
        /// A proof stamp with no sign-out key or claim (the old shape) is NOT trusted on a shipped host (fail closed), and
        /// such a circuit is not "signed out" by it (it never held a proof ticket).
        /// </summary>
        [Fact]
        public async Task An_old_shape_proof_stamp_is_not_trusted_on_a_shipped_host()
        {
            var rbac = RbacWithLocalAdmin();
            var principal = new ClaimsPrincipal(new ClaimsIdentity());
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "true") }));
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.LocalAdministrator, "true") }) { Label = LocalAdministratorProof.StampLabel });
            Assert.True(LocalAdministratorProof.FromPrincipal(principal));

            var state = await ResolvedAsync(HostEnvironmentInfo.HeadlessService, rbac, principal);

            Assert.False(state.IsLoopbackTrusted);
            Assert.False(state.IsSignedOut);
        }

        /// <summary>The desktop window, the test-only host model and the planted seams hold no ticket and are never re-checked.</summary>
        [Fact]
        public async Task Circuits_without_a_proof_ticket_are_never_signed_out_by_a_bump()
        {
            var rbac = RbacWithLocalAdmin();

            var desktop = NewState(HostEnvironmentInfo.Desktop, rbac);
            await desktop.InitAsync();
            var testModel = await ResolvedAsync(HostEnvironmentInfo.BrowserHosted, rbac, Circuit(rbac, null, loopback: true, proofSid: null));
            var planted = NewState(HostEnvironmentInfo.HeadlessService, rbac);
            planted.SetLoopbackTrustedForTests(true);
            Assert.True(testModel.IsLoopbackTrusted);

            rbac.SignOutGenerations.Bump(new[] { "sid:" + ProofSid, SignOutGenerations.NoSidProofKey, "id:admin@example.com" });

            Assert.False(desktop.IsSignedOut);
            Assert.True(desktop.IsLoopbackTrusted);
            Assert.True(testModel.IsLoopbackTrusted);
            Assert.False(testModel.IsSignedOut);
            Assert.True(planted.IsLoopbackTrusted);
            Assert.False(planted.IsSignedOut);
        }
    }
}
