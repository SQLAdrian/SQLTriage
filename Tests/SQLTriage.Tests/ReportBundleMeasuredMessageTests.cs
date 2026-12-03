/* In the name of God, the Merciful, the Compassionate */

// Lane report-bundles-preserve-measured-message-and-offenders (2026-10-23), the HTML bundles (community):
//   I-2 a corpus row shows the server's MEASURED message; the check's Description (Intent) only when that is blank,
//       or on the business surface that deliberately shows it (Executive Summary: BusinessImpact -> Intent -> Message).
//   I-3 the offending objects ride through CorpusToAssessment -> ToBundleFinding / BuildRiskRow and render through
//       OffenderLines inside the existing cell, escaped; estate rows prefix the server.
// The PDF twins (DBA Handoff, Executive Summary, Risk Register) are Gated/ReportBundleMeasuredMessagePdfTests.
// Every assertion drives the REAL ReportBundleService over a real CheckRepositoryService and the REAL
// CheckExecutionService.GetResults, whose hot cache is seeded the way WarnRawPassedSweepTests seeds it.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class ReportBundleMeasuredMessageTests : IDisposable
    {
        internal const string CheckId = "ZZ-RBM-AUTOSHRINK";
        internal const string M = "Measured: 2 databases have auto-shrink enabled.";
        internal const string D = "Intent: auto-shrink fragments indexes; this paragraph documents the check.";
        internal const string B = "Shrinking and regrowing files slows every query on these databases.";
        internal const string ErrText = "Login failed for user 'probe'.";

        private readonly string _tempDir;

        public ReportBundleMeasuredMessageTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rbm-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup; ignore */ }
        }

        internal static FindingObject Obj(string db, string reason = "auto-shrink is on") =>
            new(db, "", "", "database", "1", null, reason);

        internal static SqlCheck Corpus(string id = CheckId, string? businessImpact = B) => new()
        {
            Id = id, Name = "Auto shrink", Category = "Configuration", Severity = "High",
            Description = D, BusinessImpact = businessImpact,
        };

        internal static CheckResult Failing(string server, params FindingObject[] offenders) => new()
        {
            CheckId = CheckId, CheckName = "Auto shrink", Category = "Configuration", Severity = "High",
            InstanceName = server, Passed = false, Message = M, Description = D,
            Offenders = offenders.Length == 0 ? null : offenders,
            OffendersTotal = offenders.Length == 0 ? null : offenders.Length,
        };

        /// <summary>A result that could not RUN: ErrorMessage set, so StatusFor is Unassessed.</summary>
        internal static CheckResult Unassessed(string server) => new()
        {
            CheckId = CheckId, CheckName = "Auto shrink", Category = "Configuration", Severity = "High",
            InstanceName = server, Passed = false, Message = ErrText, ErrorMessage = ErrText, Description = D,
        };

        /// <summary>The real CheckExecutionService.GetResults over a seeded hot cache (no disk, no seats).</summary>
        internal static CheckExecutionService Executor(Dictionary<string, List<CheckResult>> byServer)
        {
            var svc = (CheckExecutionService)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(CheckExecutionService));
            var field = typeof(CheckExecutionService).GetField("_resultsByInstance",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            field.SetValue(svc, new ConcurrentDictionary<string, List<CheckResult>>(byServer, StringComparer.OrdinalIgnoreCase));
            return svc;
        }

        internal (ReportBundleService Svc, VulnerabilityAssessmentStateService Va) Service(
            Dictionary<string, List<CheckResult>> byServer, params SqlCheck[] checks)
        {
            var dbPath = Path.Combine(_tempDir, "governance-history.db");
            var vaState = new VulnerabilityAssessmentStateService();
            var userSettings = new UserSettingsService(Path.Combine(_tempDir, "user-settings.json"));
            var blockingHistory = new BlockingHistoryService(
                NullLogger<BlockingHistoryService>.Instance, retentionDays: 30,
                dbPath: Path.Combine(_tempDir, "blocking-history.db"));
            var perfHistory = new HistoricalPerformanceService(
                NullLogger<HistoricalPerformanceService>.Instance, dbPath: dbPath);
            var govHistory = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance, retentionDays: 365, dbDir: _tempDir);
            var healthCheckSvc = new HealthCheckService(new NullDbConnectionFactory());
            var executiveHealth = new ExecutiveHealthService(
                healthCheckSvc, govHistory, blockingHistory, perfHistory, vaState,
                NullLogger<ExecutiveHealthService>.Instance);
            var checkRepo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance);
            foreach (var c in checks) checkRepo.AddCheck(c);

            var svc = new ReportBundleService(
                executiveHealth, healthCheckSvc, vaState, userSettings, checkRepo,
                new OwnerAssignmentStore(), NullLogger<ReportBundleService>.Instance,
                auditLog: null, checkExecution: Executor(byServer));
            return (svc, vaState);
        }

        private static Dictionary<string, List<CheckResult>> One(string server, params CheckResult[] rows) =>
            new(StringComparer.OrdinalIgnoreCase) { [server] = rows.ToList() };

        /// <summary>The single &lt;tr&gt; of a table that names <paramref name="id"/>.</summary>
        internal static string RowOf(string html, string id, int nth = 0)
        {
            var rows = html.Split("<tr>").Where(r => r.Contains($"<td>{id}</td>")).ToList();
            Assert.True(rows.Count > nth, $"no row {nth} for {id} in the HTML");
            var row = rows[nth];
            return "<tr>" + row.Substring(0, row.IndexOf("</tr>", StringComparison.Ordinal) + "</tr>".Length);
        }

        // ── DBA Handoff Package (technical): the measured sentence and both offenders, not the Intent ───────────

        [Fact]
        public async Task Dba_handoff_html_shows_the_measured_message_and_both_offenders_not_the_intent()
        {
            var (svc, _) = Service(One("SRV-A", Failing("SRV-A", Obj("SalesDb"), Obj("HrDb"))), Corpus());

            var html = await svc.PrepareDbaHandoffHtmlAsync("SRV-A");
            var row = RowOf(html, CheckId);

            Assert.Equal(
                $"<tr><td>{CheckId}</td><td class=\"sev sev-high\">High</td><td>Failed</td><td>Auto shrink</td><td>Configuration</td><td>Corpus</td>"
                + $"<td>{M}<ul class=\"rb-offenders\"><li>{Obj("SalesDb")}</li><li>{Obj("HrDb")}</li></ul></td></tr>",
                row);
            Assert.DoesNotContain(D, html);
        }

        [Fact]
        public async Task Dba_handoff_html_falls_back_to_the_intent_only_when_the_measured_message_is_blank()
        {
            var r = Failing("SRV-A");
            r.Message = "";
            var (svc, _) = Service(One("SRV-A", r), Corpus());

            var row = RowOf(await svc.PrepareDbaHandoffHtmlAsync("SRV-A"), CheckId);
            Assert.Contains(D, row);
        }

        [Fact]
        public async Task Offender_lines_are_html_escaped()
        {
            var evil = new FindingObject("<b>x</b>", "", "", "database", "1", null, "a \"quoted\" & <i>reason</i>");
            var (svc, _) = Service(One("SRV-A", Failing("SRV-A", evil)), Corpus());

            var dba = RowOf(await svc.PrepareDbaHandoffHtmlAsync("SRV-A"), CheckId);
            var risk = RowOf(await svc.PrepareRiskRegisterHtmlAsync("SRV-A", false, false, "op"), CheckId);

            foreach (var row in new[] { dba, risk })
            {
                Assert.DoesNotContain("<b>x</b>", row);
                Assert.DoesNotContain("<i>reason</i>", row);
                Assert.Contains("&lt;b&gt;x&lt;/b&gt;", row);
                Assert.Contains("&quot;quoted&quot; &amp; &lt;i&gt;reason&lt;/i&gt;", row);
            }
        }

        [Fact]
        public async Task More_than_five_offenders_show_five_and_the_true_remainder()
        {
            var r = Failing("SRV-A", Enumerable.Range(1, 6).Select(i => Obj("Db" + i)).ToArray());
            r.OffendersTotal = 40;
            var (svc, _) = Service(One("SRV-A", r), Corpus());

            var row = RowOf(await svc.PrepareDbaHandoffHtmlAsync("SRV-A"), CheckId);
            Assert.Equal(6, row.Split("<li>").Length - 1);   // five offender lines, then the "and N more" line
            Assert.Contains("<li>and 35 more</li>", row);
            Assert.DoesNotContain(Obj("Db6").ToString(), row);
        }

        // ── Executive Summary (business): unchanged, BusinessImpact -> Intent -> Message ─────────────────────

        [Fact]
        public async Task Executive_summary_html_still_shows_the_business_impact_then_the_intent()
        {
            var (svc, _) = Service(One("SRV-A", Failing("SRV-A", Obj("SalesDb"))), Corpus());
            var html = await svc.PrepareExecutiveSummaryHtmlAsync("SRV-A");
            Assert.Contains(B, html);
            Assert.DoesNotContain(M, html);
            Assert.DoesNotContain(Obj("SalesDb").ToString(), html);   // not an offender surface

            var (noImpact, _) = Service(One("SRV-A", Failing("SRV-A")), Corpus(businessImpact: null));
            var html2 = await noImpact.PrepareExecutiveSummaryHtmlAsync("SRV-A");
            Assert.Contains(D, html2);
            Assert.DoesNotContain(M, html2);
        }

        /// <summary>C2 (m4): an unassessed row has no Intent, so the business fallback reaches its own error text.</summary>
        [Fact]
        public async Task Executive_summary_html_shows_an_unassessed_rows_own_message_not_the_description()
        {
            var (svc, _) = Service(One("SRV-A", Unassessed("SRV-A")), Corpus());
            var html = await svc.PrepareExecutiveSummaryHtmlAsync("SRV-A");

            Assert.Contains("Could not run", html);
            Assert.Contains(ErrText, html);   // EscapeHtml leaves an apostrophe as it is
            Assert.DoesNotContain(D, html);
        }

        // ── Risk Register (single server and estate) ───────────────────────────────────────────────────────

        [Fact]
        public async Task Risk_register_html_carries_the_offender_lines_in_the_impact_cell()
        {
            var (svc, _) = Service(One("SRV-A", Failing("SRV-A", Obj("SalesDb"), Obj("HrDb"))), Corpus());

            var row = RowOf(await svc.PrepareRiskRegisterHtmlAsync("SRV-A", false, false, "op"), CheckId);
            Assert.Contains(B, row);
            Assert.EndsWith($"<ul class=\"rb-offenders\"><li>{Obj("SalesDb")}</li><li>{Obj("HrDb")}</li></ul></td></tr>", row);
            Assert.DoesNotContain("[SRV-A]", row);   // a single-server register does not prefix
        }

        [Fact]
        public async Task Risk_acknowledgement_html_carries_the_offender_lines_too()
        {
            var (svc, _) = Service(One("SRV-A", Failing("SRV-A", Obj("SalesDb"))), Corpus());
            var row = RowOf(await svc.PrepareRiskRegisterHtmlAsync("SRV-A", true, true, "op"), CheckId);
            Assert.Contains($"<li>{Obj("SalesDb")}</li>", row);
        }

        [Fact]
        public async Task Estate_risk_register_row_merges_every_assessed_servers_offenders_with_a_server_prefix()
        {
            var byServer = new Dictionary<string, List<CheckResult>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ZZ-RBM-SRV1"] = new() { Failing("ZZ-RBM-SRV1", Obj("SalesDb")) },
                ["ZZ-RBM-SRV2"] = new() { Failing("ZZ-RBM-SRV2", Obj("HrDb"), Obj("OpsDb")) },
                // An errored run on a third server told us nothing about its objects and contributes none.
                ["ZZ-RBM-SRV3"] = new() { Unassessed("ZZ-RBM-SRV3") },
            };
            var (svc, _) = Service(byServer, Corpus());

            var row = RowOf(await svc.PrepareRiskRegisterHtmlAsync(null, false, false, "op"), CheckId);
            Assert.Contains($"<li>[ZZ-RBM-SRV1] {Obj("SalesDb")}</li>", row);
            Assert.Contains($"<li>[ZZ-RBM-SRV2] {Obj("HrDb")}</li>", row);
            Assert.Contains($"<li>[ZZ-RBM-SRV2] {Obj("OpsDb")}</li>", row);
            Assert.DoesNotContain("ZZ-RBM-SRV3]", row);
            Assert.DoesNotContain("more</li>", row);

            // The bundle row the estate roll-up builds carries the same merged list (the Risk Register reads it).
            var bundle = svc.GetRiskRegister(null);
            var rr = Assert.Single(bundle.Rows, r => r.Id == CheckId);
            Assert.Equal(3, rr.OffendersTotal);
            Assert.Equal(new[] { "ZZ-RBM-SRV1", "ZZ-RBM-SRV2", "ZZ-RBM-SRV2" }, rr.Offenders!.Select(o => o.Server));
        }

        // ── Microsoft VA rows (Audit Evidence) keep their text exactly (C11) ──────────────────────────────

        [Fact]
        public async Task A_va_row_whose_id_resolves_in_the_corpus_keeps_its_pre_lane_text()
        {
            var corpus = Corpus("SQLT-ZZ-RBM-VA");
            corpus.LegacyIds.Add("VA9901");
            var (svc, va) = Service(new Dictionary<string, List<CheckResult>>(), corpus);
            va.Results = new List<AssessmentResult>
            {
                new AssessmentResult { CheckId = "VA9901", DisplayName = "VA rule", Message = "VA measured text", Severity = "High",
                        Category = "Configuration", ThisServer = "SRV-A", Status = "Failed" },
            };
            va.HasRun = true;

            var html = await svc.PrepareAuditEvidenceHtmlAsync("SRV-A");
            var row = RowOf(html, "VA9901");
            Assert.Contains(D, row);                       // the Description, exactly as before this lane
            Assert.DoesNotContain("VA measured text", row);
        }
    }
}
