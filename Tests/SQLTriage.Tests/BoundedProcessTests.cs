/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The contract of <see cref="BoundedProcess"/>, one clause per test, against cmd.exe fake children (the
/// AppUserStateTypeInitRaceHarnessTests style: no temp file, bounds of seconds). Every call runs under a
/// watchdog on its own thread, so a helper that blocks past its bound (the defect under test) fails the
/// test instead of hanging the run. Lane small-waitexit (2026-11-03), critic W2/W5.
/// </summary>
public sealed class BoundedProcessTests
{
    /// <summary>The longest any of these runs may take before the helper itself counts as blocked.</summary>
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(45);

    private static ProcessStartInfo Cmd(string command, bool redirectStderr = true) => new("cmd.exe", "/c \"" + command + "\"")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = redirectStderr,
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    private static BoundedRun Watched(ProcessStartInfo psi, TimeSpan bound, string what)
    {
        var task = Task.Run(() => BoundedProcess.Run(psi, bound, what));
        Assert.True(task.Wait(Watchdog),
            $"BoundedProcess.Run did not return within {Watchdog.TotalSeconds:0} s for a bound of {bound.TotalSeconds:0} s: "
            + "the helper blocked past its own bound.");
        return task.Result;
    }

    [Fact]
    public void A_child_that_exits_in_bound_returns_its_code_and_both_streams()
    {
        var run = Watched(Cmd("echo out-line& echo err-line 1>&2& exit /b 3"), TimeSpan.FromSeconds(30), "the fake child");

        Assert.True(run.Finished, run.TimeoutMessage);
        Assert.False(run.KilledAtBound);
        Assert.Equal(3, run.ExitCode);
        Assert.Contains("out-line", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("err-line", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(3, run.OrFail().ExitCode);
    }

    [Fact]
    public void A_stream_that_is_not_redirected_is_not_read()
    {
        var run = Watched(Cmd("echo only-stdout", redirectStderr: false), TimeSpan.FromSeconds(30), "the fake child");

        Assert.True(run.Finished, run.TimeoutMessage);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("only-stdout", run.Stdout, StringComparison.Ordinal);
        Assert.Equal("", run.Stderr);
    }

    /// <summary>W5 (a): a child that never ends is killed at the bound, with its tree, and the run ends.</summary>
    [Fact]
    public void A_silent_hang_is_killed_at_the_bound()
    {
        var bound = TimeSpan.FromSeconds(2);
        var run = Watched(Cmd("ping -n 30 127.0.0.1 >nul"), bound, "the hanging child");

        Assert.False(run.Finished);
        Assert.True(run.KilledAtBound);
        Assert.True(run.Ended, "the hanging child was still running after the kill and the settle bound: the tree was not killed");
        Assert.True(run.Drained, "the hanging child's pipe was still held after the kill and the settle bound: only the root was killed, not its tree");
        Assert.Null(run.ExitCode);
        Assert.True(run.Elapsed >= bound - TimeSpan.FromMilliseconds(250),
            $"the run was cut at {run.Elapsed.TotalSeconds:0.0} s, before its {bound.TotalSeconds:0} s bound");
        Assert.True(run.Elapsed < bound + BoundedProcess.SettleBound + BoundedProcess.SettleBound + TimeSpan.FromSeconds(4),
            $"the run took {run.Elapsed.TotalSeconds:0.0} s against a {bound.TotalSeconds:0} s bound");
    }

    /// <summary>W5 (b): more than a pipe's worth (64 KB) on stderr BEFORE stdout closes. Reading stdout to its
    /// end first, then stderr, deadlocks here: the child blocks writing stderr and never closes stdout.</summary>
    [Fact]
    public void A_child_that_fills_stderr_before_closing_stdout_does_not_deadlock()
    {
        const string line = "0123456789012345678901234567890123456789012345678901234567890123456789";
        var run = Watched(Cmd("(for /L %i in (1,1,2000) do @echo " + line + " 1>&2) & echo stdout-done"),
            TimeSpan.FromSeconds(30), "the stderr flood");

        Assert.True(run.Finished, run.TimeoutMessage);
        Assert.Equal(0, run.ExitCode);
        Assert.True(run.Stderr.Length > 64 * 1024, $"the child wrote only {run.Stderr.Length} characters to stderr, so the pipe never filled");
        Assert.Contains("stdout-done", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>W5 (c): the child exits at once, but a grandchild it started holds the inherited stdout pipe.
    /// The middle cmd exits too, so the grandchild is an orphan the tree kill cannot reach (the MSBuild
    /// node-reuse shape). The run must still end by its bound plus the settle bound, with what it read, and its
    /// failure must say the output stayed open, not that the child did not finish (gate W-KILLED-WORDING).
    /// Ceiling (fix round 1, gate W-DEADLINE): the real worst case is bound + SettleBound plus the kill call on
    /// an exited root and thread scheduling, assumed under 0.5 s, so bound + SettleBound + 2 s leaves 1.5 s.</summary>
    [Fact]
    public void A_grandchild_holding_the_pipe_cannot_hold_the_run_past_its_bound()
    {
        var bound = TimeSpan.FromSeconds(2);
        var run = Watched(Cmd("start /b cmd /c start /b ping -n 25 127.0.0.1 & echo parent-done"), bound, "the pipe holder");

        Assert.True(run.Elapsed < bound + BoundedProcess.SettleBound + TimeSpan.FromSeconds(2),
            $"the run took {run.Elapsed.TotalSeconds:0.0} s against a {bound.TotalSeconds:0} s bound: an orphaned grandchild held it");
        Assert.False(run.Finished, "the stream closed before the bound, so this cell did not build the pipe-holder shape");
        Assert.True(run.KilledAtBound);
        Assert.True(run.ExitedInBound, "the parent did not exit inside the bound, so this cell did not build the pipe-holder shape");
        Assert.Contains("parent-done", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("stayed open", run.TimeoutMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("(killed)", run.TimeoutMessage, StringComparison.Ordinal);
    }

    /// <summary>W2 clause (2), gate W-DEADLINE (fix round 1): the exit and the reads share ONE deadline from the
    /// start. The parent waits about 4 s (ping -n 5), then exits inside its 7 s bound while an orphaned grandchild
    /// holds the pipe, so the reads get only the 3 s that are left. Real worst case: bound + SettleBound = 10 s,
    /// plus the kill call and scheduling, assumed under 0.5 s; the ceiling of 12 s leaves 1.5 s. Reads given a
    /// fresh bound after the exit end near 4 + 7 + 3 = 14 s, 2 s over the ceiling. The parent has 3 s of slack
    /// to exit inside the bound on a loaded box; if it does not, the ExitedInBound assertion names the shape.</summary>
    [Fact]
    public void A_late_exit_leaves_the_reads_only_what_is_left_of_the_bound()
    {
        var bound = TimeSpan.FromSeconds(7);
        var run = Watched(Cmd("start /b cmd /c start /b ping -n 25 127.0.0.1 & ping -n 5 127.0.0.1 >nul & echo parent-done"),
            bound, "the late parent");

        Assert.True(run.ExitedInBound, "the parent did not exit inside the bound, so this cell did not build the late-exit shape");
        Assert.False(run.Finished, "the stream closed before the bound, so this cell did not build the pipe-holder shape");
        Assert.True(run.KilledAtBound);
        Assert.True(run.Elapsed >= bound - TimeSpan.FromMilliseconds(250),
            $"the run was cut at {run.Elapsed.TotalSeconds:0.0} s, before its {bound.TotalSeconds:0} s bound");
        Assert.True(run.Elapsed < bound + BoundedProcess.SettleBound + TimeSpan.FromSeconds(2),
            $"the run took {run.Elapsed.TotalSeconds:0.0} s against a {bound.TotalSeconds:0} s bound: the reads were given "
            + "a fresh bound after the exit instead of what was left of the one deadline");
        Assert.Contains("parent-done", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>W5 (d): a run that did not finish never has its ExitCode read; it fails as a timeout.</summary>
    [Fact]
    public void A_run_that_did_not_finish_fails_with_the_timeout_message_not_an_exit_code_error()
    {
        var run = Watched(Cmd("ping -n 30 127.0.0.1 >nul"), TimeSpan.FromSeconds(1), "the slow child");

        Assert.Null(run.ExitCode);
        var failure = Record.Exception(() => run.OrFail());
        Assert.NotNull(failure);
        Assert.IsNotType<InvalidOperationException>(failure);
        Assert.Contains("the slow child did not finish in 1 s (killed)", failure!.Message, StringComparison.Ordinal);
    }
}
