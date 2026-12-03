/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane antigravity-waves-1-7-land, gate finding MUT-05): every test source file under
/// <c>Tests/SQLTriage.Tests/Private/</c> is denied by <c>.handoff/.publicignore</c>, so none reaches the public repo.
/// Private/ compiles only under <c>-p:SQLTriagePrivate=true</c> and binds private-build types (the performance report,
/// the script updater, Engine Booster, the consultant tier). The list named the files one by one and missed
/// <c>HistoryReadReportTrendTests.cs</c>; nothing read the folder against the list.
///
/// <para><b>WHAT THIS READS, so nobody takes it for more than it is.</b> This census is structural in what it
/// enumerates: a directory listing of <c>Tests/SQLTriage.Tests/Private/**/*.cs</c> from the file system, so a new file
/// is checked with no edit here. It reads <c>.handoff/.publicignore</c> as rule lines (comments and blank lines
/// dropped) and matches each with <see cref="PaidConfigsNeverShipTests.PublicIgnoreCovers"/>, the one shared model of
/// how publish-public.ps1 applies a line: a file's own line, a folder line above it, or a <c>*</c> line. It reads no
/// code text. What it cannot see: a file that is not <c>*.cs</c>; a private-only test that sits outside Private/;
/// and whether publish-public.ps1 still applies the lines the way that model says.</para>
///
/// <para><b>THE PUBLIC SNAPSHOT.</b> Tests/** is allow-listed for the public repo and .handoff/ is not, so this file
/// ships while both things it reads are gone. When the Private/ folder AND the list are both absent there is nothing
/// to check and the fact returns. When only one is absent it fails: in a dev tree the list always exists
/// (publish-public.ps1 refuses to run without it), so a moved or renamed Private/ folder goes red and is not passed over.</para>
/// </summary>
public sealed class PrivateTestsPublicIgnoreCensusTests
{
    private const string PrivateFolder = "Tests/SQLTriage.Tests/Private";

    private static IReadOnlyList<string> RuleLines(string path) =>
        File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !Regex.IsMatch(l, @"^\s*#"))
            .Select(l => l.Trim())
            .ToList();

    /// <summary>The files no rule line deletes from the curated public tree, sorted.</summary>
    private static IReadOnlyList<string> Unlisted(IEnumerable<string> files, IReadOnlyList<string> rules) =>
        files.Where(f => !rules.Any(r => PaidConfigsNeverShipTests.PublicIgnoreCovers(r, f)))
             .OrderBy(f => f, StringComparer.Ordinal)
             .ToList();

    [Fact]
    public void Every_private_test_file_is_denied_by_the_public_ignore_list()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var folder = Path.Combine(root, "Tests", "SQLTriage.Tests", "Private");
        var ignorePath = Path.Combine(root, ".handoff", ".publicignore");

        // The public snapshot: both are deleted there. See the class remarks.
        if (!Directory.Exists(folder) && !File.Exists(ignorePath)) return;

        Assert.True(File.Exists(ignorePath),
            PrivateFolder + " exists but .handoff/.publicignore does not: nothing denies the private tests.");
        Assert.True(Directory.Exists(folder),
            ".handoff/.publicignore exists but " + PrivateFolder + " does not. If the private tests moved, point this "
            + "census at their new folder; it must not pass over a folder it can no longer find.");

        var files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .ToList();
        Assert.True(files.Count > 0, PrivateFolder + " holds no *.cs file; the enumerator is broken or the folder moved.");

        var rules = RuleLines(ignorePath);
        Assert.True(rules.Count > 0, ".handoff/.publicignore parsed to no rule line; its absence of a rule means nothing.");

        var unlisted = Unlisted(files, rules);
        Assert.True(unlisted.Count == 0,
            "Private test files that no .handoff/.publicignore line denies (each would reach the public repo, where it "
            + "does not compile): " + string.Join(", ", unlisted)
            + ". Add a line for each, or one folder line " + PrivateFolder + "/.");
    }

    /// <summary>
    /// The matcher's own control, on rule lines and paths held in memory: a file is listed by its own line or by a
    /// folder line, and by nothing looser. Without it a matcher that says yes to everything reads as a full list.
    /// </summary>
    [Fact]
    public void A_file_is_listed_by_its_own_line_or_a_folder_line_and_by_nothing_looser()
    {
        var files = new[] { PrivateFolder + "/Listed.cs", PrivateFolder + "/Missed.cs", PrivateFolder + "/Sub/Deep.cs" };

        var byName = new[] { PrivateFolder + "/Listed.cs", "Tests/SQLTriage.Tests/Gated/", "Missed.cs", PrivateFolder + "/Miss" };
        Assert.Equal(
            new[] { PrivateFolder + "/Missed.cs", PrivateFolder + "/Sub/Deep.cs" },
            Unlisted(files, byName).ToArray());

        var byFolder = new[] { PrivateFolder + "/" };
        Assert.Empty(Unlisted(files, byFolder));

        Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal).ToArray(), Unlisted(files, Array.Empty<string>()).ToArray());
    }
}
