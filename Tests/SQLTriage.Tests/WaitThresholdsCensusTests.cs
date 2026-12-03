/* In the name of God, the Merciful, the Compassionate */

// INV-4 of lane live-wait-stats: every threshold the wait page uses names its source. This census enumerates the ONE
// threshold table (WaitThresholds.Rows, a real enumerator over the declared rows, not a text scan) and goes red when a
// row has no source, when a heuristic row does not say "SQLTriage heuristic", or when a sourced row has no URL or
// file:line. A cited file:line must exist in this repository and be long enough to hold the line.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;

namespace SQLTriage.Tests;

public class WaitThresholdsCensusTests
{
    private static readonly Regex FileLine = new(@"(?<file>[A-Za-z0-9_./-]+\.[A-Za-z]+):(?<line>\d+)", RegexOptions.Compiled);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SQLTriage.sln"))) return dir.FullName;
        throw new InvalidOperationException("SQLTriage.sln not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Every_threshold_row_names_its_source()
    {
        Assert.NotEmpty(WaitThresholds.Rows);
        foreach (var t in WaitThresholds.Rows)
        {
            Assert.False(string.IsNullOrWhiteSpace(t.SourceText), t.Family + " has no source text");
            Assert.False(string.IsNullOrWhiteSpace(t.SourceRef), t.Family + " has no source URL or file:line");
            Assert.False(string.IsNullOrWhiteSpace(t.ThresholdText), t.Family + " has no threshold text");
            if (t.IsHeuristic)
                Assert.True(t.SourceText.Contains(WaitThresholds.Heuristic, StringComparison.Ordinal),
                    t.Family + " is a heuristic and must say \"SQLTriage heuristic\"");
            else
                Assert.True(t.SourceRef.Contains("https://", StringComparison.Ordinal) || FileLine.IsMatch(t.SourceRef),
                    t.Family + " is sourced and needs a URL or a file:line: " + t.SourceRef);
        }
    }

    [Fact]
    public void Every_cited_file_line_exists_in_the_repository()
    {
        var root = RepoRoot();
        var cites = WaitThresholds.Rows.SelectMany(t => FileLine.Matches(t.SourceRef).Cast<Match>()).ToList();
        Assert.NotEmpty(cites);
        foreach (var m in cites)
        {
            var path = Path.Combine(root, m.Groups["file"].Value.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), "cited file is missing: " + m.Value);
            var line = int.Parse(m.Groups["line"].Value);
            Assert.True(File.ReadLines(path).Skip(line - 1).Any(), "cited line is past the end of the file: " + m.Value);
        }
    }

    [Fact]
    public void The_families_are_the_briefs_nine_and_only_load_is_context()
    {
        var families = WaitThresholds.Rows.Select(t => t.Family).Distinct().ToArray();
        Assert.Equal(new[]
        {
            "Load", "CPU pressure", "Log writes", "Data file I/O", "Parallelism", "Memory grants", "Locking",
            "Network / client", "External calls",
        }, families);
        Assert.Equal(new[] { "Load" }, WaitThresholds.Rows.Where(t => t.IsContext).Select(t => t.Family).ToArray());
    }

    [Fact]
    public void Threshold_wording_keeps_the_voice_rules()
    {
        foreach (var t in WaitThresholds.Rows)
            foreach (var text in new[] { t.ThresholdText, t.SourceText })
            {
                Assert.DoesNotContain("—", text);
                Assert.DoesNotMatch(@"(?i)\bbut\b", text);
            }
    }
}
