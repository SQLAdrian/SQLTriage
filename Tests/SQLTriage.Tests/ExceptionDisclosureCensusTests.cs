/* In the name of God, the Merciful, the Compassionate */

// ── INV-8e census (lane service-first-u8, C6) ──────────────────────────────────────────────────────
//
// INV-8e (narrowed, ruling R8): no response body carries the text or stack trace of an UNHANDLED
// exception, except the desktop window. No request log line carries a query string.
//
// STRUCTURE, not characters: every row below decodes the PRODUCT assembly's IL with the shared
// decoder (I1ConfigStoreAnalyzer.Decode/Resolve) and matches RESOLVED call targets, so formatting,
// line wraps and comments cannot hide a site. Compiler-generated closures and state machines are
// declared types of their own and are walked like any other type.
//
// Pins no number: every assertion is a presence, an emptiness or an order (its [PinsNoProductNumber] mark says so, read by
// ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Lane service-first-u8 (C6, INV-8e): IL reads that assert presences, emptinesses and an order only.
    [PinsNoProductNumber("pins no number: asserts that no product method calls UseDeveloperExceptionPage (an emptiness), that no "
        + "method outside an allow-list reads the query string or logs it (an emptiness), that each host calls "
        + "UseSqlTriageErrorHandling before UseSqlTriageFrontDoor (an order) and sets DetailedErrors to a literal "
        + "false (a presence). Nothing frozen, nothing to invalidate.")]
    public sealed class ExceptionDisclosureCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ExceptionDisclosureCensusTests(ITestOutputHelper output) => _out = output;

        private static Assembly Product => typeof(WebHostErrorHandling).Assembly;

        /// <summary>
        /// Methods allowed to read a request's query string (whole, or one value through
        /// <c>HttpRequest.Query</c>), each with its reason. Stage 4b (C7.3) adds LanTransportPolicy, which copies the
        /// query into the HTTPS redirect target and never logs it (critic A-02). An allow-listed reader
        /// that also calls a logging method is still an offender (gate 1 G1-08).
        /// </summary>
        private static readonly Dictionary<string, string> QueryStringReaders = new(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.Services.SqlTriageAuth::RenderLoginPage"] =
                "reads ?error= and ?signedout= and renders fixed text for each, HTML-encoded; logs nothing",
            ["SQLTriage.Data.Services.ApiEndpoints::ValidateRequiredQuery"] =
                "tests required parameters for presence; names the missing parameter, never its value; logs nothing",
            ["SQLTriage.Data.Services.LanTransportPolicy::RedirectTarget"] =
                "copies the query into the HTTPS redirect Location; logs nothing (U8 C7.3)",
        };

        /// <summary>Calls that hand back the query string, whole or inside a URL.</summary>
        private static bool ReadsQueryString(MethodBase called)
        {
            var t = called.DeclaringType;
            if (t == null) return false;
            if (called.Name is "get_QueryString" or "get_Query" && typeof(HttpRequest).IsAssignableFrom(t)) return true;
            // Microsoft.AspNetCore.Http.Extensions.UriHelper: each of these embeds the query string.
            return t.FullName == "Microsoft.AspNetCore.Http.Extensions.UriHelper"
                   && called.Name is "GetDisplayUrl" or "GetEncodedUrl" or "GetEncodedPathAndQuery";
        }

        /// <summary>A call into a logging API: Microsoft.Extensions.Logging, Serilog, or the console.</summary>
        private static bool IsLoggingCall(MethodBase called)
        {
            var ns = called.DeclaringType?.Namespace ?? "";
            return ns.StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal)
                   || ns.StartsWith("Serilog", StringComparison.Ordinal)
                   || called.DeclaringType == typeof(Console);
        }

        private static string Key(MethodBase m) => (m.DeclaringType?.FullName ?? "?") + "::" + m.Name;

        /// <summary>The resolved call targets of one method body, in IL order, with offsets and the instruction before each.</summary>
        private static IEnumerable<(int Offset, MethodBase Called, OpCode Previous)> CallsOf(MethodBase m)
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) yield break;
            var previous = OpCodes.Nop;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
            {
                if (x.Op == OpCodes.Call || x.Op == OpCodes.Callvirt || x.Op == OpCodes.Newobj)
                {
                    var called = I1ConfigStoreAnalyzer.Resolve(m.Module, x.Token, m);
                    if (called != null) yield return (x.Offset, called, previous);
                }
                previous = x.Op;
            }
        }

        private static IEnumerable<MethodBase> AllMethods(Assembly asm)
            => I1ConfigStoreAnalyzer.TypesOf(asm).Where(t => t != null).SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods);

        private static IEnumerable<MethodBase> MethodsOfHost(Type host)
            => I1ConfigStoreAnalyzer.TypesOf(host.Assembly)
                .Where(t => t != null && SessionSafetyAnalyzer.Root(t) == host)
                .SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods);

        // ── 1. No developer exception page, anywhere ─────────────────────────────────────────────────

        [Fact]
        public void No_reference_to_UseDeveloperExceptionPage()
        {
            var offenders = new List<string>();
            var errorHandlerSites = new List<string>();
            foreach (var m in AllMethods(Product))
                foreach (var (offset, called, _) in CallsOf(m))
                {
                    if (called.Name == "UseDeveloperExceptionPage") offenders.Add($"{Key(m)} +0x{offset:X4}");
                    if (called.Name == nameof(WebHostErrorHandling.UseSqlTriageErrorHandling)) errorHandlerSites.Add(Key(m));
                }

            foreach (var s in errorHandlerSites) _out.WriteLine("error handler installed in: " + s);

            // Liveness: the walk sees host pipeline calls at all, or an empty offender list means nothing.
            Assert.True(errorHandlerSites.Count > 0,
                "the IL walk found no call to UseSqlTriageErrorHandling anywhere, so it cannot see host pipeline code");
            Assert.True(offenders.Count == 0,
                "UseDeveloperExceptionPage sends an unhandled exception's message and stack trace to every caller (INV-8e). "
                + "Use WebHostErrorHandling instead. Sites:\n  " + string.Join("\n  ", offenders));
        }

        // ── 2. No query string reaches a log call ─────────────────────────────────────────────────────

        /// <summary>Specimens, so the matcher is proved on a known reader rather than only on an empty product.</summary>
        internal static class QueryStringSpecimens
        {
            internal static void LogsTheQuery(HttpContext c, ILogger log)
                => log.LogInformation("request {Query}", c.Request.QueryString);

            internal static string ReadsTheQueryOnly(HttpContext c) => c.Request.QueryString.Value ?? "";

            internal static void LogsOneQueryValue(HttpContext c, ILogger log)
                => log.LogInformation("error {Error}", c.Request.Query["error"].ToString());
        }

        private static (bool Reads, bool Logs) Classify(MethodBase m)
        {
            bool reads = false, logs = false;
            foreach (var (_, called, _) in CallsOf(m))
            {
                reads |= ReadsQueryString(called);
                logs |= IsLoggingCall(called);
            }
            return (reads, logs);
        }

        [Fact]
        public void No_method_logs_HttpRequest_QueryString()
        {
            var logsTheQuery = Classify(typeof(QueryStringSpecimens).GetMethod(nameof(QueryStringSpecimens.LogsTheQuery), BindingFlags.NonPublic | BindingFlags.Static)!);
            var readsOnly = Classify(typeof(QueryStringSpecimens).GetMethod(nameof(QueryStringSpecimens.ReadsTheQueryOnly), BindingFlags.NonPublic | BindingFlags.Static)!);
            Assert.True(logsTheQuery.Reads && logsTheQuery.Logs, "the matcher does not recognise a method that logs the query string");
            Assert.True(readsOnly.Reads && !readsOnly.Logs, "the matcher misclassifies a method that only reads the query string");
            var logsOneValue = Classify(typeof(QueryStringSpecimens).GetMethod(nameof(QueryStringSpecimens.LogsOneQueryValue), BindingFlags.NonPublic | BindingFlags.Static)!);
            Assert.True(logsOneValue.Reads && logsOneValue.Logs, "the matcher does not see a value read through HttpRequest.Query (G1-08)");

            var offenders = new List<string>();
            var allowedSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in AllMethods(Product))
            {
                var (reads, logs) = Classify(m);
                if (!reads) continue;
                var key = Key(m);
                if (!QueryStringReaders.ContainsKey(key))
                    offenders.Add(key + " reads the query string and is not on the allow-list");
                else
                {
                    allowedSeen.Add(key);
                    if (logs) offenders.Add(key + " is allow-listed to read the query string but also calls a logging method");
                }
            }

            Assert.True(offenders.Count == 0,
                "INV-8e: no request log line carries a query string, and only allow-listed methods read it. Offenders:\n  "
                + string.Join("\n  ", offenders));
            var stale = QueryStringReaders.Keys.Where(k => !allowedSeen.Contains(k)).ToList();
            Assert.True(stale.Count == 0, "allow-list entries that no longer read the query string: " + string.Join(", ", stale));
        }

        // ── 3. Both hosts install the handler first, and state DetailedErrors = false ─────────────────

        public static TheoryData<string> Hosts => new()
        {
            typeof(ServerModeService).FullName!,
            typeof(WindowsServiceHost).FullName!,
        };

        [Theory]
        [MemberData(nameof(Hosts))]
        public void Both_hosts_install_the_error_handler_first(string hostTypeName)
        {
            var host = Product.GetType(hostTypeName, throwOnError: true)!;
            var buildMethods = new List<string>();

            foreach (var m in MethodsOfHost(host))
            {
                var calls = CallsOf(m).ToList();
                var frontDoor = calls.FirstOrDefault(c => c.Called.Name == "UseSqlTriageFrontDoor");
                if (frontDoor.Called == null) continue;
                buildMethods.Add(Key(m));

                var handler = calls.FirstOrDefault(c => c.Called.Name == nameof(WebHostErrorHandling.UseSqlTriageErrorHandling));
                Assert.True(handler.Called != null,
                    $"{Key(m)} installs the front door and never calls UseSqlTriageErrorHandling (INV-8e)");
                Assert.True(handler.Offset < frontDoor.Offset,
                    $"{Key(m)} calls UseSqlTriageErrorHandling at +0x{handler.Offset:X4}, AFTER the front door at "
                    + $"+0x{frontDoor.Offset:X4}. It must be first, so it catches what everything after it throws.");
            }

            Assert.True(buildMethods.Count > 0, $"no method of {hostTypeName} calls UseSqlTriageFrontDoor; the census cannot see the host's build");
            _out.WriteLine(hostTypeName + " build method(s): " + string.Join(", ", buildMethods));
        }

        [Theory]
        [MemberData(nameof(Hosts))]
        public void Both_hosts_state_DetailedErrors_false(string hostTypeName)
        {
            var host = Product.GetType(hostTypeName, throwOnError: true)!;
            var setsFalse = new List<string>();
            var setsOther = new List<string>();

            foreach (var m in MethodsOfHost(host))
                foreach (var (offset, called, previous) in CallsOf(m))
                {
                    if (called.Name != "set_DetailedErrors"
                        || called.DeclaringType?.FullName != "Microsoft.AspNetCore.Components.Server.CircuitOptions") continue;
                    (previous == OpCodes.Ldc_I4_0 ? setsFalse : setsOther).Add($"{Key(m)} +0x{offset:X4}");
                }

            Assert.True(setsFalse.Count > 0,
                $"{hostTypeName} never sets CircuitOptions.DetailedErrors = false. State it explicitly (INV-8e, ruling R10).");
            Assert.True(setsOther.Count == 0,
                $"{hostTypeName} sets CircuitOptions.DetailedErrors to something other than a literal false: " + string.Join(", ", setsOther));
        }

        // ── 4. The unhandled-exception handlers: a SET of two ─────────────────────────────────────────
        //
        // Two handlers turn an unhandled exception into a response: WebHostErrorHandling.HandleAsync (both
        // hosts, through UseSqlTriageErrorHandling; WebHostErrorHandlingTests) and ApiEndpoints.ExceptionHandler
        // (desktop server mode's API pipeline, ServerModeService). Each must keep the exception text out of the
        // response AND write the reference to a log someone can read. Desktop server mode is a WinExe with no
        // console, so the API handler logs through Serilog (gate 2 G2-02).

        [Fact]
        public async Task Api_error_envelope_has_no_detail()
        {
            const string canary = "SECRET-CANARY-u8-c64";
            var ctx = new DefaultHttpContext();
            var body = new MemoryStream();
            ctx.Response.Body = body;
            ctx.TraceIdentifier = "TRACE-u8-api";
            ctx.Request.Path = "/api/v1/status";

            await ApiEndpoints.ExceptionHandler(ctx, () => throw new InvalidOperationException(canary));

            var text = Encoding.UTF8.GetString(body.ToArray());
            Assert.True(ctx.Response.StatusCode == 500, "status was " + ctx.Response.StatusCode);
            Assert.DoesNotContain(canary, text, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(text);
            Assert.False(doc.RootElement.TryGetProperty("detail", out _), "the envelope still carries a detail field: " + text);
            Assert.True(doc.RootElement.TryGetProperty("correlationId", out var id) && id.GetString() == "TRACE-u8-api",
                "the envelope lost its correlation id: " + text);
        }

        private sealed class CapturingSink : Serilog.Core.ILogEventSink
        {
            private readonly List<Serilog.Events.LogEvent> _events = new();
            public void Emit(Serilog.Events.LogEvent logEvent) { lock (_events) _events.Add(logEvent); }
            public List<Serilog.Events.LogEvent> Snapshot() { lock (_events) return _events.ToList(); }
        }

        [Fact]
        public async Task Api_handler_logs_the_reference_through_Serilog()
        {
            const string reference = "TRACE-u8-api-log-7f3c";
            var ctx = new DefaultHttpContext();
            ctx.Response.Body = new MemoryStream();
            ctx.TraceIdentifier = reference;
            ctx.Request.Path = "/api/v1/status";
            var thrown = new InvalidOperationException("boom-u8-f2");

            var sink = new CapturingSink();
            var previous = Serilog.Log.Logger;
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                await ApiEndpoints.ExceptionHandler(ctx, () => throw thrown);
            }
            finally
            {
                Serilog.Log.Logger = previous;
            }

            // Filtered by the reference: other tests may swap the static logger in parallel.
            var mine = sink.Snapshot().Where(e => e.RenderMessage().Contains(reference, StringComparison.Ordinal)).ToList();
            Assert.True(mine.Count == 1, "the API handler wrote no Serilog event carrying the reference " + reference);
            Assert.Equal(Serilog.Events.LogEventLevel.Error, mine[0].Level);
            Assert.Same(thrown, mine[0].Exception);
        }
    }
}
