/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Unit tests for <see cref="VaPrintFooter"/> (lane va-print-footer-nowrap).
    /// Asserts that the generated script enforces INV-1 and INV-2:
    /// - Container style (f.style) carries height:22px, white-space:nowrap, overflow:hidden, and no flex-wrap
    /// - Every span in the output carries white-space:nowrap
    /// - Server-list span is the ONLY span that carries text-overflow:ellipsis (and flex:0 1 auto; min-width:0; overflow:hidden)
    /// - Date/time span never shrinks (flex:none; white-space:nowrap) and has no ellipsis
    /// - Right span contains the exact compliments text from AssessmentPdf.ComplimentsLine
    /// - Finding A: backslashes in instance names (e.g. MSI\OLD2017) are escaped for the JS string literal.
    ///
    /// What this test cannot see: it pins the generated script text and CSS declarations,
    /// not the rendered layout. The layout proof is in the Edge headless visual test harness.
    /// </summary>
    public class VaPrintFooterTests
    {
        private readonly ITestOutputHelper _out;
        public VaPrintFooterTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void BuildInstallScript_enforces_nowrap_fixed_height_server_ellipsis_and_non_shrinking_date()
        {
            var shortLabel = "SQL Vulnerability Assessment \u2014 SQL01 \u2014 16 Oct 2026 04:00";
            var rightText = AssessmentPdf.ComplimentsLine + ". Copyright sqldba.org and Adrian Sullivan";

            var script = VaPrintFooter.BuildInstallScript(shortLabel, rightText);
            _out.WriteLine("Short label script:\n" + script);

            // Container assertions anchored to f.style='...' (D3: removing nowrap/overflow from ContainerStyle must fail)
            var containerMatch = Regex.Match(script, @"f\.style='([^']+)';");
            containerMatch.Success.Should().BeTrue("script must assign f.style");
            var containerStyle = containerMatch.Groups[1].Value;
            containerStyle.Should().Be(VaPrintFooter.ContainerStyle);
            containerStyle.Should().Contain("height:22px;");
            containerStyle.Should().Contain("white-space:nowrap;");
            containerStyle.Should().Contain("overflow:hidden;");
            containerStyle.Should().NotContain("flex-wrap");

            script.Should().NotContain("flex-wrap");
            script.Should().Contain(rightText);

            // Five spans in innerHTML: [0]=brand, [1]=middle group, [2]=server-list, [3]=date, [4]=copyright
            var spanMatches = Regex.Matches(script, @"<span\s+style=\""([^\""]+)\"">");
            spanMatches.Count.Should().Be(5, "footer must contain brand span, middle group span, server-list span, date span, and copyright span");

            // Every span carries white-space:nowrap
            foreach (Match m in spanMatches)
            {
                m.Groups[1].Value.Should().Contain("white-space:nowrap");
            }

            var brandStyle = spanMatches[0].Groups[1].Value;
            var middleGroupStyle = spanMatches[1].Groups[1].Value;
            var serverListStyle = spanMatches[2].Groups[1].Value;
            var dateStyle = spanMatches[3].Groups[1].Value;
            var rightStyle = spanMatches[4].Groups[1].Value;

            // Left brand and right copyright spans have flex:0 0 auto and no ellipsis
            brandStyle.Should().Contain("flex:0 0 auto");
            brandStyle.Should().NotContain("text-overflow:ellipsis");
            rightStyle.Should().Contain("flex:0 0 auto");
            rightStyle.Should().NotContain("text-overflow:ellipsis");

            // Middle group flexes to fill space and clips overflow without ellipsis of its own
            middleGroupStyle.Should().Contain("flex:1 1 auto");
            middleGroupStyle.Should().Contain("min-width:0");
            middleGroupStyle.Should().Contain("overflow:hidden");
            middleGroupStyle.Should().NotContain("text-overflow:ellipsis");

            // Server-list span is the ONLY span that shrinks and shows the ellipsis
            serverListStyle.Should().Contain("text-overflow:ellipsis");
            serverListStyle.Should().Contain("flex:0 1 auto");
            serverListStyle.Should().Contain("min-width:0");
            serverListStyle.Should().Contain("overflow:hidden");

            // Date span never shrinks (flex:none) and never shows ellipsis
            dateStyle.Should().Contain("flex:none");
            dateStyle.Should().NotContain("text-overflow:ellipsis");
            dateStyle.Should().NotContain("overflow:hidden");

            // Server list and date text are split into their respective spans
            script.Should().Contain($"<span style=\"{VaPrintFooter.ServerListSpanStyle}\">SQL Vulnerability Assessment \u2014 SQL01</span>");
            script.Should().Contain($"<span style=\"{VaPrintFooter.DateSpanStyle}\"> \u2014 16 Oct 2026 04:00</span>");
        }

        [Fact]
        public void BuildInstallScript_with_600_character_label_preserves_structure()
        {
            var longLabel = "SQL Vulnerability Assessment \u2014 " + new string('X', 600) + " \u2014 16 Oct 2026 04:00";
            var rightText = AssessmentPdf.ComplimentsLine + ". Copyright sqldba.org and Adrian Sullivan";

            var script = VaPrintFooter.BuildInstallScript(longLabel, rightText);

            var containerMatch = Regex.Match(script, @"f\.style='([^']+)';");
            containerMatch.Success.Should().BeTrue();
            containerMatch.Groups[1].Value.Should().Contain("height:22px;");
            containerMatch.Groups[1].Value.Should().Contain("white-space:nowrap;");
            containerMatch.Groups[1].Value.Should().Contain("overflow:hidden;");
            script.Should().NotContain("flex-wrap");

            var spanMatches = Regex.Matches(script, @"<span\s+style=\""([^\""]+)\"">");
            spanMatches.Count.Should().Be(5);
            foreach (Match m in spanMatches)
            {
                m.Groups[1].Value.Should().Contain("white-space:nowrap");
            }

            spanMatches[2].Groups[1].Value.Should().Contain("text-overflow:ellipsis");
            spanMatches[3].Groups[1].Value.Should().Contain("flex:none");
            spanMatches[3].Groups[1].Value.Should().NotContain("text-overflow:ellipsis");
            script.Should().Contain($"<span style=\"{VaPrintFooter.DateSpanStyle}\"> \u2014 16 Oct 2026 04:00</span>");
        }

        [Fact]
        public void FindingA_Backslash_in_instance_name_is_escaped_for_javascript()
        {
            var labelWithBackslash = "SQL Vulnerability Assessment \u2014 MSI\\OLD2017, MSI\\NEW2022 \u2014 16 Oct 2026 04:00";
            var rightText = AssessmentPdf.ComplimentsLine + ". Copyright sqldba.org and Adrian Sullivan";

            var script = VaPrintFooter.BuildInstallScript(labelWithBackslash, rightText);

            // In the JS string literal, MSI\OLD2017 must be emitted as MSI\\OLD2017
            script.Should().Contain("MSI\\\\OLD2017");
            script.Should().Contain("MSI\\\\NEW2022");
        }
    }
}
