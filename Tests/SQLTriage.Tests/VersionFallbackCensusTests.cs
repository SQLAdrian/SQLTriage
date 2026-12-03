/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Regression and census tests for <c>desktop-window-title-version-fallback</c>: product C#
    /// files must never fall back to a hard-coded semantic version literal (such as <c>0.79.0</c>,
    /// <c>1.0.0</c>, or <c>0.0.0</c>), and <see cref="AutoUpdateService.ReadInstalledVersion"/>
    /// reads <c>Config/version.json</c> directly when DI is not yet initialised.
    ///
    /// <para><b>TRIPWIRE:</b> scans product <c>*.cs</c> files (excluding <c>Tests/</c>, <c>bin/</c>,
    /// <c>obj/</c>) by regex <c>\?\?\s*"[0-9]+\.[0-9]+\.[0-9]+"</c>; a hard-coded version string
    /// supplied through another operator or variable would not be seen here.</para>
    /// </summary>
    public sealed class VersionFallbackCensusTests : IDisposable
    {
        private static readonly Regex FallbackVersionPattern =
            new(@"\?\?\s*""[0-9]+\.[0-9]+\.[0-9]+""", RegexOptions.Compiled);

        private readonly string _tempDir;

        public VersionFallbackCensusTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "ver-fallback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
        }

        [Fact]
        public void ProductCSharpSources_ContainNoHardcodedVersionLiteralFallbacks()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var hits = new List<string>();
            var scanned = 0;

            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (rel.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                scanned++;
                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (FallbackVersionPattern.IsMatch(lines[i]))
                        hits.Add($"{rel}:{i + 1}");
                }
            }

            Assert.True(scanned > 50, $"Expected > 50 product .cs files, scanned {scanned}.");
            Assert.True(hits.Count == 0,
                "Hardcoded semantic version fallbacks found: " + string.Join(", ", hits));
        }

        [Fact]
        public void ReadInstalledVersion_ReadsVersionJsonOrFallsBackToAssemblyVersionOrUnknown()
        {
            var configDir = Path.Combine(_tempDir, "Config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(
                Path.Combine(configDir, "version.json"),
                "{ \"version\": \"0.99.6\", \"buildNumber\": 5569 }");

            Assert.Equal("0.99.6.5569", AutoUpdateService.ReadInstalledVersion(_tempDir));

            var emptyDir = Path.Combine(_tempDir, "missing");
            Directory.CreateDirectory(emptyDir);
            var fallback = AutoUpdateService.ReadInstalledVersion(emptyDir);
            Assert.False(string.IsNullOrWhiteSpace(fallback));
            Assert.NotEqual("0.79.0", fallback);
            Assert.NotEqual("0.0.0", fallback);
        }
    }
}
