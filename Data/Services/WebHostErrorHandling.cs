/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// INV-8e. The one exception-to-response path for BOTH web hosts (desktop server mode in
    /// <see cref="ServerModeService"/> and the Windows service / <c>--server</c> host in
    /// <see cref="WindowsServiceHost"/>). An unhandled exception answers 500 with a reference and NO
    /// exception text; the full exception is logged on the server.
    ///
    /// <para><b>Why.</b> Server mode called <c>UseDeveloperExceptionPage()</c> unconditionally, so any
    /// unhandled exception sent its message and full stack trace to whoever asked, LAN included. The
    /// service host had no handler at all. Each host now installs this FIRST, so it also sits inside
    /// the developer page ASP.NET Core adds by itself when the environment is Development, and answers
    /// before that page can.</para>
    ///
    /// <para>Guards: <c>WebHostErrorHandlingTests</c> (the response body, the started-response case,
    /// the Development environment) and <c>ExceptionDisclosureCensusTests</c> (IL: no
    /// <c>UseDeveloperExceptionPage</c> call anywhere, and both hosts install this before the front door).</para>
    /// </summary>
    public static class WebHostErrorHandling
    {
        /// <summary>The body text, before the reference. Plain words, no exception detail.</summary>
        internal const string BodyPrefix = "An error occurred. Reference: ";

        internal const string ContentType = "text/plain; charset=utf-8";

        /// <summary>
        /// Runs <paramref name="next"/>; on an unhandled exception logs it with the request's
        /// reference and answers 500 with that reference only. When the response has already
        /// started, nothing more can be written honestly, so it logs and aborts the connection.
        /// </summary>
        public static async Task HandleAsync(HttpContext ctx, Func<Task> next, ILogger log)
        {
            try
            {
                await next();
            }
            catch (Exception ex)
            {
                var reference = ctx.TraceIdentifier;

                // The path only: a query string can carry a value the caller typed (INV-8e).
                log.LogError(ex, "Unhandled exception in a web request, reference {Reference}: {Method} {Path}",
                    reference, ctx.Request.Method, ctx.Request.Path);

                if (ctx.Response.HasStarted)
                {
                    // Headers and part of the body are already on the wire. Writing more would append
                    // to a body the caller is reading as something else. End the connection instead.
                    ctx.Abort();
                    return;
                }

                ctx.Response.Clear();
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = ContentType;
                await ctx.Response.WriteAsync(BodyPrefix + reference);
            }
        }

        /// <summary>Installs <see cref="HandleAsync"/> as middleware. Call it before anything else in the pipeline.</summary>
        public static WebApplication UseSqlTriageErrorHandling(this WebApplication app, ILogger log)
        {
            app.Use((c, n) => HandleAsync(c, n, log));
            return app;
        }
    }
}
