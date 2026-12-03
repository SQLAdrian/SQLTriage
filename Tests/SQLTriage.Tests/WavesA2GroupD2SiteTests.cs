/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// Lane antigravity-waves-1-7-land, stage A2, wave 1, group d2 (Data/Services G to L). One class per site fix, so each
// proof row names one class. Every test builds only fixtures under its own temp folder and reaches no SQL server.
// Members this stage ADDED are reached by reflection, so the same file compiles on the stage base and the row fails
// there by assertion ("is not declared"), not by a build error.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// K5 (a cancelled read is not a failure), IndexAnalysisService.GuardedRankingAsync and GuardedMissingAsync. Shape row
/// "token NOT cancelled x SqlException 'Operation cancelled by user' (another caller cancelled) -> quiet": the read is
/// handed on as the cancel it is, and is not dressed as a degraded read with a Failure sentence and a Warning. Before,
/// the inline <c>when (ct.IsCancellationRequested)</c> filter could not see it. Mutant: K5-d2-ranking-guard.
/// </summary>
public sealed class D2CancelledIndexAnalysisReadTests
{
    private static SqlException Sql(int number, string message) =>
        SqlExceptionTestFactory.Create(number, errorClass: 11, state: 0, lineNumber: 0, server: "srv", message: message);

    private static IndexAnalysisService Svc()
        => new(utcNow: () => new DateTime(2026, 8, 14, 9, 0, 0, DateTimeKind.Utc));

    [Fact]
    public async System.Threading.Tasks.Task A_ranking_read_another_caller_cancelled_is_handed_on_as_the_cancel()
    {
        var cancelled = Sql(0, "Operation cancelled by user.");
        var thrown = await Assert.ThrowsAsync<SqlException>(() => Svc().GuardedRankingAsync(_ => throw cancelled, default));
        Assert.Same(cancelled, thrown);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_missing_index_read_another_caller_cancelled_is_handed_on_as_the_cancel()
    {
        var cancelled = Sql(0, "Operation cancelled by user.");
        var thrown = await Assert.ThrowsAsync<SqlException>(() => Svc().GuardedMissingAsync(_ => throw cancelled, default));
        Assert.Same(cancelled, thrown);
    }

    /// <summary>Control (green on both sides): a real failure with the token not cancelled is still a degraded read.</summary>
    [Fact]
    public async System.Threading.Tasks.Task A_real_failure_is_still_a_degraded_read_with_its_reason()
    {
        var outcome = await Svc().GuardedRankingAsync(_ => throw Sql(208, "Invalid object name 'x'."), default);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Failure));
    }
}

/// <summary>
/// K8 (S3-08), IndexAnalysisService.DescribeScanFailure. SqlClient's -2 is both a connect timeout and a command
/// timeout. Only a -2 raised after the connection opened is "passed its slice"; a -2 while connecting never started
/// a scan. Mutant: K8-d2-scan-timeout-needs-open-connection.
/// </summary>
public sealed class D2IndexAnalysisConnectTimeoutWordingTests
{
    private const string SliceSentence = "Scan stopped. It passed its 15-second slice, so the rest of this database was not read.";

    private static string Describe(Exception ex, bool connectionOpened)
    {
        var method = typeof(IndexAnalysisService).GetMethod("DescribeScanFailure",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(Exception), typeof(TimeSpan), typeof(bool) }, null);
        Assert.True(method != null, "IndexAnalysisService.DescribeScanFailure(Exception, TimeSpan, bool connectionOpened) is not declared");
        return (string)method!.Invoke(null, new object[] { ex, TimeSpan.FromSeconds(15), connectionOpened })!;
    }

    private static SqlException Timeout() =>
        SqlExceptionTestFactory.Create(-2, errorClass: 11, state: 0, lineNumber: 0, server: "srv", message: "Timeout expired.");

    [Fact]
    public void A_timeout_on_an_open_connection_is_the_slice()
        => Assert.Equal(SliceSentence, Describe(Timeout(), connectionOpened: true));

    [Fact]
    public void A_timeout_while_connecting_is_not_scanned_and_never_a_slice()
    {
        var text = Describe(Timeout(), connectionOpened: false);
        Assert.StartsWith("Not scanned. ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("passed its", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_two_argument_form_keeps_its_sentence_for_a_command_timeout()
        => Assert.Equal(SliceSentence, IndexAnalysisService.DescribeScanFailure(Timeout(), TimeSpan.FromSeconds(15)));
}

/// <summary>
/// K8 (W2-01), LiveSessionSampler.GapInfoOf(Exception, bool connectionOpened). A -2 on an OPEN connection is a
/// command timeout: its FixHints key is not carried on the gap sample (FixHints' number row for -2 is the connect
/// wording), so the Live Timeline banner shows the gap reason's own sentence, "the server did not answer in time".
/// A -2 with the connection not opened keeps its key. Mutant: K8-d2-gap-key-needs-open-connection.
/// </summary>
public sealed class D2LiveGapConnectionOpenedTests
{
    private static ITuple GapInfo(Exception ex, bool connectionOpened)
    {
        var method = typeof(LiveSessionSampler).GetMethod("GapInfoOf",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(Exception), typeof(bool) }, null);
        Assert.True(method != null, "LiveSessionSampler.GapInfoOf(Exception, bool connectionOpened) is not declared");
        return (ITuple)method!.Invoke(null, new object[] { ex, connectionOpened })!;
    }

    private static SqlException Sql(int number) =>
        SqlExceptionTestFactory.Create(number, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: "x");

    [Fact]
    public void A_command_timeout_on_an_open_connection_says_the_server_did_not_answer_in_time()
    {
        var info = GapInfo(Sql(-2), connectionOpened: true);
        Assert.Equal(4, info.Length);
        Assert.Equal(LiveGapReason.Timeout, (LiveGapReason)info[0]!);
        Assert.Null(info[1]);
        Assert.True((bool)info[3]!);

        var sample = LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, (LiveGapReason)info[0]!, (int?)info[1], (bool)info[2]!);
        Assert.Equal("Not read this tick: the server did not answer in time", SQLTriage.Pages.SessionsTimeline.FormatGapBanner(sample));
    }

    [Fact]
    public void A_connect_timeout_keeps_its_key()
    {
        var info = GapInfo(Sql(-2), connectionOpened: false);
        Assert.Equal(LiveGapReason.Timeout, (LiveGapReason)info[0]!);
        Assert.Equal(-2, (int?)info[1]);
        Assert.False((bool)info[3]!);
    }

    [Fact]
    public void Another_number_on_an_open_connection_keeps_its_key()
    {
        var info = GapInfo(Sql(18456), connectionOpened: true);
        Assert.Equal(18456, (int?)info[1]);
    }
}

/// <summary>
/// K2 (K1-G07), LicenceRequestFile.FileName: a file name is machine-read, so its stamp never follows the UI culture's
/// calendar (th-TH writes the Buddhist year). Mutant: K2-d2-licence-request-stamp.
/// </summary>
public sealed class D2MachineReadFileStampCultureTests
{
    [Fact]
    public void The_licence_request_file_name_is_the_same_under_a_culture_with_another_calendar()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            Assert.Equal("sqltriage-licence-request-HOST-01-20261027-080000.json",
                SQLTriage.Data.Services.Licensing.LicenceRequestFile.FileName("HOST-01", new DateTime(2026, 10, 27, 8, 0, 0, DateTimeKind.Utc)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}

/// <summary>
/// K7b (W7-01) and K2, HaDrPostureReportService, through the PUBLIC BuildReportAsync. A task-history store that could
/// not be read is "could not be read" in the client's HA/DR PDF, never "has not been configured or run". And the
/// report stamp is written with the invariant culture. Mutants: K7b-d2-hadr-could-not-read, K2-d2-hadr-stamp.
/// </summary>
public sealed class D2HaDrRestoreVerifyCouldNotReadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a2d2-hadr-" + Guid.NewGuid().ToString("N"));

    public D2HaDrRestoreVerifyCouldNotReadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { /* best effort */ }
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private HaDrPostureReportService Service(ScheduledTaskDefinitionService defs, ScheduledTaskHistoryService history)
    {
        var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
            Path.Combine(_dir, "server-connections.json"));
        var configuration = new ConfigurationBuilder().Build();
        var checks = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance,
            new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration),
            connections, configuration);
        return new HaDrPostureReportService(checks, defs, history,
            new ServerDocumentationService(NullLogger<ServerDocumentationService>.Instance, connections),
            new UserSettingsService(Path.Combine(_dir, "user-settings.json")),
            NullLogger<HaDrPostureReportService>.Instance);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_history_store_that_could_not_be_read_is_not_reported_as_not_configured()
    {
        const string server = @"A2D2-HADR-SRV\OLD2017";
        var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
            Path.Combine(_dir, "scheduled-tasks.json"));
        var task = new ScheduledTaskDefinition
        {
            Name = "a2d2-restore-verify",
            TaskType = TaskType.RestoreVerify,
            Targets = TaskTargets.One(server),
        };
        Assert.True(defs.AddTask(task).Saved);

        // A store written under another key: every read of it is refused (HistoryReadOtherStoresCouldNotReadTests).
        var dbPath = Path.Combine(_dir, "task-history-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(dbPath);
        using var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance, dbPath: dbPath);
        Assert.True(history.GetExecutionsByTask(task.Id, maxRecords: 25).CouldNotRead, "fixture: the store must be unreadable");

        var report = await Service(defs, history).BuildReportAsync(server);
        var section = Assert.Single(report.Sections, s => s.Id == "restore-verify");
        Assert.Equal(-1, section.Percent);
        Assert.StartsWith("Restore verification history could not be read for this report. ", section.EmptyStateText, StringComparison.Ordinal);
        Assert.DoesNotContain("has not been configured", section.EmptyStateText, StringComparison.Ordinal);
    }

    /// <summary>Control (green on both sides): a server no task covers still reads "has not been configured".</summary>
    [Fact]
    public async System.Threading.Tasks.Task A_server_with_no_restore_verify_task_is_still_not_configured()
    {
        var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
            Path.Combine(_dir, "scheduled-tasks-none.json"));
        using var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance,
            dbPath: Path.Combine(_dir, "task-history-healthy.db"));

        var report = await Service(defs, history).BuildReportAsync(@"A2D2-HADR-NONE\OLD2017");
        var section = Assert.Single(report.Sections, s => s.Id == "restore-verify");
        Assert.StartsWith("Restore verification has not been configured", section.EmptyStateText, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_report_stamp_is_the_same_under_a_culture_with_another_calendar()
    {
        var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
            Path.Combine(_dir, "scheduled-tasks-stamp.json"));
        using var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance,
            dbPath: Path.Combine(_dir, "task-history-stamp.db"));
        var service = Service(defs, history);

        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var yearBefore = DateTime.UtcNow.Year;
            var report = await service.BuildReportAsync(@"A2D2-HADR-STAMP\OLD2017");
            var yearAfter = DateTime.UtcNow.Year;

            var stamp = report.Meta.GeneratedUtc;
            Assert.True(
                stamp.StartsWith(yearBefore.ToString(CultureInfo.InvariantCulture) + "-", StringComparison.Ordinal)
                || stamp.StartsWith(yearAfter.ToString(CultureInfo.InvariantCulture) + "-", StringComparison.Ordinal),
                "the report stamp '" + stamp + "' does not start with the Gregorian year");
            Assert.Contains(stamp, report.Meta.FooterMeta, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}

/// <summary>
/// K12 (W6-07), HostEngineLeaseWriter.Write. Every caller holds the writer's lock, and Dispose waits on it, so a lease
/// file held by a reader must not keep the lock for the shared mover's 1,575 ms: the replace is retried for about
/// 100 ms and then left to the next heartbeat. Mutant: K12-d2-lease-bound.
/// </summary>
public sealed class D2HostLeaseWriteBoundTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a2d2-lease-" + Guid.NewGuid().ToString("N"));
    private const string Exe = @"C:\Program Files\SQLTriage\SQLTriage.exe";
    private const int Build = 4400;

    public D2HostLeaseWriteBoundTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact]
    public void A_held_lease_file_does_not_keep_the_writers_lock_for_the_movers_full_retry()
    {
        var writer = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindServer, Exe, Build, null);
        Assert.NotNull(writer);
        try
        {
            var writesBefore = writer!.Writes;
            var clock = Stopwatch.StartNew();
            using (new FileStream(writer.LeasePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                writer.Beat();
            }
            clock.Stop();

            Assert.Equal(writesBefore, writer.Writes);
            Assert.True(clock.ElapsedMilliseconds < 1000,
                "a heartbeat against a held lease file took " + clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)
                + " ms under the writer's lock; the bound is about 100 ms");

            writer.Beat();
            Assert.Equal(writesBefore + 1, writer.Writes);
        }
        finally
        {
            writer!.Dispose();
        }
    }
}

/// <summary>
/// K5, HistoricalPerformanceService.RunRollupAsync: a rollup whose token is cancelled is not a failed rollup, so it
/// writes no "[ROLLUP]" line at Warning or above. Before, the cancellation reached the catch-all and was logged as
/// "[ROLLUP] Rollup tick failed". Mutant: K5-d2-rollup-quiet.
/// </summary>
public sealed class D2RollupCancelledIsQuietTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a2d2-rollup-" + Guid.NewGuid().ToString("N"));

    public D2RollupCancelledIsQuietTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { /* best effort */ }
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = new();

        public List<(LogLevel Level, string Text)> Snapshot()
        {
            lock (_lines) return _lines.ToList();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task A_cancelled_rollup_logs_no_rollup_failure()
    {
        var log = new ListLogger<HistoricalPerformanceService>();
        using var store = new HistoricalPerformanceService(log, dbPath: Path.Combine(_dir, "perf-" + Guid.NewGuid().ToString("N") + ".db"));

        await store.RunRollupAsync(new CancellationToken(canceled: true));

        var loud = log.Snapshot()
            .Where(l => l.Level >= LogLevel.Warning && l.Text.Contains("[ROLLUP]", StringComparison.Ordinal))
            .Select(l => l.Level + ": " + l.Text)
            .ToList();
        Assert.True(loud.Count == 0, "a cancelled rollup was logged as a failure:\n" + string.Join("\n", loud));
    }
}
