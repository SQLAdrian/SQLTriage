/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>
/// THE TIME BUDGETS of the guarded capture (lane change-plan-4, stage B1b (d); brief I3, R6), in ONE place, so the time this
/// lane ADDS to one change check has a stated ceiling: <see cref="LaneAddedWorstCaseSeconds"/>. Every round trip the lane makes
/// is bounded INCLUDING its connection open (a per-call deadline token, <see cref="CallDeadlineSeconds"/>), because the
/// saved connection's own ConnectTimeout is a user setting with no upper limit.
/// <para>INVARIANT: the change check's window plus the lane's worst case stays under the stale-claim limit
/// (ChangeVerificationStore.StaleRunning, 10 minutes). Pinned by
/// <c>SQLTriage.Tests.Gated.GuardedProfilingTests.The_lane_adds_at_most_its_stated_worst_case_to_a_check</c>; the profiling
/// total is exercised by <c>Profiling_stops_at_its_60_second_total_budget_and_names_the_state</c> (mutation m13).</para>
/// <para>NOT covered here, stated plainly: the change check's pre-existing readers (PainNow, counters, Query Store, default
/// trace, backups, disk) each bound only their command, not their connection open, so a check whose server is slow to
/// connect can pass 10 minutes without this lane (builder arithmetic, B1b report).</para>
/// </summary>
public static class GuardedCaptureBudget
{
    /// <summary>Added to each round trip's own command timeout to bound its connection open (one deadline covers both).</summary>
    public const int ConnectAllowanceSeconds = 5;

    /// <summary>The Extended Events start phase, CUMULATIVE over its own calls: the database ids, the permission, the
    /// followed queries, the orphan sweep, the guard's two start readings, CREATE and START. Out of time = a named state,
    /// and nothing is created after it.</summary>
    public const int XeStartPhaseSeconds = 45;

    /// <summary>Data profiling, CUMULATIVE over everything it does (guard reads and the wait between them, the column list,
    /// every measuring statement, its own CPU reads). R6: 60 s.</summary>
    public const int ProfilingTotalSeconds = 60;
    /// <summary>R6: one profiling statement.</summary>
    public const int ProfilingStatementSeconds = 15;
    /// <summary>R6: profiling's own CPU on the server (its own session's cpu_time delta).</summary>
    public const long ProfilingOwnCpuMs = 5000;
    /// <summary>The wait between the guard's two start readings for profiling (SQL CPU is a delta of two readings).</summary>
    public const int ProfilingGuardStartGapSeconds = 5;
    /// <summary>Between columns the guard re-reads only when at least this long passed since its last reading: a CPU delta
    /// over a few milliseconds is noise, and two reads inside one server tick are no interval at all (the guard then stops).</summary>
    public const int ProfilingGuardMinGapSeconds = 2;

    /// <summary>One round trip of the guarded capture: its command timeout plus the connection allowance.</summary>
    public static int CallDeadlineSeconds(int commandTimeoutSeconds) => commandTimeoutSeconds + ConnectAllowanceSeconds;

    /// <summary>
    /// The most time this lane adds to ONE change check (window and interval of ChangeVerificationCapture). Extended Events:
    /// the start phase; one guard read per interval after the start decision; the stop phase (ring buffer read, STOP, DROP);
    /// one DROP retried at dispose when the stop phase's drop failed. Profiling: its total. A guard trip mid-window replaces
    /// the stop phase with STOP + DROP, which is shorter, so the sum below is the ceiling.
    /// </summary>
    public static int LaneAddedWorstCaseSeconds(int windowSeconds, int intervalSeconds)
    {
        var steps = Math.Max(1, windowSeconds / Math.Max(1, intervalSeconds));
        var runningReads = steps - 1;   // the first interval's read is the start decision, inside the start phase
        var xe = XeStartPhaseSeconds
                 + runningReads * CallDeadlineSeconds(SqlXeCaptureServer.LoadTimeoutSeconds)
                 + CallDeadlineSeconds(SqlXeCaptureServer.RingTimeoutSeconds)
                 + 2 * CallDeadlineSeconds(SqlXeCaptureServer.DdlTimeoutSeconds)
                 + CallDeadlineSeconds(SqlXeCaptureServer.DdlTimeoutSeconds);
        return xe + ProfilingTotalSeconds;
    }
}

/// <summary>The cumulative budget ran out: the caller records its named state and makes no further call.</summary>
public sealed class TimeBudgetExceededException : Exception
{
    public TimeBudgetExceededException() : base("the time budget ran out") { }
}

/// <summary>
/// A CUMULATIVE time budget over a series of round trips. Each call gets a deadline token (linked to the caller's) that
/// fires at the smaller of its own limit and what is left of the budget, so no call can outlive the budget, its connection
/// open included. Elapsed time is read from <see cref="TimeProvider.GetUtcNow"/> so tests drive it with a fake clock.
/// A call cancelled by its own limit (budget left) is a <see cref="TimeoutException"/>; one cancelled because the budget
/// ran out, or started with none left, is a <see cref="TimeBudgetExceededException"/>. The caller's own cancellation
/// propagates unchanged.
/// </summary>
public sealed class TimeBudget
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _total;
    private TimeSpan _spent;

    public TimeBudget(TimeProvider clock, TimeSpan total)
    {
        _clock = clock;
        _total = total;
    }

    public TimeSpan Spent => _spent;
    public TimeSpan Remaining => _total - _spent;

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, TimeSpan perCall, CancellationToken ct)
    {
        var left = Remaining;
        if (left <= TimeSpan.Zero) throw new TimeBudgetExceededException();
        var limit = perCall < left ? perCall : left;
        var start = _clock.GetUtcNow();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            return await body(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (limit < perCall) throw new TimeBudgetExceededException();
            throw new TimeoutException("the call passed its own limit");
        }
        finally
        {
            _spent += _clock.GetUtcNow() - start;
        }
    }

    public Task RunAsync(Func<CancellationToken, Task> body, TimeSpan perCall, CancellationToken ct) =>
        RunAsync(async t => { await body(t).ConfigureAwait(false); return 0; }, perCall, ct);
}
