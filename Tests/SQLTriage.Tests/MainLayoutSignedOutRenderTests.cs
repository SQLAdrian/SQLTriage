/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I3 (lane bundle-u8-lan-sign-in, 5g): a circuit whose sign-in was signed out in another browser leaves at its next
    /// layout render: the REAL MainLayout renders no route (no app-layout, no NavMenu, no notices) and asks the browser to
    /// load /auth/login?signedout=1 (forceLoad). The layout re-renders on every navigation and every 30 s
    /// (MainLayout's maintenance timer), which is what bounds a signed-out tab (R7). Markup through the static
    /// HtmlRenderer; the navigation through MainLayoutRenderHarness.AfterRenderRenderer, which runs OnAfterRenderAsync.
    /// </summary>
    public sealed class MainLayoutSignedOutRenderTests : IDisposable
    {
        private readonly ITestOutputHelper _out;
        private readonly List<string> _dirs = new();

        public MainLayoutSignedOutRenderTests(ITestOutputHelper output) => _out = output;

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_signedout_layout_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        private static RbacService RbacWithLocalAdmin(string dir)
        {
            File.WriteAllText(Path.Combine(dir, "rbac-config.json"), JsonSerializer.Serialize(new RbacConfig { Enabled = false }));
            File.WriteAllText(Path.Combine(dir, "rbac-users.json"), JsonSerializer.Serialize(new[]
            {
                new RbacUser { Email = "admin@example.com", DisplayName = "Admin", Provider = AuthProviders.Local, Role = AppRoles.Admin, Enabled = true },
            }));
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        public static IEnumerable<object[]> Circuits()
        {
            yield return new object[] { "session (LAN)", false };
            yield return new object[] { "proof (on the server)", true };
        }

        [Theory]
        [MemberData(nameof(Circuits))]
        public async Task A_signed_out_circuit_renders_no_route_and_leaves_for_the_sign_in_page(string shape, bool proof)
        {
            var dir = NewDir();
            var rbac = RbacWithLocalAdmin(dir);
            ClaimsPrincipal principal;
            string signedOutKey;
            HostEnvironmentInfo host;
            if (proof)
            {
                host = HostEnvironmentInfo.HeadlessService;
                principal = new ClaimsPrincipal(new ClaimsIdentity());
                principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "true") }));
                principal.AddIdentity(LocalAdministratorProof.StampIdentity(LocalAdministratorProof.NewTicket("S-1-5-21-4-4-4-500", rbac)));
                signedOutKey = "sid:S-1-5-21-4-4-4-500";
            }
            else
            {
                host = HostEnvironmentInfo.HeadlessService;
                principal = new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, "admin@example.com", "Admin", AppRoles.Admin, AuthProviders.Local));
                principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "false") }));
                signedOutKey = "id:admin@example.com";
            }

            var navigation = new MainLayoutRenderHarness.RecordingNavigationManager("/about");
            await using var provider = MainLayoutRenderHarness.Build(dir, rbac, host, principal, navigation);
            using var scope = provider.CreateScope();   // ONE circuit: its AppUserState is scoped

            var before = await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider);
            Assert.Contains("app-layout", before, StringComparison.Ordinal);

            rbac.SignOutGenerations.Bump(new[] { signedOutKey });

            var after = await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider);
            Assert.DoesNotContain("app-layout", after, StringComparison.Ordinal);
            Assert.DoesNotContain("page-notices", after, StringComparison.Ordinal);

            var errors = await MainLayoutRenderHarness.RenderWithAfterRenderAsync(scope.ServiceProvider);
            foreach (var e in errors) _out.WriteLine(shape + ": renderer error: " + e.GetType().Name + ": " + e.Message);
            List<(string Uri, bool ForceLoad)> navigations;
            lock (navigation.Navigations) navigations = navigation.Navigations.ToList();
            Assert.Contains(navigations, n => n.Uri.EndsWith("/auth/login?signedout=1", StringComparison.Ordinal) && n.ForceLoad);
        }

        /// <summary>The control: a circuit whose sign-in still holds renders the route and is not sent away.</summary>
        [Fact]
        public async Task A_circuit_still_signed_in_renders_its_route_and_stays()
        {
            var dir = NewDir();
            var rbac = RbacWithLocalAdmin(dir);
            var principal = new ClaimsPrincipal(SqlTriageAuth.NewSessionIdentity(rbac, "admin@example.com", "Admin", AppRoles.Admin, AuthProviders.Local));
            principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "false") }));
            var navigation = new MainLayoutRenderHarness.RecordingNavigationManager("/about");
            await using var provider = MainLayoutRenderHarness.Build(dir, rbac, HostEnvironmentInfo.HeadlessService, principal, navigation);
            using var scope = provider.CreateScope();

            rbac.SignOutGenerations.Bump(new[] { "id:somebody-else@example.com" });

            Assert.Contains("app-layout", await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider), StringComparison.Ordinal);
            await MainLayoutRenderHarness.RenderWithAfterRenderAsync(scope.ServiceProvider);
            lock (navigation.Navigations)
                Assert.DoesNotContain(navigation.Navigations, n => n.Uri.Contains("signedout", StringComparison.Ordinal));
        }
    }
}
