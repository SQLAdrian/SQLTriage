/* In the name of God, the Merciful, the Compassionate */

// ── JobDurationUnusualLiveTests (lane bundle-sp-triage-and-alerts, 2026-11-25; member
//    job-duration-alert-reads-run-duration-as-seconds, brief section 1 rows J1, J2, J4, J7 with rulings C1-07, C1-20, C2-04) ──
//
// INVOCATION. Armed by SQLTRIAGE_JOB_DURATION_LIVE, the instance name (on this box .\NEW2022, under a sql-instance.sh claim
// the main loop holds):
//   SQLTRIAGE_JOB_DURATION_LIVE='.\NEW2022'
// Unarmed, LiveFactAttribute reports every test here as SKIPPED.
//
// WHAT IT PROVES, by EXECUTION. The SHIPPED job_duration_unusual query, read from Config/alert-definitions.json
// (AlertQueryCensusSource.Shipped), gives the expected value for four history shapes. Every occurrence of
// msdb.dbo.sysjobhistory, msdb.dbo.sysjobactivity and msdb.dbo.sysjobs is replaced (ordinal) by the session temp tables
// #jh, #ja and #j, and the replaced counts are asserted (1, 2 and 1: sysjobactivity is read by the main FROM and by the
// MAX(session_id) subquery). The counts are the same on the base and on the tip, so this test is red on the base ONLY by
// its value assertion. The baseline is the TOP 10 newest successful outcome rows, and it INCLUDES the run being judged
// (C1-07; this lane does not change that).
//
// WRITES. Only #temp tables in its own session; no msdb write, no server setting. One connection, closed at the end.
//
// Values on the base body (raw HHMMSS averaged, step rows mixed in), for the record: J1 64, J2 9.09, J4 50, J7 46
// (J7 replaced by small-build gate row 5: a 100-hour job, so a decode capped at two hour digits is told apart).

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class JobDurationUnusualLiveTests
{
    private const string ArmingVariable = "SQLTRIAGE_JOB_DURATION_LIVE";
    private const string JobId = "6F9619FF-8B86-D011-B42D-00C04FC964FF";
    private readonly ITestOutputHelper _out;

    public JobDurationUnusualLiveTests(ITestOutputHelper output) => _out = output;

    /// <summary>One history row: its order (instance_id), step (0 = the job's outcome row), status and HHMMSS duration.</summary>
    private readonly record struct Row(int InstanceId, int StepId, int RunStatus, int RunDuration);

    [LiveFact(ArmingVariable)]
    public Task J1_a_steady_one_hour_job_is_not_unusual()
    {
        // Ten successful 1-hour outcome rows (10000 = 01:00:00); the judged run took 3600 s. Base: avg 10000, 64%.
        var rows = Enumerable.Range(1, 10).Select(i => new Row(i, 0, 1, 10000)).ToArray();
        return AssertValueAsync(rows, judgedSeconds: 3600, expected: 0.0);
    }

    [LiveFact(ArmingVariable)]
    public Task J2_a_ten_minute_job_that_took_twenty_minutes_is_a_warning()
    {
        // Nine 10-minute successes (1000 = 00:10:00), then the judged 20-minute success (2000 = 00:20:00, 1,200 s).
        // Expected: avg (9 * 600 + 1200) / 10 = 660 s; |1200 - 660| / 660 = 81.8% (Warning: > 50, not > 100).
        // Base: avg (9 * 1000 + 2000) / 10 = 1100 against 1,200 s = 9.09%: missed.
        var rows = Enumerable.Range(1, 9).Select(i => new Row(i, 0, 1, 1000)).Append(new Row(10, 0, 1, 2000)).ToArray();
        return AssertValueAsync(rows, judgedSeconds: 1200, expected: (1200.0 - 660.0) * 100.0 / 660.0);
    }

    [LiveFact(ArmingVariable)]
    public Task J4_step_rows_are_not_averaged_with_the_outcome_row()
    {
        // One run of a 3-step job: steps 1..3 of 20 s each (HHMMSS 20), written first, then the outcome row (step 0) of
        // 1 minute (HHMMSS 100). The judged run took 60 s. Expected: only step 0 is averaged, 60 s, 0%.
        // Base: (100 + 20 + 20 + 20) / 4 = 40 against 60 s = 50%.
        var rows = new[] { new Row(1, 1, 1, 20), new Row(2, 2, 1, 20), new Row(3, 3, 1, 20), new Row(4, 0, 1, 100) };
        return AssertValueAsync(rows, judgedSeconds: 60, expected: 0.0);
    }

    [LiveFact(ArmingVariable)]
    public Task J7_a_100_hour_job_is_decoded_without_an_hour_cap()
    {
        // Small-build gate row 5 (GF5): a steady 100-hour job, two outcome rows HHMMSS 1000000 (100:00:00 = 360,000 s:
        // hours past 99 carry into the high digits), then the judged run of 200 hours (2000000 = 720,000 s).
        // Expected: avg (2 * 360000 + 720000) / 3 = 480,000 s; |720000 - 480000| / 480000 = 50% (not > 50: no alert).
        // A decode that keeps only two hour digits ((run_duration / 10000) % 100) reads both durations as 0 h, so its value is
        // not 50 and this row tells a capped decode apart (a 25-hour row did not). Base: avg (2 * 1000000 + 2000000) / 3 =
        // 1,333,333 against 720,000 = 46%.
        var rows = new[] { new Row(1, 0, 1, 1000000), new Row(2, 0, 1, 1000000), new Row(3, 0, 1, 2000000) };
        return AssertValueAsync(rows, judgedSeconds: 720000, expected: 50.0);
    }

    // ── the harness ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>The shipped query with the three msdb names replaced by the session temp tables; the counts asserted.</summary>
    internal static string RewrittenQuery()
    {
        var alert = AlertQueryCensusSource.Shipped().Single(a => string.Equals(a.Id, "job_duration_unusual", StringComparison.Ordinal));
        Assert.False(string.IsNullOrEmpty(alert.Query), "job_duration_unusual has no query");
        var sql = alert.Query!;
        sql = Replace(sql, "msdb.dbo.sysjobhistory", "#jh", expected: 1);
        sql = Replace(sql, "msdb.dbo.sysjobactivity", "#ja", expected: 2);
        sql = Replace(sql, "msdb.dbo.sysjobs", "#j", expected: 1);
        Assert.DoesNotContain("msdb.", sql, StringComparison.OrdinalIgnoreCase);
        return sql;
    }

    private static string Replace(string sql, string name, string temp, int expected)
    {
        var count = 0;
        for (var i = sql.IndexOf(name, StringComparison.Ordinal); i >= 0; i = sql.IndexOf(name, i + name.Length, StringComparison.Ordinal)) count++;
        Assert.True(count == expected, $"the job_duration_unusual query names {name} {count} times, not {expected}; the rewrite would not be the shipped query");
        return sql.Replace(name, temp, StringComparison.Ordinal);
    }

    private async Task AssertValueAsync(Row[] rows, int judgedSeconds, double expected)
    {
        var server = LiveFactAttribute.RequireArmed(ArmingVariable);
        var query = RewrittenQuery();

        var seed = new StringBuilder();
        seed.AppendLine("CREATE TABLE #j (job_id uniqueidentifier NOT NULL, name sysname NOT NULL);");
        seed.AppendLine("CREATE TABLE #ja (job_id uniqueidentifier NOT NULL, session_id int NOT NULL, start_execution_date datetime NULL, stop_execution_date datetime NULL);");
        seed.AppendLine("CREATE TABLE #jh (instance_id int NOT NULL, job_id uniqueidentifier NOT NULL, step_id int NOT NULL, run_status int NOT NULL, run_duration int NOT NULL);");
        seed.AppendLine($"INSERT #j (job_id, name) VALUES ('{JobId}', N'job_duration_unusual live fixture');");
        // The judged run: the job's only (so its MAX) session, started and stopped judgedSeconds apart.
        seed.AppendLine($"INSERT #ja (job_id, session_id, start_execution_date, stop_execution_date) VALUES ('{JobId}', 1, '2026-01-01T00:00:00', DATEADD(SECOND, {judgedSeconds.ToString(CultureInfo.InvariantCulture)}, CONVERT(datetime, '2026-01-01T00:00:00', 126)));");
        foreach (var r in rows)
            seed.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"INSERT #jh (instance_id, job_id, step_id, run_status, run_duration) VALUES ({r.InstanceId}, '{JobId}', {r.StepId}, {r.RunStatus}, {r.RunDuration});"));

        var cs = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = "tempdb",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = 60,
            ApplicationName = "SQLTriage.Tests JobDurationUnusualLiveTests",
        }.ConnectionString;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await using (var cmd = new SqlCommand(seed.ToString(), conn) { CommandTimeout = 60 })
            await cmd.ExecuteNonQueryAsync();
        object? scalar;
        await using (var cmd = new SqlCommand(query, conn) { CommandTimeout = 60 })
            scalar = await cmd.ExecuteScalarAsync();

        Assert.True(scalar is not null && scalar is not DBNull, "the job_duration_unusual query returned no value");
        var value = Convert.ToDouble(scalar, CultureInfo.InvariantCulture);
        _out.WriteLine($"server={server} judged={judgedSeconds}s rows={rows.Length} value={value.ToString("R", CultureInfo.InvariantCulture)} expected={expected.ToString("R", CultureInfo.InvariantCulture)}");
        Assert.True(Math.Abs(value - expected) < 0.001,
            $"job_duration_unusual gave {value.ToString("R", CultureInfo.InvariantCulture)}, expected {expected.ToString("R", CultureInfo.InvariantCulture)}");
    }
}
