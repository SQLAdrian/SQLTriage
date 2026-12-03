/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-assessment-probe-honesty, 2026-10-26: a rule the engine could not evaluate is NOT RUN, never a pass ──
//
// INVARIANTS PINNED HERE (no SQL; the real engine's ProbeError is AssessmentProbeErrorLiveTests, armed):
//   I1  no Assessment row is "Passed" unless its probe completed and the rule was evaluated. A failed, refused,
//       thrown, cancelled or never-evaluated rule is a NOT-RUN row: Status Unassessed, Severity Information, and the
//       engine's / exception's own text. Shared things: AssessmentResultClassifier.Classify / NotRunRow,
//       ComplianceScoreService.IsUnassessed.
//   I2  every count is derived from rows: AssessmentSummary.FromResults.
//   I3  the surfaces' helpers (row glyph, findings-PDF state) show a not-run row as not run.
// Each behaviour has a lane-check mutation restoring the pre-lane code (C:/temp/lanes/bundle-assessment-probe-honesty/
// builder/mutations.json).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.Management.Assessment;
using Microsoft.SqlServer.Management.Assessment.Checks;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests;

public class AssessmentResultClassifierTests
{
    // ── Fakes. ProbeError's constructors are non-public, so an IAssessmentError fake stands in for it; CheckError (public
    // ctor) is exercised for real below. ICheck is satisfied by a DispatchProxy: every member returns its default.

    public class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var rt = targetMethod?.ReturnType;
            if (rt == null || rt == typeof(void)) return null;
            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }

    private static ICheck FakeCheck() => DispatchProxy.Create<ICheck, NullProxy>();

    private sealed class FakeError : IAssessmentError
    {
        public string Message { get; init; } = "";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public IReadOnlyCollection<Exception> InnerExceptions { get; init; } = Array.Empty<Exception>();
    }

    private sealed class FakeNote : IAssessmentNote
    {
        public string Message { get; init; } = "fired";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string HelpLink { get; init; } = "https://example.invalid/help";
        public SeverityLevel Severity { get; init; }
    }

    private sealed class FakeWarning : IAssessmentWarning
    {
        public string Message { get; init; } = "requirements not met: VIEW SERVER STATE";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    }

    private sealed class FakeSuccess : IAssessmentSuccess
    {
        public string Message { get; init; } = "ok";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    }

    private sealed class FakeOther : IAssessmentResult
    {
        public string Message { get; init; } = "?";
        public ICheck Check { get; init; } = FakeCheck();
        public string TargetPath { get; init; } = "Server[@Name='SRV']";
        public SqlObjectType TargetType { get; init; } = SqlObjectType.Server;
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    }

    private const string RefusedText =
        "Check X: Probe P failed to obtain data: VIEW SERVER PERFORMANCE STATE permission was denied on object 'server', database 'master'.";

    private static AssessmentResult Row(string status) => new() { CheckId = "C", Status = status, Severity = "Warning" };

    // ── I1: the classifier ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_engine_error_is_not_run_with_the_engines_own_message_never_a_pass()
    {
        var v = AssessmentResultClassifier.Classify(new FakeError { Message = RefusedText });

        v.Outcome.Should().Be(AssessmentOutcome.NotRun, "THE DEFECT: a refused probe scored Passed through the reflection mapping");
        v.Message.Should().Be(RefusedText, "the reason is the engine's own text, alone");
        v.Severity.Should().Be("Information").And.NotBe("Error");
    }

    [Fact]
    public void A_real_CheckError_is_not_run()
    {
        var err = new CheckError(FakeCheck(), "check failed to run", SqlObjectType.Server, "Server[@Name='SRV']");

        var v = AssessmentResultClassifier.Classify(err);

        v.Outcome.Should().Be(AssessmentOutcome.NotRun);
        v.Message.Should().Be("check failed to run");
    }

    // Updated 2026-10-27 by lane assessment-low-info-recommendations-score-passed, ruling
    // as a finding"): a fired Low is a finding (was Pass), a fired Information is informational (was Pass, Severity
    // "Pass"; now Info, Severity "Information"). Medium and High are unchanged. The method keeps its name, it is cited.
    // "Information".
    [Theory]
    [InlineData(SeverityLevel.Information, "Info", "Information")]
    [InlineData(SeverityLevel.Low, "Fail", "Low")]
    [InlineData(SeverityLevel.Medium, "Fail", "Warning")]
    [InlineData(SeverityLevel.High, "Fail", "Error")]
    public void An_evaluated_note_keeps_the_pre_lane_mapping_exactly(SeverityLevel level, string outcomeName, string severity)
    {
        var v = AssessmentResultClassifier.Classify(new FakeNote { Severity = level });

        // The outcome travels as its name: AssessmentOutcome is internal and a public theory may not take it.
        v.Outcome.Should().Be(Enum.Parse<AssessmentOutcome>(outcomeName));
        v.Severity.Should().Be(severity);
        v.RawSeverity.Should().Be(level.ToString());
        v.HelpLink.Should().Be("https://example.invalid/help");
    }

    [Fact]
    public void An_engine_warning_about_its_own_process_is_not_run_with_its_message()
    {
        var v = AssessmentResultClassifier.Classify(new FakeWarning());

        v.Outcome.Should().Be(AssessmentOutcome.NotRun);
        v.Message.Should().Be("requirements not met: VIEW SERVER STATE");
    }

    [Fact]
    public void An_engine_success_is_a_pass()
    {
        AssessmentResultClassifier.Classify(new FakeSuccess()).Outcome.Should().Be(AssessmentOutcome.Pass);
    }

    [Fact]
    public void An_unrecognised_result_type_is_not_run()
    {
        var v = AssessmentResultClassifier.Classify(new FakeOther());

        v.Outcome.Should().Be(AssessmentOutcome.NotRun);
        v.Message.Should().Contain("unrecognised engine result type");
    }

    [Fact]
    public void ScoreEngineResults_writes_an_error_as_an_Unassessed_row_and_FromResults_keeps_it_out_of_passed()
    {
        var engine = new List<IAssessmentResult>
        {
            new FakeError { Message = RefusedText },
            new FakeNote { Severity = SeverityLevel.High },
            new FakeNote { Severity = SeverityLevel.Low },
        };

        var rows = SqlAssessmentService.ScoreEngineResults(
            engine, new Dictionary<string, AssessmentCheckDefinition>(), NullLogger.Instance);

        rows[0].Status.Should().Be(ComplianceScoreService.UnassessedStatus);
        rows[0].Severity.Should().Be("Information");
        rows[0].Message.Should().Be(RefusedText);
        rows[1].Status.Should().Be("Failed");
        rows[2].Status.Should().Be("Failed");

        var sum = AssessmentSummary.FromResults(rows);
        sum.TotalChecks.Should().Be(3);
        sum.PassedChecks.Should().Be(0);
        sum.FailedChecks.Should().Be(2);
        sum.NotRunChecks.Should().Be(1);
    }

    // ── I2: counts from rows ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FromResults_counts_every_row_once_and_a_not_run_row_never_as_passed_or_failed()
    {
        var rows = new List<AssessmentResult>
        {
            Row("Passed"), Row("Passed"), Row("Failed"),
            Row(ComplianceScoreService.UnassessedStatus), Row("unassessed"),
            Row("Error"),   // a legacy imported row: counted Failed, as the scope-filter recount counted it
        };

        var sum = AssessmentSummary.FromResults(rows, "why");

        sum.TotalChecks.Should().Be(6);
        sum.PassedChecks.Should().Be(2);
        sum.NotRunChecks.Should().Be(2);
        sum.FailedChecks.Should().Be(2);
        (sum.PassedChecks + sum.FailedChecks + sum.NotRunChecks).Should().Be(sum.TotalChecks);
        sum.Results.Should().BeSameAs(rows);
        sum.NotRunReason.Should().Be("why");
    }

    [Fact]
    public void ScoredPassRate_leaves_not_run_rows_out_of_the_denominator()
    {
        // Gate finding F1: the VA print cover's pass rate divided by TotalChecks, so every rule the engine could not
        // read lowered the score and could turn the cover red.
        var rows = new List<AssessmentResult>
        {
            Row("Passed"), Row("Failed"),
            Row(ComplianceScoreService.UnassessedStatus), Row(ComplianceScoreService.UnassessedStatus),
        };

        AssessmentSummary.FromResults(rows).ScoredPassRate.Should().Be(50);
        // R1 (Adrian 2026-10-27 09:54, "Hide rate when no passes"): no Pass row means no rate, never 0%.
        AssessmentSummary.FromResults(new List<AssessmentResult> { Row(ComplianceScoreService.UnassessedStatus) })
            .ScoredPassRate.Should().BeNull();
    }

    [Fact]
    public void MergeResults_counts_a_not_run_row_as_not_run_not_as_failed()
    {
        var a = new AssessmentSummary { Results = { Row("Passed"), Row(ComplianceScoreService.UnassessedStatus) } };
        a.Results[1].CheckId = "NR";

        var merged = SqlAssessmentService.MergeResults(new[] { a });

        merged.TotalChecks.Should().Be(2);
        merged.PassedChecks.Should().Be(1);
        merged.NotRunChecks.Should().Be(1);
        merged.FailedChecks.Should().Be(0, "before this lane every non-Passed merged row was counted Failed");
    }

    // ── S2: databases and the missing-index audit that did not run ─────────────────────────────────────────────────

    [Fact]
    public async Task A_database_whose_assessment_threw_is_not_run_with_a_composed_reason_never_the_exception_text()
    {
        // INV-RA (lane handled-exception-text-in-results-and-api, build round 3, judged): the fake throws text standing
        // for a driver's login reply, which is OUTSIDE text; the reason is persisted and exported with the summary, so it
        // is ForResult's user-independent text (here the house sentence and its log reference), never the reply.
        var d = await SqlAssessmentService.AssessDatabaseAsync(
            "Sales", new SemaphoreSlim(1), _ => throw new InvalidOperationException("login failed for Sales"),
            NullLogger.Instance, CancellationToken.None);

        d.NotRunReason.Should().NotContain("login failed for Sales");
        SQLTriage.Data.Services.SafeErrorText.IsHouseSentence(d.NotRunReason!).Should().BeTrue(d.NotRunReason);
        d.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task A_database_that_vanished_is_not_run()
    {
        var d = await SqlAssessmentService.AssessDatabaseAsync(
            "Gone", new SemaphoreSlim(1), _ => null, NullLogger.Instance, CancellationToken.None);

        d.NotRunReason.Should().Be(SqlAssessmentService.DatabaseVanishedReason);
    }

    [Fact]
    public async Task A_database_not_started_because_the_run_was_stopped_is_not_run()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var called = false;

        var d = await SqlAssessmentService.AssessDatabaseAsync(
            "Late", new SemaphoreSlim(1), _ => { called = true; return new List<IAssessmentResult>(); },
            NullLogger.Instance, cts.Token);

        d.NotRunReason.Should().Be(SqlAssessmentService.DatabaseStoppedReason);
        called.Should().BeFalse();
    }

    [Fact]
    public async Task A_database_that_ran_carries_its_results_and_no_reason()
    {
        var d = await SqlAssessmentService.AssessDatabaseAsync(
            "Ok", new SemaphoreSlim(1), _ => new List<IAssessmentResult> { new FakeNote { Severity = SeverityLevel.Low } },
            NullLogger.Instance, CancellationToken.None);

        d.NotRunReason.Should().BeNull();
        d.Results.Should().HaveCount(1);
    }

    [Fact]
    public void The_database_not_run_row_names_the_database_and_the_reason()
    {
        var r = SqlAssessmentService.DatabaseNotRunRow("SRV", "Sales", "login failed");

        r.Status.Should().Be(ComplianceScoreService.UnassessedStatus);
        r.Severity.Should().Be("Information");
        r.Message.Should().Contain("Sales").And.Contain("login failed");
        r.TargetName.Should().Be("Server[@Name='SRV']/Database[@Name='Sales']");
    }

    [Fact]
    public async Task A_missing_index_audit_that_could_not_read_is_a_not_run_row()
    {
        var svc = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());
        var rows = new List<AssessmentResult>();

        await svc.RunMissingIndexAuditAsync("this is not a connection string", "SRV", rows);

        rows.Should().ContainSingle();
        rows[0].Status.Should().Be(ComplianceScoreService.UnassessedStatus);
        rows[0].Message.Should().StartWith("Missing-index audit did not run: ");
        rows[0].TargetName.Should().Be("Server[@Name='SRV']");
    }

    // ── S3: the engine-failure fallback ────────────────────────────────────────────────────────────────────────────

    private static List<AssessmentCheckDefinition> Defs(params string[] ids) =>
        ids.Select(i => new AssessmentCheckDefinition { CheckId = i, DisplayName = i, TargetType = "Server", Sql = "SELECT 1" }).ToList();

    [Fact]
    public async Task With_a_ruleset_the_fallback_executes_nothing_and_reports_every_rule_not_run()
    {
        var executed = 0;
        Task<CheckExecutionResult> Run(AssessmentCheckDefinition c)
        {
            executed++;
            var r = new CheckExecutionResult { CheckId = c.CheckId, Outcome = AssessmentOutcome.Pass };
            r.Results.Add(SqlCheckExecutor.MakePassedResult(c, "SRV"));
            return Task.FromResult(r);
        }

        var rows = await SqlAssessmentService.RunFallbackAsync(
            Defs("A", "B", "C"), fromRuleset: true, "engine exploded", "SRV", Run, NullLogger.Instance);

        executed.Should().Be(0, "ruleset probes return data for a rule condition; row-count scoring is meaningless both ways");
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(r => r.Status == ComplianceScoreService.UnassessedStatus);
        rows.Should().OnlyContain(r => r.Message == "Microsoft SQL Assessment engine did not run on this server: engine exploded");
        AssessmentSummary.FromResults(rows).PassedChecks.Should().Be(0);
    }

    [Fact]
    public async Task Free_tier_a_built_in_check_that_throws_is_not_run_against_the_sql_server()
    {
        var rows = await SqlAssessmentService.RunFallbackAsync(
            Defs("SEC001"), fromRuleset: false, "", "SRV",
            _ => throw new InvalidOperationException("permission denied"), NullLogger.Instance);

        rows.Should().ContainSingle();
        rows[0].Status.Should().Be(ComplianceScoreService.UnassessedStatus);
        // INV-RA (lane handled-exception-text-in-results-and-api): the row is exported (SQL Assessment CSV), so it carries
        // SafeErrorText.ForResult's text, never the exception's.
        rows[0].Message.Should().StartWith("Check error: ");
        SafeErrorText.IsHouseSentence(rows[0].Message.Substring("Check error: ".Length)).Should().BeTrue(rows[0].Message);
        rows[0].Message.Should().NotContain("permission denied");
        rows[0].TargetName.Should().Be("SRV", "the target is the SQL server, not this machine");
    }

    [Fact]
    public void An_executor_result_is_not_a_pass_until_the_reader_completes()
    {
        new CheckExecutionResult().Outcome.Should().NotBe(AssessmentOutcome.Pass);
        new CheckExecutionResult().Outcome.Should().Be(AssessmentOutcome.NotRun);
    }

    [Fact]
    public void The_built_in_checks_no_longer_carry_SEC004_and_execute_nothing_but_sql()
    {
        var svc = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        var (checks, _, fromRuleset) = svc.GetCheckDefinitions();

        fromRuleset.Should().BeFalse();
        checks.Should().NotContain(c => c.CheckId == "SEC004", "SERVICE_NAME() LIKE '%SYSTEM%' can never fire: a permanent false pass");
        checks.Should().OnlyContain(c => c.ImplementationType == "Sql");
    }

    [Fact]
    public void A_ruleset_probe_with_no_query_yields_no_executable_check()
    {
        const string ruleset = """
            { "rules": [
                { "id": "R1", "itemType": "definition", "probes": ["P1"] },
                { "id": "R2", "itemType": "definition", "probes": ["P2"] } ],
              "probes": {
                "P1": [ { "type": "SQL", "implementation": { "query": "SELECT 1" } } ],
                "P2": [ { "type": "PowerShell", "implementation": { "powerShell": "Get-Item ." } } ] } }
            """;
        var svc = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
            bundle: new FakeBundleAccessor().PutFile("Config/ruleset.json", ruleset));

        var (checks, byId, fromRuleset) = svc.GetCheckDefinitions();

        fromRuleset.Should().BeTrue();
        byId["R1"].ImplementationType.Should().Be("Sql");
        byId["R2"].ImplementationType.Should().Be("Info");
        checks.Should().HaveCount(2);
    }

    // ── I3: the surfaces' helpers ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_not_run_row_shows_as_not_run_in_the_table_and_as_cannot_see_in_the_findings_pdf()
    {
        var nr = AssessmentResultClassifier.NotRunRow("C", "C", "probe refused", "Server[@Name='SRV']", "Server");

        AssessmentResultClassifier.StatusGlyph(nr).Should().Be("not run");
        AssessmentResultClassifier.StatusGlyph(Row("Passed")).Should().Be("✓");
        AssessmentResultClassifier.StatusGlyph(Row("Failed")).Should().Be("✗");

        var (state, cannotSee) = AssessmentResultClassifier.FindingStateFor(nr);
        state.Should().NotBe(FindingState.Fail, "before this lane a not-Passed row printed as a Finding");
        state.Should().NotBe(FindingState.Pass);
        cannotSee.Should().Be(CannotSeeState.NotRun);
        AssessmentPdf.StateLabel(new FindingRow { State = state, CannotSee = cannotSee }).Should().Be("Cannot see");

        AssessmentResultClassifier.FindingStateFor(Row("Passed")).State.Should().Be(FindingState.Pass);
        AssessmentResultClassifier.FindingStateFor(Row("Failed")).State.Should().Be(FindingState.Fail);
    }

    [Fact]
    public void The_one_not_run_predicate_is_what_the_compliance_scorecard_excludes()
    {
        var nr = AssessmentResultClassifier.NotRunRow("C", "C", "x", "t", "Server");

        ComplianceScoreService.IsUnassessed(nr).Should().BeTrue();
        ComplianceScoreService.IsUnassessedStatus(nr.Status).Should().BeTrue();
        ComplianceScoreService.IsUnassessed(Row("Passed")).Should().BeFalse();
        nr.Severity.Should().NotBe("Error", "four report sites admit a row on Severity == \"Error\"");
    }
}
