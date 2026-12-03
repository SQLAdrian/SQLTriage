/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-RA, composed once (queue item composed-text-recomposed-by-showerrordetail): text a service already composed with
/// SafeErrorText reaches the operator as it is. ShowErrorDetail and ComposeText do not compose it a second time, mint
/// no second log reference and write no second Warning.
///
/// <para><b>ONE ROW PER SITE (ledger CT-P4).</b> The four pages that hand a service's composed text to
/// <c>Toast.ShowErrorDetail</c> are enumerated from STRUCTURE (the syntax tree of the C# the Razor generator wrote, and
/// of the one code-behind file; no <c>.razor</c> text is read): <see cref="Sites"/> holds the expression each one
/// passes, a site that changes that expression (wraps or prefixes the composed text) goes red, and a NEW
/// ShowErrorDetail call in a component goes red until it has a row. Each row's composer is then driven through the
/// real ToastService on every host.</para>
///
/// <para><b>K6 / finding W2-11, written ahead of its fix:</b> when ComposeText passes composed text through, it
/// leaves ONE Debug line that carries the text's own reference, so a caller that never logged upstream still leaves
/// a trace. That row is RED until stage A2 adds the Debug line in SafeErrorText.ComposeText. The other rows assert
/// "nothing at Information or above", which holds before and after.</para>
/// </summary>
public sealed class AlreadyComposedToastDetailTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;

    public AlreadyComposedToastDetailTests(Xunit.Abstractions.ITestOutputHelper output) => _out = output;

    private const string Secret = @"secret-toast-detail-canary C:\Keys\prod.key";

    /// <summary>Log entries a person would be shown or alerted by: Information and above. A Debug line is a trace, not a second report.</summary>
    private static List<string> Loud<T>(SqldbaUploadTestKit.RecordingLogger<T> log)
        => log.Entries.Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Information).Select(e => e.Level + ": " + e.Message).ToList();

    private static string Capture(ToastService toast, Action<ToastService> act)
    {
        string? shown = null;
        void Handler(ToastNotification n) => shown = n.Message;
        toast.OnShow += Handler;
        try { act(toast); }
        finally { toast.OnShow -= Handler; }
        shown.Should().NotBeNull();
        return shown!;
    }

    [Fact]
    public void House_sentence_from_ForSharedStore_passes_ShowErrorDetail_once_with_zero_extra_logs()
    {
        var sourceLog = new SqldbaUploadTestKit.RecordingLogger<AlreadyComposedToastDetailTests>();
        var composed = SafeErrorText.ForSharedStore(new IOException(Secret), sourceLog);
        SafeErrorText.IsHouseSentence(composed).Should().BeTrue();
        sourceLog.Entries.Should().ContainSingle();

        var toastLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        foreach (var host in new[] { HostEnvironmentInfo.Desktop, HostEnvironmentInfo.HeadlessService, HostEnvironmentInfo.DesktopServerMode })
        {
            var toast = new ToastService(new ToastBroadcast(), host: host, logger: toastLog);
            var shown = Capture(toast, t => t.ShowErrorDetail("PDF export failed", composed, context: "On SQL01"));
            shown.Should().Be("On SQL01: " + composed);
        }

        Loud(toastLog).Should().BeEmpty("already-composed text must not mint a second log reference or a second Warning");
    }

    [Fact]
    public void FixHint_sentence_from_ForSharedStore_passes_ShowErrorDetail_and_ToastBroadcast_intact_on_LAN()
    {
        var sqlEx = SqlExceptionTestFactory.Create(18456, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: Secret);
        var sourceLog = new SqldbaUploadTestKit.RecordingLogger<AlreadyComposedToastDetailTests>();
        var composed = SafeErrorText.ForSharedStore(sqlEx, sourceLog, FixContext.CheckRun, AuthenticationTypes.SqlServer);
        composed.Should().Contain("login was refused").And.NotContain(Secret);
        sourceLog.Entries.Should().ContainSingle();

        var busLog = new SqldbaUploadTestKit.RecordingLogger<ToastBroadcast>();
        var bus = new ToastBroadcast(busLog);
        var desktopLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        var lanLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        var desktop = new ToastService(bus, host: HostEnvironmentInfo.Desktop, logger: desktopLog);
        var lan = new ToastService(bus, host: HostEnvironmentInfo.DesktopServerMode, logger: lanLog);

        string? onDesktop = null, onLan = null;
        desktop.OnShow += n => onDesktop = n.Message;
        lan.OnShow += n => onLan = n.Message;

        bus.ShowErrorDetail("Benchmark failed", composed, suffix: "Retry after fixing login.");

        onDesktop.Should().Be(composed + " Retry after fixing login.");
        onLan.Should().Be(composed + " Retry after fixing login.", "LAN circuit must keep FixHint instead of replacing it with Something went wrong");
        Loud(busLog).Should().BeEmpty();
        Loud(desktopLog).Should().BeEmpty();
        Loud(lanLog).Should().BeEmpty();
    }

    [Fact]
    public void DescribeServerProgress_for_VA_preserves_composed_failure_detail_on_LAN_and_authored_zero_rows()
    {
        var sourceLog = new SqldbaUploadTestKit.RecordingLogger<AlreadyComposedToastDetailTests>();
        var composed = SafeErrorText.ForSharedStore(new InvalidOperationException(Secret), sourceLog);

        var failed = new ServerAssessmentProgress(1, 2, "SQL01", ServerAssessmentPhase.Failed, RowCount: 0, Error: composed);

        var msg = VulnerabilityAssessmentStateService.DescribeServerProgress(failed, out var context, out var isAuthored);
        msg.Should().NotBeNull();
        msg!.Value.IsFailure.Should().BeTrue();
        isAuthored.Should().BeFalse();
        context.Should().Be("Assessment FAILED on SQL01 (1/2)");
        msg.Value.Text.Should().Be(composed);

        var toastLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        var lanToast = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.DesktopServerMode, logger: toastLog);
        var shown = Capture(lanToast, t => t.ShowErrorDetail("Vulnerability Assessment", msg.Value.Text, context: context));
        shown.Should().Be("Assessment FAILED on SQL01 (1/2): " + composed);
        Loud(toastLog).Should().BeEmpty();

        var emptyCompleted = new ServerAssessmentProgress(2, 2, "SQL02", ServerAssessmentPhase.Completed, RowCount: 0);
        var emptyMsg = VulnerabilityAssessmentStateService.DescribeServerProgress(emptyCompleted, out var emptyCtx, out var emptyAuthored);
        emptyMsg.Should().NotBeNull();
        emptyAuthored.Should().BeTrue();
        emptyCtx.Should().BeNull();
        emptyMsg!.Value.IsFailure.Should().BeTrue();
        emptyMsg.Value.Text.Should().Contain("returned NO results for SQL02");

        var emptyShown = Capture(lanToast, t => t.ShowError("Vulnerability Assessment", emptyMsg.Value.Text));
        emptyShown.Should().Contain("returned NO results for SQL02");
    }

    [Fact]
    public void Raw_uncomposed_text_still_logs_once_and_masks_on_LAN()
    {
        var toastLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        var raw = "Webhook: HTTP 500: " + Secret;

        var desktop = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.Desktop, logger: toastLog);
        var desktopShown = Capture(desktop, t => t.ShowErrorDetail("Alert delivery failed", raw));
        desktopShown.Should().Contain(Secret);

        var lan = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.DesktopServerMode, logger: toastLog);
        var lanShown = Capture(lan, t => t.ShowErrorDetail("Alert delivery failed", raw));
        lanShown.Should().NotContain(Secret).And.StartWith("That did not work.");

        toastLog.Entries.Count.Should().Be(2);
    }

    // ── K6 / W2-11: the pass-through leaves a trace ──────────────────────────────────────────────────────

    [Fact]
    public void Already_composed_text_leaves_one_Debug_line_with_its_own_reference()
    {
        var sourceLog = new SqldbaUploadTestKit.RecordingLogger<AlreadyComposedToastDetailTests>();
        var composed = SafeErrorText.ForSharedStore(new IOException(Secret), sourceLog);
        var reference = SafeErrorText.ExtractReferenceOrEmpty(composed);
        reference.Should().NotBeEmpty("a house sentence carries its log reference");

        var toastLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
        var toast = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.DesktopServerMode, logger: toastLog);
        Capture(toast, t => t.ShowErrorDetail("PDF export failed", composed));

        Loud(toastLog).Should().BeEmpty("the failure was reported once, where it was composed");
        var trace = toastLog.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Debug).ToList();
        trace.Should().ContainSingle("composed text that passes through ComposeText leaves one Debug line, so a composer "
            + "that never logged upstream still leaves a trace (finding W2-11)");
        trace[0].Message.Should().Contain(reference, "the Debug line names the reference the operator was shown");
        trace[0].Message.Should().NotContain(Secret);
    }

    // ── CT-P4: one row per site ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The sites that hand a service's composed text to <c>ShowErrorDetail</c>: source path, the detail expression
    /// the call passes (normalised whitespace), and where the text was composed.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, (string Detail, string ComposedBy)> Sites =
        new Dictionary<string, (string Detail, string ComposedBy)>(StringComparer.Ordinal)
        {
            ["Pages/Benchmark.razor"] = ("result.ErrorMessage", "BenchmarkService: SafeErrorText.ForSharedStore(ex, null)"),
            ["Pages/FullAudit.razor"] = ("error", "PrintService: SafeErrorText.ForResult(ex, _logger)"),
            ["Pages/ServerConfiguration.razor"] = ("result.Error ?? \"no error text was returned\"", "AgentMailChainProbe: SafeErrorText.ForSharedStore(ex, _logger)"),
            ["Pages/VulnerabilityAssessment.razor.cs"] = ("message.Value.Text", "SqlAssessmentService: SafeErrorText.ForSharedStore, wrapped by VulnerabilityAssessmentStateService.DescribeServerProgress"),
        };

    [Fact]
    public void Each_site_hands_the_composed_text_to_ShowErrorDetail_unchanged_and_no_site_is_unlisted()
    {
        var trees = ProductSyntaxTrees.Load(_out, "the ShowErrorDetail call sites read from the Razor-generated documents (embedded in a Release build only)")
            .Where(t => t.IsRazor || t.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase)).ToList();

        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var tree in trees)
            foreach (var call in tree.Root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => CatchCensus.InvokedName(c) == "ShowErrorDetail"))
            {
                call.ArgumentList.Arguments.Count.Should().BeGreaterThanOrEqualTo(2, $"{tree.Path}:{tree.LineOf(call)} ShowErrorDetail takes a title and a detail");
                if (!found.TryGetValue(tree.Path, out var details)) found[tree.Path] = details = new List<string>();
                details.Add(CatchCensus.Normalize(call.ArgumentList.Arguments[1].Expression.ToString()));
            }

        foreach (var kv in found) _out.WriteLine($"{kv.Key}: ShowErrorDetail(.., {string.Join(" | ", kv.Value)})");

        var problems = new List<string>();
        problems.AddRange(found.Keys.Where(k => !Sites.ContainsKey(k)).Select(k =>
            $"UNLISTED SITE {k}: a component calls ShowErrorDetail and has no row in AlreadyComposedToastDetailTests.Sites. "
            + "Add the row (the detail expression and which composer produced the text) and a row in the host test below."));
        foreach (var site in Sites)
        {
            if (!found.TryGetValue(site.Key, out var details))
            {
                // A page the community build compiles out has no generated document there. Round A3-6 (ruling A36C-3):
                // excused ONLY on the community leg and only when THE ONE RULE (CommunityCompiledOut) proves it; any
                // other row with no call left is stale, on every profile.
                if (BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(site.Key, _out)) continue;
                problems.Add($"STALE ROW {site.Key}: no ShowErrorDetail call is left in this file. Remove the row.");
                continue;
            }

            problems.AddRange(details.Where(d => d != site.Value.Detail).Select(d =>
                $"CHANGED SITE {site.Key}: ShowErrorDetail is handed `{d}`, the row says `{site.Value.Detail}` ({site.Value.ComposedBy}). "
                + "Composed text must reach ShowErrorDetail as it is: a prefix, a suffix or a wrapper makes it raw text, which is "
                + "composed and logged a second time. Use the context: and suffix: arguments."));
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Theory]
    [InlineData("Pages/Benchmark.razor", "Benchmark failed for SQL01")]
    [InlineData("Pages/FullAudit.razor", "PDF export failed")]
    [InlineData("Pages/ServerConfiguration.razor", "Test notification refused")]
    public void Site_text_passes_ShowErrorDetail_once_on_every_host(string site, string title)
    {
        Sites.Should().ContainKey(site);
        var sourceLog = new SqldbaUploadTestKit.RecordingLogger<AlreadyComposedToastDetailTests>();
        var failure = new InvalidOperationException(Secret);

        // The composer each site's service really calls (Sites[site].ComposedBy).
        var composed = site switch
        {
            "Pages/Benchmark.razor" => SafeErrorText.ForSharedStore(failure, null),
            "Pages/FullAudit.razor" => SafeErrorText.ForResult(failure, sourceLog),
            _ => SafeErrorText.ForSharedStore(failure, sourceLog),
        };
        composed.Should().NotContain(Secret);
        SafeErrorText.IsComposed(composed).Should().BeTrue();
        var loggedAtSource = sourceLog.Entries.Count;

        foreach (var host in new[] { HostEnvironmentInfo.Desktop, HostEnvironmentInfo.HeadlessService, HostEnvironmentInfo.DesktopServerMode })
        {
            var toastLog = new SqldbaUploadTestKit.RecordingLogger<ToastService>();
            var toast = new ToastService(new ToastBroadcast(), host: host, logger: toastLog);

            var shown = Capture(toast, t => t.ShowErrorDetail(title, composed));

            shown.Should().Be(composed, "the operator sees the service's sentence and its one reference");
            Loud(toastLog).Should().BeEmpty("composed text is not reported a second time");
        }

        sourceLog.Entries.Count.Should().Be(loggedAtSource, "showing the text adds nothing to the composer's log");
    }
}
