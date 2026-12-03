/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I4 (lane bundle-u8-lan-sign-in): "Require HTTPS from other machines" ON while HTTPS is not Live is said at start-up
    /// (HttpsRequirementNotice.LogAtStartIfNeeded) and on every routed page to a caller who may open Settings (MainLayout),
    /// in approved text 5. The service-host call site is proved live by the gate's L4; the desktop server mode call site is
    /// UNTESTED live.
    /// </summary>
    public sealed class HttpsRequirementNoticeTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_https_notice_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        /// <summary>Approved text 5, copied from the decision file.</summary>
        private const string ApprovedText5 =
            "Require HTTPS from other machines is on, but HTTPS is not working on this server, so other machines can still connect over plain HTTP. Check the server's certificate, then restart SQLTriage.";

        [Fact]
        public void Text_is_approved_text_5() => Assert.Equal(ApprovedText5, HttpsRequirementNotice.Text);

        public static IEnumerable<object?[]> WarnRows()
        {
            // setting, state, port, expected
            foreach (var state in Enum.GetValues<HttpsListenerState>())
            foreach (var port in new int?[] { null, 5156 })
                yield return new object?[] { false, state, port, false };              // off: never
            yield return new object?[] { true, HttpsListenerState.Live, 5156, false }; // on, Live with a port
            yield return new object?[] { true, HttpsListenerState.Live, null, true };  // row 3: Live without a port is not Live
            yield return new object?[] { true, HttpsListenerState.Absent, null, true };
            yield return new object?[] { true, HttpsListenerState.Absent, 5156, true };
            yield return new object?[] { true, HttpsListenerState.Unknown, 5156, true };   // start-up: the log is written only after measurement
        }

        [Theory]
        [MemberData(nameof(WarnRows))]
        public void ShouldWarn_matches_the_table(bool setting, HttpsListenerState state, int? port, bool expected)
            => Assert.Equal(expected, HttpsRequirementNotice.ShouldWarn(setting, state, port));

        private sealed class Sink : Serilog.Core.ILogEventSink
        {
            private readonly List<Serilog.Events.LogEvent> _events = new();
            public void Emit(Serilog.Events.LogEvent logEvent) { lock (_events) _events.Add(logEvent); }
            public List<Serilog.Events.LogEvent> Snapshot() { lock (_events) return _events.ToList(); }
        }

        /// <summary>Each ShouldWarn row through the shipped start-up call: one Warning ending in text 5, or none.</summary>
        [Theory]
        [MemberData(nameof(WarnRows))]
        public void LogAtStartIfNeeded_writes_one_warning_exactly_when_ShouldWarn(bool setting, HttpsListenerState state, int? port, bool expected)
        {
            var info = new WebListenerInfo { HttpPort = 5155, HttpsPort = port, RequireHttpsFromOtherMachines = setting };
            info.HttpsState = state;

            var sink = new Sink();
            var previous = Serilog.Log.Logger;
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                HttpsRequirementNotice.LogAtStartIfNeeded(info);
            }
            finally
            {
                Serilog.Log.Logger = previous;
            }

            var lines = sink.Snapshot().Where(e => e.RenderMessage().Contains(ApprovedText5, StringComparison.Ordinal)).ToList();
            Assert.Equal(expected ? 1 : 0, lines.Count);
            if (expected) Assert.Equal(Serilog.Events.LogEventLevel.Warning, lines[0].Level);
        }

        // ── The banner, rendered ──────────────────────────────────────────────────

        private const string BannerMarker = "page-notice-bar--https-required";

        /// <summary>A caller who may open Settings: the proved administrator on the server, posture Off (the hatch).</summary>
        private static ClaimsPrincipal ProvedAdministrator(RbacService rbac)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity());
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "true") }));
            principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-6-6-6-500", rbac)));
            return principal;
        }

        private static ClaimsPrincipal AnonymousLan()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity());
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "false") }));
            return principal;
        }

        private async Task<string> RenderAsync(HostEnvironmentInfo host, WebListenerInfo? listener, bool authorised)
        {
            var dir = NewDir();
            var rbac = new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
            var navigation = new MainLayoutRenderHarness.RecordingNavigationManager("/about");
            await using var provider = MainLayoutRenderHarness.Build(dir, rbac, host,
                authorised ? ProvedAdministrator(rbac) : AnonymousLan(), navigation, listener);
            using var scope = provider.CreateScope();
            return await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider);
        }

        private static WebListenerInfo Listener(bool setting, HttpsListenerState state, int? port)
        {
            var info = new WebListenerInfo { HttpPort = 5155, HttpsPort = port, RequireHttpsFromOtherMachines = setting };
            info.HttpsState = state;
            return info;
        }

        public static IEnumerable<object[]> BannerRows()
        {
            // shape, setting, state, port, authorised, expected banner
            yield return new object[] { "on, Unknown (probe running)", true, HttpsListenerState.Unknown, 5156, true, false };
            yield return new object[] { "on, Absent", true, HttpsListenerState.Absent, 5156, true, true };
            yield return new object[] { "on, Live with a port", true, HttpsListenerState.Live, 5156, true, false };
            yield return new object[] { "on, Live without a port", true, HttpsListenerState.Live, 0, true, true };
            yield return new object[] { "off, Absent", false, HttpsListenerState.Absent, 5156, true, false };
            yield return new object[] { "on, Absent, a caller who may not open Settings", true, HttpsListenerState.Absent, 5156, false, false };
        }

        [Theory]
        [MemberData(nameof(BannerRows))]
        public async Task The_banner_matches_the_table(string shape, bool setting, HttpsListenerState state, int port, bool authorised, bool expected)
        {
            var html = await RenderAsync(HostEnvironmentInfo.HeadlessService, Listener(setting, state, port == 0 ? null : port), authorised);

            Assert.True(expected == html.Contains(BannerMarker, StringComparison.Ordinal), shape + ": banner " + (expected ? "missing" : "shown"));
            if (expected)
                Assert.Contains(ApprovedText5, MainLayoutRenderHarness.VisibleText(html), StringComparison.Ordinal);
        }

        /// <summary>No WebListenerInfo in the container (the desktop window has none): no notice.</summary>
        [Fact]
        public async Task No_WebListenerInfo_shows_no_banner()
        {
            Assert.DoesNotContain(BannerMarker, await RenderAsync(HostEnvironmentInfo.HeadlessService, listener: null, authorised: true), StringComparison.Ordinal);
            Assert.DoesNotContain(BannerMarker, await RenderAsync(HostEnvironmentInfo.Desktop, listener: null, authorised: true), StringComparison.Ordinal);
        }
    }
}
