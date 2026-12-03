/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// A scan of razor TEXT is a TRIPWIRE, NOT THE GUARANTEE; the guarantee is the desk's live page-text read (lane drilldown-text-defects).
/// It catches only a one-line <c>&lt;tag ...&gt; @expr</c>; it does NOT see whitespace stripped next to <c>@if</c>/<c>@foreach</c>,
/// trailing whitespace, or a tag split over lines.
/// </summary>
// A scan of razor TEXT is a TRIPWIRE, NOT THE GUARANTEE; the guarantee is the desk's live page-text read (lane drilldown-text-defects).
// It catches only a one-line `<tag ...> @expr`; it does NOT see whitespace stripped next to `@if`/`@foreach`, trailing whitespace, or a tag split over lines.
public sealed class RazorLeadingSpaceCensusTests
{
    private static readonly Regex LeadingSpaceBeforeExpr =
        new(@"<(span|strong|em|b|a|p|li|td|small|div)\b[^>]*>[ ]+@[A-Za-z(]", RegexOptions.Compiled);

    private static readonly string[] ScanRoots = { "Pages", "Components" };

    private sealed record Exemption(string RelativePath, string TagPrefix, string Reason);

    private static readonly Exemption[] ReviewedExemptions =
    {
        new(
            "Components/Layout/NavMenu.razor",
            "<span class=\"nav-link-text\"> @",
            "Another lane holds Components/Layout/NavMenu.razor; the icon is a separate span, so the lost space is not visible."),
    };

    private static bool IsBuildOutput(DirectoryInfo repoRoot, string fullPath)
    {
        var rel = Path.GetRelativePath(repoRoot.FullName, fullPath);
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> RazorFiles(DirectoryInfo repoRoot)
    {
        var files = new List<string>();
        foreach (var relRoot in ScanRoots)
        {
            var dir = Path.Combine(repoRoot.FullName, relRoot);
            if (!Directory.Exists(dir)) continue;
            files.AddRange(Directory
                .EnumerateFiles(dir, "*.razor", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(repoRoot, f)));
        }
        return files.OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void No_razor_element_starts_with_a_dropped_leading_space_before_an_expression()
    {
        var root = RawPassedScan.RepoRoot();
        var files = RazorFiles(root);
        files.Count.Should().BeGreaterThanOrEqualTo(100,
            "liveness: Pages/ and Components/ hold at least 100 .razor files; a scan that finds nothing must go red");

        var offenders = new List<string>();
        var usedExemptions = new HashSet<int>();

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in LeadingSpaceBeforeExpr.Matches(lines[i]))
                {
                    var exempted = false;
                    for (var e = 0; e < ReviewedExemptions.Length; e++)
                    {
                        if (!usedExemptions.Contains(e)
                            && string.Equals(ReviewedExemptions[e].RelativePath, rel, StringComparison.Ordinal)
                            && match.Value.StartsWith(ReviewedExemptions[e].TagPrefix, StringComparison.Ordinal))
                        {
                            usedExemptions.Add(e);
                            exempted = true;
                            break;
                        }
                    }

                    if (!exempted)
                    {
                        offenders.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
                    }
                }
            }
        }

        offenders.Should().BeEmpty(
            "Razor drops leading whitespace inside an element before @expr (INV-1); put the space inside the C# expression instead:\n"
            + string.Join("\n", offenders));
    }
}
