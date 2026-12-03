/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-assessment-probe-honesty, 2026-10-26: THE acceptance, against the REAL Microsoft SQL Assessment engine ──
//
// WHAT THIS PROVES. A read-only login's refused probe comes back from the real engine as an IAssessmentError
// (ProbeError), and SqlAssessmentService.ScoreEngineResults - the very seam RunServerAssessmentAsync calls for server
// and database results - scores it NOT RUN with the engine's own message, never Passed. Before this lane the
// reflection mapping read a Kind/Severity property ProbeError does not have, defaulted to "Information" and scored
// all three as Passed (proved by this lane's critic, C:/temp/lanes/bundle-assessment-probe-honesty/critic/
// live-custom-ruleset.log).
//
// HOW. A NEW Engine (never the static SqlAssessmentExtensions.Engine, which the product shares) has the critic's
// four-rule ruleset pushed into it (GoldenFiles/assessment-probe-error-ruleset.json): CriticDivZero (1/0),
// CriticErrorLogInfoAsReadOnly and CriticVssAsReadOnly (each wraps its read in EXECUTE AS LOGIN = N'sqlt_vssblind'
// ... REVERT INSIDE the probe, because EXECUTE AS on our own connection does not reach the engine's connection: P3),
// and the control CriticControlOk (succeeds, fires at High). GetServerResultsList runs the engine's embedded ruleset
// too; only the Critic rows are asserted, plus "no OTHER engine error" is printed, not asserted.
//
// WHAT IT DOES NOT PROVE. That the engine runs at all under a SQL-auth login, or what requires-gated probes do under
// low privilege (P10, a queue item). It reads the server only; it creates and alters nothing.
//
// INVOCATION. Inert unless armed: ASSESSMENT_PROBE_LIVE_INSTANCE = one instance reachable with WINDOWS
// authentication by a sysadmin that already has the login sqlt_vssblind (no VIEW SERVER STATE), e.g.
//     ASSESSMENT_PROBE_LIVE_INSTANCE=lpc:MSI\NEW2022

using System;
using System.Collections.Generic;
using System.IO;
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

public class AssessmentProbeErrorLiveTests
{
    internal const string InstanceVar = "ASSESSMENT_PROBE_LIVE_INSTANCE";

    private static readonly string[] ErrorIds = { "CriticDivZero", "CriticErrorLogInfoAsReadOnly", "CriticVssAsReadOnly" };
    private const string ControlId = "CriticControlOk";

    private readonly ITestOutputHelper _out;
    public AssessmentProbeErrorLiveTests(ITestOutputHelper output) => _out = output;

    [LiveFact(InstanceVar)]
    public async Task The_real_engines_probe_errors_score_not_run_and_never_passed()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "GoldenFiles", "assessment-probe-error-ruleset.json"));

        using var conn = new SqlConnection(
            $"Server={instance};Integrated Security=true;Pooling=false;TrustServerCertificate=true;Encrypt=false;"
            + "Application Name=lane-bundle-assessment-probe-honesty");
        await conn.OpenAsync();

        var engine = new Engine();
        engine.PushRuleFactoryJson(new StringReader(json), "lane");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var all = (await engine.GetServerResultsList(conn)).Cast<IAssessmentResult>().ToList();
        _out.WriteLine($"engine results={all.Count} errors={all.Count(r => r is IAssessmentError)} secs={sw.Elapsed.TotalSeconds:F0} instance={instance}");

        var critic = all.Where(r => (r.Check?.Id ?? "").StartsWith("Critic", StringComparison.Ordinal)).ToList();
        foreach (var r in critic)
            _out.WriteLine($"ENGINE id={r.Check.Id} type={r.GetType().FullName} isError={r is IAssessmentError} msg={r.Message}");
        foreach (var r in all.Where(r => r is IAssessmentError && !critic.Contains(r)))
            _out.WriteLine($"OTHER ENGINE ERROR id={r.Check?.Id} msg={r.Message}");

        // The engine itself: exactly the three Critic error ids come back as IAssessmentError.
        critic.Where(r => r is IAssessmentError).Select(r => r.Check.Id).Should().BeEquivalentTo(ErrorIds);

        // The product's scoring seam, fed the REAL results.
        var rows = SqlAssessmentService.ScoreEngineResults(critic, new Dictionary<string, AssessmentCheckDefinition>(), NullLogger.Instance);
        foreach (var row in rows)
            _out.WriteLine($"SCORED id={row.CheckId} status={row.Status} severity={row.Severity} msg={row.Message}");

        foreach (var id in ErrorIds)
        {
            var engineRow = critic.Single(r => r.Check.Id == id);
            var row = rows.Single(r => r.CheckId == id);
            row.Status.Should().Be(ComplianceScoreService.UnassessedStatus, $"{id}: a refused/failed probe is NOT RUN");
            row.Status.Should().NotBe("Passed", $"{id}: THE DEFECT was a Passed here");
            row.Severity.Should().Be("Information");
            row.Message.Should().Be(engineRow.Message, $"{id}: the engine's own message");
            row.Message.Should().Contain("failed to obtain data");
        }

        rows.Single(r => r.CheckId == ControlId).Status.Should().Be("Failed", "the control probe succeeded and fired at High");

        var sum = AssessmentSummary.FromResults(rows);
        _out.WriteLine($"FromResults total={sum.TotalChecks} passed={sum.PassedChecks} failed={sum.FailedChecks} notRun={sum.NotRunChecks}");
        sum.NotRunChecks.Should().Be(3);
        sum.PassedChecks.Should().Be(0, "none of the three errors and not the fired control is a pass");
        sum.FailedChecks.Should().Be(1);
    }
}
