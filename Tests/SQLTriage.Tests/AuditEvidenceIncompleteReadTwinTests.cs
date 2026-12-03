/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane audit-bundle-event-total (2026-10-19): the Audit Evidence HTML, its PDF twin and an
    /// estate-zip member PDF all print "Total Audit Events" from ONE formatter
    /// (<see cref="AuditEntriesRead.CountText"/>). PROVED 2026-10-16 on the live CLI: a held segment
    /// printed "Total Audit Events 0" directly above the chain statement naming the same held file.
    /// <para>
    /// The service is built exactly as ReportBundleServiceTests builds it (its BuildDeps, copied: those
    /// seams are private to that class); <see cref="ReportBundleServiceTests.PdfText"/> is reused, and it
    /// strips ALL whitespace, so PDF asserts are whitespace-free. The PDF asserts also pin that the
    /// service sets <c>AuditEvidenceBundle.AuditEventCountText</c>: the PDF's own fallback can only print
    /// a bare number or "Not measured", never "At least" or "Not known".
    /// </para>
    /// </summary>
    public class AuditEvidenceIncompleteReadTwinTests : IDisposable
    {
        static AuditEvidenceIncompleteReadTwinTests()
        {
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        }

        private readonly string _tempDir;

        public AuditEvidenceIncompleteReadTwinTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "audit-twin-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup; ignore */ }
        }

        /// <summary>Mirrors ReportBundleServiceTests.BuildDeps + NewServiceWithState, over temp files.</summary>
        private (ReportBundleService Svc, VulnerabilityAssessmentStateService VaState) NewServiceWithState(AuditLogService auditLog)
        {
            var dbPath = Path.Combine(_tempDir, "governance-history.db");
            var vaState = new VulnerabilityAssessmentStateService();
            var userSettings = new UserSettingsService(Path.Combine(_tempDir, "user-settings.json"));
            var blockingHistory = new BlockingHistoryService(
                NullLogger<BlockingHistoryService>.Instance,
                retentionDays: 30,
                dbPath: Path.Combine(_tempDir, "blocking-history.db"));
            var perfHistory = new HistoricalPerformanceService(
                NullLogger<HistoricalPerformanceService>.Instance,
                dbPath: dbPath);
            var govHistory = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance,
                retentionDays: 365,
                dbDir: _tempDir);
            var healthCheckSvc = new HealthCheckService(new NullDbConnectionFactory());
            var executiveHealth = new ExecutiveHealthService(
                healthCheckSvc, govHistory, blockingHistory, perfHistory, vaState,
                NullLogger<ExecutiveHealthService>.Instance);
            var checkRepo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance);

            var svc = new ReportBundleService(
                executiveHealth, healthCheckSvc, vaState, userSettings, checkRepo, new OwnerAssignmentStore(),
                NullLogger<ReportBundleService>.Instance, auditLog: auditLog);
            vaState.Results = new List<AssessmentResult>
            {
                new() { ThisServer = "test-server", CheckId = "VA1001", DisplayName = "VA1001 check",
                        Severity = "Warning", Message = "VA1001 finding on test-server", Status = "Failed" },
            };
            vaState.HasRun = true;
            return (svc, vaState);
        }

        private string NewAuditDir()
        {
            var dir = Path.Combine(_tempDir, "audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string[] Segments(string dir) =>
            Directory.GetFiles(dir, "audit-*.jsonl")
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();

        private static void Seed(AuditLogService svc, int n, string prefix)
        {
            for (int i = 0; i < n; i++) svc.LogConnectionAttempt($"{prefix}{i}", success: true);
            svc.Flush();
        }

        private static string Strip(string s) => Regex.Replace(s, @"\s+", "");

        private static string EstateMemberPdfText(byte[] zipBytes)
        {
            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = Assert.Single(zip.Entries);
            using var es = entry.Open();
            using var copy = new MemoryStream();
            es.CopyTo(copy);
            return ReportBundleServiceTests.PdfText(copy.ToArray());
        }

        private const string LockedReason = "it was locked by another open handle";

        [Fact]
        public async Task Html_pdf_and_estate_member_print_At_least_and_name_the_held_newest_segment()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewAuditDir();
            using (var seeder = new AuditLogService(dir, startFlushTimer: false)) Seed(seeder, 3, "early");
            // Yesterday by name: still inside the 30-day window, and it sorts before today's segment.
            File.Move(Segments(dir).Single(), Path.Combine(dir, $"audit-{DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}.jsonl"));

            using var auditLog = new AuditLogService(dir, startFlushTimer: false);
            Seed(auditLog, 2, "late");
            var newest = Segments(dir)[^1];
            var newestName = Path.GetFileName(newest);
            var (svc, _) = NewServiceWithState(auditLog);

            string expected, html, pdf, member;
            using (new FileStream(newest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                expected = auditLog.ReadEntries(DateTime.Now.AddDays(-30), DateTime.Now).CountText();
                html = await svc.PrepareAuditEvidenceHtmlAsync("test-server");
                pdf = ReportBundleServiceTests.PdfText(await svc.BuildAuditEvidencePdfAsync("test-server", watermark: false));
                member = EstateMemberPdfText(await svc.BuildAuditEvidenceEstateZipAsync(watermarkAll: false));
            }

            // Fixture guard: the older segment was read, the held one was not.
            Assert.StartsWith("At least ", expected, StringComparison.Ordinal);
            Assert.Contains($"{newestName} ({LockedReason})", expected, StringComparison.Ordinal);
            var lead = expected.Substring(0, expected.IndexOf('.') + 1);   // "At least N."

            Assert.Contains($"<th>Total Audit Events</th><td>{expected}</td>", html, StringComparison.Ordinal);

            foreach (var text in new[] { pdf, member })
            {
                Assert.Contains("TotalAuditEvents" + Strip(lead) + "1auditlogfilecouldnotberead", text);
                Assert.Contains(Strip($"{newestName} ({LockedReason})"), text);
            }
        }

        [Fact]
        public async Task With_nothing_read_every_twin_says_Not_known_never_a_zero()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewAuditDir();
            using var auditLog = new AuditLogService(dir, startFlushTimer: false);
            Seed(auditLog, 3, "srv");
            var segment = Segments(dir).Single();
            var (svc, _) = NewServiceWithState(auditLog);

            string html, pdf, member;
            using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                html = await svc.PrepareAuditEvidenceHtmlAsync("test-server");
                pdf = ReportBundleServiceTests.PdfText(await svc.BuildAuditEvidencePdfAsync("test-server", watermark: false));
                member = EstateMemberPdfText(await svc.BuildAuditEvidenceEstateZipAsync(watermarkAll: false));
            }

            Assert.Contains(
                $"<th>Total Audit Events</th><td>Not known. 1 audit log file could not be read, so its events are not counted: " +
                $"{Path.GetFileName(segment)} ({LockedReason}).</td>", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<th>Total Audit Events</th><td>0</td>", html, StringComparison.Ordinal);
            foreach (var text in new[] { pdf, member })
            {
                Assert.Contains("TotalAuditEventsNotknown.1auditlogfilecouldnotberead", text);
                Assert.DoesNotContain("TotalAuditEvents0", text);
                Assert.DoesNotContain("Atleast0", text);
            }
        }

        [Fact]
        public async Task A_complete_read_prints_the_bare_number_in_both_twins()
        {
            var dir = NewAuditDir();
            using var auditLog = new AuditLogService(dir, startFlushTimer: false);
            Seed(auditLog, 3, "srv");
            var (svc, _) = NewServiceWithState(auditLog);

            var html = await svc.PrepareAuditEvidenceHtmlAsync("test-server");
            var pdf = ReportBundleServiceTests.PdfText(await svc.BuildAuditEvidencePdfAsync("test-server", watermark: false));

            Assert.Matches(@"<th>Total Audit Events</th><td>\d[\d,]*</td>", html);
            Assert.Matches(@"TotalAuditEvents\d", pdf);
            Assert.DoesNotContain("Atleast", pdf);
            Assert.DoesNotContain("Notknown", pdf);
        }
    }
}
