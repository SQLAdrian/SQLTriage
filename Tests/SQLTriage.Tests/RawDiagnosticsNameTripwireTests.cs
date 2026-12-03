/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// One name for the page (lane service-first-u8-stage2b, ruling R7, critics A-14/C-11): no user-visible
    /// "Raw Diagnostics" in any .razor file; the page, its title and every link say "Full Diagnostics". Log prefixes,
    /// journal labels, class and file names keep their names.
    /// ⚠ THIS IS A TRIPWIRE, NOT THE GUARANTEE: it scans CHARACTERS. It removes @* *@, &lt;!-- --&gt;, /* */ and // to end
    /// of line (comments) and then looks for the phrase case-insensitively, so a phrase split across a line break, or
    /// built from pieces at run time, walks past it. Liveness: it reads at least 100 .razor files and finds
    /// "Full Diagnostics" in Components/Layout/NavMenu.razor.
    /// </summary>
    public class RawDiagnosticsNameTripwireTests
    {
        private readonly ITestOutputHelper _out;
        public RawDiagnosticsNameTripwireTests(ITestOutputHelper output) => _out = output;

        internal static string StripComments(string text)
        {
            var t = Regex.Replace(text, @"@\*.*?\*@", "", RegexOptions.Singleline);
            t = Regex.Replace(t, @"<!--.*?-->", "", RegexOptions.Singleline);
            t = Regex.Replace(t, @"/\*.*?\*/", "", RegexOptions.Singleline);
            t = Regex.Replace(t, @"//[^\r\n]*", "");
            return t;
        }

        [Fact]
        public void No_razor_markup_says_Raw_Diagnostics()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var files = Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories)
                .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(p => p is "bin" or "obj" or ".git" or "node_modules"))
                .ToList();
            _out.WriteLine($"{files.Count} .razor files read");
            files.Count.Should().BeGreaterThanOrEqualTo(100, "liveness: the scan reads the tree");

            var nav = files.Single(f => f.Replace('\\', '/').EndsWith("Components/Layout/NavMenu.razor", StringComparison.Ordinal));
            StripComments(File.ReadAllText(nav)).Should().Contain("Full Diagnostics", "liveness: the scan sees the page's real name");

            var offenders = files
                .Where(f => StripComments(File.ReadAllText(f)).Contains("raw diagnostics", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(root, f)).ToList();
            offenders.Should().BeEmpty("the page is Full Diagnostics everywhere a user reads it");
        }

        [Fact]
        public void The_stripper_removes_the_four_comment_shapes()
        {
            StripComments("a @* Raw Diagnostics *@ b <!-- Raw Diagnostics --> c /* Raw Diagnostics */ d // Raw Diagnostics\ne")
                .Should().NotContainEquivalentOf("raw diagnostics");
            StripComments("<h1>Raw Diagnostics</h1>").Should().Contain("Raw Diagnostics");
        }
    }
}
