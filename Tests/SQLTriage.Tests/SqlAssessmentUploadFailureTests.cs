/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// C2g (lane service-first-U6): the assessment-CSV auto-upload used to discard the upload's result, and
/// UploadLocalCsvAsync never throws, so a refused token was silent on this path. Now a failed upload logs one Warning
/// "Assessment upload failed:" (holding no signature) and raises a toast when a toast surface is registered. The
/// upload is real SDK code answered by the recording handler; the CSV lands in the output folder the page globs and is
/// removed afterwards (the precedent is SqlAssessmentServiceTests).
/// </summary>
public sealed class SqlAssessmentUploadFailureTests
{
    [Fact]
    public async Task FailedUploadIsReported()
    {
        var http = new RecordingHandler
        {
            PutStatus = HttpStatusCode.BadRequest,
            PutErrorCode = "InvalidHeaderValue",
            // The service's error text echoes a signature: what reaches the log and the toast must not.
            PutErrorBody = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>InvalidHeaderValue</Code><Message>bad request sig=" + FakeSig + "</Message></Error>",
        };
        using var seam = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(http));

        var bundle = Bundle(FullTierState.Available, PaidToken).PutFile("Config/ruleset.json", """{ "rules": [], "probes": {} }""");
        var log = new RecordingLogger<SqlAssessmentService>();
        var blobLog = new RecordingLogger<AzureBlobExportService>();
        var toast = new ToastService();
        string? toastText = null;
        toast.OnShow += n => toastText ??= n.Title + ": " + n.Message;
        // INV-T1 (lane toast-broadcast-to-every-circuit): the run's CALLER passes its own toast as a per-call sink; the
        // singleton service holds no ToastService.
        var svc = new SqlAssessmentService(log, connectionManager: null!, bundle: bundle,
            blobExport: MarkerService(bundle, blobLog));

        var serverName = "U6SRV" + Guid.NewGuid().ToString("N");
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
        var pattern = $"VulnerabilityAssessment_{serverName}_*.csv";
        try
        {
            var summary = new AssessmentSummary { Results = { new AssessmentResult { CheckId = "ZZ-U6-1", DisplayName = "u6" } } };
            await svc.MaybeSaveCsvToOutputFolderAsync(summary, serverName, autoSaveCsv: true,
                onUploadFailed: (title, message) => toast.ShowWarning(title, message));

            // The upload is fire-and-forget; wait for its report with a deadline.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !log.Entries.Any(e => e.Message.StartsWith("Assessment upload failed:")))
                await Task.Delay(50);

            http.Requests.Should().Contain(q => q.Method == "PUT", "specimen: the upload was attempted and refused");
            var warnings = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.StartsWith("Assessment upload failed:")).ToList();
            warnings.Should().ContainSingle();
            // Build round 2 (INV-RA): the upload result's message is user-independent (AzureBlobExportService composes it
            // with SafeErrorText.ForResult), so the warning carries the house sentence and its reference, and the whole
            // SAS-redacted text is logged ONCE under that same reference by the upload service. Pinned there: the
            // redaction still happens (sig=REDACTED) and no signature is visible anywhere.
            warnings[0].Message.Should().NotContain(FakeSig).And.NotContain("sig=");
            var reference = System.Text.RegularExpressions.Regex.Match(warnings[0].Message, @"under reference ([0-9a-f]{8})\.");
            reference.Success.Should().BeTrue("the warning names the log reference the whole text is filed under: " + warnings[0].Message);
            var filed = blobLog.Entries.Where(e => e.Message.Contains("reference " + reference.Groups[1].Value + ":", StringComparison.Ordinal)).ToList();
            filed.Should().ContainSingle("the whole text is logged once, under the reference the warning names");
            filed[0].Message.Should().Contain("sig=REDACTED").And.NotContain(FakeSig);
            blobLog.All.Should().NotContain(FakeSig);
            warnings[0].Exception.Should().BeNull("no exception object reaches ILogger on this path");
            toastText.Should().NotBeNull().And.StartWith("Assessment upload failed").And.NotContain(FakeSig);
        }
        finally
        {
            if (Directory.Exists(outputDir))
                foreach (var f in Directory.GetFiles(outputDir, pattern))
                    try { File.Delete(f); } catch { /* best-effort */ }
        }
    }
}
