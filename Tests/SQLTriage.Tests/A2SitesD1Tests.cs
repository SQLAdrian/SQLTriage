/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The SITE tests of lane antigravity-waves-1-7-land, stage A2, wave 1, group d1 (Data/Services A to F). Each fact is
/// red on the stage base 07d94356 and green once the group's site fixes are in. The censuses stay the guarantee for
/// the whole tree (CancelledReadLoggedAsFailureCensusTests, VolumeStatsPerFolderCensusTests,
/// JobHistoryLimiterAlertParityTests, DeadlockReadCapCensusTests, TransientHandleReplaceMoveCensusTests); these facts
/// hold the SAME rules to this group's files only, so the group can be judged before the other groups merge.
///
/// <para>Members whose signature this stage changes are reached by reflection, so this file compiles on the base.</para>
///
/// <para>The facts named "source text" read characters of one product file: each is a TRIPWIRE, not a guarantee, and
/// exists only because the statement it checks is a local constant no test can reach. The census of its class is the
/// structural check.</para>
/// </summary>
public sealed class A2SitesD1Tests
{
    private static string Root => RawPassedScan.RepoRoot().FullName;

    private static string Source(string relative) => File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static ProductTree Tree(string relative) => ProductSyntaxTrees.Specimen(Source(relative), relative);

    /// <summary>Every file of this group that held a K5 or K6 red line at the base.</summary>
    private static readonly string[] CatchFiles =
    {
        "Data/Services/AcceptedFindingsService.cs",
        "Data/Services/AccessSurface/AccessSurfaceCollector.cs",
        "Data/Services/AccessSurface/AccessSurfaceService.cs",
        "Data/Services/AccessSurface/PrincipalTraceService.cs",
        "Data/Services/AccessSurface/SodMatrixService.cs",
        "Data/Services/AgentMailChainProbe.cs",
        "Data/Services/AlertEvaluationService.cs",
        "Data/Services/AuditOutputScanner.cs",
        "Data/Services/AzureBlobExportService.cs",
        "Data/Services/BlockingForensicsService.cs",
        "Data/Services/Capacity/ConsolidationCollector.cs",
        "Data/Services/Capacity/ConsolidationHistoryStore.cs",
        "Data/Services/ChangePlan/ChangePlanProbes.cs",
        "Data/Services/ChangeVerification/ChangeVerificationReaders.cs",
        "Data/Services/ChangeVerification/ChangeVerificationRunner.cs",
        "Data/Services/ChangedObjectsService.cs",
        "Data/Services/ChannelErrorText.cs",
        "Data/Services/CodeHotspotsCacheService.cs",
        "Data/Services/ConfigBaselineService.cs",
        "Data/Services/ConnectionHealthService.cs",
        "Data/Services/DiagnosticProcedureCleanup.cs",
        "Data/Services/DiagnosticProcedureInstallCheck.cs",
        "Data/Services/Discovery/ServerReachabilityCheck.cs",
        "Data/Services/Discovery/SqlTopologyProbe.cs",
    };

    /// <summary>
    /// The two catches this group did NOT guard, with the reason (each needs an Exempt row in the K5 census, which the
    /// registry builder owns): their only token is the method's own drop budget (a CancellationTokenSource made from
    /// DropBudget inside DisposeAsync), so when it fires the clean-up TIMED OUT, which is a failure to report.
    /// </summary>
    private static readonly HashSet<string> OwnBudgetTimeouts = new(StringComparer.Ordinal)
    {
        "DiagnosticProcedureCleanup.DisposeAsync",
        "DiagnosticProcedureCleanup.DropOneAsync",
    };

    // ── K5 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K5_no_failure_catch_in_this_groups_files_can_report_a_cancelled_read_as_a_failure()
    {
        var reds = CatchFiles
            .SelectMany(f => CatchCensus.CancelFindings(Tree(f)))
            .Where(f => f.Red && !OwnBudgetTimeouts.Contains(f.Member))
            .Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}")
            .ToList();

        Assert.True(reds.Count == 0,
            "K5: each catch below can report a cancelled read as a failure (no CancellationClassifier.IsCancelled guard before it, "
            + "or a guard the census refuses):\n" + string.Join("\n", reds));
    }

    [Fact]
    public void K5_the_two_unguarded_catches_left_are_the_clean_ups_own_budget_timeouts_and_nothing_else()
    {
        var left = CatchFiles
            .SelectMany(f => CatchCensus.CancelFindings(Tree(f)))
            .Where(f => f.Red)
            .Select(f => f.Member)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(OwnBudgetTimeouts.OrderBy(m => m, StringComparer.Ordinal), left);
    }

    // ── K6, stage A ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K6_no_empty_catch_in_this_groups_files_is_without_a_reason()
    {
        var empties = CatchFiles
            .SelectMany(f => CatchCensus.SilenceFindings(Tree(f)))
            .Where(c => c.Class == CatchCensus.EmptyNoReason)
            .Select(c => $"{c.Where} [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(empties.Count == 0, "K6: an empty catch with no reason comment:\n" + string.Join("\n", empties));
    }

    [Fact]
    public void K6_the_alert_engines_Dispose_tests_the_bool_its_timed_Wait_returns()
    {
        var waits = CatchCensus.DiscardedWaits(Tree("Data/Services/AlertEvaluationService.cs"))
            .Select(w => $"{w.Where}: {w.FirstStatement}")
            .ToList();

        Assert.True(waits.Count == 0, "K6: a timed Wait whose answer is thrown away:\n" + string.Join("\n", waits));
    }

    // ── K9: once per folder, from an ONLINE representative, with the shared folder key ────────────────────

    [Theory]
    [InlineData("log_space_full", "WHERE f.ft = 1")]
    [InlineData("database_space_full", "WHERE f.ft = 0")]
    public void K9_the_space_resolvers_read_the_volume_once_per_folder_in_Form_F(string alertId, string filter)
    {
        var sql = AlertSubjectResolver.WorstDatabaseSpecs[alertId].Sql;

        Assert.Contains("WITH " + VolumeStatsSql.CursorFolderVolumesCte, sql, StringComparison.Ordinal);
        Assert.Contains("pn NVARCHAR(260)", sql, StringComparison.Ordinal);
        // Gate A3 finding F1 (ruling A3-2-R1b): the shared final join, a LEFT HASH JOIN. Read by reflection (SharedVolumeSql), so
        // this file compiles on a base that has no such constant and is red there by assertion.
        Assert.Contains(SharedVolumeSql.CursorFolderVolumesJoin, sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LEFT JOIN", sql, StringComparison.Ordinal);
        Assert.Contains(filter, sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OUTER APPLY sys.dm_os_volume_stats", sql, StringComparison.Ordinal);
        Assert.Equal(1, Count(sql, "sys.dm_os_volume_stats"));
    }

    // K9, the disk headroom reader (DiskHeadroomReader is removed from the community build): its fact is
    // Gated/A2SitesD1GatedTests.cs (ProfileGatedTestSyncTests).

    /// <summary>TRIPWIRE (source text): the statement is a local constant of GetInventoryAsync.</summary>
    [Fact]
    public void K9_source_text_the_disk_io_inventory_composes_the_shared_folder_representatives()
    {
        var source = Source("Data/Services/DiskIoService.cs");

        Assert.Contains(";WITH \" + VolumeStatsSql.FolderRepresentativesCte + @\"", source, StringComparison.Ordinal);
        // Gate A3 finding F2 (ruling A3-2-R2): the HASH hint forces one build of vols, as in the twin DiskHeadroomReader.Sql.
        Assert.Contains("LEFT HASH JOIN vols AS vol ON vol.dir_key = d.dir_key", source, StringComparison.Ordinal);
        Assert.DoesNotContain("LEFT JOIN vols AS vol", source, StringComparison.Ordinal);
        Assert.Contains("WHERE mf.type IN (0, 1) AND d.is_online = 1", source, StringComparison.Ordinal);
        Assert.DoesNotContain("REVERSE(mf.physical_name)", source, StringComparison.Ordinal);
    }

    // ── K4: the limiter resolver ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void K4_the_limiter_resolver_joins_one_grouped_read_of_the_waiters_counts_the_limiters_and_asks_for_visibility_first()
    {
        var sql = AlertSubjectResolver.JobHistoryLimiterSql;

        Assert.DoesNotContain("OUTER APPLY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("w2.blocking_session_id = r.session_id", sql, StringComparison.Ordinal);   // the correlated form
        Assert.Contains("GROUP BY w2.blocking_session_id", sql, StringComparison.Ordinal);
        Assert.Contains(") w ON w.blocking_session_id = r.session_id", sql, StringComparison.Ordinal);
        Assert.Contains("COUNT(*) OVER () AS limiter_count", sql, StringComparison.Ordinal);

        var visible = sql.IndexOf("HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE')", StringComparison.Ordinal);
        var read = sql.IndexOf("SELECT TOP (1)", StringComparison.Ordinal);
        Assert.True(visible >= 0 && read > visible, "the visibility question must be the FIRST result set, before the limiter read");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    public void K4_two_or_more_limiters_say_how_many_and_one_limiter_says_nothing_more(int limiters, bool saysCount)
    {
        var ctor = typeof(AlertSubjectResolver.JobHistoryLimiterRow).GetConstructors().Single();
        Assert.True(ctor.GetParameters().Length == 7,
            "K4 contract: JobHistoryLimiterRow carries LimiterCount as its 7th value; it has " + ctor.GetParameters().Length);
        var row = (AlertSubjectResolver.JobHistoryLimiterRow)ctor.Invoke(new object?[] { 74, 125.4, 0, 0.0, "msdb", null, limiters });

        var sentence = AlertSubjectResolver.JobHistoryLimiterSentence(row);

        Assert.NotNull(sentence);
        Assert.Contains("SPID 74", sentence!, StringComparison.Ordinal);
        if (saysCount)
            Assert.Contains($"(1 of {limiters}, the longest running)", sentence!, StringComparison.Ordinal);
        else
            Assert.DoesNotContain(" of ", sentence!, StringComparison.Ordinal);
    }

    [Fact]
    public void K4_a_login_that_cannot_see_other_sessions_is_could_not_read_never_none()
    {
        var rule = typeof(AlertSubjectResolver).GetMethod("JobHistoryLimiterReadable", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(rule != null, "K4 contract: AlertSubjectResolver.JobHistoryLimiterReadable(bool hasViewServerState)");

        Assert.False((bool)rule!.Invoke(null, new object[] { false })!);
        Assert.True((bool)rule.Invoke(null, new object[] { true })!);
    }

    // ── K7a: the store methods the pages will read in wave 2 ─────────────────────────────────────────────

    [Theory]
    [InlineData(typeof(AcceptedFindingsService), "Accept", true)]
    [InlineData(typeof(AcceptedFindingsService), "Revoke", true)]
    [InlineData(typeof(ChangeItemService), "HandToVendor", true)]
    [InlineData(typeof(AzureBlobExportService), "SaveToConfig", false)]
    [InlineData(typeof(AzureBlobExportService), "UseSqldbaDefault", false)]
    public void K7a_the_store_method_returns_its_StoreWriteOutcome(Type type, string method, bool isAsync)
    {
        var found = type.GetMethods(BindingFlags.Instance | BindingFlags.Public).Single(m => m.Name == method);
        var expected = isAsync ? typeof(Task<StoreWriteOutcome>) : typeof(StoreWriteOutcome);

        Assert.True(found.ReturnType == expected, $"K7a: {type.Name}.{method} returns {found.ReturnType.Name}, not {expected.Name}");
    }

    [Fact]
    public async Task K7a_accept_and_revoke_say_Saved_and_a_revoke_of_nothing_says_NothingToWrite()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sqltriage-a2d1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var svc = new AcceptedFindingsService(NullLogger<AcceptedFindingsService>.Instance, audit: null,
                dbPath: Path.Combine(dir, "check-baselines.db"));

            Assert.Equal("NothingToWrite", await Outcome(svc, "Revoke", "SRV1", "CHK-1", null, null));
            Assert.Equal("Saved", await Outcome(svc, "Accept", "SRV1", "CHK-1", "approved for the test", "tester", null, null, null));
            Assert.True(svc.IsAccepted("SRV1", "CHK-1"));
            Assert.Equal("Saved", await Outcome(svc, "Revoke", "SRV1", "CHK-1", null, null));
            Assert.False(svc.IsAccepted("SRV1", "CHK-1"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* a handle the pool still holds: the temp folder is left for the OS to clear */ }
            catch (UnauthorizedAccessException) { /* as above */ }
        }
    }

    /// <summary>Calls a store method by name and returns the name of the outcome its task carries ("" when the task
    /// carries none, which is the base's <c>Task</c>).</summary>
    private static async Task<string> Outcome(object service, string method, params object?[] arguments)
    {
        var found = service.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public).Single(m => m.Name == method);
        var task = (Task)found.Invoke(service, arguments)!;
        await task;
        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        return result is StoreWriteOutcome outcome ? outcome.ToString() : "";
    }

    // ── K12, K3, K10, K2, K8 wording: one statement each ─────────────────────────────────────────────────

    /// <summary>TRIPWIRE (source text). The behaviour is EvalFailureStorePersistTests; the structure is
    /// TransientHandleReplaceMoveCensusTests (a retrying mover inside a caller's retry loop).</summary>
    [Fact]
    public void K12_source_text_the_eval_failure_store_replaces_with_the_one_attempt_mover_inside_its_own_retry_loop()
    {
        var source = Source("Data/Services/AlertEvaluationService.cs");

        Assert.Contains("AtomicFileMover.ReplaceOverTargetOnce(tmp, _evalFailureStorePath, null);", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AtomicFileMover.ReplaceOverTarget(tmp, _evalFailureStorePath, null);", source, StringComparison.Ordinal);
    }

    /// <summary>TRIPWIRE (source text): the statement is a local constant of ProbeServerAsync. Census: CpuRingReaderCensusTests.</summary>
    [Fact]
    public void K3_source_text_the_consolidation_probe_asks_the_server_for_SystemHealth_records_only()
    {
        Assert.Contains("WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%';",
            Source("Data/Services/ConsolidationAnalysisService.cs"), StringComparison.Ordinal);
    }

    /// <summary>TRIPWIRE (source text): SelectAsync is private and opens a live connection. Census: SessionSafetyCensusTests.</summary>
    [Fact]
    public void K10_source_text_every_change_plan_pre_check_carries_the_session_safety_prefix()
    {
        var source = Source("Data/Services/ChangePlan/ChangePlanProbes.cs");

        Assert.Contains("new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, conn)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("new SqlCommand(sql, conn)", source, StringComparison.Ordinal);
    }

    /// <summary>TRIPWIRE (source text) on the four machine-read date stamps. Census: MachineReadDateFormatCensusTests.</summary>
    [Theory]
    [InlineData("Data/Services/AccessSurface/PrincipalTracePdf.cs", "r.CollectedUtc.ToString(\"yyyy-MM-ddTHH:mmZ\", System.Globalization.CultureInfo.InvariantCulture)")]
    [InlineData("Data/Services/AccessSurface/SodMatrixPdf.cs", "prov.LoadedUtc.ToString(\"yyyy-MM-ddTHH:mmZ\", System.Globalization.CultureInfo.InvariantCulture)")]
    [InlineData("Data/Services/AccessSurface/SodBaseline.cs", "DateTime.UtcNow.ToString(\"yyyy-MM-ddTHH:mm:ssZ\", System.Globalization.CultureInfo.InvariantCulture)")]
    [InlineData("Data/Services/CacheMetricsService.cs", "DateTime.Now.ToString(\"yyyyMMdd_HHmmss\", System.Globalization.CultureInfo.InvariantCulture)")]
    public void K2_source_text_a_machine_read_date_stamp_is_formatted_with_the_invariant_culture(string file, string expected)
    {
        Assert.Contains(expected, Source(file), StringComparison.Ordinal);
    }

    [Fact]
    public void K8_the_limiter_advice_says_what_to_check_first_in_plain_words()
    {
        var advice = AlertSubjectCatalogue.JobHistoryLimiterAdvice;

        Assert.DoesNotContain("first before", advice, StringComparison.Ordinal);
        Assert.StartsWith("Check msdb log space and the blocked sessions first, then lower job history retention", advice, StringComparison.Ordinal);
        Assert.EndsWith("Do not KILL it blind.", advice, StringComparison.Ordinal);
    }

    internal static int Count(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
