/* In the name of God, the Merciful, the Compassionate */

// ── SB-01/SB-02: the Windows challenge's two modes and the sign-in outcome table ───────────────────
//
// Lane service-first-u8-stage4, stage 4a (C12). Tables 3.4 (mode), 3.5 (outcome) and 3.10 (proof
// cookie options), plus the SHIPPED SqlTriageAuth.CompleteWindowsSignIn driven with this process's own
// Windows identity and an INJECTED probe (ruling SC-16: no process-wide mutable seam), against a real
// cookie handler. No Negotiate handshake and no logon is made: the identity is WindowsIdentity.GetCurrent().

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class CompleteWindowsSignInTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        // ── 3.4 ──────────────────────────────────────────────────────────────

        [Fact]
        public void Challenge_mode_matches_the_table()
        {
            foreach (var requires in new[] { false, true })
            foreach (var loopback in new[] { false, true })
                Assert.Equal(WindowsChallengeMode.SignIn, WindowsChallenge.Mode(windowsEnabled: true, requires, loopback));

            Assert.Equal(WindowsChallengeMode.ProofOnly, WindowsChallenge.Mode(windowsEnabled: false, requiresAdmin: true, loopback: true));
            Assert.Equal(WindowsChallengeMode.Disabled, WindowsChallenge.Mode(windowsEnabled: false, requiresAdmin: true, loopback: false));
            Assert.Equal(WindowsChallengeMode.Disabled, WindowsChallenge.Mode(windowsEnabled: false, requiresAdmin: false, loopback: true));
            Assert.Equal(WindowsChallengeMode.Disabled, WindowsChallenge.Mode(windowsEnabled: false, requiresAdmin: false, loopback: false));
        }

        // ── 3.5: the oracle is the brief's table, row for row, first match wins ─────

        private static WindowsSignInOutcome Oracle(WindowsChallengeMode mode, bool loopback, bool isMember, bool storeAccepted, bool postureOff, bool requiresAdmin)
        {
            var minted = mode != WindowsChallengeMode.Disabled && loopback && isMember;
            return mode switch
            {
                WindowsChallengeMode.ProofOnly when minted => WindowsSignInOutcome.ProofCookieOnly,
                WindowsChallengeMode.ProofOnly => WindowsSignInOutcome.NotLocalAdmin,
                WindowsChallengeMode.SignIn when storeAccepted => WindowsSignInOutcome.Session,
                WindowsChallengeMode.SignIn when minted => WindowsSignInOutcome.ProofCookieOnly,
                WindowsChallengeMode.SignIn when postureOff && requiresAdmin && loopback => WindowsSignInOutcome.NotLocalAdmin,
                WindowsChallengeMode.SignIn => WindowsSignInOutcome.AccessDenied,
                _ => WindowsSignInOutcome.WindowsDisabled,
            };
        }

        [Fact]
        public void Outcome_matches_the_table()
        {
            var bools = new[] { false, true };
            var rows = 0;
            foreach (var mode in Enum.GetValues<WindowsChallengeMode>())
            foreach (var loopback in bools)
            foreach (var member in bools)
            foreach (var accepted in bools)
            foreach (var off in bools)
            foreach (var requires in bools)
            {
                Assert.Equal(Oracle(mode, loopback, member, accepted, off, requires),
                    WindowsSignIn.Outcome(mode, loopback, member, accepted, off, requires));
                Assert.Equal(mode != WindowsChallengeMode.Disabled && loopback && member, WindowsSignIn.MintsProof(mode, loopback, member));
                rows++;
            }
            Assert.Equal(3 * 32, rows);
        }

        // ── 3.10 ─────────────────────────────────────────────────────────────

        /// <summary>
        /// The auth services over <paramref name="rbac"/>'s config, with THAT RbacService registered: the cookie events
        /// resolve it from the request's services to check the sign-out store (I3, lane bundle-u8-lan-sign-in), and a
        /// replayed cookie with no resolvable store is refused.
        /// </summary>
        private static ServiceProvider Services(RbacService rbac, string cookieTag = "Svc.5150")
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(rbac);
            services.AddSqlTriageAuth(rbac.Config, loopbackAdminProof: true, cookieTag: cookieTag);
            return services.BuildServiceProvider();
        }

        [Fact]
        public void Proof_cookie_options_are_the_ruled_ones()
        {
            using var sp = Services(RbacWith(null));
            var proof = sp.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(LocalAdministratorProof.Scheme);

            Assert.Equal(".SQLTriage.LocalAdminProof.Svc.5150", proof.Cookie.Name);
            Assert.True(proof.Cookie.HttpOnly);
            Assert.Equal(SameSiteMode.Strict, proof.Cookie.SameSite);
            Assert.Equal(CookieSecurePolicy.SameAsRequest, proof.Cookie.SecurePolicy);
            Assert.Equal(TimeSpan.FromHours(8), proof.ExpireTimeSpan);   // Adrian, risk accepted 2026-10-10
            Assert.True(proof.SlidingExpiration);

            // Only ever authenticated, never challenged.
            var auth = sp.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
            Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, auth.DefaultScheme);
            Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, auth.DefaultChallengeScheme);

            // SB-29: the session cookie is tagged too.
            var session = sp.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
            Assert.Equal(".SQLTriage.Svc.5150", session.Cookie.Name);
        }

        /// <summary>
        /// I3 (lane bundle-u8-lan-sign-in, C3-02): the SET, enumerated from the scheme registry, never a hand list.
        /// (1) EVERY cookie scheme (session and proof today) checks tickets against the sign-out store: its
        /// OnValidatePrincipal IS SignOutGenerations.ValidateTicketAsync (equality, never "is set": the framework default
        /// is a non-null no-op). (2) EVERY remote (OAuth) scheme stamps the ticket it signs in: its OnTicketReceived IS
        /// SignOutGenerations.StampExternalTicket. A cookie or OAuth scheme added later, or one assignment dropped, goes
        /// red here; nothing else on this box can see it (no Google or Microsoft tenant: UNTESTED live).
        /// </summary>
        [Fact]
        public async Task Every_ticket_scheme_is_wired_to_the_sign_out_store()
        {
            var config = new RbacConfig();
            config.Google.Enabled = true;
            config.Google.ClientId = "1234.apps.googleusercontent.com";
            config.Google.ClientSecret = "a-real-secret";
            config.Microsoft.Enabled = true;
            config.Microsoft.ClientId = "00000000-0000-0000-0000-000000000000";
            config.Microsoft.ClientSecret = "a-real-secret";
            var rbac = RbacWith(config);
            Assert.True(RbacService.IsOAuthProviderUsable(rbac.Config.Google), "precondition: Google usable");
            Assert.True(RbacService.IsOAuthProviderUsable(rbac.Config.Microsoft), "precondition: Microsoft usable");
            using var sp = Services(rbac);

            var schemes = (await sp.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).ToList();
            var cookieOptions = sp.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            var validate = (Func<CookieValidatePrincipalContext, Task>)SignOutGenerations.ValidateTicketAsync;
            var stamp = (Func<TicketReceivedContext, Task>)SignOutGenerations.StampExternalTicket;

            var cookieSchemes = 0;
            var remoteSchemes = 0;
            foreach (var scheme in schemes)
            {
                if (scheme.HandlerType == typeof(CookieAuthenticationHandler))
                {
                    cookieSchemes++;
                    Assert.Equal(validate, cookieOptions.Get(scheme.Name).Events.OnValidatePrincipal);
                    continue;
                }

                var optionsType = RemoteOptionsTypeOf(scheme.HandlerType);
                if (optionsType == null) continue;
                remoteSchemes++;
                var monitor = sp.GetRequiredService(typeof(IOptionsMonitor<>).MakeGenericType(optionsType));
                var options = (RemoteAuthenticationOptions)monitor.GetType().GetMethod("Get", new[] { typeof(string) })!.Invoke(monitor, new object?[] { scheme.Name })!;
                Assert.Equal(stamp, options.Events.OnTicketReceived);
            }

            Assert.True(cookieSchemes >= 2, "expected the session and the proof cookie schemes, found " + cookieSchemes);
            Assert.Equal(2, remoteSchemes);   // Google and Microsoft
        }

        /// <summary>
        /// a shipped browser host (loopbackAdminProof) has PersistNtlmCredentials OFF, so a sign-out leaves no authenticated
        /// NTLM connection behind for a later request on the same connection to ride. The framework default is on.
        /// </summary>
        [Fact]
        public void Negotiate_is_registered_with_PersistNtlmCredentials_off()
        {
            using var sp = Services(RbacWith(null));
            var negotiate = sp.GetRequiredService<IOptionsMonitor<NegotiateOptions>>().Get(NegotiateDefaults.AuthenticationScheme);
            Assert.False(negotiate.PersistNtlmCredentials);
        }

        /// <summary>The TOptions of a handler deriving from RemoteAuthenticationHandler&lt;TOptions&gt;, or null.</summary>
        private static Type? RemoteOptionsTypeOf(Type? handler)
        {
            for (var t = handler; t != null; t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(RemoteAuthenticationHandler<>))
                    return t.GetGenericArguments()[0];
            return null;
        }

        // ── The shipped completion, driven ───────────────────────────────────

        private RbacService RbacWith(RbacConfig? config)
        {
            var dir = Path.Combine(Path.GetTempPath(), "sqlt-winsignin-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            if (config != null) File.WriteAllText(Path.Combine(dir, "rbac-config.json"), JsonSerializer.Serialize(config));
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        /// <summary>Enforcing, Windows on, and a store that would AUTO-CREATE an admin for anyone (the worst case for ProofOnly).</summary>
        private static RbacConfig AutoAdminConfig(bool windowsEnabled = true) => new()
        {
            Enabled = true,
            RequireExplicitAccess = false,
            DefaultRole = AppRoles.Admin,
            Windows = new WindowsAuthConfig { Enabled = windowsEnabled },
        };

        private sealed record Completion(string Location, List<string> SetCookies, DefaultHttpContext Context);

        private static async Task<Completion> CompleteAsync(
            ServiceProvider sp, RbacService rbac, HostEnvironmentInfo host, WindowsChallengeMode mode, bool loopback, bool probeSays,
            string? cookie = null)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            var ctx = new DefaultHttpContext { RequestServices = sp.CreateScope().ServiceProvider };
            ctx.Request.Scheme = "http";
            ctx.Request.Host = new HostString("localhost", 5150);
            ctx.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.10");
            if (cookie != null) ctx.Request.Headers.Cookie = cookie;

            var probed = 0;
            var result = await SqlTriageAuth.CompleteWindowsSignIn(ctx, rbac, host, principal, mode, loopback,
                _ => { probed++; return new LocalAdministratorProof.Reading(probeSays, probeSays ? 0x10u : null, null); });
            await result.ExecuteAsync(ctx);

            Assert.True(probed <= 1);
            return new Completion(ctx.Response.Headers.Location.ToString(),
                ctx.Response.Headers.SetCookie.Select(c => c ?? "").ToList(), ctx);
        }

        /// <summary>ANY Set-Cookie for the name (a mint OR an expiry). Used for "touched nothing" negatives.</summary>
        private static bool Sets(Completion c, string cookieName) => c.SetCookies.Any(s => s.StartsWith(cookieName + "=", StringComparison.Ordinal));

        /// <summary>A Set-Cookie for the name with a NON-EMPTY value: the cookie was issued (LC-01 split).</summary>
        private static bool Mints(Completion c, string cookieName)
            => c.SetCookies.Any(s => s.StartsWith(cookieName + "=", StringComparison.Ordinal) && !s.StartsWith(cookieName + "=;", StringComparison.Ordinal));

        /// <summary>A Set-Cookie for the name with an EMPTY value and the 1970 expiry: the cookie was cleared (LC-01 split).</summary>
        private static bool Expires(Completion c, string cookieName)
            => c.SetCookies.Any(s => s.StartsWith(cookieName + "=;", StringComparison.Ordinal)
                                     && s.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

        [Fact]
        public async Task Proof_only_mode_never_records_a_login()
        {
            if (!OperatingSystem.IsWindows()) return;

            foreach (var member in new[] { true, false })
            {
                var rbac = RbacWith(AutoAdminConfig(windowsEnabled: false));
                using var sp = Services(rbac);
                var before = rbac.GetUsers().Count;

                var c = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, WindowsChallengeMode.ProofOnly, loopback: true, probeSays: member);

                Assert.Equal(before, rbac.GetUsers().Count);   // no user created or recorded, whatever the store would do
                Assert.False(Sets(c, ".SQLTriage.Svc.5150"), "ProofOnly issued a SESSION cookie");
                if (member)
                {
                    Assert.Equal("/", c.Location);
                    Assert.True(Mints(c, ".SQLTriage.LocalAdminProof.Svc.5150"), "a member got no proof");
                }
                else
                {
                    Assert.Equal("/auth/login?error=not_local_admin", c.Location);
                    Assert.False(Sets(c, ".SQLTriage.LocalAdminProof.Svc.5150"), "a non-member got a proof");
                }
            }
        }

        [Fact]
        public async Task Desktop_server_mode_names_the_window_when_refusing()
        {
            if (!OperatingSystem.IsWindows()) return;
            var rbac = RbacWith(null);
            using var sp = Services(rbac, "Srv.5150");
            var c = await CompleteAsync(sp, rbac, HostEnvironmentInfo.DesktopServerMode, WindowsChallengeMode.ProofOnly, loopback: true, probeSays: false);
            Assert.Equal("/auth/login?error=not_local_admin_desktop", c.Location);
        }

        /// <summary>SB-02: a store that refuses the user does not stop the proof (break-glass needs it exactly then).</summary>
        [Fact]
        public async Task A_store_refusal_still_mints_the_proof_for_a_local_administrator()
        {
            if (!OperatingSystem.IsWindows()) return;

            var refusing = new RbacConfig { Enabled = true, RequireExplicitAccess = true, Windows = new WindowsAuthConfig { Enabled = true } };
            var rbac = RbacWith(refusing);
            using var sp = Services(rbac);

            var c = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, WindowsChallengeMode.SignIn, loopback: true, probeSays: true);

            Assert.Empty(rbac.GetUsers());
            Assert.Equal("/", c.Location);
            Assert.True(Mints(c, ".SQLTriage.LocalAdminProof.Svc.5150"), "store refused and the proof was not minted");
            Assert.False(Sets(c, ".SQLTriage.Svc.5150"), "a refused user got a session");

            // ... and from the network the same refusal mints nothing (MayMint is loopback-only).
            var lan = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, WindowsChallengeMode.SignIn, loopback: false, probeSays: true);
            Assert.Equal("/auth/login?error=access_denied", lan.Location);
            Assert.True(lan.SetCookies.Count == 0, "a refused LAN sign-in set cookies: " + SetCookieText.Describe(lan.SetCookies));
        }

        [Fact]
        public async Task The_session_cookie_never_carries_the_proof()
        {
            if (!OperatingSystem.IsWindows()) return;

            var rbac = RbacWith(AutoAdminConfig());
            using var sp = Services(rbac);

            var c = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, WindowsChallengeMode.SignIn, loopback: true, probeSays: true);
            Assert.Equal("/", c.Location);
            Assert.True(Mints(c, ".SQLTriage.Svc.5150"));
            Assert.True(Mints(c, ".SQLTriage.LocalAdminProof.Svc.5150"));

            // Replay ONLY the session cookie and authenticate it: no proof claim, and FromPrincipal is false.
            var session = c.SetCookies.First(s => s.StartsWith(".SQLTriage.Svc.5150=", StringComparison.Ordinal));
            var replay = new DefaultHttpContext { RequestServices = sp.CreateScope().ServiceProvider };
            replay.Request.Headers.Cookie = session.Split(';')[0];
            var result = await replay.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            Assert.True(result.Succeeded);
            Assert.False(result.Principal!.HasClaim(c => c.Type == SqlTriageAuthClaims.LocalAdministrator));
            Assert.False(LocalAdministratorProof.FromPrincipal(result.Principal));

            // Replay ONLY the proof cookie: it authenticates on its own scheme and carries exactly two claims.
            var proofCookie = c.SetCookies.First(s => s.StartsWith(".SQLTriage.LocalAdminProof.Svc.5150=", StringComparison.Ordinal));
            var replayProof = new DefaultHttpContext { RequestServices = sp.CreateScope().ServiceProvider };
            replayProof.Request.Headers.Cookie = proofCookie.Split(';')[0];
            var proof = await LocalAdministratorProof.AuthenticateAsync(replayProof);
            Assert.NotNull(proof);
            Assert.Equal(new[] { ClaimTypes.PrimarySid, SqlTriageAuthClaims.LocalAdministrator }.OrderBy(t => t),
                proof!.Claims.Select(cl => cl.Type).Where(t => t == ClaimTypes.PrimarySid || t == SqlTriageAuthClaims.LocalAdministrator).OrderBy(t => t));
            Assert.False(proof.HasClaim(cl => cl.Type == ClaimTypes.Role));
        }

        /// <summary>
        /// INVARIANT I2 (G1-04 / LC-06): a Windows sign-in that does NOT mint clears a proof the request
        /// CARRIES, in both modes: ProofOnly non-member (NotLocalAdmin) and SignIn non-member whom the store
        /// accepts (Session: the session cookie is set and the leftover proof is expired, so no break-glass
        /// reach rides on top of the role). A member carrying a proof keeps it (re-minted, not expired).
        /// </summary>
        [Fact]
        public async Task A_windows_sign_in_that_does_not_mint_clears_a_carried_proof()
        {
            if (!OperatingSystem.IsWindows()) return;
            const string ProofName = ".SQLTriage.LocalAdminProof.Svc.5150";

            foreach (var mode in new[] { WindowsChallengeMode.ProofOnly, WindowsChallengeMode.SignIn })
            {
                var rbac = RbacWith(AutoAdminConfig(windowsEnabled: mode == WindowsChallengeMode.SignIn));
                using var sp = Services(rbac);

                // An earlier administrator's proof, minted by the shipped completion on this browser.
                var first = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, mode, loopback: true, probeSays: true);
                Assert.True(Mints(first, ProofName), mode + ": the setup sign-in minted no proof");
                var carried = first.SetCookies.First(s => s.StartsWith(ProofName + "=", StringComparison.Ordinal)).Split(';')[0];

                // A later Windows identity that reads a NON-member, on the same browser.
                var c = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, mode, loopback: true, probeSays: false, cookie: carried);
                Assert.True(Expires(c, ProofName), mode + ": a non-member's sign-in left the carried proof in place: " + SetCookieText.Describe(c.SetCookies));
                Assert.False(Mints(c, ProofName), mode + ": a non-member was issued a proof");
                if (mode == WindowsChallengeMode.ProofOnly)
                {
                    Assert.Equal("/auth/login?error=not_local_admin", c.Location);
                    Assert.False(Sets(c, ".SQLTriage.Svc.5150"), "ProofOnly issued a SESSION cookie");
                }
                else
                {
                    Assert.Equal("/", c.Location);   // Session: the store accepted the non-member
                    Assert.True(Mints(c, ".SQLTriage.Svc.5150"), "SignIn: the accepted non-member got no session");
                }

                // A member carrying a proof keeps it: re-minted, never expired.
                var member = await CompleteAsync(sp, rbac, HostEnvironmentInfo.HeadlessService, mode, loopback: true, probeSays: true, cookie: carried);
                Assert.True(Mints(member, ProofName), mode + ": a member lost the proof");
                Assert.False(Expires(member, ProofName), mode + ": a member's proof was expired");
            }
        }
    }
}
