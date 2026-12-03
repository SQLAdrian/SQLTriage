/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using Xunit.Abstractions;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-U6-3 (lane service-first-U6): no token reaches page state, a log line, an error message, a result object, the
/// history database (through BlobUri) or a process command line. Every token here is synthetic and every marker-mode
/// request goes to the recording handler behind the product's transport seam.
///
/// <para>The per-site facts for the Settings, DiagnosticScriptRunner and ScheduledTaskEngine catches live in
/// UploadSinkRedactionCensusTests, because they read product IL and this class counts requests (a type that reads
/// product IL and pins a number must refuse a foreign build configuration, ProductCountGuardCensusTests). The sites
/// that can be driven without a SQL server are exercised here as behaviour: the Settings per-file upload failure and
/// the DiagnosticScriptRunner toast (fix round 1). The ScheduledTaskEngine site runs its task query on an open
/// SqlConnection before the upload, so it has the per-sink IL fact only.</para>
/// </summary>
public sealed class AzureBlobExportSecretTwinTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly RecordingHandler _http = new();
    private readonly IDisposable _seam;

    public AzureBlobExportSecretTwinTests(ITestOutputHelper output)
    {
        _out = output;
        _seam = AzureBlobExportService.OverrideTransportForThisAsyncFlow(Transport(_http));
    }

    public void Dispose() => _seam.Dispose();

    private static AzureBlobExportService OwnSasService(RecordingLogger<AzureBlobExportService> log, string uploadMethod = "sdk", string? azcopy = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureBlobExport:UploadMethod"] = uploadMethod,
            ["AzureBlobExport:AzCopyPath"] = azcopy ?? "",
        }).Build();
        var svc = new AzureBlobExportService(log, config);
        svc.Configure(null, "sv=2024-11-04&sp=cw&sr=c&sig=" + FakeSig, "specimenaccount", "specimen-container", "pre");
        return svc;
    }

    [Fact]
    public async Task BlobUriHasNoQuery()
    {
        var svc = MarkerService(Bundle(FullTierState.Available, PaidToken));
        var r = await svc.ExportRawCsvAsync("a\n1\n", "exp", 1, "SRV1");
        r.Success.Should().BeTrue(r.Message);
        r.BlobUri.Should().NotContain("?").And.NotContain(FakeSig);
        _http.Requests.Single().Query.Should().Contain("sig=" + FakeSig, "specimen: the request itself did carry the token");
    }

    [Fact]
    public void MessageSetterRedacts()
    {
        new ExportResult { Message = "x sig=abcd1234 y" }.Message.Should().Be("x sig=REDACTED y");
        ExportResult.Fail("failed: https://a.blob.core.windows.net/c/b?sv=1&sig=abcd%2B1234&se=2").Message
            .Should().Be("failed: https://a.blob.core.windows.net/c/b?sv=1&sig=REDACTED&se=2");
        SasRedactor.Redact("x SIG%3Dabcd y").Should().Be("x SIG%3DREDACTED y");
        SasRedactor.Describe(new InvalidOperationException("boom sig=abc")).Should().Be("InvalidOperationException: boom sig=REDACTED");
    }

    [Fact]
    public async Task AzCopyOutputRedacted()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A stub azcopy that echoes its arguments (the destination URL carries the user's own SAS) and fails.
        var dir = Path.Combine(Path.GetTempPath(), "u6-azcopy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var stub = Path.Combine(dir, "azcopy.cmd");
        File.WriteAllText(stub, "@echo off\r\necho %*\r\nexit /b 1\r\n");
        try
        {
            var log = new RecordingLogger<AzureBlobExportService>();
            var svc = OwnSasService(log, "azcopy", stub);
            var r = await svc.ExportRawCsvAsync("a\n1\n", "exp");
            r.Success.Should().BeFalse();
            _out.WriteLine("result: " + r.Message);
            r.Message.Should().Contain("AzCopy failed").And.NotContain(FakeSig);
            log.All.Should().Contain("sig=REDACTED", "specimen: the stub did echo the SAS, and the log redacted it");
            log.All.Should().NotContain(FakeSig);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort */ } }
    }

    [Fact]
    public async Task MarkerIsSdkOnly()
    {
        var svc = MarkerService(Bundle(FullTierState.Available, PaidToken), uploadMethod: "azcopy");
        var r = await svc.ExportRawCsvAsync("a\n1\n", "exp");
        r.Success.Should().BeFalse();
        r.Message.Should().Be("The SQLDBA.ORG default upload uses the built-in uploader only.");
        (await svc.TestConnectionAsync()).Message.Should().Be("The SQLDBA.ORG default upload uses the built-in uploader only.");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public void DiagnosticsShowNoSigChars()
    {
        var diag = OwnSasService(new RecordingLogger<AzureBlobExportService>()).GetDiagnostics();
        diag["SAS Signature (sig)"].Should().Be($"(present, {FakeSig.Length} chars)");
        diag.Values.Should().NotContain(v => v.Contains(SigHead));

        var marker = MarkerService(Bundle(FullTierState.Available, PaidToken)).GetDiagnostics();
        marker["Token Source"].Should().Be("SQLTriage bundle (si=sqlt-paid-test)");
        marker.Values.Should().NotContain(v => v.Contains(SigHead));
        MarkerService(Bundle(FullTierState.Available, null)).GetDiagnostics()["Token Source"].Should().Be("absent");
    }

    [Fact]
    public async Task MarkerUploadNeverOverwrites()
    {
        var svc = MarkerService(Bundle(FullTierState.Available, PaidToken));
        (await svc.ExportRawCsvAsync("a\n1\n", "exp")).Success.Should().BeTrue();
        _http.Requests.Single().IfNoneMatch.Should().Be("*");

        // The connection probe: a create-only token cannot read or list (403 here), so the probe uploads. Unique name,
        // no overwrite, no delete.
        while (_http.Requests.TryDequeue(out _)) { }
        var first = await svc.TestConnectionAsync();
        var second = await svc.TestConnectionAsync();
        first.Success.Should().BeTrue(first.Message);
        first.Message.Should().Contain("the probe file stays");
        var probes = _http.Requests.Where(q => q.Method == "PUT").ToList();
        probes.Should().HaveCount(2);
        probes.Should().OnlyContain(q => q.IfNoneMatch == "*" && Regex.IsMatch(q.Path, "^/sqlt-paid/ready/\\.test-probe-[0-9a-f]{32}$"));
        probes[0].Path.Should().NotBe(probes[1].Path);
        _http.Requests.Should().NotContain(q => q.Method == "DELETE");
    }

    [Fact]
    public async Task EveryMarkerBlobNameStartsWithReady()
    {
        var svc = MarkerService(Bundle(FullTierState.FreeTier, CommunityToken));
        var table = new System.Data.DataTable();
        table.Columns.Add("c");
        table.Rows.Add("1");
        var csv = Path.Combine(Path.GetTempPath(), "u6-ready-" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(csv, "a\n1\n");
        try
        {
            (await svc.ExportRawCsvAsync("a\n1\n", "raw")).Success.Should().BeTrue();
            (await svc.ExportDataTableAsync(table, "table")).Success.Should().BeTrue();
            (await svc.ExportKeyValueResultsAsync(new List<(string, string, string, string)> { ("c", "k", "s", "d") }, "kv")).Success.Should().BeTrue();
            (await svc.UploadLocalCsvAsync(csv)).Success.Should().BeTrue();
        }
        finally { File.Delete(csv); }

        var puts = _http.Requests.Where(q => q.Method == "PUT").ToList();
        puts.Should().HaveCount(4);
        puts.Should().OnlyContain(q => q.Path.StartsWith("/sqlt-community/ready/", StringComparison.Ordinal),
            "every marker blob is under ready/ in the code's container, or the pull script never reads it and the "
            + "lifecycle rule never deletes it");
    }

    [Fact]
    public async Task Settings_upload_output_per_file_failure_reaches_the_page_redacted()
    {
        // Behaviour, not only IL: a file whose read fails with a message holding a fake sig= leaves the page state with
        // sig=REDACTED. The folder is the message carrier (DirectoryNotFoundException names the path); the file name the
        // page prefixes to each error is a plain one.
        var page = new SQLTriage.Pages.Settings();
        // INV-LE (lane bundle-lan-error-text): the page shows failure text through SafeErrorText, which gives the message
        // only to a full-text caller. The desktop window is one, so this fact still reads the (redacted) message; a LAN
        // caller gets the house sentence instead (SafeErrorTextTests).
        var stateDir = Path.Combine(Path.GetTempPath(), "u6-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        Set(page, "UserState", SafeErrorTextTests.State(HostEnvironmentInfo.Desktop, stateDir));
        Set(page, "BlobExport", MarkerService(Bundle(FullTierState.Available, PaidToken)));
        var missing = Path.Combine(Path.GetTempPath(), "u6-missing-" + Guid.NewGuid().ToString("N") + " sig=" + FakeSig, "export.csv");
        Set(page, "_outputFiles", new List<string> { missing });
        SuppressRender(page);

        var task = (Task)typeof(SQLTriage.Pages.Settings).GetMethod("ConfirmUploadOutput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
        await task;

        var result = (string?)Get(page, "_azureResult");
        _out.WriteLine("page: " + result);
        result.Should().Contain("1 failed").And.Contain("sig=REDACTED").And.NotContain(FakeSig);
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task DiagnosticScriptRunner_upload_failure_reaches_the_toast_redacted()
    {
        // Behaviour, not only IL (fix round 1, G-01/V-03): an exception whose message holds a fake sig= escapes
        // UploadLocalCsvAsync (its marker-token read sits before its own try) into the runner's upload catch, and the
        // Full Audit toast callback and the log line get sig=REDACTED. The bundle throws only when read under
        // UploadLocalCsvAsync, so the runner's own IsConfigured gate passes first.
        var bundle = new ThrowsUnderUpload(Bundle(FullTierState.Available, PaidToken));
        var svc = MarkerService(bundle);
        var log = new RecordingLogger<DiagnosticScriptRunner>();
        var runner = new DiagnosticScriptRunner(null!, log, svc);
        var called = new TaskCompletionSource<(string File, bool Ok, string Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The per-call sink (lane toast-broadcast-to-every-circuit, critic C2): the runner is a singleton, so the result of
        // one caller's run goes back to that caller only, never through an event on the runner.
        Action<string, bool, string> sink = (file, ok, text) => called.TrySetResult((file, ok, text));

        var result = new SQLTriage.Data.Models.ScriptExecutionResult
        {
            ScriptName = "u6probe", ServerName = "u6srv" + Guid.NewGuid().ToString("N")[..8], Success = true,
            Results = new List<Dictionary<string, object>> { new() { ["a"] = 1 } },
        };
        typeof(DiagnosticScriptRunner).GetMethod("ExportScriptToCsv", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, new object?[] { result, sink });

        var done = await Task.WhenAny(called.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        done.Should().BeSameAs(called.Task, "the runner must report the upload outcome to the toast callback");
        var (file, ok, text) = await called.Task;
        try { File.Delete(Path.Combine(AppContext.BaseDirectory, "output", file)); } catch { /* best-effort */ }

        _out.WriteLine("toast: " + text);
        bundle.Thrown.Should().BeTrue("specimen: the exception went through the runner's upload catch");
        ok.Should().BeFalse();
        // INV-RA (lane handled-exception-text-in-results-and-api, build round 3; the twin of round 2's
        // SqlAssessmentUploadFailureTests): the runner composes the upload failure with SafeErrorText.ForResult, so the
        // toast carries the house sentence and its reference, and the whole SAS-redacted text is logged ONCE under that
        // same reference by the runner. Pinned there: the redaction still happens (sig=REDACTED) and no signature, and no
        // sig= value at all, is visible in the toast.
        text.Should().NotContain(FakeSig).And.NotContain("sig=");
        var reference = System.Text.RegularExpressions.Regex.Match(text, @"under reference ([0-9a-f]{8})\.");
        reference.Success.Should().BeTrue("the toast names the log reference the whole text is filed under: " + text);
        var filed = log.Entries.Where(e => e.Message.Contains("reference " + reference.Groups[1].Value + ":", StringComparison.Ordinal)).ToList();
        filed.Should().ContainSingle("the whole text is logged once, under the reference the toast names");
        filed[0].Message.Should().Contain("sig=REDACTED").And.NotContain(FakeSig);
        log.All.Should().Contain("sig=REDACTED").And.NotContain(FakeSig);
        log.Entries.Should().NotContain(e => e.Exception != null, "no exception object reaches the logger");
        _http.Requests.Should().BeEmpty();
    }

    /// <summary>
    /// A bundle whose upload block throws, with a fake sig= in the message, only when read under UploadLocalCsvAsync.
    /// Every other member delegates.
    /// </summary>
    private sealed class ThrowsUnderUpload : IBundleAccessor
    {
        private readonly IBundleAccessor _inner;
        public ThrowsUnderUpload(IBundleAccessor inner) => _inner = inner;
        public bool Thrown { get; private set; }

        public BundleUploadConfig? UploadConfig
        {
            get
            {
                if (new System.Diagnostics.StackTrace().ToString().Contains("UploadLocalCsvAsync", StringComparison.Ordinal))
                {
                    Thrown = true;
                    throw new InvalidOperationException("blob request failed: https://acct.blob.core.windows.net/c/b?sv=1&sig=" + FakeSig + "&se=2");
                }
                return _inner.UploadConfig;
            }
        }

        public bool IsUnlocked => _inner.IsUnlocked;
        public Tier Tier => _inner.Tier;
        public bool IsDemo => _inner.IsDemo;
        public string? ClientName => _inner.ClientName;
        public string? LicenseId => _inner.LicenseId;
        public BundleFeatures Features => _inner.Features;
        public int BuildNumber => _inner.BuildNumber;
        public BundlePortalConfig? PortalConfig => _inner.PortalConfig;
        public DateTime LicenceNowUtc => _inner.LicenceNowUtc;
        public DateTime LicenceHighWaterUtc => _inner.LicenceHighWaterUtc;
        public IReadOnlyList<LeaseCoveredInstance>? LeaseCoveredInstances => _inner.LeaseCoveredInstances;
        public string? LeaseInstallHost => _inner.LeaseInstallHost;
        public bool IsCheckPermitted(int checkId) => _inner.IsCheckPermitted(checkId);
        public string? GetText(string relativePath) => _inner.GetText(relativePath);
        public byte[]? GetBytes(string relativePath) => _inner.GetBytes(relativePath);
        public IEnumerable<string> EnumerateCorpusYamlHandles() => _inner.EnumerateCorpusYamlHandles();
        public string? ReadCorpusYaml(string handle) => _inner.ReadCorpusYaml(handle);
        public string? ReadCorpusSqlFallback(string handle) => _inner.ReadCorpusSqlFallback(handle);
        public string? TryGetReportAsset(string reportId) => _inner.TryGetReportAsset(reportId);
        public IEnumerable<string> EnumerateReportHandles() => _inner.EnumerateReportHandles();
        public event EventHandler? BundleStateChanged { add => _inner.BundleStateChanged += value; remove => _inner.BundleStateChanged -= value; }
    }

    private static readonly string SigHead = FakeSig.Substring(0, 4);
}
