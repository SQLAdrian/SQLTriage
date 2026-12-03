/* In the name of God, the Merciful, the Compassionate */
using System.IO;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE JOIN (lane query-centric-drilldown, I1/I2/R5) on real captures, no server needed. Fixtures under
/// <c>Fixtures/QueryContext/</c> were read on 2026-10-14 from the lane's plant (evidence
/// <c>query-centric-drilldown-2026-10-14/plant/</c>; capture logs under <c>builder/probe1/</c>):
/// <list type="bullet">
/// <item><c>plan-old2017.xml</c>, <c>plan-new2022.xml</c>: the statement-level plan of the planted procedure's SELECT
/// (sys.dm_exec_text_query_plan with the statement offsets), each with a MissingIndexGroup and the MaxDOPSetToOne
/// warning.</item>
/// <item><c>deadlock-old2017.xml</c>, <c>deadlock-new2022.xml</c>: the deadlock pair's report from system_health, where
/// session A (the victim) was running the planted SELECT.</item>
/// <item>The older <c>Fixtures/deadlock-report-new2022-2026-10-14.xml</c> (another lane's capture, table
/// <c>sqlt_fnto_scratch.dbo.DeadlockPair</c>): the unrelated report, and the text-match case.</item>
/// </list>
/// The row keys (sql_handle, offsets) are the PLAN CACHE's, copied from the capture log, not the deadlock frame's:
/// the handle test therefore proves the two sources agree, not that a row matches itself.
/// </summary>
public sealed class QueryContextJoinTests
{
    private static string Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        File.Exists(path).Should().BeTrue("HARNESS: fixture not copied to the test output: " + path);
        return File.ReadAllText(path);
    }

    internal sealed record Planted(string Plan, string Deadlock, string SqlHandle, int Start, int End);

    // From builder/probe1/<instance>/run.log ("planted: hash=... handle=... start=... end=...").
    internal static readonly Planted Old2017 = new("QueryContext/plan-old2017.xml", "QueryContext/deadlock-old2017.xml",
        PlantedHandles.Old2017Handle, PlantedHandles.Old2017Start, PlantedHandles.Old2017End);
    internal static readonly Planted New2022 = new("QueryContext/plan-new2022.xml", "QueryContext/deadlock-new2022.xml",
        PlantedHandles.New2022Handle, PlantedHandles.New2022Start, PlantedHandles.New2022End);

    private const string PlantedText =
        "SELECT COUNT(*) AS orders, SUM(o.Amount) AS total\nFROM dbo.Orders AS o\nWHERE o.CustomerCode = @code AND 1 = (SELECT 1)\nOPTION (MAXDOP 1)";

    internal static TopQueryRow Row(string handle, int start, int end, string text, string hash = "0x00000000000000AA") =>
        new(hash, 7, "SQLTriageLane_QDrill", 1, 300, 1_000, 1_200, 100_000, 0,
            Convert.FromHexString(handle[2..]), Array.Empty<byte>(), start, end, text, 123);

    private static StoredDeadlock Stored(string xml) => new("2026-10-14T09:00:00Z", DeadlockReportParser.Parse(xml));

    private static QueryJoin Join(TopQueryRow row, string? planXml, PlanReadState state = PlanReadState.Read,
        IReadOnlyList<ByHashMissingIndexRow>? byHash = null, IReadOnlyList<StoredDeadlock>? deadlocks = null,
        IReadOnlyList<BlockingEvent>? blocking = null, IReadOnlyList<CurrentBlockingRow>? current = null) =>
        QueryContextJoin.Build(row, state, planXml, byHash ?? Array.Empty<ByHashMissingIndexRow>(),
            deadlocks ?? Array.Empty<StoredDeadlock>(), blocking ?? Array.Empty<BlockingEvent>(), current ?? Array.Empty<CurrentBlockingRow>());

    public static IEnumerable<object[]> Instances() => new[] { new object[] { "OLD2017" }, new object[] { "NEW2022" } };
    private static Planted Of(string instance) => instance == "OLD2017" ? Old2017 : New2022;

    [Theory]
    [MemberData(nameof(Instances))]
    public void The_plan_gives_the_missing_index_with_a_create_the_warning_and_the_table(string instance)
    {
        var p = Of(instance);
        var j = Join(Row(p.SqlHandle, p.Start, p.End, PlantedText), Fixture(p.Plan));

        j.PlanState.Should().Be(PlanReadState.Read);
        var mi = j.MissingIndexes.Should().ContainSingle().Subject;
        mi.Sources.Should().Equal(MissingIndexSource.Plan);
        mi.Database.Should().Be("SQLTriageLane_QDrill");
        mi.Table.Should().Be("Orders");
        mi.KeyColumns.Should().Equal("CustomerCode");
        mi.IncludeColumns.Should().BeEmpty("the captured plans asked for the key column only");
        mi.ImpactPercent.Should().BeGreaterThan(50);
        mi.Script.Ok.Should().BeTrue();
        mi.Script.Script!.Statement.Should().StartWith("CREATE NONCLUSTERED INDEX ") // voice-lint:allow
            .And.Contain("ON [SQLTriageLane_QDrill].[dbo].[Orders] ([CustomerCode])");

        j.Warnings.Should().Contain(w => w.Where == QueryContextText.WarningStatement && w.Text == "Serial plan: MaxDOPSetToOne");
        j.Tables.Select(t => t.Qualified).Should().Equal("SQLTriageLane_QDrill.dbo.Orders");
    }

    [Fact]
    public void A_suggestion_both_sources_made_is_one_entry_with_both_sources()
    {
        var p = New2022;
        var byHash = new[]
        {
            // The row NEW2022 returned for the planted hash on 2026-10-14 (probe2 run.log: impact 99.91, eq [CustomerCode]).
            new ByHashMissingIndexRow("0x00000000000000AA", 99.91, "SQLTriageLane_QDrill", "dbo", "Orders", "[CustomerCode]", null, null),
            new ByHashMissingIndexRow("0x00000000000000BB", 99, "Other", "dbo", "T", "[x]", null, null),
        };
        var j = Join(Row(p.SqlHandle, p.Start, p.End, PlantedText), Fixture(p.Plan), byHash: byHash);

        var mi = j.MissingIndexes.Should().ContainSingle("the other hash's row belongs to another query").Subject;
        mi.Sources.Should().Equal(MissingIndexSource.Plan, MissingIndexSource.QueryHashStats);
    }

    [Theory]
    [MemberData(nameof(Instances))]
    public void The_planted_query_is_a_deadlock_participant_by_statement_handle(string instance)
    {
        var p = Of(instance);
        var row = Row(p.SqlHandle, p.Start, p.End, PlantedText);
        var j = Join(row, Fixture(p.Plan), deadlocks: new[] { Stored(Fixture(p.Deadlock)) });

        var d = j.Deadlocks.Should().ContainSingle().Subject;
        d.Kind.Should().Be(InvolvementKind.Participant);
        d.MatchedBy.Should().Be(MatchedBy.Handle);
        d.Victim.Should().BeTrue("session A ran with DEADLOCK_PRIORITY LOW");
        d.Objects.Should().Contain("SQLTriageLane_QDrill.dbo.Orders", "the victim waited on a page lock of dbo.Orders");
    }

    [Theory]
    [MemberData(nameof(Instances))]
    public void A_deadlock_on_a_table_the_query_touches_is_same_table_only(string instance)
    {
        var p = Of(instance);
        // The same report with the planted statement's handle replaced: no frame runs the query any more, and no input
        // buffer holds its text, but the Orders key lock is still a resource.
        var xml = Fixture(p.Deadlock).Replace(p.SqlHandle, "0x0300000000000000000000000000000000000000000000000000000000000000000000000000000000",
            StringComparison.OrdinalIgnoreCase);
        var j = Join(Row(p.SqlHandle, p.Start, p.End, PlantedText), Fixture(p.Plan), deadlocks: new[] { Stored(xml) });

        var d = j.Deadlocks.Should().ContainSingle().Subject;
        d.Kind.Should().Be(InvolvementKind.SameTable);
        d.MatchedBy.Should().Be(MatchedBy.Table);
        d.Objects.Should().Equal("SQLTriageLane_QDrill.dbo.Orders");
    }

    [Fact]
    public void An_unrelated_deadlock_is_not_joined()
    {
        var p = Old2017;
        var j = Join(Row(p.SqlHandle, p.Start, p.End, PlantedText), Fixture(p.Plan),
            deadlocks: new[] { Stored(Fixture("deadlock-report-new2022-2026-10-14.xml")) });
        j.Deadlocks.Should().BeEmpty();
    }

    [Fact]
    public void Without_a_handle_match_the_input_buffer_text_matches_and_says_so()
    {
        var row = Row("0x0200000000000000000000000000000000000000", 0, -1, "UPDATE dbo.DeadlockPair\n  SET v = v + 1 WHERE id = 1");
        var j = Join(row, null, PlanReadState.NotInCache, deadlocks: new[] { Stored(Fixture("deadlock-report-new2022-2026-10-14.xml")) });
        var d = j.Deadlocks.Should().ContainSingle().Subject;
        d.Kind.Should().Be(InvolvementKind.Participant);
        d.MatchedBy.Should().Be(MatchedBy.Text);
    }

    [Theory]
    [InlineData(PlanReadState.NotInCache, null)]
    [InlineData(PlanReadState.TooLarge, null)]
    [InlineData(PlanReadState.Read, "<not a plan")]
    public void A_plan_that_cannot_be_read_is_a_named_state_with_nothing_invented(PlanReadState state, string? xml)
    {
        var j = Join(Row(Old2017.SqlHandle, 0, -1, PlantedText), xml, state);
        j.PlanState.Should().Be(xml is null ? state : PlanReadState.Unreadable);
        j.MissingIndexes.Should().BeEmpty();
        j.Warnings.Should().BeEmpty();
        j.Tables.Should().BeEmpty();
    }

    [Fact]
    public void Stored_blocking_matches_by_text_and_blocking_now_by_query_hash()
    {
        var row = Row(Old2017.SqlHandle, Old2017.Start, Old2017.End, PlantedText, hash: "0x00000000000000AA");
        var events = new[]
        {
            new BlockingEvent { CapturedUtc = new DateTime(2026, 10, 14, 9, 0, 0, DateTimeKind.Utc), BlockedSqlText = "create procedure x as " + PlantedText.ToLowerInvariant(), DurationSeconds = 12, WaitType = "LCK_M_S" },
            new BlockingEvent { CapturedUtc = new DateTime(2026, 10, 14, 9, 1, 0, DateTimeKind.Utc), BlockerSqlText = "UPDATE dbo.Other SET a = 1", BlockedSqlText = "SELECT 1", DurationSeconds = 5 },
        };
        var current = new[]
        {
            new CurrentBlockingRow(61, 58, "LCK_M_S", 4200, "0x00000000000000AA", null, 0, -1),
            new CurrentBlockingRow(58, 0, null, 0, "0x00000000000000CC", null, 0, -1),
        };
        var j = Join(row, null, PlanReadState.NotInCache, blocking: events, current: current);

        j.Blocking.Should().ContainSingle().Which.AsBlocker.Should().BeFalse();
        var now = j.BlockingNow.Should().ContainSingle().Subject;
        now.IsBlocked.Should().BeTrue();
        now.BlockingSessionId.Should().Be(58);
    }

    [Fact]
    public void The_one_deadlock_parser_reads_every_frame_with_its_handle_and_offsets()
    {
        var report = DeadlockReportParser.Parse(Fixture("deadlock-report-old2017-scrubbed-2026-10-14.xml"));
        report.Processes.Should().HaveCount(2);
        var f = report.Processes[0].Frames;
        f.Should().HaveCount(2);
        f[0].SqlHandle.Should().Be("0x02000000c0efbf32600ce7ac5ef5ae5f3ca7f202c9a75bb30000000000000000000000000000000000000000");
        f[0].StmtStart.Should().Be(38);
        f[0].StmtEnd.Should().Be(162);
        f[0].ProcName.Should().Be("adhoc");
    }

    [Fact]
    public void A_frame_end_of_minus_one_on_either_side_means_to_the_end()
    {
        var row = Row("0x0102", 38, -1, PlantedText);
        QueryContextJoin.FrameMatches(new DeadlockReportFrame("p", "0x0102", 38, 162), row).Should().BeTrue();
        QueryContextJoin.FrameMatches(new DeadlockReportFrame("p", "0x0102", 40, 162), row).Should().BeFalse();
        QueryContextJoin.FrameMatches(new DeadlockReportFrame("p", "0x0103", 38, 162), row).Should().BeFalse();
    }
}

/// <summary>The planted statement's plan-cache keys at the moment its deadlock was recorded (lane evidence, builder/):
/// OLD2017 from probe2/OLD2017/run.log (23:20:03, deadlock 10:20:00Z); NEW2022 from probe1/NEW2022/run.log (23:05:41,
/// deadlock 10:05:38Z, the report probe2's capture returned as the newest). Each deadlock frame carries the same handle and
/// start offset, written there by SQL Server, not by this file.</summary>
internal static class PlantedHandles
{
    public const string Old2017Handle = "0x03000C00F704CD06E6778001E3B4000001000000000000000000000000000000000000000000000000000000";
    public const int Old2017Start = 138;
    public const int Old2017End = 408;
    public const string New2022Handle = "0x03001200F704CD0637807C01E3B4000001000000000000000000000000000000000000000000000000000000";
    public const int New2022Start = 138;
    public const int New2022End = 370;
}
