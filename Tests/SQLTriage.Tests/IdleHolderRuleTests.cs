/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// holder rule both pages decide through (<see cref="IdleHolderRule"/>), and the old Live Sessions page's rows O1 to O5
/// </summary>
public sealed class IdleHolderRuleTests
{
    [Theory]
    // I1: no request, sleeping, open transaction, idle 45 s: shown. I2: idle 2 s: not (R3, the flicker case).
    [InlineData(false, "sleeping", 1, 45, true)]
    [InlineData(false, "sleeping", 1, 2, false)]
    [InlineData(false, "sleeping", 1, IdleHolderRule.MinSeconds, true)]
    [InlineData(false, "sleeping", 1, IdleHolderRule.MinSeconds - 1, false)]
    [InlineData(false, "SLEEPING", 3, 600, true)]
    // I3, I10: a request (running a statement, or a WAITFOR inside the transaction): not idle.
    [InlineData(true, "running", 1, 45, false)]
    [InlineData(true, "sleeping", 1, 45, false)]
    // I9: no request row but the session is not sleeping (the request began between the two DMV reads).
    [InlineData(false, "running", 1, 45, false)]
    [InlineData(false, "runnable", 1, 45, false)]
    [InlineData(false, null, 1, 45, false)]
    // No open transaction: not a holder.
    [InlineData(false, "sleeping", 0, 45, false)]
    public void PR_I1_I2_I9_the_whole_predicate(bool hasRequest, string? status, int openTran, int idle, bool expected) =>
        Assert.Equal(expected, IdleHolderRule.Shows(hasRequest, status, openTran, idle));

    [Fact]
    public void I5_O3_an_unknown_idle_age_is_never_30_seconds() =>
        Assert.False(IdleHolderRule.Shows(false, "sleeping", 1, null));

    /// <summary>The old page's call, exactly as Pages/Sessions.razor's TriageHighlights makes it (the C9 tripwire below pins the text).</summary>
    private static bool OldPageShows(SessionInfo s) =>
        s.IsHeadBlocker || IdleHolderRule.Shows(s.RequestStatus != null, s.SessionStatus, s.OpenTransactionCount, s.IdleSec);

    private static SessionInfo Holder(int? idle, int? tranAge = 720, bool head = false) =>
        new() { SPID = 63, SessionStatus = "sleeping", OpenTransactionCount = 1, IdleSec = idle, TranAgeSec = tranAge, IsHeadBlocker = head };

    [Fact]
    public void PR_O2_the_old_page_rows_O1_to_O5()
    {
        Assert.True(OldPageShows(Holder(45)));                    // O1
        Assert.False(OldPageShows(Holder(2)));                    // O2: under 30 s, no chip (the floor)
        Assert.False(OldPageShows(Holder(null)));                 // O3: unknown age
        Assert.True(OldPageShows(Holder(2, head: true)));         // O4: a head blocker at any age (R8)
        Assert.True(OldPageShows(Holder(null, head: true)));
        Assert.True(OldPageShows(Holder(45, tranAge: null)));     // O5: shown; the page drops the bracket (markup below)
        var running = Holder(45); running.RequestStatus = "running"; running.SessionStatus = "running";
        Assert.False(OldPageShows(running));
    }

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.csproj"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repo root not found"), relative));
    }

    [Fact]
    public void C9_both_pages_call_the_one_rule()
    {
        // the old page inside TriageHighlights' Where (before Take(5)) with the exact call OldPageShows makes, and the old
        // predicate is gone from that Where. Mutation PR-O2: the page's call put back to s.IsIdleInTransaction (RED).
        var page = RepoFile("Pages/Sessions.razor").Replace("\r\n", "\n");
        var at = page.IndexOf("private List<SessionInfo> TriageHighlights =>", StringComparison.Ordinal);
        Assert.True(at >= 0, "TriageHighlights is missing");
        var take = page.IndexOf(".Take(5)", at, StringComparison.Ordinal);
        Assert.True(take > at, "TriageHighlights no longer takes five");
        var body = page[at..take];
        Assert.Contains("AllSessions.Where(s => s.IsHeadBlocker || IdleHolderRule.Shows(s.RequestStatus != null, s.SessionStatus, s.OpenTransactionCount, s.IdleSec))", body);
        Assert.DoesNotContain("s.IsIdleInTransaction", body);
        // O1, O5: the idle chip keeps its idle age and adds the transaction age only when known.
        Assert.Contains("idle in open transaction for @SessionTriageOrder.FormatAge(s.IdleSec)@(s.TranAgeSec.HasValue ? \" (transaction open \" + SessionTriageOrder.FormatAge(s.TranAgeSec) + \")\" : \"\")", page);
        Assert.Contains("IdleHolderRule.Shows(", RepoFile("Components/Shared/LiveChipMath.cs"));
    }
}
