/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-spec-dev-assessment-and-remsafe (member E), 2026-11-11: THE live acceptance ──
//
// WHAT THIS PROVES. A user database that is OFFLINE comes out of a real SqlAssessmentService.RunServerAssessmentAsync
// run against a real instance as exactly ONE not-run row (CheckId DatabaseAssessment) that names it and carries
// SqlAssessmentService.DatabaseOfflineReason, never a silent gap. Before this lane the enumeration kept only databases
// whose [Flags] status equalled Normal, so the offline database was dropped and the report read as if it had been
// assessed clean. The unit cover of the ladder and the partition is SqlAssessmentDatabasePartitionTests.
//
// WHAT IT DOES NOT PROVE. The no-access branch on a real read-only login (another queue item), or a database hidden
// by DENY VIEW ANY DATABASE (not in the collection at all, a known limit). Skipped rows appear only on the
// engine-success path, like every other database not-run row.
//
// WRITES. It creates _SQLT_TEST_assess_offline, sets it OFFLINE, and in finally sets it ONLINE and drops it. So it
// refuses any instance whose name does not end NEW2022 or OLD2017 (the two instances that accept writes).
//
// INVOCATION. Inert unless armed (same arming as AssessmentProbeErrorLiveTests): ASSESSMENT_PROBE_LIVE_INSTANCE =
// one instance reachable with WINDOWS authentication by a sysadmin, e.g.
//     ASSESSMENT_PROBE_LIVE_INSTANCE=lpc:MSI\NEW2022

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class AssessmentSkippedDatabaseLiveTests
{
    internal const string InstanceVar = "ASSESSMENT_PROBE_LIVE_INSTANCE";
    private const string OfflineDb = "_SQLT_TEST_assess_offline";

    private readonly ITestOutputHelper _out;
    public AssessmentSkippedDatabaseLiveTests(ITestOutputHelper output) => _out = output;

    private static string ConnString(string instance) =>
        $"Server={instance};Database=master;Integrated Security=true;Pooling=false;TrustServerCertificate=true;Encrypt=false;"
        + "Application Name=lane-bundle-spec-dev-assessment-and-remsafe";

    private static async Task ExecAsync(string instance, string sql)
    {
        using var conn = new SqlConnection(ConnString(instance));
        await conn.OpenAsync();
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private const string DropIfPresent =
        "IF DB_ID(N'" + OfflineDb + "') IS NOT NULL BEGIN "
        + "ALTER DATABASE [" + OfflineDb + "] SET ONLINE; "
        + "DROP DATABASE [" + OfflineDb + "]; END";

    [LiveFact(InstanceVar)]
    public async Task An_offline_database_gets_one_not_run_row()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var trimmed = instance.TrimEnd();
        Assert.True(
            trimmed.EndsWith("NEW2022", StringComparison.OrdinalIgnoreCase) || trimmed.EndsWith("OLD2017", StringComparison.OrdinalIgnoreCase),
            $"{InstanceVar}={instance}: this test creates and drops a database, so it runs only on an instance ending NEW2022 or OLD2017.");

        await ExecAsync(instance, DropIfPresent);
        try
        {
            await ExecAsync(instance, "CREATE DATABASE [" + OfflineDb + "];");
            await ExecAsync(instance, "ALTER DATABASE [" + OfflineDb + "] SET OFFLINE WITH ROLLBACK IMMEDIATE;");

            var svc = new SqlAssessmentService(
                NullLogger<SqlAssessmentService>.Instance,
                connectionManager: null!,
                bundle: new FakeBundleAccessor().SetLocked());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var summary = await svc.RunServerAssessmentAsync(ConnString(instance), instance, autoSaveCsv: false);

            var dbRows = summary.Results.Where(r => r.CheckId == "DatabaseAssessment").ToList();
            _out.WriteLine($"instance={instance} secs={sw.Elapsed.TotalSeconds:F0} rows={summary.Results.Count} "
                           + $"notRun={summary.NotRunChecks} databaseNotRunRows={dbRows.Count} summaryNotRunReason={summary.NotRunReason}");
            foreach (var r in dbRows)
                _out.WriteLine($"  DB-NOT-RUN target={r.TargetName} status={r.Status} msg={r.Message}");

            var mine = dbRows.Where(r => (r.TargetName ?? "").EndsWith($"/Database[@Name='{OfflineDb}']", StringComparison.Ordinal)).ToList();
            mine.Should().ContainSingle($"the offline database {OfflineDb} carries exactly one not-run row");
            mine[0].Message.Should().Be($"Microsoft SQL Assessment did not run for database {OfflineDb}: {SqlAssessmentService.DatabaseOfflineReason}");
            mine[0].Status.Should().Be(ComplianceScoreService.UnassessedStatus);
        }
        finally
        {
            try { await ExecAsync(instance, DropIfPresent); _out.WriteLine($"cleanup: {OfflineDb} set ONLINE and dropped"); }
            catch (Exception ex) { _out.WriteLine($"cleanup FAILED for {OfflineDb}: {ex.Message}"); }
        }
    }
}
