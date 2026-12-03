/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT: no tracked file in this repo cites <c>buildprofile.targets</c> by line number, in a
/// comment or in a string. That file changes often, and 13 of 14 such cites had gone stale by
/// 2026-11-03. A cite names the target or item instead, because a name does not move.
///
/// <para><b>SCOPE AND HONESTY: this class is a tripwire on text.</b> Its file list is structural
/// (<c>git ls-files</c>, so an untracked note in a dev checkout cannot turn it red). Its check is a
/// line-by-line character regex scan, NOT a structural guarantee: a cite split across two lines, or
/// one written as <c>line 170 of</c> that file, stays green. This file is scanned too, with no
/// exclusion: the regex source has a backslash before the dot so it cannot match itself, its samples
/// are built by concatenation, and its comments write the shape with a placeholder for the digits.</para>
/// </summary>
public sealed class BuildProfileTargetsLineCiteTripwireTests
{
    private static readonly Regex CiteLine = new(@"buildprofile\.targets:\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".ps1", ".targets", ".props", ".csproj", ".md", ".yml", ".yaml", ".iss", ".sh", ".py",
    };

    private const string PublicIgnoreList = ".handoff/.publicignore";

    private const string TargetsName = "buildprofile.targets";

    [Fact]
    public void No_tracked_file_cites_buildprofile_targets_by_line()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var scanned = 0;
        var hits = new List<string>();

        foreach (var relative in TrackedFilesInScope(root))
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                continue; // Listed by git and deleted in this worktree: there is nothing left to cite.

            scanned++;
            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (HoldsLineCite(line))
                    hits.Add($"{relative}:{number}: {line.Trim()}");
            }
        }

        Assert.True(scanned > 0, "The tripwire read no file, so it proves nothing.");
        Assert.True(hits.Count == 0,
            "Name the target or item in " + TargetsName + ", not a line number. A line number goes stale:" + Environment.NewLine
            + string.Join(Environment.NewLine, hits));
    }

    /// <summary>This file: its negative samples hold a product-csproj line cite on purpose.</summary>
    private const string ThisFile = "Tests/SQLTriage.Tests/BuildProfileTargetsLineCiteTripwireTests.cs";

    /// <summary>
    /// TRIPWIRE ON TEXT (not a structural guarantee): no tracked file cites the product csproj by line
    /// number. Three such cites in the workflows had gone stale by 2026-12-02 (lane
    /// bundle-community-public-download, gate F6), and the class was repo-wide (ruling R1-L1: product and
    /// test comments and the installer script). A cite names the element instead. The file list is
    /// structural (<c>git ls-files</c>, every tracked file, binary files skipped by a NUL byte in their
    /// first 8000 bytes); the check is a line-by-line character regex, so a cite split across two lines
    /// stays green. Only this file is excluded: its negative samples hold such a cite on purpose.
    /// </summary>
    [Fact]
    public void No_tracked_file_cites_the_product_csproj_by_line()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var cite = new Regex("SQLTriage" + @"\.csproj:\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var scanned = 0;
        var hits = new List<string>();
        foreach (var relative in TrackedFiles(root))
        {
            if (string.Equals(relative, ThisFile, StringComparison.Ordinal)) continue;
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path) || IsBinary(path)) continue;
            scanned++;
            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (cite.IsMatch(line))
                    hits.Add($"{relative}:{number}: {line.Trim()}");
            }
        }

        Assert.True(scanned > 0, "The tripwire read no file, so it proves nothing.");
        Assert.True(hits.Count == 0,
            "Name the element in SQLTriage.csproj, not a line number. A line number goes stale:" + Environment.NewLine
            + string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// TRIPWIRE ON TEXT (not a structural guarantee; lane bundle-community-public-download gate F7, 2026-12-02): a
    /// <c>.cs</c> or <c>.razor</c> comment line that names the WebView.Wpf package and says how it is versioned says
    /// what SQLTriage.csproj says. The pin is read from the csproj as XML (structure); the comments are matched line by
    /// line as characters, so a claim split across two lines stays green. A line with the verb "floats" is red while the
    /// pin holds no wildcard; a line with the verb "pins" is red unless the last version in a <c>c</c> element on it
    /// equals the pin. Only this file is excluded (its own text names the package and both verbs).
    /// </summary>
    [Fact]
    public void A_comment_naming_the_WebView_Wpf_reference_states_the_csproj_pin()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        const string Package = "Microsoft.AspNetCore.Components.WebView.Wpf";
        var csproj = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SQLTriage.csproj"));
        var pins = csproj.Descendants()
            .Where(e => e.Name.LocalName == "PackageReference"
                        && string.Equals((string?)e.Attribute("Include"), Package, StringComparison.OrdinalIgnoreCase))
            .Select(e => (string?)e.Attribute("Version"))
            .ToList();
        Assert.True(pins.Count == 1 && !string.IsNullOrEmpty(pins[0]),
            $"SQLTriage.csproj has {pins.Count} PackageReference element(s) for {Package}; expected one, with a Version");
        var pin = pins[0]!;

        var verb = new Regex(@"\b(floats|pins)\b", RegexOptions.CultureInvariant);
        var version = new Regex(@"<c>(\d[^<]*)</c>", RegexOptions.CultureInvariant);
        var scanned = 0;
        var hits = new List<string>();
        foreach (var relative in TrackedFiles(root))
        {
            if (string.Equals(relative, ThisFile, StringComparison.Ordinal)) continue;
            var ext = Path.GetExtension(relative);
            if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".razor", StringComparison.OrdinalIgnoreCase)) continue;
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            scanned++;
            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (!line.Contains("WebView.Wpf", StringComparison.Ordinal)) continue;
                var said = verb.Match(line);
                if (!said.Success) continue;
                var versions = version.Matches(line);
                var stated = versions.Count > 0 ? versions[versions.Count - 1].Groups[1].Value : "";
                var holds = said.Groups[1].Value == "pins" ? stated == pin : pin.Contains('*');
                if (!holds)
                    hits.Add($"{relative}:{number}: {line.Trim()}");
            }
        }

        Assert.True(scanned > 0, "The tripwire read no file, so it proves nothing.");
        Assert.True(hits.Count == 0,
            $"SQLTriage.csproj pins {Package} at {pin}; these comments say otherwise:" + Environment.NewLine
            + string.Join(Environment.NewLine, hits));
    }

    internal static bool IsBinary(string path)
    {
        var buffer = new byte[8000];
        using var stream = File.OpenRead(path);
        var read = stream.Read(buffer, 0, buffer.Length);
        return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
    }

    [Theory]
    [InlineData(TargetsName + ":" + "170")]
    [InlineData(TargetsName + ":" + "170-171")]
    [InlineData("see <c>" + TargetsName + ":" + "220</c>.")]
    [InlineData("\"Full profile only - " + TargetsName + ":" + "170-171 \"")]
    public void The_matcher_flags_a_planted_cite(string line)
    {
        Assert.True(HoldsLineCite(line), "Expected a line cite in: " + line);
    }

    [Theory]
    [InlineData(TargetsName + ": <Compile Remove=\"x\" />")]
    [InlineData("the RiskReport Compile Remove in " + TargetsName + ".")]
    [InlineData("Sdk.Razor.CurrentVersion.targets:320")]
    [InlineData("SQLTriage.csproj:361")]
    public void The_matcher_leaves_a_name_with_no_line_number_alone(string line)
    {
        Assert.False(HoldsLineCite(line), "Expected no line cite in: " + line);
    }

    private static bool HoldsLineCite(string line) => CiteLine.IsMatch(line);

    /// <summary>Tracked files in the scanned types, as repo-relative paths with forward slashes. If git
    /// cannot run, this throws: a guard that cannot enumerate must not pass.</summary>
    private static List<string> TrackedFilesInScope(string root) =>
        TrackedFiles(root)
            .Where(f => string.Equals(f, PublicIgnoreList, StringComparison.Ordinal)
                        || ScannedExtensions.Contains(Path.GetExtension(f)))
            .ToList();

    /// <summary>Every tracked file, repo-relative with forward slashes. If git cannot run, this throws.</summary>
    internal static List<string> TrackedFiles(string root)
    {
        var psi = new ProcessStartInfo("git", "ls-files -z")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var git = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(120), "git ls-files");
        if (git.ExitCode != 0)
            throw new InvalidOperationException($"git ls-files exited {git.ExitCode} in {root}: {git.Stderr}");

        return git.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}
