/* In the name of God, the Merciful, the Compassionate */

// ── The saved HTTPS certificate (lane service-first-u8-stage4b, B2) ──────────────────────────────────────
//
// HttpsCertificateStore.Decide is table 3.11 (first failing check wins, no "reuse anyway" branch). The round
// trips run against a per-test temp folder that the test deletes: never C:\SQLTriage-Service, never a real
// install's config\. The DACL row reads the file's security descriptor back: protected (no inheritance),
// exactly SYSTEM, Administrators and the process user, each Full Control.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Serilog.Events;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class HttpsCertificateStoreTests : IDisposable
    {
        private const string Prefix = "SQLTriage StoreTest";
        private readonly string _dir;

        public HttpsCertificateStoreTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "_sqlt_u8_certstore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ── Table 3.11 ──────────────────────────────────────────────────────────────────────────────────

        private const string Host = "SQLBOX";
        private static readonly DateTimeOffset Now = new(2026, 10, 14, 0, 0, 0, TimeSpan.Zero);
        private static readonly IPAddress Lan = IPAddress.Parse("192.168.10.32");
        private static readonly IPAddress LinkLocal = IPAddress.Parse("fe80::1%7");

        private static HttpsCertificateStore.CertificateFacts Good() => new(
            Present: true, Readable: true, Subject: HttpsCertificateStore.ExpectedSubject(Prefix, Host),
            SanDnsNames: new[] { Host, "localhost" },
            SanAddresses: new[] { IPAddress.Loopback, IPAddress.IPv6Loopback, Lan, IPAddress.Parse("fe80::1") },
            NotBefore: Now.AddDays(-10), NotAfter: Now.AddDays(300), RsaKeyBits: 2048);

        private static string Decide(HttpsCertificateStore.CertificateFacts facts, IReadOnlyList<IPAddress>? dns = null, bool selfTest = true, bool dnsFailed = false)
            => HttpsCertificateStore.Decide(facts, Prefix, Host, dnsFailed ? null : dns ?? new[] { Lan, LinkLocal }, Now, () => selfTest).Reason;

        [Fact]
        public void Decide_matches_the_table()
        {
            Assert.Equal("missing", Decide(HttpsCertificateStore.CertificateFacts.Missing));
            Assert.Equal("unreadable", Decide(HttpsCertificateStore.CertificateFacts.Unreadable));
            Assert.Equal("subject", Decide(Good() with { Subject = "CN=SQLTriage Service (SQLBOX)" }));
            Assert.Equal("subject", Decide(Good() with { Subject = "CN=SQLTriage StoreTest (OTHERBOX)" }));
            Assert.Equal("name", Decide(Good() with { SanDnsNames = new[] { "localhost" } }));
            Assert.Equal("address", Decide(Good(), dns: new[] { Lan, IPAddress.Parse("10.0.0.9") }));
            Assert.Equal("not yet valid", Decide(Good() with { NotBefore = Now.AddMinutes(1) }));
            Assert.Equal("renewal", Decide(Good() with { NotAfter = Now.AddDays(29) }));
            Assert.Equal("renewal", Decide(Good() with { NotAfter = Now.AddDays(-1) }));
            Assert.Equal("key", Decide(Good() with { RsaKeyBits = 1024 }));
            Assert.Equal("handshake", Decide(Good(), selfTest: false));
            Assert.Equal("reuse", Decide(Good()));

            // A DNS lookup FAILURE skips the address check rather than regenerating every start.
            Assert.Equal("reuse", Decide(Good(), dnsFailed: true));
            // IPv6 scope ids are ignored (fe80::1%7 from DNS equals fe80::1 in the SAN).
            Assert.Equal("reuse", Decide(Good(), dns: new[] { LinkLocal }));
            // Host name compare ignores case.
            Assert.Equal("reuse", Decide(Good() with { SanDnsNames = new[] { "sqlbox" } }));
            // Exactly 30 days left is still inside the reuse side of the window.
            Assert.Equal("reuse", Decide(Good() with { NotAfter = Now.AddDays(30) }));
        }

        [Fact]
        public void First_failing_check_wins_and_the_self_test_runs_last()
        {
            var ran = false;
            var everythingWrong = HttpsCertificateStore.CertificateFacts.Unreadable;
            var reason = HttpsCertificateStore.Decide(everythingWrong, Prefix, Host, null, Now, () => { ran = true; return true; }).Reason;
            Assert.Equal("unreadable", reason);
            Assert.False(ran, "the handshake self-test must not run when an earlier row already decided");

            var wrongSubjectAndExpired = Good() with { Subject = "CN=x", NotAfter = Now };
            Assert.Equal("subject", Decide(wrongSubjectAndExpired));
        }

        // ── Round trips on disk (per-test temp folder) ─────────────────────────────────────────────────

        private sealed class Capture : Serilog.Core.ILogEventSink
        {
            internal readonly List<LogEvent> Events = new();
            public void Emit(LogEvent logEvent) { lock (Events) Events.Add(logEvent); }
            internal bool Has(LogEventLevel level, string text)
            {
                // Serilog renders string properties quoted; the operator reads the line, so compare without them.
                lock (Events) return Events.Any(e => e.Level == level && e.RenderMessage().Replace("\"", "").Contains(text, StringComparison.Ordinal));
            }
        }

        private static (Serilog.ILogger Log, Capture Sink) Logger()
        {
            var sink = new Capture();
            return (new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger(), sink);
        }

        private X509Certificate2 Load(string path, out Capture sink)
        {
            var (log, s) = Logger();
            sink = s;
            var cert = HttpsCertificateStore.LoadOrCreateVerified(Prefix, path, log, DateTimeOffset.UtcNow, out var detail);
            Assert.True(cert != null, "a certificate must be produced: " + detail);
            return cert!;
        }

        [Fact]
        public void The_second_start_reuses_the_saved_certificate()
        {
            var path = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);

            using var first = Load(path, out var firstLog);
            Assert.True(File.Exists(path), "the first start saves the certificate");
            Assert.True(firstLog.Has(LogEventLevel.Information, "No saved certificate; created one"));

            using var second = Load(path, out var secondLog);
            Assert.Equal(first.Thumbprint, second.Thumbprint);
            Assert.True(second.HasPrivateKey);
            Assert.True(secondLog.Has(LogEventLevel.Information, "[HTTPS] Using saved certificate " + second.Thumbprint));
        }

        [Fact]
        public void The_file_is_dpapi_wrapped_not_a_bare_pkcs12()
        {
            var path = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);
            using var cert = Load(path, out _);

            var bytes = File.ReadAllBytes(path);
            Assert.ThrowsAny<Exception>(() => X509CertificateLoader.LoadPkcs12(bytes, (string?)null));
        }

        [Fact]
        public void The_file_dacl_is_protected_with_exactly_the_three_sids()
        {
            var path = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);
            using var cert = Load(path, out _);

            var security = new FileInfo(path).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected, "inheritance must be broken at creation");

            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToList();
            Assert.DoesNotContain(rules, r => r.IsInherited);
            Assert.DoesNotContain(rules, r => r.AccessControlType != AccessControlType.Allow);
            Assert.All(rules, r => Assert.Equal(FileSystemRights.FullControl, r.FileSystemRights & FileSystemRights.FullControl));

            using var me = WindowsIdentity.GetCurrent();
            var expected = new[] { "S-1-5-18", "S-1-5-32-544", me.User!.Value }.Distinct().OrderBy(s => s, StringComparer.Ordinal);
            var actual = rules.Select(r => r.IdentityReference.Value).Distinct().OrderBy(s => s, StringComparer.Ordinal);
            Assert.Equal(string.Join(",", expected), string.Join(",", actual));
        }

        [Fact]
        public void A_corrupt_file_is_replaced_and_logged()
        {
            var path = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5 });

            using var cert = Load(path, out var log);

            Assert.True(log.Has(LogEventLevel.Information, "[HTTPS] Replaced the saved certificate (unreadable)"));
            Assert.True(log.Has(LogEventLevel.Information, cert.Thumbprint));
            Assert.NotEqual(5L, new FileInfo(path).Length);

            using var again = Load(path, out _);
            Assert.Equal(cert.Thumbprint, again.Thumbprint);
        }

        [Fact]
        public void An_unwritable_folder_yields_an_in_memory_certificate_and_the_warning()
        {
            // The folder cannot be created: its parent is a FILE.
            var blocker = Path.Combine(_dir, "not-a-folder");
            File.WriteAllText(blocker, "x");
            var path = Path.Combine(blocker, "config", HttpsCertificateStore.ServiceFileName);

            using var cert = Load(path, out var log);

            Assert.True(cert.HasPrivateKey);
            Assert.False(File.Exists(path));
            Assert.True(log.Has(LogEventLevel.Warning, "[HTTPS] Could not save the certificate"));
            Assert.True(log.Has(LogEventLevel.Warning, "it will be regenerated at the next start, and browsers will warn again."));
        }

        [Fact]
        public void Two_hosts_in_one_folder_do_not_regenerate_each_other()
        {
            var service = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);
            var serverMode = Path.Combine(_dir, HttpsCertificateStore.ServerModeFileName);
            Assert.NotEqual(service, serverMode);

            var (log, _) = Logger();
            using var svc1 = HttpsCertificateStore.LoadOrCreateVerified("SQLTriage Service", service, log, DateTimeOffset.UtcNow, out _);
            using var srv1 = HttpsCertificateStore.LoadOrCreateVerified("SQLTriage", serverMode, log, DateTimeOffset.UtcNow, out _);
            using var svc2 = HttpsCertificateStore.LoadOrCreateVerified("SQLTriage Service", service, log, DateTimeOffset.UtcNow, out _);
            using var srv2 = HttpsCertificateStore.LoadOrCreateVerified("SQLTriage", serverMode, log, DateTimeOffset.UtcNow, out _);

            Assert.Equal(svc1!.Thumbprint, svc2!.Thumbprint);
            Assert.Equal(srv1!.Thumbprint, srv2!.Thumbprint);
            Assert.NotEqual(svc1.Thumbprint, srv1.Thumbprint);
        }

        [Fact]
        public void A_certificate_inside_the_renewal_window_is_replaced()
        {
            var path = Path.Combine(_dir, HttpsCertificateStore.ServiceFileName);
            using var first = Load(path, out _);

            // 340 days on, the saved certificate has 25 days left: renewed at start.
            var (log, sink) = Logger();
            using var renewed = HttpsCertificateStore.LoadOrCreateVerified(Prefix, path, log, DateTimeOffset.UtcNow.AddDays(340), out _);
            Assert.NotEqual(first.Thumbprint, renewed!.Thumbprint);
            Assert.True(sink.Has(LogEventLevel.Information, "[HTTPS] Replaced the saved certificate (renewal)"));
        }

        [Fact]
        public void The_file_names_resolve_under_config()
        {
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "config", ".https-certificate.service.pfx"),
                HttpsCertificateStore.PathFor(HttpsCertificateStore.ServiceFileName));
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "config", ".https-certificate.servermode.pfx"),
                HttpsCertificateStore.PathFor(HttpsCertificateStore.ServerModeFileName));
        }
    }

    /// <summary>
    /// Every product site that creates the HTTPS certificate goes through <see cref="HttpsCertificateStore"/>
    /// (U8 4b, B2; the critic PROVED two product sites at 5ce0a4fe). STRUCTURE: IL call instructions. Asserts a
    /// SET only.
    /// </summary>
    [PinsNoProductNumber("asserts that the set of product types calling SelfSignedTlsCertificate.Create/CreateVerified, and the set calling "
        + "HttpsCertificateStore.LoadOrCreateVerified, each equal a named set (compared as rendered strings), read from IL "
        + "call instructions; pins no number.")]
    public sealed class HttpsCertificateCreationCensusTests
    {
        [Fact]
        public void Only_the_store_creates_the_https_certificate()
        {
            var callers = LoopbackTrustIl.CallsTo(m => m.DeclaringType == typeof(SelfSignedTlsCertificate)
                                                       && m.Name is nameof(SelfSignedTlsCertificate.CreateVerified) or nameof(SelfSignedTlsCertificate.Create))
                .Select(s => SessionSafetyAnalyzer.Root(s.Method.DeclaringType!).Name)
                .Distinct()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            Assert.Equal("HttpsCertificateStore,SelfSignedTlsCertificate", string.Join(",", callers));

            var storeCallers = LoopbackTrustIl.CallsTo(m => m.DeclaringType == typeof(HttpsCertificateStore)
                                                            && m.Name == nameof(HttpsCertificateStore.LoadOrCreateVerified))
                .Select(s => SessionSafetyAnalyzer.Root(s.Method.DeclaringType!).Name)
                .Distinct()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            Assert.Equal("HttpsCertificateStore,ServerModeService,WindowsServiceHost", string.Join(",", storeCallers));
        }
    }
}
