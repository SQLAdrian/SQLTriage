/* In the name of God, the Merciful, the Compassionate */

// "What hurts now" live proof, READ-ONLY (lane live-pain-now, stage B, 2026-09-27). Runs the REAL sampler batch
// (PainNowSampler.SampleAsync, the code the panel runs) against each target and records, per run, the CPU ms and
// logical reads the batch cost its own session (sys.dm_exec_sessions before and after, same connection). Then runs
// it under the low-privilege fixtures via EXECUTE AS LOGIN to prove one failing signal never blanks the others.
//
// INERT in a normal run: LiveFactAttribute SKIPS it unless SQLTRIAGE_LPN_READONLY_TARGETS is set.
//
// INVOCATION (first run 2026-09-27, inside a slot-1 role=sql-probe window):
//   $env:SQLTRIAGE_LPN_READONLY_TARGETS = "lpc:MSI\OLD2017,lpc:MSI\NEW2022"
//   dotnet test Tests/SQLTriage.Tests -c Release --no-build --filter "FullyQualifiedName~SQLTriage.Tests.PainNowLiveTests."
//
// Reads DMVs and msdb job history only; writes nothing; takes no lock (the batch runs READ UNCOMMITTED under the
// session-safety preamble). The impersonation uses the EXISTING fixtures sqlt_plain (VSS0) and sqlt_novad (VSS1,
// VIEW ANY DEFINITION denied), which exist on OLD2017 and NEW2022 only, and REVERTs before the connection closes.
//
// THE CHANGE CHECK'S SAMPLE (lane change-plan-painnow-ib, 2026-10-23), same arming: Live_the_change_check_sample_reads_only_
// what_the_loop_consumes runs PainNowSampler.SampleForChangeCheckAsync and reads the column names of every result set of
// DefaultPrefix + ChangeCheckBatch off the wire. The phase B DRIVER, Live_change_check_sample_beside_the_standard_workload,
// has its OWN arming (three variables, below) and is run by the gate beside tools/gate-load/Invoke-GateUnderLoad.ps1:
//   $env:SQLTRIAGE_LPN_CC_LOAD_TARGET = "lpc:MSI\NEW2022"              # ONE read-only target
//   $env:SQLTRIAGE_LPN_CC_LOAD_OUT = "<folder for change-check-samples.csv and driver.log>"
//   $env:SQLTRIAGE_LPN_CC_LOAD_START_FILE = "<tool -Out>\load-run.txt"  # written by the tool when the load starts
//   optional: SQLTRIAGE_LPN_CC_LOAD_MINUTES (15), SQLTRIAGE_LPN_CC_LOAD_INTERVAL_SECONDS (10), SQLTRIAGE_LPN_CC_LOAD_WAIT_MINUTES (300)
//   dotnet test ... --filter "FullyQualifiedName=SQLTriage.Tests.PainNowLiveTests.Live_change_check_sample_beside_the_standard_workload"
// It waits for the start file, then samples every interval until the duration ends, the run.json deadline passes or
// <start file folder>\tally.txt appears (the tool writes it when the load ends), and asserts zero failed samples, Has(waits)
// and a tempdb row on every sample, and at least 30 samples. Read-only; it seeds nothing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class PainNowLiveTests
{
    private const string TargetsVar = "SQLTRIAGE_LPN_READONLY_TARGETS";
    private const int Runs = 5;
    private readonly ITestOutputHelper _out;

    public PainNowLiveTests(ITestOutputHelper output) => _out = output;

    private static string[] Targets() =>
        LiveFactAttribute.RequireArmed(TargetsVar).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<(long Cpu, long Reads)> SessionCost(SqlConnection c)
    {
        using var q = new SqlCommand("SELECT cpu_time, logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID", c);
        using var r = await q.ExecuteReaderAsync();
        await r.ReadAsync();
        return (Convert.ToInt64(r.GetValue(0)), Convert.ToInt64(r.GetValue(1)));
    }

    [LiveFact(TargetsVar)]
    public async Task Live_the_sampler_batch_runs_clean_and_records_its_cost_per_run()
    {
        foreach (var target in Targets())
        {
            using var c = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, "lpn-painnow-cost", mars: false));
            await c.OpenAsync();

            PainNowSnapshot? previous = null, last = null;
            var cpu = new List<long>();
            var reads = new List<long>();
            for (var run = 1; run <= Runs; run++)
            {
                var before = await SessionCost(c);
                var snapshot = await PainNowSampler.SampleAsync(c);
                var after = await SessionCost(c);
                // The pair includes the one-row "before" read itself (a completed request by then); the
                // "after" read is still running when it reads the counters, so its cost is not in this pair.
                cpu.Add(after.Cpu - before.Cpu);
                reads.Add(after.Reads - before.Reads);
                _out.WriteLine($"[{target}] run {run}: cpu_ms={after.Cpu - before.Cpu} logical_reads={after.Reads - before.Reads} "
                    + $"waits={snapshot.Waits.Count} files={snapshot.Files.Count} logs={snapshot.Logs.Count} blocked={snapshot.Blocked.Count} "
                    + $"jobs_failed={snapshot.JobFailures.Count} hadr={snapshot.HadrEnabled} unavailable={(snapshot.Unavailable.Count == 0 ? "none" : string.Join(" | ", snapshot.Unavailable.Select(kv => kv.Key + "=" + kv.Value)))}");

                snapshot.Unavailable.Should().BeEmpty("a sysadmin Windows login reads every section on {0}", target);
                snapshot.Waits.Should().NotBeEmpty();
                snapshot.Workers.Should().NotBeNull();
                snapshot.Workers!.Schedulers.Should().BeGreaterThan(0);
                snapshot.Files.Should().NotBeEmpty();
                previous = last;
                last = snapshot;
                await Task.Delay(1000);
            }

            _out.WriteLine($"[{target}] cpu_ms per run: {string.Join(",", cpu)} (max {cpu.Max()}); logical_reads per run: {string.Join(",", reads)} (max {reads.Max()})");

            var result = PainNowAnalyzer.Analyze(previous, last!);
            _out.WriteLine($"[{target}] analyzer over the last two runs (window {result.WindowSeconds:0.0} s): checked={string.Join(",", result.Checked)} "
                + $"warming={string.Join(",", result.WarmingUp)} notVisible={result.NotVisible.Count} items={result.Items.Count}");
            foreach (var item in result.Items)
                _out.WriteLine($"[{target}]   {item.Severity} {item.Signal}: {item.Title} | {item.Value} | {item.Where}");
            result.NotVisible.Should().BeEmpty();
            result.CannotSee.Should().BeNull();
        }
    }

    [LiveFact(TargetsVar)]
    public async Task Live_one_failing_signal_does_not_blank_the_others_under_low_privilege_fixtures()
    {
        var partial = new List<string>();
        foreach (var target in Targets())
        {
            foreach (var fixture in new[] { "sqlt_plain", "sqlt_novad" })
            {
                using var c = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, "lpn-painnow-lowpriv", mars: false));
                await c.OpenAsync();
                using (var ex = new SqlCommand("EXECUTE AS LOGIN = @l;", c))
                {
                    ex.Parameters.AddWithValue("@l", fixture);
                    await ex.ExecuteNonQueryAsync();
                }
                PainNowSnapshot snapshot;
                try
                {
                    // Must RETURN (all fourteen result sets), whatever this login may not read.
                    snapshot = await PainNowSampler.SampleAsync(c);
                }
                finally
                {
                    using var revert = new SqlCommand("REVERT;", c);
                    await revert.ExecuteNonQueryAsync();
                }

                var result = PainNowAnalyzer.Analyze(null, snapshot);
                _out.WriteLine($"[{target} as {fixture}] unavailable: {(snapshot.Unavailable.Count == 0 ? "none" : string.Join(" | ", snapshot.Unavailable.Select(kv => kv.Key + "=" + kv.Value)))}");
                _out.WriteLine($"[{target} as {fixture}] answered: checked={string.Join(",", result.Checked)} warming={string.Join(",", result.WarmingUp)} "
                    + $"notVisible={string.Join(",", result.NotVisible.Select(g => g.Signal))} cannotSee={result.CannotSee ?? "-"} "
                    + $"rows: waits={snapshot.Waits.Count} files={snapshot.Files.Count} logs={snapshot.Logs.Count}");

                snapshot.Unavailable.Values.Should().OnlyContain(v => v.StartsWith("error ") || v.Contains(" visible") || v.StartsWith("not proved on "),
                    "every failed section carries its error number, says what is not visible, or says it is not proved on this platform");
                // A section that answered with NO error but saw only part of the server is not "checked".
                if (!snapshot.Unavailable.ContainsKey("storage"))
                    snapshot.Files.Should().NotBeEmpty("storage was reported answered, so its files must be visible");
                if (result.NotVisible.Count > 0 && (result.Checked.Count > 0 || result.WarmingUp.Count > 0))
                    partial.Add($"{target} as {fixture}");
            }
        }

        _out.WriteLine("partial (some signals failed, others answered): " + (partial.Count == 0 ? "none" : string.Join("; ", partial)));
        partial.Should().NotBeEmpty("at least one fixture must show a failed section beside answered ones, or isolation was not exercised");
    }

    [LiveFact(TargetsVar)]
    public async Task Live_the_change_check_sample_reads_only_what_the_loop_consumes()
    {
        foreach (var target in Targets())
        {
            using var c = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, "lpn-painnow-changecheck", mars: false));
            await c.OpenAsync();

            var before = await SessionCost(c);
            var snapshot = await PainNowSampler.SampleForChangeCheckAsync(c);
            var after = await SessionCost(c);
            _out.WriteLine($"[{target}] change check sample: cpu_ms={after.Cpu - before.Cpu} logical_reads={after.Reads - before.Reads} "
                + $"waits={snapshot.Waits.Count} tempdb={snapshot.Tempdb?.Tasks.ToString(CultureInfo.InvariantCulture) ?? "null"} start={snapshot.SqlServerStartTime:o} sampled={snapshot.SampledUtc:o} "
                + $"unavailable={string.Join(" | ", snapshot.Unavailable.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value))}");

            snapshot.Has(PainNowSampler.Sections.Waits).Should().BeTrue("a sysadmin Windows login reads the waits on {0}", target);
            snapshot.Waits.Should().NotBeEmpty();
            snapshot.Tempdb.Should().NotBeNull();
            snapshot.SqlServerStartTime.Should().NotBeNull();
            snapshot.SampledUtc.Should().BeAfter(DateTime.UtcNow.AddHours(-1));
            snapshot.Unavailable.Keys.Should().BeEquivalentTo(PainNowSampler.ChangeCheckUnreadSections,
                "the snapshot marks exactly the sections the change check does not read on {0}", target);
            snapshot.Unavailable.Values.Should().OnlyContain(v => v == PainNowSampler.NotReadByTheChangeCheck);
            snapshot.Heads.Should().BeEmpty("the change check never reads a head blocker or its input buffer");

            // On the wire: every result set's column names, exactly the declared shape (and so no text column).
            using var cmd = new SqlCommand(SQLTriage.Data.SqlSessionSafety.DefaultPrefix + PainNowSampler.ChangeCheckBatch, c) { CommandTimeout = 15 };
            using var r = await cmd.ExecuteReaderAsync();
            var sets = new List<string[]>();
            do
            {
                var names = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToArray();
                sets.Add(names);
                _out.WriteLine($"[{target}] result set {sets.Count}: {string.Join(", ", names)}");
            } while (await r.NextResultAsync());
            sets.Should().HaveCount(PainNowChangeCheckSampleTests.Shape.Length);
            for (var i = 0; i < sets.Count; i++)
                sets[i].Should().Equal(PainNowChangeCheckSampleTests.Shape[i], "result set {0} on {1} is the declared shape", i + 1, target);
        }
    }

    // Phase B driver (C12/R8): the change check's sample beside the standard workload. Own arming; see the header.

    private const string LoadTargetVar = "SQLTRIAGE_LPN_CC_LOAD_TARGET";
    private const string LoadOutVar = "SQLTRIAGE_LPN_CC_LOAD_OUT";
    private const string LoadStartFileVar = "SQLTRIAGE_LPN_CC_LOAD_START_FILE";
    private const int MinimumSamples = 30;

    [LiveFact(LoadTargetVar, LoadOutVar, LoadStartFileVar)]
    public async Task Live_change_check_sample_beside_the_standard_workload()
    {
        var target = LiveFactAttribute.RequireArmed(LoadTargetVar);
        var outDir = LiveFactAttribute.RequireArmed(LoadOutVar);
        var startFile = LiveFactAttribute.RequireArmed(LoadStartFileVar);
        int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : fallback;
        var minutes = Env("SQLTRIAGE_LPN_CC_LOAD_MINUTES", 15);
        var intervalSeconds = Env("SQLTRIAGE_LPN_CC_LOAD_INTERVAL_SECONDS", 10);
        var waitMinutes = Env("SQLTRIAGE_LPN_CC_LOAD_WAIT_MINUTES", 300);
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void Line(string s) { _out.WriteLine(s); log.AppendLine(s); File.WriteAllText(Path.Combine(outDir, "driver.log"), log.ToString()); }
        Line($"target {target}; {minutes} min, every {intervalSeconds} s, at least {MinimumSamples} samples; start file {startFile}");

        var waitUntil = DateTime.UtcNow.AddMinutes(waitMinutes);
        while (!File.Exists(startFile))
        {
            Assert.True(DateTime.UtcNow < waitUntil, $"the start file {startFile} did not appear within {waitMinutes} minutes");
            await Task.Delay(2000);
        }
        var tally = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(startFile))!, "tally.txt");
        DateTime? loadDeadline = null;
        try
        {
            var runDir = File.ReadAllText(startFile).Trim().TrimStart('﻿');
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(runDir, "run.json")));
            loadDeadline = DateTime.Parse(doc.RootElement.GetProperty("deadline_utc").GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }
        catch (Exception ex) { Line($"run.json not read ({ex.GetType().Name}): no load deadline, the driver runs its fixed duration"); }
        Line($"start {DateTime.UtcNow:o}: start file seen; load deadline {(loadDeadline is { } dl ? dl.ToString("o", CultureInfo.InvariantCulture) : "none")}");

        var csv = Path.Combine(outDir, "change-check-samples.csv");
        File.WriteAllText(csv, "utc,elapsed_ms,waits_rows,tempdb_tasks,has_waits,unavailable_keys,error_class\r\n");
        var cs = SessionsMarsLiveTests.ConnectionString(target, "lpn-painnow-changecheck-load", mars: false);
        int samples = 0, failed = 0, noWaits = 0, noTempdb = 0;
        var end = DateTime.UtcNow.AddMinutes(minutes);
        var stopped = "duration ended";
        while (DateTime.UtcNow < end)
        {
            if (File.Exists(tally)) { stopped = "tally.txt appeared (the load ended)"; break; }
            if (loadDeadline is { } d && DateTime.UtcNow > d) { stopped = "the load deadline passed"; break; }
            var at = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            string row;
            try
            {
                await using var c = new SqlConnection(cs);
                var s = await PainNowSampler.SampleForChangeCheckAsync(c);
                sw.Stop();
                var hasWaits = s.Has(PainNowSampler.Sections.Waits);
                if (!hasWaits) noWaits++;
                if (s.Tempdb is null) noTempdb++;
                row = string.Join(",", at.ToString("o", CultureInfo.InvariantCulture), sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
                    s.Waits.Count.ToString(CultureInfo.InvariantCulture), s.Tempdb?.Tasks.ToString(CultureInfo.InvariantCulture) ?? "",
                    hasWaits ? "1" : "0", string.Join(";", s.Unavailable.Keys.OrderBy(k => k, StringComparer.Ordinal)), "");
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                row = string.Join(",", at.ToString("o", CultureInfo.InvariantCulture), sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture), "", "", "", "",
                    ex.GetType().Name + (ex is SqlException se ? ":" + se.Number.ToString(CultureInfo.InvariantCulture) : ""));
                Line($"sample {samples + 1} FAILED: {ex.GetType().Name}: {ex.Message}");
            }
            samples++;
            File.AppendAllText(csv, row + "\r\n");
            var next = at.AddSeconds(intervalSeconds) - DateTime.UtcNow;
            if (next > TimeSpan.Zero) await Task.Delay(next);
        }
        Line($"stop {DateTime.UtcNow:o}: {stopped}; samples={samples} failed={failed} without_waits={noWaits} without_tempdb={noTempdb}; csv {csv}");

        Assert.True(failed == 0, $"{failed} of {samples} change check samples failed (see {csv})");
        Assert.True(noWaits == 0 && noTempdb == 0, $"{noWaits} samples without waits and {noTempdb} without a tempdb row (see {csv})");
        Assert.True(samples >= MinimumSamples, $"only {samples} samples (at least {MinimumSamples}): the load window was too short to judge");
    }
}
