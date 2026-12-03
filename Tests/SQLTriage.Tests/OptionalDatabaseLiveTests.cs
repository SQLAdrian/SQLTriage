/* In the name of God, the Merciful, the Compassionate */

// I1 AGAINST REAL SERVERS (lane dashboards-sqlwatch-absent-db, 2026-09-30, critic C11).
//
// INVOCATION. Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to ONE instance reachable with WINDOWS
// authentication, e.g. SQLTRIAGE_LIVE_INSTANCE=.\OLD2017 (no SQLWATCH) or .\NEW2022 (SQLWATCH present).
// Optional SQLTRIAGE_LIVE_PRELANE_CONFIG=1 runs the panels from a copy of the shipped config with the two
// livewaits SQLWATCH panels' requiresDatabase removed AND their titles edited: an UNEDITED pre-lane body is
// re-based to the tagged one by the config service's own startup migrator (the superseded entries; measured
// 2026-09-30 06:40, the first pre-lane run got the tag back), so the install the guard alone must protect
// (C5a) is one whose operator edited those panels. The test also asserts that re-base of the unedited body. The no-access arm needs a SQL login named
// sqlt_plain with no SQLWATCH user; it is read under EXECUTE AS LOGIN = N'sqlt_plain' on a Pooling=false
// Windows-auth connection, then REVERT, exactly as the AlertCorrectnessLive class does (AlertCorrectnessLiveTests.cs).
//
// READ-ONLY on the server: SELECTs, xp_readerrorlog, EXECUTE AS/REVERT, and ONE ChangeDatabase to a
// database name that cannot exist (a GUID), which is the C14 measurement and names no real database. It
// never names SQLWATCH at login: that is what it measures. Error-log lines are counted for THIS test's own
// login only (SUSER_SNAME() of its connection), because the deployed service on this box runs as
// NT SERVICE\SQLTriage against the same instances and can add SQLWATCH lines inside any window.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class OptionalDatabaseLiveTests
{
    private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
    private const string PrelaneVar = "SQLTRIAGE_LIVE_PRELANE_CONFIG";
    private static readonly string[] LivewaitsSqlwatchPanels = { "waits.timeseries_category", "waits.details" };

    private readonly ITestOutputHelper _out;
    public OptionalDatabaseLiveTests(ITestOutputHelper output) => _out = output;

    private static string Plain(string instance) => new SqlConnectionStringBuilder
    {
        DataSource = instance,
        InitialCatalog = "master",
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Pooling = false,
        ConnectTimeout = 10,
        ApplicationName = "SQLTriage-live-test",
    }.ConnectionString;

    private async Task<(string Login, DateTime ServerNow, bool HasSqlWatch)> WhoAndWhen(string instance)
    {
        await using var c = new SqlConnection(Plain(instance));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT SUSER_SNAME(), GETDATE(), CASE WHEN DB_ID(N'SQLWATCH') IS NULL THEN 0 ELSE 1 END;";
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.GetDateTime(1), r.GetInt32(2) == 1);
    }

    /// <summary>xp_readerrorlog on the CURRENT log: lines holding both strings between start and end,
    /// optionally only those that also name <paramref name="login"/>.</summary>
    private static async Task<List<(DateTime At, string Text)>> ErrorLogLines(string instance, string s1, string s2,
        DateTime start, DateTime end, string? login)
    {
        var lines = new List<(DateTime, string)>();
        await using var c = new SqlConnection(Plain(instance));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "EXEC master.dbo.xp_readerrorlog 0, 1, @s1, @s2, @start, @end, N'asc';";
        cmd.Parameters.Add(new SqlParameter("@s1", System.Data.SqlDbType.NVarChar, 256) { Value = s1 });
        cmd.Parameters.Add(new SqlParameter("@s2", System.Data.SqlDbType.NVarChar, 256) { Value = s2 });
        cmd.Parameters.Add(new SqlParameter("@start", System.Data.SqlDbType.DateTime) { Value = start });
        cmd.Parameters.Add(new SqlParameter("@end", System.Data.SqlDbType.DateTime) { Value = end });
        cmd.CommandTimeout = 60;
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var text = r.GetString(2);
            if (login == null || text.Contains("'" + login + "'", StringComparison.OrdinalIgnoreCase))
                lines.Add((r.GetDateTime(0), text));
        }
        return lines;
    }

    // ── Premises (⟂), measured and printed ───────────────────────────────────────────────────────

    [LiveFact(InstanceVar)]
    public async Task Premises_errorlog_window_sqlt_plain_and_auto_close_are_measured()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var (login, now, hasSqlWatch) = await WhoAndWhen(instance);
        _out.WriteLine($"PREMISE instance={instance} login={login} server_now={now:O} SQLWATCH_exists={hasSqlWatch}");

        // xp_readerrorlog's start/end: an empty window returns nothing; a window over the whole current log returns
        // every SQLWATCH login failure it holds; a window that starts after all of them returns none.
        var all = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", new DateTime(2000, 1, 1), now.AddMinutes(1), null);
        var empty = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", now.AddMinutes(1), now.AddMinutes(2), null);
        _out.WriteLine($"PREMISE xp_readerrorlog current log, 'Failed to open'+'SQLWATCH': whole-log window={all.Count}, future window={empty.Count}");
        if (all.Count > 0)
        {
            var first = all[0].At;
            var last = all[^1].At;
            var inside = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", first, last, null);
            var after = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", last.AddSeconds(1), now.AddMinutes(1), null);
            _out.WriteLine($"PREMISE first={first:O} last={last:O} [first,last] window={inside.Count} (after last)={after.Count}");
            foreach (var g in all.GroupBy(l => System.Text.RegularExpressions.Regex.Match(l.Text, "user '([^']*)'").Groups[1].Value))
                _out.WriteLine($"PREMISE   by login '{g.Key}': {g.Count()} line(s), last {g.Max(x => x.At):O}");
            Assert.Equal(all.Count, inside.Count);
            Assert.Empty(after);
        }
        Assert.Empty(empty);

        await using var c = new SqlConnection(Plain(instance));
        await c.OpenAsync();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sys.server_principals WHERE name = N'sqlt_plain';";
            _out.WriteLine($"PREMISE sqlt_plain exists: {(int)(await cmd.ExecuteScalarAsync())! == 1}");
        }
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name, state_desc, is_auto_close_on, HAS_DBACCESS(name) FROM sys.databases ORDER BY name;";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                _out.WriteLine($"PREMISE db {r.GetString(0)} state={r.GetString(1)} auto_close={r.GetBoolean(2)} has_dbaccess={(r.IsDBNull(3) ? "NULL" : r.GetInt32(3).ToString())}");
        }
    }

    [LiveFact(InstanceVar)]
    public async Task ChangeDatabase_to_a_database_that_does_not_exist_is_measured()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var (login, before, _) = await WhoAndWhen(instance);
        var name = "sqlt_no_such_db_" + Guid.NewGuid().ToString("N");

        await using (var c = new SqlConnection(Plain(instance)))
        {
            await c.OpenAsync();
            var ex = Assert.ThrowsAny<SqlException>(() => c.ChangeDatabase(name));
            _out.WriteLine($"PREMISE ChangeDatabase('{name}') -> SqlException number={ex.Number} class={ex.Class} state={ex.State}: {ex.Message}");
        }

        await Task.Delay(1500);   // the error log is written asynchronously to the statement
        var (_, after, _) = await WhoAndWhen(instance);
        var byName = await ErrorLogLines(instance, name, "", before.AddSeconds(-2), after.AddSeconds(2), null);
        var failures = await ErrorLogLines(instance, "Login failed", login, before.AddSeconds(-2), after.AddSeconds(2), null);
        _out.WriteLine($"PREMISE error-log lines naming '{name}' in the window: {byName.Count}; 'Login failed' lines for {login}: {failures.Count}");
        foreach (var l in byName) _out.WriteLine("PREMISE   " + l.At.ToString("O") + " " + l.Text);
    }

    [LiveFact(InstanceVar)]
    public async Task The_no_access_arm_is_refused_by_the_guards_own_read_as_sqlt_plain()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var (_, _, hasSqlWatch) = await WhoAndWhen(instance);

        await using var c = new SqlConnection(Plain(instance));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "EXECUTE AS LOGIN = N'sqlt_plain'; " + OptionalDatabaseGuard.AvailabilitySql + " REVERT;";
        cmd.Parameters.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = "SQLWATCH" });
        OptionalDatabaseRow row;
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            Assert.True(await r.ReadAsync());
            row = new OptionalDatabaseRow(
                r.IsDBNull(0) ? null : r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? null : Convert.ToInt32(r.GetValue(2)), r.IsDBNull(3) ? null : r.GetBoolean(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5));
        }
        var state = OptionalDatabaseGuard.Decide("SQLWATCH", row);
        _out.WriteLine($"NOACCESS instance={instance} SQLWATCH_exists={hasSqlWatch} as sqlt_plain: {row} -> {state}");
        Assert.NotEqual(OptionalDatabaseState.Available, state);
        if (hasSqlWatch) Assert.Equal(OptionalDatabaseState.NoAccess, state);
        else Assert.Equal(OptionalDatabaseState.Absent, state);
    }

    // ── The acceptance ────────────────────────────────────────────────────────────────────────────

    [LiveFact(InstanceVar)]
    public async Task Livewaits_SQLWATCH_panels_and_the_discovery_probe_write_no_SQLWATCH_login_failure()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var prelane = Environment.GetEnvironmentVariable(PrelaneVar) == "1";
        var (login, start, hasSqlWatch) = await WhoAndWhen(instance);
        var baseline = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", start.AddHours(-1), start, login);

        var dir = Path.Combine(Path.GetTempPath(), "odl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "dashboard-config.json");
            var shipped = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json"));
            if (prelane)
            {
                // An UNEDITED pre-lane body is re-based by the service's own startup migrator (C5b), so it
                // arrives tagged. No SQL here: this is the config load alone.
                var uneditedDir = Path.Combine(dir, "unedited");
                Directory.CreateDirectory(uneditedDir);
                var uneditedPath = Path.Combine(uneditedDir, "dashboard-config.json");
                File.WriteAllText(uneditedPath, WithoutPanelTags(shipped, operatorEdited: false));
                var migrated = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance,
                    uneditedPath, Path.Combine(uneditedDir, "dashboard-config.backup.json"), watchForChanges: false);
                foreach (var id in LivewaitsSqlwatchPanels)
                {
                    _out.WriteLine($"MIGRATOR unedited pre-lane {id}: requiresDatabase after load = {migrated.GetPanelRequiresDatabase(id) ?? "(unset)"}");
                    Assert.Equal("SQLWATCH", migrated.GetPanelRequiresDatabase(id));
                }
            }
            File.WriteAllText(configPath, prelane ? WithoutPanelTags(shipped, operatorEdited: true) : shipped);
            var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance,
                configPath, Path.Combine(dir, "dashboard-config.backup.json"), watchForChanges: false);
            foreach (var id in LivewaitsSqlwatchPanels)
                _out.WriteLine($"CONFIG {(prelane ? "PRE-LANE" : "SHIPPED")} {id}: requiresDatabase={configService.GetPanelRequiresDatabase(id) ?? "(unset)"} defaultDatabase={configService.GetEffectiveDefaultDatabase(id)}");

            var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                connectionsFilePath: Path.Combine(dir, "server-connections.json"));
            var record = new ServerConnection
            {
                ServerNames = instance,
                UseWindowsAuthentication = true,
                TrustServerCertificate = true,
                IsEnabled = true,
                HasSqlWatch = true,   // the old default would have opened SQLWATCH for this record
            };
            Assert.True(manager.AddConnection(record).Succeeded);
            // No current server is set (AddConnection does not set one), so no database override applies and each
            // panel resolves to its own defaultDatabase, as it does after livewaits' own load forces "master".
            var factory = new SqlServerConnectionFactory(manager,
                new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance), fallbackConnectionString: null);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var executor = new QueryExecutor(factory, configService, configuration, manager, new ResilienceService());

            OptionalDatabaseGuard.Shared.Clear();

            // The dashboard's panel gate, as CheckPanelDatabasesAsync asks it.
            var lw = configService.Config.Dashboards.Single(d => d.Id == "livewaits");
            var needed = PanelDatabaseGate.DistinctPanelRequirements(lw.AllPanels(), lw.RequiresDatabase);
            foreach (var db in needed)
                _out.WriteLine($"GATE {db}: {await factory.GetDatabaseStateAsync(db)}");
            if (!prelane) Assert.Contains("SQLWATCH", needed);
            else Assert.Empty(needed);

            // The panels, driven directly (they are on the second tab, so a dashboard load would not run them).
            var filter = new DashboardFilter { TimeFrom = DateTime.Now.AddHours(-1), TimeTo = DateTime.Now };
            foreach (var id in LivewaitsSqlwatchPanels)
            {
                try
                {
                    using var dt = await executor.ExecuteQueryAsync(id, filter);
                    _out.WriteLine($"PANEL {id}: {dt.Rows.Count} row(s)");
                    Assert.True(hasSqlWatch, $"{id} returned data on an instance with no SQLWATCH");
                }
                catch (OptionalDatabaseUnavailableException ex)
                {
                    _out.WriteLine($"PANEL {id}: UNAVAILABLE {ex.Unavailable.State}: {ex.Message}");
                    Assert.False(hasSqlWatch, $"{id} was refused on an instance that HAS SQLWATCH: {ex.Message}");
                }
            }

            // The parameterless default of a record saved with HasSqlWatch=true.
            await using (var dflt = (SqlConnection)factory.CreateConnection())
            {
                await dflt.OpenAsync();
                _out.WriteLine($"DEFAULT CreateConnection() of a HasSqlWatch record opened database {dflt.Database}");
                Assert.Equal("master", dflt.Database);
            }

            // The discovery probe, through the real discovery loop.
            var discovery = new SqlWatchInstanceDiscovery(manager);
            var found = await discovery.DiscoverAsync((conn, ct) => executor.GetSqlWatchInstanceNamesAsync(conn, null, ct));
            _out.WriteLine($"DISCOVERY connections with SQLWATCH: {found.ConnectionsWithSqlWatch.Count}; instances: {string.Join(", ", found.Instances)}");

            await Task.Delay(2000);   // let the error log catch up
            var (_, end, _) = await WhoAndWhen(instance);
            var during = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", start, end.AddSeconds(1), login);
            var anyLogin = await ErrorLogLines(instance, "Failed to open", "SQLWATCH", start, end.AddSeconds(1), null);
            _out.WriteLine($"ERRORLOG instance={instance} login={login} window={start:O}..{end:O} "
                + $"baseline(1h before, this login)={baseline.Count} NEW(this login)={during.Count} new(any login)={anyLogin.Count} "
                + $"mode={(prelane ? "PRE-LANE bodies" : "SHIPPED bodies")}");
            foreach (var l in anyLogin) _out.WriteLine("ERRORLOG   " + l.At.ToString("O") + " " + l.Text);
            Assert.Empty(during);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    /// <summary>The shipped config with the two livewaits SQLWATCH panels' requiresDatabase removed (the pre-lane
    /// body), and, when <paramref name="operatorEdited"/>, their titles edited so the migrator leaves them as the
    /// operator left them.</summary>
    private static string WithoutPanelTags(string configJson, bool operatorEdited)
    {
        var root = JsonNode.Parse(configJson)!.AsObject();
        foreach (var d in root["dashboards"]!.AsArray())
        {
            if ((string?)d!["id"] != "livewaits") continue;
            foreach (var t in d["tabs"]!.AsArray())
                foreach (var p in t!["panels"]!.AsArray())
                    if (LivewaitsSqlwatchPanels.Contains((string?)p!["id"]))
                    {
                        p.AsObject().Remove("requiresDatabase");
                        if (operatorEdited) p["title"] = (string?)p["title"] + " (edited)";
                    }
        }
        return root.ToJsonString();
    }
}
