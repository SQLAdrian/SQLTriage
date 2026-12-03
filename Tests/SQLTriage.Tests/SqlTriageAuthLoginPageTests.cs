/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Defect 2, the visible half: <c>/auth/login</c> rendered a heading over nothing when both
    /// OAuth providers were off — no explanation, no recovery route, on the exact screen an
    /// operator reaches after locking themselves out.
    /// </summary>
    public class SqlTriageAuthLoginPageTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _configPath;
        private readonly string _usersPath;

        public SqlTriageAuthLoginPageTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "auth-login-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _configPath = Path.Combine(_tempDir, "rbac-config.json");
            _usersPath = Path.Combine(_tempDir, "rbac-users.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup; ignore */ }
        }

        private RbacService NewRbac(RbacConfig config, params RbacUser[] users)
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
            if (users.Length > 0) File.WriteAllText(_usersPath, JsonSerializer.Serialize(users.ToList()));
            return new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath);
        }

        /// <summary>
        /// A caller on the server itself (loopback). Since U8 C7.2 (INV-8f) the password form renders
        /// only over HTTPS or loopback, so the form-rendering rows use this; the network-caller rows are
        /// in LocalPasswordTransportTests.
        /// </summary>
        private static HttpContext CtxOnTheBox()
        {
            var ctx = Ctx();
            ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            return ctx;
        }

        private static HttpContext Ctx(string? error = null, int port = 5155)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Host = new HostString("sqltriage.example", port);
            if (error != null) ctx.Request.QueryString = new QueryString("?error=" + error);
            return ctx;
        }

        [Fact]
        public void NoProviderConfigured_SaysSoAndNamesTheWayBackIn()
        {
            // Enabled=true with no users is the Lapsed posture ("No enabled Admin user exists").
            var rbac = NewRbac(new RbacConfig { Enabled = true });
            Assert.Equal(RbacService.PostureKind.Lapsed, rbac.DescribeEnforcementPosture().Kind);

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);

            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
            // The recovery route: the console, on loopback, at Settings.
            Assert.Contains("To get back in, open <code>http://localhost:5155/settings</code>", html);
            Assert.Contains("If a recovery password was set, it asks for it.", html);
            // The last resort, which is Lapsed-only, names the file and what moving it costs.
            Assert.Contains("rbac-users.json", html);
            Assert.Contains("http://localhost:5155/onboarding", html);
            Assert.Contains("This removes every account.", html);
        }

        // ── One fact per reachable posture (lane signin-onboarding-followups, I-1) ──────────

        /// <summary>An RbacService over a directory with NO rbac-config.json at all: a fresh install.</summary>
        private RbacService NewRbacWithoutConfigFile()
            => new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath);

        /// <summary>
        /// An RbacService whose rbac-config.json is truncated, the first of the damaged shapes
        /// RbacRound15RegressionTests.SevenDamagedShapes drives.
        /// </summary>
        private RbacService NewRbacWithDamagedConfig()
        {
            File.WriteAllText(_configPath, "{\"enabled\": true, \"windows\": {\"enab");
            return new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath);
        }

        [Fact]
        public void Off_FreshInstall_SaysOffAndPointsAtOnboarding_WithNoFilePath()
        {
            var rbac = NewRbacWithoutConfigFile();
            var posture = rbac.DescribeEnforcementPosture();
            Assert.Equal(RbacService.PostureKind.Off, posture.Kind);

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);

            // A fresh install is browsed from the LAN by anyone: no file path, and no claim that
            // access control is on (the literal this lane removed said "RBAC is switched on").
            // Checked FIRST, so a regression fails on the sentence that matters.
            Assert.DoesNotContain("rbac-users.json", html);
            Assert.DoesNotContain("switched on", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unconfigured state", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<p>" + posture.Headline + "</p>", html);
            Assert.Contains("Only this machine can use SQLTriage while access control is off.", html);
            Assert.Contains("/onboarding", html);
        }

        /// <summary>
        /// Brief 9d F3: Off also faces an install that HAS accounts (setup in 0.85.3-0.96.5 never switched
        /// access control on). The advice must not send that visitor to create the first administrator;
        /// it names /settings, and /onboarding only for when no administrator exists yet.
        /// </summary>
        [Fact]
        public void Off_WithAnExistingAccount_PointsAtSettings_AndNotAtCreatingTheFirstAdministrator()
        {
            var rbac = NewRbac(new RbacConfig { Enabled = false },
                new RbacUser { Id = "u-old", Email = "admin@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin });
            Assert.Equal(RbacService.PostureKind.Off, rbac.DescribeEnforcementPosture().Kind);
            Assert.Single(rbac.GetUsers());

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);

            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("On the server itself, open <code>http://localhost:5155/settings</code> (Security &amp; Access) to "
                          + "choose a sign-in method and switch access control on", html);
            Assert.Contains("if there are no accounts yet, open <code>http://localhost:5155/onboarding</code> first.", html);
            Assert.DoesNotContain("to create the first administrator", html);
            Assert.DoesNotContain("rbac-users.json", html);
        }

        [Fact]
        public void Lapsed_SaysNotEnforced_AndNamesLocalPasswords()
        {
            var rbac = NewRbac(new RbacConfig { Enabled = true });
            var posture = rbac.DescribeEnforcementPosture();
            Assert.Equal(RbacService.PostureKind.Lapsed, posture.Kind);

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);

            Assert.Contains("<p>" + posture.Headline + "</p>", html);
            Assert.Contains(
                "On the Security &amp; Access tab, under Sign-in methods, switch on a method an Admin account can use", html);
            Assert.Contains("Local passwords for an account that already has a password", html);
            Assert.Contains("A local Admin account with no password can be given one on the same tab.", html);   // SIGN-D1c B; 9d F6
            Assert.DoesNotContain("unconfigured state", html, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ConfigDidNotLoad_SaysItDidNotLoad_AndNeverThatAnythingIsSwitchedOn()
        {
            var rbac = NewRbacWithDamagedConfig();
            var posture = rbac.DescribeEnforcementPosture();
            Assert.Equal(RbacService.PostureKind.ConfigDidNotLoad, posture.Kind);

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);

            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<p>" + posture.Headline + "</p>", html);
            Assert.Contains("The access-control settings file could not be read.", html);
            Assert.Contains("http://localhost:5155/settings", html);
            Assert.DoesNotContain("switch on a method", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("switched on", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unconfigured state", html, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The "no sign-in method" block must never face an Enforcing install (outside a race with a
        /// concurrent save): every CanSignIn arm needs a method that also counts as an option on the
        /// page. Driven over every combination of Windows / Google / Microsoft / Local in
        /// {off, on and complete, on and incomplete} (Windows and Local have no incomplete state),
        /// RBAC on and off, and four admin kinds. RENDERS the page each time, so the claim is about
        /// what the page shows, not about the predicate.
        /// </summary>
        [Fact]
        public void PageNeverFacesEnforcing()
        {
            var hash = RbacService.HashPassword("login-page-test-password-1");
            var admins = new Func<RbacUser>[]
            {
                () => new RbacUser { Email = @"MSI\admin", Provider = AuthProviders.Windows, Role = AppRoles.Admin },
                () => new RbacUser { Email = "hashed@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin, PasswordHash = hash },
                () => new RbacUser { Email = "nohash@example.com", Provider = AuthProviders.Local, Role = AppRoles.Admin },
                () => new RbacUser { Email = "oauth@example.com", Provider = AuthProviders.Google, Role = AppRoles.Admin },
            };
            var oauthStates = new[] { "off", "complete", "incomplete" };

            OAuthProviderConfig OAuth(string state) => state switch
            {
                "complete" => new OAuthProviderConfig { Enabled = true, ClientId = "cid", ClientSecret = "csecret", AllowedDomain = "example.com" },
                "incomplete" => new OAuthProviderConfig { Enabled = true, ClientId = "cid", ClientSecret = "" },
                _ => new OAuthProviderConfig(),
            };

            int blockRenders = 0, enforcingRenders = 0;
            var failures = new System.Collections.Generic.List<string>();
            foreach (var enabled in new[] { true, false })
            foreach (var windows in new[] { false, true })
            foreach (var google in oauthStates)
            foreach (var microsoft in oauthStates)
            foreach (var local in new[] { false, true })
            for (var a = 0; a < admins.Length; a++)
            {
                var config = new RbacConfig { Enabled = enabled, Google = OAuth(google), Microsoft = OAuth(microsoft) };
                config.Windows.Enabled = windows;
                config.LocalPassword.Enabled = local;
                File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
                File.WriteAllText(_usersPath, JsonSerializer.Serialize(new[] { admins[a]() }.ToList()));
                var rbac = new RbacService(NullLogger<RbacService>.Instance, _configPath, _usersPath);

                var html = SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null);
                var kind = rbac.DescribeEnforcementPosture().Kind;
                if (kind == RbacService.PostureKind.Enforcing) enforcingRenders++;
                if (!html.Contains("no sign-in method is configured", StringComparison.OrdinalIgnoreCase)) continue;
                blockRenders++;
                if (kind == RbacService.PostureKind.Enforcing)
                    failures.Add($"enabled={enabled} windows={windows} google={google} microsoft={microsoft} local={local} admin#{a}");
            }

            Assert.True(failures.Count == 0,
                "The no-sign-in-method block rendered for an Enforcing install:\n  " + string.Join("\n  ", failures));
            // Non-vacuity: the sweep reached both sides of the implication.
            Assert.True(blockRenders > 0, "No combination rendered the no-sign-in-method block; the sweep proves nothing.");
            Assert.True(enforcingRenders > 0, "No combination was Enforcing; the sweep proves nothing.");
        }

        [Fact]
        public void NoProviderConfigured_IsNotAnEmptyPage()
        {
            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(new RbacConfig { Enabled = true }), null);

            // The shipped page interpolated an empty provider list into a fixed shell; that
            // shell is ~250 chars. Anything near it means the operator got a blank page again.
            var body = html[html.IndexOf("<h2>Sign In</h2>", StringComparison.Ordinal)..];
            Assert.True(body.Length > 600, "The sign-in page must never render an empty body. Got:\n" + body);
        }

        [Fact]
        public void WindowsEnabled_OffersTheWindowsLink()
        {
            var config = new RbacConfig { Enabled = true };
            config.Windows.Enabled = true;

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(config), null);

            Assert.Contains("/auth/challenge/windows", html);
            Assert.DoesNotContain("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void GoogleEnabledWithoutAClientId_IsNotOffered()
        {
            // ConfigureAuthentication never registers the handler without a ClientId, so a link
            // would go to a challenge that cannot be issued. The page must agree with the pipeline.
            var config = new RbacConfig { Enabled = true };
            config.Google.Enabled = true;
            config.Google.ClientId = "";

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(config), null);

            Assert.DoesNotContain("/auth/challenge/google", html);
            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void GoogleFullyConfigured_IsOffered()
        {
            // AMENDED 2026-08-01 (round 2): a ClientSecret is now part of "configured". Without one
            // the provider is not registered at all (registering it makes UseAuthentication throw on
            // every request), so offering a link to it would be a dead end on the recovery screen.
            var config = new RbacConfig { Enabled = true };
            config.Google.Enabled = true;
            config.Google.ClientId = "1234.apps.googleusercontent.com";
            config.Google.ClientSecret = "a-real-secret";

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(config), null);

            Assert.Contains("/auth/challenge/google", html);
        }

        [Fact]
        public void GoogleEnabledButIncomplete_IsNotOffered_AndSaysWhy()
        {
            var config = new RbacConfig { Enabled = true };
            config.Google.Enabled = true;
            config.Google.ClientId = "1234.apps.googleusercontent.com";
            config.Google.ClientSecret = "";

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(config), null);

            Assert.DoesNotContain("/auth/challenge/google", html);
            Assert.Contains("not fully configured", html);
        }

        [Fact]
        public void TheLoginPageDeclaresUtf8()
        {
            // It is the recovery screen and it is full of em dashes; served as bare text/html the
            // browser fell back to its locale codepage and rendered mojibake.
            var config = new RbacConfig { Enabled = true };

            var html = SqlTriageAuth.RenderLoginPage(Ctx(), NewRbac(config), null);

            Assert.Contains("<meta charset='utf-8' />", html);
            Assert.Equal("text/html; charset=utf-8", SqlTriageAuth.LoginPageContentType);
        }

        [Fact]
        public void LocalPasswordEnabled_RendersASignInForm()
        {
            var config = new RbacConfig { Enabled = true };
            config.LocalPassword.Enabled = true;

            var html = SqlTriageAuth.RenderLoginPage(CtxOnTheBox(), NewRbac(config), null);

            Assert.Contains("action='/auth/local'", html);
            Assert.Contains("name='username'", html);
            Assert.Contains("name='password'", html);
        }

        [Fact]
        public void AllMethodsOn_OffersAllOfThem()
        {
            var config = new RbacConfig { Enabled = true };
            config.Windows.Enabled = true;
            config.LocalPassword.Enabled = true;
            config.Google.Enabled = true;
            config.Google.ClientId = "gid";
            config.Google.ClientSecret = "gsecret";
            config.Microsoft.Enabled = true;
            config.Microsoft.ClientId = "mid";
            config.Microsoft.ClientSecret = "msecret";

            var html = SqlTriageAuth.RenderLoginPage(CtxOnTheBox(), NewRbac(config), null);

            Assert.Contains("/auth/challenge/windows", html);
            Assert.Contains("/auth/challenge/google", html);
            Assert.Contains("/auth/challenge/microsoft", html);
            Assert.Contains("action='/auth/local'", html);
        }

        [Theory]
        [InlineData("access_denied", "not authorised")]
        [InlineData("bad_credentials", "not recognised")]
        [InlineData("domain_restricted", "allowed domain")]
        [InlineData("no_windows_identity", "account name")]
        [InlineData("https_required", "needs HTTPS")]
        public void ErrorCodes_RenderAsSentencesNotCodes(string code, string fragment)
        {
            var config = new RbacConfig { Enabled = true };
            config.Windows.Enabled = true;

            var html = SqlTriageAuth.RenderLoginPage(Ctx(code), NewRbac(config), null);

            Assert.Contains(fragment, html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(">" + code + "<", html);
        }

        /// <summary>
        /// The two throttle refusals. Both used to fall through to "Sign-in failed.", so the page
        /// gave one sentence for a lockout, a load refusal and an unrecognised code alike.
        ///
        /// <para>The assertion is that the three bodies DIFFER, not merely that each contains a
        /// phrase: a copy change that made two of them identical again would satisfy any
        /// contains-check written for one of them.</para>
        /// </summary>
        [Fact]
        public void TheTwoThrottleRefusalsAreDistinctSentences_NotTheGenericOne()
        {
            var config = new RbacConfig { Enabled = true };
            config.LocalPassword.Enabled = true;

            string Body(string? code)
            {
                var html = SqlTriageAuth.RenderLoginPage(
                    Ctx(code), NewRbac(config), null);
                var at = html.IndexOf("<p style='color:#f88", StringComparison.Ordinal);
                return at < 0 ? "" : html[at..html.IndexOf("</p>", at, StringComparison.Ordinal)];
            }

            var lockedOut = Body("too_many_attempts");
            var busy = Body("busy");
            var generic = Body("an_unrecognised_code");

            Assert.NotEqual("", lockedOut);
            Assert.NotEqual("", busy);
            Assert.NotEqual(lockedOut, busy);
            Assert.NotEqual(lockedOut, generic);
            Assert.NotEqual(busy, generic);
        }

        [Fact]
        public void TheLockoutMessageNamesTheLimitAndHowLongItLasts()
        {
            var config = new RbacConfig { Enabled = true };
            config.LocalPassword.Enabled = true;

            var html = SqlTriageAuth.RenderLoginPage(Ctx("too_many_attempts"), NewRbac(config), null);

            // Read off the constants, so this fails if the copy is hard-coded and the limiter moves.
            Assert.Contains(LocalLoginThrottle.MaxAttempts.ToString(), html, StringComparison.Ordinal);
            Assert.Contains(
                LocalLoginThrottle.LockoutDuration.TotalMinutes.ToString("0") + " minute",
                html, StringComparison.Ordinal);
        }

        [Fact]
        public void TheBusyMessageDoesNotImplyTheCredentialsWereWrong()
        {
            var config = new RbacConfig { Enabled = true };
            config.LocalPassword.Enabled = true;

            var html = SqlTriageAuth.RenderLoginPage(Ctx("busy"), NewRbac(config), null);
            var at = html.IndexOf("<p style='color:#f88", StringComparison.Ordinal);
            var body = html[at..html.IndexOf("</p>", at, StringComparison.Ordinal)];

            // It says what was measured: the server's own concurrency limit, by its number.
            Assert.Contains(
                LocalLoginThrottle.MaxConcurrentVerifications.ToString(), body, StringComparison.Ordinal);

            // And it must not say, or imply, that the credentials failed. Busy is not an attempt:
            // counting it as one would let a flood lock out every legitimate caller.
            foreach (var wrong in new[]
                     {
                         "not recognised", "incorrect", "invalid", "wrong password",
                         "failed sign-in", "check your password",
                     })
                Assert.DoesNotContain(wrong, body, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TheErrorQueryStringIsHtmlEncoded()
        {
            var html = SqlTriageAuth.RenderLoginPage(
                Ctx("<script>alert(1)</script>"), NewRbac(new RbacConfig { Enabled = true }), null);

            Assert.DoesNotContain("<script>alert(1)</script>", html);
        }

        /// <summary>
        /// I1 (lane bundle-u8-lan-sign-in, member 1): on a shipped host the signin_required sentence is the
        /// host-aware one (approved text 2), HTML-encoded, and no longer says browsing on the server itself is
        /// unaffected (false there: a caller on loopback needs the local-administrator proof).
        /// </summary>
        [Fact]
        public void SigninRequired_on_a_shipped_host_reads_the_host_aware_sentence()
        {
            // A sign-in method is offered (Windows sign-in on), so the sentence is approved text 2 (small gate F3).
            var html = SqlTriageAuth.RenderLoginPage(
                Ctx(InteractiveAppAdmission.SignInRequiredError),
                NewRbac(new RbacConfig { Enabled = true, Windows = new WindowsAuthConfig { Enabled = true } }), null,
                HostEnvironmentInfo.HeadlessService);

            Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(SignInRule.SignInRequiredSentence(true, anyMethodOffered: true)), html,
                StringComparison.Ordinal);
            Assert.Contains("Pick a sign-in method below.", html, StringComparison.Ordinal);
            Assert.DoesNotContain("unaffected", html, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Text 2b (Adrian 2026-11-24 ~19:0x, small gate F3): a fresh install opened from another machine, posture Off, no
        /// sign-in method configured. The page says "There is no way to sign in", so the signin_required sentence must not
        /// say "Pick a sign-in method below.". The literal is copied from the decision file.
        /// </summary>
        [Fact]
        public void SigninRequired_with_no_method_offered_on_a_shipped_host_reads_text_2b()
        {
            const string text2b =
                "SQLTriage needs you to sign in before it will open. On the server itself, a member of its Administrators group can sign in with Windows.";
            var rbac = NewRbacWithoutConfigFile();
            Assert.Equal(RbacService.PostureKind.Off, rbac.DescribeEnforcementPosture(true).Kind);

            var html = SqlTriageAuth.RenderLoginPage(Ctx(InteractiveAppAdmission.SignInRequiredError), rbac, null,
                HostEnvironmentInfo.HeadlessService);

            Assert.Contains("no sign-in method is configured", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(text2b), html, StringComparison.Ordinal);
            Assert.DoesNotContain("Pick a sign-in method below.", html, StringComparison.Ordinal);
        }

        // ── I3 (lane bundle-u8-lan-sign-in): the two sign-out texts, literals copied from the decision file ──

        private const string ApprovedText6 =
            "You are signed out. Saved copies of this browser's sign-in no longer work. If you typed a Windows password into this browser, close the browser so it forgets it.";

        private const string ApprovedText7 =
            "You are signed out of this browser. SQLTriage could not save the sign-out, so saved copies of your sign-in may work again after SQLTriage restarts. Tell the administrator.";

        private static string Encoded(string text) => System.Text.Encodings.Web.HtmlEncoder.Default.Encode(text);

        /// <summary>P16: a sign-out that could not be saved lands on text 7, HTML-encoded, and never on text 6.</summary>
        [Fact]
        public void A_sign_out_that_was_not_recorded_reads_text_7_and_never_text_6()
        {
            var ctx = Ctx(SqlTriageAuth.SignOutNotRecordedError);
            ctx.Request.QueryString = new QueryString("?error=" + SqlTriageAuth.SignOutNotRecordedError + "&signedout=1");

            var html = SqlTriageAuth.RenderLoginPage(ctx, NewRbac(new RbacConfig { Enabled = true }), null, HostEnvironmentInfo.HeadlessService);

            Assert.Contains(Encoded(ApprovedText7), html, StringComparison.Ordinal);
            Assert.DoesNotContain(Encoded(ApprovedText6), html, StringComparison.Ordinal);
        }

        /// <summary>P16: a recorded sign-out lands on text 6, shown only to a browser that really holds no sign-in.</summary>
        [Fact]
        public void A_recorded_sign_out_reads_text_6_only_for_a_browser_with_no_sign_in()
        {
            var rbac = NewRbac(new RbacConfig { Enabled = true });

            var anonymous = Ctx();
            anonymous.Request.QueryString = new QueryString("?signedout=1");
            Assert.Contains(Encoded(ApprovedText6), SqlTriageAuth.RenderLoginPage(anonymous, rbac, null, HostEnvironmentInfo.HeadlessService), StringComparison.Ordinal);
            Assert.Equal(ApprovedText6, SqlTriageAuth.SignedOutText);

            var signedIn = Ctx();
            signedIn.Request.QueryString = new QueryString("?signedout=1");
            signedIn.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(SqlTriageAuthClaims.IdentityKey, "someone@example.com") }, "Cookies"));
            Assert.DoesNotContain(Encoded(ApprovedText6), SqlTriageAuth.RenderLoginPage(signedIn, rbac, null, HostEnvironmentInfo.HeadlessService), StringComparison.Ordinal);

            var withProof = Ctx();
            withProof.Request.QueryString = new QueryString("?signedout=1");
            withProof.User.AddIdentity(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(SqlTriageAuthClaims.LocalAdministrator, "true") }) { Label = LocalAdministratorProof.StampLabel });
            Assert.DoesNotContain(Encoded(ApprovedText6), SqlTriageAuth.RenderLoginPage(withProof, rbac, null, HostEnvironmentInfo.HeadlessService), StringComparison.Ordinal);

            // No ?signedout=1: no text 6.
            Assert.DoesNotContain(Encoded(ApprovedText6), SqlTriageAuth.RenderLoginPage(Ctx(), rbac, null, HostEnvironmentInfo.HeadlessService), StringComparison.Ordinal);
        }

        [Fact]
        public void TheLoopbackClaimNameIsStable()
        {
            // AppUserState reads this claim to decide bootstrap eligibility. If the two ever
            // disagree, the console user silently loses the hatch.
            Assert.Equal("sqltriage:loopback", SqlTriageAuthClaims.Loopback);
        }
    }
}
