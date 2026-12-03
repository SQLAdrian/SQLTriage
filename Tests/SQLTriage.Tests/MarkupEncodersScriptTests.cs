/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Diagnostics;
using System.IO;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Runs <c>Tests/SQLTriage.Tests/Scripts/markupEncoders.test.js</c> under Node (lane bundle-code-hotspots-and-plan-viewer,
    /// invariant I1). That script cuts the REAL <c>escHtml</c> (<c>wwwroot/scripts/queryPlanV2.js</c>) and <c>esc</c>
    /// (<c>wwwroot/scripts/environmentView.js</c>) declarations out of the shipped files and proves they encode
    /// &amp; &lt; &gt; " ' and keep their input rules (escHtml(null) is '', esc(0) is ''). <c>MarkupSinkCensusTests</c>
    /// passes any operand spelled escHtml(...) / esc(...), so this is what makes that trust earned. The script also
    /// cuts <c>rowEstimateMismatch</c> (<c>queryPlanV2.js</c>, G3) and proves the edge colour compares actual rows with
    /// estimated rows x estimated executions.
    ///
    /// <para>node missing from PATH FAILS this test (never a skip: a skip is a silent green). The child runs through
    /// <see cref="BoundedProcess.RunOrFail"/> with a 60 s bound, as <see cref="CodeHotspotsTreemapScriptTests"/> does.</para>
    /// </summary>
    public class MarkupEncodersScriptTests
    {
        private readonly ITestOutputHelper _out;

        public MarkupEncodersScriptTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void The_markup_encoder_script_passes_under_node()
        {
            var script = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Scripts", "markupEncoders.test.js");
            Assert.True(File.Exists(script), "the encoder test script is missing: " + script);

            var node = CodeHotspotsTreemapScriptTests.FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node");
            Assert.True(node is not null,
                "node not found on PATH. This test runs the encoder test under Node and must not pass without it.");

            var psi = new ProcessStartInfo(node!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script)!,
            };
            psi.ArgumentList.Add(script);

            var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(60), "node markupEncoders.test.js");
            _out.WriteLine(run.Output);
            Assert.True(run.ExitCode == 0,
                "markupEncoders.test.js exited " + run.ExitCode + ". Its FAIL lines:" + Environment.NewLine + run.Output);
        }
    }
}
