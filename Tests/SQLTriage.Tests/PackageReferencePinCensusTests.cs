/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// -- lane nuget-floating-refs-drift-on-lock-regen (2026-10-21): INV-1, no floating PackageReference Version --
//
// Invariant: no PackageReference element in any *.csproj under the repository root carries a Version attribute
// or <Version> child element containing '*'.
// Why it matters: when a single package is bumped and the lock files are regenerated with --force-evaluate,
// any floating reference (such as 8.0.* or 16.*) re-resolves to whatever version NuGet currently publishes,
// dragging unrelated packages and transitive dependencies into a single-package security or bugfix bump.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests;

public sealed class PackageReferencePinCensusTests
{
    private static readonly HashSet<string> SkippedDirs =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".kilo", ".claude" };

    internal static List<string> RepoCsprojFiles(DirectoryInfo root)
    {
        var found = new List<string>();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var f in dir.EnumerateFiles("*.csproj"))
                found.Add(Path.GetRelativePath(root.FullName, f.FullName).Replace('\\', '/'));

            foreach (var sub in dir.EnumerateDirectories())
            {
                if (sub.Name.StartsWith(".", StringComparison.Ordinal) || SkippedDirs.Contains(sub.Name))
                    continue;
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (File.Exists(Path.Combine(sub.FullName, ".git")) || Directory.Exists(Path.Combine(sub.FullName, ".git")))
                    continue;
                stack.Push(sub);
            }
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    internal static List<string> FloatingPackageReferences(XDocument doc)
    {
        var offenders = new List<string>();
        foreach (var el in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "PackageReference", StringComparison.Ordinal)))
        {
            var pkg = el.Attributes()
                        .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Include", StringComparison.Ordinal)
                                          || string.Equals(a.Name.LocalName, "Update", StringComparison.Ordinal))
                        ?.Value ?? "(unknown)";

            var attrVersion = el.Attributes()
                                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Version", StringComparison.Ordinal))
                                ?.Value;
            if (attrVersion is not null && attrVersion.Contains('*', StringComparison.Ordinal))
                offenders.Add($"{pkg}={attrVersion}");

            foreach (var childVersion in el.Elements().Where(c => string.Equals(c.Name.LocalName, "Version", StringComparison.Ordinal)))
            {
                if (childVersion.Value.Contains('*', StringComparison.Ordinal))
                    offenders.Add($"{pkg}={childVersion.Value}");
            }
        }
        return offenders;
    }

    [Fact]
    public void No_csproj_declares_a_floating_PackageReference_version()
    {
        var root = RawPassedScan.RepoRoot();
        var files = RepoCsprojFiles(root);

        Assert.Contains("SQLTriage.csproj", files);
        Assert.Contains("Tests/SQLTriage.Tests/SQLTriage.Tests.csproj", files);

        var offenders = new List<string>();
        foreach (var rel in files)
        {
            var doc = XDocument.Load(Path.Combine(root.FullName, rel));
            foreach (var hit in FloatingPackageReferences(doc))
                offenders.Add($"{rel}: {hit}");
        }

        Assert.True(offenders.Count == 0,
            "Floating PackageReference Version containing '*' found (pin to the exact lock-resolved version):\n  "
            + string.Join("\n  ", offenders));
    }

    [Theory]
    [InlineData("<Project><ItemGroup><PackageReference Include='YamlDotNet' Version='16.3.0' /></ItemGroup></Project>", false)]
    [InlineData("<Project><ItemGroup><PackageReference Include='YamlDotNet' Version='16.*' /></ItemGroup></Project>", true)]
    [InlineData("<Project><ItemGroup><PackageReference Include='Serilog'><Version>4.*</Version></PackageReference></ItemGroup></Project>", true)]
    [InlineData("<Project><ItemGroup><PackageReference Include='Serilog'><Version>4.4.0</Version></PackageReference></ItemGroup></Project>", false)]
    public void Detector_flags_only_floating_PackageReference_versions(string xml, bool expectFloating)
    {
        var doc = XDocument.Parse(xml);
        Assert.Equal(expectFloating, FloatingPackageReferences(doc).Count > 0);
    }
}
