/* In the name of God, the Merciful, the Compassionate */

// ── E18: sign-out is a POST with an antiforgery token (lane service-first-u8, C7.2) ────────────────
//
// GET /auth/logout used to sign out, so any page the operator opened could sign them out with an
// <img> tag. Now GET renders a one-button form and POST signs out only with a valid antiforgery token.
// Driven over a real socket against the shipped endpoints (ApiSurfaceHost composes the shipped auth
// pipeline). Cookies are carried by hand so every Set-Cookie the server sends is visible to the test.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class LogoutIsPostTests
    {
        // SB-29 / SC-20: the shipped hosts tag their session cookie (".SQLTriage.Svc.{port}" on the
        // service, ".SQLTriage.Srv.{port}" in server mode), so this host is tagged the same way and the
        // name is checked against what the cookie handler REGISTERED, not pinned to the framework default.
        private const string CookieTag = "Svc.5150";
        private static readonly string AuthCookie = SQLTriage.Data.Services.SqlTriageAuth.SessionCookiePrefix + CookieTag;

        private static RbacConfig EnforcingConfig() => new()
        {
            Enabled = true,
            Windows = new WindowsAuthConfig { Enabled = true },
        };

        private static RbacUser WindowsAdmin() => new()
        {
            Email = ApiSurfaceHost.AdminPrincipal,
            DisplayName = "API Admin",
            Provider = AuthProviders.Windows,
            Role = AppRoles.Admin,
            Enabled = true,
        };

        /// <summary>A minimal cookie jar: name -> value, fed from Set-Cookie, sent as one Cookie header.</summary>
        private sealed class Jar
        {
            public readonly Dictionary<string, string> Cookies = new(StringComparer.Ordinal);

            public List<string> Absorb(HttpResponseMessage r)
            {
                var set = r.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToList() : new List<string>();
                foreach (var c in set)
                {
                    var pair = c.Split(';')[0];
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var name = pair[..eq];
                    var value = pair[(eq + 1)..];
                    if (value.Length == 0) Cookies.Remove(name); else Cookies[name] = value;
                }
                return set;
            }

            /// <summary>A saved copy of this jar's cookies, as an attacker who copied them would hold.</summary>
            public Jar Copy()
            {
                var copy = new Jar();
                foreach (var kv in Cookies) copy.Cookies[kv.Key] = kv.Value;
                return copy;
            }

            public HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
            {
                var m = new HttpRequestMessage(method, path) { Content = content };
                if (Cookies.Count > 0)
                    m.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", Cookies.Select(kv => kv.Key + "=" + kv.Value)));
                return m;
            }
        }

        private static async Task<(ApiSurfaceHost Host, HttpClient Client, Jar Jar)> SignedInAsync()
        {
            var host = await ApiSurfaceHost.StartAsync(config: EnforcingConfig(), users: new[] { WindowsAdmin() }, cookieTag: CookieTag);
            Assert.Equal(AuthCookie, host.SessionCookieName);
            var client = ApiSurfaceHost.Client(host.LoopbackBase);
            var jar = new Jar();
            using var signIn = await client.SendAsync(jar.Request(HttpMethod.Get,
                ApiSurfaceHost.TestSignInPath + "?principal=" + Uri.EscapeDataString(ApiSurfaceHost.AdminPrincipal)));
            Assert.True(signIn.IsSuccessStatusCode, "test sign-in returned " + (int)signIn.StatusCode);
            jar.Absorb(signIn);
            Assert.True(jar.Cookies.ContainsKey(AuthCookie), "the test sign-in issued no auth cookie");
            return (host, client, jar);
        }

        private static async Task<string> MeAsync(HttpClient client, Jar jar)
        {
            using var r = await client.SendAsync(jar.Request(HttpMethod.Get, "/auth/me"));
            return await r.Content.ReadAsStringAsync();
        }

        private static bool ExpiresTheAuthCookie(IEnumerable<string> setCookies)
            => setCookies.Any(c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal)
                                   && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

        private static bool Expires(IEnumerable<string> setCookies, string name)
            => setCookies.Any(c => c.StartsWith(name + "=;", StringComparison.Ordinal)
                                   && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

        /// <summary>GET /auth/logout, absorb its antiforgery cookie, and return the form's token field.</summary>
        private static async Task<FormUrlEncodedContent> LogoutFormAsync(HttpClient client, Jar jar)
        {
            using var page = await client.SendAsync(jar.Request(HttpMethod.Get, "/auth/logout"));
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            jar.Absorb(page);
            var m = Regex.Match(html, "<input type='hidden' name='([^']+)' value='([^']+)' />");
            Assert.True(m.Success, "the sign-out form carries no antiforgery field");
            return new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [WebUtility.HtmlDecode(m.Groups[1].Value)] = WebUtility.HtmlDecode(m.Groups[2].Value),
            });
        }

        // ── I1 (G1-04): sign-out clears EVERY artefact that can admit the browser ──────────────────
        // SqlTriageAuth.SignOutEverySchemeAsync enumerates the scheme registry. Test (d) of the brief, a
        // host WITHOUT the proof scheme, is POST_with_a_valid_antiforgery_token_signs_out above (the
        // default BrowserHosted host registers no proof scheme; LC-09). The IL census of sign-out sites is
        // SignOutSiteCensusTests.

        /// <summary>
        /// (a) The live repro shape (stage 4a gate lens 2, b2-logout): posture Off on the headless service,
        /// a proof and NO session. Before: the loopback app page is admitted and /auth/me says
        /// bootstrapEligible:true. An accepted sign-out expires the proof cookie; replaying what the jar
        /// keeps is then NOT admitted and bootstrapEligible is false.
        /// </summary>
        [Fact]
        public async Task POST_signs_out_the_proof_only_browser_in_posture_off()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);
            using var client = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            var jar = new Jar();
            var proofName = LocalAdministratorProof.CookieName(null);

            using (var minted = await client.SendAsync(jar.Request(HttpMethod.Get, InteractiveAppAdmissionHost.TestProofPath)))
            {
                Assert.True(minted.IsSuccessStatusCode, "test proof returned " + (int)minted.StatusCode);
                jar.Absorb(minted);
            }
            Assert.True(jar.Cookies.ContainsKey(proofName), "the test proof issued no proof cookie");
            var copy = jar.Copy();   // I3 (a, proof-only): a saved copy of this browser's proof

            using (var before = await client.SendAsync(jar.Request(HttpMethod.Get, "/query")))
            {
                Assert.Equal(HttpStatusCode.OK, before.StatusCode);
                Assert.Contains(InteractiveAppAdmissionHost.InteractiveAppMarker, await before.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Contains("\"bootstrapEligible\":true", await MeAsync(client, jar), StringComparison.Ordinal);

            var form = await LogoutFormAsync(client, jar);
            using var post = await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout", form));
            var set = jar.Absorb(post);
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);   // (e) a recorded sign-out lands on text 6
            Assert.True(Expires(set, proofName), "an accepted sign-out left the proof cookie: " + SetCookieText.Describe(set));
            Assert.False(jar.Cookies.ContainsKey(proofName));

            using (var after = await client.SendAsync(jar.Request(HttpMethod.Get, "/query")))
            {
                Assert.NotEqual(HttpStatusCode.OK, after.StatusCode);
                Assert.DoesNotContain(InteractiveAppAdmissionHost.InteractiveAppMarker, await after.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Contains("\"bootstrapEligible\":false", await MeAsync(client, jar), StringComparison.Ordinal);

            // I3 (a, proof-only): the COPY taken before the sign-out is refused too.
            using (var replay = await client.SendAsync(copy.Request(HttpMethod.Get, "/query")))
            {
                Assert.NotEqual(HttpStatusCode.OK, replay.StatusCode);
                Assert.DoesNotContain(InteractiveAppAdmissionHost.InteractiveAppMarker, await replay.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            Assert.Contains("\"bootstrapEligible\":false", await MeAsync(client, copy), StringComparison.Ordinal);
        }

        /// <summary>
        /// (b) + (c) Enforcing posture, session AND proof: a REFUSED sign-out (no form token) expires
        /// NEITHER cookie; one accepted sign-out expires BOTH.
        /// </summary>
        [Fact]
        public async Task POST_expires_the_session_and_the_proof_together_and_a_refused_POST_expires_neither()
        {
            await using var host = await ApiSurfaceHost.StartAsync(config: EnforcingConfig(), users: new[] { WindowsAdmin() },
                hostInfo: HostEnvironmentInfo.HeadlessService, cookieTag: CookieTag);
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);
            var jar = new Jar();
            var proofName = LocalAdministratorProof.CookieName(CookieTag);

            using (var signIn = await client.SendAsync(jar.Request(HttpMethod.Get,
                ApiSurfaceHost.TestSignInPath + "?principal=" + Uri.EscapeDataString(ApiSurfaceHost.AdminPrincipal))))
            {
                Assert.True(signIn.IsSuccessStatusCode, "test sign-in returned " + (int)signIn.StatusCode);
                jar.Absorb(signIn);
            }
            using (var minted = await client.SendAsync(jar.Request(HttpMethod.Get, ApiSurfaceHost.TestProofPath)))
            {
                Assert.True(minted.IsSuccessStatusCode, "test proof returned " + (int)minted.StatusCode);
                jar.Absorb(minted);
            }
            Assert.True(jar.Cookies.ContainsKey(AuthCookie), "no session cookie");
            Assert.True(jar.Cookies.ContainsKey(proofName), "no proof cookie");

            // (c) refused: the antiforgery cookie is present, the form field is not.
            var form = await LogoutFormAsync(client, jar);
            using (var refused = await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout",
                new FormUrlEncodedContent(new Dictionary<string, string>()))))
            {
                var none = jar.Absorb(refused);
                Assert.Equal("/auth/logout", refused.Headers.Location?.OriginalString);
                Assert.False(Expires(none, AuthCookie), "a refused sign-out expired the session: " + SetCookieText.Describe(none));
                Assert.False(Expires(none, proofName), "a refused sign-out expired the proof: " + SetCookieText.Describe(none));
            }
            Assert.Contains("\"authenticated\":true", await MeAsync(client, jar), StringComparison.Ordinal);

            // (b) accepted: both expired by ONE response.
            using var post = await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout", form));
            var set = jar.Absorb(post);
            Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);   // (e) a recorded sign-out lands on text 6
            Assert.True(Expires(set, AuthCookie), "the accepted sign-out left the session cookie: " + SetCookieText.Describe(set));
            Assert.True(Expires(set, proofName), "the accepted sign-out left the proof cookie: " + SetCookieText.Describe(set));
            Assert.Contains("\"authenticated\":false", await MeAsync(client, jar), StringComparison.Ordinal);
            Assert.Contains("\"bootstrapEligible\":false", await MeAsync(client, jar), StringComparison.Ordinal);
        }

        // ── I3 (lane bundle-u8-lan-sign-in, Adrian: "every browser for that user") ─────────────────────
        // A sign-out ends that principal's sign-in in EVERY browser, copies included, and survives a restart
        // (the restart row is SignOutGenerationsTests). Driven over a real socket against the shipped pipeline.

        private static FormUrlEncodedContent EmptyForm() => new(new Dictionary<string, string>());

        /// <summary>Signs a fresh jar in from <paramref name="client"/> through the host's test sign-in (the shipped issuer).</summary>
        private static async Task<Jar> SignInJarAsync(HttpClient client, string path)
        {
            var jar = new Jar();
            using var signIn = await client.SendAsync(jar.Request(HttpMethod.Get, path));
            Assert.True(signIn.IsSuccessStatusCode, "test sign-in returned " + (int)signIn.StatusCode);
            jar.Absorb(signIn);
            return jar;
        }

        /// <summary>True when a LAN request carrying <paramref name="jar"/> is served the interactive application.</summary>
        private static async Task<bool> AdmittedAsync(HttpClient lan, Jar jar)
        {
            using var r = await lan.SendAsync(jar.Request(HttpMethod.Get, "/query"));
            return r.StatusCode == HttpStatusCode.OK
                   && (await r.Content.ReadAsStringAsync()).Contains(InteractiveAppAdmissionHost.InteractiveAppMarker, StringComparison.Ordinal);
        }

        private static async Task<HttpResponseMessage> PostLogoutAsync(HttpClient client, Jar jar)
        {
            var form = await LogoutFormAsync(client, jar);
            return await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout", form));
        }

        /// <summary>
        /// I3 (a), session: a copy of a LAN session cookie taken before the sign-out is refused at admission
        /// afterwards, and /auth/me reads it as anonymous. (c): signing in again after the sign-out is admitted.
        /// </summary>
        [Fact]
        public async Task A_copied_session_cookie_is_refused_after_sign_out_and_a_new_sign_in_is_admitted()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            using var lan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase);

            var jar = await SignInJarAsync(lan, InteractiveAppAdmissionHost.TestSignInPath);
            var copy = jar.Copy();
            Assert.True(await AdmittedAsync(lan, copy), "control: the copy is admitted before the sign-out");

            using (var post = await PostLogoutAsync(lan, jar))
            {
                Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
                Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);
            }

            Assert.False(await AdmittedAsync(lan, copy), "a copy of the session cookie still admits after its user signed out");
            Assert.Contains("\"authenticated\":false", await MeAsync(lan, copy), StringComparison.Ordinal);

            // (c) signs in again: a new ticket at the new generation.
            var again = await SignInJarAsync(lan, InteractiveAppAdmissionHost.TestSignInPath);
            Assert.True(await AdmittedAsync(lan, again), "a sign-in after the sign-out was refused");
        }

        /// <summary>
        /// I3 (b): two browsers signed in as the same user; one signs out; the other's next request is refused.
        /// </summary>
        [Fact]
        public async Task A_sign_out_in_one_browser_ends_the_same_users_sign_in_in_another()
        {
            await using var host = await InteractiveAppAdmissionHost.StartAsync();
            using var lan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase);

            var browserA = await SignInJarAsync(lan, InteractiveAppAdmissionHost.TestSignInPath);
            var browserB = await SignInJarAsync(lan, InteractiveAppAdmissionHost.TestSignInPath);
            Assert.True(await AdmittedAsync(lan, browserB), "control: browser B is admitted before A signs out");

            using (var post = await PostLogoutAsync(lan, browserA))
                Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);

            Assert.False(await AdmittedAsync(lan, browserB), "browser B is still admitted after the same user signed out in browser A");
        }

        /// <summary>
        /// I3 (a2): admission exempts /api, so the copy must be refused there too. The replayed session copy on an /api
        /// read that needs a session answers exactly what the same read answers with no cookie.
        /// </summary>
        [Fact]
        public async Task A_copied_session_cookie_on_the_api_answers_as_no_cookie_after_sign_out()
        {
            await using var host = await ApiSurfaceHost.StartAsync(config: EnforcingConfig(),
                users: new[] { WindowsAdmin(), WindowsViewer() });
            using var lan = ApiSurfaceHost.Client(host.NonLoopbackBase);
            const string read = "/api/v1/checks/summary";

            var jar = await SignInJarAsync(lan, ApiSurfaceHost.TestSignInPath + "?principal=" + Uri.EscapeDataString(ApiSurfaceHost.ViewerPrincipal));
            var copy = jar.Copy();
            using (var before = await lan.SendAsync(copy.Request(HttpMethod.Get, read)))
                Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            HttpStatusCode anonymous;
            using (var none = await lan.SendAsync(new Jar().Request(HttpMethod.Get, read)))
                anonymous = none.StatusCode;
            Assert.NotEqual(HttpStatusCode.OK, anonymous);

            using (var post = await PostLogoutAsync(lan, jar))
                Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);

            using var replay = await lan.SendAsync(copy.Request(HttpMethod.Get, read));
            Assert.Equal(anonymous, replay.StatusCode);
        }

        /// <summary>
        /// I3 (a2), proof: on a host that requires the proof, in posture Off, the replayed proof-only copy on an /api read
        /// the hatch allowed answers what a loopback caller with no proof gets.
        /// </summary>
        [Fact]
        public async Task A_copied_proof_on_the_api_answers_as_no_proof_after_sign_out()
        {
            // Desktop server mode: a host that requires the proof AND maps /api in production.
            await using var host = await ApiSurfaceHost.StartAsync(hostInfo: HostEnvironmentInfo.DesktopServerMode);
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);
            const string read = "/api/v1/checks/summary";

            var jar = await SignInJarAsync(client, ApiSurfaceHost.TestProofPath);
            var copy = jar.Copy();
            using (var before = await client.SendAsync(copy.Request(HttpMethod.Get, read)))
                Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            HttpStatusCode noProof;
            using (var none = await client.SendAsync(new Jar().Request(HttpMethod.Get, read)))
                noProof = none.StatusCode;
            Assert.NotEqual(HttpStatusCode.OK, noProof);

            using (var post = await PostLogoutAsync(client, jar))
                Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);

            using var replay = await client.SendAsync(copy.Request(HttpMethod.Get, read));
            Assert.Equal(noProof, replay.StatusCode);
        }

        /// <summary>
        /// I3 (d), R9, text 7: on a host whose sign-out store cannot be written (a DIRECTORY named
        /// signout-generations.json sits where the file goes), the sign-in still succeeds (the first-stamp row); the
        /// sign-out answers 302 to /auth/login?error=signout_not_recorded, expires both cookies, and the copy is refused
        /// in the same process (memory was bumped before the write failed).
        /// </summary>
        [Fact]
        public async Task A_sign_out_that_cannot_be_saved_still_signs_this_browser_out_and_refuses_the_copy()
        {
            await using var host = await InteractiveAppAdmissionHost.StartForHostAsync(HostEnvironmentInfo.HeadlessService);
            Directory.CreateDirectory(Path.Combine(host.TempRoot, SignOutGenerations.FileName));
            using var lan = InteractiveAppAdmissionHost.AnonymousClient(host.NonLoopbackBase);
            using var loopback = InteractiveAppAdmissionHost.AnonymousClient(host.LoopbackBase);
            var proofName = LocalAdministratorProof.CookieName(null);
            var sessionName = SessionCookieNameOf(host);

            // A browser on the server holding a session AND the proof.
            var jar = await SignInJarAsync(loopback, InteractiveAppAdmissionHost.TestSignInPath);
            using (var minted = await loopback.SendAsync(jar.Request(HttpMethod.Get, InteractiveAppAdmissionHost.TestProofPath)))
            {
                Assert.True(minted.IsSuccessStatusCode, "test proof returned " + (int)minted.StatusCode);
                jar.Absorb(minted);
            }
            Assert.True(jar.Cookies.ContainsKey(sessionName), "the sign-in did not succeed while the store could not be written");
            Assert.True(jar.Cookies.ContainsKey(proofName), "the proof was not minted while the store could not be written");
            var copy = jar.Copy();
            Assert.True(await AdmittedAsync(lan, copy), "control: the session copy is admitted from the LAN before the sign-out");

            using var post = await PostLogoutAsync(loopback, jar);
            var set = jar.Absorb(post);
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            Assert.Equal("/auth/login?error=" + SqlTriageAuth.SignOutNotRecordedError, post.Headers.Location?.OriginalString);
            Assert.True(Expires(set, sessionName), "a sign-out that could not be saved left the session cookie: " + SetCookieText.Describe(set));
            Assert.True(Expires(set, proofName), "a sign-out that could not be saved left the proof cookie: " + SetCookieText.Describe(set));

            Assert.False(await AdmittedAsync(lan, copy), "the session copy still admits in the process that failed to save the sign-out");
            using (var proofReplay = await loopback.SendAsync(copy.Request(HttpMethod.Get, "/query")))
                Assert.DoesNotContain(InteractiveAppAdmissionHost.InteractiveAppMarker, await proofReplay.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        private static string SessionCookieNameOf(InteractiveAppAdmissionHost host) =>
            host.Service<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
                .Get(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme).Cookie.Name
            ?? ".AspNetCore.Cookies";

        private static RbacUser WindowsViewer() => new()
        {
            Email = ApiSurfaceHost.ViewerPrincipal,
            DisplayName = "API Viewer",
            Provider = AuthProviders.Windows,
            Role = AppRoles.Viewer,
            Enabled = true,
        };

        [Fact]
        public async Task GET_renders_a_form_and_does_not_sign_out()
        {
            var (host, client, jar) = await SignedInAsync();
            await using var _ = host;
            using var __ = client;

            using var page = await client.SendAsync(jar.Request(HttpMethod.Get, "/auth/logout"));
            var html = await page.Content.ReadAsStringAsync();
            var set = jar.Absorb(page);

            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("<form method='post' action='/auth/logout'", html, StringComparison.Ordinal);
            Assert.Matches("<input type='hidden' name='[^']+' value='[^']+' />", html);
            Assert.False(ExpiresTheAuthCookie(set), "GET /auth/logout expired the auth cookie: " + SetCookieText.Describe(set));
            Assert.Contains("\"authenticated\":true", await MeAsync(client, jar), StringComparison.Ordinal);
        }

        [Fact]
        public async Task POST_with_a_valid_antiforgery_token_signs_out()
        {
            var (host, client, jar) = await SignedInAsync();
            await using var _ = host;
            using var __ = client;

            using var page = await client.SendAsync(jar.Request(HttpMethod.Get, "/auth/logout"));
            var html = await page.Content.ReadAsStringAsync();
            jar.Absorb(page);
            var m = Regex.Match(html, "<input type='hidden' name='([^']+)' value='([^']+)' />");
            Assert.True(m.Success, "the sign-out form carries no antiforgery field");

            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [WebUtility.HtmlDecode(m.Groups[1].Value)] = WebUtility.HtmlDecode(m.Groups[2].Value),
            });
            using var post = await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout", form));
            var set = jar.Absorb(post);

            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            Assert.Equal(SqlTriageAuth.SignedOutPath, post.Headers.Location?.OriginalString);   // (e) a recorded sign-out lands on text 6
            Assert.True(ExpiresTheAuthCookie(set), "POST /auth/logout with a valid token did not expire the auth cookie: " + SetCookieText.Describe(set));
            Assert.Contains("\"authenticated\":false", await MeAsync(client, jar), StringComparison.Ordinal);
        }

        [Fact]
        public async Task POST_without_the_antiforgery_token_does_not_sign_out()
        {
            var (host, client, jar) = await SignedInAsync();
            await using var _ = host;
            using var __ = client;

            // The antiforgery COOKIE is present (the form was fetched); only the form field is missing,
            // which is what a cross-site form post would look like.
            using var page = await client.SendAsync(jar.Request(HttpMethod.Get, "/auth/logout"));
            jar.Absorb(page);

            using var post = await client.SendAsync(jar.Request(HttpMethod.Post, "/auth/logout",
                new FormUrlEncodedContent(new Dictionary<string, string>())));
            var set = jar.Absorb(post);

            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            Assert.Equal("/auth/logout", post.Headers.Location?.OriginalString);
            Assert.False(ExpiresTheAuthCookie(set), "POST /auth/logout without a token expired the auth cookie: " + SetCookieText.Describe(set));
            Assert.Contains("\"authenticated\":true", await MeAsync(client, jar), StringComparison.Ordinal);
        }
    }
}
