/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT: every shipping Release publish is an UNCOMPRESSED single-file bundle.
    ///
    /// <para>Born 2026-10-12 (lane app-memory-700mb-gen2-storm). With <c>EnableCompressionInSingleFile=true</c> the
    /// single-file host cannot map an assembly from the exe, so it inflates each one it loads into private memory.
    /// On build 4507 the ReadyToRun image of SQLTriage alone inflated to 231 MB, a private block that stayed committed
    /// and resident in both the desktop window and the service, about 40 to 55 percent of the working set.</para>
    ///
    /// <para>The first test is STRUCTURAL: it reads <c>SQLTriage.csproj</c> as an XML tree. The second is a character
    /// TRIPWIRE over the build scripts, and says so.</para>
    /// </summary>
    public sealed class ReleaseBundleCompressionTests
    {
        private static string Root() => RawPassedScan.RepoRoot().FullName;

        [Fact]
        public void The_Release_property_group_sets_compression_false_and_no_element_anywhere_sets_another_value()
        {
            var path = Path.Combine(Root(), "SQLTriage.csproj");
            var doc = XDocument.Load(path);

            var all = doc.Descendants().Where(e => e.Name.LocalName == "EnableCompressionInSingleFile").ToList();

            var release = doc.Descendants()
                .Where(e => e.Name.LocalName == "PropertyGroup")
                .Where(e => Normalise((string?)e.Attribute("Condition")) == "'$(Configuration)'=='Release'")
                .ToList();
            Assert.True(release.Count > 0, $"{path} has no PropertyGroup conditioned on '$(Configuration)' == 'Release'; the invariant has nowhere to live");

            var inRelease = release.SelectMany(g => g.Elements().Where(e => e.Name.LocalName == "EnableCompressionInSingleFile")).ToList();
            Assert.True(inRelease.Count == 1,
                $"the Release PropertyGroup must set EnableCompressionInSingleFile exactly once (found {inRelease.Count}); absent means the SDK default, which is not a decision anyone can read");
            Assert.Equal("false", inRelease[0].Value.Trim().ToLowerInvariant());

            var other = all.Where(e => !string.Equals(e.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                .Select(e => $"line {((System.Xml.IXmlLineInfo)e).LineNumber}: <{e.Name.LocalName}>{e.Value}</{e.Name.LocalName}>")
                .ToList();
            Assert.True(other.Count == 0,
                "every EnableCompressionInSingleFile element in SQLTriage.csproj must be false (a compressed bundle inflates each loaded assembly into private memory):\n" + string.Join("\n", other));
        }

        /// <summary>
        /// A TRIPWIRE, NOT THE GUARANTEE: it scans the CHARACTERS of the build and publish scripts (.bat, .cmd, .ps1,
        /// .sh, .yml, .targets, .props outside Tests/, bin/ and obj/) for a property or switch that turns single-file
        /// compression on. A value assembled at run time, or passed by a caller, passes it. It also pins
        /// <c>build-self-contained.bat</c> (listed in <c>.handoff/.publicallow</c>, so it ships publicly) to pass
        /// <c>false</c> explicitly.
        /// </summary>
        [Fact]
        public void Tripwire_no_build_script_turns_single_file_compression_on()
        {
            var root = Root();
            var skip = new[] { "bin", "obj", "Tests", ".git", "node_modules", ".vs" };
            var exts = new[] { ".bat", ".cmd", ".ps1", ".sh", ".yml", ".yaml", ".targets", ".props" };
            var on = new Regex(@"EnableCompressionInSingleFile\s*(=|>)\s*(\$?true)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(f => exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(seg => skip.Contains(seg, StringComparer.OrdinalIgnoreCase)))
                .ToList();
            Assert.True(files.Count > 20, $"the scan found only {files.Count} script files under {root}; it would pass over nothing");

            var offenders = files
                .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
                .Where(x => on.IsMatch(x.line))
                .Select(x => $"{Path.GetRelativePath(root, x.f)}:{x.i + 1}: {x.line.Trim()}")
                .ToList();
            Assert.True(offenders.Count == 0, "a build script turns single-file compression on:\n" + string.Join("\n", offenders));

            var bat = File.ReadAllText(Path.Combine(root, "build-self-contained.bat"));
            Assert.Contains("-p:EnableCompressionInSingleFile=false", bat);
        }

        private static string Normalise(string? condition) => Regex.Replace(condition ?? "", @"\s+", "");
    }
}
