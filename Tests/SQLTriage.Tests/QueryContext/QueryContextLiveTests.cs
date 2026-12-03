/* In the name of God, the Merciful, the Compassionate */
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// LIVE harness for the Top queries join (lane query-centric-drilldown, brief section 6). INERT unless armed:
/// <c>QDRILL_LIVE_INSTANCE</c> = the instance (e.g. <c>lpc:MSI\OLD2017</c>) where
/// <c>evidence/query-centric-drilldown-2026-10-14/plant/plant.sql</c> and the deadlock pair have run;
/// <c>QDRILL_LIVE_OUT</c> = a file to write the joined result to. Optional <c>QDRILL_EXPECT_BYHASH=1</c> (2019+) and
/// <c>QDRILL_EXPECT_BLOCKING=1</c> (blocker.sql and blocked.sql running now).
///
/// <para>It runs the NEW SERVICE CODE end to end: BlockingForensicsService.PullDeadlocksAsync copies the server's
/// system_health deadlocks into a TEMPORARY history store (never the app's), then
/// <see cref="QueryContextService.GetTopQueriesAsync"/> reads the plan cache, the plans, the per-hash statistics, current
/// blocking and that store, and joins. It writes nothing to the server.</para>
/// </summary>
public sealed class QueryContextLiveTests : IDisposable
{
    private const string InstanceVar = "QDRILL_LIVE_INSTANCE";
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qdrill-live-" + Guid.NewGuid().ToString("N"));

    public QueryContextLiveTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp store; a locked SQLite file is left for the OS */ }
    }

    [LiveFact(InstanceVar)]
    public async Task The_planted_query_appears_joined_to_its_missing_index_warning_and_deadlock()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var outFile = Environment.GetEnvironmentVariable("QDRILL_LIVE_OUT");
        var expectByHash = Environment.GetEnvironmentVariable("QDRILL_EXPECT_BYHASH") == "1";
        var expectBlocking = Environment.GetEnvironmentVariable("QDRILL_EXPECT_BLOCKING") == "1";

        var store = Path.Combine(_dir, "server-connections.json");
        var conn = new ServerConnection { Id = "11111111-0000-0000-0000-000000000071", ServerNames = instance, Database = "master", TrustServerCertificate = true };
        File.WriteAllText(store, JsonSerializer.Serialize(new List<ServerConnection> { conn }));
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: store);
        var history = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, "blocking-history.db"));
        var forensics = new BlockingForensicsService(NullLogger<BlockingForensicsService>.Instance, manager, history);

        var pulled = await forensics.PullDeadlocksAsync(instance);
        _out.WriteLine($"deadlocks copied into the temporary store: {pulled}");

        var service = new QueryContextService(history, new CodeHotspotsService());
        var result = await service.GetTopQueriesAsync(manager.GetConnections()[0], instance, TopQuerySort.Cpu);

        var planted = result.Queries.FirstOrDefault(q => q.Row.StatementText.Contains("o.CustomerCode = @code", StringComparison.Ordinal));
        var report = new
        {
            instance,
            capturedLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            rows = result.Queries.Count,
            leftOutStatements = result.LeftOut?.Statements,
            byHashSupported = result.ByHashSupported,
            history = result.History.ToString(),
            currentBlockingError = result.CurrentBlockingError,
            anyRowReadsSysDot = result.Queries.Any(q => q.Row.StatementText.Contains("sys.", StringComparison.OrdinalIgnoreCase)),
            planted = planted is null ? null : new
            {
                rank = result.Queries.ToList().IndexOf(planted) + 1,
                planted.Row.QueryHash,
                planted.Row.SqlHandleText,
                planted.Row.StartOffset,
                planted.Row.EndOffset,
                planted.Row.Executions,
                planted.Row.TotalCpuMs,
                planState = planted.PlanState.ToString(),
                missing = planted.MissingIndexes.Select(m => new
                {
                    m.Target, m.ImpactPercent, sources = m.Sources.Select(s => s.ToString()).ToList(),
                    keys = m.KeyColumns, includes = m.IncludeColumns, script = m.Script.Ok ? m.Script.Script!.Statement : "REFUSED: " + m.Script.RefusalText,
                }).ToList(),
                warnings = planted.Warnings.Select(w => w.Where + ": " + w.Text).ToList(),
                tables = planted.Tables.Select(t => t.Qualified).ToList(),
                deadlocks = planted.Deadlocks.Select(d => new { d.EventTime, kind = d.Kind.ToString(), by = d.MatchedBy.ToString(), d.Victim, d.Objects }).ToList(),
                blocking = planted.Blocking.Count,
                blockingNow = planted.BlockingNow.Select(b => new { b.SessionId, b.BlockingSessionId, b.IsBlocked, b.WaitType, b.WaitMs }).ToList(),
            },
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        _out.WriteLine(json);
        if (!string.IsNullOrWhiteSpace(outFile)) File.WriteAllText(outFile, json);

        planted.Should().NotBeNull("the planted procedure statement must rank in the top 25 by CPU");
        report.anyRowReadsSysDot.Should().BeFalse("I3: statements reading sys. are left out by the shared rule");
        planted!.PlanState.Should().Be(PlanReadState.Read);
        planted.MissingIndexes.Should().Contain(m => m.Table == "Orders" && m.KeyColumns.Contains("CustomerCode") && m.Sources.Contains(MissingIndexSource.Plan) && m.Script.Ok);
        if (expectByHash)
            planted.MissingIndexes.Should().Contain(m => m.Sources.Contains(MissingIndexSource.QueryHashStats));
        else
            result.ByHashSupported.Should().BeFalse("on SQL Server 2017 the per-hash statistics do not exist");
        planted.Warnings.Should().Contain(w => w.Text.Contains("MaxDOPSetToOne", StringComparison.Ordinal));
        planted.Tables.Select(t => t.Qualified).Should().Contain("SQLTriageLane_QDrill.dbo.Orders");
        planted.Deadlocks.Should().Contain(d => d.Kind == InvolvementKind.Participant && d.MatchedBy == MatchedBy.Handle,
            "the deadlock pair ran the planted statement in session A");
        if (expectBlocking)
            planted.BlockingNow.Should().Contain(b => b.IsBlocked);
    }
}
