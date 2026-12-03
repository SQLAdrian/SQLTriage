/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Step 3's sample kit (lane live-sessions-timeline-bubbles, brief section 5 with critic ruling S13). Every sample starts
/// from the PRODUCT's composer over the real NEW2022 tick captures (<see cref="LiveSampleFixtures"/>): <see cref="First"/>
/// is capture 1 alone (first sight: no rates), <see cref="Second"/> is capture 2 composed after it (rates). A shape the
/// captures do not hold is made by <see cref="Make"/>: each row is a captured row of the SAME band, copied by <c>with</c>,
/// with its blocking fields recomputed the producer's way (Band Blocked iff it has a blocker; IsHeadBlocker = blocks
/// someone and has no blocker; Chain and Direct counts by <see cref="BlockingChainCount"/>; rates null on first sight).
/// <see cref="LiveBubbleLayoutTests.S13_every_sample_the_kit_makes_keeps_the_producers_invariants"/> asserts those
/// invariants over every sample in <see cref="Samples"/>.
/// </summary>
internal static class LiveBubbleSamples
{
    private const string Server = "MSI\\NEW2022";

    /// <summary>The capture's role ids, read from the capture itself (LiveSampleFixtures' "ids"; step 3's 4.5a re-capture moved them).</summary>
    private static readonly IReadOnlyDictionary<string, int> Ids = LiveSampleFixtures.Load("new2022", 1).Ids;
    internal static readonly int Head = Ids["head"], Blocked1 = Ids["blocked1"], Blocked2 = Ids["blocked2"], ApplockHolder = Ids["applockHolder"],
        Waitfor = Ids["waitfor"], Mars = Ids["mars"], Burner = Ids["burner"], Parallel = Ids["parallel"];

    internal static LiveSample First() =>
        LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch("new2022", 1), null, 2, DateTime.UtcNow);

    internal static LiveSample Second() =>
        LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch("new2022", 2), First(), 2, DateTime.UtcNow);

    internal static LiveSessionRow Row(LiveSample s, int id) => s.Rows.Single(r => r.Session.SessionId == id);

    /// <summary>One made row: its id, the captured row it copies, its blocker, and its rates.</summary>
    internal sealed record Spec(int Id, LiveSessionRow From, int? BlockedBy = null, float? Cpu = null, float? Reads = null, bool Floor = false);

    /// <summary>A spec that keeps the captured row's own id and rates.</summary>
    internal static Spec Keep(LiveSessionRow row) =>
        new(row.Session.SessionId, row, null, row.CpuMsPerSecond, row.ReadsPerSecond, row.RateIsFloor);

    /// <summary>S13: a sample of <paramref name="specs"/>, every other field the template's.</summary>
    internal static LiveSample Make(LiveSample template, IEnumerable<Spec> specs, int? sleepers = null)
    {
        var list = specs.ToList();
        var edges = list.Where(s => s.BlockedBy != null).Select(s => (Blocked: s.Id, Blocker: s.BlockedBy!.Value)).ToList();
        var blockers = new HashSet<int>(edges.Select(e => e.Blocker));
        var rows = list.Select(s =>
        {
            if (s.BlockedBy != null && s.From.Band != LiveBand.Blocked)
                throw new ArgumentException($"session {s.Id}: a blocked row is made from a captured Blocked row (same band)");
            if (s.BlockedBy == null && s.From.Band == LiveBand.Blocked)
                throw new ArgumentException($"session {s.Id}: a captured Blocked row keeps a blocker");
            if (template.SecondsSincePrevious == null && (s.Cpu != null || s.Reads != null))
                throw new ArgumentException($"session {s.Id}: rates are null on first sight");
            bool isBlocker = blockers.Contains(s.Id);
            return s.From with
            {
                Session = s.From.Session with { SessionId = s.Id },
                BlockingSessionId = s.BlockedBy ?? 0,
                IsHeadBlocker = isBlocker && s.BlockedBy == null,
                ChainCount = isBlocker ? BlockingChainCount.Beneath(s.Id, edges).Count : 0,
                DirectCount = isBlocker ? BlockingChainCount.Direct(s.Id, edges) : 0,
                HoldsLocksOnly = s.From.Request == null && s.From.OpenTransactionCount == 0 && isBlocker,
                CpuMsPerSecond = s.Cpu,
                ReadsPerSecond = s.Reads,
                RateIsFloor = s.Floor && s.Cpu != null,
            };
        }).ToArray();
        return template with { Rows = rows, Sleepers = sleepers ?? template.Sleepers, RowsDropped = 0 };
    }

    /// <summary>Capture 2 with the WAITFOR session holding a transaction (one field of a real row, a value the producer sends: row BB22).</summary>
    internal static LiveSample WaitforHoldingATransaction()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 2));
        foreach (var r in LiveSampleFixtures.RowsOf(sets, Waitfor)) r["open_transaction_count"] = 1;
        return LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch(sets), First(), 2, DateTime.UtcNow);
    }

    private static IEnumerable<Spec> Range(int first, int count, LiveSessionRow from, int? blockedBy = null, Func<int, float?>? cpu = null, Func<int, float?>? reads = null) =>
        Enumerable.Range(0, count).Select(i => new Spec(first + i, from, blockedBy, cpu?.Invoke(i), reads?.Invoke(i)));

    /// <summary>The samples of section 5's rows, by row name. Every one is checked by the S13 invariant test.</summary>
    internal static readonly IReadOnlyDictionary<string, Func<LiveSample>> Samples = new Dictionary<string, Func<LiveSample>>(StringComparer.Ordinal)
    {
        ["first"] = First,
        ["second"] = Second,
        ["BB2"] = () => { var s = Second(); return Make(s, new[] { Keep(Row(s, Burner)), Keep(Row(s, Parallel)), Keep(Row(s, Mars)) }, sleepers: 50); },
        ["BB3"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner)) }); },
        ["BB4"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner), null, 50, 2000, Floor: true) }); },
        ["BB5"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner), null, 0, 0) }); },
        ["BB6"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner), null, 1e7f, 100) }); },
        ["BB7"] = () => { var s = Second(); return Make(s, new[] { new Spec(501, Row(s, Parallel), null, 200, 5000), new Spec(500, Row(s, Burner), null, 200, 5000) }); },
        ["BB8"] = () =>
        {
            var s = Second();
            return Make(s, new[]
            {
                new Spec(500, Row(s, Burner), null, 300, 20000),
                new Spec(501, Row(s, Blocked1), 500, 0, 0), new Spec(502, Row(s, Blocked1), 500, 0, 0), new Spec(503, Row(s, Blocked1), 500, 0, 0),
                new Spec(504, Row(s, Blocked1), 501, 0, 0),
            });
        },
        ["BB9"] = () => { var s = Second(); return Make(s, new[] { new Spec(Head, Row(s, Head)), new Spec(501, Row(s, Blocked1), Head, 0, 0), new Spec(502, Row(s, Blocked1), Head, 0, 0) }); },
        ["BB10"] = () => { var s = Second(); return Make(s, new[] { new Spec(600, Row(s, Blocked1), 5, 0, 0) }); },
        ["BB11"] = () => { var s = Second(); return Make(s, new[] { Keep(Row(s, Head)) }); },
        ["BB14"] = () => { var s = Second(); return Make(s, Range(1000, LiveSampleMath.MaxRowsPerSample, Row(s, Burner), null, i => 1 + i, i => 10 * (i + 1))); },
        ["BB16"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Blocked1), 501, 40, 400), new Spec(501, Row(s, Blocked1), 500, 80, 800) }); },
        ["BB18"] = () =>
        {
            var s = Second();
            var head = new Spec(500, Row(s, Burner), null, (float)Math.Sqrt(22000), (float)Math.Pow(10, 3.5));
            return Make(s, new[] { head }.Concat(Range(1000, 199, Row(s, Blocked1), 500, _ => 0, _ => 0)));
        },
        ["BB19-column"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner)) }.Concat(Range(1000, 30, Row(s, Blocked1), 500, _ => 0, _ => 0))); },
        ["BB19-top"] = () => { var s = Second(); return Make(s, new[] { new Spec(500, Row(s, Burner), null, 1e9f, 1e9f) }.Concat(Range(1000, 30, Row(s, Blocked1), 500, _ => 0, _ => 0))); },
        ["BB20"] = () =>
        {
            var s = Second();
            return Make(s, new[]
            {
                new Spec(500, Row(s, Burner), null, 100, 1000), new Spec(501, Row(s, Parallel), null, 100, 1000),
                new Spec(502, Row(s, Blocked1), 500, 0, 0), new Spec(503, Row(s, Blocked1), 500, 0, 0),
                new Spec(504, Row(s, Blocked1), 501, 0, 0), new Spec(505, Row(s, Blocked1), 501, 0, 0),
            });
        },
        ["BB21"] = () => { var s = First(); return Make(s, Range(1000, 120, Row(s, Burner))); },
        ["BB22"] = WaitforHoldingATransaction,
        ["BB23"] = () => { var s = Second(); return Make(s, new[] { new Spec(700, Row(s, Blocked1), 5, 0, 0), new Spec(701, Row(s, Blocked1), 700, 0, 0), new Spec(702, Row(s, Blocked1), 700, 0, 0) }); },
        ["BB24"] = () =>
        {
            var s = First();
            return Make(s, new[] { new Spec(10, Row(s, Burner)), new Spec(11, Row(s, Blocked1), 10), new Spec(999, Row(s, Burner)) }
                .Concat(Range(100, 57, Row(s, Burner))));
        },
    };
}

/// <summary>
/// Lane live-sessions-timeline-bubbles (step 3, small build; meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, section 4.1 and shape rows BB1 to BB24,
/// S1 and S4, with critic rulings F6, F14, F16, F18, S4, S6, S13): <see cref="LiveBubbleLayout"/> is the bubbles' pure
/// layout. Samples come from <see cref="LiveBubbleSamples"/>.
///
/// <para>Declared mutations, each RED here: a bubble placed by session totals (BB2); a collision push (BB7); a null rate
/// drawn at the origin (BB3); blocked rows placed by their own rates (BB8).</para>
/// </summary>
public sealed class LiveBubbleLayoutTests
{
    private static LiveSample S(string name) => LiveBubbleSamples.Samples[name]();

    private static double D(string v) => double.Parse(v, CultureInfo.InvariantCulture);

    private static double Dist(LiveBubble a, LiveBubble b) => Math.Sqrt(Math.Pow(D(a.Cx) - D(b.Cx), 2) + Math.Pow(D(a.Cy) - D(b.Cy), 2));

    /// <summary>The brief's axes (4.1, S6), written here from the brief, not read from the class under test.</summary>
    private static double ExpectedX(float reads) => 80 + 920 * Math.Min(7, Math.Log10(Math.Max(1, reads))) / 7;

    private static double ExpectedY(float cpu, double top) => 380 - 368 * Math.Min(Math.Log10(top), Math.Log10(Math.Max(1, cpu))) / Math.Log10(top);

    private static LiveBubble Bubble(LiveBubblesShape g, int sid) => Assert.Single(g.Bubbles, b => b.SessionId == sid);

    [Fact]
    public void S13_every_sample_the_kit_makes_keeps_the_producers_invariants()
    {
        foreach (var (name, make) in LiveBubbleSamples.Samples)
        {
            var s = make();
            var edges = new List<(int Blocked, int Blocker)>();
            foreach (var r in s.Rows)
            {
                if (r.Request != null && r.Blocker is { } b) edges.Add((r.Session.SessionId, b));
                if (r.OtherRequests != null)
                    foreach (var o in r.OtherRequests)
                        if (o.BlockingSessionId > 0 && o.BlockingSessionId != r.Session.SessionId) edges.Add((r.Session.SessionId, o.BlockingSessionId));
            }
            foreach (var r in s.Rows)
            {
                var sid = r.Session.SessionId;
                bool blocks = edges.Any(e => e.Blocker == sid);
                Assert.True((r.Band == LiveBand.Blocked) == (r.Blocker != null), $"{name}: session {sid} Band Blocked iff it has a blocker");
                Assert.True(r.IsHeadBlocker == (blocks && r.Blocker == null), $"{name}: session {sid} IsHeadBlocker");
                Assert.True(r.ChainCount == (blocks ? BlockingChainCount.Beneath(sid, edges).Count : 0), $"{name}: session {sid} ChainCount");
                Assert.True(r.DirectCount == (blocks ? BlockingChainCount.Direct(sid, edges) : 0), $"{name}: session {sid} DirectCount");
                if (s.SecondsSincePrevious == null)
                    Assert.True(r.CpuMsPerSecond == null && r.ReadsPerSecond == null, $"{name}: session {sid} has a rate on first sight");
            }
        }
        // Positive controls: the producer's own sample holds a chain (71 -> 116 -> 117) and rates from capture 2.
        var second = LiveBubbleSamples.Second();
        Assert.True(LiveBubbleSamples.Row(second, LiveBubbleSamples.Head).IsHeadBlocker);
        Assert.NotNull(LiveBubbleSamples.Row(second, LiveBubbleSamples.Burner).CpuMsPerSecond);
        Assert.Throws<ArgumentException>(() => LiveBubbleSamples.Make(second,
            new[] { new LiveBubbleSamples.Spec(1, LiveBubbleSamples.Row(second, LiveBubbleSamples.Burner), 2) }));
    }

    [Fact]
    public void BB1_no_sample_draws_no_bubble_and_says_so()
    {
        foreach (var g in new[] { LiveBubbleLayout.Build(null), LiveBubbleLayout.Build(new LiveSample { Kind = LiveSampleKind.Paused, Server = "x" }) })
        {
            Assert.False(g.HasData);
            Assert.Equal(LiveBubbleLayout.NoSampleYet, g.EmptyText);
            Assert.Empty(g.Bubbles);
            Assert.Empty(g.Holders);
        }
    }

    [Fact]
    public void BB2_a_quiet_server_draws_its_working_rows_at_their_readings_and_counts_the_sleepers()
    {
        var s = S("BB2");
        var g = LiveBubbleLayout.Build(s);
        Assert.True(g.HasData);
        Assert.Equal(3, g.Bubbles.Count);
        var top = 1000.0 * s.CpuCount!.Value;
        foreach (var r in s.Rows)
        {
            var b = Bubble(g, r.Session.SessionId);
            Assert.Equal(LiveBubblePlace.Reading, b.Place);
            Assert.Equal(ExpectedX(r.ReadsPerSecond!.Value), D(b.Cx), 2);
            Assert.Equal(ExpectedY(r.CpuMsPerSecond!.Value, top), D(b.Cy), 2);
        }
        Assert.Equal("Sleeping: 50", g.SleepingText);
        Assert.Equal("Holding a transaction: 0", g.HoldingText);
        Assert.Empty(g.Holders);
        Assert.Empty(g.Links);
    }

    [Fact]
    public void BB3_a_null_rate_is_in_the_no_rate_column_never_at_the_origin()
    {
        var b = Bubble(LiveBubbleLayout.Build(S("BB3")), 500);
        Assert.Equal(LiveBubblePlace.NoRate, b.Place);
        Assert.Equal("20", b.Cx);
        Assert.Equal("20", b.Cy);
        Assert.Equal("8", b.R);
        Assert.Contains("CPU no rate yet", b.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void BB4_a_floor_sits_at_its_floor_reading_with_a_dashed_outline()
    {
        var b = Bubble(LiveBubbleLayout.Build(S("BB4")), 500);
        Assert.Equal(LiveBubblePlace.Reading, b.Place);
        Assert.Equal(ExpectedX(2000), D(b.Cx), 2);
        Assert.Contains("live-bubble-floor", b.Class, StringComparison.Ordinal);
        Assert.Contains("CPU at least 50 ms/s", b.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("live-bubble-floor", Bubble(LiveBubbleLayout.Build(S("BB5")), 500).Class, StringComparison.Ordinal);
    }

    [Fact]
    public void BB5_zero_rates_sit_at_the_axes_minimum_not_in_the_no_rate_column()
    {
        var b = Bubble(LiveBubbleLayout.Build(S("BB5")), 500);
        Assert.Equal(LiveBubblePlace.Reading, b.Place);
        Assert.Equal("80", b.Cx);
        Assert.Equal("380", b.Cy);
    }

    [Fact]
    public void BB6_cpu_above_the_top_is_clamped_and_the_title_keeps_the_true_value()
    {
        var b = Bubble(LiveBubbleLayout.Build(S("BB6")), 500);
        Assert.Equal("12", b.Cy);
        Assert.Contains("CPU 10,000,000 ms/s", b.Title, StringComparison.Ordinal);   // LiveCardText.Rate, the one writer (C3-M3): invariant N0
    }

    [Fact]
    public void BB7_two_equal_readings_share_one_place_larger_first_neither_moved()
    {
        var g = LiveBubbleLayout.Build(S("BB7"));
        var a = Bubble(g, 500);
        var b = Bubble(g, 501);
        Assert.Equal(a.Cx, b.Cx);
        Assert.Equal(a.Cy, b.Cy);
        Assert.Equal(ExpectedX(5000), D(a.Cx), 2);
        // 500 (the burner, started earlier) is larger, so it is drawn first and 501 on top.
        Assert.True(D(a.R) > D(b.R));
        Assert.Equal(new[] { 500, 501 }, g.Bubbles.Select(x => x.SessionId));
    }

    [Fact]
    public void BB8_a_tree_rings_each_blocked_row_round_its_direct_blocker_with_a_line()
    {
        var g = LiveBubbleLayout.Build(S("BB8"));
        var head = Bubble(g, 500);
        Assert.Equal(LiveBubblePlace.Reading, head.Place);
        Assert.Equal(ExpectedX(20000), D(head.Cx), 2);
        foreach (var sid in new[] { 501, 502, 503 })
        {
            var b = Bubble(g, sid);
            Assert.Equal(LiveBubblePlace.Satellite, b.Place);
            Assert.Equal(40, Dist(b, head), 1);
            Assert.Equal("6", b.R);
            Assert.Single(g.Links, l => l.From == sid && l.To == 500);
        }
        var s4 = Bubble(g, 504);
        Assert.Equal(LiveBubblePlace.Satellite, s4.Place);
        Assert.Equal(40, Dist(s4, Bubble(g, 501)), 1);
        Assert.Single(g.Links, l => l.From == 504 && l.To == 501);
        Assert.Equal(4, g.Links.Count);
        // G7: the first satellite sits at the top of its ring (0, -40 from its head), the next clockwise (to the right).
        Assert.Equal(D(head.Cx), D(Bubble(g, 501).Cx), 2);
        Assert.Equal(D(head.Cy) - 40, D(Bubble(g, 501).Cy), 2);
        Assert.True(D(Bubble(g, 502).Cx) > D(head.Cx), "the second satellite is not clockwise (right) of the top");
    }

    [Fact]
    public void BB9_a_head_with_no_request_is_hatched_in_the_no_rate_column_with_its_blocked_round_it()
    {
        var g = LiveBubbleLayout.Build(S("BB9"));
        var head = Bubble(g, LiveBubbleSamples.Head);
        Assert.Equal(LiveBubblePlace.NoRate, head.Place);
        Assert.Contains("live-band-idletran", head.Class, StringComparison.Ordinal);
        foreach (var sid in new[] { 501, 502 })
        {
            var b = Bubble(g, sid);
            Assert.Equal(LiveBubblePlace.Satellite, b.Place);
            Assert.InRange(D(b.Cx), 86, 994);
            Assert.InRange(D(b.Cy), 18, 374);
            Assert.Single(g.Links, l => l.From == sid && l.To == LiveBubbleSamples.Head);
        }
    }

    [Fact]
    public void BB10_a_blocker_not_in_the_sample_is_a_grey_placeholder_with_the_blocked_round_it()
    {
        var g = LiveBubbleLayout.Build(S("BB10"));
        var p = Bubble(g, 5);
        Assert.Equal(LiveBubblePlace.Placeholder, p.Place);
        Assert.Equal(-1, p.RowIndex);
        Assert.Contains("live-bubble-placeholder", p.Class, StringComparison.Ordinal);
        Assert.Equal("session 5: not in this sample", p.Title);
        Assert.Equal(LiveBubblePlace.Satellite, Bubble(g, 600).Place);
        Assert.Single(g.Links, l => l.From == 600 && l.To == 5);
    }

    [Fact]
    public void BB11_an_idle_transaction_that_blocks_nobody_is_a_chip_not_a_bubble()
    {
        var g = LiveBubbleLayout.Build(S("BB11"));
        Assert.Empty(g.Bubbles);
        var chip = Assert.Single(g.Holders);
        Assert.Equal(LiveBubbleSamples.Head, chip.SessionId);
        Assert.Equal(LiveBubbleSamples.Head.ToString(CultureInfo.InvariantCulture) + " LssHeadBlocker", chip.Text);
        Assert.Equal("Holding a transaction: 1", g.HoldingText);
    }

    [Fact]
    public void BB12_an_idle_wait_the_producer_does_not_keep_is_neither_bubble_nor_chip()
    {
        // BB12 as the small-build gate restated it (G4): an idle waiter that neither blocks nor holds a transaction (WAITFOR, no
        // transaction): the producer keeps no row (LiveSampleMath.Compose counts it in IdleWaiters); no bubble, no chip.
        var s = S("second");
        Assert.True(s.IdleWaiters > 0);
        Assert.DoesNotContain(s.Rows, r => r.Session.SessionId == LiveBubbleSamples.Waitfor);
        var g = LiveBubbleLayout.Build(s);
        Assert.DoesNotContain(g.Bubbles, b => b.SessionId == LiveBubbleSamples.Waitfor);
        Assert.DoesNotContain(g.Holders, c => c.SessionId == LiveBubbleSamples.Waitfor);
        // The capture's two head blockers (one holding locks only) are bubbles.
        Assert.Contains(g.Bubbles, b => b.SessionId == LiveBubbleSamples.Head);
        Assert.Contains(g.Bubbles, b => b.SessionId == LiveBubbleSamples.ApplockHolder);
    }

    [Fact]
    public void BB13_no_cpu_count_tops_the_y_axis_at_64000_and_keeps_the_one_core_line_at_1000()
    {
        var g = LiveBubbleLayout.Build(S("BB2") with { CpuCount = null });
        Assert.Contains(g.Labels, t => t.Text == "64k");
        var core = Assert.Single(g.Guides, l => l.Class == "live-bubble-core");
        Assert.Equal(ExpectedY(1000, 64000), D(core.Y1), 2);
        Assert.Equal(core.Y1, core.Y2);
        var with22 = Assert.Single(LiveBubbleLayout.Build(S("BB2")).Guides, l => l.Class == "live-bubble-core");
        Assert.Equal(ExpectedY(1000, 22000), D(with22.Y1), 2);
    }

    [Fact]
    public void BB14_the_capped_200_rows_draw_200_bubbles()
    {
        var g = LiveBubbleLayout.Build(S("BB14"));
        Assert.Equal(LiveSampleMath.MaxRowsPerSample, g.Bubbles.Count);
        Assert.All(g.Bubbles, b => Assert.Equal(LiveBubblePlace.Reading, b.Place));
    }

    [Fact]
    public void BB15_a_mars_session_is_one_bubble()
    {
        var s = S("second");
        Assert.Equal(2, LiveBubbleSamples.Row(s, LiveBubbleSamples.Mars).RequestCount);
        Bubble(LiveBubbleLayout.Build(s), LiveBubbleSamples.Mars);
    }

    [Fact]
    public void BB16_a_blocking_cycle_ends_and_draws_both_members_at_their_readings_with_lines()
    {
        var g = LiveBubbleLayout.Build(S("BB16"));
        var a = Bubble(g, 500);
        var b = Bubble(g, 501);
        Assert.Equal(LiveBubblePlace.Reading, a.Place);
        Assert.Equal(LiveBubblePlace.Reading, b.Place);
        Assert.Equal(ExpectedX(400), D(a.Cx), 2);
        Assert.Equal(ExpectedX(800), D(b.Cx), 2);
        Assert.Single(g.Links, l => l.From == 500 && l.To == 501);
        Assert.Single(g.Links, l => l.From == 501 && l.To == 500);
    }

    [Fact]
    public void BB17_under_de_DE_every_returned_string_equals_the_invariant_one()
    {
        // BB17 as the small-build gate restated it (G2; this lane changed 2b's X7 assertion: it was "no comma", then "no
        // digit,digit" in ed6920ac): every string equals the string the same call returns under InvariantCulture. A word may
        // hold a comma ("Idle, holding locks", C3-M3); an invariant N0 may hold a group comma.
        List<string> Run(CultureInfo c)
        {
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = c;
            try
            {
                var all = new List<string>();
                foreach (var make in LiveBubbleSamples.Samples.Values) all.AddRange(Strings(LiveBubbleLayout.Build(make())));
                all.AddRange(Strings(LiveBubbleLayout.Build(null)));
                return all;
            }
            finally { CultureInfo.CurrentCulture = culture; }
        }
        Assert.Equal("1,5", (1.5).ToString(CultureInfo.GetCultureInfo("de-DE")));   // positive control: the culture writes a comma
        var invariant = Run(CultureInfo.InvariantCulture);
        Assert.Contains(invariant, x => x.Contains('.', StringComparison.Ordinal));
        Assert.Contains(invariant, x => x.Contains("Idle, holding locks", StringComparison.Ordinal));   // positive control: words were read
        Assert.Equal(invariant, Run(CultureInfo.GetCultureInfo("de-DE")));
    }

    [Fact]
    public void BB18_one_head_and_199_blocked_fill_six_rings_inside_the_plot()
    {
        var g = LiveBubbleLayout.Build(S("BB18"));
        var head = Bubble(g, 500);
        Assert.Equal(540, D(head.Cx), 1);
        Assert.Equal(196, D(head.Cy), 1);
        var sats = g.Bubbles.Where(b => b.Place == LiveBubblePlace.Satellite).ToList();
        Assert.Equal(199, sats.Count);
        var rings = sats.GroupBy(b => (int)Math.Round(Dist(b, head))).OrderBy(x => x.Key).Select(x => (x.Key, x.Count())).ToList();
        Assert.Equal(new[] { (40, 17), (54, 24), (68, 30), (82, 36), (96, 43), (110, 49) }, rings);
        Assert.All(sats, b => { Assert.InRange(D(b.Cx), 86, 994); Assert.InRange(D(b.Cy), 18, 374); });
        Assert.Equal(199, g.Links.Count);
    }

    [Fact]
    public void BB19_satellites_of_a_head_in_the_column_or_at_the_top_clamp_stay_inside_the_plot()
    {
        foreach (var name in new[] { "BB19-column", "BB19-top" })
        {
            var g = LiveBubbleLayout.Build(S(name));
            var sats = g.Bubbles.Where(b => b.Place == LiveBubblePlace.Satellite).ToList();
            Assert.Equal(30, sats.Count);
            Assert.All(sats, b => { Assert.InRange(D(b.Cx), 86, 994); Assert.InRange(D(b.Cy), 18, 374); });
            Assert.All(sats, b => Assert.Single(g.Links, l => l.From == b.SessionId && l.To == 500));
        }
        Assert.Equal(LiveBubblePlace.NoRate, Bubble(LiveBubbleLayout.Build(S("BB19-column")), 500).Place);
        Assert.Equal("12", Bubble(LiveBubbleLayout.Build(S("BB19-top")), 500).Cy);
    }

    [Fact]
    public void BB20_two_heads_at_one_reading_keep_their_own_trees()
    {
        var g = LiveBubbleLayout.Build(S("BB20"));
        Assert.Equal(Bubble(g, 500).Cx, Bubble(g, 501).Cx);
        foreach (var (sat, head) in new[] { (502, 500), (503, 500), (504, 501), (505, 501) })
            Assert.Single(g.Links, l => l.From == sat && l.To == head);
        Assert.Equal(4, g.Links.Count);
    }

    [Fact]
    public void BB21_a_first_sample_of_120_rows_shows_66_in_the_column_and_counts_the_rest()
    {
        // F14's row with the BB25 ruling (b): the column has three sub-columns (x 20, 40, 60) of 22, so 66 places.
        var g = LiveBubbleLayout.Build(S("BB21"));
        Assert.Equal(66, g.Bubbles.Count(b => b.Place == LiveBubblePlace.NoRate));
        Assert.Equal("+54 more", g.MoreText);
        Assert.Contains(g.Labels, t => t.Text == "+54 more");
        Assert.Equal(new[] { "20", "40", "60" }, g.Bubbles.Select(b => b.Cx).Distinct().OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal("356", g.Bubbles.Max(b => D(b.Cy)).ToString(CultureInfo.InvariantCulture));
        // The lowest ids are shown (group 4 by session id).
        Assert.Equal(Enumerable.Range(1000, 66), g.Bubbles.Select(b => b.SessionId).OrderBy(x => x));
    }

    [Fact]
    public void BB22_an_idle_wait_holding_a_transaction_is_a_chip_not_a_bubble()
    {
        var s = S("BB22");
        var row = LiveBubbleSamples.Row(s, LiveBubbleSamples.Waitfor);
        Assert.Equal(LiveBand.IdleWait, row.Band);
        Assert.Equal(1, row.OpenTransactionCount);
        var g = LiveBubbleLayout.Build(s);
        Assert.DoesNotContain(g.Bubbles, b => b.SessionId == LiveBubbleSamples.Waitfor);
        Assert.Single(g.Holders, c => c.SessionId == LiveBubbleSamples.Waitfor);
    }

    [Fact]
    public void BB23_an_absent_root_is_the_placeholder_its_tree_rings()
    {
        var g = LiveBubbleLayout.Build(S("BB23"));
        Assert.Equal(LiveBubblePlace.Placeholder, Bubble(g, 5).Place);
        Assert.Equal(LiveBubblePlace.Satellite, Bubble(g, 700).Place);
        Assert.Single(g.Links, l => l.From == 700 && l.To == 5);
        Assert.Single(g.Links, l => l.From == 701 && l.To == 700);
        Assert.Single(g.Links, l => l.From == 702 && l.To == 700);
        Assert.Equal(3, g.Links.Count);
    }

    [Fact]
    public void BB24_the_more_cut_spares_heads_and_the_selected_session()
    {
        var s = S("BB24");
        var selected = new LiveSessionKey(999, LiveBubbleSamples.Row(s, 999).Session.LoginTime);
        var g = LiveBubbleLayout.Build(s, selected);
        Assert.Equal(59, g.Bubbles.Count(b => b.Place == LiveBubblePlace.NoRate));   // 59 column rows fit the 66 places (BB25 (b))
        Assert.Equal(LiveBubblePlace.NoRate, Bubble(g, 10).Place);
        var sel = Bubble(g, 999);
        Assert.True(sel.Selected);
        Assert.Equal(LiveBubblePlace.Satellite, Bubble(g, 11).Place);
        Assert.Equal("", g.MoreText);
        var f = LiveBubbleSamples.First();
        var burner = LiveBubbleSamples.Row(f, LiveBubbleSamples.Burner);
        var crowded = LiveBubbleSamples.Make(f, new[] { new LiveBubbleSamples.Spec(10, burner) }
            .Concat(Enumerable.Range(100, 80).Select(i => new LiveBubbleSamples.Spec(i, burner)))
            .Append(new LiveBubbleSamples.Spec(999, burner)));
        var gc = LiveBubbleLayout.Build(crowded, selected);
        Assert.True(Bubble(gc, 999).Selected);   // the selected session is never cut (group 3)
        Assert.Equal("+16 more", gc.MoreText);    // 82 rows: 66 places, the plain rows past them counted
        // Column order (S4): the head first, then the selected session, then plain rows by id.
        var column = g.Bubbles.Where(b => b.Place == LiveBubblePlace.NoRate).OrderBy(b => D(b.Cx)).ThenBy(b => D(b.Cy)).Select(b => b.SessionId).ToList();
        Assert.Equal(new[] { 10, 999, 100 }, column.Take(3));
    }

    [Fact]
    public void S1_S4_the_selected_session_is_ringed_and_a_new_login_on_its_id_is_another_session()
    {
        var s = S("BB2");
        var burner = LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner);
        var key = new LiveSessionKey(burner.Session.SessionId, burner.Session.LoginTime);
        var g = LiveBubbleLayout.Build(s, key);
        var ringed = Assert.Single(g.Bubbles, b => b.Selected);
        Assert.Equal(LiveBubbleSamples.Burner, ringed.SessionId);
        Assert.Contains("live-bubble-selected", ringed.Class, StringComparison.Ordinal);
        Assert.Equal(burner, s.Rows[ringed.RowIndex]);   // the razor builds the key from Sample.Rows[RowIndex] (S5)
        var other = LiveBubbleLayout.Build(s, key with { LoginTime = key.LoginTime.AddSeconds(1) });
        Assert.DoesNotContain(other.Bubbles, b => b.Selected);
    }

    [Fact]
    public void BB25_heads_past_the_column_places_overlap_and_are_never_cut()
    {
        // The BB25 ruling (b): a third column at x 60; past 66 places the column bubbles wrap and overlap; groups 1 to 3
        // (placeholders, heads and cycle members, the selected session) are never cut, "+N more" stays on group 4.
        var first = LiveBubbleSamples.First();
        var specs = new List<LiveBubbleSamples.Spec>();
        for (int i = 0; i < 70; i++)
        {
            specs.Add(new LiveBubbleSamples.Spec(2000 + i, LiveBubbleSamples.Row(first, LiveBubbleSamples.Burner)));
            specs.Add(new LiveBubbleSamples.Spec(3000 + i, LiveBubbleSamples.Row(first, LiveBubbleSamples.Blocked1), 2000 + i));
        }
        var g = LiveBubbleLayout.Build(LiveBubbleSamples.Make(first, specs));
        var heads = g.Bubbles.Where(b => b.Place == LiveBubblePlace.NoRate).ToList();
        Assert.Equal(70, heads.Count);
        Assert.Equal(new[] { "20", "40", "60" }, heads.Select(b => b.Cx).Distinct().OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(66, heads.Select(b => (b.Cx, b.Cy)).Distinct().Count());
        Assert.Equal("", g.MoreText);
        Assert.Equal(70, g.Bubbles.Count(b => b.Place == LiveBubblePlace.Satellite));
    }

    [Fact]
    public void BB26_an_idle_head_in_the_corner_keeps_its_tree_inside_the_up_right_quarter()
    {
        // Render ruling V1: an idle head blocker at rates 0/0 sits at (80, 380); its 3 blocked rows go evenly over the arc of
        // ring 1 that stays inside the satellite rectangle, never clamped one by one. Mutation: the arc limit removed (all
        // angles used, then clamped): RED.
        var s = LiveBubbleSamples.Second();
        var g = LiveBubbleLayout.Build(LiveBubbleSamples.Make(s, new[]
        {
            new LiveBubbleSamples.Spec(500, LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner), null, 0, 0),
            new LiveBubbleSamples.Spec(501, LiveBubbleSamples.Row(s, LiveBubbleSamples.Blocked1), 500, 0, 0),
            new LiveBubbleSamples.Spec(502, LiveBubbleSamples.Row(s, LiveBubbleSamples.Blocked1), 500, 0, 0),
            new LiveBubbleSamples.Spec(503, LiveBubbleSamples.Row(s, LiveBubbleSamples.Blocked1), 500, 0, 0),
        }));
        var head = Bubble(g, 500);
        Assert.Equal((80.0, 380.0), (D(head.Cx), D(head.Cy)));
        var sats = new[] { 501, 502, 503 }.Select(id => Bubble(g, id)).ToList();
        foreach (var b in sats)
        {
            Assert.Equal(40, Dist(b, head), 1);
            Assert.InRange(D(b.Cx), 86, 994);
            Assert.InRange(D(b.Cy), 18, 374);
            Assert.True(D(b.Cx) > 80 && D(b.Cy) < 380, "not in the up-right quarter");
        }
        for (int i = 0; i < 3; i++)
            for (int j = i + 1; j < 3; j++)
                Assert.True(Math.Sqrt(Math.Pow(D(sats[i].Cx) - D(sats[j].Cx), 2) + Math.Pow(D(sats[i].Cy) - D(sats[j].Cy), 2)) >= 12, "satellites closer than 12");
    }

    [Fact]
    public void BB27_a_head_at_the_top_edge_fills_the_lower_half_of_its_rings()
    {
        // Render ruling V1 (row BB27): head at the top edge (y 12), 20 blocked. A ring holds floor(arc / 14) of the arc whose
        // centres stay inside [86, 994] x [18, 374]: ring 1 (radius 40) holds 8, ring 2 (radius 54) 11 (arc 157.6, so
        // floor(157.6 / 14) = 11; the brief's row as corrected by gate round 1 ruling R10), so ring 3 takes the last one. All
        // in the lower half, none clamped.
        var s = LiveBubbleSamples.Second();
        var specs = new List<LiveBubbleSamples.Spec> { new(500, LiveBubbleSamples.Row(s, LiveBubbleSamples.Burner), null, 1e9f, 1000) };
        specs.AddRange(Enumerable.Range(600, 20).Select(i => new LiveBubbleSamples.Spec(i, LiveBubbleSamples.Row(s, LiveBubbleSamples.Blocked1), 500, 0, 0)));
        var g = LiveBubbleLayout.Build(LiveBubbleSamples.Make(s, specs));
        var head = Bubble(g, 500);
        Assert.Equal("12", head.Cy);
        var sats = g.Bubbles.Where(b => b.Place == LiveBubblePlace.Satellite).ToList();
        Assert.Equal(20, sats.Count);
        var rings = sats.GroupBy(b => (int)Math.Round(Dist(b, head))).OrderBy(x => x.Key).Select(x => (x.Key, x.Count())).ToList();
        Assert.Equal(new[] { (40, 8), (54, 11), (68, 1) }, rings);
        Assert.All(sats, b => { Assert.True(D(b.Cy) >= 18 && D(b.Cy) > D(head.Cy), "not below the head"); Assert.InRange(D(b.Cx), 86, 994); });
    }

    [Fact]
    public void V1_every_ring_1_round_a_place_in_the_plot_has_room()
    {
        // Render ruling V1: the clamp fallback is for a blocker whose every ring has an empty arc, which cannot happen for a
        // centre inside the plot rectangle: ring 1 round each corner, edge midpoint and the centre holds at least one.
        foreach (var x in new[] { 80.0, 540, 1000 })
            foreach (var y in new[] { 12.0, 196, 380 })
            {
                var (_, span) = LiveBubbleLayout.RingArc(x, y, LiveBubbleLayout.FirstRing);
                Assert.True(LiveBubbleLayout.FirstRing * span / LiveBubbleLayout.RingSpacing >= 1, $"no room on ring 1 round ({x}, {y})");
            }
    }

    /// <summary>Every string value reachable from <paramref name="o"/> through this namespace's records and lists.</summary>
    private static IEnumerable<string> Strings(object? o)
    {
        switch (o)
        {
            case null: yield break;
            case string s: yield return s; yield break;
            case IEnumerable e:
                foreach (var x in e) foreach (var s in Strings(x)) yield return s;
                yield break;
        }
        var t = o.GetType();
        if (t.Namespace != typeof(LiveBubbleLayout).Namespace) yield break;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            foreach (var s in Strings(p.GetValue(o))) yield return s;
    }
}
