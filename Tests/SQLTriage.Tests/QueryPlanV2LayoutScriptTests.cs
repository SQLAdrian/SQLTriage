/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Diagnostics;
using System.IO;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Runs <c>Tests/SQLTriage.Tests/Scripts/queryPlanV2.layout.test.js</c> under Node (lane bundle-code-hotspots-and-plan-viewer,
    /// invariant I4). That script loads the shipped <c>wwwroot/scripts/queryPlanV2.js</c> through its test seams and proves:
    /// the plan-tree layout, the subtree shift and the collapse toggle's descendant walk are loops (a 5,000-level chain on a
    /// child under <c>--stack-size=200</c>, where the frozen recursive version, <c>queryPlanV2.base-19f55304.js</c>, fails);
    /// they give IDENTICAL positions to that recursive version (one node, a chain, a wide node, 50 seeded random trees, a
    /// node under two parents); and a child map with a cycle throws an Error from every walk instead of hanging.
    ///
    /// <para>node missing from PATH FAILS this test (never a skip: a skip is a silent green). The child runs through
    /// <see cref="BoundedProcess.RunOrFail"/> with a 60 s bound, as <see cref="CodeHotspotsTreemapScriptTests"/> does.</para>
    /// </summary>
    public class QueryPlanV2LayoutScriptTests
    {
        private readonly ITestOutputHelper _out;

        public QueryPlanV2LayoutScriptTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void The_plan_layout_script_passes_under_node()
        {
            var script = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Scripts", "queryPlanV2.layout.test.js");
            Assert.True(File.Exists(script), "the layout test script is missing: " + script);

            var node = CodeHotspotsTreemapScriptTests.FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node");
            Assert.True(node is not null,
                "node not found on PATH. This test runs the plan layout test under Node and must not pass without it.");

            var psi = new ProcessStartInfo(node!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script)!,
            };
            psi.ArgumentList.Add(script);

            var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(60), "node queryPlanV2.layout.test.js");
            _out.WriteLine(run.Output);
            Assert.True(run.ExitCode == 0,
                "queryPlanV2.layout.test.js exited " + run.ExitCode + ". Its FAIL lines:" + Environment.NewLine + run.Output);
        }
    }
}
