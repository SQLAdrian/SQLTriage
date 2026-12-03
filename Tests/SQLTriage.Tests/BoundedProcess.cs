/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE ONE WAY A TEST RUNS A CHILD PROCESS (lane small-waitexit, 2026-11-03).
///
/// <para><b>INVARIANT: no test that starts a child process can wait past its own stated bound, or call a
/// slow exit a failure of something else.</b> Before this lane, 14 test sites read a redirected stream to
/// its end synchronously BEFORE <c>WaitForExit(n)</c>, so the bound never started; 10 of them read stdout
/// and then stderr in turn, which deadlocks when a child fills the stderr pipe before it closes stdout;
/// three more waited with <c>WaitForExit()</c> and no bound at all; and 8 ignored <c>WaitForExit(n)</c>'s
/// false return and then read <c>ExitCode</c>, which throws on a live process and left the child running.</para>
///
/// <para><b>The contract</b> (critic W2): (1) each redirected stream is read by its own task from the
/// moment the process starts, before any wait; (2) the exit AND both reads run under ONE deadline measured
/// from the start; (3) at the deadline the whole process tree is killed, and the reads then drain under a
/// short second bound (<see cref="SettleBound"/>), because a process the tree kill cannot reach (an orphaned
/// grandchild that inherited the pipe) can hold a stream open; (4) <c>ExitCode</c> is read only from a
/// process that finished inside the bound; (5) a run that did not finish fails as
/// "&lt;what&gt; did not finish in N s (killed)", never as an <c>ExitCode</c> exception, and a run whose child
/// exited in time while a process it started held the output open fails as "&lt;what&gt; exited inside N s but
/// its output stayed open past the bound (...)", never as the child failing to finish (gate W-KILLED-WORDING,
/// fix round 1). <see cref="BoundedRun.Drained"/> and <see cref="BoundedRun.ExitedInBound"/> report which.</para>
///
/// <para>Guards: BoundedProcessTests drives each clause against cmd.exe fake children, and
/// ChildProcessBoundCensusTests (Roslyn) fails when a test starts a process anywhere but here, outside its
/// one-row allowlist (AppUserStateTypeInitRaceHarnessTests, which runs its own bounded verdict protocol).</para>
/// </summary>
internal static class BoundedProcess
{
    /// <summary>How long the process may take to die, and the reads to drain, after the kill.</summary>
    internal static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(3);

    /// <summary>Runs <paramref name="psi"/> under <paramref name="bound"/> and returns what happened. Never
    /// throws because the child was slow; see <see cref="RunOrFail"/> for the form a test usually wants.</summary>
    /// <param name="what">The run's name in a failure, e.g. "the checker": "the checker did not finish in 120 s (killed)".</param>
    internal static BoundedRun Run(ProcessStartInfo psi, TimeSpan bound, string what)
    {
        ArgumentNullException.ThrowIfNull(psi);
        if (bound <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(bound), bound, "A bound must be positive.");

        var clock = Stopwatch.StartNew();
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"{what} did not start: Process.Start returned null for {psi.FileName}.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var drained = false;
        try
        {
            // (1) Both reads start before any wait.
            var outPump = psi.RedirectStandardOutput ? Pump(process.StandardOutput, stdout) : Task.CompletedTask;
            var errPump = psi.RedirectStandardError ? Pump(process.StandardError, stderr) : Task.CompletedTask;
            var reads = Task.WhenAll(outPump, errPump);

            // (2) The exit and both reads, under one deadline from the start.
            var exited = process.WaitForExit(Remaining(bound, clock));
            var exitedInBound = exited;
            drained = exited && reads.Wait(Remaining(bound, clock));

            var killed = false;
            if (!exited || !drained)
            {
                // (3) Kill the tree, then drain under a short second bound.
                killed = true;
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                               or AggregateException or NotSupportedException)
                {
                    // Best effort: it may have exited on its own between the wait and the kill.
                }
                exited = process.WaitForExit((int)SettleBound.TotalMilliseconds);
                drained = reads.Wait((int)SettleBound.TotalMilliseconds);
            }

            // (4) ExitCode only from a process that finished inside the bound.
            int? exitCode = killed ? null : process.ExitCode;
            return new BoundedRun(what, bound, Finished: !killed, KilledAtBound: killed, Ended: exited,
                Drained: drained, ExitedInBound: exitedInBound, exitCode, Snapshot(stdout), Snapshot(stderr), clock.Elapsed);
        }
        finally
        {
            // Disposing closes the pipe handles. While a read is still blocked on one (an orphaned grandchild
            // holds the other end), that close is not relied on to return promptly (BELIEVE, not measured), so
            // the object is left to the finalizer rather than risk the very wait this helper exists to bound.
            if (drained) process.Dispose();
        }
    }

    /// <summary>Runs <paramref name="psi"/> under <paramref name="bound"/>; a run that did not finish fails the
    /// test with <see cref="BoundedRun.TimeoutMessage"/> and the output read so far.</summary>
    internal static FinishedRun RunOrFail(ProcessStartInfo psi, TimeSpan bound, string what) =>
        Run(psi, bound, what).OrFail();

    private static int Remaining(TimeSpan bound, Stopwatch clock)
    {
        var left = bound - clock.Elapsed;
        return left <= TimeSpan.Zero ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(left.TotalMilliseconds));
    }

    /// <summary>Copies a stream into <paramref name="sink"/> as it arrives, so a run that is killed still
    /// reports what it had printed.</summary>
    private static Task Pump(StreamReader reader, StringBuilder sink) => Task.Run(async () =>
    {
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                lock (sink) sink.Append(buffer, 0, n);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe broke, or the process was disposed under the read: what was read is kept.
        }
    });

    private static string Snapshot(StringBuilder sink)
    {
        lock (sink) return sink.ToString();
    }
}

/// <summary>What one bounded run did. <see cref="ExitCode"/> is null unless the run finished inside its bound.
/// <see cref="Drained"/>: both reads reached their end (inside the bound, or after the kill inside the settle
/// bound); false after a kill means something still held a pipe. <see cref="ExitedInBound"/>: the child itself
/// exited inside the bound, whatever its output did.</summary>
internal sealed record BoundedRun(
    string What,
    TimeSpan Bound,
    bool Finished,
    bool KilledAtBound,
    bool Ended,
    bool Drained,
    bool ExitedInBound,
    int? ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Elapsed)
{
    /// <summary>Stdout then stderr, the order the migrated tests concatenated them in.</summary>
    public string Output => Stdout + Stderr;

    /// <summary>Two forms, so a held pipe is never reported as the child failing to finish.</summary>
    public string TimeoutMessage => ExitedInBound
        ? $"{What} exited inside {Seconds} s but its output stayed open past the bound (a process it started still holds the pipe and was not killed)"
        : $"{What} did not finish in {Seconds} s (killed)";

    private string Seconds => Bound.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The finished run, or a test failure that names the bound, never an ExitCode exception.</summary>
    public FinishedRun OrFail()
    {
        if (!Finished) Assert.Fail(TimeoutMessage + OutputSoFar());
        return new FinishedRun(ExitCode!.Value, Stdout, Stderr);
    }

    private string OutputSoFar()
    {
        var all = Output;
        if (all.Length == 0) return ". It printed nothing.";
        return ". Output so far (last 2000 characters):" + Environment.NewLine
               + (all.Length <= 2000 ? all : all.Substring(all.Length - 2000));
    }
}

/// <summary>A run that finished inside its bound.</summary>
internal sealed record FinishedRun(int ExitCode, string Stdout, string Stderr)
{
    /// <summary>Stdout then stderr, the order the migrated tests concatenated them in.</summary>
    public string Output => Stdout + Stderr;
}
