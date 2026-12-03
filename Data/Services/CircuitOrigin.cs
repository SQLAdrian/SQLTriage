/* In the name of God, the Merciful, the Compassionate */

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace SQLTriage.Data.Services
{
    // BM:CircuitOrigin.Class — a Blazor circuit is never opened from another origin (U8 4b, B6, B-25)
    /// <summary>
    /// INV-8i extended to the Blazor circuit (B-25, SB-28; SC-10 scope): a request under <c>/_blazor</c> (the
    /// negotiate POST and the WebSocket upgrade alike) carrying browser context from ANOTHER origin is answered
    /// 403 <c>Cross-origin connection refused.</c> before admission, by the EXISTING predicate
    /// <see cref="ApiEndpoints.IsLocalOrSameOriginRequest"/> (no new predicate: a <c>Sec-Fetch-Site</c> other than
    /// same-origin/none is refused, else <c>Origin</c> must equal scheme, host and port, else <c>Referer</c>, else no
    /// browser context passes). Installed only by <see cref="InteractiveAppAdmission.UseSqlTriageFrontDoor"/>, right
    /// after the LAN transport policy. The desktop window does not use <c>/_blazor</c> over Kestrel (BlazorWebView),
    /// so it is unaffected. Guard: <c>CircuitOriginTests</c>; the predicate's own table is <c>LoopbackCsrfTests</c>.
    /// </summary>
    public static class CircuitOrigin
    {
        internal const string RefusalBody = "Cross-origin connection refused.";

        public static WebApplication UseSqlTriageCircuitOrigin(this WebApplication app)
        {
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Path.StartsWithSegments("/_blazor") && !ApiEndpoints.IsLocalOrSameOriginRequest(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync(RefusalBody);
                    return;
                }
                await next();
            });
            return app;
        }
    }
}
