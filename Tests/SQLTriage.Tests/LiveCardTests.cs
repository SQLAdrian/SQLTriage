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
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Step 3's card inputs (lane live-sessions-timeline-bubbles): rings and Query Store results for LiveCardTests and the de-DE
/// enumeration in LiveLaneGeometryTests. Rings are made from the product's composed samples over the real NEW2022 captures
/// (LiveBubbleSamples); a Query Store result is the shared reader's own record types, as QueryStoreTrendStateTests makes them.
/// </summary>
internal static class LiveCardSamples
{
    internal static readonly DateTime T0 = new(2026, 11, 22, 1, 0, 0, DateTimeKind.Utc);

    /// <summary><paramref name="n"/> Data samples 2 s apart; the burner's row only in those <paramref name="working"/> picks; a break before <paramref name="breakAt"/>.</summary>
    internal static LiveSample[] Ring(int n, Func<int, bool> working, int breakAt = -1, Func<int, int>? dropped = null)
    {
        var s = LiveBubbleSamples.Second();
        var row = LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner);
        var list = new List<LiveSample>();
        for (int i = 0; i < n; i++)
        {
            var t = T0.AddSeconds(2 * i + (breakAt >= 0 && i >= breakAt ? 8 : 0));   // 8 s more than 3 ticks of 2 s: a break (LiveLaneGeometry.Joined)
            list.Add(s with
            {
                ServerUtc = t, ServerLocal = t.AddHours(13), TickSeconds = 2,
                Rows = working(i) ? new[] { row } : Array.Empty<LiveSessionRow>(),
                RowsDropped = dropped?.Invoke(i) ?? 0,
            });
        }
        return list.ToArray();
    }

    internal static LiveSessionKey BurnerKey => LiveSessionKey.Of(LiveBubbleSamples.Row(LiveBubbleSamples.Second(), LiveBubbleSamples.Burner));

    internal const string Hash = "0x00000000000000A7";

    internal static QueryStoreTrendWindow Window => QueryStoreTrendWindow.EndingAt(new DateTimeOffset(2026, 11, 22, 1, 30, 0, TimeSpan.Zero));

    /// <summary>A database outcome in <paramref name="state"/> (read states carry a trend with three hours and a plan change).</summary>
    internal static QueryStoreTrendResult Result(QueryStoreDbState state, bool history = true, bool truncated = false, bool tooOld = false)
    {
        var w = Window;
        var queries = new Dictionary<string, QueryStoreQueryTrend>(StringComparer.OrdinalIgnoreCase);
        if (state is QueryStoreDbState.ReadWrite or QueryStoreDbState.ReadOnly && history)
        {
            var p10 = new QueryStorePlanSpan(10, w.FromUtc, w.FromUtc.AddHours(100));
            var p11 = new QueryStorePlanSpan(11, w.FromUtc.AddHours(100), w.FromUtc.AddHours(100));
            queries[Hash] = new QueryStoreQueryTrend
            {
                QueryHash = Hash,
                Intervals = new[]
                {
                    new QueryStoreInterval(w.FromUtc, w.FromUtc.AddHours(1), 3, 3000, 300, 30, new long[] { 10 }, new long[] { 10 }),
                    new QueryStoreInterval(w.FromUtc.AddHours(50), w.FromUtc.AddHours(51), 1200, 2_400_000, 1000, 9, new long[] { 10 }, Array.Empty<long>()),
                    new QueryStoreInterval(w.FromUtc.AddHours(100), w.FromUtc.AddHours(101), 6, 600, 60, 6, new long[] { 10, 11 }, new long[] { 11 }),
                },
                Plans = new[] { p10, p11 },
            };
        }
        var db = new QueryStoreDatabaseTrend
        {
            DbId = 5, Database = "Sales", State = state, ServerTooOld = tooOld, StateDesc = state == QueryStoreDbState.ReadOnly ? "READ_ONLY" : "RECOVERING",
            CaptureMode = "AUTO", IntervalMinutes = 60, Truncated = truncated, Queries = queries,
            Error = state == QueryStoreDbState.ReadFailed ? "Execution Timeout Expired." : null,
        };
        return new QueryStoreTrendResult { Window = w, Databases = new[] { db } };
    }

    internal static LiveCardResult Card(string name, LiveCardPart part) => LiveSampleFixtures.Card(LiveSampleFixtures.LoadCard(name).Sets, part);
}

/// <summary>
/// Lane live-sessions-timeline-bubbles (step 3, 4.3 to 4.5; meta evidence/live-sessions-timeline-2026-11-19/
/// BRIEF-step3-live-timeline-bubbles.md, shape rows S1 to S5, H1, H2, Q1r to Q16r, P1r to P9r, C1, with the critic rulings
/// named on each test): the card's pure text (LiveCardText), its history (LiveSessionHistory), the card batch's mapper over
/// the REAL NEW2022 card captures, and the page's card reads by seam (a page object made without its renderer). Declared
/// mutations, each RED here: the plan's start_time test dropped (P1r); OnPlanAsync's generation test dropped (P6r);
/// SelectSession's same-key test dropped (Q6r); ConnectionId on the plan viewer (F7); Sample="_lastData" on the bubbles (X3).
/// </summary>
public sealed class LiveCardTests
{
    private const string PageType = "SQLTriage.Pages.SessionsTimeline";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static Type Page => typeof(LiveCursor).Assembly.GetType(PageType, throwOnError: true)!;

    // ── H rows: the session's last 15 minutes, from memory ──

    [Fact]
    public void H1_one_cell_per_sample_coloured_where_the_session_worked_and_a_gap_at_a_break()
    {
        var ring = LiveCardSamples.Ring(450, i => i % 45 == 0);   // 450 samples 2 s apart: the whole 15 minutes
        var h = LiveSessionHistory.Of(ring, LiveCardSamples.BurnerKey, null);
        var cells = h.Cells.Where(c => c.SampleIndex >= 0).ToList();
        Assert.Equal(450, h.Samples);
        Assert.Equal(h.Samples, cells.Count);
        Assert.Equal(cells.Count, cells.Select(c => c.SampleIndex).Distinct().Count());
        Assert.Equal(10, h.Working);
        Assert.Equal(10, cells.Count(c => c.Class.StartsWith("live-band ", StringComparison.Ordinal)));
        Assert.Equal(cells.Count - 10, cells.Count(c => c.Class == LiveSessionHistory.NotWorkingClass));
        Assert.DoesNotContain(h.Cells, c => c.Class == LiveLaneGeometry.NotReadClass);
        var broken = LiveSessionHistory.Of(LiveCardSamples.Ring(20, i => i % 2 == 0, breakAt: 10), LiveCardSamples.BurnerKey, null);
        Assert.Single(broken.Cells, c => c.Class == LiveLaneGeometry.NotReadClass && c.Title == LiveCardText.Gap && c.SampleIndex == -1);
        Assert.Equal(20, broken.Cells.Count(c => c.SampleIndex >= 0));
        Assert.Contains("working in 10 of", h.Summary, StringComparison.Ordinal);
        Assert.NotEmpty(LiveSessionHistory.Of(LiveCardSamples.Ring(3, _ => true), LiveCardSamples.BurnerKey, null).CpuLines);
        Assert.Equal(LiveCardText.NotInRing, LiveSessionHistory.Of(Array.Empty<LiveSample>(), LiveCardSamples.BurnerKey, null).Summary);

        // H1 restated (gate round 1 ruling R6): an idle holder's rows (the capture's head, idle in a transaction) are drawn
        // with its band but are not "working". Mutation: every row counted as working (RED).
        var head = LiveBubbleSamples.Row(LiveBubbleSamples.Second(), LiveBubbleSamples.Head);
        Assert.Equal(LiveBand.IdleInTransaction, head.Band);   // the scenario is real in the capture
        var idleRing = LiveCardSamples.Ring(10, _ => true).Select(s => s with { Rows = new[] { head } }).ToArray();
        var idle = LiveSessionHistory.Of(idleRing, LiveSessionKey.Of(head), null);
        Assert.Equal(10, idle.Samples);
        Assert.Equal(0, idle.Working);
        Assert.Contains("working in 0 of 10 samples", idle.Summary, StringComparison.Ordinal);
        Assert.Equal(10, idle.Cells.Count(c => c.Class == LiveLaneGeometry.BandClass(LiveBand.IdleInTransaction)));
    }

    [Fact]
    public void H2_a_sample_that_dropped_rows_is_not_kept_not_not_working()
    {
        var ring = LiveCardSamples.Ring(5, i => i == 0, dropped: i => i == 3 ? 7 : 0);
        var h = LiveSessionHistory.Of(ring, LiveCardSamples.BurnerKey, null);
        var c3 = Assert.Single(h.Cells, c => c.SampleIndex == 3);
        Assert.Equal(LiveLaneGeometry.NotKeptClass, c3.Class);
        Assert.EndsWith(LiveCardText.NotKept(7), c3.Title, StringComparison.Ordinal);
        Assert.Equal(LiveSessionHistory.NotWorkingClass, Assert.Single(h.Cells, c => c.SampleIndex == 2).Class);
    }

    [Fact]
    public void H3_pinned_the_history_stops_at_the_shown_sample_and_does_not_follow_new_samples()
    {
        // Card render ruling D2 (row H3). Mutation: the cut dropped (RED).
        const int k = 20;
        var ring = LiveCardSamples.Ring(40, i => i % 3 == 0);
        var pinned = LiveSessionHistory.Of(ring, LiveCardSamples.BurnerKey, ring[k].ServerUtc);
        var upToK = LiveSessionHistory.Of(ring.Take(k + 1).ToArray(), LiveCardSamples.BurnerKey, null);
        Assert.Equal(k + 1, pinned.Samples);
        Assert.Equal(7, pinned.Working);                                  // samples 0, 3, ..., 18 of 0..20
        Assert.Equal(upToK.Summary, pinned.Summary);
        Assert.Equal(upToK.Cells, pinned.Cells);
        // New samples arrive: the pinned card's strip and "N of M" do not change.
        var later = LiveCardSamples.Ring(60, i => i % 3 == 0);
        var stillPinned = LiveSessionHistory.Of(later, LiveCardSamples.BurnerKey, later[k].ServerUtc);
        Assert.Equal(pinned.Summary, stillPinned.Summary);
        Assert.Equal(pinned.Cells, stillPinned.Cells);
        // Live (the newest sample on show) is the whole ring.
        Assert.Equal(60, LiveSessionHistory.Of(later, LiveCardSamples.BurnerKey, later[^1].ServerUtc).Samples);
        // TRIPWIRE (characters over the card's source), not the guarantee: the card cuts at the sample it shows.
        Assert.Contains("LiveSessionHistory.Of(Ring, Selected, Sample?.ServerUtc)", RepoFile("Components", "Shared", "LiveSessionCard.razor"), StringComparison.Ordinal);
    }

    // ── S rows: who and now ──

    [Fact]
    public void S1_to_S4_the_card_fills_now_from_the_shown_sample_and_says_why_when_it_cannot()
    {
        var s = LiveBubbleSamples.Second();
        var key = LiveCardSamples.BurnerKey;
        var ring = new[] { LiveBubbleSamples.First(), s };
        var shape = LiveCardText.Build(s, ring, key, "SELECT 1", false);
        Assert.True(shape.InSample);
        Assert.Equal("", shape.NowNote);
        Assert.Contains(shape.Now, r => r.Label == "State" && r.Value == SessionWaitBands.Label(LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner)));
        Assert.Equal("SELECT 1", shape.Statement);
        Assert.True(shape.CanFullQuery);
        Assert.True(shape.CanPlan);
        var absent = s with { Rows = Array.Empty<LiveSessionRow>() };
        var s2 = LiveCardText.Build(absent, ring, key, null, false);
        Assert.Equal(LiveCardText.NotWorking, s2.NowNote);                                           // S2
        Assert.Equal("LssBurner", s2.Who.Single(r => r.Label == "Program").Value);                    // who from the ring
        Assert.False(s2.CanFullQuery);
        Assert.Equal(LiveCardText.NotInSample, s2.PlanNote);                                         // P8r
        Assert.Equal(LiveCardText.NotInSample, s2.FullQueryNote);                                    // P8r (gate round 1, gm33)
        Assert.Equal(LiveCardText.NotKept(3), LiveCardText.Build(absent with { RowsDropped = 3 }, ring, key, null, false).NowNote);   // S3
        Assert.False(LiveCardText.Build(s, ring, key with { LoginTime = key.LoginTime.AddSeconds(1) }, null, false).InSample);      // S4
        Assert.Equal(LiveCardText.PinnedNote, LiveCardText.Build(s, ring, key, null, true).PinnedNote);
        Assert.Equal(LiveCardText.NoSampleYet, LiveCardText.Build(null, ring, key, null, false).NowNote);
    }

    [Fact]
    public void P7r_P9r_the_asks_follow_the_row()
    {
        var s = LiveBubbleSamples.Second();
        var burner = LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner);
        var plan = LiveCardAsk.For(burner, LiveCardPart.Plan)!;
        Assert.False(plan.IdleHolder);
        Assert.Equal(burner.Request!.RequestId, plan.RequestId);
        Assert.Equal(burner.Statement!.StartOffset, plan.StatementStartOffset);
        // P9r: a request with no statement key: Full query disabled, Plan reads the live part with no offset test.
        var noKey = burner with { Statement = null };
        Assert.Null(LiveCardAsk.For(noKey, LiveCardPart.FullText));
        var p9 = LiveCardAsk.For(noKey, LiveCardPart.Plan)!;
        Assert.Null(p9.StatementStartOffset);
        Assert.Null(p9.Handle);
        var shape = LiveCardText.Build(s with { Rows = new[] { noKey } }, new[] { s }, LiveSessionKey.Of(noKey), null, false);
        Assert.Equal(LiveCardText.NoStatementHandle, shape.FullQueryNote);
        Assert.True(shape.CanPlan);
        // P7r: the idle holder (no request, a last batch): mode 2 by its handle.
        var head = LiveBubbleSamples.Row(s, LiveBubbleSamples.Head);
        Assert.True(head.Statement!.IsMostRecentBatch);
        var idle = LiveCardAsk.For(head, LiveCardPart.Plan)!;
        Assert.True(idle.IdleHolder);
        Assert.Null(idle.RequestId);
        Assert.Equal(head.Statement.Handle, idle.Handle);
        // A session with neither a request nor a last batch: no plan to read.
        Assert.Null(LiveCardAsk.For(head with { Statement = null }, LiveCardPart.Plan));
    }

    // ── P rows and C1: the card batch's real result sets through the product's mapper ──

    [Fact]
    public void P1r_to_P5r_C1_the_captured_card_sets_map_and_read_as_the_card_says()
    {
        var running = LiveCardSamples.Card("text-running", LiveCardPart.FullText);
        Assert.Equal(LiveReadStatus.Read, running.Live);
        Assert.NotNull(running.Text);
        Assert.NotNull(running.ServerNow);
        Assert.NotNull(running.Cost);
        var t = LiveCardText.TextResult(running);
        Assert.Equal("", t.Status);
        Assert.Equal(running.Text, t.Text);
        Assert.StartsWith("read now at " + LiveCardText.ClockTime(running.ServerNow) + " server time: ", t.Cost, StringComparison.Ordinal);
        Assert.EndsWith(" CPU", t.Cost, StringComparison.Ordinal);

        var live = LiveCardSamples.Card("plan-running", LiveCardPart.Plan);                       // P1r
        Assert.Equal((byte)1, Assert.Single(live.Plans).Part);
        Assert.Equal(LiveCardText.LivePlanLabel, LiveCardText.PlanResult(live, false).Label);
        var ended = LiveCardSamples.Card("plan-ended", LiveCardPart.Plan);                        // P2r
        var cached = Assert.Single(ended.Plans);
        Assert.Equal((byte)2, cached.Part);
        Assert.NotNull(cached.LastRun);
        // P2r and P2r-b (gate round 1 ruling R1): the cached plan's label never says the request has ended (it may still run
        // at a later statement). Mutation: the words put back (RED).
        var endedLabel = LiveCardText.PlanResult(ended, false).Label;
        Assert.Equal("cached plan for this statement, last run " + LiveCardText.ClockTime(cached.LastRun) + ": it may not be the plan that ran", endedLabel);
        Assert.DoesNotContain("has ended", endedLabel, StringComparison.Ordinal);
        var none = LiveCardSamples.Card("plan-none", LiveCardPart.Plan);                          // P3r
        Assert.Empty(none.Plans);
        Assert.Equal(LiveCardText.NoPlanCachedNow, LiveCardText.PlanResult(none, false).Status);
        // P9r (gate round 1 ruling R8): no statement handle, so the batch skips the cached part (cached_status 0) and the live
        // part finds nothing: "no plan available". The real capture whose live part answered, its plan row removed.
        var p9Sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadCard("plan-running"));
        p9Sets[1].Rows.Clear();
        var p9 = LiveSampleFixtures.Card(p9Sets, LiveCardPart.Plan);
        Assert.Equal(LiveReadStatus.Read, p9.Live);
        Assert.Equal(LiveReadStatus.NotAsked, p9.Cached);
        Assert.Equal(LiveCardText.NoPlanAvailable, LiveCardText.PlanResult(p9, false).Status);
        // P7r-empty (R8): an idle holder's last batch with no cached plan (mode 2: live not asked, cached read, no row).
        var ieSets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadCard("plan-idle"));
        ieSets[1].Rows.Clear();
        var idleEmpty = LiveSampleFixtures.Card(ieSets, LiveCardPart.Plan);
        Assert.Equal(LiveReadStatus.NotAsked, idleEmpty.Live);
        Assert.Equal(LiveReadStatus.Read, idleEmpty.Cached);
        Assert.Equal(LiveCardText.NoCachedPlanForLastBatch, LiveCardText.PlanResult(idleEmpty, true).Status);
        var idle = LiveCardSamples.Card("plan-idle", LiveCardPart.Plan);                          // P7r
        Assert.Equal(LiveReadStatus.NotAsked, idle.Live);
        Assert.True(idle.Plans.Count > 1);
        var ip = LiveCardText.PlanResult(idle, true);
        Assert.Equal(LiveCardText.IdlePlansLabel, ip.Label);
        Assert.Equal(idle.Plans.Count, ip.Lines.Count);
        // P4r, measured (q2 S10): a CONNECT-SQL-only login gets status 2 on both parts of Plan and on Full query.
        var pp = LiveCardSamples.Card("plan-permission", LiveCardPart.Plan);
        Assert.Equal(LiveReadStatus.Failed, pp.Live);
        Assert.Equal(LiveCardText.NotAvailablePermission, LiveCardText.PlanResult(pp, false).Status);
        Assert.Equal(LiveCardText.NotAvailablePermission, LiveCardText.TextResult(LiveCardSamples.Card("text-permission", LiveCardPart.FullText)).Status);
        // P5r: a handle the cache no longer holds: no text row (one row removed from a REAL capture).
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadCard("text-ended"));
        sets[1].Rows.Clear();
        var evicted = LiveSampleFixtures.Card(sets, LiveCardPart.FullText);
        Assert.Equal(LiveCardText.NoLongerCached, LiveCardText.TextResult(evicted).Status);
        // C1: the own-cost row missing: "not measured", never 0.
        var noCost = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadCard("plan-running"));
        noCost[2].Rows.Clear();
        Assert.EndsWith("not measured CPU", LiveCardText.PlanResult(LiveSampleFixtures.Card(noCost, LiveCardPart.Plan), false).Cost, StringComparison.Ordinal);
    }

    [Fact]
    public async Task X1_C3_H3_the_card_mapper_refuses_a_shifted_set()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.LoadCard("plan-running"));
        sets[1].Columns["so"]!.ColumnName = "tmp";
        sets[1].Columns["eo"]!.ColumnName = "so";
        sets[1].Columns["tmp"]!.ColumnName = "eo";
        using var r = new DataTableReader(sets);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LiveSessionSampler.MapCardAsync(r, LiveCardPart.Plan, CancellationToken.None));
    }

    [Fact]
    public void P1r_the_live_plan_answers_only_for_the_same_request_and_statement()
    {
        // TRIPWIRE over the batch text (characters, not a parse of T-SQL); the live proof is q2's P1r control (a start time one
        // second off returned no plan, q/q2-*.txt) and the gate's acceptance. Mutation: the start_time test dropped (RED).
        Assert.Contains("WHERE r.session_id = @s AND r.request_id = @rq AND r.start_time = @st AND (@so IS NULL OR r.statement_start_offset = @so) AND p.query_plan IS NOT NULL",
            LiveSessionSampler.CardPlanSql, StringComparison.Ordinal);
        Assert.Contains("N'@s int, @rq int, @st datetime, @so int'", LiveSessionSampler.CardPlanSql, StringComparison.Ordinal);
    }

    // ── Q rows: Query Store, worded only by QueryContextText (C3-H2) ──

    [Fact]
    public void Q_rows_every_database_state_is_worded_by_QueryContextText()
    {
        Assert.Equal(new[] { LiveCardText.NoStatementToLookUp }, LiveCardText.TrendState(null, null));   // Q3r, Q15r
        foreach (var state in Enum.GetValues<QueryStoreDbState>())
        {
            var r = LiveCardSamples.Result(state);
            var (db, q) = r.For(5, LiveCardSamples.Hash);
            var notes = LiveCardText.TrendState(db, q);
            if (!db!.IsRead) Assert.Equal(new[] { QueryContextText.QsStateSentence(db) }, notes);
            else if (state == QueryStoreDbState.ReadOnly) Assert.Equal(QueryContextText.QsStateSentence(db), notes[0]);   // Q12r: drawn and named
            else Assert.Empty(notes);
        }
        Assert.Equal(QueryContextText.QsUnsupportedServer, LiveCardText.TrendState(LiveCardSamples.Result(QueryStoreDbState.Unsupported, tooOld: true).Databases[0], null).Single());   // Q5r
        Assert.Equal(QueryContextText.QsUnsupportedDatabase, LiveCardText.TrendState(LiveCardSamples.Result(QueryStoreDbState.Unsupported).Databases[0], null).Single());          // Q8r
        Assert.Equal(QueryContextText.QsOff, LiveCardText.TrendState(LiveCardSamples.Result(QueryStoreDbState.Off).Databases[0], null).Single());                                   // Q2r
        Assert.StartsWith(QueryContextText.QsReadFailedPrefix, LiveCardText.TrendState(LiveCardSamples.Result(QueryStoreDbState.ReadFailed).Databases[0], null).Single(), StringComparison.Ordinal);   // Q4r
        var nh = LiveCardSamples.Result(QueryStoreDbState.ReadWrite, history: false);
        var (ndb, nq) = nh.For(5, LiveCardSamples.Hash);
        Assert.Equal(QueryContextText.QsNoHistorySentence("AUTO"), LiveCardText.TrendState(ndb, nq).Single());                                                                     // no history, capture named
        var tr = LiveCardSamples.Result(QueryStoreDbState.ReadWrite, truncated: true);
        var (tdb, tq) = tr.For(5, LiveCardSamples.Hash);
        Assert.Equal(QueryContextText.TrendTruncated, LiveCardText.TrendState(tdb, tq).Single());                                                                                  // Q14r
        // Q8r: master and tempdb are decided by id, so the reader sends no command at all.
        Assert.Empty(QueryStoreTrendMap.Plan(LiveCardSamples.Window, new[] { (1, LiveCardSamples.Hash), (2, LiveCardSamples.Hash) }).Commands);
    }

    [Fact]
    public void C3_H2_the_card_adds_no_Query_Store_wording_of_its_own()
    {
        var consts = typeof(QueryContextText).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(QueryContextText.TrendTruncated, consts);   // positive control: the reflection reads the constants
        var seen = new List<string>();
        void Check(QueryStoreDatabaseTrend? db, QueryStoreQueryTrend? q)
        {
            foreach (var s in LiveCardText.TrendState(db, q))
            {
                seen.Add(s);
                Assert.True(s == LiveCardText.NoStatementToLookUp || consts.Contains(s)
                            || (db != null && (s == QueryContextText.QsStateSentence(db) || s == QueryContextText.QsNoHistorySentence(db.CaptureMode))),
                    "a Query Store sentence that is not QueryContextText's: " + s);
            }
        }
        Check(null, null);
        foreach (var state in Enum.GetValues<QueryStoreDbState>())
            foreach (var (history, truncated) in new[] { (true, false), (false, false), (true, true) })
            {
                var r = LiveCardSamples.Result(state, history, truncated);
                var (db, q) = r.For(5, LiveCardSamples.Hash);
                Check(db, q);
            }
        Assert.NotEmpty(seen);
        Assert.Contains(QueryContextText.TrendLoading, LiveCardText.Trend(null, 5, LiveCardSamples.Hash, null, true, null, false, null, false).Notes);
        // C3-H2 as amended by gate round 1 (R2, R5): the card's own Query Store words are exactly these card constants.
        var own = new[] { LiveCardText.NoStatementToLookUp, LiveCardText.NoStatementWhenOpened, LiveCardText.PlanLineLegend };
        foreach (var state in Enum.GetValues<QueryStoreDbState>())
        {
            var t = LiveCardText.Trend(LiveCardSamples.Result(state), 5, LiveCardSamples.Hash, 3, false, null, false, TimeSpan.FromHours(13), false);
            Assert.Equal(QueryContextText.SectionTrend + ", " + LiveCardText.SevenDaysServerTime, t.Heading);
            Assert.True(t.PlanNote.Length == 0 || t.PlanNote == LiveCardText.PlanLineLegend, "plan note: " + t.PlanNote);
            foreach (var n in t.Notes)
                Assert.True(own.Contains(n) || consts.Contains(n) || seen.Contains(n), "a Query Store sentence that is not QueryContextText's: " + n);
        }
        Assert.Equal(new[] { LiveCardText.NoStatementWhenOpened }, LiveCardText.Trend(null, 0, "", null, false, null, true, null, false).Notes);
        Assert.DoesNotContain(typeof(LiveCardText).GetFields(BindingFlags.Public | BindingFlags.Static),
            f => f.Name.StartsWith("Qs", StringComparison.Ordinal) || f.Name.StartsWith("Trend", StringComparison.Ordinal));
    }

    [Fact]
    public void Q1r_Q7r_Q16r_the_trend_strips_mark_a_plan_change_and_name_an_earlier_statement()
    {
        var r = LiveCardSamples.Result(QueryStoreDbState.ReadWrite);
        var offset = TimeSpan.FromHours(13);   // the samples' ServerLocal less ServerUtc (LiveCardSamples.Ring)
        var t = LiveCardText.Trend(r, 5, LiveCardSamples.Hash, 12.6, false, null, false, offset, false);
        Assert.True(t.HasStrips);
        Assert.Equal(3, t.Runs.Count);
        Assert.Equal(3, t.Durations.Count);
        var mark = Assert.Single(t.Marks);                     // Q16r: plan 10 was in use when the window opened: no mark
        Assert.Contains("a new plan first ran", mark.Title, StringComparison.Ordinal);
        Assert.Equal("read in 13 ms; " + LiveCardText.ReadCpuNotMeasured, t.ReadCost);   // F12
        // Gate round 1 ruling R5: the heading names the window, the legend names the lines, the hours are server time
        // (each UTC hour plus the newest sample's offset). Mutation: the hour titles back in UTC (RED).
        Assert.Equal(QueryContextText.SectionTrend + ", " + LiveCardText.SevenDaysServerTime, t.Heading);
        Assert.Equal(LiveCardText.PlanLineLegend, t.PlanNote);
        Assert.NotEqual(QueryContextText.TrendPlanNote, t.PlanNote);
        var first = (LiveCardSamples.Window.FromUtc.UtcDateTime + offset).ToString("yyyy'-'MM'-'dd' 'HH':'mm", CultureInfo.InvariantCulture);
        Assert.Equal(first + " server time: 3 runs", t.Runs[0].Title);
        Assert.EndsWith(" server time", mark.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(t.Runs.Concat(t.Durations), b => b.Title.Contains("UTC", StringComparison.Ordinal));
        Assert.False(t.ShowLookUp);
        var earlier = LiveCardText.Trend(r, 5, LiveCardSamples.Hash, 12.6, false, LiveCardSamples.Hash, false, offset, false);   // Q7r (F4), Q7r-c
        Assert.StartsWith(QueryContextText.SectionTrend + " for the earlier statement " + LiveCardSamples.Hash, earlier.Heading, StringComparison.Ordinal);
        // Gate round 2 ruling N2: the button follows the page's one bool, never the earlier hash (row Q7r-c extended: an
        // earlier statement with no request now has no button). Mutation: the button derived from earlierHash again (RED).
        Assert.False(earlier.ShowLookUp);
        Assert.True(LiveCardText.Trend(r, 5, LiveCardSamples.Hash, 12.6, false, LiveCardSamples.Hash, false, offset, true).ShowLookUp);   // Q7r-d
        var q3 = LiveCardText.Trend(null, 0, "", null, false, null, false, offset, false);                    // Q3r
        Assert.Equal(new[] { LiveCardText.NoStatementToLookUp }, q3.Notes);
        Assert.False(q3.ShowLookUp);
        // Q7r-b (gate round 1 ruling R2): no read at opening, and the session runs a statement now: the card constant and the
        // look-up button. Mutation: the button hidden in this state (RED).
        var q7b = LiveCardText.Trend(null, 0, "", null, false, null, true, offset, false);
        Assert.Equal(new[] { LiveCardText.NoStatementWhenOpened }, q7b.Notes);
        Assert.True(q7b.ShowLookUp);
        Assert.False(LiveCardText.Trend(LiveCardSamples.Result(QueryStoreDbState.Off), 5, LiveCardSamples.Hash, 3, false, null, false, offset, false).HasStrips);   // Q2r
        // Q8r (gate round 1 ruling R7): master and tempdb are decided by id with no command, so no read-cost line; a database
        // the reader sent a command for keeps it. The result is the reader's own shape for a database decided by id.
        var byId = new QueryStoreTrendResult { Window = LiveCardSamples.Window, Databases = new[] { new QueryStoreDatabaseTrend { DbId = 1, State = QueryStoreDbState.Unsupported } } };
        var q8 = LiveCardText.Trend(byId, 1, LiveCardSamples.Hash, 0.3, false, null, false, offset, false);
        Assert.Equal(QueryContextText.QsUnsupportedDatabase, q8.Notes.Single());
        Assert.Equal("", q8.ReadCost);
        Assert.NotEqual("", LiveCardText.Trend(LiveCardSamples.Result(QueryStoreDbState.Off), 5, LiveCardSamples.Hash, 0.3, false, null, false, offset, false).ReadCost);   // positive control
    }

    /// <summary>
    /// Gate round 2 ruling N2 (rows Q7r-c extended and Q7r-d), the re-check's finding G2-1 (fix round 3): the look-up button
    /// is the page's one bool on EVERY return path of LiveCardText.Trend (reading; no result with no Q7r-b state; the notes
    /// branch, Query Store off and no history; the strips) and through the card's own render, never derived from the
    /// earlier hash. Each path: an earlier hash with the page saying no gives no button; no earlier hash with the page saying
    /// yes gives the button. The card is rendered by its own BuildRenderTree (it injects no service) and the button is read
    /// from the frames. Mutations, each RED: a path's button from earlierHash != null (reading, no result, notes, strips);
    /// the card passing EarlierHash != null for ShowLookUp. The page's wiring is LiveCursorTests.N2_the_page_passes_the_card_its_one_ShowLookUp_bool.
    /// </summary>
    [Fact]
    public void N2_the_look_up_button_is_the_page_bool_on_every_trend_path_and_in_the_card()
    {
        var offset = TimeSpan.FromHours(13);
        var paths = new (string Path, Func<string?, bool, LiveCardTrendShape> Trend)[]
        {
            ("reading", (e, s) => LiveCardText.Trend(null, 5, LiveCardSamples.Hash, null, true, e, false, offset, s)),
            ("no result", (e, s) => LiveCardText.Trend(null, 0, "", null, false, e, false, offset, s)),
            ("notes, Query Store off", (e, s) => LiveCardText.Trend(LiveCardSamples.Result(QueryStoreDbState.Off), 5, LiveCardSamples.Hash, 3, false, e, false, offset, s)),
            ("notes, no history", (e, s) => LiveCardText.Trend(LiveCardSamples.Result(QueryStoreDbState.ReadWrite, history: false), 5, LiveCardSamples.Hash, 3, false, e, false, offset, s)),
            ("strips", (e, s) => LiveCardText.Trend(LiveCardSamples.Result(QueryStoreDbState.ReadWrite), 5, LiveCardSamples.Hash, 12.6, false, e, false, offset, s)),
        };
        foreach (var (path, trend) in paths)
        {
            Assert.False(trend(LiveCardSamples.Hash, false).ShowLookUp, path + ": an earlier hash and the page says no: no button");
            Assert.True(trend(null, true).ShowLookUp, path + ": no earlier hash and the page says yes: the button");
        }
        // Positive controls: each path is the branch it names.
        Assert.Equal(new[] { QueryContextText.TrendLoading }, paths[0].Trend(null, false).Notes);
        Assert.Equal(LiveCardText.TrendState(null, null), paths[1].Trend(null, false).Notes);
        Assert.False(paths[2].Trend(null, false).HasStrips);
        Assert.False(paths[3].Trend(null, false).HasStrips);
        Assert.True(paths[4].Trend(null, false).HasStrips);

        foreach (var (result, earlier, show) in new (QueryStoreTrendResult?, string?, bool)[]
        {
            (null, LiveCardSamples.Hash, false),                                         // Q7r-c extended: no request now, no button
            (null, null, true),                                                          // positive control: the page says yes
            (LiveCardSamples.Result(QueryStoreDbState.ReadWrite), LiveCardSamples.Hash, false),
            (LiveCardSamples.Result(QueryStoreDbState.ReadWrite), LiveCardSamples.Hash, true),   // Q7r-d: K != H, the button
        })
            Assert.True(show == CardRendersLookUp(result, earlier, show), $"card: trend {(result == null ? "none" : "read")}, earlier {earlier ?? "none"}, ShowLookUp {show}");
    }

    /// <summary>The card's own render (OnParametersSet, then BuildRenderTree into a builder): does it show the look-up button?</summary>
    private static bool CardRendersLookUp(QueryStoreTrendResult? trend, string? earlierHash, bool showLookUp)
    {
        var card = new LiveSessionCard();
        foreach (var (name, value) in new (string, object?)[]
        {
            (nameof(LiveSessionCard.Sample), LiveBubbleSamples.Second()), (nameof(LiveSessionCard.Ring), LiveCardSamples.Ring(3, _ => true)),
            (nameof(LiveSessionCard.Selected), LiveCardSamples.BurnerKey), (nameof(LiveSessionCard.Trend), trend),
            (nameof(LiveSessionCard.TrendDbId), 5), (nameof(LiveSessionCard.TrendHash), LiveCardSamples.Hash),
            (nameof(LiveSessionCard.EarlierHash), earlierHash), (nameof(LiveSessionCard.ShowLookUp), showLookUp),
        })
            typeof(LiveSessionCard).GetProperty(name)!.SetValue(card, value);
        typeof(LiveSessionCard).GetMethod("OnParametersSet", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(card, null);
        var builder = new RenderTreeBuilder();
        typeof(LiveSessionCard).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(card, new object[] { builder });
        var frames = builder.GetFrames();
        var texts = Enumerable.Range(0, frames.Count).Select(i => frames.Array[i]).Where(f => f.FrameType == RenderTreeFrameType.Text).Select(f => f.TextContent).ToList();
        Assert.NotEmpty(texts);   // positive control: the card rendered text
        return texts.Contains(LiveCardText.LookUpThisStatement);
    }

    [Fact]
    public void Q17r_one_hour_of_history_with_a_plan_change_keeps_its_bar_visible_and_over_its_mark()
    {
        // Card render ruling D1 (row Q17r): every bar at least 3 units wide; the marks draw first, so a bar sits over its mark.
        // The render's shape (LtQsProbe, INTERVAL_LENGTH_MINUTES = 1): all history in one hour, as two one-minute intervals,
        // the second under a new plan (the first interval is never a change: QueryStoreTrendMap.PlanChangeHours).
        var w = LiveCardSamples.Window;
        var h100 = w.FromUtc.AddHours(100);
        var trend = new QueryStoreQueryTrend
        {
            QueryHash = LiveCardSamples.Hash,
            Intervals = new[]
            {
                new QueryStoreInterval(h100, h100.AddMinutes(1), 3, 300, 30, 3, new long[] { 10 }, new long[] { 10 }),
                new QueryStoreInterval(h100.AddMinutes(20), h100.AddMinutes(21), 3, 300, 30, 3, new long[] { 11 }, new long[] { 11 }),
            },
            Plans = new[] { new QueryStorePlanSpan(10, h100, h100), new QueryStorePlanSpan(11, h100.AddMinutes(20), h100.AddMinutes(20)) },
        };
        var db = new QueryStoreDatabaseTrend
        {
            DbId = 5, Database = "Sales", State = QueryStoreDbState.ReadWrite, StateDesc = "READ_WRITE", CaptureMode = "AUTO", IntervalMinutes = 1,
            Queries = new Dictionary<string, QueryStoreQueryTrend>(StringComparer.OrdinalIgnoreCase) { [LiveCardSamples.Hash] = trend },
        };
        var r = new QueryStoreTrendResult { Window = w, Databases = new[] { db } };
        var t = LiveCardText.Trend(r, 5, LiveCardSamples.Hash, 12.6, false, null, false, TimeSpan.FromHours(13), false);
        Assert.True(t.HasStrips);
        var run = Assert.Single(t.Runs);
        var dur = Assert.Single(t.Durations);
        var mark = Assert.Single(t.Marks);
        foreach (var b in new[] { run, dur })
        {
            Assert.True(double.Parse(b.Width, CultureInfo.InvariantCulture) >= 3, "bar width " + b.Width);
            var x = double.Parse(b.X, CultureInfo.InvariantCulture);
            var m = double.Parse(mark.X, CultureInfo.InvariantCulture);
            Assert.InRange(m, x, x + double.Parse(b.Width, CultureInfo.InvariantCulture));   // the mark is under the bar
        }
        // TRIPWIRE (characters over the card's source), not the guarantee (no bUnit, SQLTriage.Tests.csproj): in the strip's
        // SVG the marks' loop comes before both bar loops. Mutation: the marks drawn after the bars (RED).
        var card = RepoFile("Components", "Shared", "LiveSessionCard.razor");
        var svg = card.IndexOf("<svg class=\"live-card-strip\"", StringComparison.Ordinal);
        Assert.True(svg >= 0);
        var marks = card.IndexOf("@foreach (var m in _trend.Marks)", svg, StringComparison.Ordinal);
        var runs = card.IndexOf("@foreach (var b in _trend.Runs)", svg, StringComparison.Ordinal);
        var durs = card.IndexOf("@foreach (var b in _trend.Durations)", svg, StringComparison.Ordinal);
        Assert.True(marks > svg && runs > 0 && durs > 0, "the strip's loops were not found");
        Assert.True(marks < runs && marks < durs, "the plan-change marks must draw before (behind) the bars");
    }

    // ── The page: the plan viewer, the bubbles' sample, and the card reads by seam ──

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(new[] { dir?.FullName ?? throw new InvalidOperationException("repo root not found") }.Concat(parts).ToArray()));
    }

    [Fact]
    public void F7_the_plan_viewer_is_hosted_once_with_no_connection()
    {
        // TRIPWIRE (characters over three files), not the guarantee (critic rulings F7, C3-M8; Adrian's S1 answer,
        // DatabaseName or ServerName, so it never offers CREATE INDEX here. Mutation: ConnectionId="@_target.Record.Id" (RED).
        var page = RepoFile("Pages", "SessionsTimeline.razor");
        Assert.Equal(1, page.Split("<QueryPlanModal").Length - 1);
        var at = page.IndexOf("<QueryPlanModal", StringComparison.Ordinal);
        var tag = page[at..page.IndexOf("/>", at, StringComparison.Ordinal)];
        foreach (var p in new[] { "ConnectionId=", "DatabaseName=", "ServerName=" })
            Assert.DoesNotContain(p, tag, StringComparison.Ordinal);
        foreach (var f in new[] { "LiveSessionCard.razor", "LiveBubbles.razor", "LiveChips.razor" })   // step 4b (C3-L1): the chips raise a selection too
            Assert.DoesNotContain("<QueryPlanModal", RepoFile("Components", "Shared", f), StringComparison.Ordinal);
    }

    /// <summary>A page made without its renderer (no bUnit in this project): the fields a card read touches, set by reflection.</summary>
    private static (object Page, LiveSessionSampler Sampler, LiveSessionKey Key) PageWithSelection(LiveSample sample, LiveSessionRow row)
    {
        var page = RuntimeHelpers.GetUninitializedObject(Page);
        Page.GetField("_cursor", Any)!.SetValue(page, new LiveCursor());
        Page.GetField("_last", Any)!.SetValue(page, sample);
        Page.GetField("_target", Any)!.SetValue(page, LiveSampleFixtures.Target());
        var sampler = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance);
        Page.GetProperty("Sampler", Any)!.SetValue(page, sampler);
        var key = LiveSessionKey.Of(row);
        Page.GetField("_selected", Any)!.SetValue(page, key);
        return (page, sampler, key);
    }

    private static T F<T>(object page, string field) => (T)Page.GetField(field, Any)!.GetValue(page)!;

    /// <summary>
    /// Rows P6r and C3-H1's fixture, and B3 by seam: a Plan read still running when the server switches (Follow's
    /// ResetCard(false)) is dropped when it returns, and both buttons are free on the new server; a Full query read is one
    /// batch per press. Mutation: OnPlanAsync's generation test dropped (RED: the stale plans apply).
    /// </summary>
    [Fact]
    public async Task P6r_a_read_that_returns_after_a_server_switch_is_dropped_and_frees_the_buttons()
    {
        var sample = LiveBubbleSamples.Second();
        var row = LiveBubbleSamples.Row(sample, LiveBubbleSamples.Burner);
        var (page, sampler, key) = PageWithSelection(sample, row);
        var gate = new TaskCompletionSource<LiveCardResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        sampler.ReadCardForTests = (t, ask, ct) => { calls++; return gate.Task; };
        var plan = (Task)Page.GetMethod("OnPlanAsync", Any)!.Invoke(page, null)!;
        Assert.Equal(1, F<int>(page, "_planBusy"));
        Assert.Equal(1, calls);
        Page.GetMethod("ResetCard", Any)!.Invoke(page, new object[] { false });   // the server switched (Follow)
        var result = LiveSampleFixtures.Card(LiveSampleFixtures.LoadCard("plan-running").Sets, LiveCardPart.Plan);
        Assert.Single(result.Plans);   // positive control: a result with a plan comes back
        gate.SetResult(result);
        await plan;
        Assert.Null(Page.GetField("_cardPlans", Any)!.GetValue(page));
        Assert.Equal(0, F<int>(page, "_planBusy"));
        Assert.Equal(0, F<int>(page, "_textBusy"));
        Assert.Null(Page.GetField("_selected", Any)!.GetValue(page));

        // Positive control: the same read with no switch applies, one batch per press.
        var (page2, sampler2, _) = PageWithSelection(sample, row);
        int calls2 = 0;
        sampler2.ReadCardForTests = (t, ask, ct) => { calls2++; return Task.FromResult(result); };
        await (Task)Page.GetMethod("OnPlanAsync", Any)!.Invoke(page2, null)!;
        Assert.Same(result, Page.GetField("_cardPlans", Any)!.GetValue(page2));
        await (Task)Page.GetMethod("OnFullQueryAsync", Any)!.Invoke(page2, null)!;
        Assert.Equal(2, calls2);
        Assert.Equal(0, F<int>(page2, "_planBusy"));

        // Gate round 1 ruling R4 (gm13): the same for Full query: a text read that returns after the card closed is dropped
        // and its button is free. Mutation: OnFullQueryAsync's generation test dropped (RED: the stale text applies).
        var (page3, sampler3, _) = PageWithSelection(sample, row);
        var gate3 = new TaskCompletionSource<LiveCardResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        sampler3.ReadCardForTests = (t, ask, ct) => gate3.Task;
        var text = (Task)Page.GetMethod("OnFullQueryAsync", Any)!.Invoke(page3, null)!;
        Assert.Equal(1, F<int>(page3, "_textBusy"));
        Page.GetMethod("ResetCard", Any)!.Invoke(page3, new object[] { false });
        var textResult = LiveCardSamples.Card("text-running", LiveCardPart.FullText);
        Assert.NotNull(textResult.Text);   // positive control: a result with a text comes back
        gate3.SetResult(textResult);
        await text;
        Assert.Null(Page.GetField("_cardText", Any)!.GetValue(page3));
        Assert.Equal(0, F<int>(page3, "_textBusy"));
    }

    /// <summary>The Query Store reader's SQL seam, held until the test releases it.</summary>
    private sealed class GatedQueryStoreExecutor : IQueryStoreRuntimeStatsExecutor
    {
        public readonly TaskCompletionSource<QsRawRead> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<QsRawRead> ReadAsync(ServerConnection conn, string server, QsReadPlan plan, CancellationToken ct)
        {
            Called.TrySetResult();
            return Release.Task;
        }
    }

    /// <summary>Runs a page's InvokeAsync work at once, on the caller, and says when it has run.</summary>
    internal sealed class SignalDispatcher : Dispatcher
    {
        public readonly TaskCompletionSource Ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CheckAccess() => true;
        public override Task InvokeAsync(Action workItem)
        {
            try { workItem(); return Task.CompletedTask; }
            catch (Exception ex) { return Task.FromException(ex); }
            finally { Ran.TrySetResult(); }
        }
        public override Task InvokeAsync(Func<Task> workItem) { try { return workItem(); } finally { Ran.TrySetResult(); } }
        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem) { try { return Task.FromResult(workItem()); } finally { Ran.TrySetResult(); } }
        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem) { try { return workItem(); } finally { Ran.TrySetResult(); } }
    }

    /// <summary>The smallest renderer that gives a page a render handle (its InvokeAsync); it renders nothing.</summary>
    internal sealed class SeamRenderer : Renderer
    {
        private readonly Dispatcher _dispatcher;
        public SeamRenderer(Dispatcher dispatcher) : base(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance) => _dispatcher = dispatcher;
        public override Dispatcher Dispatcher => _dispatcher;
        protected override void HandleException(Exception exception) { }
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public void Attach(IComponent component) => AssignRootComponentId(component);
    }

    /// <summary>
    /// Row P6r for the Query Store read (gate round 1 ruling R4, gm14), by seam: the page's real StartTrendRead over the
    /// shared reader with its SQL seam held. A result that returns after the card closed (ResetCard) is dropped and the read's
    /// flag is free; the same read with no close applies. Mutation: the generation test dropped from the apply (RED).
    /// </summary>
    [Fact]
    public async Task P6r_a_trend_read_that_returns_after_the_card_closed_is_dropped_and_frees_its_flag()
    {
        foreach (var close in new[] { true, false })
        {
            var sample = LiveBubbleSamples.Second();
            var burner = LiveBubbleSamples.Row(sample, LiveBubbleSamples.Burner);
            Assert.NotNull(burner.Request?.QueryHash);   // the capture's burner runs a statement with a query hash
            var row = burner with { DatabaseId = 5 };    // a user database: the reader sends a command (master is decided by id)
            var shown = sample with { Rows = sample.Rows.Select(r => ReferenceEquals(r, burner) ? row : r).ToArray() };
            var (page, _, _) = PageWithSelection(shown, row);
            var executor = new GatedQueryStoreExecutor();
            Page.GetProperty("QueryStoreTrend", Any)!.SetValue(page, new QueryStoreRuntimeStatsReader(executor));
            Page.GetProperty("Logger", Any)!.SetValue(page, typeof(NullLogger<>).MakeGenericType(Page).GetField("Instance")!.GetValue(null));
            var dispatcher = new SignalDispatcher();
            new SeamRenderer(dispatcher).Attach((IComponent)page);
            typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, true);   // StateHasChanged renders nothing

            Page.GetMethod("StartTrendRead", Any)!.Invoke(page, null);
            Assert.Equal(1, F<int>(page, "_trendBusy"));
            await executor.Called.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (close) Page.GetMethod("ResetCard", Any)!.Invoke(page, new object[] { false });
            executor.Release.SetResult(QsRawRead.Empty);
            await dispatcher.Ran.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (close) Assert.Null(Page.GetField("_trend", Any)!.GetValue(page));
            else Assert.NotNull(Page.GetField("_trend", Any)!.GetValue(page));   // positive control: the read applies
            Assert.Equal(0, F<int>(page, "_trendBusy"));
        }
    }

    /// <summary>
    /// Rows Q7r-b and Q7r-c (gate round 1 ruling R2; gm24), by seam on the page. A card opened on a session with no
    /// statement makes no read and records it; when the shown row then has a query hash and a database id the page offers
    /// the look-up, and a press asks for one read. After a read for H, a shown row with no request keeps the strip headed by
    /// H; the same hash again is not "earlier". Mutations: LookUpAfterNoStatement false (RED); EarlierHash null (RED).
    /// Gate round 2 ruling N2 (rows Q7r-c extended, Q7r-d): after a read for H the page offers the look-up only when a press
    /// would read: no button while the row has no request, the button when the row runs K != H, and the press reads K.
    /// Mutation: the button shown when the row has no request (RED).
    /// </summary>
    [Fact]
    public async Task Q7r_b_Q7r_c_the_look_up_follows_the_statement_after_the_card_opened()
    {
        var sample = LiveBubbleSamples.Second();
        var burner = LiveBubbleSamples.Row(sample, LiveBubbleSamples.Burner);
        var running = burner with { DatabaseId = 5 };
        var between = running with { Request = null };   // the same session between two statements (Q3r)
        LiveSample With(LiveSessionRow row) => sample with { Rows = sample.Rows.Select(r => ReferenceEquals(r, burner) ? row : r).ToArray() };
        var (page, _, key) = PageWithSelection(With(between), between);
        bool LookUp() => (bool)Page.GetMethod("LookUpAfterNoStatement", Any)!.Invoke(page, null)!;
        string? Earlier() => (string?)Page.GetMethod("EarlierHash", Any)!.Invoke(page, new object[] { key });
        bool ShowLookUp() => (bool)Page.GetMethod("ShowLookUp", Any)!.Invoke(page, new object[] { key })!;

        Page.GetMethod("StartTrendRead", Any)!.Invoke(page, null);   // no request: no read (no reader is set, so a read would throw)
        Assert.True(F<bool>(page, "_trendTried"));
        Assert.Null(Page.GetField("_trendKey", Any)!.GetValue(page));
        Assert.False(LookUp());                                        // still no statement
        Page.GetField("_last", Any)!.SetValue(page, With(running));
        Assert.True(LookUp());                                         // Q7r-b: a statement now, no read made
        Page.GetMethod("OnLookUpStatement", Any)!.Invoke(page, null);
        Assert.True(F<bool>(page, "_trendWanted"));                    // one read, on the press

        var hash = running.Request!.QueryHashText;
        Page.GetField("_trendKey", Any)!.SetValue(page, (5, hash));   // a read was made for hash
        Assert.False(LookUp());
        Assert.Null(Earlier());                                        // the same statement
        Assert.False(ShowLookUp());
        Page.GetField("_last", Any)!.SetValue(page, With(between));
        Assert.Equal(hash, Earlier());                                 // Q7r-c: no request now, the strip keeps its statement
        Assert.False(ShowLookUp());                                    // Q7r-c extended (N2): and no button, a press would read nothing
        Page.GetField("_trendKey", Any)!.SetValue(page, (5, "0x0000000000000001"));
        Page.GetField("_last", Any)!.SetValue(page, With(running));
        Assert.Equal("0x0000000000000001", Earlier());                 // Q7r: another statement since
        Assert.True(ShowLookUp());                                     // Q7r-d (N2): the row runs K != H, the button shows

        // Q7r-d: one read on press, for K, through the page's real StartTrendRead over the shared reader (seam held).
        Page.GetMethod("OnLookUpStatement", Any)!.Invoke(page, null);
        Assert.True(F<bool>(page, "_trendWanted"));
        var executor = new GatedQueryStoreExecutor();
        Page.GetProperty("QueryStoreTrend", Any)!.SetValue(page, new QueryStoreRuntimeStatsReader(executor));
        Page.GetProperty("Logger", Any)!.SetValue(page, typeof(NullLogger<>).MakeGenericType(Page).GetField("Instance")!.GetValue(null));
        var dispatcher = new SignalDispatcher();
        new SeamRenderer(dispatcher).Attach((IComponent)page);
        typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, true);   // StateHasChanged renders nothing
        Page.GetMethod("StartTrendRead", Any)!.Invoke(page, null);
        Assert.Equal((5, hash), Page.GetField("_trendKey", Any)!.GetValue(page));
        Assert.Equal(1, F<int>(page, "_trendBusy"));
        await executor.Called.Task.WaitAsync(TimeSpan.FromSeconds(30));
        executor.Release.SetResult(QsRawRead.Empty);
        await dispatcher.Ran.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(Page.GetField("_trend", Any)!.GetValue(page));
        Assert.Equal(0, F<int>(page, "_trendBusy"));
        Assert.False(ShowLookUp());                                    // the read is for K now: no button
    }

    /// <summary>
    /// Row F8 and P9r (gate round 1 ruling R4, gm20): the card batch's parameters, read from the product's own
    /// AddCardParameters on a real SqlCommand. Mutation: @mode always 1 (RED).
    /// </summary>
    [Fact]
    public void F8_P9r_the_card_batch_parameters_follow_the_ask()
    {
        var s = LiveBubbleSamples.Second();
        var burner = LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner);
        SqlParameterCollection Params(LiveCardAsk ask)
        {
            var cmd = new SqlCommand();
            LiveSessionSampler.AddCardParameters(cmd.Parameters, ask);
            return cmd.Parameters;
        }
        var live = Params(LiveCardAsk.For(burner, LiveCardPart.Plan)!);
        Assert.Equal((byte)1, live["@mode"].Value);
        Assert.Equal(burner.Request!.RequestId, live["@rq"].Value);
        Assert.Equal(burner.Statement!.StartOffset, live["@so"].Value);
        Assert.Equal(SqlDbType.DateTime, live["@st"].SqlDbType);
        var idle = Params(LiveCardAsk.For(LiveBubbleSamples.Row(s, LiveBubbleSamples.Head), LiveCardPart.Plan)!);
        Assert.Equal((byte)2, idle["@mode"].Value);
        Assert.Equal(DBNull.Value, idle["@rq"].Value);
        var p9 = Params(LiveCardAsk.For(burner with { Statement = null }, LiveCardPart.Plan)!);
        Assert.Equal((byte)1, p9["@mode"].Value);
        Assert.Equal(DBNull.Value, p9["@so"].Value);
        Assert.Equal(DBNull.Value, p9["@h"].Value);
        var text = Params(LiveCardAsk.For(burner, LiveCardPart.FullText)!);
        Assert.Equal(new[] { "@h" }, text.Cast<SqlParameter>().Select(p => p.ParameterName));
        // Critic ruling T4: @ph and @eo are sent with EVERY Plan ask (NULL in modes 1 and 2), so each mode's batch declares
        // them; a plan handle chooses mode 3, with @h NULL (the busiest-statements panel's plan press).
        Assert.Equal(DBNull.Value, live["@ph"].Value);
        Assert.Equal(DBNull.Value, idle["@eo"].Value);
        var detail = LiveTopQueriesSamples.Details().Single(d => d.QueryHash == LiveTopQueriesSamples.NewS1);
        var top = Params(LiveCardAsk.ForTopQuery(detail)!);
        Assert.Equal((byte)3, top["@mode"].Value);
        Assert.Equal(detail.PlanHandle, top["@ph"].Value);
        Assert.Equal(SqlDbType.VarBinary, top["@ph"].SqlDbType);
        Assert.Equal(detail.StartOffset, top["@so"].Value);
        Assert.Equal(detail.EndOffset, top["@eo"].Value);
        Assert.Equal(DBNull.Value, top["@h"].Value);
    }

    /// <summary>
    /// B1 and row Q6r by seam: selecting a session reads nothing, and selecting the same session again does nothing (no
    /// second Query Store read is asked for). Mutation: SelectSession's same-key test removed (RED).
    /// </summary>
    [Fact]
    public void B1_Q6r_selecting_reads_nothing_and_the_same_key_again_asks_for_no_second_read()
    {
        var sample = LiveBubbleSamples.Second();
        var row = LiveBubbleSamples.Row(sample, LiveBubbleSamples.Burner);
        var (page, sampler, key) = PageWithSelection(sample, row);
        int calls = 0;
        sampler.ReadCardForTests = (t, ask, ct) => { calls++; return Task.FromResult<LiveCardResult>(null!); };
        Page.GetField("_selected", Any)!.SetValue(page, null);
        var select = Page.GetMethod("SelectSession", Any)!;
        select.Invoke(page, new object?[] { key });
        Assert.True(F<bool>(page, "_trendWanted"));   // one read is asked for, by OnAfterRenderAsync
        Page.GetField("_trendWanted", Any)!.SetValue(page, false);   // as StartTrendRead clears it
        select.Invoke(page, new object?[] { key });
        Assert.False(F<bool>(page, "_trendWanted"));
        Assert.Equal(key, Page.GetField("_selected", Any)!.GetValue(page));
        Assert.Equal(0, calls);
    }

}
