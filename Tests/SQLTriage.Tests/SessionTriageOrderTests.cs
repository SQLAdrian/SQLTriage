/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// A2 (lane live-pain-now, 2026-09-27): <see cref="SessionTriageOrder"/> is the ONE order the Live Sessions
/// page shows sessions in. Before it, <c>Pages/Sessions.razor</c> re-sorted by CPU + reads + writes, so a
/// sleeping head blocker sorted 11th of 15 (PROVED, REV section 1).
/// </summary>
public sealed class SessionTriageOrderTests
{
    [Fact]
    public void PR_AGE_FormatAge_is_culture_invariant()
    {
        // the invariant culture. Mutation: the hour branch back to an interpolation, $"{s / 3600.0:N1} h" (RED: "3,5 h").
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("3,5", (3.5).ToString("N1"));   // positive control: the culture is in force
            Assert.Equal("3.5 h", SessionTriageOrder.FormatAge(12600));
            Assert.Equal("12 min", SessionTriageOrder.FormatAge(720));
            Assert.Equal("45 s", SessionTriageOrder.FormatAge(45));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    private static SessionInfo Sleeping(int spid, int openTran = 0, int? tranAge = null, long cpu = 0, long reads = 0) =>
        new() { SPID = spid, SessionStatus = "sleeping", OpenTransactionCount = openTran, TranAgeSec = tranAge, CpuTime = cpu, LogicalReads = reads };

    private static SessionInfo Running(int spid, long elapsed, int blockedBy = 0, long cpu = 0) =>
        new() { SPID = spid, SessionStatus = "running", RequestStatus = blockedBy > 0 ? "suspended" : "running", TotalElapsedTime = elapsed, BlockingSessionId = blockedBy, CpuTime = cpu };

    [Fact]
    public void A_sleeping_head_blocker_sorts_first_even_with_the_least_activity()
    {
        var head = Sleeping(67, openTran: 1, tranAge: 40);
        head.IsHeadBlocker = true;
        head.BlockedCount = 1;

        var sessions = new List<SessionInfo>
        {
            Sleeping(51, cpu: 90000, reads: 5_000_000),
            Running(80, elapsed: 20, cpu: 70000),
            Running(68, elapsed: 2600, blockedBy: 67),
            head,
            Sleeping(52, openTran: 2, tranAge: 900),
        };

        SessionTriageOrder.Sort(sessions).Select(s => s.SPID).Should().Equal(67, 68, 52, 80, 51);
    }

    [Fact]
    public void Groups_are_head_then_blocked_then_idle_in_transaction_then_running_then_the_rest()
    {
        var head = Sleeping(10); head.IsHeadBlocker = true; head.BlockedCount = 1;
        SessionTriageOrder.Group(head).Should().Be(0);
        SessionTriageOrder.Group(Running(11, 5, blockedBy: 10)).Should().Be(1);
        SessionTriageOrder.Group(Sleeping(12, openTran: 1, tranAge: 3)).Should().Be(2);
        SessionTriageOrder.Group(Running(13, 5)).Should().Be(3);
        SessionTriageOrder.Group(Sleeping(14)).Should().Be(4);
    }

    [Fact]
    public void Inside_a_group_the_tie_breaks_are_blocked_count_then_transaction_age_then_elapsed_then_activity_then_spid()
    {
        var h1 = Sleeping(20); h1.IsHeadBlocker = true; h1.BlockedCount = 1;
        var h2 = Sleeping(21); h2.IsHeadBlocker = true; h2.BlockedCount = 4;
        SessionTriageOrder.Sort(new[] { h1, h2 }).Select(s => s.SPID).Should().Equal(21, 20);

        SessionTriageOrder.Sort(new[] { Sleeping(30, 1, tranAge: 5), Sleeping(31, 1, tranAge: 500) })
            .Select(s => s.SPID).Should().Equal(31, 30);

        SessionTriageOrder.Sort(new[] { Running(40, 10), Running(41, 9000) })
            .Select(s => s.SPID).Should().Equal(41, 40);

        SessionTriageOrder.Sort(new[] { Sleeping(50, cpu: 1), Sleeping(51, cpu: 100), Sleeping(49, cpu: 1) })
            .Select(s => s.SPID).Should().Equal(51, 49, 50);
    }

    /// <summary>
    /// Ruled 2026-09-29 (lane blocking-tree-chain-count): inside a group, most sessions blocked in the WHOLE chain
    /// first (the N the badge shows), the direct count as the tie-break. The rows above set only the direct count, so a
    /// chain-first comparer passes them unchanged; here chain and direct disagree.
    /// </summary>
    [Fact]
    public void Head_blockers_rank_by_the_whole_chain_first_and_direct_victims_break_ties()
    {
        SessionInfo Head(int spid, int chain, int direct)
        {
            var h = Sleeping(spid);
            h.IsHeadBlocker = true;
            h.ChainBlockedCount = chain;
            h.BlockedCount = direct;
            return h;
        }

        // 60 -> 63 -> {114, 115}: 3 in the chain, 1 directly; 70 blocks 2, both directly.
        SessionTriageOrder.Sort(new[] { Head(70, chain: 2, direct: 2), Head(60, chain: 3, direct: 1) })
            .Select(s => s.SPID).Should().Equal(60, 70);

        // Equal chains: more direct victims first, whatever the SPID order.
        SessionTriageOrder.Sort(new[] { Head(20, chain: 3, direct: 1), Head(21, chain: 3, direct: 3) })
            .Select(s => s.SPID).Should().Equal(21, 20);
    }

    /// <summary>
    /// The same rule inside the BLOCKED group (gate finding G1, 2026-09-29): a blocked session that also blocks others
    /// ranks by its whole chain first. Without this row, a comparer that applied chain-first to head blockers only
    /// stayed green (gate mutation g3).
    /// </summary>
    [Fact]
    public void Blocked_sessions_that_block_others_rank_by_the_whole_chain_first_too()
    {
        SessionInfo Blocked(int spid, int chain, int direct)
        {
            var s = Running(spid, elapsed: 5, blockedBy: 60);
            s.ChainBlockedCount = chain;
            s.BlockedCount = direct;
            return s;
        }

        // 63 blocks 3 in its chain, 1 directly; 80 blocks 2, both directly. Both are blocked by 60.
        SessionTriageOrder.Sort(new[] { Blocked(80, chain: 2, direct: 2), Blocked(63, chain: 3, direct: 1) })
            .Select(s => s.SPID).Should().Equal(63, 80);
    }

    [Theory]
    [InlineData(null, "an unknown time")]
    [InlineData(-3, "0 s")]
    [InlineData(45, "45 s")]
    [InlineData(720, "12 min")]
    public void FormatAge_names_its_unit(int? seconds, string expected) =>
        SessionTriageOrder.FormatAge(seconds).Should().Be(expected);

    [Fact]
    public void SG6_SessionDetailPanel_FormatMs_is_culture_invariant()
    {
        // Small-gate correction SG6 (lane live-timeline-chips-4b, FINISH ALL S): the old page's detail panel formats with the
        // invariant culture, as FormatAge does (C3-H4). Mutation PR-FMS: the interpolation put back (RED under de-DE).
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("1,5", (1.5).ToString(System.Globalization.CultureInfo.CurrentCulture));   // positive control: the culture writes a comma
            Assert.Equal("999 ms", SQLTriage.Components.Shared.SessionDetailPanel.FormatMs(999));
            Assert.Equal("1.5 sec", SQLTriage.Components.Shared.SessionDetailPanel.FormatMs(1500));
            Assert.Equal("2.5 min", SQLTriage.Components.Shared.SessionDetailPanel.FormatMs(150_000));
            Assert.Equal("1.5 hr", SQLTriage.Components.Shared.SessionDetailPanel.FormatMs(5_400_000));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }
}
