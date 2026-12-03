/* In the name of God, the Merciful, the Compassionate */

// THE LIVE PROOF OF I-M3 (lane bundle-governance-history-honesty, M3): a result rebuilt from history names the same objects
// it named when it ran.
//
// WHAT IT DOES WHEN ARMED. The ONE check SQLT-BLITZ-AUTO-SHRINK, loaded from the corpus folder SQLTRIAGE_CORPUS_CHECKS, runs
// against GHH_LIVE_TARGET through the REAL CheckExecutionService, which persists it through its own StoreResult into a
// GovernanceHistoryService rooted in GHH_LIVE_OUT (never the live service's folder). The harness then rebuilds the result
// with LoadLastKnownResults (the audit grid's path after a restart) and asserts the planted database's row survived, equal
// to the live row. The plant (CREATE DATABASE m1_plant_autoshrink; AUTO_SHRINK ON) and its DROP are the caller's, in its
// SQL window; the harness only reads the server.
// INERT unless armed: LiveFactAttribute skips it when GHH_LIVE_TARGET, GHH_LIVE_OUT or SQLTRIAGE_CORPUS_CHECKS is unset.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class GovernanceHistoryOffendersLiveHarnessTests
{
    private const string CheckId = "SQLT-BLITZ-AUTO-SHRINK";
    private const string PlantDb = "m1_plant_autoshrink";
    private readonly ITestOutputHelper _out;
    public GovernanceHistoryOffendersLiveHarnessTests(ITestOutputHelper output) => _out = output;

    [LiveFact("GHH_LIVE_TARGET", "GHH_LIVE_OUT", "SQLTRIAGE_CORPUS_CHECKS")]
    public async Task The_planted_auto_shrink_row_survives_a_round_trip_through_history()
    {
        var target = LiveFactAttribute.RequireArmed("GHH_LIVE_TARGET");
        var outDir = LiveFactAttribute.RequireArmed("GHH_LIVE_OUT");
        var corpusDir = LiveFactAttribute.RequireArmed("SQLTRIAGE_CORPUS_CHECKS");
        Directory.CreateDirectory(outDir);
        var log = new List<string>();
        void Line(string s) { _out.WriteLine(s); log.Add(s); }
        Line("target  : " + target);
        Line("corpus  : " + corpusDir);
        Line("history : " + outDir);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CheckExecution:DiagnosticJsonl"] = "false",
        }).Build();
        var connMgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(outDir, "connections.json"));
        var checkRepo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration);
        await checkRepo.LoadFromSourceDirectoryAsync(corpusDir);
        Assert.NotNull(checkRepo.GetCheckById(CheckId));

        using var history = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, outDir);
        using var executor = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance, checkRepo, connMgr, configuration,
            historyService: history);
        var connection = new ServerConnection
        {
            ServerNames = target,
            Database = "master",
            UseWindowsAuthentication = true,
            TrustServerCertificate = true,
        };
        var summary = await executor.ExecuteChecksAsync(connection, target, c => c.Id == CheckId, persistRun: false);
        Line($"ran     : {summary.TotalChecks} (not run: {summary.NotRunReason ?? "-"})");

        var live = Assert.Single(executor.GetLastRunResults(target), r => r.CheckId == CheckId);
        var rebuilt = Assert.Single(history.LoadLastKnownResults(target, out var at).Value, r => r.CheckId == CheckId);
        Line($"live    : verdict {live.Verdict} total {live.OffendersTotal} rows {live.Offenders?.Count}");
        foreach (var o in live.Offenders ?? Array.Empty<SQLTriage.Data.Findings.FindingObject>()) Line("  live    " + o);
        Line($"rebuilt : verdict {rebuilt.Verdict} total {rebuilt.OffendersTotal} rows {rebuilt.Offenders?.Count} recorded {at:O}");
        foreach (var o in rebuilt.Offenders ?? Array.Empty<SQLTriage.Data.Findings.FindingObject>()) Line("  rebuilt " + o);
        foreach (var u in rebuilt.OffendersUnreadable ?? Array.Empty<string>()) Line("  unreadable " + u);
        File.WriteAllLines(Path.Combine(outDir, "harness.log"), log);

        var planted = Assert.Single(rebuilt.Offenders!, o => o.Database == PlantDb);
        Assert.Equal((PlantDb, "", "", "database", "ON"), (planted.Database, planted.Schema, planted.Object, planted.Kind, planted.Measure));
        Assert.StartsWith("AUTO_SHRINK is ON", planted.Reason);
        Assert.Equal(live.Offenders!.Select(o => o.ToString()), rebuilt.Offenders!.Select(o => o.ToString()));
        Assert.Equal(live.OffendersTotal, rebuilt.OffendersTotal);
        Assert.Equal(live.Message, rebuilt.Message);
        Assert.Equal(live.Verdict, rebuilt.Verdict);
    }
}
