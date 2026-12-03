/* In the name of God, the Merciful, the Compassionate */

// ── I3 (lane bundle-u8-lan-sign-in, Adrian 2026-11-24: "every browser for that user") ──────────────────────
// The sign-out store, its one key function and its one decision, over TEMP paths only (never a default-path
// RbacService: its store is the shared build-output Config folder). The socket rows are LogoutIsPostTests; the
// circuit rows are AppUserStateTests and MainLayoutSignedOutRenderTests. Google and Microsoft sign-in are UNTESTED
// live: there is no Google or Microsoft tenant on this box; the stamp is driven through the shipped handler here.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class SignOutGenerationsTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_signoutgen_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        private sealed class CapturingLogger : ILogger
        {
            public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
            }
            public int Warnings { get { lock (Lines) return Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning); } }
        }

        private static string PathIn(string dir) => Path.Combine(dir, SignOutGenerations.FileName);

        private static bool IsHex32(string s) => s.Length == 32 && s.All(Uri.IsHexDigit);

        private static string FileJson(string epoch, Dictionary<string, long>? generations)
            => JsonSerializer.Serialize(new { epoch, generations });

        private RbacService RbacIn(string dir)
            => new(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));

        // ── Load: a store that did not load starts a NEW epoch ─────────────────────────

        [Fact]
        public void A_missing_file_starts_a_new_epoch_and_is_written_only_at_the_first_stamp()
        {
            var dir = NewDir();
            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            Assert.True(IsHex32(store.Epoch), "epoch is not 32 hex: " + store.Epoch);
            Assert.False(File.Exists(PathIn(dir)), "the store wrote its file at construction");
            Assert.Equal(0, log.Warnings);

            var claim = store.Stamp("id:a@example.com");
            Assert.Equal(store.Epoch + ":0", claim);
            Assert.True(File.Exists(PathIn(dir)), "the first stamp did not write the file");
            Assert.Contains(store.Epoch, File.ReadAllText(PathIn(dir)), StringComparison.Ordinal);
        }

        [Fact]
        public void A_damaged_file_is_quarantined_and_a_new_epoch_refuses_every_older_ticket()
        {
            var dir = NewDir();
            var old = new SignOutGenerations(PathIn(dir), NullLogger.Instance);
            var oldClaim = old.Stamp("id:a");
            File.WriteAllText(PathIn(dir), "{ this is not json");

            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            Assert.NotEqual(old.Epoch, store.Epoch);
            Assert.True(log.Warnings >= 1, "no Warning for a damaged sign-out store");
            Assert.NotEmpty(Directory.GetFiles(dir, SignOutGenerations.FileName + ".rejected-*"));
            Assert.False(SignOutGenerations.Admits(oldClaim, "id:a", store));
        }

        [Fact]
        public void A_zero_byte_file_starts_a_new_epoch_with_a_warning_and_no_quarantine_copy()
        {
            var dir = NewDir();
            File.WriteAllText(PathIn(dir), "");
            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            Assert.True(IsHex32(store.Epoch));
            Assert.True(log.Warnings >= 1);
            Assert.Empty(Directory.GetFiles(dir, SignOutGenerations.FileName + ".rejected-*"));
        }

        public static IEnumerable<object[]> MalformedShapes()
        {
            const string valid = "0123456789abcdef0123456789abcdef";
            yield return new object[] { "null", "JSON literal null" };
            yield return new object[] { "{}", "empty object" };
            yield return new object[] { "[]", "array" };
            yield return new object[] { FileJson("0123", new Dictionary<string, long>()), "short epoch" };
            yield return new object[] { FileJson("", new Dictionary<string, long>()), "empty epoch" };
            yield return new object[] { FileJson("zz23456789abcdef0123456789abcdef", new Dictionary<string, long>()), "non-hex epoch" };
            yield return new object[] { FileJson(valid, null), "generations null" };
            yield return new object[] { FileJson(valid, new Dictionary<string, long> { ["id:a"] = -1 }), "a negative counter" };
        }

        [Theory]
        [MemberData(nameof(MalformedShapes))]
        public void A_malformed_file_starts_a_new_epoch_with_a_warning(string content, string shape)
        {
            var dir = NewDir();
            File.WriteAllText(PathIn(dir), content);
            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            Assert.True(IsHex32(store.Epoch), shape);
            Assert.NotEqual("0123456789abcdef0123456789abcdef", store.Epoch);
            Assert.True(log.Warnings >= 1, shape + ": no Warning");
            Assert.Equal(0, store.Current("id:a"));
        }

        [Fact]
        public void A_file_that_cannot_be_read_at_start_starts_a_new_epoch_with_a_warning()
        {
            var dir = NewDir();
            const string epoch = "0123456789abcdef0123456789abcdef";
            File.WriteAllText(PathIn(dir), FileJson(epoch, new Dictionary<string, long> { ["id:a"] = 3 }));
            var log = new CapturingLogger();
            SignOutGenerations store;
            using (new FileStream(PathIn(dir), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                store = new SignOutGenerations(PathIn(dir), log);

            Assert.NotEqual(epoch, store.Epoch);
            Assert.True(log.Warnings >= 1);
        }

        [Fact]
        public void A_well_formed_file_is_loaded_with_its_epoch_and_counters()
        {
            var dir = NewDir();
            const string epoch = "0123456789abcdef0123456789abcdef";
            File.WriteAllText(PathIn(dir), FileJson(epoch, new Dictionary<string, long> { ["id:a"] = 3 }));
            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            Assert.Equal(epoch, store.Epoch);
            Assert.Equal(3, store.Current("id:a"));
            Assert.Equal(0, log.Warnings);
        }

        // ── Bump ──────────────────────────────────────────────────────────────

        [Fact]
        public void Bump_takes_a_higher_counter_from_the_file_with_the_same_epoch_then_adds_one()
        {
            var dir = NewDir();
            var store = new SignOutGenerations(PathIn(dir), NullLogger.Instance);
            store.Stamp("id:a");
            // The other host bumped id:a to 5 in the shared file.
            File.WriteAllText(PathIn(dir), FileJson(store.Epoch, new Dictionary<string, long> { ["id:a"] = 5 }));

            store.Bump(new[] { "id:a" });

            Assert.Equal(6, store.Current("id:a"));
            Assert.Equal(6, new SignOutGenerations(PathIn(dir), NullLogger.Instance).Current("id:a"));
        }

        [Fact]
        public void Bump_ignores_the_counters_of_a_file_with_another_epoch_and_writes_its_own()
        {
            var dir = NewDir();
            var store = new SignOutGenerations(PathIn(dir), NullLogger.Instance);
            File.WriteAllText(PathIn(dir), FileJson("fedcba9876543210fedcba9876543210", new Dictionary<string, long> { ["id:a"] = 9 }));

            store.Bump(new[] { "id:a" });

            Assert.Equal(1, store.Current("id:a"));
            var reloaded = new SignOutGenerations(PathIn(dir), NullLogger.Instance);
            Assert.Equal(store.Epoch, reloaded.Epoch);
            Assert.Equal(1, reloaded.Current("id:a"));
        }

        [Fact]
        public void A_write_failure_throws_after_memory_is_bumped_so_the_copy_is_refused_in_process()
        {
            var dir = NewDir();
            var store = new SignOutGenerations(PathIn(dir), NullLogger.Instance);
            var claim = store.Stamp("id:a");
            // The file's place is taken by a directory: every write fails.
            File.Delete(PathIn(dir));
            Directory.CreateDirectory(PathIn(dir));

            Assert.ThrowsAny<Exception>(() => store.Bump(new[] { "id:a" }));

            Assert.Equal(1, store.Current("id:a"));
            Assert.False(SignOutGenerations.Admits(claim, "id:a", store), "a write failure left the copy admitted in process");
        }

        [Fact]
        public void A_first_stamp_that_cannot_be_written_still_signs_in_and_logs_one_warning()
        {
            var dir = NewDir();
            Directory.CreateDirectory(PathIn(dir));
            var log = new CapturingLogger();
            var store = new SignOutGenerations(PathIn(dir), log);

            var claim = store.Stamp("id:a");

            Assert.True(SignOutGenerations.Admits(claim, "id:a", store), "the sign-in failed with the store unwritable");
            Assert.Equal(1, log.Warnings);
        }

        [Fact]
        public void A_ticket_stamped_before_a_racing_sign_out_is_refused()
        {
            var store = new SignOutGenerations(PathIn(NewDir()), NullLogger.Instance);
            var before = store.Stamp("id:a");
            store.Bump(new[] { "id:a" });
            var after = store.Stamp("id:a");

            Assert.False(SignOutGenerations.Admits(before, "id:a", store));
            Assert.True(SignOutGenerations.Admits(after, "id:a", store));
        }

        /// <summary>FR1-G8 (a): a sign-out of one key moves no other key: b stays at 0 and b's ticket is still admitted.</summary>
        [Fact]
        public void Bump_of_one_key_leaves_another_key_at_zero_and_its_ticket_admitted()
        {
            var store = new SignOutGenerations(PathIn(NewDir()), NullLogger.Instance);
            var b = store.Stamp("id:b");

            store.Bump(new[] { "id:a" });

            Assert.Equal(0, store.Current("id:b"));
            Assert.True(SignOutGenerations.Admits(b, "id:b", store), "a sign-out of id:a refused id:b's ticket");
        }

        // ── Restart, and the file deleted ────────────────────────────────────────

        /// <summary>P6: a sign-out survives a restart: a second RbacService over the same paths reads the bump.</summary>
        [Fact]
        public void A_sign_out_survives_a_restart()
        {
            var dir = NewDir();
            var first = RbacIn(dir);
            var copied = first.SignOutGenerations.Stamp("id:a");
            first.SignOutGenerations.Bump(new[] { "id:a" });
            var afterSignOut = first.SignOutGenerations.Stamp("id:a");

            var restarted = RbacIn(dir);

            Assert.Equal(first.SignOutGenerations.Epoch, restarted.SignOutGenerations.Epoch);
            Assert.Equal(1, restarted.SignOutGenerations.Current("id:a"));
            Assert.False(SignOutGenerations.Admits(copied, "id:a", restarted.SignOutGenerations), "the copy admits again after a restart");
            Assert.True(SignOutGenerations.Admits(afterSignOut, "id:a", restarted.SignOutGenerations), "a sign-in after the sign-out is refused after a restart");
        }

        [Fact]
        public void A_ticket_from_a_store_whose_file_was_deleted_is_refused_by_the_next_store()
        {
            var dir = NewDir();
            var a = RbacIn(dir);
            var claim = a.SignOutGenerations.Stamp("id:a");
            File.Delete(PathIn(dir));

            var b = RbacIn(dir);

            Assert.False(SignOutGenerations.Admits(claim, "id:a", b.SignOutGenerations));
        }

        // ── Admits over every claim shape ─────────────────────────────────────────

        [Fact]
        public void Admits_over_every_claim_shape()
        {
            var store = new SignOutGenerations(PathIn(NewDir()), NullLogger.Instance);
            store.Bump(new[] { "id:a" });   // counter 1
            var e = store.Epoch;

            Assert.False(SignOutGenerations.Admits(null, "id:a", store), "absent");
            Assert.False(SignOutGenerations.Admits("", "id:a", store), "empty");
            Assert.False(SignOutGenerations.Admits("garbage", "id:a", store), "malformed");
            Assert.False(SignOutGenerations.Admits(e + "1", "id:a", store), "no separator");
            Assert.False(SignOutGenerations.Admits(e + ":", "id:a", store), "no generation");
            Assert.False(SignOutGenerations.Admits(e + ":-1", "id:a", store), "negative");
            Assert.False(SignOutGenerations.Admits(e + ": 1", "id:a", store), "space");
            Assert.False(SignOutGenerations.Admits(e + ":x", "id:a", store), "not a number");
            Assert.False(SignOutGenerations.Admits(e.Substring(1) + ":1", "id:a", store), "short epoch");
            Assert.False(SignOutGenerations.Admits("zz" + e.Substring(2) + ":1", "id:a", store), "non-hex epoch");
            Assert.False(SignOutGenerations.Admits("fedcba9876543210fedcba9876543210:1", "id:a", store), "other epoch");
            Assert.False(SignOutGenerations.Admits(e + ":0", "id:a", store), "lower");
            Assert.True(SignOutGenerations.Admits(e + ":1", "id:a", store), "equal");
            Assert.True(SignOutGenerations.Admits(e + ":2", "id:a", store), "higher");
            Assert.False(SignOutGenerations.Admits(e + ":1", null, store), "null key");
            Assert.True(SignOutGenerations.Admits(e + ":0", "id:other", store), "another key at 0");
        }

        // ── One key at issue and at check (P10) ───────────────────────────────────

        /// <summary>
        /// P10: for each ticket shape, the shipped builder stamps it under the key KeyFor reads back from the ticket's
        /// own identity, and a sign-out of exactly that key refuses it.
        /// </summary>
        [Fact]
        public void KeyFor_gives_the_same_key_at_issue_and_at_check()
        {
            var rbac = RbacIn(NewDir());
            var shapes = new List<(string Shape, ClaimsIdentity Ticket, string Key)>
            {
                ("local session", SqlTriageAuth.NewSessionIdentity(rbac, "Admin@Example.com", "Admin", AppRoles.Admin, AuthProviders.Local), "id:admin@example.com"),
                ("Google-shaped session", SqlTriageAuth.NewSessionIdentity(rbac, "User@Contoso.com", "User", AppRoles.Viewer, "Google"), "id:user@contoso.com"),
                ("Windows session with SID", SqlTriageAuth.NewSessionIdentity(rbac, @"BOX\Adrian", "Adrian", AppRoles.Admin, AuthProviders.Windows, "S-1-5-21-9-9-9-1001"), "sid:S-1-5-21-9-9-9-1001"),
                ("Windows session without SID", SqlTriageAuth.NewSessionIdentity(rbac, @"BOX\Adrian", "Adrian", AppRoles.Admin, AuthProviders.Windows), @"id:box\adrian"),
                ("proof with SID", (ClaimsIdentity)LocalAdministratorProof.NewTicket("S-1-5-21-9-9-9-1001", rbac).Identity!, "sid:S-1-5-21-9-9-9-1001"),
                ("proof without SID", (ClaimsIdentity)LocalAdministratorProof.NewTicket(null, rbac).Identity!, SignOutGenerations.NoSidProofKey),
            };

            foreach (var (shape, ticket, key) in shapes)
            {
                Assert.Equal(key, SignOutGenerations.KeyFor(ticket));
                var claim = ticket.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value;
                Assert.True(SignOutGenerations.Admits(claim, SignOutGenerations.KeyFor(ticket), rbac.SignOutGenerations), shape + ": not admitted when issued");
            }

            foreach (var (shape, ticket, key) in shapes)
            {
                rbac.SignOutGenerations.Bump(new[] { key });
                var claim = ticket.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value;
                Assert.False(SignOutGenerations.Admits(claim, SignOutGenerations.KeyFor(ticket), rbac.SignOutGenerations), shape + ": admitted after its key signed out");
            }

            // A ticket from which no key can be derived is never admitted.
            var keyless = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "nobody") }, "Cookies");
            Assert.Null(SignOutGenerations.KeyFor(keyless));
            Assert.Null(SignOutGenerations.KeyFor(null));
        }

        // ── Fail closed: RbacService not resolvable (fix round 1, FR1-G3) ─────────────────

        private static CookieValidatePrincipalContext Validating(IServiceProvider services, ClaimsPrincipal principal)
            => new(new DefaultHttpContext { RequestServices = services },
                new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler)),
                new CookieAuthenticationOptions(),
                new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme));

        /// <summary>
        /// The fail-closed row of ValidateTicketAsync: a ticket the shipped builder stamped is refused when the request's
        /// services cannot give an RbacService. The control: the same ticket with the store resolvable is admitted, so the
        /// refusal is that branch's and not the ticket's.
        /// </summary>
        [Fact]
        public async Task ValidateTicketAsync_refuses_a_stamped_ticket_when_RbacService_is_not_resolvable()
        {
            var rbac = RbacIn(NewDir());
            var ticket = new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, "admin@example.com", "Admin", AppRoles.Admin, AuthProviders.Local));

            var resolvable = Validating(new ServiceCollection().AddSingleton(rbac).BuildServiceProvider(), ticket);
            await SignOutGenerations.ValidateTicketAsync(resolvable);
            Assert.NotNull(resolvable.Principal);

            var unresolvable = Validating(new ServiceCollection().BuildServiceProvider(), ticket);
            await SignOutGenerations.ValidateTicketAsync(unresolvable);
            Assert.Null(unresolvable.Principal);
        }

        // ── The interim OAuth ticket (P11) ────────────────────────────────────────

        private static ClaimsPrincipal GoogleShaped(string? email)
        {
            var claims = new List<Claim> { new(ClaimTypes.Name, "OAuth User") };
            if (email != null) claims.Add(new Claim(ClaimTypes.Email, email));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "Google"));
        }

        private static TicketReceivedContext Received(HttpContext ctx, ClaimsPrincipal principal)
            => new(ctx, new AuthenticationScheme(GoogleDefaults.AuthenticationScheme, "Google", typeof(CookieAuthenticationHandler)),
                new GoogleOptions(), new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme));

        /// <summary>P11: a provider-shaped principal (no IdentityKey, an email) is stamped by the shipped handler and admitted; unstamped it is refused.</summary>
        [Fact]
        public async Task StampExternalTicket_stamps_the_interim_OAuth_ticket_by_its_email()
        {
            var rbac = RbacIn(NewDir());
            var services = new ServiceCollection().AddSingleton(rbac).BuildServiceProvider();
            var ctx = new DefaultHttpContext { RequestServices = services };

            var unstamped = GoogleShaped("User@Contoso.com");
            var unstampedIdentity = (ClaimsIdentity)unstamped.Identity!;
            Assert.False(SignOutGenerations.Admits(unstampedIdentity.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value,
                SignOutGenerations.KeyFor(unstampedIdentity), rbac.SignOutGenerations), "an unstamped interim ticket was admitted");

            var received = Received(ctx, GoogleShaped("User@Contoso.com"));
            await SignOutGenerations.StampExternalTicket(received);
            var identity = (ClaimsIdentity)received.Principal!.Identity!;

            Assert.Equal("id:user@contoso.com", SignOutGenerations.KeyFor(identity));
            Assert.True(SignOutGenerations.Admits(identity.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value,
                SignOutGenerations.KeyFor(identity), rbac.SignOutGenerations), "the stamped interim ticket was refused");

            // R8: no email, no key, no stamp: refused.
            var noEmail = Received(ctx, GoogleShaped(null));
            await SignOutGenerations.StampExternalTicket(noEmail);
            Assert.Null(((ClaimsIdentity)noEmail.Principal!.Identity!).FindFirst(SqlTriageAuthClaims.SignOutGeneration));
        }

        /// <summary>
        /// P11 over a socket: a test endpoint signs a provider-shaped principal into the session cookie scheme THROUGH the
        /// shipped stamp (as the Google handler does before /auth/complete), and the shipped /auth/complete accepts it
        /// (302 to /). Without the stamp, /auth/complete answers auth_failed (R8: the interim ticket is refused).
        /// </summary>
        [Fact]
        public async Task The_shipped_auth_complete_accepts_a_stamped_interim_ticket_and_refuses_an_unstamped_one()
        {
            const string path = "/auth/_test/oauth";
            await using var host = await ApiSurfaceHost.StartAsync(
                config: new RbacConfig { RequireExplicitAccess = false },
                configure: app => app.MapGet(path, async (HttpContext ctx, string stamp) =>
                {
                    var received = Received(ctx, GoogleShaped("oauth.user@contoso.com"));
                    if (stamp == "1") await SignOutGenerations.StampExternalTicket(received);
                    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, received.Principal!);
                    return Results.Content("oauth-signed-in", "text/plain");
                }));

            foreach (var (stamp, expected) in new[] { ("1", "/"), ("0", "/auth/login?error=auth_failed") })
            {
                using var client = ApiSurfaceHost.CookieClient(host.LoopbackBase);
                using (var signIn = await client.GetAsync(path + "?stamp=" + stamp))
                    Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
                using var complete = await client.GetAsync("/auth/complete");
                Assert.Equal(HttpStatusCode.Redirect, complete.StatusCode);
                Assert.Equal(expected, complete.Headers.Location?.OriginalString);
            }
        }
    }
}
