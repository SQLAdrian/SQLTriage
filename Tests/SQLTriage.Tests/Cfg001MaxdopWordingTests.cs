/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// W5-15 (INFO; lane antigravity-waves-1-7-land, A2 wave 1 tail). The built-in fallback check CFG001 (used only when
/// ruleset.json is absent) flags MAXDOP above 8. From SQL Server 2016 Microsoft's table allows up to 16 when a NUMA node
/// has more than 16 logical processors, so the check's WORDS are version-aware: the message is chosen by
/// ProductMajorVersion (13 = SQL Server 2016). The predicate is unchanged (text only, ruling W1R4).
///
/// <para>TRIPWIRE, not a guarantee: this scans the CHARACTERS of the one source line that declares CFG001. RED on the
/// base (7618e0b8): the line said "MAXDOP may not be optimal" for every version.</para>
/// </summary>
public sealed class Cfg001MaxdopWordingTests
{
    private static string Cfg001Line()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "SqlAssessmentService.cs");
        var lines = File.ReadLines(path).Where(l => l.Contains("CheckId = \"CFG001\"", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count == 1, $"expected one line declaring CFG001 in {path}, found {lines.Count}");
        return lines[0];
    }

    [Fact]
    public void The_message_is_chosen_by_the_server_version_tripwire()
    {
        var line = Cfg001Line();
        Assert.Contains("SERVERPROPERTY('ProductMajorVersion')", line);
        Assert.Contains(">= 13", line);
        Assert.Contains("SQL Server 2016 and later", line);
        Assert.Contains("more than 16 logical processors", line);
        Assert.DoesNotContain("MAXDOP may not be optimal", line);
        Assert.DoesNotContain("MAXDOP not set optimally", line);
    }

    [Fact]
    public void The_predicate_is_the_one_it_was_tripwire()
    {
        var line = Cfg001Line();
        Assert.Contains("WHERE name = 'max degree of parallelism' AND value_in_use > 8", line);
        Assert.Contains("CAST(value_in_use AS VARCHAR) AS TargetName", line);
    }
}
