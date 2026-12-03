/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using SQLTriage.Data.Services.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (INV-U5b-1, lane service-first-U5b): <b>no paid config file exists as plaintext in the
/// public tree, in any build output or in any install payload; each is readable only from a bundle.</b>
///
/// <para>The SET is <see cref="EditionContent.PaidConfigPaths"/>, the one paid config list
/// (<c>Config/paid-config-files.txt</c>, embedded in the product). This class iterates it and never names
/// a paid file itself, so a fifth name added to that list is checked here with no edit to this file. The
/// count of the list is pinned elsewhere: <c>PaidConfigListParseTests.Embedded_list_has_four_entries</c>.</para>
///
/// <para>Each name has four control points: a csproj <c>Content Remove</c>, a csproj <c>None Remove</c>, a
/// <c>.handoff/.publicignore</c> rule and a <c>$forbidden</c> pattern in
/// <c>scripts/verify-community-build.ps1</c>. The first three are read STRUCTURALLY (the csproj as an XML item
/// tree; the two rule files as rule lines, matched with the semantics of the tool that applies them). The
/// fourth is a TRIPWIRE, not a guarantee: see <see cref="Each_paid_config_is_forbidden_in_community_output"/>.</para>
///
/// <para>.handoff/ IS DEV-ONLY, BUT THIS FILE IS NOT: Tests/** is allow-listed for the public snapshot, where
/// <see cref="Each_paid_config_is_removed_and_denied"/> goes red (fail closed), because it reads .handoff/.publicignore
/// and .handoff/.publicallow, as CommunityAssemblyGatedNeedleCensusTests does. Before the next publish-public, deny this
/// class in .handoff/.publicignore or give it the verifier's public-tree skip.</para>
/// </summary>
public sealed class PaidConfigsNeverShipTests
{
    private readonly ITestOutputHelper _out;
    public PaidConfigsNeverShipTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot() => FrkContractTests.RepoRoot();

    /// <summary>The paid paths as the csproj and the rule files spell them: "Config/&lt;name&gt;".</summary>
    private static IReadOnlyList<string> PaidPaths()
    {
        var paths = EditionContent.PaidConfigPaths.Keys.ToList();
        paths.Should().NotBeEmpty("the paid config list must parse to at least one name, or every check below is vacuous");
        return paths;
    }

    // ── csproj, read as an MSBuild item tree ──────────────────────────────────────────────────────

    /// <summary>
    /// Every item of <paramref name="itemType"/> carrying <paramref name="attribute"/> in SQLTriage.csproj, with
    /// whether it applies in EVERY build (neither the item nor its ItemGroup has a Condition). A conditioned
    /// Remove covers only the builds its condition selects, so it does not count as covering.
    /// </summary>
    private static IEnumerable<(string Pattern, bool Unconditional)> CsprojItems(string itemType, string attribute)
    {
        var doc = XDocument.Load(Path.Combine(RepoRoot(), "SQLTriage.csproj"));
        foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == itemType))
        {
            var value = item.Attribute(attribute)?.Value;
            if (string.IsNullOrWhiteSpace(value)) continue;
            var group = item.Parent;
            bool unconditional = item.Attribute("Condition") is null
                                 && (group is null || group.Name.LocalName != "ItemGroup" || group.Attribute("Condition") is null);
            foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                yield return (part, unconditional);
        }
    }

    /// <summary>MSBuild wildcard semantics over a project-relative path: <c>**</c> any depth, <c>*</c> within one
    /// segment, <c>?</c> one character; either slash is a separator; case-insensitive (Windows).</summary>
    internal static bool MsBuildCovers(string pattern, string path)
    {
        string Norm(string s) => s.Replace('/', '\\');
        var rx = Regex.Escape(Norm(pattern))
            .Replace(@"\*\*\\", "<<ANYDIR>>")
            .Replace(@"\*\*", "<<ANY>>")
            .Replace(@"\*", @"[^\\]*")
            .Replace(@"\?", @"[^\\]")
            .Replace("<<ANYDIR>>", @"(?:.*\\)?")
            .Replace("<<ANY>>", ".*");
        return Regex.IsMatch(Norm(path), "^" + rx + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // ── .publicignore, with the semantics publish-public.ps1 applies ──────────────────────────────

    private static IReadOnlyList<string> RuleLines(string file) =>
        File.ReadAllLines(Path.Combine(RepoRoot(), ".handoff", file))
            .Where(l => !string.IsNullOrWhiteSpace(l) && !Regex.IsMatch(l, @"^\s*#"))
            .Select(l => l.Trim())
            .ToList();

    /// <summary>
    /// Does a <c>.publicignore</c> line delete <paramref name="path"/> from the curated tree? publish-public.ps1
    /// (the loop that "Apply .publicignore"): a line containing <c>*</c> finds files whose NAME matches the line's
    /// last segment (Get-ChildItem -Filter) and deletes those whose tree-relative path, with <c>/</c> turned into
    /// <c>\</c>, is PowerShell <c>-like</c> the line; a line without <c>*</c> is a literal path from the tree root
    /// (Join-Path + Test-Path + Remove-Item -Recurse), so it deletes that file, or everything under it when it
    /// names a directory, and a bare file name covers nothing outside the root.
    /// </summary>
    internal static bool PublicIgnoreCovers(string line, string path)
    {
        var p = path.Replace('\\', '/');
        if (line.Contains('*'))
        {
            var lastSegment = line.Split('/').Last();
            var fileName = p.Split('/').Last();
            return PsLike(fileName, lastSegment) && PsLike(p.Replace('/', '\\'), line.Replace('/', '\\'));
        }
        var literal = line.Replace('\\', '/').TrimEnd('/');
        return string.Equals(p, literal, StringComparison.OrdinalIgnoreCase)
               || p.StartsWith(literal + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>PowerShell <c>-like</c>: <c>*</c> any run of characters (separators included), <c>?</c> one
    /// character, case-insensitive. (Bracket ranges are not used by any rule line and are not modelled.)</summary>
    internal static bool PsLike(string value, string pattern)
    {
        var rx = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(value, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    /// <summary>The <c>.publicallow</c> glob semantics of scripts/verify-public-tree.ps1 (ConvertTo-GlobRegex):
    /// forward slashes, <c>**/</c> zero or more directories, <c>**</c> anything, <c>*</c> within a segment,
    /// <c>?</c> one character, case-insensitive.</summary>
    internal static bool PublicAllowCovers(string glob, string path)
    {
        var rx = Regex.Escape(glob)
            .Replace(@"\*\*/", "<<ANYDIR>>")
            .Replace(@"\*\*", "<<ANY>>")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]")
            .Replace("<<ANYDIR>>", "(?:.*/)?")
            .Replace("<<ANY>>", ".*");
        return Regex.IsMatch(path.Replace('\\', '/'), "^" + rx + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // ── the tests ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Each_paid_config_is_removed_and_denied()
    {
        var contentRemoves = CsprojItems("Content", "Remove").ToList();
        var noneRemoves = CsprojItems("None", "Remove").ToList();
        var ignoreRules = RuleLines(".publicignore");
        var allowRules = RuleLines(".publicallow");
        contentRemoves.Should().NotBeEmpty("the csproj item tree must parse before its absence means anything");
        ignoreRules.Should().NotBeEmpty("the .publicignore rule lines must parse before their absence means anything");
        allowRules.Should().NotBeEmpty("the .publicallow rule lines must parse before their absence means anything");

        var failures = new List<string>();
        foreach (var path in PaidPaths())
        {
            var csprojPath = path.Replace('/', '\\');
            if (!contentRemoves.Any(i => i.Unconditional && MsBuildCovers(i.Pattern, csprojPath)))
                failures.Add($"{path}: no unconditional <Content Remove> in SQLTriage.csproj covers it (it would ship in the payload)");
            if (!noneRemoves.Any(i => i.Unconditional && MsBuildCovers(i.Pattern, csprojPath)))
                failures.Add($"{path}: no unconditional <None Remove> in SQLTriage.csproj covers it");
            var ignoring = ignoreRules.Where(r => PublicIgnoreCovers(r, path)).ToList();
            if (ignoring.Count == 0)
                failures.Add($"{path}: no .handoff/.publicignore rule deletes it from the curated public tree");
            var allowing = allowRules.Where(r => PublicAllowCovers(r, path)).ToList();
            if (allowing.Count > 0)
                failures.Add($"{path}: .handoff/.publicallow allow-lists it ({string.Join(", ", allowing)})");
            _out.WriteLine($"{path}: publicignore [{string.Join(", ", ignoring)}]; publicallow [{string.Join(", ", allowing)}]");
        }

        failures.Should().BeEmpty("every paid config file needs every denial (INV-U5b-1). Failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void No_payload_update_for_a_paid_config()
    {
        var updates = CsprojItems("Content", "Update").ToList();
        updates.Should().NotBeEmpty("the csproj declares Content Update items (version.json at least); none read means the item tree did not parse");

        var offenders = (from path in PaidPaths()
                         from u in updates
                         where MsBuildCovers(u.Pattern, path.Replace('/', '\\'))
                         select $"{path}: <Content Update=\"{u.Pattern}\"> puts it in the payload").ToList();

        offenders.Should().BeEmpty("a paid config file is read only from the bundle, so the payload carries no copy of it. Offenders:\n"
                                   + string.Join("\n", offenders));
    }

    /// <summary>
    /// THIS TEST IS A TRIPWIRE, NOT THE GUARANTEE, and says so because it must (CLAUDE.md generation discipline
    /// rule 2): it scans the CHARACTERS of the <c>$forbidden = @( ... )</c> array in
    /// scripts/verify-community-build.ps1 for double-quoted strings, so a reformat of that array (single quotes,
    /// a variable, a split assignment) can defeat it. The guarantee for the payload is the csproj check above;
    /// this pins the third, independent control point, the gate that scans a community publish folder.
    /// </summary>
    [Fact]
    public void Each_paid_config_is_forbidden_in_community_output()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "verify-community-build.ps1"));
        var m = Regex.Match(text, @"\$forbidden\s*=\s*@\((?<body>[^)]*)\)", RegexOptions.Singleline);
        m.Success.Should().BeTrue("scripts/verify-community-build.ps1 must declare $forbidden = @( ... )");
        var patterns = Regex.Matches(m.Groups["body"].Value, "\"(?<p>[^\"]+)\"").Select(x => x.Groups["p"].Value).ToList();
        patterns.Should().NotBeEmpty("the $forbidden array must hold at least one quoted pattern");
        _out.WriteLine("$forbidden: " + string.Join(", ", patterns));

        var missing = PaidPaths()
            .Select(p => p.Split('/').Last())
            .Where(name => !patterns.Any(pat => PsLike(name, pat)))
            .ToList();

        missing.Should().BeEmpty("every paid config file name must match a $forbidden pattern (PowerShell -like), so a "
                                 + "community publish that carries one fails the gate. Missing: " + string.Join(", ", missing));
    }
}
