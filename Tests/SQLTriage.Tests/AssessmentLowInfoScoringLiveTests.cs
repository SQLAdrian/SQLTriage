/* In the name of God, the Merciful, the Compassionate */

// ── lane assessment-low-info-recommendations-score-passed, 2026-10-27: THE acceptance, against the REAL Microsoft SQL
//
// WHAT THIS PROVES. On a real instance, with the engine's DEFAULT rules (no PushRuleFactoryJson), the rules that fired at
// Low score as FINDINGS and the rules that fired at Information score as INFORMATIONAL through
// SqlAssessmentService.ScoreEngineResults - the very seam RunServerAssessmentAsync calls - for the server and for master.
// From the SAME engine results it prints the summary under the frozen PRE-LANE mapping (Information and Low = Passed) and
// under the shipped classifier, so the before/after pass count is measured, not asserted from memory. Critic baseline
// (2026-10-27, both instances, read-only): OLD2017 server 23 of 29 "passed" before, 0 after; NEW2022 server 24 of 28.
// Counts move day to day (NEW2022 server 27 -> 28 in one day), so NO exact count is pinned.
//
// WHAT IT DOES NOT PROVE. The engine under a SQL-auth or low-privilege login (queue item
// assessment-engine-under-sql-auth-and-low-privilege); rules that did not fire (the engine returns only fired rules).
// It reads the server only: it creates, enables and alters nothing (never xp_cmdshell, never a config change).
//
// INVOCATION. Inert unless armed: ASSESSMENT_LOWINFO_LIVE_INSTANCE = one instance reachable with WINDOWS authentication,
// e.g.  ASSESSMENT_LOWINFO_LIVE_INSTANCE=lpc:MSI\NEW2022   (then MSI\OLD2017: the build-window packet runs both).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.Management.Assessment;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class AssessmentLowInfoScoringLiveTests
{
    internal const string InstanceVar = "ASSESSMENT_LOWINFO_LIVE_INSTANCE";

    private readonly ITestOutputHelper _out;
    public AssessmentLowInfoScoringLiveTests(ITestOutputHelper output) => _out = output;

    /// <summary>The PRE-LANE note mapping, frozen here (dev a64e3085, AssessmentResultClassifier.Classify note arm): a
    /// fired Information or Low scored Passed. Used only to print "before", from the same results.</summary>
    private static bool PassedBeforeTheLane(IAssessmentResult r) =>
        r is IAssessmentSuccess
        || (r is not IAssessmentError && r is not IAssessmentWarning && r is IAssessmentNote n
            && (n.Severity == SeverityLevel.Information || n.Severity == SeverityLevel.Low));

    [LiveFact(InstanceVar)]
    public async Task The_real_engines_fired_low_rules_are_findings_and_its_information_rules_are_informational()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        using var conn = new SqlConnection(
            $"Server={instance};Integrated Security=true;Pooling=false;TrustServerCertificate=true;Encrypt=false;"
            + "Application Name=lane-assessment-low-info-scoring");
        await conn.OpenAsync();

        var engine = new Engine();   // a NEW engine with its embedded default rules; never the product's shared one
        var targets = new List<(string Label, List<IAssessmentResult> Results)>
        {
            ("server", (await engine.GetServerResultsList(conn)).Cast<IAssessmentResult>().ToList()),
            ("master", (await engine.GetDatabaseResultsList(conn, "master")).Cast<IAssessmentResult>().ToList()),
        };

        var lowSeen = 0;
        foreach (var (label, results) in targets)
        {
            var notes = results.OfType<IAssessmentNote>().Where(r => r is not IAssessmentError && r is not IAssessmentWarning).ToList();
            var info = notes.Count(n => n.Severity == SeverityLevel.Information);
            var low = notes.Count(n => n.Severity == SeverityLevel.Low);
            var medium = notes.Count(n => n.Severity == SeverityLevel.Medium);
            var high = notes.Count(n => n.Severity == SeverityLevel.High);
            var successes = results.Count(r => r is IAssessmentSuccess);
            var errors = results.Count(r => r is IAssessmentError);
            lowSeen += low;

            var rows = SqlAssessmentService.ScoreEngineResults(results, new Dictionary<string, AssessmentCheckDefinition>(), NullLogger.Instance);
            var after = AssessmentSummary.FromResults(rows);
            var passedBefore = results.Count(PassedBeforeTheLane);

            _out.WriteLine($"ENGINE instance={instance} target={label} results={results.Count} information={info} low={low} "
                + $"medium={medium} high={high} success={successes} error={errors}");
            _out.WriteLine($"BEFORE (pre-lane mapping) target={label} passed={passedBefore} of {results.Count}");
            _out.WriteLine($"AFTER  (shipped classifier) target={label} total={after.TotalChecks} passed={after.PassedChecks} "
                + $"findings={after.FailedChecks} informational={after.InformationalChecks} notRun={after.NotRunChecks} "
                + $"hasPassRate={after.HasPassRate} rate={(after.ScoredPassRate is double d ? d.ToString("F1") : "none")}");
            for (var i = 0; i < results.Count; i++)
                _out.WriteLine($"ROW target={label} check={results[i].Check?.Id} type={results[i].GetType().Name} "
                    + $"severity={(results[i] is IAssessmentNote nn ? nn.Severity.ToString() : "-")} status={rows[i].Status} display={rows[i].Severity}");

            // Every fired Low is a finding; every fired Information is informational (row by row, same index).
            for (var i = 0; i < results.Count; i++)
            {
                if (results[i] is IAssessmentError || results[i] is IAssessmentWarning || results[i] is not IAssessmentNote n) continue;
                if (n.Severity == SeverityLevel.Low)
                {
                    rows[i].Status.Should().Be("Failed", $"{label} {results[i].Check?.Id}: a fired Low is a finding (ruling 0744 item 3)");
                    rows[i].Severity.Should().Be(AssessmentResultClassifier.LowSeverity, $"{label} {results[i].Check?.Id}: a fired Low reads Low (decision 1740)");
                }
                if (n.Severity == SeverityLevel.Information)
                {
                    rows[i].Status.Should().Be(AssessmentResultClassifier.InfoStatus, $"{label} {results[i].Check?.Id}: a fired Information is informational");
                    rows[i].Severity.Should().Be("Information");
                }
            }

            after.PassedChecks.Should().Be(successes, "after the lane only an engine success is a pass");
            after.InformationalChecks.Should().Be(info);
            after.FailedChecks.Should().Be(low + medium + high, "Low, Medium and High are the findings");
            after.NotRunChecks.Should().Be(results.Count - notes.Count - successes, "errors, warnings and unknown types are not run");
            (after.PassedChecks + after.FailedChecks + after.InformationalChecks + after.NotRunChecks).Should().Be(after.TotalChecks);
            passedBefore.Should().Be(info + low + successes, "before the lane every fired Information and Low scored Passed");
            if (!after.HasPassRate) after.ScoredPassRate.Should().BeNull("R1: no Pass row, no rate");
        }

        _out.WriteLine($"LOW FIRED across server+master on {instance}: {lowSeen}");
        lowSeen.Should().BeGreaterThan(0,
            "the acceptance needs at least one fired Low on this instance (critic, 2026-10-27: XpCmdShellOn fires at Low on "
            + "both NEW2022 and OLD2017); none fired, so this run proves nothing about the Low arm. Never change server state to make one");
    }
}
