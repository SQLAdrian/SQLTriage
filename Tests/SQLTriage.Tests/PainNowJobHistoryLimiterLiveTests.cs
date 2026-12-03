/* In the name of God, the Merciful, the Compassionate */

// "What hurts now", the job history limiter signal, under a REAL limiter run in flight (lane
// bundle-agent-job-history-limiter-checks, 2026-11-19). SEEDS STATE, so it runs ONLY against NEW2022 or OLD2017 and
// refuses any other target.
//
// Rig safety: it refuses to run unless the limiter is ON (JobHistoryMaxRows is not -1) and the cap is at least 15,000
// rows above msdb.dbo.sysjobhistory's row count, so a limiter run released at the end deletes nothing. With the limiter
// off the procedure returns before it takes any lock, and nothing would fire.
//
// Seed: connection A opens a transaction and takes the table exclusively
// (SELECT TOP (1) ... FROM msdb.dbo.sysjobhistory WITH (TABLOCKX, HOLDLOCK)). Connection B runs
// msdb.dbo.sp_jobhistory_row_limiter for a job id no job has (nothing to trim) and waits behind A. The test first proves
// that B's request names A as its blocker, waits until B has run for more than 30 s, samples through the real
// PainNowSampler and PainNowAnalyzer and asserts the Warning item. A holds the lock for 40 s at most (SQL Agent's history
// writes on the rig queue for that time), and rolls back in a finally. Before and after it reads
// msdb.dbo.sp_get_sqlagent_properties and asserts both equal, and it samples once before the seed and once after the
// release and asserts no limiter item in either.
//
// The same hold now also proves the background alert agent_job_history_limiter_long: its SHIPPED query (read from
// Config/alert-definitions.json, never copied) returns a value over 30 s while B waits, and no value before the seed and
// after the release (lane bundle-sp-triage-and-alerts, ruling option b, 2026-11-25).
//
// INERT in a normal run: LiveFactAttribute SKIPS it unless SQLTRIAGE_LIMITER_SEED_TARGET is set. lane-check and the
// landing suite do not run [LiveFact] classes: a person or the lane's orchestrator runs it armed.
// INVOCATION:
//   $env:SQLTRIAGE_LIMITER_SEED_TARGET = "lpc:MSI\NEW2022"
//   dotnet test Tests/SQLTriage.Tests -c Release --no-build --filter "FullyQualifiedName~SQLTriage.Tests.PainNowJobHistoryLimiterLiveTests."

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class PainNowJobHistoryLimiterLiveTests
{
    private const string TargetVar = "SQLTRIAGE_LIMITER_SEED_TARGET";
    private const string AppPrefix = "jhl-seed-";
    private const string AlertId = "agent_job_history_limiter_long";
    private const int SafetyMarginRows = 15_000;
    private const int HoldSeconds = 33;
    private const int MaxHoldSeconds = 40;
    private readonly ITestOutputHelper _out;

    public PainNowJobHistoryLimiterLiveTests(ITestOutputHelper output) => _out = output;

    private static async Task<(int MaxRows, int MaxRowsPerJob)> AgentPropertiesAsync(SqlConnection conn)
    {
        using var cmd = new SqlCommand("EXEC msdb.dbo.sp_get_sqlagent_properties;", conn);
        using var r = await cmd.ExecuteReaderAsync();
        (await r.ReadAsync()).Should().BeTrue("sp_get_sqlagent_properties returns one row");
        return (Convert.ToInt32(r["jobhistory_max_rows"]), Convert.ToInt32(r["jobhistory_max_rows_per_job"]));
    }

    private static async Task<long> ScalarAsync(SqlConnection conn, string sql)
    {
        using var cmd = new SqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value == null || value == DBNull.Value ? -1 : Convert.ToInt64(value);
    }

    private async Task<(PainNowSnapshot Snapshot, PainNowResult Result)> SampleAsync(string target, string name)
    {
        using var reader = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "reader", mars: false));
        var snapshot = await PainNowSampler.SampleAsync(reader);
        var result = PainNowAnalyzer.Analyze(null, snapshot);
        _out.WriteLine($"[{target}] {name}: checked={string.Join(",", result.Checked)} notVisible={string.Join(",", result.NotVisible.Select(g => g.Signal + ":" + g.Reason))} "
            + $"limiter rows={snapshot.Limiter?.HistoryRows?.ToString() ?? "-"} runs={snapshot.Limiter?.Executions?.ToString() ?? "-"} requests={snapshot.Limiter?.Requests.Count.ToString() ?? "-"}");
        if (snapshot.Limiter != null)
            foreach (var request in snapshot.Limiter.Requests)
                _out.WriteLine($"[{target}]   request: spid {request.Spid} elapsed {request.ElapsedMs} ms blocker {request.BlockerSpid} wait {request.WaitType} open tran {request.OpenTran} waiters {request.Waiters} longest {request.LongestWaiterMs} ms");
        foreach (var item in result.Items)
            _out.WriteLine($"[{target}]   {item.Severity} {item.Signal}: {item.Title} | {item.Value} | {item.Where} | {item.Detail}");
        return (snapshot, result);
    }

    private static readonly Lazy<SQLTriage.Data.Models.AlertDefinition> LimiterAlert = new(() =>
        AlertQueryCensusSource.Shipped().Single(a => string.Equals(a.Id, AlertId, StringComparison.Ordinal)));

    /// <summary>Runs the SHIPPED query of agent_job_history_limiter_long on its own reader connection, as the evaluator's
    /// scalar read does. Null when the query returns no value (no limiter request: noData clears).</summary>
    private async Task<double?> AlertValueAsync(string target, string name)
    {
        using var reader = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "alert", mars: false));
        await reader.OpenAsync();
        using var cmd = new SqlCommand(LimiterAlert.Value.Query!, reader);
        var value = await cmd.ExecuteScalarAsync();
        double? reading = value == null || value == DBNull.Value ? null : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        _out.WriteLine($"[{target}] alert {AlertId} {name}: value={(reading.HasValue ? reading.Value.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "NULL")}");
        return reading;
    }

    [LiveFact(TargetVar)]
    public async Task Live_a_limiter_run_in_flight_is_a_warning_item_and_the_panel_is_silent_before_and_after()
    {
        var target = LiveFactAttribute.RequireArmed(TargetVar).Trim();
        (target.EndsWith(@"\NEW2022", StringComparison.OrdinalIgnoreCase) || target.EndsWith(@"\OLD2017", StringComparison.OrdinalIgnoreCase))
            .Should().BeTrue("this harness SEEDS a held table lock and may only ever run against NEW2022 or OLD2017; refusing {0}", target);

        (int MaxRows, int MaxRowsPerJob) before;
        long rows;
        using (var check = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "check", mars: false)))
        {
            await check.OpenAsync();
            before = await AgentPropertiesAsync(check);
            rows = await ScalarAsync(check,
                "SELECT SUM(row_count) FROM msdb.sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'msdb.dbo.sysjobhistory') AND index_id IN (0, 1);");
        }
        _out.WriteLine($"[{target}] before: jobhistory_max_rows={before.MaxRows} jobhistory_max_rows_per_job={before.MaxRowsPerJob} rows={rows}");
        rows.Should().BeGreaterThanOrEqualTo(0, "the row count of msdb.dbo.sysjobhistory must be readable before anything is seeded");
        before.MaxRows.Should().NotBe(-1, "with the limiter off the procedure returns before it takes a lock, so nothing would fire; refusing");
        ((long)before.MaxRows).Should().BeGreaterThanOrEqualTo(rows + SafetyMarginRows,
            "the cap must be at least {0} rows above the table, so a released limiter run deletes nothing; refusing", SafetyMarginRows);

        // 1. Silent as found: the section answered, and nothing is reported.
        var (_, asFound) = await SampleAsync(target, "as found");
        asFound.Items.Should().NotContain(i => i.Signal == PainSignal.JobHistoryLimiter);
        asFound.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
        (await AlertValueAsync(target, "as found")).Should().BeNull("no limiter request is running before the seed, so the alert has no value");

        var a = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "holder", mars: false));
        var b = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "limiter", mars: false));
        Task<int>? limiterRun = null;
        var held = new Stopwatch();
        try
        {
            await a.OpenAsync();
            await b.OpenAsync();
            int aSpid, bSpid;
            using (var q = new SqlCommand("SELECT @@SPID", a)) aSpid = Convert.ToInt32(await q.ExecuteScalarAsync());
            using (var q = new SqlCommand("SELECT @@SPID", b)) bSpid = Convert.ToInt32(await q.ExecuteScalarAsync());

            using (var seed = new SqlCommand(
                "BEGIN TRAN; DECLARE @x int; SELECT TOP (1) @x = instance_id FROM msdb.dbo.sysjobhistory WITH (TABLOCKX, HOLDLOCK);", a))
            {
                await seed.ExecuteNonQueryAsync();
            }
            held.Start();

            var run = new SqlCommand("DECLARE @g uniqueidentifier = NEWID(); EXEC msdb.dbo.sp_jobhistory_row_limiter @g;", b) { CommandTimeout = 90 };
            limiterRun = run.ExecuteNonQueryAsync();

            // Before waiting, prove the seed: B's request waits behind A.
            long blocker = -1;
            using (var probe = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "probe", mars: false)))
            {
                await probe.OpenAsync();
                for (var i = 0; i < 20 && blocker != aSpid; i++)
                {
                    await Task.Delay(250);
                    blocker = await ScalarAsync(probe, "SELECT blocking_session_id FROM sys.dm_exec_requests WHERE session_id = " + bSpid + ";");
                }
            }
            _out.WriteLine($"[{target}] seeded: holder spid {aSpid} (TABLOCKX, open transaction), limiter spid {bSpid}, blocking_session_id {blocker}");
            blocker.Should().Be(aSpid, "the limiter run must wait behind the holder before the test waits on it");

            await Task.Delay(TimeSpan.FromSeconds(HoldSeconds));

            // 2. In flight: one Warning item that names session B, 30 s or more, and the msdb log percent.
            var (snapshot, inFlight) = await SampleAsync(target, "in flight");
            held.Elapsed.TotalSeconds.Should().BeLessThan(MaxHoldSeconds, "the table lock is held for {0} s at most", MaxHoldSeconds);
            var limiterRequest = snapshot.Limiter!.Requests.Should().ContainSingle(x => x.Spid == bSpid).Subject;
            limiterRequest.BlockerSpid.Should().Be(aSpid);
            limiterRequest.ElapsedMs.Should().BeGreaterThanOrEqualTo(30_000);
            var item = inFlight.Items.Should().ContainSingle(i => i.Signal == PainSignal.JobHistoryLimiter).Subject;
            item.Severity.Should().Be(PainSeverity.Warning);
            item.Title.Should().Be("SQL Agent job history limiter is running");
            item.Value.Should().StartWith($"session {bSpid}, ");
            item.Where.Should().Be("msdb.dbo.sp_jobhistory_row_limiter");
            item.Detail.Should().StartWith($"Session {bSpid} has run for ");
            item.Detail.Should().Contain($" behind session {aSpid}.");
            item.Detail.Should().MatchRegex(@"msdb log \d+% used\.");
            item.Detail.Should().Contain("Do not KILL it blind: its deletes are one open transaction.");

            // 2b. The background alert, under the same hold: its shipped query reads B's wait, over 30 s and under 300 s,
            // and the evaluator's own comparison fires Warning (not Critical) on it.
            var alertValue = await AlertValueAsync(target, "in flight");
            held.Elapsed.TotalSeconds.Should().BeLessThan(MaxHoldSeconds, "the table lock is held for {0} s at most", MaxHoldSeconds);
            alertValue.Should().NotBeNull("the limiter request is running, so the alert must give a reading");
            alertValue!.Value.Should().BeGreaterThan(PainNowAnalyzer.LimiterWarningSeconds);
            alertValue.Value.Should().BeLessThan(PainNowAnalyzer.LimiterCriticalSeconds);
            AlertEvaluationService.IsThresholdBreached(alertValue.Value, LimiterAlert.Value.Thresholds.Warning, LimiterAlert.Value.Operator)
                .Should().BeTrue("the alert fires at a value over its warning threshold ({0} s)", LimiterAlert.Value.Thresholds.Warning);
            AlertEvaluationService.IsThresholdBreached(alertValue.Value, LimiterAlert.Value.Thresholds.Critical, LimiterAlert.Value.Operator)
                .Should().BeFalse("the reading is under the critical threshold ({0} s)", LimiterAlert.Value.Thresholds.Critical);
        }
        finally
        {
            try
            {
                if (a.State == System.Data.ConnectionState.Open)
                {
                    using var rb = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK;", a);
                    await rb.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex) { _out.WriteLine("teardown rollback: " + ex.Message); }
            _out.WriteLine($"teardown: the table lock was held for {held.Elapsed.TotalSeconds:0.0} s");
            if (limiterRun != null)
            {
                try { await limiterRun; _out.WriteLine("teardown: the limiter run returned"); }
                catch (Exception ex) { _out.WriteLine("teardown: the limiter run ended with " + ex.Message); }
            }
            a.Dispose();
            b.Dispose();
        }

        // 3. Silent again, the settings as they were, and no seed session left.
        await Task.Delay(1500);
        var (_, after) = await SampleAsync(target, "after");
        after.Items.Should().NotContain(i => i.Signal == PainSignal.JobHistoryLimiter);
        after.Checked.Should().Contain(PainSignal.JobHistoryLimiter);
        (await AlertValueAsync(target, "after")).Should().BeNull("the limiter run has ended, so the alert has no value and its state clears (noData: clears)");

        using var final = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, "jhl-teardown-check", mars: false));
        await final.OpenAsync();
        var afterProps = await AgentPropertiesAsync(final);
        var afterRows = await ScalarAsync(final,
            "SELECT SUM(row_count) FROM msdb.sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'msdb.dbo.sysjobhistory') AND index_id IN (0, 1);");
        var sessions = await ScalarAsync(final, "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name LIKE N'" + AppPrefix + "%';");
        _out.WriteLine($"[{target}] after: jobhistory_max_rows={afterProps.MaxRows} jobhistory_max_rows_per_job={afterProps.MaxRowsPerJob} rows={afterRows}; sessions named {AppPrefix}* = {sessions}");
        afterProps.Should().Be(before, "the test changes no SQL Agent property");
        sessions.Should().Be(0);
    }
}
