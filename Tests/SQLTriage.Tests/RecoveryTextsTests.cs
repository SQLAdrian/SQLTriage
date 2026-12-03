/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// R13 (lane bundle-u8-lan-sign-in): the recovery texts on a shipped host (LoopbackRequiresLocalAdministrator) are
    /// Adrian's approved texts 8-11 of 2026-11-24, word for word, because there /settings first needs a Windows sign-in by
    /// a member of the local Administrators group (INV-8h). The literals are copied from the decision file
    /// "Follow-up question, ~17:3x"). The test-only host model keeps today's words (SqlTriageAuthLoginPageTests).
    /// </summary>
    public sealed class RecoveryTextsTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        public void Dispose()
        {
            foreach (var d in _dirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "_sqlt_recovery_texts_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        private RbacService Rbac(string dir, string? configJson)
        {
            if (configJson != null) File.WriteAllText(Path.Combine(dir, "rbac-config.json"), configJson);
            return new RbacService(NullLogger<RbacService>.Instance, Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
        }

        /// <summary>A caller from another machine on the sign-in page: no sign-in method is offered to it.</summary>
        private static HttpContext LanCtx()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Host = new HostString("sqltriage.example", 5155);
            ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.0.2.10");
            return ctx;
        }

        private const string Text8 =
            "The access-control settings file could not be read. On the server itself, open http://localhost:5155/auth/login, sign in with Windows as a member of its Administrators group, then open http://localhost:5155/settings. It explains how to restore the file or replace it.";

        private const string Text9First =
            "To get back in, on the server itself (at its console or over RDP), open http://localhost:5155/auth/login and sign in with Windows as a member of its Administrators group, then open http://localhost:5155/settings. If a recovery password was set, it asks for it.";

        private const string Text9Last =
            "If no Admin account can sign in any of these ways, the Settings page on the server explains why. As a last resort: stop the SQLTriage service, move Config\\rbac-users.json (next to the executable) out of that folder, start the service, sign in with Windows on the server as a member of its Administrators group, and open http://localhost:5155/onboarding to create a new administrator. This removes every account.";

        private const string Text10Tail =
            "which does not have the Admin role. This page is open because you are on this machine and signed in with Windows as a member of its Administrators group. Fix the RBAC configuration below, then sign in normally.";

        private const string Text11 =
            "To repair or re-seed access control, sign in with Windows on this box as a member of its Administrators group and open Settings > Security & Access, or restore the named file from a backup.";

        [Fact]
        public void Text8_ConfigDidNotLoad_on_a_shipped_host_is_the_approved_text()
        {
            var rbac = Rbac(NewDir(), "{\"enabled\": true, \"windows\": {\"enab");
            Assert.Equal(RbacService.PostureKind.ConfigDidNotLoad, rbac.DescribeEnforcementPosture(true).Kind);

            var text = MainLayoutRenderHarness.VisibleText(SqlTriageAuth.RenderLoginPage(LanCtx(), rbac, null, HostEnvironmentInfo.HeadlessService));

            Assert.Contains(Text8, text, StringComparison.Ordinal);
        }

        [Fact]
        public void Text9_Lapsed_on_a_shipped_host_is_the_approved_text()
        {
            var rbac = Rbac(NewDir(), JsonSerializer.Serialize(new RbacConfig { Enabled = true }));
            Assert.Equal(RbacService.PostureKind.Lapsed, rbac.DescribeEnforcementPosture(true).Kind);

            var text = MainLayoutRenderHarness.VisibleText(SqlTriageAuth.RenderLoginPage(LanCtx(), rbac, null, HostEnvironmentInfo.HeadlessService));

            Assert.Contains(Text9First, text, StringComparison.Ordinal);
            Assert.Contains(Text9Last, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Requests from this machine can still reach Settings", text, StringComparison.Ordinal);
            // The two middle paragraphs are unchanged.
            Assert.Contains("A local Admin account with no password can be given one on the same tab.", text, StringComparison.Ordinal);
        }

        /// <summary>
        /// Text 10, Pages/Settings.razor's recovery banner. TRIPWIRE: it reads the page's SOURCE TEXT (characters, not a
        /// parse), because the page renders only inside the full Settings composition. It pins the approved words and the
        /// host test that selects them.
        /// </summary>
        [Fact]
        public void Text10_the_Settings_recovery_banner_carries_the_approved_text_behind_the_host_test()
        {
            var source = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Settings.razor"));
            var at = source.IndexOf("@if (HostEnv.LoopbackRequiresLocalAdministrator)", StringComparison.Ordinal);
            Assert.True(at >= 0, "the recovery banner no longer chooses its words by the host flag");
            Assert.Contains(Text10Tail, source.Substring(at, Math.Min(600, source.Length - at)), StringComparison.Ordinal);
        }

        [Fact]
        public async Task Text11_the_access_control_problem_banner_on_a_shipped_host_is_the_approved_text()
        {
            var dir = NewDir();
            var rbac = Rbac(dir, JsonSerializer.Serialize(new RbacConfig { Enabled = true }));
            Assert.True(rbac.DescribeEnforcementPosture(true).IsProblem);

            var navigation = new MainLayoutRenderHarness.RecordingNavigationManager("/about");
            var anonymousLan = new ClaimsPrincipal(new ClaimsIdentity());
            anonymousLan.AddIdentity(new ClaimsIdentity(new[] { new Claim(SqlTriageAuthClaims.Loopback, "false") }));
            await using var provider = MainLayoutRenderHarness.Build(dir, rbac, HostEnvironmentInfo.HeadlessService, anonymousLan, navigation);
            using var scope = provider.CreateScope();

            var text = MainLayoutRenderHarness.VisibleText(await MainLayoutRenderHarness.RenderHtmlAsync(scope.ServiceProvider));

            Assert.Contains(Text11, text, StringComparison.Ordinal);
            Assert.DoesNotContain("on this box, or restore", text, StringComparison.Ordinal);
        }
    }
}
