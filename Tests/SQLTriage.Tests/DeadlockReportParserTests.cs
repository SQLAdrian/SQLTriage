/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The one deadlock parser (<see cref="DeadlockReportParser"/>, extracted from DeadlockViewer.razor by lane
/// findings-name-the-object, 2026-10-14) and the deadlock alert's sentence built from it, on two REAL reports
/// (brief [C-6]); each fixture's first line records when and where it was captured:
/// <list type="bullet">
/// <item><c>Fixtures/deadlock-report-new2022-2026-10-14.xml</c>: SQL 2022, made on NEW2022 in a scratch database under a
/// scratch SQL login, so nothing personal is in it. Victim SPID 78, other SPID 133, object
/// <c>sqlt_fnto_scratch.dbo.DeadlockPair</c>, <c>currentdb="15"</c> beside <c>currentdbname</c>.</item>
/// <item><c>Fixtures/deadlock-report-old2017-scrubbed-2026-10-14.xml</c>: SQL 2017, read from OLD2017 (the workload
/// simulator's deadlock), personal attributes scrubbed. Victim SPID 91, other SPID 88, object
/// <c>sqlt_load_shop.dbo.DeadlockPair</c>, and <c>currentdb="10"</c> is a database ID with no currentdbname: it must
/// never be printed as a database name.</item>
/// </list>
/// </summary>
public sealed class DeadlockReportParserTests
{
    private readonly ITestOutputHelper _out;
    public DeadlockReportParserTests(ITestOutputHelper output) => _out = output;

    private static string Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.True(File.Exists(path), "HARNESS: fixture not copied to the test output: " + path);
        return File.ReadAllText(path);
    }

    [Fact]
    public void Sql2022Report_parsesVictimBothSpidsAndTheObject()
    {
        var r = DeadlockReportParser.Parse(Fixture("deadlock-report-new2022-2026-10-14.xml"));
        Assert.Equal(2, r.Processes.Count);
        Assert.NotNull(r.Victim);
        Assert.Equal("78", r.Victim!.Spid);
        Assert.Contains(r.Processes, p => p.Spid == "133" && !p.IsVictim);
        Assert.All(r.Processes, p => Assert.Equal("15", p.DatabaseId));
        Assert.All(r.Processes, p => Assert.Equal("sqlt_fnto_scratch", p.DatabaseName));
        Assert.All(r.Resources, x => Assert.Equal("sqlt_fnto_scratch.dbo.DeadlockPair", x.QualifiedObjectName));
        // The viewer's columns are unchanged by the extraction: Database is still the raw currentdb.
        Assert.All(r.Processes, p => Assert.Equal("15", p.Database));

        var sentence = AlertSubjectResolver.DeadlockSentence(r, null);
        _out.WriteLine(sentence);
        Assert.Equal("Last recorded deadlock on sqlt_fnto_scratch.dbo.DeadlockPair: SPID 78 (victim) vs SPID 133", sentence);
    }

    [Fact]
    public void Sql2017Report_namesTheObject_andNeverPrintsCurrentdbIdAsADatabaseName()
    {
        var r = DeadlockReportParser.Parse(Fixture("deadlock-report-old2017-scrubbed-2026-10-14.xml"));
        Assert.Equal(2, r.Processes.Count);
        Assert.Equal("91", r.Victim!.Spid);
        Assert.Contains(r.Processes, p => p.Spid == "88" && !p.IsVictim);
        Assert.All(r.Processes, p => Assert.Equal("10", p.DatabaseId));
        Assert.All(r.Processes, p => Assert.Null(p.DatabaseName));   // SQL 2017: currentdb is an ID, there is no name
        Assert.Contains(r.Resources, x => x.QualifiedObjectName == "sqlt_load_shop.dbo.DeadlockPair");

        var sentence = AlertSubjectResolver.DeadlockSentence(r, null);
        _out.WriteLine(sentence);
        Assert.Equal("Last recorded deadlock on sqlt_load_shop.dbo.DeadlockPair: SPID 91 (victim) vs SPID 88", sentence);

        // Gate F1: the event file lags, so the sentence says "last recorded" and carries the event's own UTC time.
        Assert.Equal("Last recorded deadlock (15:53:46 UTC) on sqlt_load_shop.dbo.DeadlockPair: SPID 91 (victim) vs SPID 88",
            AlertSubjectResolver.DeadlockSentence(r, null, new DateTime(2026, 10, 13, 15, 53, 46, DateTimeKind.Utc)));
        Assert.DoesNotContain("Latest", sentence);
        Assert.DoesNotContain("database 10", sentence);
        Assert.DoesNotContain("(10)", sentence);
    }

    [Fact]
    public void ReportWithNoObjectname_fallsBackToCurrentdbname_thenToTheResolversDbName_neverToTheId()
    {
        // The 2017 report with its objectname attributes removed: no currentdbname, so only the resolver's
        // DB_NAME(dbid) may name the database; without it the sentence names none.
        var xml = Fixture("deadlock-report-old2017-scrubbed-2026-10-14.xml")
            .Replace("objectname=\"sqlt_load_shop.dbo.DeadlockPair\"", "", StringComparison.Ordinal);
        var r = DeadlockReportParser.Parse(xml);
        Assert.All(r.Resources, x => Assert.Null(x.QualifiedObjectName));

        Assert.Equal("Last recorded deadlock in database sqlt_load_shop: SPID 91 (victim) vs SPID 88",
            AlertSubjectResolver.DeadlockSentence(r, "sqlt_load_shop"));
        var none = AlertSubjectResolver.DeadlockSentence(r, null);
        Assert.Equal("Last recorded deadlock: SPID 91 (victim) vs SPID 88", none);

        // The 2022 report with objectname removed: currentdbname names the database.
        var xml22 = Fixture("deadlock-report-new2022-2026-10-14.xml")
            .Replace("objectname=\"sqlt_fnto_scratch.dbo.DeadlockPair\"", "", StringComparison.Ordinal);
        Assert.Equal("Last recorded deadlock in database sqlt_fnto_scratch: SPID 78 (victim) vs SPID 133",
            AlertSubjectResolver.DeadlockSentence(DeadlockReportParser.Parse(xml22), "other_db"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<event/>")]
    public void GarbageNeverThrows_andYieldsNoSentence(string xml)
    {
        var r = DeadlockReportParser.Parse(xml);
        Assert.Empty(r.Processes);
        Assert.Null(r.Victim);
        Assert.Null(AlertSubjectResolver.DeadlockSentence(r, "db"));
    }

    [Fact]
    public void TheViewerCallsTheSharedParser_andKeepsNoPrivateCopy()
    {
        // TRIPWIRE (characters, not structure; it is not the guarantee): the viewer's .razor must delegate to
        // DeadlockReportParser and must not grow a second XML walk. No structural census covers this; it catches the
        // obvious regression only.
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Components", "Shared", "DeadlockViewer.razor");
        var src = File.ReadAllText(path);
        Assert.Contains("DeadlockReportParser.Parse(", src);
        Assert.DoesNotContain("XDocument.Parse(", src);
        Assert.DoesNotContain("private record DeadlockProcess", src);
    }
}
