/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A2, group d4: one row per site class of this group whose behaviour a
/// test can reach with no server. Each census named below enumerates the whole set; these rows prove one site each.
/// </summary>
public class DataRootSiteShapeTests
{
    /// <summary>K2 (small gate K1-G07, ruling R3): a date in a file name a machine reads is written with the
    /// invariant culture. Under th-TH the UI calendar is Buddhist, so the bare format wrote the year 2569.
    /// Census: MachineReadDateFormatCensusTests.</summary>
    [Fact]
    public void The_audit_diagnostic_file_name_keeps_the_gregorian_date_under_a_thai_ui_culture()
    {
        var logPath = typeof(AuditDiagnosticSink).GetMethod("LogPath", BindingFlags.Static | BindingFlags.NonPublic);
        logPath.Should().NotBeNull("AuditDiagnosticSink.LogPath is the member this row reads");

        static string Expected(DateTime day) => "audit-diag-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl";

        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var before = DateTime.Now;
            var name = Path.GetFileName((string)logPath!.Invoke(null, null)!);
            var after = DateTime.Now;

            // Two candidates only because the clock may pass midnight between the two readings.
            new[] { Expected(before), Expected(after) }.Should().Contain(name);
        }
        finally
        {
            CultureInfo.CurrentCulture = prior;
        }
    }

    /// <summary>K4 (W3-04): the old Sessions page reads sys.dm_exec_requests once for the request side and once
    /// for the blocked counts, and joins both. TRIPWIRE (characters of the built text): the structural check is
    /// CorrelatedExecRequestsEliminationTests, and the row values are the gate's live comparison.</summary>
    [Fact]
    public void The_live_sessions_query_numbers_the_requests_once_instead_of_reading_them_per_session()
    {
        var svc = new SessionDataService(new SqlServerConnectionFactory((string?)null));
        var build = typeof(SessionDataService).GetMethod("BuildLiveSessionsQuery", BindingFlags.Instance | BindingFlags.NonPublic);
        build.Should().NotBeNull("SessionDataService.BuildLiveSessionsQuery is the member this row reads");

        var sql = (string)build!.Invoke(svc, new object[] { 500, false, false, false, "" })!;

        sql.Should().NotContain("WHERE rq.session_id = s.session_id", "that is the per-session read of the requests");
        sql.Should().Contain("ROW_NUMBER() OVER (PARTITION BY rq.session_id");
        sql.Should().Contain("r ON r.session_id = s.session_id AND r.rn = 1");
        Regex.Matches(sql, @"\bsys\.dm_exec_requests\b").Count.Should().Be(2, "one read for the request row, one for the blocked counts");
    }

    /// <summary>K3 (S3-05): the health batch's CPU section keeps only ring records that carry a CPU sample, so its
    /// TOP 1 cannot pick a record with none. The section is sent through sp_executesql, so its quotes are doubled.
    /// Census: CpuRingReaderCensusTests.</summary>
    [Fact]
    public void The_health_batch_cpu_section_filters_the_ring_to_SystemHealth_records()
    {
        HealthCheckService.BatchSections.Should().Contain(
            "WHERE ring_buffer_type = N''RING_BUFFER_SCHEDULER_MONITOR'' AND record LIKE N''%<SystemHealth>%'' ORDER BY [timestamp] DESC;");
    }
}
