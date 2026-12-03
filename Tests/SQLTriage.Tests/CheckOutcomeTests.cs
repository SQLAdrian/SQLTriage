/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SQLTriage.Cli;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane framework-m5: the shared mechanism's storage rule (field plan O3b), the SQL-error -> cannot-see mapping (the AG family
/// through <see cref="SqlExceptionTestFactory"/>: no rig here has a non-readable secondary), the one FindingState classifier,
/// and every label surface reading the cannot-see words from <see cref="CannotSeeText"/>. The live reads are in
/// CheckOutcomeLiveSqlTests; the census in CheckOutcomeWriteCensusTests.
/// </summary>
public class CheckOutcomeTests
{
    private static CheckResult Fresh() => new() { CheckId = "T-1", CheckName = "t", Severity = "High", Message = "" };

    [Theory]
    [InlineData(229, CannotSeeState.NotPermitted)]
    [InlineData(230, CannotSeeState.NotPermitted)]
    [InlineData(262, CannotSeeState.NotPermitted)]
    [InlineData(297, CannotSeeState.NotPermitted)]
    [InlineData(300, CannotSeeState.NotPermitted)]
    [InlineData(916, CannotSeeState.NotPermitted)]   // H1: 916 is a permission refusal (PROVED on both rigs by the critic)
    [InlineData(18456, CannotSeeState.NotReachable)]
    [InlineData(976, CannotSeeState.NotReachable)]   // the AG not-readable family
    [InlineData(978, CannotSeeState.NotReachable)]
    [InlineData(979, CannotSeeState.NotReachable)]
    [InlineData(983, CannotSeeState.NotReachable)]
    public void Sql_error_maps_to_its_cannot_see_state(int number, CannotSeeState expected)
    {
        var ex = SqlExceptionTestFactory.Create(number, 14, 1, 1, "srv", "refused");
        Assert.True(CheckExecutionService.TryMapExpectedConditionSkip(ex, out var reason, out var state));
        Assert.Equal(expected, state);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData(1222)]   // lock timeout: ERROR, unchanged
    [InlineData(-2)]     // timeout: ERROR, unchanged
    [InlineData(8134)]   // divide by zero: ERROR
    public void Other_sql_errors_are_not_cannot_see(int number)
    {
        var ex = SqlExceptionTestFactory.Create(number, 16, 1, 1, "srv", "boom");
        Assert.False(CheckExecutionService.TryMapExpectedConditionSkip(ex, out _, out _));
    }

    [Theory]
    [InlineData(CannotSeeState.NotPermitted, "SKIP")]
    [InlineData(CannotSeeState.NotReachable, "SKIP")]
    [InlineData(CannotSeeState.NothingReturned, "SKIP")]
    [InlineData(CannotSeeState.NotRun, "SKIP")]
    [InlineData(CannotSeeState.PartialCoverage, "WARN")]
    public void A_cannot_see_result_is_stored_as_its_ancestor_shape(CannotSeeState state, string legacyToken)
    {
        var r = Fresh();
        r.ErrorMessage = "stale";
        CheckOutcome.CannotSee(r, state, "the reason");
        Assert.True(r.Passed);                       // the legacy "not a failure" tier
        Assert.Equal(legacyToken, r.Verdict);        // an old build classifies it as before
        Assert.Null(r.ErrorMessage);                 // a cannot-see is not an error
        Assert.Equal(state, r.CannotSee);
        Assert.Equal("the reason", r.CannotSeeReason);
        Assert.False(CheckClassification.IsScorable(r));
        if (legacyToken == "SKIP")
        {
            Assert.StartsWith("SKIP — ", r.Message);
            Assert.True(CheckClassification.IsMessagePrefixSkip(r));
            Assert.Equal(FindingState.Skipped, CheckClassification.FindingStateOf(r));
        }
        else Assert.Equal(FindingState.Warn, CheckClassification.FindingStateOf(r));
        Assert.Equal(CannotSeeText.Badge, CheckClassification.BadgeLabel(r));
        Assert.NotEqual("var(--green)", CheckClassification.BadgeColorVar(r));
    }

    [Fact]
    public void Clean_needs_a_ReadProof_and_there_is_none_without_a_read()
    {
        Assert.Null(ReadProof.FromRow(false));
        Assert.Null(ReadProof.FromScalar(null));
        Assert.Null(ReadProof.FromScalar(DBNull.Value));
        Assert.Null(ReadProof.FromDrainedReader(0, drained: false));
        Assert.Null(ReadProof.FromPlans(0));
        Assert.Null(ReadProof.FromHostProbe(false));
        Assert.Throws<ArgumentNullException>(() => CheckOutcome.Clean(Fresh(), null!, "x"));

        var r = Fresh();
        CheckOutcome.Clean(r, ReadProof.FromScalar(0)!, "Check passed (value=0)");
        Assert.True(r.Passed);
        Assert.Null(r.CannotSee);
        Assert.Equal(FindingState.Pass, CheckClassification.FindingStateOf(r));
        Assert.Equal("✓ pass", CheckClassification.BadgeLabel(r));
    }

    [Fact]
    public void An_error_badge_reads_error_not_skipped()
    {
        var r = Fresh();
        CheckOutcome.Error(r, "boom", "Error: boom");
        Assert.Equal("error", CheckClassification.BadgeLabel(r));          // the literal word (gate-1 F4), not the constant against itself
        Assert.Equal(FindingState.Error, CheckClassification.FindingStateOf(r));
    }

    [Fact]
    public void The_pdf_labels_a_cannot_see_row_cannot_see()
    {
        // gate-1 F4: the findings-PDF label, asserted as the literal words a client reads.
        Assert.Equal("Cannot see", AssessmentPdf.StateLabel(new FindingRow { State = FindingState.Skipped, CannotSee = CannotSeeState.NotPermitted }));
        Assert.Equal("Skip", AssessmentPdf.StateLabel(new FindingRow { State = FindingState.Skipped }));
    }

    [Fact]
    public void The_one_classifier_keeps_the_twins_ladder()
    {
        CheckResult R(Action<CheckResult> f) { var r = Fresh(); f(r); return r; }
        Assert.Equal(FindingState.Error, CheckClassification.FindingStateOf(R(r => r.IsCorrupted = true)));
        Assert.Equal(FindingState.Skipped, CheckClassification.FindingStateOf(R(r => CheckOutcome.NotApplicable(r, "edition"))));
        Assert.Equal(FindingState.Info, CheckClassification.FindingStateOf(R(r => CheckOutcome.NotAFinding(r, ReadProof.FromRow(true)!, "INFO", "i"))));
        Assert.Equal(FindingState.Fail, CheckClassification.FindingStateOf(R(r => CheckOutcome.Fail(r, "f"))));
        Assert.Equal(FindingState.Accepted, CheckClassification.FindingStateOf(R(r => { CheckOutcome.Fail(r, "f"); r.IsAccepted = true; })));
        // The CLI twin now delegates (it was a hand copy).
        var any = R(r => CheckOutcome.CannotSee(r, CannotSeeState.NotPermitted, "p"));
        Assert.Equal(CheckClassification.FindingStateOf(any), CliResultState.Of(any));
    }

    /// <summary>
    /// Lane bundle-change-plan-residuals (row 3b): a corpus WARN reason that already starts "Coverage unknown - " (289 of
    /// 302 rows on OLD2017, 2026-10-28) prints the prefix ONCE on every surface that reads <see cref="CannotSeeText"/>.
    /// </summary>
    [Fact]
    public void A_partial_coverage_reason_that_starts_with_the_prefix_does_not_print_it_twice()
    {
        var r = Fresh();
        CheckOutcome.CannotSee(r, CannotSeeState.PartialCoverage, "Coverage unknown - 3 database(s) could not be read by this login.");
        var words = CannotSeeText.Describe(r)!;
        Assert.Equal("Coverage unknown - 3 database(s) could not be read by this login. This is not a clean result.", words);
        Assert.Equal(words, CheckClassification.FindingDetail(r));
        // A reason without the prefix is unchanged; a reason that is only the prefix falls back to the state's sentence.
        Assert.Equal("Coverage unknown - 2 user database(s) have delayed durability enabled This is not a clean result.",
            CannotSeeText.Describe(CannotSeeState.PartialCoverage, "2 user database(s) have delayed durability enabled"));
        Assert.Equal(CannotSeeText.Describe(CannotSeeState.PartialCoverage, null),
            CannotSeeText.Describe(CannotSeeState.PartialCoverage, "Coverage unknown - "));
    }

    [Fact]
    public void Every_label_surface_shows_the_cannot_see_words()
    {
        var r = Fresh();
        r.CheckId = "SQLT-M5"; r.InstanceName = "srv";
        CheckOutcome.CannotSee(r, CannotSeeState.NotPermitted, "VIEW SERVER STATE permission required (SQL error 300)");
        var words = CannotSeeText.Describe(r)!;
        Assert.Contains("This is not a clean result.", words);
        Assert.Contains("VIEW SERVER STATE", words);

        // Translator.
        Assert.Contains(words, FindingTranslator.MeasurementSuffix(r));
        // Findings row detail (PDF / scheduled / CLI rows use it).
        Assert.Equal(words, CheckClassification.FindingDetail(r));
        // CSV: Status keeps the legacy token; the trailing column carries the state name.
        var dir = Path.Combine(Path.GetTempPath(), "m5-csv-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = CsvResultWriter.Write(new List<CheckResult> { r }, dir, DateTime.UtcNow);
            var lines = File.ReadAllLines(path);
            // bundle-export-deliverables (2026-10-26): seven I-E1 columns now follow CannotSee, so read it by name.
            var header = lines[0].Split(',');
            int idx = Array.IndexOf(header, "CannotSee");
            Assert.Equal(16, idx);   // CannotSee keeps its position (I-E3)
            Assert.Contains(",NotPermitted,", lines[1]);   // the state, then its CannotSeeReason cell
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void CannotSee_serializes_as_a_string_and_round_trips()
    {
        var r = Fresh();
        CheckOutcome.CannotSee(r, CannotSeeState.NothingReturned, "nothing");
        var json = JsonSerializer.Serialize(r);
        Assert.Contains("\"CannotSee\":\"NothingReturned\"", json);
        var back = JsonSerializer.Deserialize<CheckResult>(json)!;
        Assert.Equal(CannotSeeState.NothingReturned, back.CannotSee);
        // An old payload (no property) reads as null: rendered exactly as before.
        Assert.Null(JsonSerializer.Deserialize<CheckResult>("{\"CheckId\":\"x\",\"Passed\":true}")!.CannotSee);
    }

    [Fact]
    public void Clean_claim_guard_prints_the_clean_words_only_with_proof()
    {
        var yes = CleanClaimGuard.Render(CleanClaimKind.NocAllClear, proved: true, reason: null);
        Assert.True(yes.Clean);
        Assert.Equal("All Clear", yes.Text);
        var no = CleanClaimGuard.Render(CleanClaimKind.NocAllClear, proved: false, reason: "2 server(s) are Unknown");
        Assert.False(no.Clean);
        Assert.DoesNotContain("All Clear", no.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Not known", no.Text);                                 // no count: nothing listed to vouch for
        Assert.Equal("2 Unknown", CleanClaimGuard.Render(CleanClaimKind.NocAllClear, false, "2 server(s) are Unknown", unknown: 2).Text);
        var alerts = CleanClaimGuard.Render(CleanClaimKind.AlertsWithinThresholds, false, "the alert engine has not completed its first evaluation yet");
        Assert.Contains("not a clean result", alerts.Text);
        Assert.Contains("first evaluation", alerts.Text);
    }
}
