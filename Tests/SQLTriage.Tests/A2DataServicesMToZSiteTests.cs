/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A2, Data/Services M to Z: the sites fixed BY NAME (no census arm saw them
/// when they were found, or the census sees them and the finding asked for a test of its own). One fact per site.
/// Members this lane adds are reached by reflection, so the file compiles against the base and each fact fails
/// there by assertion.
/// </summary>
public sealed class A2DataServicesMToZSiteTests
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    // ── K5 by name: the member has a classifier guard and no red clause (read from the file's syntax tree) ──

    private static List<CatchCensus.CancelFinding> FindingsOf(string relativePath, string member)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var tree = ProductSyntaxTrees.Specimen(File.ReadAllText(path), relativePath);
        return CatchCensus.CancelFindings(tree).Where(f => f.Member == member).ToList();
    }

    [Theory]
    [InlineData("Data/Services/ScheduledTaskEngine.cs", "ScheduledTaskEngine.RunSingleVerifyAsync")]                              // W4-06
    [InlineData("Data/Services/XEventService.cs", "XEventService.GetSessionsAsync")]                                              // W2-08
    [InlineData("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ConfirmRollbackAsync")]  // W4-02
    [InlineData("Data/Services/PerformanceReport/PerformanceReportComposer.cs", "PerformanceReportComposer.ComposeAsync")]        // private-only
    [InlineData("Data/Services/PerformanceReport/PerformanceReportComposer.cs", "PerformanceReportComposer.DiskIoSectionOrFailureAsync")]
    [InlineData("Data/Services/PerformanceReport/PerformanceReportComposer.cs", "PerformanceReportComposer.HotspotSectionOrFailureAsync")]
    [InlineData("Data/Services/PerformanceReport/PerformanceReportComposer.cs", "PerformanceReportComposer.MaintenanceSectionOrFailureAsync")]
    public void The_named_site_asks_CancellationClassifier_before_its_failure_catch(string file, string member)
    {
        var findings = FindingsOf(file, member);

        findings.Should().Contain(f => f.Class == CatchCensus.Guarded && f.Detail == "classifier guard",
            $"{member} must decide a cancellation through CancellationClassifier.IsCancelled (K5)");
        findings.Where(f => f.Red).Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}").Should().BeEmpty();
    }

    // W4-02 (ConfirmRollback under a cancelled token), W5-09 (SizingQuery) and W5-05 (the ruled corpus refusal) bind types the
    // community build removes, so their facts live in Gated/A2DataServicesMToZSiteGatedTests.cs (ProfileGatedTestSyncTests).
    // Round A3-6 (ruling A36C-7): W7-03 (An_unread_alert_store_gives_the_daily_summary_a_could_not_read_note) and W6-09
    // (Portal_local_settings_have_a_load_change_save_seam) live there too. They read types of SQLTriage.Data.Services.Portal
    // BY NAME (a string), so they compiled on the community build, which removes that folder, and failed there at run time.

    // ── W2-08: a cancel while the connection is still opening is an OperationCanceledException and no Warning ──

    [Fact]
    public async Task GetSessionsAsync_cancelled_while_the_connection_is_opening_throws_OperationCanceledException_and_logs_no_warning()
    {
        // A loopback listener that accepts the TCP connection and never answers the login: the open stays in flight
        // until the token is cancelled. No SQL Server instance is involved.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var log = new SqldbaUploadTestKit.RecordingLogger<XEventService>();
            var svc = new XEventService(log, connectionManager: null!);
            using var cts = new CancellationTokenSource();

            var read = svc.GetSessionsAsync($"Server=tcp:127.0.0.1,{port};Encrypt=False;Connect Timeout=30;Pooling=False", cts.Token);
            await Task.Delay(300);
            Assert.False(read.IsCompleted, "the open must still be in flight when the token is cancelled, or this test proves nothing");

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

            log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning,
                "a cancelled Extended Events read is not a failure (K5)");
        }
        finally
        {
            listener.Stop();
        }
    }

    // ── W2-11: an already-composed failure sentence that passes through leaves one Debug line ──

    [Fact]
    public void ComposeText_leaves_a_Debug_line_when_it_passes_an_already_composed_sentence_through()
    {
        var composed = SafeErrorText.ComposeText("the disk is on fire", fullText: false, log: null, member: "Test", out var firstReference);
        Assert.False(string.IsNullOrEmpty(firstReference));

        var log = new SqldbaUploadTestKit.RecordingLogger<XEventService>();
        var again = SafeErrorText.ComposeText(composed, fullText: false, log: log, member: "Test", out _);

        Assert.Equal(composed, again);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Debug,
            "a failure sentence that is not composed again must still leave a line (K6, W2-11)");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning,
            "the sentence was logged once when it was composed; a second Warning would double-count the failure");
    }

    // ── W7-02 (private-only type: absent from the full profile, where this fact has nothing to check; REQUIRED where
    //    the product's own stamp says full+private: round A3-6, ruling A36C-3 (ii)) ──

    [Fact]
    public void The_performance_report_blocking_section_can_say_its_store_was_not_read()
    {
        var section = typeof(SafeErrorText).Assembly.GetType("SQLTriage.Data.Services.PerformanceReport.BlockingSection");
        if (section == null)
        {
            Assert.False(ProductBuildProfile.PrivateCondition,
                "SQLTriage.Data.Services.PerformanceReport.BlockingSection was not found in a full+private build (renamed or removed)");
            return;   // the performance report is not compiled in this build profile
        }

        Assert.True(section.GetProperty("ReadFailed", Any) != null,
            "BlockingSection.ReadFailed is not declared: an unreadable blocking store prints as an empty one (W7-02)");
    }
}
