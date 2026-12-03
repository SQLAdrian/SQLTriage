/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Diagnostics;
using System.IO;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Runs <c>Tests/SQLTriage.Tests/Scripts/codeHotspots.layout.test.js</c> under Node (lane
    /// code-hotspots-treemap-overflows-the-stack-on-many-tiles, 2026-11-19). That script loads the shipped
    /// <c>wwwroot/scripts/codeHotspots.js</c> and proves: the layout is a loop that finishes 100,000 tiles on a small
    /// stack (a child under <c>--stack-size=200</c>); it returns the same rectangles as the frozen recursive version
    /// (<c>codeHotspots.base-e94f9ff1.js</c>, golden cases G1-G8); render draws at most the 100 largest tiles plus one
    /// "N more" tile; non-finite values are not drawn. Before the fix a big server's objects level threw
    /// "Maximum call stack size exceeded" from about 2,900-6,000 tiles.
    ///
    /// <para>node missing from PATH FAILS this test (never a skip: a skip is a silent green). The child runs through
    /// <see cref="BoundedProcess.RunOrFail"/> with a 60 s bound.</para>
    /// </summary>
    public class CodeHotspotsTreemapScriptTests
    {
        private readonly ITestOutputHelper _out;

        public CodeHotspotsTreemapScriptTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void The_treemap_layout_script_passes_under_node()
        {
            var script = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Scripts", "codeHotspots.layout.test.js");
            Assert.True(File.Exists(script), "the layout test script is missing: " + script);

            var node = FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node");
            Assert.True(node is not null,
                "node not found on PATH. This test runs the treemap layout test under Node and must not pass without it.");

            var psi = new ProcessStartInfo(node!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script)!,
            };
            psi.ArgumentList.Add(script);

            var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(60), "node codeHotspots.layout.test.js");
            _out.WriteLine(run.Output);
            Assert.True(run.ExitCode == 0,
                "codeHotspots.layout.test.js exited " + run.ExitCode + ". Its FAIL lines:" + Environment.NewLine + run.Output);
        }

        /// <summary>The first file named <paramref name="exe"/> in a PATH folder, or null. Shared by the Node script runners
        /// (<c>MarkupEncodersScriptTests</c>, <c>QueryPlanV2LayoutScriptTests</c>): one copy, not three.</summary>
        internal static string? FindOnPath(string exe)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException)
                {
                    // A PATH entry with characters a path cannot hold names no folder; skip it.
                }
            }
            return null;
        }
    }
}
