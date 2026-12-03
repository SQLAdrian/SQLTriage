/* In the name of God, the Merciful, the Compassionate */

// ── The AppUserState / BootstrapEligibilityProof circular type-init race, EXERCISED ─────────────
//
// ⚠⚠ WHY THIS FILE EXISTS. AppUserState's static constructor (Data/Services/AppUserState.cs,
// ~line 307-315) carries a doc comment stating a liveness hazard explicitly: it forces the nested
// BootstrapEligibilityProof type's initialiser via RuntimeHelpers.RunClassConstructor, and
// BootstrapEligibilityProof's own static ctor writes back to AppUserState's private static field
// — each type's initialiser touches the other. The comment says, in its own words, "no race
// harness has been written." This file is that harness.
//
// WHAT IS REAL HERE. A genuine CLR type-initialiser race: two threads, released simultaneously off
// a Barrier, one entering through AppUserState (the same entry BootstrapProofForTests.Steal() uses
// in this test suite), the other reaching BootstrapEligibilityProof directly (it is a public nested
// type; only its constructor is private, so no reflection or UnsafeAccessor is needed to name it).
// A type initialiser runs AT MOST ONCE PER LOAD CONTEXT, so the race can only be attempted once per
// process. This test spawns Tests/RaceHarness (AppUserStateRaceHarness.exe) as a FRESH CHILD
// PROCESS per attempt — the simplest and most faithful way to get a genuinely fresh CLR per
// iteration, over a collectible AssemblyLoadContext loading a second copy of a large WPF+Blazor
// assembly repeatedly. See Tests/RaceHarness/Program.cs for the attempt itself.
//
// THE SIGNAL. Bounded-wait liveness: the harness process joins both threads with a 3-second bound
// and prints a one-line VERDICT. OK = both threads finished (this attempt did not land in the
// race window). DEADLOCK = at least one thread did not complete inside the bound — the hazard the
// doc comment describes, REPRODUCED. This test spawns MANY attempts (in parallel, to keep wall
// time bounded — the window is documented as tight).
//
// THE INVARIANT. An attempt's result comes from its own VERDICT line on stdout, never from its exit
// code alone. Each attempt has two bounds: a verdict ceiling from process start (VerdictCeiling) and
// an exit bound from the verdict line (ExitBound). Judge() is the one place a result is decided:
//   DEADLOCK, even with a missed exit bound  fails, and only this says REPRODUCED
//   ERROR                                    fails as a harness error
//   no verdict by the ceiling, or a process
//   end with no verdict at any exit code     fails as NO VERDICT
//   OK with a natural non-zero exit          fails as a bad exit
//   OK, then a missed exit bound             STALL: passes, is killed, counted and logged
// A stall can pass because OK prints only after both Join calls return true (Program.cs), so that
// attempt already finished the race, whatever then happens at exit. Measured in build window 21: one
// attempt in 150 printed OK, took over 10 s and was reported as a reproduction. That log does not show
// whether the time went at start or at exit, so both shapes are handled.
// A failure stops NEW attempts; running ones finish. There are NO RETRIES anywhere: the race window
// is tight, so a real deadlock may not repeat, and a retry would hide it.
//
// RESIDUAL. A VERDICT:DEADLOCK can still be false on a starved box, since the 3-second joins are real
// time. Not seen so far. Program.cs stays at 3 seconds, because widening it weakens detection.
//
// The judgement is tested with fake harnesses (cmd.exe one-liners) by A_verdict_ok_then_a_stalled_exit_is_a_stall,
// A_late_verdict_then_a_clean_exit_passes_with_no_stall, A_verdict_deadlock_fails_as_a_deadlock,
// A_verdict_error_fails_as_a_harness_error, A_silent_hang_is_killed_at_the_ceiling,
// No_verdict_line_fails_whatever_the_exit_code and A_verdict_ok_with_a_natural_non_zero_exit_fails_as_a_bad_exit.
// Those call the attempt method and the judge only: reaching ResolvedIterations() from them would turn
// LiveHarnessArmingIlCensusTests red.
//
// ⚠ NO EXISTING SLOW-TEST TRAIT/CATEGORY CONVENTION WAS FOUND IN THIS SUITE (grepped for
// [Trait(...)] and slow/category markers 2026-08-20; the nearest relative, LiveFactAttribute, gates
// on an external live SQL/AD environment, not on wall time, so it does not fit). This test spawns
// dozens of child processes and is genuinely slower than the suite's norm without being "live" in
// that sense, so it carries its own local marker below, on the class, rather than inventing a
// suite-wide one.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

[Trait("Speed", "Slow")]
public sealed class AppUserStateTypeInitRaceHarnessTests
{
    private readonly ITestOutputHelper _out;

    public AppUserStateTypeInitRaceHarnessTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// Default attempt count for an ordinary run. Overridable with
    /// <c>SQLT_RACE_HARNESS_ITERATIONS</c> for a deeper hunt — the window is documented as tight,
    /// so a targeted investigation may want several thousand attempts, which this default does not
    /// spend on every routine run.
    /// </summary>
    private const int DefaultIterations = 150;

    private const string IterationsVariable = "SQLT_RACE_HARNESS_ITERATIONS";

    /// <summary>From process start to the VERDICT line. The harness's joins take at most 6 seconds, so
    /// this only has to outlast a slow start on a loaded box.</summary>
    private static readonly TimeSpan VerdictCeiling = TimeSpan.FromSeconds(60);

    /// <summary>From the VERDICT line to the process exit.</summary>
    private static readonly TimeSpan ExitBound = TimeSpan.FromSeconds(10);

    /// <summary>How long a killed process gets to be gone, and how long the pipes get to drain. A
    /// grandchild can hold a pipe open, so a drain is never unbounded.</summary>
    private static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Walks up from the test assembly's own output directory to the repo root (identified by the
    /// harness project file, which only the repo root's subtree contains), the same technique
    /// AuditRestartBannerRenderTests.FindRepoRoot uses for the same reason: this must FAIL loudly
    /// if the source tree is not beside the running tests, rather than silently skip the race.
    /// </summary>
    private static string FindHarnessExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var projectPath = Path.Combine(dir.FullName, "Tests", "RaceHarness", "AppUserStateRaceHarness.csproj");
            if (File.Exists(projectPath))
            {
                // ⚠ "Debug carries no RuntimeIdentifier" — the premise the first two entries were
                // written on — IS FALSE FOR THE WAY THIS REPO MUST BE BUILT. Every build here passes
                // `-r win-x64` (a RID-less restore strips the Tests lock's win-x64 target and the next
                // --locked-mode restore fails NU1004), so a Debug build lands the harness at
                // bin\Debug\net10.0-windows\win-x64\ and this probe found nothing. PROVED 2026-09-11:
                // that was one of 28 red tests at base c216df6 (the other 27 share this lane's one cause,
                // a config resolved out of a stale bin\ rather than the payload), and it was red at
                // dev main c216df6 too — not a regression, a hand-written list of output shapes that
                // the required build outgrew. Rather than guess a third shape, the walk below is now
                // exhaustive over bin\, so a future RID or configuration cannot blind it again.
                var binRoot = Path.Combine(dir.FullName, "Tests", "RaceHarness", "bin");
                if (Directory.Exists(binRoot))
                {
                    var found = Directory
                        .EnumerateFiles(binRoot, "AppUserStateRaceHarness.exe", SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTimeUtc)   // the most recently built wins
                        .FirstOrDefault();
                    if (found != null) return found;
                }

                throw new InvalidOperationException(
                    $"Found {projectPath} but no built AppUserStateRaceHarness.exe anywhere under " +
                    $"{binRoot}. SQLTriage.Tests.csproj carries a ProjectReference to that " +
                    "project with ReferenceOutputAssembly=false specifically so `dotnet build`/" +
                    "`dotnet test` on this project also builds the harness; if that reference was " +
                    "removed, restore it rather than skipping this test.");
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            "Could not find Tests/RaceHarness/AppUserStateRaceHarness.csproj above " +
            AppContext.BaseDirectory + ". This test needs the harness source tree; it must FAIL " +
            "rather than pass silently if the tree it depends on is not present.");
    }

    private static int ResolvedIterations()
    {
        var raw = Environment.GetEnvironmentVariable(IterationsVariable);
        if (string.IsNullOrWhiteSpace(raw)) return DefaultIterations;
        return int.TryParse(raw, out var n) && n > 0 ? n : DefaultIterations;
    }

    private enum VerdictKind { None, Ok, Deadlock, Error }

    private enum AttemptJudgement { Ok, Stall, Deadlock, HarnessError, NoVerdict, BadExit }

    /// <param name="ExitedInBound">The process ended by itself inside its bound.</param>
    /// <param name="Ended">The process is gone, by itself or by the kill.</param>
    /// <param name="ExitCode">The natural exit code; null when it had to be killed.</param>
    private sealed record Attempt(
        int Index, VerdictKind Verdict, bool ExitedInBound, bool Ended, int? ExitCode,
        string StdOut, string StdErr, string Note, TimeSpan Elapsed);

    /// <summary>A whole line of stdout, and nothing else, is a verdict.</summary>
    private static VerdictKind ParseVerdict(string line) => line.Trim() switch
    {
        "VERDICT:OK" => VerdictKind.Ok,
        "VERDICT:DEADLOCK" => VerdictKind.Deadlock,
        "VERDICT:ERROR" => VerdictKind.Error,
        _ => VerdictKind.None,
    };

    /// <summary>The one place an attempt's result is decided; the table is in the file header.</summary>
    private static AttemptJudgement Judge(Attempt a) => a.Verdict switch
    {
        VerdictKind.Deadlock => AttemptJudgement.Deadlock,
        VerdictKind.Error => AttemptJudgement.HarnessError,
        VerdictKind.None => AttemptJudgement.NoVerdict,
        VerdictKind.Ok when !a.ExitedInBound => AttemptJudgement.Stall,
        VerdictKind.Ok when a.ExitCode != 0 => AttemptJudgement.BadExit,
        _ => AttemptJudgement.Ok,
    };

    private static bool IsFailure(AttemptJudgement j) => j is not (AttemptJudgement.Ok or AttemptJudgement.Stall);

    /// <summary>Only a DEADLOCK verdict may say REPRODUCED.</summary>
    private static string Headline(AttemptJudgement j) => j switch
    {
        AttemptJudgement.Deadlock => "REPRODUCED: the harness's bounded wait did not observe both threads complete",
        AttemptJudgement.HarnessError => "HARNESS ERROR, not a reproduction: the harness reported an exception",
        AttemptJudgement.NoVerdict => "NO VERDICT, not a reproduction: the process gave no verdict line on stdout, so the race was not measured",
        AttemptJudgement.BadExit => "BAD EXIT, not a reproduction: the race finished, then the process ended with a non-zero code",
        AttemptJudgement.Stall => "STALL, a pass: the race finished, then the process missed its exit bound and was killed",
        _ => "OK",
    };

    private static ProcessStartInfo Redirected(string fileName, string arguments = "") => new(fileName, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    private static async Task<bool> ExitsWithinAsync(Process process, TimeSpan bound)
    {
        using var deadline = new CancellationTokenSource(bound);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// One attempt, under both bounds. Stdout is read by its own task, so a child that never exits or
    /// never writes cannot hold this method: the bounds run on timers beside the read, the kill always
    /// gets to run, and the final drain is bounded too. A cancelled read of a redirected pipe is not
    /// relied on, because the pipe is a synchronous handle.
    /// </summary>
    private static async Task<Attempt> RunOneAttemptAsync(ProcessStartInfo psi, int index, TimeSpan verdictCeiling, TimeSpan exitBound)
    {
        var sw = Stopwatch.StartNew();
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Process.Start returned null for {psi.FileName}.");

        var stdOut = new StringBuilder();
        var firstVerdict = new TaskCompletionSource<VerdictKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outReader = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                {
                    lock (stdOut) stdOut.AppendLine(line);
                    var verdict = ParseVerdict(line);
                    if (verdict != VerdictKind.None) firstVerdict.TrySetResult(verdict);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The process was disposed under a read that outlived the drain bound.
            }
            firstVerdict.TrySetResult(VerdictKind.None);   // end of stdout with no verdict line
        });
        var errReader = Task.Run(async () =>
        {
            try { return await process.StandardError.ReadToEndAsync(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return ""; }
        });

        var ceilingHit = await Task.WhenAny(firstVerdict.Task, Task.Delay(verdictCeiling)) != firstVerdict.Task;
        var seen = ceilingHit ? VerdictKind.None : await firstVerdict.Task;

        var exited = !ceilingHit && await ExitsWithinAsync(process, exitBound);
        var ended = exited;
        var note = "";
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            ended = await ExitsWithinAsync(process, SettleBound);
            note = ceilingHit
                ? $"[no verdict by the {verdictCeiling.TotalSeconds:F0}s ceiling: killed]"
                : $"[missed the {exitBound.TotalSeconds:F0}s exit bound: killed]";
        }

        await Task.WhenAny(Task.WhenAll(outReader, errReader), Task.Delay(SettleBound));
        sw.Stop();

        string outText;
        lock (stdOut) outText = stdOut.ToString();
        return new Attempt(
            index, seen, exited, ended, exited ? process.ExitCode : null,
            outText, errReader.IsCompletedSuccessfully ? errReader.Result : "", note, sw.Elapsed);
    }

    /// <summary>
    /// THE RACE, ATTEMPTED MANY TIMES. Attempts run with bounded parallelism (process-spawn is the
    /// cost, not CPU, and each attempt's own barrier release is independent of every other attempt
    /// — different processes, different type-init state) so a meaningful attempt count fits in a
    /// reasonable wall time. A failing attempt stops NEW attempts; running ones finish. The test then
    /// fails with the first failing attempt's stdout and the rate as n of the attempts run.
    /// </summary>
    [Fact]
    public async Task TypeInitRace_DoesNotDeadlock_AcrossManyFreshProcessAttempts()
    {
        var exePath = FindHarnessExe();
        var iterations = ResolvedIterations();
        var degreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));

        _out.WriteLine($"Harness: {exePath}");
        _out.WriteLine($"Iterations: {iterations} (override with {IterationsVariable}); parallelism: {degreeOfParallelism}");

        var results = new List<Attempt>(iterations);
        var overallSw = Stopwatch.StartNew();
        using var stopNew = new CancellationTokenSource();

        await Parallel.ForEachAsync(
            Enumerable.Range(0, iterations),
            new ParallelOptions { MaxDegreeOfParallelism = degreeOfParallelism },
            async (i, ct) =>
            {
                if (stopNew.IsCancellationRequested) return;
                var attempt = await RunOneAttemptAsync(Redirected(exePath), i, VerdictCeiling, ExitBound);
                if (IsFailure(Judge(attempt))) stopNew.Cancel();
                lock (results) results.Add(attempt);
            });

        overallSw.Stop();
        _out.WriteLine($"Completed {results.Count} attempts in {overallSw.Elapsed}.");

        var stalls = results.Where(a => Judge(a) == AttemptJudgement.Stall).OrderBy(a => a.Index).ToList();
        _out.WriteLine($"Stalls: {stalls.Count} of {results.Count} attempts run.");
        foreach (var stall in stalls)
            _out.WriteLine($"  attempt {stall.Index} {stall.Note} after {stall.Elapsed}: {stall.StdOut.Trim()}");

        var failures = results.Where(a => IsFailure(Judge(a))).OrderBy(a => a.Index).ToList();
        var because = "every attempt must give a VERDICT:OK and end, or stall after one";

        if (failures.Count > 0)
        {
            // A deadlock is the finding, so it leads even when another kind of failure came first.
            var first = failures.FirstOrDefault(a => Judge(a) == AttemptJudgement.Deadlock) ?? failures[0];
            var headline = Headline(Judge(first));
            _out.WriteLine($"{headline} (attempt {first.Index}, exit {first.ExitCode?.ToString() ?? "none"}) {first.Note}");
            _out.WriteLine("stdout: " + first.StdOut);
            _out.WriteLine("stderr: " + first.StdErr);
            _out.WriteLine(
                $"Failure rate: {failures.Count} of {results.Count} attempts run " +
                $"({100.0 * failures.Count / results.Count:F2}%), deadlocks {failures.Count(a => Judge(a) == AttemptJudgement.Deadlock)}.");
            because = Judge(first) == AttemptJudgement.Deadlock
                ? "a VERDICT:DEADLOCK means the harness's own bounded wait did not observe both threads " +
                  "complete (see the failing attempt's stdout in the test output above). This is the " +
                  "circular type-initialiser deadlock AppUserState's static constructor documents as a " +
                  "read-but-unexercised hazard, now REPRODUCED. Per the task brief this is reported, not " +
                  "silently patched: the fix touches an RBAC security boundary and needs its own " +
                  "reviewed change"
                : headline;
        }

        failures.Should().BeEmpty(because);
    }

    // ── The judgement, against fake harnesses (cmd.exe one-liners; no temp file, bounds of 1-3 s) ──

    // The two slow exits outlive their 1 s exit bound by about 30 s (ping -n 31), not 3 s: the bound starts when the
    // verdict is READ, and on a slow runner that read lagged enough for a ~3 s fake to exit inside it (CI run
    // 41716884692, 1 of 5). The attempt kills the tree at the bound, so the wall time does not grow.
    private const string FakeOkThenSlowExit = "echo VERDICT:OK& ping -n 31 127.0.0.1 >nul";
    private const string FakeSlowStartThenOk = "ping -n 3 127.0.0.1 >nul & echo VERDICT:OK";
    private const string FakeDeadlock = "echo VERDICT:DEADLOCK& exit /b 1";
    private const string FakeDeadlockThenSlowExit = "echo VERDICT:DEADLOCK& ping -n 31 127.0.0.1 >nul";
    private const string FakeError = "echo VERDICT:ERROR& exit /b 2";
    private const string FakeSilentHang = "ping -n 30 127.0.0.1 >nul";
    private const string FakeSilentExitZero = "exit /b 0";
    private const string FakeSilentCrash = "exit /b 3";
    private const string FakeOkThenBadExit = "echo VERDICT:OK& exit /b 3";
    private const string FakeOkOnStderr = "echo VERDICT:OK 1>&2";

    private static readonly TimeSpan ShortBound = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RoomyBound = TimeSpan.FromSeconds(10);

    private static Task<Attempt> RunFake(string command, TimeSpan verdictCeiling, TimeSpan exitBound) =>
        RunOneAttemptAsync(Redirected("cmd.exe", "/c \"" + command + "\""), 0, verdictCeiling, exitBound);

    [Fact]
    public async Task A_verdict_ok_then_a_stalled_exit_is_a_stall()
    {
        var a = await RunFake(FakeOkThenSlowExit, RoomyBound, ShortBound);

        a.Verdict.Should().Be(VerdictKind.Ok);
        a.ExitedInBound.Should().BeFalse();
        Judge(a).Should().Be(AttemptJudgement.Stall);
        IsFailure(Judge(a)).Should().BeFalse("OK printed only after both joins returned, so the race is answered");
        a.Ended.Should().BeTrue("a stall is killed, not left behind");
    }

    [Fact]
    public async Task A_late_verdict_then_a_clean_exit_passes_with_no_stall()
    {
        // The slow-start reading of the measured flake: nothing on stdout for a while, then OK and a
        // clean exit. The exit bound runs from the verdict, so this is not a kill and not a stall.
        var a = await RunFake(FakeSlowStartThenOk, RoomyBound, RoomyBound);

        Judge(a).Should().Be(AttemptJudgement.Ok);
        a.ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task A_verdict_deadlock_fails_as_a_deadlock()
    {
        var plain = await RunFake(FakeDeadlock, RoomyBound, RoomyBound);
        var stalled = await RunFake(FakeDeadlockThenSlowExit, RoomyBound, ShortBound);

        Judge(plain).Should().Be(AttemptJudgement.Deadlock);
        stalled.ExitedInBound.Should().BeFalse("the stalled specimen must really miss its exit bound, or it proves nothing");
        Judge(stalled).Should().Be(AttemptJudgement.Deadlock, "the verdict wins over a missed exit bound");
    }

    [Fact]
    public async Task A_verdict_error_fails_as_a_harness_error()
    {
        var a = await RunFake(FakeError, RoomyBound, RoomyBound);

        Judge(a).Should().Be(AttemptJudgement.HarnessError);
    }

    [Fact]
    public async Task A_silent_hang_is_killed_at_the_ceiling()
    {
        var a = await RunFake(FakeSilentHang, ShortBound, ShortBound);

        Judge(a).Should().Be(AttemptJudgement.NoVerdict);
        a.Ended.Should().BeTrue("the ceiling must kill a child that never gives a verdict");
        a.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the fake sleeps for 29 s, and the test must not");
    }

    [Fact]
    public async Task No_verdict_line_fails_whatever_the_exit_code()
    {
        var exitZero = await RunFake(FakeSilentExitZero, RoomyBound, RoomyBound);
        var crash = await RunFake(FakeSilentCrash, RoomyBound, RoomyBound);
        var onStderr = await RunFake(FakeOkOnStderr, RoomyBound, RoomyBound);

        exitZero.ExitCode.Should().Be(0);
        Judge(exitZero).Should().Be(AttemptJudgement.NoVerdict);
        crash.ExitCode.Should().Be(3);
        Judge(crash).Should().Be(AttemptJudgement.NoVerdict);
        Judge(onStderr).Should().Be(AttemptJudgement.NoVerdict, "only stdout carries a verdict");
    }

    [Fact]
    public async Task A_verdict_ok_with_a_natural_non_zero_exit_fails_as_a_bad_exit()
    {
        var a = await RunFake(FakeOkThenBadExit, RoomyBound, RoomyBound);

        a.ExitCode.Should().Be(3);
        Judge(a).Should().Be(AttemptJudgement.BadExit);
    }

    [Fact]
    public void Only_a_deadlock_says_reproduced()
    {
        foreach (var judgement in Enum.GetValues<AttemptJudgement>())
            Headline(judgement).Contains("REPRODUCED", StringComparison.Ordinal)
                .Should().Be(judgement == AttemptJudgement.Deadlock, judgement.ToString());
    }

    [Theory]
    [InlineData("VERDICT:OK", true)]
    [InlineData("  VERDICT:OK  ", true)]
    [InlineData("note VERDICT:OK", false)]
    [InlineData("VERDICT:OK later", false)]
    public void Only_a_whole_line_is_a_verdict(string line, bool isVerdict)
    {
        (ParseVerdict(line) == VerdictKind.Ok).Should().Be(isVerdict);
    }
}
