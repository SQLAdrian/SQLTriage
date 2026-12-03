/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT: no test that starts a child process can wait past its own stated bound, or call a slow exit a
/// failure of something else. So every child process a test starts is started by <see cref="BoundedProcess"/>,
/// which bounds the exit and both stream reads together and kills the tree at the bound (lane small-waitexit,
/// 2026-11-03; the 17 sites it replaced are listed in that file's header).
///
/// <para><b>STRUCTURE, SYNTAX ONLY.</b> It parses every .cs file under Tests (bin and obj excluded) with
/// Roslyn (the CheckTimeoutCensusTests pattern) and enumerates two node shapes: an invocation of
/// <c>Process.Start</c> / <c>System.Diagnostics.Process.Start</c>, and <c>new Process(...)</c>. Text in a
/// comment or a string literal is not a node, so it is never counted. It identifies the type BY NAME, with no
/// semantic model: a <c>using static System.Diagnostics.Process</c> with a bare <c>Start(...)</c>, an alias,
/// a target-typed <c>new()</c>, or a Process obtained some other way and then <c>.Start()</c>ed hides a site
/// from it.</para>
///
/// <para>Allowlist, one row: AppUserStateTypeInitRaceHarnessTests runs its own bounded protocol (a verdict
/// ceiling, an exit bound from the verdict, a tree kill and a bounded drain) and is the shape the helper was
/// cut from.</para>
/// </summary>
public sealed class ChildProcessBoundCensusTests
{
    private readonly ITestOutputHelper _out;
    public ChildProcessBoundCensusTests(ITestOutputHelper output) => _out = output;

    internal const string HelperFile = "Tests/SQLTriage.Tests/BoundedProcess.cs";

    internal static readonly IReadOnlyDictionary<string, string> Allowlist = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Tests/SQLTriage.Tests/AppUserStateTypeInitRaceHarnessTests.cs"] =
            "its own bounded runner (RunOneAttemptAsync): reads on their own tasks, WaitForExitAsync under a deadline, Kill(entireProcessTree), bounded drain",
    };

    internal sealed record Site(string File, int Line, string Code);

    private static readonly HashSet<string> ProcessTypeNames = new(StringComparer.Ordinal)
    {
        "Process", "System.Diagnostics.Process", "global::System.Diagnostics.Process",
    };

    /// <summary>Every Process.Start invocation and every new Process(...) in one source text, by name.</summary>
    internal static List<Site> Sites(string file, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var sites = new List<Site>();
        foreach (var node in root.DescendantNodes())
        {
            var isStart = node switch
            {
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma }
                    => ma.Name.Identifier.Text == "Start" && ProcessTypeNames.Contains(ma.Expression.ToString()),
                ObjectCreationExpressionSyntax oc => ProcessTypeNames.Contains(oc.Type.ToString()),
                _ => false,
            };
            if (!isStart) continue;
            var code = node.ToString().Split('\n')[0].Trim();
            sites.Add(new Site(file, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                code.Length <= 120 ? code : code.Substring(0, 120)));
        }
        return sites;
    }

    /// <summary>Every .cs file under Tests, repo-relative with forward slashes.</summary>
    private static List<(string Rel, string Full)> TestSourceFiles()
    {
        var repo = RawPassedScan.RepoRoot().FullName;
        var tests = Path.Combine(repo, "Tests");
        Assert.True(Directory.Exists(tests), "the census's haystack, the Tests folder, is not at " + tests);
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains(sep + "bin" + sep, StringComparison.OrdinalIgnoreCase)
                     && !p.Contains(sep + "obj" + sep, StringComparison.OrdinalIgnoreCase))
            .Select(p => (Rel: p.Substring(repo.Length).TrimStart('\\', '/').Replace('\\', '/'), Full: p))
            .OrderBy(p => p.Rel, StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void Every_child_process_a_test_starts_goes_through_the_bounded_helper()
    {
        var files = TestSourceFiles();
        var sites = files.SelectMany(f => Sites(f.Rel, File.ReadAllText(f.Full))).ToList();
        foreach (var s in sites) _out.WriteLine($"{s.File}:{s.Line} {s.Code}");
        _out.WriteLine($"{files.Count} files parsed, {sites.Count} process starts found");

        // The haystack before the needle: a census that parsed nothing, or could not see the helper's own
        // start, would report no offence over anything.
        Assert.True(files.Count >= 400, $"only {files.Count} test source files were found; the walk is broken");
        Assert.Contains(sites, s => s.File == HelperFile);
        foreach (var row in Allowlist.Keys)
            Assert.True(sites.Any(s => s.File == row),
                $"the allowlist row {row} matches no process start any more; delete the row.");

        var offences = sites
            .Where(s => s.File != HelperFile && !Allowlist.ContainsKey(s.File))
            .Select(s => $"{s.File}:{s.Line} {s.Code}")
            .ToList();
        Assert.True(offences.Count == 0,
            "A test starts a child process outside BoundedProcess. A synchronous ReadToEnd before WaitForExit(n), "
            + "two streams read in turn, or a WaitForExit() with no argument can wait past any bound, and an ignored "
            + "false return turns a slow exit into an ExitCode exception. Use BoundedProcess.RunOrFail(psi, bound, what):"
            + Environment.NewLine + string.Join(Environment.NewLine, offences));
    }

    // ── The enumerator, on planted source ────────────────────────────────────────────────

    [Theory]
    [InlineData("class C { void M(System.Diagnostics.ProcessStartInfo psi) { using var p = Process.Start(psi)!; var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); } }", 1)]
    [InlineData("class C { void M() { System.Diagnostics.Process.Start(\"git\", \"status\"); } }", 1)]
    [InlineData("class C { void M() { var p = new Process(); p.StartInfo.FileName = \"git\"; p.Start(); } }", 1)]
    [InlineData("class C {\n    // using var p = Process.Start(psi)!;\n    void M() { }\n}", 0)]
    [InlineData("class C { /* Process.Start(psi) */ string s = \"Process.Start(psi)\"; }", 0)]
    [InlineData("class C { void M(System.Diagnostics.ProcessStartInfo psi) { var r = BoundedProcess.RunOrFail(psi, System.TimeSpan.FromSeconds(5), \"x\"); } }", 0)]
    [InlineData("class C { void M(System.Threading.Thread t) { t.Start(); } }", 0)]
    public void The_enumerator_counts_process_starts_and_nothing_else(string source, int expected)
    {
        Assert.Equal(expected, Sites("planted.cs", source).Count);
    }
}
