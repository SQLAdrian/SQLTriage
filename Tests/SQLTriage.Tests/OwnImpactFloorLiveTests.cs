/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, small-build gate step C2-12 (c): the live proof M5 as replaced by
/// critic ruling C2-01, on .\NEW2022 ONLY (claimed by the main loop through meta tools/lanes/sql-instance.sh).
///
/// <para>INVOCATION: armed by <c>SQLTRIAGE_OWN_IMPACT_FLOOR</c> = a scratch folder (the log, the JSON, the scratch store and the
/// XE file go there). Unarmed it SKIPS (<see cref="LiveFactAttribute"/>; census LiveHarnessArmingIlCensusTests). The HARNESS
/// creates ONE Extended Events session (<see cref="XeName"/>: sql_batch_completed and rpc_completed with the actions client_pid,
/// client_hostname and client_app_name, filtered on application names starting SQLTriage) and always drops it; the PRODUCT
/// creates nothing (M4). The XE file target needs a folder the NEW2022 service account can write; if it cannot, the harness
/// falls back to a ring_buffer target and says so.</para>
///
/// <para>ONE process, 10 minutes: (1) the bake-off workload: every enabled standard shipped alert query every 30 s through
/// <see cref="SqlConnectionPoolService"/> (Application Name SQLTriage, pooled; 4 at a time, step 0's RunspacePool of 4); (2) the
/// BUILT <see cref="OwnImpactCollectorService"/> sampling every 10 s into a store under the armed folder; (3) a REFERENCE sampler,
/// candidate (a) of step 0's bakeoff.ps1 ported as test code, on its own non-pooled connection whose name is not a SQLTriage
/// name, at the same 10 s: per (session_id, login_time) of app SQLTriage and this pid, the highest cpu_time seen minus the
/// value at its first sample.</para>
///
/// <para>PASS when (i) the product's this-process CPU is at most the XE CPU of this pid over app names SQLTriage and SQLTriage-*
/// (a floor never exceeds the truth); (ii) the product's this-process CPU minus its method CPU is within 5% or 200 ms, whichever
/// is larger, of the reference sampler's total; (iii) the product's method CPU is within 10% or 20 ms of the XE CPU of app
/// SQLTriage-OwnImpact and this pid. The product/XE ratio is RECORDED, not judged. XE cpu_time is MICROSECONDS.</para>
/// </summary>
public sealed class OwnImpactFloorLiveTests : IDisposable
{
    private const string Var = "SQLTRIAGE_OWN_IMPACT_FLOOR";
    private const string Server = @".\NEW2022";
    private const string XeName = "sqlt_ownimpact_floor_live";
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(10);
    private const int WorkloadEverySamples = 3;   // 30 s
    private const int WorkloadParallel = 4;

    private readonly ITestOutputHelper _out;
    private readonly List<IDisposable> _owned = new();
    private string _logPath = "";

    public OwnImpactFloorLiveTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
    }

    private void L(string s)
    {
        _out.WriteLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    private static string Cs(string app, bool pooled) => new SqlConnectionStringBuilder
    {
        DataSource = Server, IntegratedSecurity = true, TrustServerCertificate = true, InitialCatalog = "master",
        ConnectTimeout = 15, ApplicationName = app, Pooling = pooled,
    }.ConnectionString;

    private static async Task Exec(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Candidate (a) of bakeoff.ps1, ported: per incarnation of an app-SQLTriage session of this pid and host, the
    /// highest cpu_time seen minus the value at the reference's first sample (a key first seen later counts from 0).</summary>
    private sealed class Reference
    {
        private readonly Dictionary<(int, DateTime), long> _first = new();
        private readonly Dictionary<(int, DateTime), long> _max = new();
        private bool _baselined;
        public int Samples { get; private set; }

        public async Task SampleAsync(SqlConnection c)
        {
            await using var cmd = new SqlCommand(
                "SELECT session_id, login_time, CAST(cpu_time AS bigint) FROM sys.dm_exec_sessions "
                + "WHERE program_name = N'SQLTriage' AND host_process_id = @pid AND host_name = @host;", c) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("@pid", Environment.ProcessId);
            cmd.Parameters.AddWithValue("@host", Environment.MachineName);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var key = (Convert.ToInt32(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), r.GetDateTime(1));
                var cpu = r.GetInt64(2);
                if (!_baselined) _first[key] = cpu;
                _max[key] = _max.TryGetValue(key, out var m) ? Math.Max(m, cpu) : cpu;
            }
            _baselined = true;
            Samples++;
        }

        public long TotalMs => _max.Sum(kv => kv.Value - (_first.TryGetValue(kv.Key, out var f) ? f : 0));
        public int Keys => _max.Count;
    }

    [LiveFact(Var)]
    public async Task New2022_the_built_floor_stays_under_XE_and_matches_the_reference_sampler()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        _logPath = Path.Combine(folder, $"own-impact-floor-{stamp}.txt");
        var pid = Environment.ProcessId;
        L($"=== {Server} {DateTime.UtcNow:o} pid {pid} host {Environment.MachineName}");

        await using var control = new SqlConnection(Cs("OwnImpactFloorLiveControl", pooled: false));
        await control.OpenAsync();
        await using (var who = new SqlCommand("SELECT @@SERVERNAME;", control))
        {
            var name = Convert.ToString(await who.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            L($"server {name}");
            Assert.True(name.EndsWith("NEW2022", StringComparison.OrdinalIgnoreCase) || name.EndsWith("OLD2017", StringComparison.OrdinalIgnoreCase),
                $"refused: the harness may create its XE session on NEW2022 or OLD2017 only, not {name}");
        }

        string xeTarget;
        var xeDir = Path.Combine(folder, "xe-" + stamp);
        Directory.CreateDirectory(xeDir);
        const string events =
            "ADD EVENT sqlserver.sql_batch_completed(ACTION(sqlserver.client_pid, sqlserver.client_hostname, sqlserver.client_app_name) "
            + "WHERE ([sqlserver].[like_i_sql_unicode_string]([sqlserver].[client_app_name], N'SQLTriage%'))), "
            + "ADD EVENT sqlserver.rpc_completed(ACTION(sqlserver.client_pid, sqlserver.client_hostname, sqlserver.client_app_name) "
            + "WHERE ([sqlserver].[like_i_sql_unicode_string]([sqlserver].[client_app_name], N'SQLTriage%')))";
        var drop = $"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{XeName}') DROP EVENT SESSION [{XeName}] ON SERVER;";
        var stop = $"IF EXISTS (SELECT 1 FROM sys.dm_xe_sessions WHERE name = N'{XeName}') ALTER EVENT SESSION [{XeName}] ON SERVER STATE = STOP;";
        var result = new Dictionary<string, object?>();
        try
        {
            await Exec(control, drop);
            var xeFile = Path.Combine(xeDir, XeName + ".xel").Replace("'", "''");
            try
            {
                await Exec(control, $"CREATE EVENT SESSION [{XeName}] ON SERVER {events} ADD TARGET package0.event_file(SET filename = N'{xeFile}', max_file_size = 100) "
                    + "WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, EVENT_RETENTION_MODE = NO_EVENT_LOSS);");
                await Exec(control, $"ALTER EVENT SESSION [{XeName}] ON SERVER STATE = START;");
                xeTarget = "event_file";
            }
            catch (SqlException ex)
            {
                L($"XE event_file failed ({ex.Number}: {ex.Message}); falling back to ring_buffer");
                await Exec(control, drop);
                await Exec(control, $"CREATE EVENT SESSION [{XeName}] ON SERVER {events} ADD TARGET package0.ring_buffer(SET max_memory = 65536, max_events_limit = 0) "
                    + "WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, MAX_MEMORY = 65536 KB, EVENT_RETENTION_MODE = NO_EVENT_LOSS);");
                await Exec(control, $"ALTER EVENT SESSION [{XeName}] ON SERVER STATE = START;");
                xeTarget = "ring_buffer";
            }
            L($"XE started, target {xeTarget}");

            // (1) the workload
            var alerts = AlertQueryCensusSource.EnabledStandard(AlertQueryCensusSource.Shipped())
                .Where(a => !string.IsNullOrWhiteSpace(a.Query)).ToList();
            var serverConn = new ServerConnection { ServerNames = Server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 15 };
            var workCs = serverConn.GetConnectionString(Server, "master");
            Assert.Equal("SQLTriage", new SqlConnectionStringBuilder(workCs).ApplicationName);
            var pool = new SqlConnectionPoolService(new ConfigurationBuilder().Build(), NullLogger<SqlConnectionPoolService>.Instance);
            _owned.Add(pool);
            var gate = new SemaphoreSlim(WorkloadParallel, WorkloadParallel);
            var requests = 0;
            var errors = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var work = new List<Task>();
            async Task RunAlert(AlertDefinition a)
            {
                await gate.WaitAsync();
                IDbConnection? c = null;
                try
                {
                    c = await pool.GetConnectionAsync(workCs);
                    await Task.Run(() =>
                    {
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = SqlSessionSafety.DefaultPrefix + a.Query;
                        cmd.CommandTimeout = 30;
                        using var r = cmd.ExecuteReader();
                        do { while (r.Read()) { } } while (r.NextResult());
                    });
                }
                catch (Exception ex) { errors.TryAdd(a.Id, ex.GetType().Name + ": " + ex.Message); }
                finally
                {
                    if (c is not null) pool.ReturnConnection(c, workCs);
                    Interlocked.Increment(ref requests);
                    gate.Release();
                }
            }

            // (2) the built collector, 10 s, store under the armed folder; the hour seam keeps the run in one hour
            var db = Path.Combine(folder, $"governance-history-own-impact-floor-{stamp}.db");
            var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: db);
            _owned.Add(store);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OwnImpact:SampleSeconds"] = "10" }).Build();
            var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
                connectionsFilePath: Path.Combine(folder, $"sc-{Guid.NewGuid():N}.json"));
            var svc = new OwnImpactCollectorService(NullLogger<OwnImpactCollectorService>.Instance, manager, store, config);
            _owned.Add(svc);
            Assert.Equal(SampleEvery, svc.LiveTickInterval);
            TimeSpan? shift = null;
            var closing = false;
            svc.HourClockForTests = t =>
            {
                shift ??= OwnImpactMath.HourStart(t).AddSeconds(30) - t;
                return t + shift.Value + (closing ? TimeSpan.FromHours(1) : TimeSpan.Zero);
            };

            // (3) the reference sampler
            await using var refConn = new SqlConnection(Cs("OwnImpactFloorReference", pooled: false));
            await refConn.OpenAsync();
            var reference = new Reference();

            var sw = Stopwatch.StartNew();
            var k = 0;
            for (; sw.Elapsed < Duration; k++)
            {
                if (k % WorkloadEverySamples == 0)
                    foreach (var a in alerts.OrderBy(_ => Random.Shared.Next())) work.Add(RunAlert(a));
                var o = await svc.CollectServerAsync(serverConn, Server, CancellationToken.None);
                await reference.SampleAsync(refConn);
                if (!o.Good) L($"sample {k}: product sample failed: {o.Reason}");
                if (k % 6 == 0) L($"sample {k} at {sw.Elapsed.TotalSeconds:F0} s: requests {Volatile.Read(ref requests)}, errors {errors.Count}");
                var due = SampleEvery * (k + 1);
                if (due > sw.Elapsed) await Task.Delay(due - sw.Elapsed);
            }
            await Task.WhenAll(work);
            var finalSample = await svc.CollectServerAsync(serverConn, Server, CancellationToken.None);
            await reference.SampleAsync(refConn);
            closing = true;
            var close = await svc.CollectServerAsync(serverConn, Server, CancellationToken.None);
            var row = Assert.Single(close.Closed);
            L($"workload done: {requests} requests, {errors.Count} alert ids failed; product samples {k + 1} (+1 closing), last good {finalSample.Good}");
            foreach (var e in errors) L($"  alert error {e.Key}: {e.Value}");
            L("row " + JsonSerializer.Serialize(row));

            // the XE truth
            await Task.Delay(TimeSpan.FromSeconds(3));
            const string shred = "SELECT x.value('(event/@name)[1]','nvarchar(60)'), "
                + "ISNULL(x.value('(event/data[@name=\"cpu_time\"]/value)[1]','bigint'), 0), "
                + "ISNULL(x.value('(event/action[@name=\"client_pid\"]/value)[1]','bigint'), -1), "
                + "x.value('(event/action[@name=\"client_hostname\"]/value)[1]','nvarchar(256)'), "
                + "x.value('(event/action[@name=\"client_app_name\"]/value)[1]','nvarchar(256)') FROM ";
            string source;
            if (xeTarget == "ring_buffer")
            {
                source = "(SELECT n.query('.') AS x FROM (SELECT CAST(t.target_data AS xml) AS td FROM sys.dm_xe_session_targets t "
                    + $"JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address WHERE s.name = N'{XeName}' AND t.target_name = N'ring_buffer') r "
                    + "CROSS APPLY r.td.nodes('RingBufferTarget/event') q(n)) z;";
            }
            else
            {
                await Exec(control, stop);
                var pattern = Path.Combine(xeDir, XeName + "*.xel").Replace("'", "''");
                source = $"(SELECT CAST(event_data AS xml) AS x FROM sys.fn_xe_file_target_read_file(N'{pattern}', NULL, NULL, NULL)) z;";
            }
            var xe = new List<(string Ev, long CpuUs, long Pid, string? Host, string? App)>();
            await using (var cmd = new SqlCommand(shred + source, control) { CommandTimeout = 300 })
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync())
                    xe.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            await Exec(control, stop);

            double Ms(IEnumerable<(string Ev, long CpuUs, long Pid, string? Host, string? App)> rows) => rows.Sum(x => x.CpuUs) / 1000.0;
            var xeOwn = Ms(xe.Where(x => x.Pid == pid && LiveSampleMath.IsSqlTriageApp(x.App)));
            var xeMethod = Ms(xe.Where(x => x.Pid == pid && x.App == OwnImpactSql.ApplicationName));
            var xeWorkload = Ms(xe.Where(x => x.Pid == pid && x.App == "SQLTriage"));
            var xeOtherPid = Ms(xe.Where(x => x.Pid != pid));
            var process = row.ProcessCpuMs ?? -1;
            var method = row.MethodCpuMs ?? -1;
            var refMs = reference.TotalMs;
            var marginII = Math.Max(0.05 * refMs, 200);
            var marginIII = Math.Max(0.10 * xeMethod, 20);
            var passI = process <= xeOwn;
            var passII = Math.Abs(process - method - refMs) <= marginII;
            var passIII = Math.Abs(method - xeMethod) <= marginIII;
            L($"XE ({xeTarget}, {xe.Count} rows): this pid, SQLTriage names {xeOwn:F1} ms (workload {xeWorkload:F1}, method {xeMethod:F1}); other pids {xeOtherPid:F1} ms");
            L($"product: process {process} ms, method {method} ms, computer {row.ComputerCpuMs} ms, all {row.AllCpuMs} ms, covered {row.CoveredSeconds} s, samples {row.Samples}, status {row.Status}");
            L($"reference (candidate a, 10 s, {reference.Samples} samples, {reference.Keys} keys): {refMs} ms");
            L($"(i) product process {process} <= XE {xeOwn:F1}: {passI}; (ii) |product process - method - reference| = {Math.Abs(process - method - refMs)} <= {marginII:F1}: {passII}; "
              + $"(iii) |method - XE method| = {Math.Abs(method - xeMethod):F1} <= {marginIII:F1}: {passIII}; recorded ratio product/XE {(xeOwn > 0 ? process / xeOwn : double.NaN):F3}; "
              + $"truncation bound 0.5 ms a request x {requests} = {0.5 * requests:F0} ms");

            result = new Dictionary<string, object?>
            {
                ["server"] = Server, ["pid"] = pid, ["host"] = Environment.MachineName, ["duration_s"] = sw.Elapsed.TotalSeconds,
                ["alerts_per_tick"] = alerts.Count, ["requests"] = requests, ["error_ids"] = errors.Keys.ToList(),
                ["xe"] = new { target = xeTarget, rows = xe.Count, own_cpu_ms = xeOwn, workload_cpu_ms = xeWorkload, method_cpu_ms = xeMethod, other_pid_cpu_ms = xeOtherPid },
                ["product_row"] = row, ["reference_cpu_ms"] = refMs, ["reference_samples"] = reference.Samples, ["reference_keys"] = reference.Keys,
                ["ratio_product_to_xe"] = xeOwn > 0 ? (double?)(process / xeOwn) : null,
                ["truncation_bound_ms"] = 0.5 * requests,
                ["pass"] = new { i = passI, ii = passII, iii = passIII, margin_ii_ms = marginII, margin_iii_ms = marginIII },
            };
            File.WriteAllText(Path.Combine(folder, $"own-impact-floor-{stamp}.json"),
                JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));

            Assert.True(OwnImpactMath.IsMeasured(row.Status), $"status {row.Status}");
            Assert.True(passI, $"(i) the product's floor {process} ms exceeds the XE truth {xeOwn:F1} ms: a floor never exceeds the truth");
            Assert.True(passII, $"(ii) product process minus method {process - method} ms vs the reference {refMs} ms: more than {marginII:F1} ms apart");
            Assert.True(passIII, $"(iii) product method {method} ms vs XE method {xeMethod:F1} ms: more than {marginIII:F1} ms apart");
            L($"=== {Server} PASS");
        }
        finally
        {
            try
            {
                await Exec(control, stop);
                await Exec(control, drop);
                await using var chk = new SqlCommand(
                    $"SELECT (SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = N'{XeName}') + (SELECT COUNT(*) FROM sys.dm_xe_sessions WHERE name = N'{XeName}');", control);
                L($"XE DROPPED CHECK: {await chk.ExecuteScalarAsync()} session(s) left (expected 0)");
            }
            catch (Exception ex) { L($"XE drop FAILED: {ex.Message}"); }
        }
    }
}
