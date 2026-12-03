/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (lane ui-banner-tour-overlap, 2026-10-12): every top-of-page notice in the shell renders
    /// inside the ONE <c>.page-notices</c> container that <c>MainLayout.RenderPageNotices</c> draws in
    /// normal flow under the sticky header, and the welcome-tour card is a member of that stack, never an
    /// overlay. Born from the kit-4505 first screen: the tour card was <c>position:fixed; top:16px</c>
    /// (under the header, on top of the access-control banner) and the banners had different side margins.
    ///
    /// ⚠ A TRIPWIRE on the source text, not a structural guarantee (CLAUDE.md generation discipline 2):
    /// it scans characters in MainLayout.razor and three stylesheets. Line wrapping or a renamed class can
    /// defeat it. The behaviour itself was proved by measured element rectangles on a running copy
    /// (meta evidence/ui-banner-tour-overlap-2026-10-12/).
    /// </summary>
    public class PageNoticesLayoutTests
    {
        private static string Read(string relative) =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, relative));

        // Each marker is one top-of-page notice as it appears in MainLayout.razor.
        public static TheoryData<string> NoticeMarkers => new()
        {
            "page-notice-bar--update",
            "page-notice-bar--maintenance",
            "<SQLTriage.Components.Shared.CaptureOverheadBanner",
            "class=\"rbac-admission-banner\"",
            "class=\"rbac-bootstrap-banner\"",
            "<FreeStateBanner />",
            "<AlertNotificationBanner",
            "class=\"welcome-tour-cta\"",
            "<AlertMuteNotice />",
            "page-notice-bar--https-required",   // I4 (lane bundle-u8-lan-sign-in): Require HTTPS on, HTTPS not working
        };

        private static (string body, string rest) SplitOnRenderPageNotices()
        {
            var layout = Read("Components/Layout/MainLayout.razor");
            var start = layout.IndexOf("private void RenderPageNotices(", StringComparison.Ordinal);
            Assert.True(start >= 0, "MainLayout.razor has no RenderPageNotices method.");
            // The method ends at the first line that is exactly four spaces and a closing brace.
            var end = Regex.Match(layout.Substring(start), @"\r?\n    \}\r?\n");
            Assert.True(end.Success, "Could not find the end of RenderPageNotices.");
            var body = layout.Substring(start, end.Index + end.Length);
            return (body, layout.Remove(start, body.Length));
        }

        [Theory]
        [MemberData(nameof(NoticeMarkers))]
        public void Every_top_of_page_notice_renders_inside_RenderPageNotices_and_nowhere_else(string marker)
        {
            var (body, rest) = SplitOnRenderPageNotices();
            Assert.Contains(marker, body);
            Assert.DoesNotContain(marker, rest);
        }

        [Fact]
        public void Both_router_branches_render_the_notices()
        {
            var (_, rest) = SplitOnRenderPageNotices();
            var found = rest.IndexOf("<Found", StringComparison.Ordinal);
            var notFound = rest.IndexOf("<NotFound", StringComparison.Ordinal);
            Assert.True(found >= 0 && notFound > found, "MainLayout.razor lost its Found/NotFound branches.");
            const string call = "@((RenderFragment)RenderPageNotices)";
            Assert.Contains(call, rest.Substring(found, notFound - found));
            Assert.Contains(call, rest.Substring(notFound));
            // The direct call writes into the layout's builder from inside the Router's child content.
            Assert.DoesNotContain("RenderPageNotices(__builder)", rest);
        }

        [Fact]
        public void The_shell_has_no_fixed_position_notice_and_no_spacer()
        {
            var layout = Read("Components/Layout/MainLayout.razor");
            Assert.DoesNotContain("position:fixed", layout.Replace(" ", ""));
            Assert.DoesNotContain("height:36px", layout.Replace(" ", ""));
        }

        [Theory]
        [InlineData("wwwroot/css/WelcomeTour.css", ".welcome-tour-cta")]
        [InlineData("wwwroot/css/FreeStateBanner.css", ".free-state-banner--compact")]
        [InlineData("wwwroot/css/app.css", ".rbac-admission-banner")]
        [InlineData("wwwroot/css/app.css", ".rbac-bootstrap-banner")]
        [InlineData("wwwroot/css/app.css", ".page-notice-bar")]
        public void A_notice_rule_sets_no_position_offset_or_side_margin(string file, string selector)
        {
            var css = Read(file);
            var m = Regex.Match(css, Regex.Escape(selector) + @"\s*\{(?<body>[^}]*)\}");
            Assert.True(m.Success, $"{file}: no rule for {selector}.");
            var body = m.Groups["body"].Value;
            foreach (var banned in new[] { "position:", "top:", "right:", "z-index:" })
                Assert.DoesNotContain(banned, body.Replace(" ", ""));
            var margin = Regex.Match(body, @"(?<![\w-])margin\s*:\s*(?<v>[^;]+);");
            Assert.True(!margin.Success || margin.Groups["v"].Value.Trim() == "0",
                $"{file} {selector} sets margin '{margin.Groups["v"].Value}': spacing belongs to .page-notices.");
        }
    }
}
