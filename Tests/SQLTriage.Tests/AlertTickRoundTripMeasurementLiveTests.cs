/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE ROUND-TRIP MEASUREMENT of lane bundle-alert-round-trips (brief section 4, critic C10): how many round trips one
/// alert tick makes against ONE monitored server, counted by the SERVER, per class. It is a measurement vehicle, not a
/// regression guard: it writes a JSON file and asserts only that the instrument saw something.
///
/// <para><b>The instrument.</b> An Extended Events session (ring buffer; <c>sql_batch_completed</c>, <c>rpc_completed</c>,
/// <c>login</c>) filtered to THIS test process's client pid and to application name <c>SQLTriage</c> (every monitored
/// connection string sets it; this harness's own XE connection uses another name, so it is never counted). The engine is
/// the real <see cref="AlertEvaluationService"/> over a copy of the SHIPPED <c>Config/alert-definitions.json</c>, through
/// the real <see cref="SqlConnectionPoolService"/>, dry-run (nothing is notified or persisted outside a temp folder).
/// Cycle 1 is cold, so every enabled alert is due (every batch group meets on it); before cycles 2 and 3 every due stamp
/// is moved back 61 s, which makes exactly the 60 s alerts due again, as a real minute later would.</para>
///
/// <para><b>The classes</b> (critic C10): a login event with <c>is_cached=0</c> is a REAL LOGIN; a login event with
/// <c>is_cached=1</c> and an <c>rpc_completed</c> for <c>sp_reset_connection</c> are REUSE MARKERS of the native pool,
/// which ride the next request's RESETCONNECTION flag and are not round trips (SqlClient's <c>ServerRoundtrips</c> for a
/// reused open plus one query is 1: brief F3, re-proved by <c>SqlConnectionPoolNativeResetLiveTests</c>); a batch whose
/// text starts <c>USE [</c> or <c>IF @@TRANCOUNT</c> is the old pool's EXPLICIT RESET; an <c>rpc_completed</c> whose
/// statement carries the batch marker column is a BATCH COMMAND; every other batch or RPC is an ALERT QUERY (or other
/// alert-tick read, such as a special handler's). Round trips = explicit resets + alert queries + batch commands + other
/// RPCs; logins are reported separately.</para>
///
/// <para><b>Base-compatible on purpose.</b> This file uses only what existed at the lane's base (dev f74a83de), so the
/// SAME harness measures BEFORE (a commit whose product tree equals the base) and AFTER. The groups below are therefore
/// written out here, not read from the product's map.</para>
///
/// <para>INVOCATION (inside a build-mutex slot-1 window, NEW2022 or OLD2017 only: it creates and drops one XE session):
/// set <c>SQLTRIAGE_LIVE_INSTANCE</c> (for example <c>lpc:MSI\NEW2022</c>) and <c>SQLTRIAGE_ROUNDTRIP_OUT</c> (the JSON
/// file to write), then run this class alone.</para>
/// </summary>
public sealed class AlertTickRoundTripMeasurementLiveTests
{
    private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
    private const string OutVar = "SQLTRIAGE_ROUNDTRIP_OUT";
    private readonly ITestOutputHelper _out;
    public AlertTickRoundTripMeasurementLiveTests(ITestOutputHelper output) => _out = output;

    /// <summary>The shared-DMV groups of brief section 3 after critic C1 (the io group dropped). Written out, see the class
    /// remarks.</summary>
    private static readonly Dictionary<string, string[]> Groups = new()
    {
        ["hadr-60"] = new[] { "ag_failover", "ag_replica_unhealthy", "ag_estimated_data_loss" },
        ["hadr-900"] = new[] { "ag_sync_behind", "ag_redo_queue", "ag_query_slowdown_primary" },
        ["default-trace-growth"] = new[] { "data_file_autogrow", "log_file_autogrow", "tempdb_autogrow" },
        ["tempdb-space"] = new[] { "tempdb_space_used", "tempdb_version_store" },
        ["perf-counters"] = new[] { "query_recompilations", "page_splits", "buffer_cache_hit" },
        ["server-services"] = new[] { "fulltext_stopped", "dtc_stopped", "browser_stopped" },
    };

    private const string BatchMarkerColumn = "__sqlt_batch_marker";

    [LiveFact(InstanceVar, OutVar)]
    public async Task Count_round_trips_per_alert_tick_by_class()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var outPath = LiveFactAttribute.RequireArmed(OutVar);
        Assert.True(instance.Contains("NEW2022", StringComparison.OrdinalIgnoreCase) || instance.Contains("OLD2017", StringComparison.OrdinalIgnoreCase),
            "this harness creates and drops an XE session, which is allowed on NEW2022 and OLD2017 only; got " + instance);
        // The live SQLTriage service on the measuring box holds the host lease, so without this the engine defers to it
        // and evaluates nothing (win-4, 2026-10-27: every cycle ~0.1 s, zero XE events). Same seam and status as
        // AlertRestartRefireTests / DesktopDefersHandBackTests; AsyncLocal, so it reaches this test's engine only.
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.NotHeld, null, "measurement harness: run the engine in-process");

        var pid = Process.GetCurrentProcess().Id;
        var xeName = "sqlt_rt_" + pid;
        var admin = new SqlConnectionStringBuilder
        {
            DataSource = instance, IntegratedSecurity = true, TrustServerCertificate = true,
            ApplicationName = "sqltriage-roundtrip-measure", Pooling = false,
        }.ConnectionString;

        var shipped = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json");
        var tmp = Path.Combine(Path.GetTempPath(), "sqlt-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var defsPath = Path.Combine(tmp, "alert-definitions.json");
        File.Copy(shipped, defsPath);
        var shippedQueries = ReadShippedQueries(shipped);

        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels());
        var defs = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath);
        var pool = new SqlConnectionPoolService(new ConfigurationBuilder().Build(), NullLogger<SqlConnectionPoolService>.Instance);
        var log = new U3CapturingLogger<AlertEvaluationService>();
        // The local instances present a self-signed certificate: win-6 (2026-10-27) failed every login with "certificate
        // chain ... not trusted". Trust is granted the one sanctioned way (ServerCertificateTrust.Grant; census
        // TrustServerCertificateCensusTests), on this harness's own record only.
        var conn = new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = instance, UseWindowsAuthentication = true, ConnectionTimeout = 15, IsEnabled = true };
        ServerCertificateTrust.Grant(conn, "round-trip measurement harness: local test instance, self-signed certificate", DateTime.UtcNow);
        var connPath = Path.Combine(tmp, "server-connections.json");
        File.WriteAllText(connPath, JsonSerializer.Serialize(new List<ServerConnection> { conn }));
        var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: connPath);
        using var engine = h.NewEngineOverThisStore(connections, log, pool: pool, definitions: defs);
        engine.DryRun = true;
        // The INV-N1 community switch is tested elsewhere; here the engine must run whatever profile built it (as
        // AlertStampKeyPerServerTests / BaselineSeederTerminationTests do). win-4 and win-5 measured nothing without it.
        engine.CommunityBuildForTests = false;
        _out.WriteLine($"enabled alerts={defs.GetEnabledAlerts().Count} gate={AlertEngineGate.Gate(engine, false, defs)}");

        var cycles = new List<(int N, DateTime Start, DateTime End)>();
        await ExecAsync(admin, $"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{xeName}') DROP EVENT SESSION [{xeName}] ON SERVER;");
        var pred = $"WHERE sqlserver.client_pid = {pid} AND sqlserver.client_app_name = N'SQLTriage'";
        await ExecAsync(admin,
            $"CREATE EVENT SESSION [{xeName}] ON SERVER "
            + $"ADD EVENT sqlserver.sql_batch_completed(ACTION(sqlserver.session_id) {pred}), "
            + $"ADD EVENT sqlserver.rpc_completed(ACTION(sqlserver.session_id) {pred}), "
            + $"ADD EVENT sqlserver.login(ACTION(sqlserver.session_id) {pred}) "
            + "ADD TARGET package0.ring_buffer(SET max_memory = (16384), max_events_limit = (50000)) "
            + "WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, STARTUP_STATE = OFF);");
        string xml;
        try
        {
            await ExecAsync(admin, $"ALTER EVENT SESSION [{xeName}] ON SERVER STATE = START;");
            for (var n = 1; n <= 3; n++)
            {
                if (n > 1) ShiftDueStamps(engine, TimeSpan.FromSeconds(-61));
                var start = DateTime.UtcNow;
                await engine.EvaluateAllAsync();
                cycles.Add((n, start, DateTime.UtcNow));
                await Task.Delay(1500);
            }
            await Task.Delay(3000);   // MAX_DISPATCH_LATENCY is 1 s
            xml = await ScalarStringAsync(admin,
                "SELECT CAST(t.target_data AS nvarchar(max)) FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s "
                + $"ON s.address = t.event_session_address WHERE s.name = N'{xeName}' AND t.target_name = N'ring_buffer';");
        }
        finally
        {
            try { await ExecAsync(admin, $"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{xeName}') DROP EVENT SESSION [{xeName}] ON SERVER;"); }
            catch (Exception ex) { _out.WriteLine("XE drop failed: " + ex.Message); }
            pool.Dispose();
            try { Directory.Delete(tmp, true); } catch { /* best effort */ }
        }

        var doc = XDocument.Parse(xml);
        var root = doc.Root!;
        var events = root.Elements("event").Select(e => new Ev(
            (string)e.Attribute("name")!,
            DateTime.Parse((string)e.Attribute("timestamp")!, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
            Data(e, "batch_text"), Data(e, "object_name"), Data(e, "statement"), Data(e, "is_cached"),
            Action(e, "session_id"))).ToList();

        var result = new Dictionary<string, object?>
        {
            ["instance"] = instance,
            ["tag"] = Environment.GetEnvironmentVariable("SQLTRIAGE_ROUNDTRIP_TAG"),
            ["pid"] = pid,
            ["instrument"] = "XE ring buffer (sql_batch_completed, rpc_completed, login) filtered to client_pid and application name SQLTriage; engine = AlertEvaluationService over the shipped definitions through SqlConnectionPoolService, dry run",
            ["xe_events_parsed"] = events.Count,
            ["xe_ring_buffer_eventCount"] = (string?)root.Attribute("eventCount"),
            ["xe_ring_buffer_truncated"] = (string?)root.Attribute("truncated"),
        };
        var perCycle = new List<object>();
        foreach (var c in cycles)
        {
            var inCycle = events.Where(e => e.Utc >= c.Start.AddMilliseconds(-50) && e.Utc <= c.End.AddMilliseconds(500)).ToList();
            var counts = new SortedDictionary<string, int>
            {
                ["real_logins"] = 0, ["reuse_login_cached"] = 0, ["reuse_sp_reset_connection"] = 0,
                ["explicit_resets"] = 0, ["alert_queries"] = 0, ["batch_commands"] = 0, ["other_rpc"] = 0,
            };
            var groupSingles = Groups.ToDictionary(g => g.Key, _ => 0);
            var groupInBatch = Groups.ToDictionary(g => g.Key, _ => 0);
            var samples = new List<string>();
            foreach (var e in inCycle)
            {
                if (e.Name == "login")
                {
                    counts[string.Equals(e.IsCached, "true", StringComparison.OrdinalIgnoreCase) ? "reuse_login_cached" : "real_logins"]++;
                }
                else if (e.Name == "rpc_completed")
                {
                    if (string.Equals(e.ObjectName, "sp_reset_connection", StringComparison.OrdinalIgnoreCase)) counts["reuse_sp_reset_connection"]++;
                    else if ((e.Statement ?? "").Contains(BatchMarkerColumn, StringComparison.Ordinal))
                    {
                        counts["batch_commands"]++;
                        foreach (var g in Groups)
                            if (BatchCarriesGroup(e.Statement!, g.Value, shippedQueries)) groupInBatch[g.Key]++;
                    }
                    else { counts["other_rpc"]++; samples.Add("rpc " + e.ObjectName + ": " + Short(e.Statement)); }
                }
                else if (e.Name == "sql_batch_completed")
                {
                    var t = (e.BatchText ?? "").TrimStart();
                    if (t.StartsWith("USE [", StringComparison.Ordinal) || t.StartsWith("IF @@TRANCOUNT", StringComparison.Ordinal)) counts["explicit_resets"]++;
                    else
                    {
                        counts["alert_queries"]++;
                        foreach (var g in Groups)
                            foreach (var id in g.Value)
                                if (shippedQueries.TryGetValue(id, out var q) && t.Contains(q.Trim(), StringComparison.Ordinal)) groupSingles[g.Key]++;
                    }
                }
            }
            var roundTrips = counts["explicit_resets"] + counts["alert_queries"] + counts["batch_commands"] + counts["other_rpc"];
            perCycle.Add(new Dictionary<string, object?>
            {
                ["cycle"] = c.N, ["start_utc"] = c.Start.ToString("o"), ["end_utc"] = c.End.ToString("o"),
                ["events"] = inCycle.Count, ["counts"] = counts, ["round_trips"] = roundTrips,
                ["group_members_run_singly"] = groupSingles, ["group_batches"] = groupInBatch,
                ["other_rpc_samples"] = samples.Take(10).ToList(),
            });
            _out.WriteLine($"cycle {c.N}: events={inCycle.Count} round_trips={roundTrips} " + string.Join(" ", counts.Select(kv => kv.Key + "=" + kv.Value)));
            _out.WriteLine("  singles: " + string.Join(" ", groupSingles.Select(kv => kv.Key + "=" + kv.Value)) + " | batches: " + string.Join(" ", groupInBatch.Select(kv => kv.Key + "=" + kv.Value)));
        }
        result["cycles"] = perCycle;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        _out.WriteLine("wrote " + outPath);
        foreach (var level in new[] { Microsoft.Extensions.Logging.LogLevel.Error, Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Information })
            foreach (var line in log.At(level).Take(15)) _out.WriteLine($"engine {level}: {line}");

        Assert.True(events.Count > 0, "the XE session saw no event from this process: the instrument measured nothing");
    }

    /// <summary>A batch command carries a group when the statement holds every member query of that group as a parameter
    /// value (its text) - the batch sends each member's query text as an nvarchar(max) parameter.</summary>
    private static bool BatchCarriesGroup(string statement, string[] ids, IReadOnlyDictionary<string, string> queries)
        => ids.Count(id => queries.TryGetValue(id, out var q) && statement.Contains(id, StringComparison.Ordinal)) >= 2;

    private sealed record Ev(string Name, DateTime Utc, string? BatchText, string? ObjectName, string? Statement, string? IsCached, string? SessionId);

    private static string? Data(XElement e, string name)
        => e.Elements("data").FirstOrDefault(d => (string?)d.Attribute("name") == name)?.Element("value")?.Value;

    private static string? Action(XElement e, string name)
        => e.Elements("action").FirstOrDefault(d => ((string?)d.Attribute("name"))?.EndsWith(name, StringComparison.Ordinal) == true)?.Element("value")?.Value;

    private static string Short(string? s) => s == null ? "(null)" : (s.Length > 100 ? s.Substring(0, 100) : s).Replace("\r", " ").Replace("\n", " ");

    private static Dictionary<string, string> ReadShippedQueries(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in doc.RootElement.GetProperty("alerts").EnumerateArray())
            if (a.TryGetProperty("id", out var id) && a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String)
                map[id.GetString()!] = q.GetString()!;
        return map;
    }

    /// <summary>Moves every due stamp back by <paramref name="by"/>, as if that much time had passed since each alert was
    /// last asked: with -61 s, exactly the alerts whose effective frequency is 60 s or less are due on the next cycle.</summary>
    private static void ShiftDueStamps(AlertEvaluationService engine, TimeSpan by)
    {
        var f = typeof(AlertEvaluationService).GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(f != null, "HARNESS: AlertEvaluationService._lastDueCheck not found");
        var dict = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)f!.GetValue(engine)!;
        foreach (var k in dict.Keys.ToList()) dict[k] = dict[k] + by;
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarStringAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
