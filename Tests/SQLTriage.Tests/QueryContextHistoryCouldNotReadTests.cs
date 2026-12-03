/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// K7b, W7-07 (lane antigravity-waves-1-7-land, A2 wave 1 tail). INVARIANT: when the stored blocking and deadlock
/// history cannot be read, the Top Queries page says "Blocking history could not be read", never "not captured"
/// (<c>HistoryState.NothingStored</c>), and the failure is never reported as a failure of the LIVE blocking read
/// (<c>CurrentBlockingError</c> carries the live read's own error only).
///
/// <para>RED on the base (7618e0b8): <c>HistoryState</c> had no CouldNotRead, the service set NothingStored for a
/// failed read and put the store's note into CurrentBlockingError. The new members are reached by name (reflection,
/// Enum.TryParse) so this file compiles on the base and fails there by assertion.</para>
///
/// <para>The service's decision is tested through <c>QueryContextService.HistoryOutcome</c>, the one place
/// <c>GetTopQueriesAsync</c> decides both values; the page read itself needs a SQL Server and is not run here.</para>
/// </summary>
public sealed class QueryContextHistoryCouldNotReadTests
{
    private static HistoryState CouldNotRead()
    {
        Assert.True(Enum.TryParse<HistoryState>("CouldNotRead", out var state),
            "HistoryState.CouldNotRead does not exist: a failed history read can only be shown as NothingStored (W7-07).");
        return state;
    }

    private static (HistoryState History, string? CurrentBlockingError) Outcome(bool couldNotRead, int stored, string? currentError)
    {
        var method = typeof(QueryContextService).GetMethod("HistoryOutcome", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(method != null,
            "QueryContextService.HistoryOutcome does not exist: the page read has no one place that keeps a failed history read "
            + "apart from 'not captured' and from the live read's error (W7-07).");
        var result = (ITuple)method!.Invoke(null, new object?[] { couldNotRead, stored, currentError })!;
        return ((HistoryState)result[0]!, (string?)result[1]);
    }

    [Fact]
    public void A_failed_history_read_is_CouldNotRead_and_is_not_reported_as_a_live_read_failure()
    {
        var expected = CouldNotRead();

        var outcome = Outcome(couldNotRead: true, stored: 0, currentError: null);
        Assert.Equal(expected, outcome.History);
        Assert.Null(outcome.CurrentBlockingError);

        // Rows are never trusted over the flag, and the live read's own error passes through untouched.
        var both = Outcome(couldNotRead: true, stored: 3, currentError: "live read failed");
        Assert.Equal(expected, both.History);
        Assert.Equal("live read failed", both.CurrentBlockingError);
    }

    [Fact]
    public void A_history_that_was_read_is_NothingStored_or_Stored_as_before()
    {
        CouldNotRead();   // red on the base with the reason, before the reflection below
        Assert.Equal(HistoryState.NothingStored, Outcome(false, 0, null).History);
        Assert.Equal(HistoryState.Stored, Outcome(false, 2, null).History);
        Assert.Equal("live read failed", Outcome(false, 2, "live read failed").CurrentBlockingError);
    }

    [Fact]
    public void The_page_note_for_a_failed_history_read_says_could_not_be_read_and_never_not_captured()
    {
        var state = CouldNotRead();
        foreach (var (deadlocks, blocking, blockingNow) in new[] { (0, 0, 0), (0, 0, 1), (1, 1, 0) })
        {
            var note = QueryContextRender.LockingEmptyNote(state, deadlocks, blocking, blockingNow);
            Assert.NotNull(note);
            Assert.Contains("Blocking history could not be read", note);
            Assert.NotEqual(QueryContextText.HistoryNotCaptured, note);
            Assert.NotEqual(QueryContextText.HistoryNoneForQuery, note);
        }
    }
}
