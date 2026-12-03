/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane gemini-tables-build batch 3, item clean-claim-pages-guard-remainder (critic B3-C1..C13): the guard's new kinds
/// and their params API, the CIO power claim, the Extended Events permission bit, and the wiring of each routed page.
/// The wiring facts read the page SOURCE from the repo root (both profiles: the file is on disk even where a profile
/// does not compile the page). ⚠ Those are TRIPWIRES over source text, not the guarantee: CleanClaimIlCensusTests
/// (STRUCTURE over the built assembly's ldstr) is the census, and the live step bw-clean-claim-xe-live.ps1 proves the
/// XE branch on a real login without VIEW SERVER STATE.
/// </summary>
public class CleanClaimBatchThreeTests
{
    private static string RepoText(params string[] parts) =>
        File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, Path.Combine(parts)));

    // ── The guard's API (B3-C2) ─────────────────────────────────────────────

    [Fact]
    public void The_params_overload_fills_the_clean_words_with_the_values()
    {
        CleanClaimGuard.Render(CleanClaimKind.RoadmapAllPassed, true, null, args: new object[] { 42 })
            .Should().Be(new ClaimText(true, "All 42 checks passed across selected servers. No findings require action."));
        CleanClaimGuard.Render(CleanClaimKind.AgentJobsNone, true, null, "SRV1").Text
            .Should().Be("No SQL Agent jobs found on SRV1.");
        CleanClaimGuard.Render(CleanClaimKind.ServerConfigMatchesBaseline, true, null, args: Array.Empty<object>()).Text
            .Should().Be("All sp_configure settings match the baseline.");
    }

    [Fact]
    public void An_int_cast_to_object_reaches_the_params_overload_not_the_unknown_count()
    {
        // ⚠ Render(kind, proved, reason, 5) binds to the unknown-count overload; (object)5 or args: binds here.
        CleanClaimGuard.Render(CleanClaimKind.RoadmapAllPassed, true, null, (object)5).Text
            .Should().Be("All 5 checks passed across selected servers. No findings require action.");
    }

    [Theory]
    [InlineData(CleanClaimKind.XeSessionsNone, "the monitoring login lacks VIEW SERVER STATE",
        "Cannot see - the Extended Events session list could not be read: the monitoring login lacks VIEW SERVER STATE. This is not a clean result.")]
    [InlineData(CleanClaimKind.XeSessionsNone, "reading it failed",
        "Cannot see - the Extended Events session list could not be read: reading it failed. This is not a clean result.")]
    [InlineData(CleanClaimKind.CioPowerNoHeadroom, "reading the check results failed",
        "Cannot see - tuning headroom was not assessed: reading the check results failed. This is not a clean result.")]
    [InlineData(CleanClaimKind.PerformanceNoAnomalies, "no samples fell in the learned baseline hours",
        "Cannot see - the wait history for this range could not be compared: no samples fell in the learned baseline hours. This is not a clean result.")]
    [InlineData(CleanClaimKind.ServerConfigNoChanges, null,
        "Cannot see - the configuration comparison did not run: nothing was measured. This is not a clean result.")]
    [InlineData(CleanClaimKind.ServerConfigMatchesBaseline, null,
        "Cannot see - the configuration comparison did not run: nothing was measured. This is not a clean result.")]
    [InlineData(CleanClaimKind.ServerConfigCompareNoChanges, null,
        "Cannot see - the configuration comparison did not run: nothing was measured. This is not a clean result.")]
    [InlineData(CleanClaimKind.RoadmapAllPassed, null,
        "Cannot see - the audit files could not be scored: nothing was measured. This is not a clean result.")]
    [InlineData(CleanClaimKind.RoadmapNoFailedFindings, null,
        "Cannot see - the audit files could not be scored: nothing was measured. This is not a clean result.")]
    public void Without_proof_each_new_kind_prints_its_cannot_see_sentence(CleanClaimKind kind, string? reason, string expected)
    {
        var claim = CleanClaimGuard.Render(kind, false, reason, args: new object[] { 7, "s" });
        claim.Clean.Should().BeFalse();
        claim.Text.Should().Be(expected);
    }

    [Theory]
    [InlineData(CleanClaimKind.AgentJobsNone)]
    [InlineData(CleanClaimKind.CioNoOpenHighPriority)]
    public void The_two_kinds_with_no_ruled_sentence_print_the_empty_cell_glyph_without_proof(CleanClaimKind kind)
    {
        var claim = CleanClaimGuard.Render(kind, false, "x", "SRV1");
        claim.Clean.Should().BeFalse();
        claim.Text.Should().Be("—"); // voice-lint:allow the established empty-cell glyph
    }

    [Fact]
    public void Every_batch_three_clean_literal_renders_through_the_guard()
    {
        foreach (var kind in new[] { CleanClaimKind.XeSessionsNone, CleanClaimKind.RoadmapNoFailedFindings,
                     CleanClaimKind.CioNoOpenHighPriority, CleanClaimKind.ServerConfigNoChanges,
                     CleanClaimKind.ServerConfigMatchesBaseline, CleanClaimKind.ServerConfigCompareNoChanges })
        {
            var claim = CleanClaimGuard.Render(kind, true, null, args: Array.Empty<object>());
            claim.Clean.Should().BeTrue();
            CleanClaimIlCensusTests.BatchThreeCleanLiterals.Should().Contain(claim.Text);
        }
    }

    // ── CIO power card (B3-C4) ──────────────────────────────────────────────

    [Fact]
    public void Cio_power_no_signal_is_clean_only_when_every_server_had_check_results_read()
    {
        CioPowerClaim.NoHeadroom(3, 0, 0).Should().Be(new ClaimText(true,
            "No tuning-headroom signal detected across 3 connected servers — power plan healthy, no parallelism or index findings.")); // voice-lint:allow the guard's literal
        CioPowerClaim.NoHeadroom(1, 0, 0).Text.Should().StartWith("No tuning-headroom signal detected across 1 connected server — "); // voice-lint:allow the guard's literal
        CioPowerClaim.NoHeadroom(2, 1, 0).Should().Be(new ClaimText(false,
            "Cannot see - tuning headroom was not assessed: no check results for 1 server(s). This is not a clean result."));
        CioPowerClaim.NoHeadroom(2, 1, 1).Text.Should().Be(
            "Cannot see - tuning headroom was not assessed: reading the check results failed. This is not a clean result.");
        CioPowerClaim.NoHeadroom(0, 0, 0).Clean.Should().BeFalse();
    }

    [Fact]
    public void CountCell_is_not_assessed_over_no_scorable_check()
    {
        EstateHealthPolicy.CountCell(0, 0).Should().BeNull("a zero over no scorable check is not a green zero");
        EstateHealthPolicy.CountCell(0, 0, SQLTriage.Data.Models.HealthSeverity.Critical).Should().BeNull();
        EstateHealthPolicy.CountCell(0, 12).Should().Be(SQLTriage.Data.Models.HealthSeverity.Healthy);
        EstateHealthPolicy.CountCell(3, 12).Should().Be(SQLTriage.Data.Models.HealthSeverity.Warning);
        EstateHealthPolicy.CountCell(2, 12, SQLTriage.Data.Models.HealthSeverity.Critical).Should().Be(SQLTriage.Data.Models.HealthSeverity.Critical);

        // ⚠ TRIPWIRE: both surfaces call the one rule (the page needs a dozen services, so it is not rendered here).
        var cio = RepoText("Pages", "CioDashboard.razor");
        cio.Should().Contain("@if (EstateHealthPolicy.CountCell(open, scorable) is { } openSeverity)");
        cio.Should().Contain("@if (EstateHealthPolicy.CountCell(crit, scorable, HealthSeverity.Critical) is { } critSeverity)");
        cio.Should().NotContain("SeverityColor(open == 0 ? HealthSeverity.Healthy");
        var pdf = RepoText("Data", "Services", "AssessmentPdf.cs");
        pdf.Should().Contain("var openCell = EstateHealthPolicy.CountCell(r.Open, r.ScorableResolved);");
        pdf.Should().NotContain("r.Open == 0 ? Pass(cb) : Warn(cb)");
    }

    // ── Extended Events (B3-C1) ─────────────────────────────────────────────

    [Fact]
    public void The_xe_readers_read_the_view_server_state_bit_in_the_same_batch()
    {
        // ⚠ TRIPWIRE over the SQL text; the live step proves what it returns as sqlt_plain and sqlt_novad.
        XEventService.ViewServerStateSql.Should().Contain("HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE')");
        XEventService.ViewServerStateSql.Should().Contain("SERVERPROPERTY('EngineEdition')) = 5 THEN 1");
        new XeSessionList<XEventSessionInfo>().ViewServerStateHeld.Should().BeFalse("an unread list proves nothing");

        var service = RepoText("Data", "Services", "XEventService.cs");
        service.Should().Contain("var sql = ViewServerStateSql + @\"");
        service.Should().Contain("const string sql = ViewServerStateSql + @\"");
        CountOf(service, "sessions.ViewServerStateHeld = await ReadViewServerStateAsync(reader);").Should().Be(2,
            "both readers carry the bit");
    }

    [Fact]
    public void Both_xe_pages_print_the_empty_list_only_through_the_guard()
    {
        var alerting = RepoText("Pages", "AlertingConfig.razor");
        alerting.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.XeSessionsNone, _xesSessions.ViewServerStateHeld,");
        alerting.Should().Contain("catch (Exception) { _xesSessions = null;", "a failed read leaves no list, never an empty one");
        alerting.Should().NotContain("_xesSessions = new();");

        var xevents = RepoText("Pages", "XEvents.razor");
        xevents.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.XeSessionsNone, Sessions.ViewServerStateHeld,");
        xevents.Should().NotContain("No Extended Events session exists on this server.");

        // ⚠ TRIPWIRE (gate G3-6): the third caller of GetSessionsAsync, the /alerts "View sessions" toast.
        RepoText("Pages", "Alerts.razor").Should().Contain("CleanClaimGuard.Render(CleanClaimKind.XeSessionsNone, sessions.ViewServerStateHeld,");
    }

    // ── The other routed pages ──────────────────────────────────────────────

    [Fact]
    public void The_routed_pages_ask_the_guard_with_their_proof()
    {
        var roadmap = RepoText("Pages", "DiagnosticsRoadmap.razor");
        roadmap.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.RoadmapAllPassed, RoadmapScoredProof(),");
        roadmap.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.RoadmapNoFailedFindings, RoadmapScoredProof(),");
        roadmap.Should().Contain("&& selected.All(s => s.ParseOutcome == AuditParseOutcome.Parsed)");
        roadmap.Should().Contain("&& _totalFindings > 0;");

        var diff = RepoText("Pages", "ServerConfigDiff.razor");
        diff.Should().Contain("_diffProved = baseline.Count > 0 && live.SpConfig.Count > 0;");
        diff.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.ServerConfigNoChanges, _diffProved, null)");
        diff.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.ServerConfigMatchesBaseline, _diffProved, null)");
        diff.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.ServerConfigCompareNoChanges, _diffProved, null)");

        var trends = RepoText("Pages", "PerformanceTrends.razor");
        trends.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.PerformanceNoAnomalies,");
        trends.Should().Contain("!_anomalyReadFailed && _anomalyComparedBuckets > 0,");

        var cio = RepoText("Pages", "CioDashboard.razor");
        cio.Should().Contain("@CioPowerClaim.NoHeadroom(_powerRollup.ServersWithEstimate, _powerRollup.ServersNoCheckResults, _powerRollup.ServersLookupFailed).Text");
        cio.Should().Contain("ScorableResolved = _lastCheckResults.Count(cr => IsScorable(cr)),");

        var pdf = RepoText("Data", "Services", "AssessmentPdf.cs");
        pdf.Should().Contain("CleanClaimGuard.Render(CleanClaimKind.CioNoOpenHighPriority, r.ScorableResolved > 0,");

        RepoText("Pages", "AgentJobTimeline.razor").Should().NotContain("<h3>No Agent Jobs Found</h3>",
            "the heading was false in every branch (critic B3-C12)");
    }

    [Fact]
    public void The_dba_handoff_pdf_prints_no_failed_checks_only_over_findings_that_exist()
    {
        // ⚠ TRIPWIRE (the PDF builder is profile-gated); the HTML twin is rendered in ReportBundleServiceTests.
        var pdf = RepoText("Data", "Services", "AssessmentPdf.cs");
        var at = pdf.IndexOf("col.Item().Text(\"No failed checks in cached findings.\")", StringComparison.Ordinal);
        at.Should().BeGreaterThan(0);
        pdf.LastIndexOf("else if (b.AllFindings.Count > 0)", at, StringComparison.Ordinal).Should().BeGreaterThan(at - 120);
    }

    private static int CountOf(string s, string needle)
    {
        int n = 0, at = 0;
        while ((at = s.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }
}
