/* In the name of God, the Merciful, the Compassionate */

// ── INV-8e, the one exception-to-response path of both web hosts (lane service-first-u8, C6.1) ────
//
// WebHostErrorHandling answers an unhandled exception with 500 and a reference, never the exception's
// text. These rows drive the SHIPPED HandleAsync: a plain throw, a throw after the response has
// started (B-24: log and abort, write nothing), and a real Kestrel host in the Development
// environment, where ASP.NET Core adds its own developer exception page in front of everything
// (ruling R10: the environment is NOT forced to Production; the handler catches first instead).

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class WebHostErrorHandlingTests
    {
        private const string Canary = "SECRET-CANARY-u8-c61";

        /// <summary>Captures what the handler logged, so "logged server-side" is asserted, not assumed.</summary>
        private sealed class CapturingLogger : ILogger
        {
            public readonly List<(LogLevel Level, Exception? Ex, string Message)> Entries = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, exception, formatter(state, exception)));
        }

        private static DefaultHttpContext NewContext(out MemoryStream body)
        {
            var ctx = new DefaultHttpContext();
            body = new MemoryStream();
            ctx.Response.Body = body;
            ctx.TraceIdentifier = "TRACE-u8-0001";
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/somewhere";
            ctx.Request.QueryString = new QueryString("?secret=" + Canary + "-query");
            return ctx;
        }

        [Fact]
        public async Task A_thrown_exception_returns_no_exception_text()
        {
            var ctx = NewContext(out var body);
            var log = new CapturingLogger();

            await WebHostErrorHandling.HandleAsync(ctx, () => throw new InvalidOperationException(Canary), log);

            var text = Encoding.UTF8.GetString(body.ToArray());
            Assert.Equal(500, ctx.Response.StatusCode);
            Assert.Equal("text/plain; charset=utf-8", ctx.Response.ContentType);
            Assert.Equal("An error occurred. Reference: TRACE-u8-0001", text);
            Assert.DoesNotContain(Canary, text, StringComparison.Ordinal);
            Assert.DoesNotContain("at SQLTriage", text, StringComparison.Ordinal);

            // The exception is not lost: the server log carries it, with the reference and no query string.
            var entry = Assert.Single(log.Entries);
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.IsType<InvalidOperationException>(entry.Ex);
            Assert.Contains("TRACE-u8-0001", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary + "-query", entry.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task No_exception_passes_through_untouched()
        {
            var ctx = NewContext(out var body);
            var log = new CapturingLogger();

            await WebHostErrorHandling.HandleAsync(ctx, async () =>
            {
                ctx.Response.StatusCode = 201;
                await ctx.Response.WriteAsync("fine");
            }, log);

            Assert.Equal(201, ctx.Response.StatusCode);
            Assert.Equal("fine", Encoding.UTF8.GetString(body.ToArray()));
            Assert.Empty(log.Entries);
        }

        /// <summary>A response feature whose HasStarted the test controls, and a lifetime feature that records Abort.</summary>
        private sealed class StartableResponseFeature : HttpResponseFeature
        {
            public bool Started;
            public override bool HasStarted => Started;
        }

        private sealed class RecordingLifetime : IHttpRequestLifetimeFeature
        {
            public bool Aborted;
            public CancellationToken RequestAborted { get; set; }
            public void Abort() => Aborted = true;
        }

        /// <summary>
        /// B-24: next writes 10 bytes, the response has started, then it throws. The handler logs,
        /// aborts the connection and writes NOTHING more: the body is the 10 bytes, no canary, no
        /// reference sentence appended to a body the caller is reading as something else.
        /// </summary>
        [Fact]
        public async Task A_throw_after_the_response_started_aborts_and_writes_nothing()
        {
            var ctx = new DefaultHttpContext();
            var response = new StartableResponseFeature();
            var lifetime = new RecordingLifetime();
            ctx.Features.Set<IHttpResponseFeature>(response);
            ctx.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            var body = new MemoryStream();
            ctx.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
            ctx.TraceIdentifier = "TRACE-u8-0002";
            var log = new CapturingLogger();

            await WebHostErrorHandling.HandleAsync(ctx, async () =>
            {
                ctx.Response.StatusCode = 200;
                await ctx.Response.Body.WriteAsync(Encoding.ASCII.GetBytes("0123456789"));
                response.Started = true;
                throw new InvalidOperationException(Canary);
            }, log);

            Assert.True(lifetime.Aborted, "the connection was not aborted after a mid-response exception");
            Assert.Equal("0123456789", Encoding.ASCII.GetString(body.ToArray()));
            Assert.Equal(200, ctx.Response.StatusCode);
            Assert.NotEmpty(log.Entries);
        }

        /// <summary>
        /// R10, over a real socket: with the environment set to Development, ASP.NET Core puts its
        /// developer exception page first by itself. The SQLTriage handler, installed first by the
        /// app, still answers, so the stack trace never reaches the caller. Loopback only, port 0.
        /// </summary>
        [Fact]
        public async Task In_the_Development_environment_the_handler_still_answers_first()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));

            await using var app = builder.Build();
            app.UseSqlTriageErrorHandling(NullLogger.Instance);
            app.MapGet("/boom", new Func<string>(() => throw new InvalidOperationException(Canary)));
            await app.StartAsync();

            try
            {
                var address = Assert.Single(app.Urls);
                var port = new Uri(address).Port;
                Assert.NotEqual(5155, port);
                Assert.NotEqual(5156, port);

                using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
                using var request = new HttpRequestMessage(HttpMethod.Get, "/boom");
                request.Headers.TryAddWithoutValidation("Accept", "text/html");
                using var reply = await client.SendAsync(request);
                var text = await reply.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.InternalServerError, reply.StatusCode);
                Assert.StartsWith("An error occurred. Reference: ", text, StringComparison.Ordinal);
                Assert.DoesNotContain(Canary, text, StringComparison.Ordinal);
                Assert.DoesNotContain("at SQLTriage", text, StringComparison.Ordinal);
            }
            finally
            {
                await app.StopAsync();
            }
        }
    }
}
