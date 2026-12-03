/* In the name of God, the Merciful, the Compassionate */

using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace SQLTriage.Data.Services
{
    // BM:LanTransportPolicy.Class — no plain-HTTP traffic from the network while HTTPS is Live (U8 4b, C7.3)
    /// <summary>
    /// INV-8n. <b>While HTTPS is LIVE</b> (a real TLS handshake against the BOUND listener succeeded after start,
    /// on both hosts: <see cref="WebListenerInfo.HttpsState"/>, written only by
    /// <see cref="SelfSignedTlsCertificate.MeasureHttps"/>) <b>AND <c>RequireHttpsFromOtherMachines</c> is on</b>
    /// (Adrian 2026-10-14: a setting, OFF by default on every install; read once at start by
    /// <see cref="ReadRequireHttpsFromOtherMachines"/>), <b>nothing from the network over plain HTTP reaches
    /// an endpoint, an authentication handler, the API key reader, a static file or <c>/_blazor</c>, except
    /// exactly <c>/_server/health</c></b>: GET/HEAD are answered 307 with <c>Cache-Control: no-store</c> to the
    /// https URL on the same Host; any other method gets 403 text and is never re-sent; <c>/api/*</c> gets 403
    /// <c>{"error":"https_required"}</c>. So no sign-in completes, no session or proof cookie is issued and no API
    /// key is read over LAN http while Live: this is installed by <see cref="InteractiveAppAdmission.UseSqlTriageFrontDoor"/>
    /// between the Host allow-list and admission, ahead of everything else, on BOTH hosts, and
    /// <see cref="SqlTriageAuth.UseSqlTriageAuth"/> refuses to build without it.
    ///
    /// <para><b>While NOT Live, or with the setting off</b> (Absent, or Unknown during the start-up probe; SC-04) LAN
    /// http passes (Adrian
    /// SB-13 b; OAuth too, SC-21) and the sign-in page says the connection is not encrypted; INV-8f still refuses
    /// passwords. Loopback and HTTPS always pass. <c>X-Forwarded-*</c> are ignored: there is no forwarded-headers
    /// middleware and reverse proxies are unsupported (B-17). The Host redirected to has already passed the Host
    /// allow-list, so this is never an open redirect.</para>
    ///
    /// <para><b>Residual (C4B-10, recorded, not fixed):</b> a connection set up over LAN http while the state was
    /// Unknown or Absent, including a <c>/_blazor</c> WebSocket, is not torn down when the state becomes Live;
    /// the policy decides per HTTP request. Client-visible (C4B-11): while Live, OAuth sign-in from another
    /// machine runs over HTTPS, so the provider registration needs the https callback URL.</para>
    ///
    /// <para>Guards: <c>LanTransportPolicyTests</c> (the table exhaustively, plus the pipeline rows),
    /// <c>ExceptionDisclosureCensusTests</c> (<see cref="RedirectTarget"/> is the one query reader, logging
    /// nothing), <c>LoopbackTrustCensusTests</c> (the loopback read is TRANSPORT).</para>
    /// </summary>
    public static class LanTransportPolicy
    {
        /// <summary>Key on <c>WebApplication.Properties</c>; <see cref="SqlTriageAuth.UseSqlTriageAuth"/> refuses
        /// to build without it.</summary>
        internal const string InstalledKey = "SQLTriage.LanTransportPolicy.Installed";

        internal const string HealthPath = "/_server/health";

        internal const string HttpsRequiredJson = "{\"error\":\"https_required\"}";

        /// <summary>The setting's key in <c>config\appsettings.json</c>, beside <c>ServiceBindAddress</c>.</summary>
        public const string RequireHttpsSettingKey = "RequireHttpsFromOtherMachines";

        /// <summary>
        /// THE ONE READER of <c>RequireHttpsFromOtherMachines</c> (Adrian 2026-10-14). True only for a value that parses
        /// as true; absent or unparsable is false (OFF, the default). Both hosts call it once at start and log
        /// <c>[HTTPS] Require HTTPS from other machines: On|Off.</c> Guard: <c>LanTransportPolicyTests</c>.
        /// </summary>
        public static bool ReadRequireHttpsFromOtherMachines(IConfiguration configuration)
            => bool.TryParse(configuration[RequireHttpsSettingKey], out var on) && on;

        public enum PathClass { Health, Api, Other }

        public enum Decision { Pass, Redirect, Refuse403Text, Refuse403Json }

        /// <summary>Exactly <c>/_server/health</c> (ordinal: any other spelling is not the health probe and is
        /// treated like any other path) → Health; <c>/api</c> by segment → Api; everything else → Other.</summary>
        internal static PathClass Classify(PathString path)
        {
            if (string.Equals(path.Value, HealthPath, StringComparison.Ordinal)) return PathClass.Health;
            if (path.StartsWithSegments("/api")) return PathClass.Api;
            return PathClass.Other;
        }

        /// <summary>
        /// RULE-6 SURFACE (brief table 3.6 as amended by Adrian's 2026-10-14 setting, first matching row wins).
        /// <paramref name="httpsLive"/> is <see cref="WebListenerInfo.IsHttpsLive"/>; Unknown and Absent are both not
        /// Live. Rows 5-7 fire only when <paramref name="httpsLive"/> AND <paramref name="requireHttps"/>. Guard:
        /// <c>LanTransportPolicyTests.Decide_matches_the_table</c> (every row of the table literal).
        /// </summary>
        internal static Decision Decide(bool loopback, bool isHttps, bool httpsLive, bool requireHttps, bool getOrHead, PathClass path)
        {
            if (loopback) return Decision.Pass;
            if (isHttps) return Decision.Pass;
            if (path == PathClass.Health) return Decision.Pass;
            if (!httpsLive || !requireHttps) return Decision.Pass;
            if (path == PathClass.Api) return Decision.Refuse403Json;
            return getOrHead ? Decision.Redirect : Decision.Refuse403Text;
        }

        /// <summary>
        /// The 307 target: <c>https://{Host.Host}:{port}{PathBase}{Path}{QueryString}</c>. <c>Host.Host</c> keeps
        /// IPv6 brackets. SYNCHRONOUS, logs nothing, and the ONLY query-string reader in this class (allow-listed in
        /// <c>ExceptionDisclosureCensusTests</c>).
        /// </summary>
        internal static string RedirectTarget(HttpRequest request, int httpsPort)
            => "https://" + request.Host.Host + ":" + httpsPort
               + request.PathBase.ToUriComponent() + request.Path.ToUriComponent() + request.QueryString.ToUriComponent();

        /// <summary>The 403 text's address: as <see cref="RedirectTarget"/> but WITHOUT the query (a POST's
        /// query is not echoed anywhere).</summary>
        private static string AddressWithoutQuery(HttpRequest request, int httpsPort)
            => "https://" + request.Host.Host + ":" + httpsPort
               + request.PathBase.ToUriComponent() + request.Path.ToUriComponent();

        /// <summary>
        /// Installs the policy. Called ONLY from <see cref="InteractiveAppAdmission.UseSqlTriageFrontDoor"/>,
        /// between <c>UseSqlTriageHostOrigin</c> and <c>UseSqlTriageAdmission</c>. Reads the host's
        /// <see cref="WebListenerInfo"/> once (null reads as not Live) and decides per request.
        /// </summary>
        public static WebApplication UseSqlTriageLanTransport(this WebApplication app)
        {
            ((IApplicationBuilder)app).Properties[InstalledKey] = true;
            var info = app.Services.GetService<WebListenerInfo>();
            // Captured ONCE at install (the host read it at start); a change needs a restart.
            var requireHttps = info?.RequireHttpsFromOtherMachines == true;

            app.Use(async (ctx, next) =>
            {
                // TRANSPORT (LoopbackTrustCensusTests): read once, never a trust input.
                var loopback = AppUserState.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
                var port = info?.HttpsPort;
                var live = info is not null && WebListenerInfo.IsLive(info.HttpsState, port);
                var method = ctx.Request.Method;
                var getOrHead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

                switch (Decide(loopback, ctx.Request.IsHttps, live, requireHttps, getOrHead, Classify(ctx.Request.Path)))
                {
                    case Decision.Pass:
                        await next();
                        return;
                    case Decision.Redirect:
                        ctx.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                        ctx.Response.Headers.CacheControl = "no-store";
                        ctx.Response.Headers.Location = RedirectTarget(ctx.Request, port!.Value);
                        return;
                    case Decision.Refuse403Json:
                        Report(ctx);
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        ctx.Response.Headers.CacheControl = "no-store";
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync(HttpsRequiredJson);
                        return;
                    default:
                        Report(ctx);
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        ctx.Response.Headers.CacheControl = "no-store";
                        ctx.Response.Headers.XContentTypeOptions = "nosniff";
                        ctx.Response.ContentType = "text/plain; charset=utf-8";
                        await ctx.Response.WriteAsync("Send this over HTTPS: " + AddressWithoutQuery(ctx.Request, port!.Value));
                        return;
                }
            });

            return app;
        }

        /// <summary>Logs a refusal: method, path and remote address ONLY (never the query or a header; SA-09).</summary>
        private static void Report(HttpContext ctx)
            => Log.Debug("[LanTransport] Refused {Method} {Path} from {Remote} over plain HTTP: HTTPS is live and required",
                ctx.Request.Method, ctx.Request.Path.Value, ctx.Connection.RemoteIpAddress?.ToString());
    }
}
