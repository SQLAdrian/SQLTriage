/* In the name of God, the Merciful, the Compassionate */

using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>Claim types SQLTriage stamps on the circuit principal.</summary>
    public static class SqlTriageAuthClaims
    {
        /// <summary>"true" / "false" — whether the connection arrived over loopback.</summary>
        public const string Loopback = "sqltriage:loopback";

        /// <summary>"true" / "false": whether the connection arrived over HTTPS (U8 4b, INV-8f widened). A FACT,
        /// stamped per request beside <see cref="Loopback"/>; read by <c>AppUserState.IsHttps</c>.</summary>
        public const string Https = "sqltriage:https";

        /// <summary>The RBAC identity key (email address, or a down-level DOMAIN\user name).</summary>
        public const string IdentityKey = "sqltriage:identity";

        /// <summary>The provider that authenticated this principal.</summary>
        public const string Provider = "sqltriage:provider";

        /// <summary>
        /// "true" on the local-administrator PROOF (its own cookie, <see cref="LocalAdministratorProof"/>)
        /// and on the identity the per-request middleware attaches from it. Never on the session
        /// cookie. There is deliberately NO "loopback trusted" claim: trust is COMPUTED by
        /// <see cref="LoopbackTrust.Qualifies"/>, never stamped (INV-8h).
        /// </summary>
        public const string LocalAdministrator = "sqltriage:local-admin";

        /// <summary>
        /// I3 (lane bundle-u8-lan-sign-in): <c>"&lt;epoch&gt;:&lt;generation&gt;"</c>, stamped on every sign-in ticket (the
        /// session cookie, the local-administrator proof, the interim OAuth ticket) by <see cref="SignOutGenerations.Stamp"/>
        /// and checked by <see cref="SignOutGenerations.Admits"/>. A ticket without it is refused.
        /// </summary>
        public const string SignOutGeneration = "sqltriage:signout-gen";

        /// <summary>
        /// I3, 5a: the proof ticket's sign-out key, carried on the per-request PROOF STAMP identity under this PRIVATE
        /// type, never as PrimarySid (the circuit principal is session + stamp, and PrimarySid is read off it as the
        /// session's).
        /// </summary>
        public const string ProofSignOutKey = "sqltriage:proof-signout-key";

        /// <summary>I3, 5a: the proof ticket's <see cref="SignOutGeneration"/> value, on the proof stamp identity.</summary>
        public const string ProofSignOutGeneration = "sqltriage:proof-signout-gen";
    }

    // BM:SqlTriageAuth.Class — the ONE authentication pipeline, shared by every Kestrel host
    /// <summary>
    /// The authentication stack for every browser-facing host: server mode inside the WPF
    /// process, <c>--server</c>, and the installed Windows service.
    ///
    /// <para><b>Why this exists as a shared extension.</b> All of the auth work used to live in
    /// <see cref="ServerModeService"/>. The headless host built its pipeline as
    /// <c>UseStaticFiles → UseRouting → UseAntiforgery → MapRazorComponents</c> — no
    /// <c>UseAuthentication</c>, no auth endpoints at all. Probed live on 2026-08-01, the
    /// installed service answered 404 on both <c>/auth/me</c> and <c>/auth/login</c> while
    /// listening on 0.0.0.0. Anything landed in one host and not the other fixes the lane
    /// nobody is running. Both hosts now call the same two methods and there is no second
    /// pipeline to forget.</para>
    /// </summary>
    public static class SqlTriageAuth
    {
        /// <summary>
        /// Registers the authentication services. Called UNCONDITIONALLY, whether or not RBAC is
        /// enabled — the cookie scheme, the authorization services and the cascading
        /// authentication state must exist even on an unconfigured install, because that is how
        /// the circuit learns it is on loopback and is entitled to the bootstrap hatch. Guarding
        /// this behind <c>rbac.Enabled</c> is what left the headless host with no way to tell a
        /// console user from the network.
        /// </summary>
        /// <param name="loopbackAdminProof">
        /// True on every shipped browser host (<see cref="HostEnvironmentInfo.LoopbackRequiresLocalAdministrator"/>):
        /// registers Negotiate even with Windows sign-in off, and the local-administrator proof cookie
        /// (<see cref="LocalAdministratorProof.Scheme"/>). INV-8h.
        /// </param>
        /// <param name="cookieTag">
        /// Names this host's cookies (<c>.SQLTriage.{tag}</c>, <c>.SQLTriage.LocalAdminProof.{tag}</c>):
        /// <c>Svc.{port}</c> for the service, <c>Srv.{port}</c> for server mode. Cookies are not
        /// port-scoped, so two hosts on one machine would otherwise read each other's cookie names
        /// (SB-29). Empty keeps the framework default. Renaming the session cookie ends existing
        /// sessions once, at the upgrade that ships it (ruling SC-20).
        /// </param>
        public static IServiceCollection AddSqlTriageAuth(
            this IServiceCollection services, RbacConfig config, bool loopbackAdminProof = false, string cookieTag = "")
        {
            services.AddHttpContextAccessor();
            services.AddCascadingAuthenticationState();

            var authBuilder = services.AddAuthentication(options =>
            {
                // The cookie stays the session mechanism for every provider, including Windows:
                // one session model, one /auth/me, one logout. Negotiate must NOT become the
                // default scheme — it is connection-based and would re-challenge per connection.
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.LoginPath = "/auth/login";
                options.LogoutPath = "/auth/logout";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                // Secure on HTTPS; E's "no Secure flag" read the absence of this line
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                if (!string.IsNullOrEmpty(cookieTag))
                    options.Cookie.Name = SessionCookiePrefix + cookieTag;
                // I3 (lane bundle-u8-lan-sign-in): a ticket issued before its principal signed out (in any browser)
                // is refused. The SAME static as the proof scheme; never a lambda. Guard:
                // CompleteWindowsSignInTests.Every_ticket_scheme_is_wired_to_the_sign_out_store.
                options.Events.OnValidatePrincipal = SignOutGenerations.ValidateTicketAsync;
            });

            // INV-8h: the local-administrator proof, its OWN cookie. Only ever authenticated, never
            // challenged, and never the default scheme. Options (and Adrian's accepted risk) in
            // LocalAdministratorProof.ConfigureCookie.
            if (loopbackAdminProof)
                authBuilder.AddCookie(LocalAdministratorProof.Scheme, options => LocalAdministratorProof.ConfigureCookie(options, cookieTag));

            // A provider is registered ONLY when it is complete enough to work. The old test was
            // `Enabled && ClientId`, which let a half-typed Google config through with an empty
            // secret — and OAuth options are validated inside UseAuthentication(), on the first
            // request, before routing. Every request then threw
            // `ArgumentException: The value cannot be an empty string. (Parameter 'ClientSecret')`:
            // /settings, /auth/login, /auth/me, /servers and /_server/health all 500, loopback and
            // LAN alike, RBAC on or off. Break-glass cannot reach a host that does not answer, so
            // one mistyped field was a total lockout with no way back but the filesystem.
            // A misconfigured provider must degrade to "that provider is unavailable".
            RegisterOAuthProvider(config.Google, "Google", "/auth/challenge/google", () =>
                authBuilder.AddGoogle(options =>
                {
                    options.ClientId = config.Google.ClientId;
                    options.ClientSecret = CredentialProtector.Decrypt(config.Google.ClientSecret);
                    options.CallbackPath = "/auth/callback/google";
                    // I3: the provider signs its principal into the session cookie before /auth/complete; stamp it.
                    options.Events.OnTicketReceived = SignOutGenerations.StampExternalTicket;
                }));

            RegisterOAuthProvider(config.Microsoft, "Microsoft", "/auth/challenge/microsoft", () =>
                authBuilder.AddMicrosoftAccount(options =>
                {
                    options.ClientId = config.Microsoft.ClientId;
                    options.ClientSecret = CredentialProtector.Decrypt(config.Microsoft.ClientSecret);
                    options.CallbackPath = "/auth/callback/microsoft";
                    // I3: the provider signs its principal into the session cookie before /auth/complete; stamp it.
                    options.Events.OnTicketReceived = SignOutGenerations.StampExternalTicket;
                }));

            if (config.Windows.Enabled || loopbackAdminProof)
            {
                // SSPI: Kerberos where a domain is reachable, NTLM against the local SAM
                // otherwise — which is how MACHINE\user signs in on a workgroup box. On a
                // non-domain host AddNegotiate logs a startup warning about the absence of a
                // Kerberos-capable environment; that is expected, not fatal.
                //
                // Registered on every shipped browser host (loopbackAdminProof), Windows sign-in on
                // or off: the local-administrator proof is a Windows sign-in on this machine. With
                // Windows sign-in OFF its handler must not answer the network, which is the
                // Negotiate exposure gate's job in UseSqlTriageAuth (NegotiateExposureTests).
                //
                // not leave an authenticated NTLM connection behind that a later request on the same connection rides.
                authBuilder.AddNegotiate(o => o.PersistNtlmCredentials = false);
                Log.Information(config.Windows.Enabled
                    ? "[Auth] Windows (Negotiate) authentication enabled"
                    : "[Auth] Windows (Negotiate) registered for the local-administrator proof only (Windows sign-in is off; loopback only)");
            }

            services.AddAuthorization();
            return services;
        }

        /// <summary>
        /// Registers an OAuth provider if — and only if — it is usable, and says LOUDLY when an
        /// enabled provider is skipped. Silence here is how a provider that the operator switched
        /// on ends up quietly absent from the login page with nothing in the log to explain it.
        /// </summary>
        private static void RegisterOAuthProvider(
            OAuthProviderConfig provider, string name, string route, Action register)
        {
            if (!provider.Enabled) return;

            var problem = RbacService.DescribeOAuthProblem(provider);
            if (problem != null)
            {
                Log.Error(
                    "[Auth] {Provider} sign-in is ENABLED but NOT REGISTERED — {Problem}. {Route} will report the "
                    + "provider as unavailable. Fix it in Settings ▸ Access Control. (Registering it in this state "
                    + "would make every request on this host fail with an empty-ClientSecret exception.)",
                    name, problem, route);
                return;
            }

            register();
            Log.Information("[Auth] {Provider} authentication enabled", name);
        }

        /// <summary>
        /// U8 4b (C4B-11 twin): which OAuth providers need an https callback registered, as one string, or null.
        /// Only while HTTPS is Live AND RequireHttpsFromOtherMachines is on (a LAN caller is then sent to HTTPS first,
        /// so the provider's redirect_uri becomes
        /// https://host:httpsPort/auth/callback/...), and only for a provider that is USABLE, the exact test
        /// RegisterOAuthProvider registers by (<see cref="RbacService.IsOAuthProviderUsable"/>). Pure.
        /// Guard: <c>HttpsListenerStateTests.OAuth_callback_notice_matches_the_table</c>.
        /// </summary>
        internal static string? OAuthProvidersNeedingHttpsCallback(bool httpsLive, bool requireHttps, bool googleUsable, bool microsoftUsable)
        {
            if (!httpsLive || !requireHttps) return null;
            var names = new List<string>();
            if (googleUsable) names.Add("Google");
            if (microsoftUsable) names.Add("Microsoft");
            return names.Count == 0 ? null : string.Join(" and ", names);
        }

        /// <summary>Logs ONE warning, after a host measured its HTTPS state, when an OAuth provider needs its https
        /// callback registered (<see cref="OAuthProvidersNeedingHttpsCallback"/>). Both hosts call it.</summary>
        internal static void WarnIfOAuthNeedsHttpsCallback(RbacConfig config, WebListenerInfo info)
        {
            var providers = OAuthProvidersNeedingHttpsCallback(info.IsHttpsLive, info.RequireHttpsFromOtherMachines,
                RbacService.IsOAuthProviderUsable(config.Google), RbacService.IsOAuthProviderUsable(config.Microsoft));
            if (providers == null) return;
            Log.Warning(
                "[HTTPS] Sign-in with {Providers:l} from other machines now uses HTTPS. The provider's app registration must "
                + "list https://<this host>:{HttpsPort}/auth/callback/<provider> (for Microsoft Entra ID and Google alike).",
                providers, info.HttpsPort);
        }

        /// <summary>
        /// Kestrel HTTPS listener options for a host that may serve Negotiate.
        ///
        /// <para>HTTP/2 does not support Negotiate. Both hosts bind HTTPS with
        /// <c>ListenAnyIP(port, o =&gt; o.UseHttps(cert))</c> and default protocols, so ALPN
        /// negotiates h2 and the Windows handshake fails on exactly the endpoint an operator is
        /// most likely to use. Pin HTTP/1.1 when Windows auth is on.</para>
        /// </summary>
        /// <param name="loopbackAdminProof">True on every shipped browser host: Negotiate is registered
        /// there for the local-administrator proof, so its HTTPS listener is HTTP/1.1 too (SB-30).</param>
        public static void ApplyNegotiateProtocolConstraint(ListenOptions listenOptions, RbacConfig config, bool loopbackAdminProof = false)
        {
            if (!config.Windows.Enabled && !loopbackAdminProof) return;
            listenOptions.Protocols = HttpProtocols.Http1;
            Log.Information("[Auth] HTTPS listener pinned to HTTP/1.1 — HTTP/2 cannot carry Negotiate");
        }

        /// <summary>
        /// Wires the authentication middleware and endpoints. Call after <c>UseRouting</c> and
        /// before <c>UseAntiforgery</c>.
        /// </summary>
        public static WebApplication UseSqlTriageAuth(this WebApplication app, RbacService rbac)
        {
            // REFUSE TO BUILD without the boundary. Since 2026-08-03 the thing that keeps an
            // unauthenticated stranger off this listener is InteractiveAppAdmission, not the
            // per-surface gates behind it — and a host that forgets to install it would look
            // entirely healthy while serving the whole interactive application to the LAN, which
            // is the exact failure this lane found on the installed service on 2026-08-01 (no
            // authentication pipeline at all, 404 on /auth/login, listening on 0.0.0.0).
            //
            // Every browser-facing host must call this method — it is where the cookie handler and
            // the /auth endpoints come from — so making it a hard startup failure means no third
            // host can ever ship without the boundary. Loud beats silent: a service that will not
            // start is a five-minute fix; a service that starts wide open is not noticed.
            if (!((IApplicationBuilder)app).Properties.ContainsKey(InteractiveAppAdmission.AdmissionInstalledKey))
                throw new InvalidOperationException(
                    "UseSqlTriageAdmission must be installed before UseSqlTriageAuth. Call "
                    + "app.UseSqlTriageFrontDoor(rbac) first — it installs the interactive-application "
                    + "boundary ahead of static files and routing. Without it, an unauthenticated "
                    + "caller from any address on the network is served the whole application.");

            // INV-8n (U8 4b): the same refusal for the LAN transport policy, AFTER the admission check so a host
            // built without the front door still sees the admission message first (C4B-09).
            if (!((IApplicationBuilder)app).Properties.ContainsKey(LanTransportPolicy.InstalledKey))
                throw new InvalidOperationException(
                    "LanTransportPolicy must be installed before UseSqlTriageAuth. Call app.UseSqlTriageFrontDoor(rbac) "
                    + "first - it installs the LAN transport policy (INV-8n) between the Host allow-list and admission. "
                    + "Without it, a session cookie or an API key can travel over plain HTTP while HTTPS is live.");

            // Read ONCE, at install time, and never defaulted: its LoopbackRequiresLocalAdministrator
            // polarity decides the loopback hatch (INV-8h, SA-02). Every lambda below closes over
            // this instance.
            var host = RequireHostEnvironment(app, nameof(UseSqlTriageAuth));

            // I3 (lane bundle-u8-lan-sign-in, 2c): ONE sign-out store per pipeline. The cookie events resolve
            // RbacService from the request's services and the logout endpoint uses the captured `rbac`; two instances
            // would record a sign-out in one store and check it in another. Guard:
            // InteractiveAppAdmissionTests.A_pipeline_with_a_foreign_RbacService_refuses_to_start.
            if (!ReferenceEquals(app.Services.GetService<RbacService>(), rbac))
                throw new InvalidOperationException(
                    "UseSqlTriageAuth was given an RbacService that is not the one registered in this host's services. "
                    + "Register that instance with services.AddSingleton(rbac) before the app is built. Without it, a "
                    + "sign-out is recorded in one store and checked in another.");

            // THE NEGOTIATE EXPOSURE GATE (SB-03), immediately before UseAuthentication. Negotiate is
            // registered on every shipped host for the local-administrator proof, and its handler is
            // an IAuthenticationRequestHandler: inside UseAuthentication it answers ANY request
            // carrying `Authorization: Negotiate|NTLM`, on every path. With Windows sign-in off that
            // must not reach the network: such a request from a non-loopback caller gets 401 with
            // NO WWW-Authenticate and never reaches the handler. Guard: NegotiateExposureTests.
            app.Use(async (ctx, next) =>
            {
                if (NegotiateExposure.CarriesWindowsToken(ctx.Request.Headers.Authorization.ToString())
                    && !NegotiateExposure.Allowed(rbac.Config.Windows.Enabled, AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                await next();
            });

            app.UseAuthentication();

            // Stamp the connection facts onto the principal. This runs for EVERY request,
            // including the /_blazor SignalR connection — which is the request Blazor takes
            // HttpContext.User from when it seeds the circuit, so this is how the loopback fact
            // reaches a live circuit that has no HttpContext of its own.
            //
            // The local-administrator proof travels the same way (SC-05): on a loopback request to a
            // host that requires it, the proof cookie is authenticated here and, when it holds, an
            // identity with NO authentication type is attached. It never makes the principal
            // authenticated (every app reader reads the primary identity); LoopbackTrust reads it
            // through LocalAdministratorProof.FromPrincipal.
            app.Use(async (ctx, next) =>
            {
                var loopback = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
                ctx.User.AddIdentity(new ClaimsIdentity(new[]
                {
                    new Claim(SqlTriageAuthClaims.Loopback, loopback ? "true" : "false"),
                    new Claim(SqlTriageAuthClaims.Https, ctx.Request.IsHttps ? "true" : "false"),
                }));
                // I3 (5a): the stamp carries the proof ticket's sign-out key and generation under PRIVATE claim types,
                // so the live circuit can re-check the proof against the sign-out store; never its PrimarySid.
                if (loopback && host.LoopbackRequiresLocalAdministrator
                    && await LocalAdministratorProof.AuthenticateAsync(ctx) is { } proof)
                    ctx.User.AddIdentity(LocalAdministratorProof.StampIdentity(proof));
                await next();
            });

            app.UseAuthorization();
            MapAuthEndpoints(app, rbac, host);
            return app;
        }

        /// <summary>
        /// The host's <see cref="HostEnvironmentInfo"/>, or a startup failure. Never a silent default:
        /// its polarity would decide the loopback hatch. Shared by <see cref="UseSqlTriageAuth"/> and
        /// <see cref="InteractiveAppAdmission.UseSqlTriageAdmission"/>.
        /// Guard: <c>InteractiveAppAdmissionTests.A_host_without_HostEnvironmentInfo_refuses_to_start</c>.
        /// </summary>
        internal static HostEnvironmentInfo RequireHostEnvironment(WebApplication app, string caller)
            => app.Services.GetService<HostEnvironmentInfo>()
               ?? throw new InvalidOperationException(
                   $"Register HostEnvironmentInfo before {caller}. Its LoopbackRequiresLocalAdministrator flag decides "
                   + "whether a loopback caller needs a proved local administrator, so it is never defaulted.");

        /// <summary>The session cookie's name before the host's tag (SB-29).</summary>
        internal const string SessionCookiePrefix = ".SQLTriage.";

        /// <summary>
        /// Content type for the sign-in page. The charset is REQUIRED: served as bare
        /// <c>text/html</c> the page's em dashes and ▸ rendered as mojibake in the browser,
        /// because a browser with no declared charset falls back to its locale default (cp1252
        /// here), not to UTF-8. This is the recovery screen — it has to be legible.
        /// </summary>
        internal const string LoginPageContentType = "text/html; charset=utf-8";

        // ── Endpoints ────────────────────────────────────────────────────

        private static void MapAuthEndpoints(WebApplication app, RbacService rbac, HostEnvironmentInfo host)
        {
            // Owned here rather than resolved from DI, deliberately. This is a security control in
            // front of an expensive verify, and a control that only exists when somebody remembered
            // to register it is a control that will one day be missing on the host that needed it
            // most. Created where the endpoint is created: one instance per application, and no way
            // to map /auth/local without it.
            var loginThrottle = new LocalLoginThrottle();

            app.MapGet("/auth/login", (HttpContext ctx, IAntiforgery antiforgery) =>
                Results.Content(RenderLoginPage(ctx, rbac, antiforgery, host), LoginPageContentType));

            // OAuth challenge — redirects to the provider.
            app.MapGet("/auth/challenge/{provider}", (string provider, HttpContext ctx) =>
            {
                // Usable, not merely Enabled: challenging a scheme that was never registered
                // (because its secret is missing) throws instead of redirecting.
                var scheme = provider.ToLowerInvariant() switch
                {
                    "google" when RbacService.IsOAuthProviderUsable(rbac.Config.Google)
                        => GoogleDefaults.AuthenticationScheme,
                    "microsoft" when RbacService.IsOAuthProviderUsable(rbac.Config.Microsoft)
                        => MicrosoftAccountDefaults.AuthenticationScheme,
                    _ => null
                };
                if (scheme == null) return Results.Redirect("/auth/login?error=unknown_provider");

                return Results.Challenge(
                    new AuthenticationProperties { RedirectUri = "/auth/complete" }, new[] { scheme });
            });

            // Windows challenge + completion in one endpoint. Negotiate answers a challenge with
            // 401 + WWW-Authenticate and the browser re-requests THIS SAME url carrying the
            // token, so the second pass lands in the authenticated branch.
            //
            // TWO MODES (SB-01, table WindowsChallenge.Mode): SignIn when Windows sign-in is on (the
            // RBAC path, plus the local-administrator proof for a loopback caller), and ProofOnly when
            // it is off on a host that requires a local administrator and the caller is on loopback:
            // Negotiate runs ONLY to read the token's groups, and nothing is recorded in the user store.
            app.MapGet("/auth/challenge/windows", async (HttpContext ctx) =>
            {
                var loopback = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
                var mode = WindowsChallenge.Mode(rbac.Config.Windows.Enabled, host.LoopbackRequiresLocalAdministrator, loopback);
                if (mode == WindowsChallengeMode.Disabled)
                    return Results.Redirect("/auth/login?error=windows_disabled");

                var result = await ctx.AuthenticateAsync(NegotiateDefaults.AuthenticationScheme);
                if (!result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true)
                    return Results.Challenge(new AuthenticationProperties(),
                        new[] { NegotiateDefaults.AuthenticationScheme });

                return await CompleteWindowsSignIn(ctx, rbac, host, result.Principal, mode, loopback, LocalAdministratorProof.Read);
            });

            // OAuth completion — the cookie the OAuth handler signed in with is already present.
            app.MapGet("/auth/complete", async (HttpContext ctx) =>
            {
                var result = await ctx.AuthenticateAsync();
                if (!result.Succeeded || result.Principal == null)
                    return Results.Redirect("/auth/login?error=auth_failed");

                var provider = result.Principal.Identity?.AuthenticationType ?? "unknown";

                // A Windows principal has no email claim. If one somehow reaches here, fork
                // rather than bouncing it to error=no_email — which is what the original,
                // email-only completion did to every Windows login.
                if (AuthProviders.IsWindows(provider))
                    return await CompleteWindowsSignIn(ctx, rbac, host, result.Principal, WindowsChallengeMode.SignIn,
                        AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress), LocalAdministratorProof.Read);

                var email = result.Principal.FindFirstValue(ClaimTypes.Email) ?? "";
                var name = result.Principal.FindFirstValue(ClaimTypes.Name) ?? email;
                if (string.IsNullOrEmpty(email))
                    return Results.Redirect("/auth/login?error=no_email");

                var config = rbac.Config;
                var providerConfig = provider.Contains("Google", StringComparison.OrdinalIgnoreCase)
                    ? config.Google : config.Microsoft;
                if (!string.IsNullOrEmpty(providerConfig.AllowedDomain))
                {
                    var domain = email.Split('@').LastOrDefault() ?? "";
                    if (!domain.Equals(providerConfig.AllowedDomain, StringComparison.OrdinalIgnoreCase))
                        return Results.Redirect("/auth/login?error=domain_restricted");
                }

                var user = rbac.RecordLogin(email, name, provider);
                if (user == null) return Results.Redirect("/auth/login?error=access_denied");

                await IssueSessionCookie(ctx, rbac, email, name, user.Role, provider);
                return Results.Redirect("/");
            });

            // Local username + password. The Argon2id machinery in RbacService was wired to no
            // endpoint at all — the hashes were written and never readable by any sign-in path.
            app.MapPost("/auth/local", async (HttpContext ctx, IAntiforgery antiforgery) =>
            {
                // FIRST, before the form is read (INV-8f): a password travels only over HTTPS or
                // loopback. Guard: LocalPasswordTransportTests.
                var loopbackCaller = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
                if (!LocalPasswordTransport.Allowed(ctx.Request.IsHttps, loopbackCaller))
                { Log.Warning("[Auth] Local sign-in refused for {Remote}: password over plain HTTP from the network", ctx.Connection.RemoteIpAddress); return Results.Redirect("/auth/login?error=https_required"); }

                if (!rbac.Config.LocalPassword.Enabled)
                    return Results.Redirect("/auth/login?error=local_disabled");

                try { await antiforgery.ValidateRequestAsync(ctx); }
                catch (AntiforgeryValidationException) { return Results.Redirect("/auth/login?error=expired"); }

                var form = await ctx.Request.ReadFormAsync();
                var username = form["username"].ToString().Trim();
                var password = form["password"].ToString();

                // The verify below costs 19 MiB and 2 Argon2id iterations WHETHER OR NOT the
                // account exists — ValidateLocalLogin runs a dummy hash on a miss so a wrong
                // username and a wrong password take the same time, which is deliberate. Nothing
                // stood in front of it: no attempt limit, and no bound on how many could run at
                // once. Both are LocalLoginThrottle's job, and the two answers it can give are
                // different states on purpose.
                var caller = LocalLoginThrottle.KeyFor(ctx.Connection.RemoteIpAddress);
                var admission = await loginThrottle.TryBeginVerificationAsync(caller, ctx.RequestAborted);

                if (admission == LoginAdmission.LockedOut)
                {
                    Log.Warning(
                        "[Auth] Local sign-in refused for {Remote} — locked out for {Remaining:N0}s "
                        + "after {Max} failed attempts",
                        ctx.Connection.RemoteIpAddress, loginThrottle.LockoutRemaining(caller).TotalSeconds,
                        LocalLoginThrottle.MaxAttempts);
                    return Results.Redirect("/auth/login?error=too_many_attempts");
                }

                if (admission == LoginAdmission.Busy)
                {
                    // NOT recorded as a failure. Counting it would let a flood lock out every
                    // legitimate caller without one password ever being guessed.
                    Log.Warning(
                        "[Auth] Local sign-in deferred for {Remote} — {Max} password verifications "
                        + "already running", ctx.Connection.RemoteIpAddress,
                        LocalLoginThrottle.MaxConcurrentVerifications);
                    return Results.Redirect("/auth/login?error=busy");
                }

                RbacUser? user;
                try
                {
                    user = rbac.ValidateLocalLogin(username, password);
                }
                finally
                {
                    // In a finally because a slot that is taken and never returned shrinks the
                    // endpoint's capacity for the life of the process.
                    loginThrottle.Release();
                }

                if (user == null)
                {
                    loginThrottle.RecordFailure(caller);
                    Log.Warning("[Auth] Local sign-in failed for {User} from {Remote}",
                        username, ctx.Connection.RemoteIpAddress);
                    return Results.Redirect("/auth/login?error=bad_credentials");
                }

                loginThrottle.RecordSuccess(caller);
                await IssueSessionCookie(ctx, rbac, user.Email, user.DisplayName, user.Role, AuthProviders.Local);
                return Results.Redirect("/");
            }).DisableAntiforgery();   // validated explicitly above, against the token in the rendered form

            // Sign-out is a POST with an antiforgery token (E18): a GET that signs out can be fired by
            // any page the operator opens, with an <img> tag. GET renders a one-button form instead.
            // Guard: LogoutIsPostTests.
            app.MapGet("/auth/logout", (HttpContext ctx, IAntiforgery antiforgery) =>
                Results.Content(RenderLogoutPage(ctx, antiforgery), LoginPageContentType));

            app.MapPost("/auth/logout", async (HttpContext ctx, IAntiforgery antiforgery) =>
            {
                try { await antiforgery.ValidateRequestAsync(ctx); }
                catch (AntiforgeryValidationException)
                {
                    Log.Warning("[Auth] Sign-out refused for {Remote}: the form's antiforgery token did not validate",
                        ctx.Connection.RemoteIpAddress);
                    return Results.Redirect("/auth/logout");
                }

                // I3 (lane bundle-u8-lan-sign-in, Adrian: "every browser for that user"): BEFORE the cookies go, raise
                // the sign-out counter of every principal this browser's tickets carry, so a copy of either ticket, in
                // any browser, is refused from now on. The keys come ONLY from the two per-scheme authenticate calls
                // (one KeyFor per ticket identity), never from ctx.User. Memory is bumped before the write: a failed
                // write still refuses copies in this process (R9) and the page says so (text 7).
                var keys = new HashSet<string>(StringComparer.Ordinal);
                var sessionTicket = (await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Principal;
                if (SignOutGenerations.KeyFor(sessionTicket?.Identities.FirstOrDefault(i => i.IsAuthenticated)) is { } sessionKey)
                    keys.Add(sessionKey);
                var proofTicket = await LocalAdministratorProof.AuthenticateAsync(ctx);
                if (SignOutGenerations.KeyFor(proofTicket?.Identities.FirstOrDefault(i => i.IsAuthenticated)) is { } proofKey)
                    keys.Add(proofKey);

                var recorded = true;
                if (keys.Count > 0)
                {
                    try { rbac.SignOutGenerations.Bump(keys); }
                    catch (Exception ex)
                    {
                        recorded = false;
                        Log.Error(ex, "[Auth] Sign-out for {Remote} could not be saved to {File}. Copies of its sign-in are refused "
                            + "until SQLTriage restarts, and may work again after that.",
                            ctx.Connection.RemoteIpAddress, rbac.SignOutGenerations.FilePath);
                    }
                }

                // I1 (G1-04): EVERY sign-out-capable scheme, not just the session cookie. The proof
                // cookie admitted the browser in posture Off after a sign-out that left it behind.
                await SignOutEverySchemeAsync(ctx);
                return Results.Redirect(recorded ? SignedOutPath : "/auth/login?error=" + SignOutNotRecordedError);
            }).DisableAntiforgery();   // validated explicitly above, against the token in the rendered form

            app.MapGet("/auth/me", (HttpContext ctx) =>
            {
                var loopback = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
                if (ctx.User.Identity?.IsAuthenticated != true)
                {
                    // An anonymous caller from the network learns only that it is not signed in
                    // (E18): whether RBAC is enforced and who holds the hatch are reconnaissance.
                    // Loopback keeps the four fields. Guard: AnonymousAuthMeTests.
                    if (!loopback)
                        return Results.Json(new { authenticated = false });

                    return Results.Json(new
                    {
                        authenticated = false,
                        enforced = rbac.IsRbacEnforced(),
                        loopback,
                        // The SAME call the admission gate makes, so this report cannot say a
                        // caller holds the hatch when the gate would not give it to them. It used
                        // to be `loopback || AllowRemoteBootstrapAdmin`, which reported
                        // bootstrapEligible:true on a fully enforced install. That flag no longer
                        // exists (2026-08-03), so this field now tracks the caller's socket
                        // address and nothing else. It is still the honest one to read when
                        // auditing the hatch: `enforced` says whether RBAC is being applied right
                        // now, which is a different question.
                        //
                        // INV-8h: on a host that requires one, loopback alone is not eligible; the
                        // local-administrator proof must be attached too. Written INLINE so the IL
                        // census (LoopbackTrustCensusTests) reads the same in Debug and Release.
                        bootstrapEligible = rbac.IsBootstrapEligible(LoopbackTrust.Qualifies(loopback, LocalAdministratorProof.FromPrincipal(ctx.User), host))
                    });
                }

                // The ROLE comes from the store, never from the cookie. A cookie minted for a user
                // who has since been removed or disabled would otherwise keep reporting the role
                // it was stamped with for the full 8-hour sliding lifetime.
                var identity = ctx.User.FindFirstValue(SqlTriageAuthClaims.IdentityKey);
                var providerName = ctx.User.FindFirstValue(SqlTriageAuthClaims.Provider);
                var resolved = rbac.ResolvePrincipal(
                    providerName, identity, ctx.User.FindFirstValue(ClaimTypes.PrimarySid));

                return Results.Json(new
                {
                    authenticated = true,
                    identity,
                    email = ctx.User.FindFirstValue(ClaimTypes.Email),
                    name = ctx.User.FindFirstValue(ClaimTypes.Name),
                    role = resolved.Role,
                    accountStatus = resolved.Status.ToString().ToLowerInvariant(),
                    provider = providerName,
                    enforced = rbac.IsRbacEnforced(),
                    loopback
                });
            });
        }

        // ── Sign-out ─────────────────────────────────────────────────────

        /// <summary>
        /// INVARIANT I1 (G1-04): a sign-out clears EVERY authentication artefact that can admit the
        /// browser. The set is ENUMERATED FROM THE SCHEME REGISTRY (every scheme whose handler can sign
        /// out: today the session cookie and, on a host that registers it, the local-administrator proof
        /// cookie), never a hand list of names, so a cookie scheme added later is cleared too and an
        /// unregistered scheme is never named (SignOutAsync on one throws).
        ///
        /// <para>EVERY sign-out path calls this, and it is one of exactly two places in the product that
        /// call SignOutAsync (the other is <see cref="LocalAdministratorProof.ClearIfCarriedAsync"/>).
        /// Guards: LogoutIsPostTests (behaviour, over a socket) and SignOutSiteCensusTests (IL: no third
        /// SignOutAsync site appears unlisted). What the census cannot see: a NEW path that ought to sign
        /// out but calls nothing at all.</para>
        /// </summary>
        internal static async Task SignOutEverySchemeAsync(HttpContext ctx)
        {
            var schemes = ctx.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>();
            foreach (var scheme in await schemes.GetAllSchemesAsync())
                if (typeof(IAuthenticationSignOutHandler).IsAssignableFrom(scheme.HandlerType))
                    await ctx.SignOutAsync(scheme.Name);
        }

        // ── Windows sign-in ──────────────────────────────────────────────

        /// <summary>
        /// Completes a Windows sign-in, in either challenge mode, by the outcome table
        /// <see cref="WindowsSignIn.Outcome"/> (CompleteWindowsSignInTests).
        ///
        /// <para><b>The local-administrator proof is decided FIRST</b>, before the user store is
        /// consulted, and minted whenever <see cref="LocalAdministratorProof.MayMint"/> holds, in
        /// EVERY posture and whether or not <c>RecordLogin</c> accepts the user (SB-02): break-glass
        /// exists for exactly the install whose store refuses everyone. <b>ProofOnly never calls
        /// <c>RecordLogin</c></b>, never creates or updates an RBAC user, and never issues a session
        /// cookie or a role (SB-01).</para>
        ///
        /// <para><paramref name="probe"/> is injected (ruling SC-16: no process-wide mutable seam); the
        /// shipped endpoints pass <see cref="LocalAdministratorProof.Read"/>.</para>
        /// </summary>
        internal static async Task<IResult> CompleteWindowsSignIn(
            HttpContext ctx, RbacService rbac, HostEnvironmentInfo host, ClaimsPrincipal principal,
            WindowsChallengeMode mode, bool loopback, Func<WindowsIdentity, LocalAdministratorProof.Reading> probe)
        {
            if (mode == WindowsChallengeMode.Disabled)
                return Results.Redirect("/auth/login?error=windows_disabled");

            var rawName = principal.Identity?.Name ?? "";
            if (string.IsNullOrWhiteSpace(rawName))
                return Results.Redirect("/auth/login?error=no_windows_identity");

            var parsed = WindowsIdentityKey.Parse(rawName);
            var key = parsed.Ok ? parsed.Key : rawName;

            // SIDs survive a rename; names do not. Bind it on the way in.
            var windowsIdentity = principal.Identity as WindowsIdentity;
            var sid = windowsIdentity?.User?.Value
                      ?? principal.FindFirstValue(ClaimTypes.PrimarySid);

            // INV-8h: read the token's groups for a LOOPBACK caller (the proof is loopback-only by
            // MayMint). One log line per attempt, with 544's attributes (L8-6 reads it).
            var isMember = false;
            if (loopback && windowsIdentity != null)
            {
                var reading = probe(windowsIdentity);
                LocalAdministratorProof.LogTokenGroups(key, reading);
                isMember = reading.IsMember;
            }
            // INVARIANT I2 (G1-04 / LC-06): a Windows sign-in that does NOT mint clears a proof this
            // request CARRIES. The proof belongs to the Windows identity that last proved itself on this
            // browser; a later identity that reads a non-member must not ride it. A request carrying no
            // proof gets no proof Set-Cookie. Guard: CompleteWindowsSignInTests.A_windows_sign_in_that_does_not_mint_clears_a_carried_proof.
            if (WindowsSignIn.MintsProof(mode, loopback, isMember))
                await LocalAdministratorProof.MintAsync(ctx, sid, rbac);
            else
                await LocalAdministratorProof.ClearIfCarriedAsync(ctx);

            RbacUser? user = null;
            var refusal = "access_denied";
            if (mode == WindowsChallengeMode.SignIn)
            {
                // The OAuth email-suffix check cannot apply to a principal with no email claim —
                // this is the Windows-domain analogue.
                var allowed = rbac.Config.Windows.AllowedDomains;
                if (allowed is { Count: > 0 }
                    && !allowed.Any(d => d.Trim().Equals(parsed.Domain, StringComparison.OrdinalIgnoreCase)))
                {
                    Log.Warning("[Auth] Windows sign-in refused for {Principal}: domain not in the allow-list", key);
                    refusal = "domain_restricted";
                }
                else
                {
                    user = rbac.RecordLogin(key, rawName, AuthProviders.Windows, sid);
                }
            }

            var outcome = WindowsSignIn.Outcome(
                mode, loopback, isMember, storeAccepted: user != null,
                postureOff: rbac.DescribeEnforcementPosture().Kind == RbacService.PostureKind.Off,
                requiresAdmin: host.LoopbackRequiresLocalAdministrator);

            switch (outcome)
            {
                case WindowsSignInOutcome.Session:
                    await IssueSessionCookie(ctx, rbac, key, user!.DisplayName, user.Role, AuthProviders.Windows, sid);
                    return Results.Redirect("/");

                case WindowsSignInOutcome.ProofCookieOnly:
                    // The proof admits in posture Off and reaches break-glass in any posture. No session.
                    Log.Information("[Auth] Local administrator proof issued to {Principal} ({Mode}); no session cookie", key, mode);
                    return Results.Redirect("/");

                case WindowsSignInOutcome.NotLocalAdmin:
                    return Results.Redirect("/auth/login?error=" + NotLocalAdminError(host));

                case WindowsSignInOutcome.WindowsDisabled:
                    return Results.Redirect("/auth/login?error=windows_disabled");

                default:
                    return Results.Redirect("/auth/login?error=" + refusal);
            }
        }

        /// <summary>The refusal code for a caller who is not a member of BUILTIN\Administrators (SB-10).</summary>
        internal static string NotLocalAdminError(HostEnvironmentInfo host)
            => host.SharesProcessWithDesktopWindow ? NotLocalAdminDesktopErrorCode : NotLocalAdminErrorCode;

        /// <summary>Service host / <c>--server</c>: the caller is not a member of BUILTIN\Administrators.</summary>
        internal const string NotLocalAdminErrorCode = "not_local_admin";

        /// <summary>I3: where a sign-out that was recorded lands; the sign-in page shows approved text 6 there.</summary>
        internal const string SignedOutPath = "/auth/login?signedout=1";

        /// <summary>I3: the error code of a sign-out whose record could not be saved (approved text 7).</summary>
        internal const string SignOutNotRecordedError = "signout_not_recorded";

        /// <summary>Approved text 6 (Adrian 2026-11-24): the page a recorded sign-out lands on.</summary>
        internal const string SignedOutText =
            "You are signed out. Saved copies of this browser's sign-in no longer work. If you typed a Windows password "
            + "into this browser, close the browser so it forgets it.";

        /// <summary>Desktop server mode: as <see cref="NotLocalAdminErrorCode"/>, and the window is the way in.</summary>
        internal const string NotLocalAdminDesktopErrorCode = "not_local_admin_desktop";

        /// <summary>
        /// Issues the SAME cookie for every provider. One session model means one /auth/me,
        /// one logout, and one place a role can come from. The ticket is built by
        /// <see cref="NewSessionIdentity"/> (stamped for the sign-out store, I3). Internal so the test hosts issue the
        /// shipped ticket instead of copying it (lane bundle-u8-lan-sign-in, 2a).
        /// </summary>
        internal static async Task IssueSessionCookie(
            HttpContext ctx, RbacService rbac, string identityKey, string displayName, string role, string provider,
            string? sid = null)
        {
            var identity = NewSessionIdentity(rbac, identityKey, displayName, role, provider, sid);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

            Log.Information("[Auth] Signed in {Principal} via {Provider} as {Role}", identityKey, provider, role);
        }

        /// <summary>
        /// THE builder of a session ticket (generation rule 2a, lane bundle-u8-lan-sign-in 2d): the claims
        /// <see cref="IssueSessionCookie"/> has always issued, plus the <see cref="SqlTriageAuthClaims.SignOutGeneration"/>
        /// stamp for <see cref="SignOutGenerations.KeyFor"/> of the identity it builds. Every test that hands a circuit an
        /// AUTHENTICATED identity builds it here, so no test is a second issuer.
        /// </summary>
        internal static ClaimsIdentity NewSessionIdentity(
            RbacService rbac, string identityKey, string? displayName, string role, string provider, string? sid = null)
        {
            var claims = new List<Claim>
            {
                new(SqlTriageAuthClaims.IdentityKey, identityKey),
                new(ClaimTypes.Name, string.IsNullOrEmpty(displayName) ? identityKey : displayName),
                new(ClaimTypes.Role, role),
                new(SqlTriageAuthClaims.Provider, provider),
                new("provider", provider)   // back-compat with readers of the original claim name
            };

            // Carry the SID so the per-request store lookup can match a Windows principal that was
            // renamed mid-session — the same reason the record stores one. The role claim above is
            // now advisory only: every reader resolves against the store.
            if (!string.IsNullOrEmpty(sid))
                claims.Add(new Claim(ClaimTypes.PrimarySid, sid));

            // Only email-class principals get an Email claim. Stamping DOMAIN\user into
            // ClaimTypes.Email would hand every downstream email reader a value that is not one.
            if (!AuthProviders.IsWindows(provider) && identityKey.Contains('@'))
                claims.Add(new Claim(ClaimTypes.Email, identityKey));

            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            // identityKey is non-empty at every caller, so KeyFor is never null here.
            identity.AddClaim(new Claim(SqlTriageAuthClaims.SignOutGeneration,
                rbac.SignOutGenerations.Stamp(SignOutGenerations.KeyFor(identity)!)));
            return identity;
        }

        // ── Login page ───────────────────────────────────────────────────

        /// <summary>
        /// Renders the sign-in page. It must NEVER be blank.
        ///
        /// <para>The original built a list of provider links and interpolated it into the page.
        /// With both providers off, that list was empty and the page rendered a heading over
        /// nothing — no explanation, no recovery route, on the exact screen an operator reaches
        /// after locking themselves out. When there is nothing to offer, this says so in plain
        /// words and names the way back in.</para>
        ///
        /// <para><b>It must also stay SELF-CONTAINED.</b> Since
        /// <see cref="InteractiveAppAdmission"/> moved the boundary, this is the only page an
        /// unauthenticated non-loopback caller can reach — and the gate refuses static assets to
        /// that caller along with everything else. Every style here is therefore inline and there
        /// is no <c>&lt;link&gt;</c>, <c>&lt;script&gt;</c>, font or image reference anywhere in
        /// it. Adding one would not 404; it would 401, and the recovery screen would render
        /// unstyled to the person who is already locked out.
        /// <c>InteractiveAppAdmissionTests.TheSignInPageNeedsNoStaticAsset</c> fails if that
        /// changes, so the constraint is enforced rather than remembered.</para>
        /// </summary>
        /// <param name="host">
        /// The host captured at install. Display only (the link and the posture sentence); null, which
        /// only a direct test call passes, renders as a host that does not require a local administrator.
        /// </param>
        internal static string RenderLoginPage(HttpContext ctx, RbacService rbac, IAntiforgery? antiforgery, HostEnvironmentInfo? host = null)
        {
            var config = rbac.Config;
            var requiresAdmin = host?.LoopbackRequiresLocalAdministrator == true;
            var enc = HtmlEncoder.Default;
            var body = new System.Text.StringBuilder();

            // Read ONCE (C4B-02): the password branch, the admin-link branch and the banner use this one fact.
            var loopback = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);

            // U8 4b (B4, Adrian SB-13 b): a network caller on plain HTTP is told so, FIRST. While HTTPS is Live this
            // branch is unreachable from the LAN (LanTransportPolicy redirects first); it is what a caller sees
            // while HTTPS is Absent or not yet measured. Guard: LanTransportPolicyTests.
            if (!loopback && !ctx.Request.IsHttps)
                body.Append("<p style='color:#fc6;margin:0 0 24px'>This connection is not encrypted. Anyone on your network can read it.</p>");

            var error = ctx.Request.Query["error"].ToString();

            // The sign-in methods are composed FIRST (into their own buffer, written below the error line), because
            // the signin_required sentence depends on whether any is offered (text 2b, lane bundle-u8-lan-sign-in).
            // Which methods are offered is unchanged.
            var methods = new System.Text.StringBuilder();
            var options = 0;

            if (config.Windows.Enabled)
            {
                options++;
                methods.Append("<p><a style='color:#4af' href='/auth/challenge/windows'>Sign in with your Windows account</a></p>");
            }
            else if (requiresAdmin && loopback)
            {
                // INV-8h: on this machine, the way in while nothing else is configured is a Windows
                // sign-in that proves BUILTIN\Administrators (the challenge's ProofOnly mode). Shown
                // whatever Windows.Enabled says; when Windows sign-in is on, the link above already
                // goes to the same endpoint and this one is not added twice.
                options++;
                methods.Append("<p><a style='color:#4af' href='/auth/challenge/windows'>Sign in with Windows (this computer's administrators)</a></p>");
            }

            // Offer a provider only if it was actually registered — an enabled-but-incomplete
            // provider is skipped by RegisterOAuthProvider, and a link to a scheme that does not
            // exist is a dead end dressed as a way in. Say so instead.
            AppendOAuthOption(methods, config.Google, "Google", "/auth/challenge/google", ref options);
            AppendOAuthOption(methods, config.Microsoft, "Microsoft", "/auth/challenge/microsoft", ref options);

            if (config.LocalPassword.Enabled
                && !LocalPasswordTransport.Allowed(ctx.Request.IsHttps, loopback))
            {
                // INV-8f: no password form to a network caller on plain HTTP. Say where it can sign in.
                options++;
                AppendHttpsRequired(methods, ctx, enc);
            }
            else if (config.LocalPassword.Enabled)
            {
                options++;
                var token = antiforgery?.GetAndStoreTokens(ctx);
                methods.Append("<form method='post' action='/auth/local' style='margin:24px auto;max-width:320px;text-align:left'>");
                if (token?.RequestToken != null)
                    methods.Append("<input type='hidden' name='").Append(enc.Encode(token.FormFieldName))
                        .Append("' value='").Append(enc.Encode(token.RequestToken)).Append("' />");
                methods.Append("<label style='display:block;margin:8px 0 4px'>Username</label>")
                    .Append("<input name='username' autocomplete='username' style='width:100%;padding:8px' />")
                    .Append("<label style='display:block;margin:12px 0 4px'>Password</label>")
                    .Append("<input name='password' type='password' autocomplete='current-password' style='width:100%;padding:8px' />")
                    .Append("<button type='submit' style='margin-top:16px;padding:8px 16px;width:100%'>Sign in</button>")
                    .Append("</form>");
            }

            if (!string.IsNullOrEmpty(error))
                body.Append("<p style='color:#f88;margin:0 0 24px'>").Append(enc.Encode(DescribeError(error, requiresAdmin, options > 0))).Append("</p>");

            // I3, approved text 6: only on the page a RECORDED sign-out lands on (?signedout=1), never beside the
            // signout_not_recorded error (text 7), and only when this browser really holds no sign-in, so the sentence
            // is true for the browser reading it. Decided from ctx.User only (no loopback read here).
            if (string.Equals(ctx.Request.Query["signedout"].ToString(), "1", StringComparison.Ordinal)
                && !string.Equals(error, SignOutNotRecordedError, StringComparison.Ordinal)
                && ctx.User.Identity?.IsAuthenticated != true
                && !LocalAdministratorProof.FromPrincipal(ctx.User))
                body.Append("<p style='color:#8c8;margin:0 0 24px'>").Append(enc.Encode(SignedOutText)).Append("</p>");
            body.Append(methods);

            if (options == 0)
            {
                // The blank-page case. Say what is wrong and how to get back in.
                //
                // INVARIANT (I-1, lane signin-onboarding-followups): the ONLY sentence here about
                // access control's state is the posture headline RbacService computes; no literal
                // may claim RBAC is on or off. This block is reached in Off (a fresh install browsed
                // from the LAN), Lapsed and ConfigDidNotLoad, and never in Enforcing except in a race
                // with a concurrent save (Config and the posture are read under separate locks). The
                // recovery advice is chosen by posture Kind and must be true in the posture it is
                // shown in. Pinned per posture by SqlTriageAuthLoginPageTests.
                var port = ctx.Request.Host.Port ?? 80;
                var posture = rbac.DescribeEnforcementPosture(requiresAdmin);
                body.Append("<div style='max-width:640px;margin:0 auto;text-align:left;line-height:1.6'>")
                    .Append("<p><strong>There is no way to sign in, because no sign-in method is configured.</strong></p>")
                    .Append("<p>").Append(enc.Encode(posture.Headline)).Append("</p>");
                AppendRecoveryAdvice(body, posture.Kind, port, requiresAdmin);
                body.Append("</div>");
            }

            // The charset declaration is not cosmetic. This page is UTF-8 (an em dash in the
            // title, ▸ in the Settings path) and was served as bare `text/html`, so
            // browsers fell back to their locale default and rendered mojibake — on the one screen
            // an operator reaches when they are already locked out. Declared twice on purpose: the
            // response header (below, at the Results.Content call) and the document itself, so a
            // saved copy or a proxy that rewrites the header still reads correctly.
            return $@"<!DOCTYPE html>
<html><head><meta charset='utf-8' /><title>Sign In — SQLTriage</title><meta name='viewport' content='width=device-width,initial-scale=1' /></head>
<body style='background:#1a1a2e;color:#eee;font-family:Consolas,monospace;padding:40px;text-align:center'>
<h1>SQLTriage</h1>
<h2>Sign In</h2>
<div style='margin:24px auto;max-width:720px'>{body}</div>
</body></html>";
        }

        /// <summary>
        /// Replaces the password form for a network caller on plain HTTP (INV-8f), by the MEASURED HTTPS state
        /// (U8 4b, <see cref="WebListenerInfo.HttpsState"/>): Live links to the HTTPS sign-in page; Absent says HTTPS
        /// is not running; Unknown (start-up, or no <see cref="WebListenerInfo"/> registered, SA-08) says it is not
        /// yet confirmed. In a shipped host the Live branch is unreachable (LanTransportPolicy redirects a LAN http
        /// caller first, C4B-13); it is kept as defence in depth and tested through this renderer only. Guards:
        /// LocalPasswordTransportTests, HttpsListenerStateTests.
        /// </summary>
        private static void AppendHttpsRequired(System.Text.StringBuilder body, HttpContext ctx, HtmlEncoder enc)
        {
            var info = ctx.RequestServices?.GetService<WebListenerInfo>();
            var httpsPort = info?.HttpsPort;
            if (info is not null && info.IsHttpsLive && httpsPort is int port)
            {
                var url = $"https://{ctx.Request.Host.Host}:{port}/auth/login";
                body.Append("<p>For your password's safety, sign in over HTTPS: <a style='color:#4af' href='")
                    .Append(enc.Encode(url)).Append("'>").Append(enc.Encode(url)).Append("</a></p>");
                return;
            }

            if (info is null || info.HttpsState == HttpsListenerState.Unknown)
            {
                body.Append("<p>Password sign-in needs HTTPS, which this server has not yet confirmed is running. ")
                    .Append("Reload this page in a few seconds.</p>");
                return;
            }

            body.Append("<p>Password sign-in needs HTTPS, which is not running on this server. Sign in from ")
                .Append("the server itself, or ask the administrator to set up HTTPS.</p>");
        }

        /// <summary>
        /// The sign-out page: one button, a POST with the antiforgery token, rendered the way the
        /// sign-in form renders it. Self-contained like the sign-in page. Guard: LogoutIsPostTests.
        /// </summary>
        internal static string RenderLogoutPage(HttpContext ctx, IAntiforgery? antiforgery)
        {
            var enc = HtmlEncoder.Default;
            var form = new System.Text.StringBuilder();
            var token = antiforgery?.GetAndStoreTokens(ctx);
            form.Append("<form method='post' action='/auth/logout' style='margin:24px auto;max-width:320px'>");
            if (token?.RequestToken != null)
                form.Append("<input type='hidden' name='").Append(enc.Encode(token.FormFieldName))
                    .Append("' value='").Append(enc.Encode(token.RequestToken)).Append("' />");
            form.Append("<button type='submit' style='padding:8px 16px;width:100%'>Sign out</button></form>");

            return $@"<!DOCTYPE html>
<html><head><meta charset='utf-8' /><title>Sign Out - SQLTriage</title><meta name='viewport' content='width=device-width,initial-scale=1' /></head>
<body style='background:#1a1a2e;color:#eee;font-family:Consolas,monospace;padding:40px;text-align:center'>
<h1>SQLTriage</h1>
<h2>Sign Out</h2>
<div style='margin:24px auto;max-width:720px'>{form}</div>
</body></html>";
        }

        /// <summary>
        /// The way back in when the sign-in page has nothing to offer, keyed on the posture
        /// <see cref="RbacService.PostureKind"/> so each sentence is true in the state it is shown
        /// in. Off gets no file path and no account detail: a fresh install is browsed from the LAN
        /// by anyone. Enforcing is reachable only in a race with a concurrent save, and gets the
        /// Lapsed advice with no sentence claiming enforcement. Pinned by
        /// <c>SqlTriageAuthLoginPageTests</c>.
        /// </summary>
        private static void AppendRecoveryAdvice(System.Text.StringBuilder body, RbacService.PostureKind kind, int port, bool requiresAdmin = false)
        {
            switch (kind)
            {
                case RbacService.PostureKind.Off:
                    // True whether or not accounts exist (brief 9d F3): an install set up before access control
                    // could be switched on has an administrator and still lands here.
                    if (requiresAdmin)
                    {
                        // INV-8h: on this host, "this machine" means a member of this computer's
                        // Administrators group who signs in with Windows on it.
                        body.Append("<p>While access control is off, only members of this computer's Administrators group can ")
                            .Append("use SQLTriage, from this machine, after signing in with Windows. On the server itself, open ")
                            .Append("<code>http://localhost:").Append(port).Append("/auth/login</code>, sign in with Windows, then open ")
                            .Append("<code>http://localhost:").Append(port).Append("/settings</code> (Security &amp; Access) to ")
                            .Append("choose a sign-in method and switch access control on.</p>");
                        return;
                    }
                    body.Append("<p>Only this machine can use SQLTriage while access control is off. On the server itself, open ")
                        .Append("<code>http://localhost:").Append(port).Append("/settings</code> (Security &amp; Access) to ")
                        .Append("choose a sign-in method and switch access control on; if there are no accounts yet, open ")
                        .Append("<code>http://localhost:").Append(port).Append("/onboarding</code> first.</p>");
                    return;

                case RbacService.PostureKind.ConfigDidNotLoad:
                    if (requiresAdmin)
                    {
                        // Approved text 8 (Adrian 2026-11-24, R13): on a shipped host /settings first needs a Windows
                        // sign-in by a member of the local Administrators group (INV-8h).
                        body.Append("<p>The access-control settings file could not be read. On the server itself, open ")
                            .Append("<code>http://localhost:").Append(port).Append("/auth/login</code>, sign in with Windows ")
                            .Append("as a member of its Administrators group, then open ")
                            .Append("<code>http://localhost:").Append(port).Append("/settings</code>. It explains how to ")
                            .Append("restore the file or replace it.</p>");
                        return;
                    }
                    body.Append("<p>The access-control settings file could not be read. On the server itself, open ")
                        .Append("<code>http://localhost:").Append(port).Append("/settings</code>. It explains how to ")
                        .Append("restore the file or replace it.</p>");
                    return;

                default:   // Lapsed, and Enforcing in a race (C-14)
                    // Approved text 9 (Adrian 2026-11-24, R13): on a shipped host the first and last paragraphs name
                    // the Windows sign-in by a member of the local Administrators group (INV-8h); the two middle
                    // paragraphs are the same on every host.
                    if (requiresAdmin)
                        body.Append("<p>To get back in, on the server itself (at its console or over RDP), open ")
                            .Append("<code>http://localhost:").Append(port).Append("/auth/login</code> and sign in with ")
                            .Append("Windows as a member of its Administrators group, then open ")
                            .Append("<code>http://localhost:").Append(port).Append("/settings</code>. If a recovery ")
                            .Append("password was set, it asks for it.</p>");
                    else
                        body.Append("<p>To get back in, open <code>http://localhost:").Append(port)
                            .Append("/settings</code> from the console of this machine, or over RDP. Requests from this ")
                            .Append("machine can still reach Settings. If a recovery password was set, it asks for it.</p>");
                    body.Append("<p>On the Security &amp; Access tab, under Sign-in methods, switch on a method an Admin ")
                        .Append("account can use: Windows authentication for a Windows account, Local passwords for an ")
                        .Append("account that already has a password, or Google or Microsoft.</p>")
                        .Append("<p>A local Admin account with no password can be given one on the same tab.</p>");
                    if (requiresAdmin)
                        body.Append("<p>If no Admin account can sign in any of these ways, the Settings page on the server ")
                            .Append("explains why. As a last resort: stop the SQLTriage service, move ")
                            .Append("<code>Config\\rbac-users.json</code> (next to the executable) out of that folder, start ")
                            .Append("the service, sign in with Windows on the server as a member of its Administrators group, ")
                            .Append("and open <code>http://localhost:").Append(port).Append("/onboarding</code> ")
                            .Append("to create a new administrator. This removes every account.</p>");
                    else
                        body.Append("<p>If no Admin account can sign in any of these ways, the Settings page on this machine ")
                            .Append("explains why. As a last resort: stop the SQLTriage service, move ")
                            .Append("<code>Config\\rbac-users.json</code> (next to the executable) out of that folder, start ")
                            .Append("the service, and open <code>http://localhost:").Append(port).Append("/onboarding</code> ")
                            .Append("on this machine to create a new administrator. This removes every account.</p>");
                    return;
            }
        }

        /// <summary>
        /// Appends a provider's sign-in link when it is usable, or a one-line explanation when it
        /// is switched on but incomplete. An operator who enabled Google and sees nothing has no
        /// way to tell a missing secret from a missing feature.
        /// </summary>
        private static void AppendOAuthOption(
            System.Text.StringBuilder body, OAuthProviderConfig provider, string name, string route, ref int options)
        {
            if (!provider.Enabled) return;

            if (RbacService.IsOAuthProviderUsable(provider))
            {
                options++;
                body.Append("<p><a style='color:#4af' href='").Append(route).Append("'>Sign in with ")
                    .Append(name).Append("</a></p>");
                return;
            }

            body.Append("<p style='color:#c93'>").Append(name)
                .Append(" sign-in is switched on but not fully configured, so it is unavailable. ")
                .Append("An administrator can complete it in Settings ▸ Access Control.</p>");
        }

        private static string DescribeError(string code, bool requiresLocalAdministrator, bool anyMethodOffered) => code switch
        {
            // The refusal from InteractiveAppAdmission. This is the sentence an ordinary LAN user
            // reads the first time they open SQLTriage after the boundary moved, so it says what
            // to do, not "access denied". Keyed off the shipped constant so the gate and the copy
            // cannot drift into disagreeing about the code. The sentence is HOST-AWARE (I1, lane
            // bundle-u8-lan-sign-in): on a shipped host a caller on the server itself needs a proved
            // local administrator too, so it comes from SignInRule, never a literal here. Guard:
            // SignInRuleTests and SqlTriageAuthLoginPageTests.
            InteractiveAppAdmission.SignInRequiredError =>
                SignInRule.SignInRequiredSentence(requiresLocalAdministrator, anyMethodOffered),

            // The two states LocalLoginThrottle can return. They were falling through to
            // "Sign-in failed." — one sentence for a lockout, a load refusal and every unknown
            // code alike, which tells a locked-out operator to keep retrying (each retry is
            // another refusal) and tells a caller refused for SERVER LOAD that their credentials
            // were the problem. Both are read off the shipped constants so the copy cannot drift
            // from the limiter.
            //
            // What this names is the POLICY, not this caller's remaining time: the redirect
            // carries an error code and nothing else, so the page cannot know how much of the
            // window is left. LocalLoginThrottle.LockoutRemaining is logged at the endpoint, where
            // it is actually known.
            "too_many_attempts" =>
                $"Too many failed sign-in attempts from this address. After "
                + $"{LocalLoginThrottle.MaxAttempts} failures, sign-in from here is refused for "
                + $"{DescribeLockout(LocalLoginThrottle.LockoutDuration)}. Wait for that to pass, "
                + "then try again.",

            "busy" =>
                $"The server is already running the {LocalLoginThrottle.MaxConcurrentVerifications} "
                + "password checks it will run at once, so this sign-in was not attempted at all. "
                + "This says nothing about your username or password. Try again in a moment.",

            "auth_failed" => "Sign-in did not complete. Please try again.",
            "no_email" => "That provider did not return an email address, so you could not be identified.",
            "no_windows_identity" => "Windows did not supply an account name for this connection.",
            "domain_restricted" => "Your account is not in an allowed domain for this server.",
            "access_denied" => "Your account is not authorised to use this server. Ask an administrator to add it.",
            "bad_credentials" => "That username or password was not recognised.",
            "windows_disabled" => "Windows authentication is not enabled on this server.",
            "local_disabled" => "Local password sign-in is not enabled on this server.",
            "unknown_provider" => "That sign-in provider is not available on this server — it is switched off, "
                                  + "or its configuration is incomplete.",
            "expired" => "The sign-in form expired. Please try again.",
            // I3, approved text 7 (Adrian 2026-11-24, R9): the sign-out could not be saved. Memory still refuses copies
            // until a restart; the sentence says what is and is not true.
            SignOutNotRecordedError =>
                "You are signed out of this browser. SQLTriage could not save the sign-out, so saved copies of your "
                + "sign-in may work again after SQLTriage restarts. Tell the administrator.",
            // INV-8h, SB-10 (hub ruling: local administrators only). Customer-visible text.
            NotLocalAdminErrorCode =>
                "Only members of this computer's Administrators group can manage SQLTriage from this machine until "
                + "access control is set up. Ask an administrator of this computer to sign in here with Windows, open "
                + "Settings > Security, and add your account.",

            NotLocalAdminDesktopErrorCode =>
                "Only members of this computer's Administrators group can manage SQLTriage from a browser until access "
                + "control is set up. If you are the person using SQLTriage on this computer, use the SQLTriage window "
                + "instead: it already gives you full control. To use a browser, set up access control in that window "
                + "(Settings > Security) and add your account.",

            "https_required" => "Password sign-in from another machine needs HTTPS, so the password was not sent "
                                + "over this plain HTTP connection.",
            _ => "Sign-in failed."
        };

        /// <summary>
        /// Renders <see cref="LocalLoginThrottle.LockoutDuration"/> for a human. Derived from the
        /// TimeSpan rather than written out, so raising the constant changes the sentence too — a
        /// hard-coded "one minute" beside a configurable duration is the same class of defect as
        /// the message this method was added for.
        /// </summary>
        private static string DescribeLockout(TimeSpan window)
        {
            if (window.TotalSeconds < 60) return $"{window.TotalSeconds:0} seconds";

            var minutes = window.TotalMinutes;
            return minutes == Math.Floor(minutes)
                ? $"{minutes:0} minute" + (minutes >= 2 ? "s" : "")
                : $"{window.TotalSeconds:0} seconds";
        }
    }

    /// <summary>
    /// INV-8f: a password travels only over HTTPS or loopback. The one decision, read by the
    /// <c>/auth/local</c> endpoint (its first statement) and by the sign-in page (no form otherwise).
    /// Guard: <c>LocalPasswordTransportTests</c> (all four cases, and the endpoint's LAN refusal).
    /// </summary>
    internal static class LocalPasswordTransport
    {
        public static bool Allowed(bool isHttps, bool loopback) => isHttps || loopback;
    }

    /// <summary>
    /// SB-03. Whether a request carrying a Windows token (<c>Authorization: Negotiate|NTLM</c>) may
    /// reach the Negotiate handler. With Windows sign-in off, Negotiate exists only for the loopback
    /// local-administrator proof, so a network caller's token is answered 401 with no
    /// <c>WWW-Authenticate</c>. RULE-6 SURFACE (4 rows). Guard: <c>NegotiateExposureTests</c>.
    /// </summary>
    internal static class NegotiateExposure
    {
        public static bool Allowed(bool windowsEnabled, bool loopback) => windowsEnabled || loopback;

        /// <summary>The header starts with <c>Negotiate </c> or <c>NTLM </c> (OrdinalIgnoreCase). Other headers pass.</summary>
        public static bool CarriesWindowsToken(string? authorization)
            => authorization != null
               && (authorization.StartsWith("Negotiate ", StringComparison.OrdinalIgnoreCase)
                   || authorization.StartsWith("NTLM ", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The two ways <c>/auth/challenge/windows</c> runs, and the third where it does not.</summary>
    internal enum WindowsChallengeMode
    {
        /// <summary>Windows sign-in is on: the RBAC sign-in, plus the proof for a loopback local administrator.</summary>
        SignIn,

        /// <summary>Windows sign-in is off, the host requires a local administrator, and the caller is on loopback: proof only.</summary>
        ProofOnly,

        /// <summary><c>error=windows_disabled</c>, as before.</summary>
        Disabled,
    }

    /// <summary>
    /// SB-01. The challenge's mode. RULE-6 SURFACE (8 rows).
    /// Guard: <c>CompleteWindowsSignInTests.Challenge_mode_matches_the_table</c>.
    /// </summary>
    internal static class WindowsChallenge
    {
        public static WindowsChallengeMode Mode(bool windowsEnabled, bool requiresAdmin, bool loopback)
            => windowsEnabled ? WindowsChallengeMode.SignIn
             : requiresAdmin && loopback ? WindowsChallengeMode.ProofOnly
             : WindowsChallengeMode.Disabled;
    }

    /// <summary>What a completed Windows sign-in answers.</summary>
    internal enum WindowsSignInOutcome
    {
        /// <summary>Session cookie (and the proof when minted), redirect <c>/</c>.</summary>
        Session,

        /// <summary>The proof cookie only, redirect <c>/</c>.</summary>
        ProofCookieOnly,

        /// <summary><c>error=not_local_admin</c> (or <c>_desktop</c> in desktop server mode).</summary>
        NotLocalAdmin,

        /// <summary><c>error=access_denied</c> (or <c>domain_restricted</c>), as before.</summary>
        AccessDenied,

        /// <summary><c>error=windows_disabled</c>, as before.</summary>
        WindowsDisabled,
    }

    /// <summary>
    /// The outcome of a completed Windows sign-in. RULE-6 SURFACE: the whole input space is
    /// <c>CompleteWindowsSignInTests.Outcome_matches_the_table</c>. A fix round may delete, move,
    /// narrow or test this; a new branch is a brief change.
    /// </summary>
    internal static class WindowsSignIn
    {
        /// <summary>The proof is minted in SignIn and ProofOnly when <see cref="LocalAdministratorProof.MayMint"/> holds.</summary>
        public static bool MintsProof(WindowsChallengeMode mode, bool loopback, bool isMember)
            => mode != WindowsChallengeMode.Disabled && LocalAdministratorProof.MayMint(loopback, isMember);

        /// <param name="storeAccepted">RecordLogin returned a user. Ignored in ProofOnly, which never calls it.</param>
        public static WindowsSignInOutcome Outcome(
            WindowsChallengeMode mode, bool loopback, bool isMember, bool storeAccepted, bool postureOff, bool requiresAdmin)
        {
            if (mode == WindowsChallengeMode.Disabled) return WindowsSignInOutcome.WindowsDisabled;

            var minted = MintsProof(mode, loopback, isMember);
            if (mode == WindowsChallengeMode.ProofOnly)
                return minted ? WindowsSignInOutcome.ProofCookieOnly : WindowsSignInOutcome.NotLocalAdmin;

            if (storeAccepted) return WindowsSignInOutcome.Session;
            if (minted) return WindowsSignInOutcome.ProofCookieOnly;
            if (postureOff && requiresAdmin && loopback) return WindowsSignInOutcome.NotLocalAdmin;
            return WindowsSignInOutcome.AccessDenied;
        }
    }
}
