/* In the name of God, the Merciful, the Compassionate */

// ── lane assessment-low-info-recommendations-score-passed, 2026-10-27: a fired Low is a FINDING, a fired Information is
// INFORMATIONAL (listed, never scored) ──
//
// it as a finding" (Low); hub reading for Information (Adrian may overrule). R1, Adrian 2026-10-27 09:54 "Hide rate when no
//
// INVARIANTS PINNED HERE (no SQL; the real engine is AssessmentLowInfoScoringLiveTests, armed):
//   L1  ONE severity mapping: AssessmentResultClassifier.Classify. Information -> Info; Low, Medium, High, unknown -> Fail.
//   L2  ONE row bucket: AssessmentResultClassifier.BucketOf, behind every count, glyph, CSS, filter, PDF state, export and
//       the remediation script (structural guard: AssessmentResultStatusReadCensusTests).
//   L3  an informational row is never a finding and never a pass: not in Failed, not in Passed, not in a rate, not a fix.
//   R1  AssessmentSummary.HasPassRate decides whether any surface shows a rate or a Passed count.
//   R7  an old VA CSV (Status Passed + RawSeverity Low/Information) is re-bucketed at import (Restore), file untouched.
// One test per severity level through Classify, ScoreEngineResults and FromResults, and at least one surface per family:
// the page (glyph, CSS, status filter, CSV import), the PDF (state, priority split, legend, chips), the CSV and the
// remediation script, compliance (the corpus adapter never writes Info, so the scorecard never sees one).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.Management.Assessment;
using Microsoft.SqlServer.Management.Assessment.Checks;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests;

public class AssessmentLowInfoScoringTests
{
    // ── Fakes (the same shapes as AssessmentResultClassifierTests'; ICheck through its public DispatchProxy) ──────────

    internal static ICheck FakeCheck() => DispatchProxy.Create<ICheck, AssessmentResultClassifierTests.NullProxy>();

    internal sealed class Note : IAssessmentNote
    {
        public string Message { get; init; } = "fired";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string HelpLink { get; init; } = "";
        public SeverityLevel Severity { get; init; }
    }

    internal sealed class Error : IAssessmentError
    {
        public string Message { get; init; } = "Check X: Probe P failed to obtain data: permission denied";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public IReadOnlyCollection<Exception> InnerExceptions { get; init; } = Array.Empty<Exception>();
    }

    internal sealed class Success : IAssessmentSuccess
    {
        public string Message { get; init; } = "ok";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    }

    /// <summary>A level outside the four documented ones.</summary>
    internal const SeverityLevel Unknown = (SeverityLevel)99;

    /// <summary>
    /// THE fixture of R15: one High, one Medium, one Low finding, two Informational rows and one Not-run row, and no Pass
    /// row; <paramref name="withPass"/> adds one engine success. Scored through the product's own seam, then given
    /// distinct ids and messages (the fake ICheck has none).
    /// </summary>
    internal static List<AssessmentResult> FixtureRows(bool withPass)
    {
        var engine = new List<IAssessmentResult>
        {
            new Note { Severity = SeverityLevel.High, Message = "msg-high" },
            new Note { Severity = SeverityLevel.Medium, Message = "msg-medium" },
            new Note { Severity = SeverityLevel.Low, Message = "msg-low (xp_cmdshell is on)" },
            new Note { Severity = SeverityLevel.Information, Message = "msg-info-1" },
            new Note { Severity = SeverityLevel.Information, Message = "msg-info-2" },
            new Error(),
        };
        if (withPass) engine.Add(new Success { Message = "msg-pass" });

        var rows = SqlAssessmentService.ScoreEngineResults(engine, new Dictionary<string, AssessmentCheckDefinition>(), NullLogger.Instance);
        var ids = new[] { "HighRule", "MediumRule", "XpCmdShellOn", "TF174", "TF834", "RefusedRule", "PassRule" };
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].CheckId = ids[i];
            rows[i].DisplayId = ids[i];
            rows[i].DisplayName = ids[i] + " rule";
            rows[i].Category = i % 2 == 0 ? "Security" : "Performance";
            rows[i].ThisServer = "SRV";
        }
        return rows;
    }

    // ── L1: one test per severity level, through Classify ──────────────────────────────────────────────────────────

    [Fact]
    public void Information_is_informational_never_a_pass_and_never_a_finding()
    {
        var v = AssessmentResultClassifier.Classify(new Note { Severity = SeverityLevel.Information });
        v.Outcome.Should().Be(AssessmentOutcome.Info, "a fired Information is a note from Microsoft, listed but not scored");
        v.Severity.Should().Be("Information", "WORDING W12: the badge no longer reads \"Pass\"");
        v.RawSeverity.Should().Be("Information");
        AssessmentResultClassifier.StatusFor(v.Outcome).Should().Be(AssessmentResultClassifier.InfoStatus).And.Be("Info");
    }

    [Fact]
    public void Low_is_a_finding()
    {
        var v = AssessmentResultClassifier.Classify(new Note { Severity = SeverityLevel.Low });
        v.Outcome.Should().Be(AssessmentOutcome.Fail, "THE DEFECT: a fired Low (XpCmdShellOn, xp_cmdshell on) scored Passed");
        v.Severity.Should().Be("Low", "decision 1740 (Adrian): a fired Low reads Low, not the informational row's word");
        AssessmentResultClassifier.StatusFor(v.Outcome).Should().Be("Failed");
    }

    [Fact]
    public void Medium_is_a_finding()
    {
        var v = AssessmentResultClassifier.Classify(new Note { Severity = SeverityLevel.Medium });
        v.Outcome.Should().Be(AssessmentOutcome.Fail);
        v.Severity.Should().Be("Warning");
    }

    [Fact]
    public void High_is_a_finding()
    {
        var v = AssessmentResultClassifier.Classify(new Note { Severity = SeverityLevel.High });
        v.Outcome.Should().Be(AssessmentOutcome.Fail);
        v.Severity.Should().Be("Error");
    }

    [Fact]
    public void An_unknown_level_is_a_finding()
    {
        var v = AssessmentResultClassifier.Classify(new Note { Severity = Unknown });
        v.Outcome.Should().Be(AssessmentOutcome.Fail, "a rule that fired at a level we cannot rank is never a pass");
        v.Severity.Should().Be("Warning");
    }

    [Fact]
    public void An_engine_success_is_a_pass_with_an_empty_raw_severity()
    {
        var v = AssessmentResultClassifier.Classify(new Success());
        v.Outcome.Should().Be(AssessmentOutcome.Pass);
        v.Severity.Should().Be("Pass");
        v.RawSeverity.Should().BeEmpty("R7: a success can never be mistaken for a pre-lane informational row at import");
    }

    // ── L2/L3/R1: through the seam and the one count ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ScoreEngineResults_and_FromResults_put_each_level_in_its_bucket_and_withhold_the_rate_with_no_pass()
    {
        var rows = FixtureRows(withPass: false);
        rows.Select(r => r.Status).Should().Equal("Failed", "Failed", "Failed", "Info", "Info", ComplianceScoreService.UnassessedStatus);
        rows.Select(AssessmentResultClassifier.BucketOf).Should().Equal(
            AssessmentBucket.Finding, AssessmentBucket.Finding, AssessmentBucket.Finding,
            AssessmentBucket.Info, AssessmentBucket.Info, AssessmentBucket.NotRun);

        var sum = AssessmentSummary.FromResults(rows);
        sum.TotalChecks.Should().Be(6);
        sum.PassedChecks.Should().Be(0);
        sum.FailedChecks.Should().Be(3, "L3: the two informational rows are not findings");
        sum.InformationalChecks.Should().Be(2);
        sum.NotRunChecks.Should().Be(1);
        (sum.PassedChecks + sum.FailedChecks + sum.InformationalChecks + sum.NotRunChecks).Should().Be(sum.TotalChecks);
        sum.HasPassRate.Should().BeFalse("R1: no Pass row in the run");
        sum.ScoredPassRate.Should().BeNull("R1: never 0% for nothing scored");
    }

    [Fact]
    public void With_one_pass_the_rate_is_pass_over_pass_plus_findings()
    {
        var sum = AssessmentSummary.FromResults(FixtureRows(withPass: true));
        sum.PassedChecks.Should().Be(1);
        sum.FailedChecks.Should().Be(3);
        sum.InformationalChecks.Should().Be(2);
        sum.HasPassRate.Should().BeTrue();
        sum.ScoredPassRate.Should().Be(25, "1 / (1 + 3): informational and not-run rows are out of the denominator");
    }

    [Fact]
    public void MergeResults_keeps_informational_rows_out_of_failed()
    {
        var merged = SqlAssessmentService.MergeResults(new[] { AssessmentSummary.FromResults(FixtureRows(withPass: false)) });
        merged.InformationalChecks.Should().Be(2);
        merged.FailedChecks.Should().Be(3);
    }

    // ── Page family: glyph, CSS, status filter (the page calls these; the census proves it reads no Status itself) ──

    [Fact]
    public void The_page_helpers_show_an_informational_row_as_info_and_a_low_finding_as_a_finding()
    {
        var rows = FixtureRows(withPass: true);
        var low = rows.Single(r => r.CheckId == "XpCmdShellOn");
        var info = rows.Single(r => r.CheckId == "TF174");
        var pass = rows.Single(r => r.CheckId == "PassRule");

        AssessmentResultClassifier.StatusGlyph(low).Should().Be("✗");
        AssessmentResultClassifier.StatusGlyph(info).Should().Be(AssessmentResultClassifier.InfoGlyph).And.Be("info");
        AssessmentResultClassifier.StatusGlyph(pass).Should().Be("✓");
        AssessmentResultClassifier.StatusCss(low).Should().Be("failed");
        AssessmentResultClassifier.StatusCss(info).Should().Be("info", "the existing .status-badge.info style: a note, not a pass");
        AssessmentResultClassifier.StatusCss(pass).Should().Be("passed");
        AssessmentResultClassifier.IsFinding(low).Should().BeTrue();
        AssessmentResultClassifier.IsFinding(info).Should().BeFalse("L3: an informational row is never a fix or a severity card");

        rows.Where(r => AssessmentResultClassifier.MatchesStatusFilter(r, "Failed")).Select(r => r.CheckId)
            .Should().BeEquivalentTo("HighRule", "MediumRule", "XpCmdShellOn");
        rows.Where(r => AssessmentResultClassifier.MatchesStatusFilter(r, AssessmentResultClassifier.InfoStatus)).Select(r => r.CheckId)
            .Should().BeEquivalentTo("TF174", "TF834");
        rows.Where(r => AssessmentResultClassifier.MatchesStatusFilter(r, "Passed")).Select(r => r.CheckId)
            .Should().BeEquivalentTo("PassRule");
    }

    // ── L5 (fix round 1, decision 1740): a fired Low reads "Low" on every VA severity surface, through ONE mapping ──

    [Fact]
    public void A_fired_low_reads_Low_and_ranks_with_medium_on_every_severity_surface()
    {
        var rows = FixtureRows(withPass: false);
        var low = rows.Single(r => r.CheckId == "XpCmdShellOn");
        low.Severity.Should().Be(AssessmentResultClassifier.LowSeverity).And.Be("Low");
        rows.Where(r => r.CheckId.StartsWith("TF", StringComparison.Ordinal)).Select(r => r.Severity)
            .Should().OnlyContain(s => s == "Information", "an informational row keeps its word");

        var d = AssessmentResultClassifier.SeverityDisplayOf(low.Severity);
        d.Filter.Should().Be("Low", "the page filters on an exact Severity match (W22 option value)");
        d.CardLabel.Should().Be("Low", "W21, APPROVED");
        d.CardCss.Should().Be("info", "the pre-lane Low card's existing blue class");
        d.BadgeCss.Should().Be("severity-low", "an EXISTING badge class (app.css .severity-badge.severity-low), no new colour");
        d.Rank.Should().Be(AssessmentPdf.SevRank("Low"));
        var ranks = new[] { "Error", "Warning", "Low", "Information" }.Select(s => AssessmentResultClassifier.SeverityDisplayOf(s).Rank).ToList();
        ranks.Should().BeInAscendingOrder("the cards sort Error, Warning, Low, then a fallback Information finding");
        ranks.Distinct().Should().HaveCount(4);

        // The Findings PDF: Low is a Low Priority finding (with Medium), in an existing colour.
        (AssessmentPdf.SevRank("Low") > 1).Should().BeTrue("Low Priority");
        AssessmentPdf.Sev("Low", cb: false).Should().Be(AssessmentPdf.Info);

        // The remediation script's section.
        AssessmentResultClassifier.BandOf("Low").Should().Be(AssessmentResultClassifier.SeverityBand.Low);
        AssessmentResultClassifier.BandOf("Information").Should().Be(AssessmentResultClassifier.SeverityBand.Low);
        AssessmentResultClassifier.BandOf("Warning").Should().Be(AssessmentResultClassifier.SeverityBand.Medium);
        AssessmentResultClassifier.BandOf("Error").Should().Be(AssessmentResultClassifier.SeverityBand.High);
        var script = Service().GenerateRemediationScript(AssessmentSummary.FromResults(rows));
        var lowSection = script.IndexOf("-- LOW SEVERITY", StringComparison.Ordinal);
        lowSection.Should().BeGreaterThan(0);
        script.IndexOf("msg-low", StringComparison.Ordinal).Should().BeGreaterThan(lowSection, "the Low finding is in the LOW SEVERITY section");
        // Fix round 2 (gate G1; decision 2026-10-28-0215 answer 1): a fired Low is a finding with a fix, so its section is
        // "SUGGESTED FIXES" and no section title in a client script calls a finding section informational.
        script.Should().Contain("-- LOW SEVERITY — SUGGESTED FIXES");
        script.Should().NotContain("SEVERITY — INFORMATIONAL");
    }

    // ── PDF family ───────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_pdf_state_of_an_informational_row_is_info_out_of_the_open_findings_and_the_rate()
    {
        var rows = FixtureRows(withPass: false);
        var findingRows = rows.Select(r =>
        {
            var (state, cannotSee) = AssessmentResultClassifier.FindingStateFor(r);
            return new FindingRow { State = state, CannotSee = cannotSee, Name = r.DisplayName, Severity = r.Severity };
        }).ToList();

        findingRows.Select(f => f.State).Should().Equal(
            FindingState.Fail, FindingState.Fail, FindingState.Fail, FindingState.Info, FindingState.Info, FindingState.Warn);
        AssessmentPdf.StateLabel(findingRows[3]).Should().Be("Info");
        AssessmentPdf.StateLabel(findingRows[2]).Should().Be("Finding");

        AssessmentPdf.OpenPriority(findingRows).Should().Be((1, 2), "High (Error) is high priority; Medium and Low are low; Info and not-run are not open");
        AssessmentPdf.SevRank("Error").Should().Be(AssessmentPdf.SevRank("High"));
        AssessmentPdf.Sev("Error", cb: false).Should().Be(AssessmentPdf.Fail(false));
    }

    [Fact]
    public void The_findings_legend_and_chips_carry_no_passed_count_when_the_rate_is_withheld()
    {
        var noPass = AssessmentSummary.FromResults(FixtureRows(withPass: false));
        var withPass = AssessmentSummary.FromResults(FixtureRows(withPass: true));

        AssessmentPdf.FindingsLegend(1, 2, 0, 0, showRate: false, cb: false).Select(l => l.Label)
            .Should().Equal("1 High Priority", "2 Low Priority");
        AssessmentPdf.FindingsLegend(1, 2, 1, 0, showRate: true, cb: false).Select(l => l.Label)
            .Should().Equal("1 High Priority", "2 Low Priority", "1 Passed Checks");

        AssessmentResultClassifier.VaStatChips(noPass, 1, cb: false).Select(c => c.Label)
            .Should().Equal("TOTAL CHECKS", "FINDINGS", "INFORMATIONAL", "NOT RUN", "SERVERS ASSESSED");
        AssessmentResultClassifier.VaStatChips(withPass, 1, cb: false).Select(c => c.Label)
            .Should().Equal("TOTAL CHECKS", "PASSED", "FINDINGS", "INFORMATIONAL", "NOT RUN", "SERVERS ASSESSED");
        AssessmentResultClassifier.VaStatChips(noPass, 1, cb: false).Single(c => c.Label == "INFORMATIONAL").Value.Should().Be("2");

        AssessmentResultClassifier.InformationalNote(2).Should().Be("2 informational notes from Microsoft are listed but not scored.");
        AssessmentResultClassifier.InformationalNote(0).Should().BeEmpty();
        // Fix round 2 (gate G5; decision 2026-10-28-0215 answer 2): one row reads in the singular.
        AssessmentResultClassifier.InformationalNote(1).Should().Be("1 informational note from Microsoft is listed but not scored.");
    }

    // ── Export family: the VA CSV and the remediation script ─────────────────────────────────────────────────────────

    private static SqlAssessmentService Service() => new(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
        bundle: new FakeBundleAccessor().SetLocked());

    [Fact]
    public void The_csv_writes_the_Info_token_and_the_remediation_script_lists_the_low_finding_but_no_informational_row()
    {
        var svc = Service();
        var sum = AssessmentSummary.FromResults(FixtureRows(withPass: false));

        var csv = svc.ExportToCsv(sum);
        var tf174 = csv.Split('\n').Single(l => l.StartsWith("\"TF174\"", StringComparison.Ordinal));
        tf174.Should().Contain(",\"Info\",", "WORDING W9: the CSV Status value of an informational row");
        csv.Split('\n').Single(l => l.StartsWith("\"XpCmdShellOn\"", StringComparison.Ordinal)).Should().Contain(",\"Failed\",");

        var script = svc.GenerateRemediationScript(sum);
        script.Should().Contain("msg-low (xp_cmdshell is on)", "a Low finding is a fix to make");
        script.Should().Contain("msg-high").And.Contain("msg-medium");
        script.Should().NotContain("msg-info-1", "L3: an informational row is never listed as a fix").And.NotContain("msg-info-2");
    }

    // ── R7: an old CSV is re-bucketed at import, through the page's own ParseCsvFile ─────────────────────────────────

    private static AssessmentResult Legacy(string id, string status, string severity, string raw) => new()
    {
        CheckId = id, DisplayId = id, DisplayName = id, Message = "m-" + id, Severity = severity, RawSeverity = raw,
        Status = status, TargetName = "Server[@Name='SRV']", TargetType = "Server", ThisServer = "SRV",
    };

    [Fact]
    public void Restore_rebuckets_a_pre_lane_low_and_information_row_and_leaves_every_other_row()
    {
        var low = AssessmentResultClassifier.Restore(Legacy("L", "Passed", "Information", "Low"));
        low.Status.Should().Be("Failed");
        low.Severity.Should().Be("Low", "L5: a re-bucketed Low reads Low");
        // A missing-index row (always Failed + RawSeverity Low) from an older file reads Low too; Medium is left alone.
        AssessmentResultClassifier.Restore(Legacy("MI", "Failed", "Information", "Low")).Severity.Should().Be("Low");
        AssessmentResultClassifier.Restore(Legacy("MI2", "Failed", "Warning", "Medium")).Severity.Should().Be("Warning");
        var info = AssessmentResultClassifier.Restore(Legacy("I", "Passed", "Pass", "Information"));
        info.Status.Should().Be("Info");
        info.Severity.Should().Be("Information");
        AssessmentResultClassifier.Restore(Legacy("F", "Passed", "Pass", "")).Status.Should().Be("Passed", "a fallback pass or a success");
        AssessmentResultClassifier.Restore(Legacy("M", "Failed", "Warning", "Medium")).Status.Should().Be("Failed");
        AssessmentResultClassifier.Restore(Legacy("N", ComplianceScoreService.UnassessedStatus, "Information", "")).Status
            .Should().Be(ComplianceScoreService.UnassessedStatus);
    }

    [Fact]
    public void A_pre_lane_csv_imports_with_todays_scoring_and_the_file_is_untouched()
    {
        var old = new AssessmentSummary
        {
            Results =
            {
                Legacy("XpCmdShellOn", "Passed", "Information", "Low"),
                Legacy("TF174", "Passed", "Pass", "Information"),
                Legacy("FallbackOk", "Passed", "Pass", ""),
                Legacy("LatestCU", "Failed", "Warning", "Medium"),
            },
        };
        var path = Path.Combine(Path.GetTempPath(), $"VulnerabilityAssessment_lowinfo_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(path, Service().ExportToCsv(old));
            var before = File.ReadAllText(path);

            var parse = typeof(SQLTriage.Pages.VulnerabilityAssessment).GetMethod("ParseCsvFile", BindingFlags.NonPublic | BindingFlags.Static);
            parse.Should().NotBeNull("the VA page's one CSV import (single and multi-file) is ParseCsvFile");
            var (rows, error) = ((List<AssessmentResult> Rows, string? Error))parse!.Invoke(null, new object[] { path })!;

            error.Should().BeNull();
            rows.Single(r => r.CheckId == "XpCmdShellOn").Status.Should().Be("Failed", "R7: an old Low row is a finding today");
            rows.Single(r => r.CheckId == "XpCmdShellOn").Severity.Should().Be("Low", "L5: and it reads Low");
            rows.Single(r => r.CheckId == "TF174").Status.Should().Be("Info");
            rows.Single(r => r.CheckId == "TF174").Severity.Should().Be("Information");
            rows.Single(r => r.CheckId == "FallbackOk").Status.Should().Be("Passed");
            rows.Single(r => r.CheckId == "LatestCU").Status.Should().Be("Failed");
            var sum = AssessmentSummary.FromResults(rows);
            (sum.PassedChecks, sum.FailedChecks, sum.InformationalChecks).Should().Be((1, 2, 1));

            File.ReadAllText(path).Should().Be(before, "the file on disk is untouched");
        }
        finally
        {
            try { File.Delete(path); } catch { /* temp file */ }
        }
    }

    // ── Compliance family: L3 holds there by construction ───────────────────────────────────────────────────────────

    [Fact]
    public void The_corpus_adapter_never_writes_the_Info_token_so_no_compliance_control_can_see_one()
    {
        // R2: the compliance scorecard, board and map are fed corpus rows adapted by ComplianceScoreService.StatusFor
        // (ComplianceBoard.ToAssessmentResult, ComplianceMap.ToAssessmentResult, ReportBundleService.CorpusToAssessment).
        // A VA row never reaches them, and the adapter never writes Info, so an informational row can never fail a control.
        foreach (var verdict in new string?[] { null, "PASS", "FAIL", "WARN", "INFO", "SKIP" })
            foreach (var passed in new[] { true, false })
            {
                var status = ComplianceScoreService.StatusFor(new CheckResult
                {
                    CheckId = "SQLT-TEST-00001", Passed = passed, Verdict = verdict, Severity = "Medium", Message = "",
                });
                status.Should().NotBe(AssessmentResultClassifier.InfoStatus, $"verdict={verdict ?? "null"} passed={passed}");
            }
    }
}
