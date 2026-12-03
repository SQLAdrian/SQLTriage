/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The busiest-statements panel's inputs for LiveTopQueriesTests and the de-DE enumeration in LiveLaneGeometryTests: the
/// REAL captures (qs-*.json, card-new2022-plan-topquery*.json; LiveSampleFixtures.LoadQs) through the product's mappers, and
/// copies with ONE value of a real row changed for a shape the capture did not hold (each such edit is named where it is made).
/// </summary>
internal static class LiveTopQueriesSamples
{
    internal static LiveQsProbe Probe(string name) => LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs(name).Sets, LiveQsPart.Probe).Probe!;

    internal static LiveQsResult ProbeResult(string name, long? entries = -1)
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadQs(name));
        if (entries != -1) sets[0].Rows[0]["plan_entries"] = entries is { } n ? n : DBNull.Value;   // the count only: a size the box does not hold
        return LiveSampleFixtures.Qs(sets, LiveQsPart.Probe);
    }

    internal static LiveQsSnapshot Snap(string name) => LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs(name).Sets, LiveQsPart.Stats).Snapshot!;

    internal static LiveQsResult SnapResult(string name) => LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs(name).Sets, LiveQsPart.Stats);

    /// <summary>B with one row's column changed (or the row removed when <paramref name="column"/> is null).</summary>
    internal static LiveQsSnapshot SnapEdited(string name, ulong hash, string? column, object? value)
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadQs(name));
        var row = sets[1].Rows.Cast<DataRow>().Single(r => Hash((byte[])r["query_hash"]) == hash);
        if (column == null) sets[1].Rows.Remove(row);
        else row[column] = value ?? DBNull.Value;
        return LiveSampleFixtures.Qs(sets, LiveQsPart.Stats).Snapshot!;
    }

    internal static IReadOnlyList<LiveQsDetail> Details() => LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs("new2022-detail").Sets, LiveQsPart.Detail).Details!;

    internal static ulong Hash(byte[] b) { ulong v = 0; foreach (var x in b) v = (v << 8) | x; return v; }

    // The capture's workload hashes (fix round 5's re-capture with plans_since, gate ruling Q1: capture-new2022.txt and
    // capture-old2017.txt in the lane scratch round5/capture/out/). NewUnchanged and NewGrants are two of the instance's own
    // statements in both reads (no run in the window; two runs with a memory grant).
    internal const ulong NewS1 = 0xD77FCF5D176862BD, NewS2S5 = 0xD1B36AD70339DA60, NewS3 = 0x8AD79A40B3EC9F67, NewS4 = 0x8BA5C1052C3502AB,
        NewP1 = 0xD225BB9E3DF2B9EE, NewM1 = 0x15AC8E66445ACA97, NewUnchanged = 0x02D694C3343F83AE, NewGrants = 0x49FD09B93D73E6D1,
        NewD1 = 0xBCF3E9319CA54E81, NewD2 = 0xEB94D500CC8AC1DE, NewD3 = 0x3EBC12981C4E1627;
    internal const ulong OldS1 = 0x5023F69A71F1D855, OldS2S5 = 0xB7C0A010F37BD6D4, OldS4 = 0x753BA2A725465434, OldP1 = 0xAA545C0DE761E16A,
        OldD1 = 0x49730A6DEF2AC61F, OldD2 = 0x89ED622C24767B64, OldD3 = 0xCB3CF1C46FC19EB9;

    internal static LiveTopQueriesResult NewResult() =>
        LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(Snap("new2022-a"), Snap("new2022-b"), Probe("new2022-probe")), Details());

    internal static LiveTopQueriesResult OldResult() =>
        LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(Snap("old2017-a"), Snap("old2017-b"), Probe("old2017-probe")), Array.Empty<LiveQsDetail>());

    internal static LiveCardResult TopQueryPlan(string name) => LiveSampleFixtures.Card(LiveSampleFixtures.LoadCard(name).Sets, LiveCardPart.Plan);

    /// <summary>Every phase the page can hold, for the de-DE enumeration and the wording rows.</summary>
    internal static IReadOnlyList<LiveTopQueriesView?> Views()
    {
        var probe = Probe("new2022-probe");
        var a = Snap("new2022-a");
        var done = new LiveTopQueriesView(LiveTopPhase.Done, 60, probe, new LiveOwnCost(11, 43, 11), null, new LiveOwnCost(1234, 1, 1),
            new LiveOwnCost(0, 0, 0), new LiveOwnCost(5, 1, 5), NewResult());
        return new LiveTopQueriesView?[]
        {
            null,
            new(LiveTopPhase.Probing, 60),
            new(LiveTopPhase.Confirm, 300, probe with { PlanEntries = 123_456 }, new LiveOwnCost(2, 0, 2)),
            new(LiveTopPhase.Confirm, 300, probe with { PlanEntries = null, EntriesStatus = LiveReadStatus.NotAsked }, null),   // status 0: the unread wording (a refused count never asks, row TQ-25)
            new(LiveTopPhase.ReadingA, 60, probe),
            new(LiveTopPhase.Waiting, 300, probe, null, a, new LiveOwnCost(1234, 5, 1300)),
            new(LiveTopPhase.ReadingB, 60, probe, null, null, null),
            done,
            done with { Plan = TopQueryPlan("plan-topquery"), PlanIndex = 0 },
            done with { Plan = TopQueryPlan("plan-topquery-evicted"), PlanIndex = 0 },
            new(LiveTopPhase.Done, 60, Probe("old2017-probe"), null, null, null, null, null, OldResult()),
            new(LiveTopPhase.Done, 60, probe, null, null, null, null, null, LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(a, a, probe), null)),
            new(LiveTopPhase.Failed, 60, probe, null, null, null, null, null, null, LiveTopFailure.Permission),
            new(LiveTopPhase.Failed, 60, null, null, null, null, null, null, null, LiveTopFailure.Other),
            new(LiveTopPhase.NotOnThisVersion, 60, probe with { HasDop = false }),
        };
    }
}

/// <summary>
/// Lane live-sessions-timeline-bubbles, step 3, the busiest-statements member (meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, "Top queries" with critic rulings T1 to
/// T22, stop ruling Y-TQ1 and Adrian's cost ruling Z-TQ1). Rows TQ-1 to TQ-21 restated per query_hash, each over the REAL
/// captures of NEW2022 (every column group) and OLD2017 (no spills), a pure function's rows by its inputs and the page's rows
/// by seam (the sampler's ReadQueryStatsForTests; the page made without its renderer, as LiveCardTests does). The structural
/// rows (TQ1's no-timer, the one reset, B1, S8, B3, C3-M7) are in LiveCursorTests; the live acceptance is
/// LiveTopQueriesLiveTests (armed).
/// </summary>
public sealed class LiveTopQueriesTests
{
    private const string PageType = "SQLTriage.Pages.SessionsTimeline";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static Type Page => typeof(LiveCursor).Assembly.GetType(PageType, throwOnError: true)!;

    private static LiveTopRow Row(LiveTopQueriesResult r, ulong hash) => r.Rows.Single(x => x.QueryHash == hash);

    // ── The mappers over the captures (X1 by name is LiveTimelineTextAndRingTests') ──

    [Fact]
    public void The_captured_reads_map_through_the_product()
    {
        var p = LiveTopQueriesSamples.Probe("new2022-probe");
        Assert.True(p.HasDop && p.HasGrant && p.HasSpills);
        Assert.Equal(123, p.PlanEntries);
        Assert.Equal(LiveReadStatus.Read, p.EntriesStatus);
        Assert.Equal(TimeSpan.FromHours(13), p.ServerLocal - p.ServerUtc);   // NZDT: the T2 shape is real
        var refused = LiveTopQueriesSamples.Probe("new2022-probe-permission");
        Assert.Null(refused.PlanEntries);                                     // no VIEW SERVER STATE: the count is NULL, status 2
        Assert.Equal(LiveReadStatus.Failed, refused.EntriesStatus);
        var old = LiveTopQueriesSamples.Probe("old2017-probe");
        Assert.True(old.HasDop && old.HasGrant && !old.HasSpills);           // TQ-P2: OLD2017 14.0.2150.2 has no total_spills
        Assert.All(LiveTopQueriesSamples.Snap("old2017-b").Hashes, h => Assert.Null(h.Spills));
        Assert.Contains(LiveTopQueriesSamples.Snap("old2017-b").Hashes, h => h.TotalDop != null && h.GrantKb != null);
        var b = LiveTopQueriesSamples.SnapResult("new2022-b");
        Assert.Equal(127, b.Snapshot!.Hashes.Count);
        Assert.All(LiveTopQueriesSamples.Snap("new2022-a").Hashes, h => Assert.Equal(0, h.PlansSince));   // read A's @since is NULL (Q1)
        Assert.Equal(2, b.Snapshot.Hashes.Single(h => h.QueryHash == LiveTopQueriesSamples.NewD2).PlansSince);   // read B's: two plans compiled in the window
        Assert.NotNull(b.Cost);
        var d = LiveTopQueriesSamples.Details();
        Assert.Equal(6, d.Count);
        Assert.True(d.Single(x => x.QueryHash == LiveTopQueriesSamples.NewM1).IsMonitoring);   // the rule, in the SQL, over the cut statement
        Assert.All(d.Where(x => x.QueryHash != LiveTopQueriesSamples.NewM1), x => Assert.False(x.IsMonitoring));
        Assert.All(d, x => Assert.NotNull(x.PlanHandle));
    }

    // ── Rows TQ-1 to TQ-19 per query_hash (Y-TQ1 point 3, Z-TQ1 point 5) ──

    /// <summary>
    /// TQ-1 (in both, same plans, more runs: B minus A), TQ-2 (only in B, first compiled after A: B's whole sums, labelled),
    /// TQ-7 (three plans of one hash: one row, plans 3), TQ-19 (no change: no row), over NEW2022's capture.
    /// </summary>
    [Fact]
    public void TQ1_TQ2_TQ7_TQ19_the_new2022_window()
    {
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), LiveTopQueriesSamples.Snap("new2022-b"), LiveTopQueriesSamples.Probe("new2022-probe"));
        var s3 = Row(diff, LiveTopQueriesSamples.NewS3);
        Assert.Equal(LiveTopKind.Measured, s3.Kind);
        Assert.Equal(3, s3.Executions);                                       // 4 - 1: the capture ran s3 three times in the window
        Assert.Equal((1_276_739 - 278_166) / 1000.0, s3.CpuMs, 6);            // µs / 1000 (T10)
        Assert.False(s3.CompiledInWindow);
        Assert.Equal(10, Row(diff, LiveTopQueriesSamples.NewS1).Executions);  // 11 - 1
        var s4 = Row(diff, LiveTopQueriesSamples.NewS4);
        Assert.Equal(LiveTopKind.Measured, s4.Kind);
        Assert.True(s4.CompiledInWindow);                                     // TQ-2: created after A's local clock
        Assert.Equal(1, s4.Executions);
        Assert.Equal(335_726 / 1000.0, s4.CpuMs, 6);                          // B's whole sum
        Assert.Equal(3, Row(diff, LiveTopQueriesSamples.NewD3).Plans);       // TQ-7
        Assert.DoesNotContain(diff.Rows, r => r.QueryHash == LiveTopQueriesSamples.NewUnchanged);   // TQ-19
        Assert.Equal(0, diff.LeftCache);
        Assert.Equal(13.5, diff.WindowSeconds, 1);                            // B's UTC clock minus A's
        Assert.Equal(1.0, s3.DopPerRun);                                      // serial: DOP 1 a run
        Assert.Equal(0.0, s3.GrantKbPerRun);
        Assert.Equal(0L, s3.Spills);
    }

    /// <summary>
    /// TQ-5b (a recompiled plan: the procedure's OPTION (RECOMPILE) statement, TQ-17 PROVED: its one row moved to its last
    /// run, so B counts it as created in the window) and TQ-5c (fewer plans: s2 and s5 share a hash and s5's plan was freed
    /// in the window): "not measured", no number, on both servers. Mutation: the plans_since term dropped (RED: the
    /// procedure, whose sums moved to its last run, has no "not measured" row on OLD2017).
    /// </summary>
    [Fact]
    public void TQ5b_TQ5c_TQ17_a_hash_that_lost_or_recompiled_a_plan_is_not_measured()
    {
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), LiveTopQueriesSamples.Snap("new2022-b"), LiveTopQueriesSamples.Probe("new2022-probe"));
        var p1 = Row(diff, LiveTopQueriesSamples.NewP1);
        Assert.Equal(LiveTopKind.NotMeasured, p1.Kind);                       // TQ-5b, TQ-17
        Assert.Equal(0, p1.Executions);
        Assert.Equal(LiveTopKind.NotMeasured, Row(diff, LiveTopQueriesSamples.NewS2S5).Kind);   // TQ-5c
        var old = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("old2017-a"), LiveTopQueriesSamples.Snap("old2017-b"), LiveTopQueriesSamples.Probe("old2017-probe"));
        Assert.Equal(LiveTopKind.NotMeasured, Row(old, LiveTopQueriesSamples.OldP1).Kind);   // its sums went UP (one more run, recompiled): only plans_since catches it
        Assert.Equal(LiveTopKind.NotMeasured, Row(old, LiveTopQueriesSamples.OldS2S5).Kind);
        Assert.Equal(LiveTopKind.Measured, Row(old, LiveTopQueriesSamples.OldS1).Kind);      // positive control: s1 kept its plan
        // The line, over a result that holds the procedure's row (Final keeps the 40 measured rows with the most CPU first).
        var only = diff with { Rows = diff.Rows.Where(r => r.QueryHash == LiveTopQueriesSamples.NewP1).ToList() };
        var line = Assert.Single(LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesMath.Final(only, LiveTopQueriesSamples.Details())), LiveTopSort.Cpu).Rows);
        Assert.Contains("lt-tq3-p1", line.Statement, StringComparison.Ordinal);
        Assert.Equal(LiveCardText.TopQueriesNotMeasured, line.Cells[^1]);
        Assert.All(line.Cells.Take(line.Cells.Count - 1).Skip(1), c => Assert.Equal("", c));   // no number at all
    }

    /// <summary>
    /// Gate ruling Q1 (rows TQ-22, TQ-23, TQ-24) and Q5, over the REAL capture of both servers (fix round 5's capture: d1, d2
    /// and d3 each had a DATEFORMAT mdy plan and a dmy plan before read A; in the window d1 lost its dmy plan and gained a ymd
    /// plan (count equal, oldest unchanged, the gate's live shape), d2 lost its dmy plan and gained ymd and dym plans (count
    /// up by one), d3 gained a ymd plan and lost none). A hash whose B plans, less the plans B counts as created since A's
    /// local clock (plans_since, read B's @since), are fewer than A's plans is "not measured"; d3 is B minus A, labelled
    /// compiled in the window (Q5: in both reads). Mutations: the old rule restored (fewer plans or a later oldest plan: RED,
    /// d1 and d2 measured); the compiled-in-window label forced false (g04: RED on d3).
    /// </summary>
    [Theory]
    [InlineData("new2022", LiveTopQueriesSamples.NewD1, LiveTopQueriesSamples.NewD2, LiveTopQueriesSamples.NewD3)]
    [InlineData("old2017", LiveTopQueriesSamples.OldD1, LiveTopQueriesSamples.OldD2, LiveTopQueriesSamples.OldD3)]
    public void TQ22_TQ23_TQ24_Q5_a_plan_out_and_a_plan_in_inside_the_window(string server, ulong d1, ulong d2, ulong d3)
    {
        var a = LiveTopQueriesSamples.Snap(server + "-a");
        var b = LiveTopQueriesSamples.Snap(server + "-b");
        LiveQsHash In(LiveQsSnapshot s, ulong h) => s.Hashes.Single(x => x.QueryHash == h);
        // The producer's shapes, as the capture holds them.
        Assert.Equal((2, 0, 2, 1), (In(a, d1).Plans, In(a, d1).PlansSince, In(b, d1).Plans, In(b, d1).PlansSince));   // TQ-22: count equal
        Assert.Equal(In(a, d1).MinCreated, In(b, d1).MinCreated);                                                    // oldest unchanged
        Assert.Equal((2, 3, 2), (In(a, d2).Plans, In(b, d2).Plans, In(b, d2).PlansSince));                         // TQ-23: count up by one
        Assert.Equal((2, 3, 1), (In(a, d3).Plans, In(b, d3).Plans, In(b, d3).PlansSince));                         // TQ-24: one in, none out
        var diff = LiveTopQueriesMath.Diff(a, b, LiveTopQueriesSamples.Probe(server + "-probe"));
        foreach (var lost in new[] { d1, d2 })
        {
            var row = Row(diff, lost);
            Assert.Equal(LiveTopKind.NotMeasured, row.Kind);
            Assert.Equal(0, row.Executions);
            Assert.Equal(0, row.CpuMs);
        }
        var kept = Row(diff, d3);
        Assert.Equal(LiveTopKind.Measured, kept.Kind);
        Assert.True(kept.CompiledInWindow);                                   // Q5
        Assert.Equal(7, kept.Executions);                                     // 9 - 2: three mdy, two dmy, two of three ymd (ad hoc: the first leaves a stub)
        Assert.Equal((In(b, d3).WorkerUs - In(a, d3).WorkerUs) / 1000.0, kept.CpuMs, 6);   // B minus A exact
        Assert.Equal(3, kept.Plans);
        var line = Assert.Single(LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe(server + "-probe"),
            Result: diff with { Rows = new[] { kept } }), LiveTopSort.Cpu).Rows);
        Assert.Equal(LiveCardText.TopQueriesCompiledInWindow, line.Cells[^1]);
        Assert.Equal("7", line.Cells[1]);
    }

    /// <summary>
    /// Gate ruling Q4: the measured cells of real rows, by value. NEW2022's NewGrants (one of the instance's own statements, 2
    /// runs in the window, a memory grant): runs, CPU, CPU a run, duration a run (µs / 1000, T10), reads and writes a run, DOP
    /// a run, largest DOP, grant a run, used grant a run, largest used grant, spills, plans. And s3 with B's max_dop edited to
    /// 8 (ONE value of a real row: the lifetime maximum may exceed the window's mean): DOP a run stays 1. Mutations: CPU a run
    /// shows the window total (g23: RED), DOP a run shows the lifetime maximum (g25: RED).
    /// </summary>
    [Fact]
    public void Q4_the_measured_cells_by_value()
    {
        var a = LiveTopQueriesSamples.Snap("new2022-a");
        var b = LiveTopQueriesSamples.SnapEdited("new2022-b", LiveTopQueriesSamples.NewS3, "max_dop", 8L);
        var probe = LiveTopQueriesSamples.Probe("new2022-probe");
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, probe,
            Result: LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(a, b, probe), LiveTopQueriesSamples.Details())), LiveTopSort.Cpu);
        Assert.Equal(new[]
        {
            "Statement", "Database", "Runs", "CPU", "CPU a run", "Duration a run", "Reads a run", "Writes a run", "DOP a run",
            "Largest DOP since compiled", "Memory grant a run", "Used grant a run", "Largest used grant since compiled", "Spills", "Plans", "Note",
        }, shape.Columns);
        // A: 7 runs, 84,631 µs CPU, 85,967 µs elapsed, 2,445 reads, 51 writes, dop 7, grant 34,328 KB, used 13,440 KB;
        // B: 9, 112,799, 114,136, 3,127, 65, 9, 44,136, 17,280; largest used grant 1,920 KB; spills 0; 1 plan.
        var grants = shape.Rows.Single(r => r.Statement == "query hash 0x49FD09B93D73E6D1");
        Assert.Equal(new[] { "", "2", "28 ms", "14 ms", "14 ms", "341", "7", "1", "1", "4,904 KB", "1,920 KB", "1,920 KB", "0", "1", "" }, grants.Cells);
        // s3: A 1 run, 278,166 µs, 278,174 µs, 43,596 reads, 58 writes, dop 1; B 4, 1,276,739, 1,276,775, 174,314, 224, dop 4, max_dop edited to 8.
        var s3 = shape.Rows.Single(r => r.Statement.Contains("lt-tq3-s3", StringComparison.Ordinal));
        Assert.Equal(new[] { "master", "3", "999 ms", "333 ms", "333 ms", "43,573", "55", "1", "8", "0 KB", "0 KB", "0 KB", "0", "1", "" }, s3.Cells);   // TQ-28: an ad hoc statement's database, from its plan
    }

    /// <summary>
    /// Gate ruling Q6 (TRIPWIRE over the const texts, characters with whitespace removed, not a parse of T-SQL): the details
    /// batch reads the monitoring flag over the statement cut EXACTLY as CodeHotspotsSql.Rows cuts it (its alias qs read as
    /// d), and picks per hash the plan with the MOST CPU. Mutations: the flag over the whole batch text (g10: RED), the plan
    /// with the least CPU (g11: RED). The live behaviour is the gate's "details pick the plan with the most CPU".
    /// </summary>
    [Fact]
    public void Q6_the_details_batch_cuts_as_code_hotspots_and_picks_the_plan_with_the_most_CPU()
    {
        static string Squash(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var rows = Squash(CodeHotspotsSql.Rows);
        int from = rows.IndexOf("SUBSTRING(t.text,", StringComparison.Ordinal);
        int to = from < 0 ? -1 : rows.IndexOf("ASstmt)", from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, "CodeHotspotsSql.Rows no longer holds its SUBSTRING cut");
        var cut = rows[from..(to + "ASstmt)".Length)].Replace("qs.", "d.", StringComparison.Ordinal);
        var detail = Squash(LiveSessionSampler.QueryStatsDetailSql);
        Assert.Contains("OUTERAPPLY(SELECT" + cut + "ASst", detail, StringComparison.Ordinal);
        Assert.Contains(Squash(MonitoringStatementRule.IsMonitoring) + "ASis_monitoring", detail, StringComparison.Ordinal);
        Assert.Contains("st.stmt", MonitoringStatementRule.IsMonitoring, StringComparison.Ordinal);   // the flag reads the cut
        Assert.Contains("ROW_NUMBER()OVER(PARTITIONBYqs.query_hashORDERBYqs.total_worker_timeDESC)ASrn", detail, StringComparison.Ordinal);
        Assert.Contains("WHEREd.rn=1;", detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// Row TQ-28 (final render ruling W2): an ad hoc or prepared statement names its database from the plan's dbid attribute
    /// (sys.dm_exec_plan_attributes), because sys.dm_exec_sql_text's dbid is NULL for it; the text's dbid is the fallback.
    /// The text half is a TRIPWIRE over the const (characters with whitespace removed, not a parse of T-SQL); the data half
    /// is the re-captured NEW2022 detail set (round 6, capture-r6.ps1): the ad hoc burners ran on a connection in master, the
    /// procedure statement lives in tempdb. Mutation w2-text-dbid-only: back to the text's dbid only (RED).
    /// </summary>
    [Fact]
    public void TQ28_an_ad_hoc_statement_names_its_database_from_the_plan_dbid_attribute()
    {
        static string Squash(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var detail = Squash(LiveSessionSampler.QueryStatsDetailSql);
        Assert.Contains("DB_NAME(COALESCE(pa.dbid,t.dbid))ASdatabase_name", detail, StringComparison.Ordinal);
        Assert.Contains("OUTERAPPLY(SELECTCONVERT(int,a.value)ASdbidFROMsys.dm_exec_plan_attributes(d.plan_handle)ASaWHEREa.attribute=N'dbid')ASpa", detail, StringComparison.Ordinal);
        var d = LiveTopQueriesSamples.Details();
        foreach (var adHoc in new[] { LiveTopQueriesSamples.NewS1, LiveTopQueriesSamples.NewS2S5, LiveTopQueriesSamples.NewS3, LiveTopQueriesSamples.NewS4, LiveTopQueriesSamples.NewM1 })
            Assert.Equal("master", d.Single(x => x.QueryHash == adHoc).DatabaseName);
        Assert.Equal("tempdb", d.Single(x => x.QueryHash == LiveTopQueriesSamples.NewP1).DatabaseName);   // the procedure's statement
    }

    /// <summary>
    /// TQ-3 (defensive) with T2: a hash only in B whose oldest plan is 5 h before A, on a UTC+13 server (NEW2022 in NZDT):
    /// "at least", its run count only; compared on the server's LOCAL clock it is never TQ-2. Edit: s4's min_created set to
    /// A's local clock less 5 h. Mutation: A's UTC clock used (RED: 5 h before a local time is after the UTC time).
    /// </summary>
    [Fact]
    public void TQ3_T2_a_hash_compiled_before_A_and_only_in_B_is_at_least_on_a_UTC_plus_13_server()
    {
        var a = LiveTopQueriesSamples.Snap("new2022-a");
        var b = LiveTopQueriesSamples.SnapEdited("new2022-b", LiveTopQueriesSamples.NewS4, "min_created", a.ServerLocal.AddHours(-5));
        var diff = LiveTopQueriesMath.Diff(a, b, LiveTopQueriesSamples.Probe("new2022-probe"));
        var row = Row(diff, LiveTopQueriesSamples.NewS4);
        Assert.Equal(LiveTopKind.AtLeast, row.Kind);
        // The line, over a result that holds s4's row (Final keeps the 40 measured rows with the most CPU first).
        var view = new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesMath.Final(diff with { Rows = new[] { row } }, LiveTopQueriesSamples.Details()));
        var line = Assert.Single(LiveCardText.TopQueries(view, LiveTopSort.Cpu).Rows);
        Assert.Contains("lt-tq3-s4", line.Statement, StringComparison.Ordinal);
        Assert.Equal("at least 1", line.Cells[1]);
        Assert.Equal(LiveCardText.TopQueriesAtLeast, line.Cells[^1]);         // labelled (mutation: the label dropped, RED)
    }

    /// <summary>
    /// TQ-4: a hash in A and gone from B is counted ("1 statement left the cache or recompiled", Q10: singular), with no row.
    /// Edit: one unchanged row removed from B.
    /// </summary>
    [Fact]
    public void TQ4_a_hash_only_in_A_is_counted_and_has_no_row()
    {
        var b = LiveTopQueriesSamples.SnapEdited("new2022-b", LiveTopQueriesSamples.NewUnchanged, null, null);
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), b, LiveTopQueriesSamples.Probe("new2022-probe"));
        Assert.Equal(1, diff.LeftCache);
        Assert.DoesNotContain(diff.Rows, r => r.QueryHash == LiveTopQueriesSamples.NewUnchanged);
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesMath.Final(diff, LiveTopQueriesSamples.Details())), LiveTopSort.Cpu);
        Assert.Contains("1 statement left the cache or recompiled during the window: its runs in it are not counted", shape.Notes);
        // Q10: the count note, singular and plural. NotMeasuredCount is every row that is not Measured: NEW2022's window holds
        // four NotMeasured rows (d1, d2, s2/s5, p1) and one AtLeast row (0x80225A3364B59137: compiled before A, absent from A).
        var one = diff with { Rows = diff.Rows.Where(r => r.QueryHash == LiveTopQueriesSamples.NewP1).ToList(), NotMeasuredCount = 1 };
        Assert.Contains("1 statement had a plan leave the cache or recompile during the window: not measured",
            LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"), Result: one), LiveTopSort.Cpu).Notes);
        Assert.Equal((4, 1), (diff.Rows.Count(r => r.Kind == LiveTopKind.NotMeasured), diff.Rows.Count(r => r.Kind == LiveTopKind.AtLeast)));
        Assert.Equal(5, diff.NotMeasuredCount);
        Assert.Contains("5 statements had a plan leave the cache or recompile during the window: not measured", shape.Notes);
    }

    /// <summary>
    /// TQ-6 (defensive; no producer shape is known): a sum lower in B than in A is never a negative number: the row is "not
    /// measured". Edit: s3's worker time in B set below A's. Mutation: the below-zero test dropped (RED: a negative CPU).
    /// </summary>
    [Fact]
    public void TQ6_a_lower_sum_is_never_a_negative_number()
    {
        var b = LiveTopQueriesSamples.SnapEdited("new2022-b", LiveTopQueriesSamples.NewS3, "worker_us", 1000L);
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), b, LiveTopQueriesSamples.Probe("new2022-probe"));
        Assert.Equal(LiveTopKind.NotMeasured, Row(diff, LiveTopQueriesSamples.NewS3).Kind);
        Assert.All(diff.Rows, r => Assert.True(r.CpuMs >= 0 && r.Executions >= 0 && r.DurationMs >= 0, "negative " + r.QueryHash.ToString("X16", CultureInfo.InvariantCulture)));
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesMath.Final(diff, LiveTopQueriesSamples.Details())), LiveTopSort.Cpu);
        Assert.All(shape.Rows.SelectMany(r => r.Cells), c => Assert.False(c.StartsWith('-'), "a negative number: " + c));
    }

    /// <summary>T21: a hash twice in one read (no producer shape: the read groups by hash) is one "not measured" row, never a sum. Edit: s3's row duplicated in B.</summary>
    [Fact]
    public void T21_a_duplicate_hash_is_one_not_measured_row()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadQs("new2022-b"));
        var row = sets[1].Rows.Cast<DataRow>().Single(r => LiveTopQueriesSamples.Hash((byte[])r["query_hash"]) == LiveTopQueriesSamples.NewS3);
        sets[1].Rows.Add(row.ItemArray);
        var b = LiveSampleFixtures.Qs(sets, LiveQsPart.Stats).Snapshot!;
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), b, LiveTopQueriesSamples.Probe("new2022-probe"));
        Assert.Equal(LiveTopKind.NotMeasured, Assert.Single(diff.Rows, r => r.QueryHash == LiveTopQueriesSamples.NewS3).Kind);
    }

    /// <summary>
    /// TQ-8 (T12): OLD2017 has no total_spills: every Spills cell reads "not available on this version", never 0, while DOP
    /// and the memory grant show numbers. A server with no DOP or grant columns reads nothing (NotOnThisVersion). Mutation:
    /// a missing spills column written as 0 (RED).
    /// </summary>
    [Fact]
    public void TQ8_a_column_the_server_lacks_reads_not_available_never_0()
    {
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("old2017-probe"),
            Result: LiveTopQueriesSamples.OldResult()), LiveTopSort.Cpu);
        var spills = shape.Columns.ToList().IndexOf("Spills") - 1;          // Cells start after the statement
        var dop = shape.Columns.ToList().IndexOf("DOP a run") - 1;
        var grant = shape.Columns.ToList().IndexOf("Memory grant a run") - 1;
        var s4 = shape.Rows.Single(r => r.Statement.Contains("753BA2A725465434", StringComparison.Ordinal));   // no detail on OLD2017: the hash names it
        Assert.Equal(LiveCardText.NotOnThisVersion, s4.Cells[spills]);
        Assert.Equal("1", s4.Cells[dop]);
        Assert.Equal("0 KB", s4.Cells[grant]);
        var newShape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesSamples.NewResult()), LiveTopSort.Cpu);
        Assert.Equal("0", newShape.Rows.Single(r => r.Statement.Contains("lt-tq3-s3", StringComparison.Ordinal)).Cells[spills]);   // positive control: NEW2022 has spills
        Assert.False(LiveTopQueriesMath.Readable(LiveTopQueriesSamples.Probe("new2022-probe") with { HasDop = false }));
        Assert.True(LiveTopQueriesMath.Readable(LiveTopQueriesSamples.Probe("old2017-probe")));
        Assert.Equal(LiveCardText.TopQueriesVersionUnsupported,
            LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.NotOnThisVersion, 60), LiveTopSort.Cpu).Status);
    }

    /// <summary>TQ-12: nothing ran in the window (B is the same read as A): no row, "no statement ran in this window".</summary>
    [Fact]
    public void TQ12_no_run_in_the_window_says_so()
    {
        var a = LiveTopQueriesSamples.Snap("old2017-a");
        var diff = LiveTopQueriesMath.Diff(a, a, LiveTopQueriesSamples.Probe("old2017-probe"));
        Assert.Empty(diff.Rows);
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("old2017-probe"),
            Result: LiveTopQueriesMath.Final(diff, Array.Empty<LiveQsDetail>())), LiveTopSort.Cpu);
        Assert.EndsWith(": " + LiveCardText.TopQueriesNoneRan, shape.Status, StringComparison.Ordinal);
        Assert.Empty(shape.Rows);
    }

    /// <summary>
    /// TQ-16 as Y-TQ1 restates T11: the stats read leaves out a NULL or zero query hash (TRIPWIRE over the const text), the
    /// captures hold none, and the panel says so.
    /// </summary>
    [Fact]
    public void TQ16_a_statement_with_no_query_hash_is_not_counted_and_the_panel_says_so()
    {
        foreach (var sql in new[] { LiveSessionSampler.QueryStatsSql, LiveSessionSampler.QueryStatsNoSpillsSql })
            Assert.Contains("WHERE qs.query_hash IS NOT NULL AND qs.query_hash <> 0x0000000000000000\nGROUP BY qs.query_hash;", sql, StringComparison.Ordinal);
        foreach (var n in new[] { "new2022-a", "new2022-b", "old2017-a", "old2017-b" })
            Assert.DoesNotContain(LiveTopQueriesSamples.Snap(n).Hashes, h => h.QueryHash == 0);
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesSamples.NewResult()), LiveTopSort.Cpu);
        foreach (var note in new[] { LiveCardText.TopQueriesNoHashNote, LiveCardText.TopQueriesGroupNote, LiveCardText.TopQueriesRecompileNote, LiveCardText.TopQueriesRunningNote, LiveCardText.TopQueriesAdHocNote })
            Assert.Contains(note, shape.Notes);
        // Gate rulings Q9 (the TQ-17 note as the gate proved it live) and Q2 (build ruling 5, shown always), word for word.
        Assert.Equal("Statements compiled on every run show their last run only: their row reads 'not measured' or a single run.", LiveCardText.TopQueriesRecompileNote);
        Assert.Equal("With 'optimize for ad hoc workloads' on, a statement's first run in the window is not counted.", LiveCardText.TopQueriesAdHocNote);
        var empty = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("old2017-probe"),
            Result: LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("old2017-a"), LiveTopQueriesSamples.Snap("old2017-a"), LiveTopQueriesSamples.Probe("old2017-probe")), Array.Empty<LiveQsDetail>())), LiveTopSort.Cpu);
        Assert.Contains(LiveCardText.TopQueriesAdHocNote, empty.Notes);                                  // shown always, a window with no run too
    }

    /// <summary>
    /// T8 option (a), Y-TQ1 point 4: the details batch's monitoring flag (MonitoringStatementRule, in the SQL) takes the
    /// capture's monitoring statement out of the rows, and the panel says how many and how much CPU. Mutation: Final keeps
    /// flagged rows (RED).
    /// </summary>
    [Fact]
    public void T8_monitoring_statements_leave_the_rows_and_are_counted()
    {
        var r = LiveTopQueriesSamples.NewResult();
        Assert.True(r.DetailsRead);
        Assert.DoesNotContain(r.Rows, x => x.QueryHash == LiveTopQueriesSamples.NewM1);
        Assert.Equal(1, r.MonitoringCount);
        Assert.Equal((2155 - 734) / 1000.0, r.MonitoringCpuMs, 6);
        Assert.Contains(r.Rows, x => x.QueryHash == LiveTopQueriesSamples.NewS1 && x.Detail != null);   // positive control: detail attached
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"), Result: r), LiveTopSort.Cpu);
        Assert.Contains(shape.Notes, n => n.StartsWith("1 monitoring statement left out of the top 40, 1 ms CPU.", StringComparison.Ordinal));   // Q10: singular
        Assert.Contains(MonitoringStatementRule.IsMonitoring, LiveSessionSampler.QueryStatsDetailSql, StringComparison.Ordinal);
        // A details batch that did not answer: no row is left out, and the panel says the filter is missing.
        var unread = LiveTopQueriesMath.Final(LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), LiveTopQueriesSamples.Snap("new2022-b"), LiveTopQueriesSamples.Probe("new2022-probe")), null);
        Assert.False(unread.DetailsRead);
        Assert.Contains(unread.Rows, x => x.QueryHash == LiveTopQueriesSamples.NewM1);
        Assert.Contains(LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"), Result: unread), LiveTopSort.Cpu).Notes,
            n => n.StartsWith("The details batch did not answer", StringComparison.Ordinal));
    }

    /// <summary>The order: measured rows by the sort key (largest first), the labelled rows after; the details go to the 40 with the most CPU.</summary>
    [Fact]
    public void The_rows_sort_by_each_key_and_the_details_take_the_most_CPU()
    {
        var diff = LiveTopQueriesMath.Diff(LiveTopQueriesSamples.Snap("new2022-a"), LiveTopQueriesSamples.Snap("new2022-b"), LiveTopQueriesSamples.Probe("new2022-probe"));
        foreach (var sort in Enum.GetValues<LiveTopSort>())
        {
            var order = LiveTopQueriesMath.Order(diff.Rows, sort);
            var measured = order.TakeWhile(r => r.Kind == LiveTopKind.Measured).ToList();
            Assert.Equal(diff.Rows.Count(r => r.Kind == LiveTopKind.Measured), measured.Count);
            for (int i = 1; i < measured.Count; i++)
                Assert.True(LiveTopQueriesMath.SortValue(measured[i - 1], sort) >= LiveTopQueriesMath.SortValue(measured[i], sort), sort.ToString());
        }
        Assert.Equal(LiveTopQueriesSamples.NewS1, LiveTopQueriesMath.DetailHashes(diff)[0]);   // the most CPU in the window
        var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesSamples.NewResult()), LiveTopSort.Executions);
        Assert.Equal("query hash 0x0362D136C617CE57", shape.Rows[0].Statement);   // 12 runs, the most in the window (ties by hash); no detail read for it
        Assert.Contains("lt-tq3-s1", LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, LiveTopQueriesSamples.Probe("new2022-probe"),
            Result: LiveTopQueriesSamples.NewResult()), LiveTopSort.Cpu).Rows[0].Statement, StringComparison.Ordinal);   // the most CPU
        Assert.True(shape.Sorts.Single(s => s.Key == LiveTopSort.Executions).Active);
    }

    /// <summary>Y-TQ1 point 4: the details batch's parameters: @q1 to @q40, binary(8), big-endian, padded with NULL.</summary>
    [Fact]
    public void The_details_batch_sends_40_binary_8_parameters()
    {
        var cmd = new SqlCommand();
        LiveSessionSampler.AddDetailParameters(cmd.Parameters, new[] { LiveTopQueriesSamples.NewS1 });
        Assert.Equal(40, cmd.Parameters.Count);
        Assert.Equal(SqlDbType.Binary, cmd.Parameters["@q1"].SqlDbType);
        Assert.Equal(Convert.FromHexString("D77FCF5D176862BD"), (byte[])cmd.Parameters["@q1"].Value);
        Assert.Equal(DBNull.Value, cmd.Parameters["@q40"].Value);
        Assert.Throws<InvalidOperationException>(() => LiveSessionSampler.AddDetailParameters(new SqlCommand().Parameters, Enumerable.Range(0, 41).Select(i => (ulong)i).ToList()));
    }

    // ── Z-TQ1: the probe and the warning (rows TQ-20, TQ-21) ──

    /// <summary>
    /// Z-TQ1 point 2 with build ruling 4 (gate ruling Q2): the estimate is 8 µs an entry a read and a press reads the plan
    /// cache three times (read A, read B, the details batch); a press asks first above 50,000 entries or when the count was
    /// not read, with the ruling's words. Mutations: the confirm skipped above 50,000 (RED here and in the page row); the
    /// estimate back to one read (RED).
    /// </summary>
    [Fact]
    public void TQ20_the_estimate_and_the_question()
    {
        Assert.Equal(1280, LiveTopQueriesMath.EstimateReadMs(160_000), 6);
        Assert.Equal(3, LiveTopQueriesMath.ReadsPerPress);
        Assert.False(LiveTopQueriesMath.NeedsConfirm(49_999));
        Assert.False(LiveTopQueriesMath.NeedsConfirm(50_000));
        Assert.True(LiveTopQueriesMath.NeedsConfirm(50_001));
        Assert.True(LiveTopQueriesMath.NeedsConfirm(null));
        Assert.Equal("This server holds 160,000 cached plans. This press reads the plan cache three times: about 3.8 s of server CPU in all. Read anyway?", LiveCardText.TopQueriesConfirm(160_000));
        Assert.Equal("This server holds 50,001 cached plans. This press reads the plan cache three times: about 1.2 s of server CPU in all. Read anyway?", LiveCardText.TopQueriesConfirm(50_001));
        Assert.Equal("The plan cache size could not be read. This press reads the plan cache three times: up to about 3.8 s of server CPU in all. Read anyway?", LiveCardText.TopQueriesConfirm(null));
    }

    private static (object Page, LiveSessionSampler Sampler, List<LiveQsAsk> Asks) PageWithReads(Func<LiveQsAsk, LiveQsResult> answer)
    {
        var page = RuntimeHelpers.GetUninitializedObject(Page);
        Page.GetField("_cursor", Any)!.SetValue(page, new LiveCursor());
        Page.GetField("_target", Any)!.SetValue(page, LiveSampleFixtures.Target());
        var sampler = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance);
        Page.GetProperty("Sampler", Any)!.SetValue(page, sampler);
        Page.GetProperty("Logger", Any)!.SetValue(page, typeof(NullLogger<>).MakeGenericType(Page).GetField("Instance")!.GetValue(null));
        new LiveCardTests.SeamRenderer(new LiveCardTests.SignalDispatcher()).Attach((IComponent)page);
        typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, true);   // StateHasChanged renders nothing
        var asks = new List<LiveQsAsk>();
        sampler.ReadQueryStatsForTests = (t, ask, ct) => { lock (asks) asks.Add(ask); return Task.FromResult(answer(ask)); };
        return (page, sampler, asks);
    }

    private static Func<LiveQsAsk, LiveQsResult> Answers(long? entries) => ask => ask.Part switch
    {
        LiveQsPart.Probe => LiveTopQueriesSamples.ProbeResult("new2022-probe", entries),
        LiveQsPart.Detail => LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs("new2022-detail").Sets, LiveQsPart.Detail),
        _ => LiveTopQueriesSamples.SnapResult("new2022-a"),
    };

    private static LiveTopQueriesView? Tq(object page) => (LiveTopQueriesView?)Page.GetField("_tq", Any)!.GetValue(page);
    private static Task Press(object page, int seconds) => (Task)Page.GetMethod("OnTopQueriesAsync", Any)!.Invoke(page, new object[] { seconds })!;
    private static void Reset(object page) => Page.GetMethod("ResetTopQueries", Any)!.Invoke(page, null);

    /// <summary>
    /// TQ-20, TQ-21 by seam on the page: 49,999 entries reads A at once; 50,001 and an unread count stop at the question,
    /// having read only the probe; Read then reads A; Cancel reads nothing more and leaves the panel idle. Mutation: the
    /// confirm skipped above 50,000 (RED).
    /// </summary>
    [Fact]
    public async Task TQ20_TQ21_the_page_asks_before_reading_a_big_cache()
    {
        var (small, _, smallAsks) = PageWithReads(Answers(49_999));
        var run = Press(small, 60);
        Assert.Equal(new[] { LiveQsPart.Probe, LiveQsPart.Stats }, smallAsks.Select(a => a.Part));
        Assert.Equal(LiveTopPhase.Waiting, Tq(small)!.Phase);
        Assert.True(smallAsks[1].Spills);                                     // NEW2022's probe: QueryStatsSql
        Reset(small);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var entries in new long?[] { 50_001, null })
        {
            var (page, _, asks) = PageWithReads(Answers(entries));
            await Press(page, 300).WaitAsync(TimeSpan.FromSeconds(10));       // returns at the question
            Assert.Equal(new[] { LiveQsPart.Probe }, asks.Select(a => a.Part));
            Assert.Equal(LiveTopPhase.Confirm, Tq(page)!.Phase);
            var shape = LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu);
            Assert.True(shape.ShowConfirm);
            Assert.Equal(LiveCardText.TopQueriesConfirm(entries), shape.ConfirmText);
            if (entries == null)
            {
                Page.GetMethod("OnTopQueriesCancel", Any)!.Invoke(page, null);   // TQ-21
                Assert.Null(Tq(page));
                await ((Task)Page.GetMethod("OnTopQueriesConfirmAsync", Any)!.Invoke(page, null)!).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Single(asks);                                          // no read after Cancel
                Assert.Equal(LiveCardText.TopQueriesIntro, LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu).Status);
            }
            else
            {
                var confirmed = (Task)Page.GetMethod("OnTopQueriesConfirmAsync", Any)!.Invoke(page, null)!;
                Assert.Equal(new[] { LiveQsPart.Probe, LiveQsPart.Stats }, asks.Select(a => a.Part));
                Assert.Equal(LiveTopPhase.Waiting, Tq(page)!.Phase);
                Assert.Equal(300, Tq(page)!.WindowSeconds);
                Reset(page);
                await confirmed.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    /// <summary>
    /// TQ-10, TQ-14, TQ-15, T22 by seam on the page (the real Task.Delay of the window): during the window, Cancel (the one
    /// reset Follow and DisposeAsync call, LiveCursorTests.T7_the_busiest_statements_reset_in_one_place) ends the wait at once
    /// and read B never runs, and read A is dropped; a second press replaces the first; closing or changing the card does not
    /// touch the window. Mutation: the wait given no token (RED: the run does not end at the reset).
    /// </summary>
    [Fact]
    public async Task TQ10_TQ14_TQ15_only_the_reset_ends_a_window_and_read_B_never_runs_after_it()
    {
        var (page, _, asks) = PageWithReads(Answers(8));
        var first = Press(page, 60);
        Assert.Equal(LiveTopPhase.Waiting, Tq(page)!.Phase);
        Assert.NotNull(Tq(page)!.A);
        Assert.Equal("reading again at " + LiveCardText.ClockTime(Tq(page)!.A!.ServerLocal.AddSeconds(60)) + " server time",
            LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu).Status);
        Assert.True(LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu).Busy);   // Cancel shows

        // TQ-15: the card closes and another session is selected: the window goes on.
        Page.GetMethod("ResetCard", Any)!.Invoke(page, new object[] { false });
        Page.GetMethod("ResetCard", Any)!.Invoke(page, new object[] { true });
        Assert.Equal(LiveTopPhase.Waiting, Tq(page)!.Phase);
        Assert.False(first.IsCompleted);
        Assert.False(((CancellationTokenSource)Page.GetField("_tqCts", Any)!.GetValue(page)!).IsCancellationRequested);

        // TQ-14: a second press cancels the first and starts its own window.
        var second = Press(page, 300);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, asks.Count);                                          // probe, A; probe, A: no B for the first
        Assert.Equal(300, Tq(page)!.WindowSeconds);
        Assert.Equal(LiveTopPhase.Waiting, Tq(page)!.Phase);

        // TQ-10, T22: Cancel ends the wait at once; B never runs; nothing is held.
        Page.GetMethod("OnTopQueriesCancel", Any)!.Invoke(page, null);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, asks.Count);
        Assert.DoesNotContain(asks, a => a.Part == LiveQsPart.Detail);
        Assert.Null(Tq(page));
        Assert.Null(Page.GetField("_tqCts", Any)!.GetValue(page));
    }

    /// <summary>TQ-11: read A refused (no VIEW SERVER STATE): "not available (permission)", no table, no wait.</summary>
    [Fact]
    public async Task TQ11_a_refused_read_shows_permission_and_no_partial_table()
    {
        var (page, _, asks) = PageWithReads(ask => ask.Part == LiveQsPart.Probe ? LiveTopQueriesSamples.ProbeResult("new2022-probe") : LiveQsResult.Refused);
        await Press(page, 60).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, asks.Count);
        Assert.Equal(LiveTopPhase.Failed, Tq(page)!.Phase);
        Assert.Equal(LiveTopFailure.Permission, Tq(page)!.Failure);
        var shape = LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu);
        Assert.Equal(LiveCardText.NotAvailablePermission, shape.Status);
        Assert.Empty(shape.Rows);
        var (refused, _, refusedAsks) = PageWithReads(_ => LiveQsResult.Refused);   // the probe itself refused
        await Press(refused, 60).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(refusedAsks);
        Assert.Equal(LiveTopFailure.Permission, Tq(refused)!.Failure);
    }

    /// <summary>
    /// Gate ruling Q8 (row TQ-25) by seam on the page: the probe's entry count refused (the captured CONNECT-only login:
    /// entries NULL, status 2) is "not available (permission)" at once: no question, no read A. Mutation: the status test
    /// removed (RED: the page asks to confirm).
    /// </summary>
    [Fact]
    public async Task TQ25_a_refused_entry_count_is_permission_at_once_with_no_question()
    {
        var (page, _, asks) = PageWithReads(ask => ask.Part == LiveQsPart.Probe ? LiveTopQueriesSamples.ProbeResult("new2022-probe-permission") : LiveTopQueriesSamples.SnapResult("new2022-a"));
        await Press(page, 60).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { LiveQsPart.Probe }, asks.Select(a => a.Part));
        Assert.Equal(LiveTopPhase.Failed, Tq(page)!.Phase);
        Assert.Equal(LiveTopFailure.Permission, Tq(page)!.Failure);
        var shape = LiveCardText.TopQueries(Tq(page), LiveTopSort.Cpu);
        Assert.False(shape.ShowConfirm);
        Assert.Equal(LiveCardText.NotAvailablePermission, shape.Status);
        Assert.Empty(shape.Rows);
    }

    /// <summary>Read A answers new2022-a, read B new2022-b; the details batch answers new2022-detail, or is refused.</summary>
    private static Func<LiveQsAsk, LiveQsResult> Window(bool detailsRefused)
    {
        int stats = 0;
        return ask => ask.Part switch
        {
            LiveQsPart.Probe => LiveTopQueriesSamples.ProbeResult("new2022-probe"),
            LiveQsPart.Detail => detailsRefused ? LiveQsResult.Refused : LiveSampleFixtures.Qs(LiveSampleFixtures.LoadQs("new2022-detail").Sets, LiveQsPart.Detail),
            _ => LiveTopQueriesSamples.SnapResult(Interlocked.Increment(ref stats) == 1 ? "new2022-a" : "new2022-b"),
        };
    }

    /// <summary>
    /// Gate ruling Q3 (rows TQ-26, TQ-27) by seam on the page, its wait through DelayForTests (the only change to the real
    /// path): the window ends, read B runs once with @since = read A's local clock (Q1), the diff, the details batch for
    /// DetailHashes, Final applied (the monitoring statement left out), Done, read A dropped (T22). The details batch refused:
    /// Done, DetailsRead false, the note. Mutations: Final skipped (g24: RED), read B's @since left NULL (RED).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TQ26_TQ27_the_window_ends_and_the_page_reads_B_diffs_reads_details_and_is_done(bool detailsRefused)
    {
        var (page, _, asks) = PageWithReads(Window(detailsRefused));
        var waits = new List<TimeSpan>();
        Page.GetProperty("DelayForTests", Any)!.SetValue(page, (Func<TimeSpan, CancellationToken, Task>)((t, ct) => { lock (waits) waits.Add(t); return Task.CompletedTask; }));
        await Press(page, 60).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { TimeSpan.FromSeconds(60) }, waits);                // the one wait, the window's length
        Assert.Equal(new[] { LiveQsPart.Probe, LiveQsPart.Stats, LiveQsPart.Stats, LiveQsPart.Detail }, asks.Select(a => a.Part));
        var a = LiveTopQueriesSamples.Snap("new2022-a");
        Assert.Null(asks[1].Since);                                           // read A: @since NULL
        Assert.Equal(a.ServerLocal, asks[2].Since);                           // read B: A's local clock (Q1)
        var probe = LiveTopQueriesSamples.Probe("new2022-probe");
        var diff = LiveTopQueriesMath.Diff(a, LiveTopQueriesSamples.Snap("new2022-b"), probe);
        Assert.Equal(LiveTopQueriesMath.DetailHashes(diff), asks[3].Hashes);
        var view = Tq(page)!;
        Assert.Equal(LiveTopPhase.Done, view.Phase);
        Assert.Null(view.A);                                                  // T22
        var expected = LiveTopQueriesMath.Final(diff, detailsRefused ? null : LiveTopQueriesSamples.Details());
        Assert.Equal(expected.Rows.Select(r => r.QueryHash), view.Result!.Rows.Select(r => r.QueryHash));
        Assert.Equal(!detailsRefused, view.Result.DetailsRead);
        Assert.Equal(detailsRefused ? 0 : 1, view.Result.MonitoringCount);   // the monitoring statement left out only when the batch answered
        Assert.Equal(detailsRefused, view.Result.Rows.Any(r => r.QueryHash == LiveTopQueriesSamples.NewM1));
        var shape = LiveCardText.TopQueries(view, LiveTopSort.Cpu);
        Assert.StartsWith("over 13.5 s", shape.Status, StringComparison.Ordinal);
        Assert.Contains(shape.Costs, c => c.StartsWith("Second read: ", StringComparison.Ordinal));
        if (detailsRefused)
        {
            Assert.Contains(shape.Notes, n => n.StartsWith("The details batch did not answer", StringComparison.Ordinal));
            Assert.DoesNotContain(shape.Costs, c => c.StartsWith("Details: ", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(shape.Costs, c => c.StartsWith("Details: ", StringComparison.Ordinal));
            Assert.Contains(shape.Rows, r => r.Statement.Contains("lt-tq3-s1", StringComparison.Ordinal));
        }
    }

    // ── T4: the card plan's mode 3 ──

    /// <summary>
    /// T4: mode 3 is its own IF block, and the cached block's ELSE names mode 2, so no other mode runs mode 2's read
    /// (TRIPWIRE over the const text, not the guarantee: the live run is LiveTopQueriesLiveTests). The captured mode-3 reads:
    /// the statement's plan (part 3, its label), and an evicted plan handle ("no plan cached for this statement now").
    /// Mutation: the ELSE left bare (RED).
    /// </summary>
    [Fact]
    public void T4_mode_3_has_its_own_block_and_mode_2_is_named()
    {
        var sql = LiveSessionSampler.CardPlanSql;
        Assert.Contains("IF @mode = 3\nBEGIN\n", sql, StringComparison.Ordinal);
        Assert.Contains("        ELSE IF @mode = 2\n", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("        ELSE\n", sql, StringComparison.Ordinal);
        Assert.Contains("sys.dm_exec_text_query_plan(@ph, @so, @eo)", sql, StringComparison.Ordinal);
        var plan = LiveTopQueriesSamples.TopQueryPlan("plan-topquery");
        Assert.Equal((byte)3, Assert.Single(plan.Plans).Part);
        Assert.Contains("lt-tq3-s1", plan.Plans[0].PlanXml, StringComparison.Ordinal);   // the right statement's plan
        Assert.Equal(LiveCardText.TopQueryPlanLabel, LiveCardText.PlanResult(plan, false).Label);
        var evicted = LiveTopQueriesSamples.TopQueryPlan("plan-topquery-evicted");
        Assert.Empty(evicted.Plans);
        Assert.Equal(LiveCardText.NoPlanCachedNow, LiveCardText.PlanResult(evicted, false).Status);
        var detail = LiveTopQueriesSamples.Details().Single(d => d.QueryHash == LiveTopQueriesSamples.NewS1);
        var ask = LiveCardAsk.ForTopQuery(detail)!;
        Assert.Equal(detail.PlanHandle, ask.PlanHandle);
        Assert.Null(ask.Handle);
        Assert.Null(LiveCardAsk.ForTopQuery(detail with { PlanHandle = null }));
    }

    /// <summary>The panel's costs (TQ3): each read that ran shows its own CPU; the window's real length and ends are stated.</summary>
    [Fact]
    public void TQ3_every_read_shows_its_cost_and_the_window_its_real_length()
    {
        var views = LiveTopQueriesSamples.Views();
        var done = LiveCardText.TopQueries(views[7], LiveTopSort.Cpu);
        Assert.Equal(new[] { "Plan cache size (123 cached plans): 11 ms CPU", "First read: 1,234 ms CPU", "Second read: under 1 ms CPU", "Details: 5 ms CPU" }, done.Costs);
        Assert.StartsWith("over 13.5 s, from 18:46:41 to 18:46:55 server time", done.Status, StringComparison.Ordinal);
        var withPlan = LiveCardText.TopQueries(views[8], LiveTopSort.Cpu);
        Assert.Equal("Plan, read now at 16:26:41 server time: 13 ms CPU; " + LiveCardText.TopQueryPlanLabel, withPlan.PlanStatus);
        Assert.Equal(LiveCardText.TopQueriesIntro, LiveCardText.TopQueries(null, LiveTopSort.Cpu).Status);
        Assert.Equal(LiveCardText.TopQueriesHeading, done.Heading);
    }
}
