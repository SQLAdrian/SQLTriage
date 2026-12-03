/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>
    /// Service for checking server health status.
    /// Maintains a persistent dictionary of <see cref="ServerHealthStatus"/> objects
    /// so that delta-tracked counters (deadlocks) survive across refresh cycles.
    /// <para><b>Invariants (lane healthcheck-single-batch-and-honest-online, 2026-10-23):</b></para>
    /// <para>I1 HONEST ONLINE. Once a connection to the server has OPENED, no query refusal and no statement error
    /// marks the server offline: IsOnline stays true and every part that could not be read is NAMED as unmeasured
    /// with its reason. Only a severity 20+ error (the connection is gone) after open, or a SqlException before
    /// open, is offline; a non-SQL failure before open (our own pool busy, shutdown, a bad connection string) is
    /// OUR side and leaves IsOnline as it was. The whole table lives in ONE method, <see cref="ApplyPollOutcome"/>,
    /// the only writer of <c>ServerHealthStatus.IsOnline</c>. Guards: HealthCheckHonestOnlineTests (the table) and
    /// HealthCheckOnlineWriterCensusTests (every set_IsOnline call site in the product IL).</para>
    /// <para>I2 ONE SAFE ROUND TRIP. Every DMV read of one poll is ONE command text: SqlSessionSafety.DefaultPrefix
    /// then the sections, read with NextResult. Each section runs through sp_executesql inside its own TRY/CATCH
    /// and returns exactly one status row, so one part's refusal or compile error is reported for that part and
    /// never loses the others. Guard: HealthCheckBatchTextTests (prefix, one ExecuteReader, no sqlwatch_ and no
    /// sys.dm_tran_locks) and SessionSafetyCensusTests.</para>
    /// <para>I3 SHARED POOL. The connection is rented from SqlConnectionPoolService and returned in a finally
    /// (the WaitStatsService pattern); a direct SqlConnection only when no pool is injected.</para>
    /// <para>I4 NO BLIND SQLWATCH. Last blocking / deadlock come from SQLTriage's own BlockingHistoryService.</para>
    /// <para>I5 WINDOWED TOP WAIT. The top wait comes from WaitStatsHistoryService's stored 5-minute window;
    /// only when none exists the batch's since-restart total is used and the status says so. Never
    /// WaitStatsService.GetSnapshotAsync: it overwrites that service's own baseline.</para>
    /// </summary>
    public class HealthCheckService
    {
        /// <summary>The health batch's command timeout, in seconds (also the "timed out after" wording).</summary>
        internal const int CommandTimeoutSeconds = 10;

        /// <summary>R3: the stored wait window the top wait is read from, in minutes.</summary>
        internal const int TopWaitWindowMinutes = 5;

        private readonly IDbConnectionFactory _connectionFactory;
        private readonly ILogger<HealthCheckService>? _logger;
        private readonly SqlConnectionPoolService? _pool;
        private readonly WaitStatsHistoryService? _waitHistory;
        private readonly BlockingHistoryService? _blockingHistory;
        private readonly AlertDefinitionService? _alertDefinitions;

        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>
        /// Persistent health state per server name. The same object is reused across
        /// calls so that deadlock delta tracking works correctly.
        /// </summary>
        private readonly ConcurrentDictionary<string, ServerHealthStatus> _healthByServer = new(
            StringComparer.OrdinalIgnoreCase);

        /// <summary>Every dependency after the factory is OPTIONAL (8 test files construct this with a factory only).
        /// All four are registered unconditionally in AddSharedServices; HealthCheckHonestOnlineTests proves the
        /// container fills them, because an unregistered optional parameter would silently stay null.</summary>
        public HealthCheckService(
            IDbConnectionFactory connectionFactory,
            ILogger<HealthCheckService>? logger = null,
            SqlConnectionPoolService? pool = null,
            WaitStatsHistoryService? waitHistory = null,
            BlockingHistoryService? blockingHistory = null,
            AlertDefinitionService? alertDefinitions = null)
        {
            _connectionFactory = connectionFactory;
            _logger = logger;
            _pool = pool;
            _waitHistory = waitHistory;
            _blockingHistory = blockingHistory;
            _alertDefinitions = alertDefinitions;
        }

        internal bool HasPool => _pool != null;
        internal bool HasWaitHistory => _waitHistory != null;
        internal bool HasBlockingHistory => _blockingHistory != null;

        /// <summary>
        /// Returns the persisted health status for a server, or null if never checked.
        /// </summary>
        public ServerHealthStatus? GetCachedHealth(string serverName)
        {
            _healthByServer.TryGetValue(serverName, out var status);
            return status;
        }

        /// <summary>
        /// Returns all currently tracked server health statuses.
        /// </summary>
        public Dictionary<string, ServerHealthStatus> GetAllHealth()
        {
            return new Dictionary<string, ServerHealthStatus>(_healthByServer);
        }

        /// <summary>
        /// Returns a simple health summary suitable for K8s liveness/readiness probes.
        /// </summary>
        public (bool IsHealthy, string Status, Dictionary<string, bool> ServerStatus) GetHealthSummary()
        {
            var serverStatus = new Dictionary<string, bool>();
            var allHealthy = true;

            foreach (var kvp in _healthByServer)
            {
                var isOnline = (kvp.Value.IsOnline ?? false) && !kvp.Value.IsLoading;
                serverStatus[kvp.Key] = isOnline;
                if (!isOnline) allHealthy = false;
            }

            var status = allHealthy ? "Healthy" : "Degraded";
            if (_healthByServer.IsEmpty)
                status = "No servers configured";

            return (allHealthy, status, serverStatus);
        }

        // ── The batch (I2) ─────────────────────────────────────────────────

        /// <summary>The batch's status-row names, in batch order.</summary>
        internal static readonly (HealthPart Part, string Name)[] BatchParts =
        {
            (HealthPart.Memory, "memory"),
            (HealthPart.Blocking, "blocking"),
            (HealthPart.Threads, "threads"),
            (HealthPart.Deadlocks, "deadlocks"),
            (HealthPart.TopWait, "topwait"),
            (HealthPart.Cpu, "cpu"),
        };

        /// <summary>
        /// The sections of the health batch (everything after SqlSessionSafety.DefaultPrefix). Each section assigns
        /// its values to variables through EXEC sys.sp_executesql inside its own BEGIN TRY (no streaming SELECT
        /// inside TRY), then emits exactly ONE status row: part, error_number, error_message, values. A permission
        /// refusal (229/262/297/300), a lock timeout (1222) or a compile/name error (207/208, raised one level down
        /// by sp_executesql) is caught for that section only. A command timeout is a client-side attention and ends
        /// the rest of the batch: the parts already read keep their values (ApplyPollOutcome names the rest).
        /// The #57 live-found traps are kept, each at its section:
        /// <list type="bullet">
        /// <item>memory: 'Buffer Pool Size (KB)' does not exist on 2017/2022/2025, so buffer pool = 'Database pages'
        /// x 8 KB; cntr_value is bigint, so the arithmetic is CONVERTed to decimal (the old reader threw a cast
        /// error on every call). The Memory Manager object is matched as '%:Memory Manager%' because a named
        /// instance's object_name is 'MSSQL$NAME:Memory Manager', not 'SQLServer:Memory Manager' (this lane).</item>
        /// <item>blocking: TotalBlocked MEANING MOVED (this lane) from "lock requests waiting" (a full
        /// sys.dm_tran_locks scan) to "tasks blocked by another session" (sys.dm_os_waiting_tasks,
        /// blocking_session_id &gt; 0 and not itself); COUNT_BIG and "/ 1000.0" keep the reader's types.</item>
        /// <item>threads: 'desired_threads' / 'active_worker_count' are not real sys.dm_os_schedulers columns; the
        /// real ones are max_workers_count (sys.dm_os_sys_info) and current_workers_count - active_workers_count.</item>
        /// <item>deadlocks: 'Number of Deadlocks/sec' lives only under '...:Locks', instance '_Total' (never SUM the
        /// per-lock-type rows); object_name is padded nchar, so the LIKE needs its trailing '%'.</item>
        /// <item>top wait: sys.dm_os_wait_stats has wait_time_ms, not wait_time; idle waits are the canonical
        /// WaitCategoryClassifier list (lane live-wait-stats).</item>
        /// <item>cpu: the SQLProcessUtilization ring buffer (same technique as PowerEstimateService.ProbeAsync),
        /// never a fabricated proxy; no row means no sample yet, which is named, not faked.</item>
        /// </list>
        /// </summary>
        internal static readonly string BatchSections = BuildBatchSections();

        private static string BuildBatchSections()
        {
            var parts = new List<string>
            {
                "SET NOCOUNT ON;\nDECLARE @e int, @m nvarchar(4000);\n",
                Section("memory",
                    "DECLARE @bp decimal(18,2), @gm decimal(18,2), @rw int;",
                    "SELECT @bp = CONVERT(decimal(18,2), (SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Database pages' AND object_name LIKE '%Buffer Manager%') * 8 / 1024), "
                    + "@gm = CONVERT(decimal(18,2), (SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Granted Workspace Memory (KB)' AND object_name LIKE '%:Memory Manager%') / 1024), "
                    + "@rw = (SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE wait_type LIKE 'RESOURCE_SEMAPHORE_QUERY%');",
                    "@bp decimal(18,2) OUTPUT, @gm decimal(18,2) OUTPUT, @rw int OUTPUT",
                    "@bp = @bp OUTPUT, @gm = @gm OUTPUT, @rw = @rw OUTPUT",
                    ", @bp AS buffer_pool_mb, @gm AS granted_memory_mb, @rw AS requests_waiting_for_memory"),
                Section("blocking",
                    "DECLARE @tb bigint, @lb decimal(18,3);",
                    "SELECT @tb = (SELECT COUNT_BIG(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id > 0 AND blocking_session_id <> session_id), "
                    + "@lb = CONVERT(decimal(18,3), ISNULL((SELECT MAX(wait_time) FROM sys.dm_exec_requests WHERE blocking_session_id > 0 AND blocking_session_id <> session_id), 0) / 1000.0);",
                    "@tb bigint OUTPUT, @lb decimal(18,3) OUTPUT",
                    "@tb = @tb OUTPUT, @lb = @lb OUTPUT",
                    ", @tb AS total_blocked, @lb AS longest_blocked_seconds"),
                Section("threads",
                    "DECLARE @tt int, @at int, @tr int, @rt int;",
                    "SELECT @tt = (SELECT max_workers_count FROM sys.dm_os_sys_info), "
                    + "@at = (SELECT SUM(current_workers_count - active_workers_count) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'), "
                    + "@tr = (SELECT COUNT(*) FROM sys.dm_os_workers WHERE state = 'RUNNABLE'), "
                    + "@rt = (SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = 0 AND status = 'suspended');",
                    "@tt int OUTPUT, @at int OUTPUT, @tr int OUTPUT, @rt int OUTPUT",
                    "@tt = @tt OUTPUT, @at = @at OUTPUT, @tr = @tr OUTPUT, @rt = @rt OUTPUT",
                    ", @tt AS total_threads, @at AS available_threads, @tr AS threads_waiting_for_cpu, @rt AS requests_waiting_for_threads"),
                Section("deadlocks",
                    "DECLARE @dc bigint;",
                    "SELECT @dc = ISNULL((SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Number of Deadlocks/sec' AND object_name LIKE '%:Locks%' AND instance_name = '_Total'), 0);",
                    "@dc bigint OUTPUT",
                    "@dc = @dc OUTPUT",
                    ", @dc AS deadlock_count"),
                Section("topwait",
                    "DECLARE @tw nvarchar(60), @ts decimal(19,3);",
                    "SELECT TOP 1 @tw = wait_type, @ts = CONVERT(decimal(19,3), wait_time_ms / 1000.0) FROM sys.dm_os_wait_stats WHERE "
                    + WaitCategoryClassifier.IdleWaitsNotInSql("wait_type") + " ORDER BY wait_time_ms DESC;",
                    "@tw nvarchar(60) OUTPUT, @ts decimal(19,3) OUTPUT",
                    "@tw = @tw OUTPUT, @ts = @ts OUTPUT",
                    ", @tw AS wait_type, @ts AS wait_time_seconds"),
                Section("cpu",
                    "DECLARE @cr nvarchar(max);",
                    "SELECT TOP 1 @cr = record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%' ORDER BY [timestamp] DESC;",
                    "@cr nvarchar(max) OUTPUT",
                    "@cr = @cr OUTPUT",
                    ", @cr AS cpu_record"),
            };
            return string.Concat(parts);
        }

        private static string Section(string part, string declare, string inner, string paramDecl, string outputs, string columns)
            => "-- " + part + "\n"
             + "SELECT @e = NULL, @m = NULL;\n"
             + declare + "\n"
             + "BEGIN TRY\n"
             + "    EXEC sys.sp_executesql N'" + inner.Replace("'", "''") + "', N'" + paramDecl + "', " + outputs + ";\n"
             + "END TRY\n"
             + "BEGIN CATCH\n"
             + "    SELECT @e = ERROR_NUMBER(), @m = ERROR_MESSAGE();\n"
             + "END CATCH;\n"
             + "SELECT N'" + part + "' AS part, @e AS error_number, @m AS error_message" + columns + ";\n";

        // ── The poll ───────────────────────────────────────────────────────

        /// <summary>
        /// Polls live DMVs for one server and updates its persisted <see cref="ServerHealthStatus"/>.
        /// </summary>
        /// <param name="serverName">The server/instance name to poll (used both as the connection's
        /// data source and as the key into the persisted health dictionary).</param>
        /// <param name="connection">
        /// The <see cref="ServerConnection"/> that owns <paramref name="serverName"/> (per-server
        /// credentials/auth). REQUIRED for a multi-server estate — the arg-less
        /// <see cref="_connectionFactory"/> fallback below has no server argument, so calling it
        /// for two different servers would silently query the SAME connection twice and only
        /// label the results differently (#57, 2026-07-15: this was the dashboard's dead-and-wrong
        /// bug). Pass <paramref name="connection"/> whenever the caller knows which
        /// <see cref="ServerConnection"/> owns the server; the parameterless single-instance
        /// fallback exists only for callers with no multi-server topology configured.
        /// </param>
        public async Task<ServerHealthStatus> GetHealthStatusAsync(string serverName, ServerConnection? connection = null)
        {
            // Reuse existing object so deadlock delta tracking is preserved
            var health = _healthByServer.GetOrAdd(serverName, name => new ServerHealthStatus
            {
                ServerId = name,
                ServerName = name
            });

            health.IsLoading = true;
            health.LastUpdated = DateTime.Now;

            var read = new BatchOutcome();
            var connectionWasOpen = false;
            Exception? failure = null;
            try
            {
                IDbConnection? conn = null;
                string? connStr = null;
                var pooled = false;
                try
                {
                    if (connection != null)
                    {
                        connStr = connection.GetConnectionString(serverName, "master");
                        if (_pool != null)
                        {
                            conn = await _pool.GetConnectionAsync(connStr);
                            pooled = true;
                        }
                        else
                        {
                            var direct = new SqlConnection(connStr);
                            try { await direct.OpenAsync(); }
                            catch { direct.Dispose(); throw; }
                            conn = direct;
                        }
                    }
                    else
                    {
                        conn = await _connectionFactory.CreateConnectionAsync();
                    }

                    connectionWasOpen = true;   // I1: from here on, a refusal or a statement error is an answer
                    await ReadBatchAsync(conn, health, read);
                }
                finally
                {
                    if (conn != null)
                    {
                        if (pooled && _pool != null)
                            _pool.ReturnConnection(conn, connStr!);
                        else
                            try { conn.Dispose(); } catch { /* best effort */ }
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                _logger?.LogDebug(ex, "Health poll for {Server} ended early (connection opened: {Opened})", serverName, connectionWasOpen);
            }

            try
            {
                // I5: after the SQL connection is back in the pool; synchronous SQLite, so off this thread.
                if (connectionWasOpen) await ApplyTopWaitAsync(serverName, health, read);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Stored wait window read failed for {Server}", serverName);
            }

            try
            {
                var errorBefore = health.ErrorMessage;
                ApplyPollOutcome(health, connectionWasOpen, failure, read.Failures, read.Measured);
                // INV-LE R2-3: the Health page shows a LAN caller "the log has the details under server {name}" in place of
                // this stored text, so the log must carry it, once per change (not every poll).
                if (health.ErrorMessage is not null && health.ErrorMessage != errorBefore)
                    _logger?.LogWarning("Health poll for server {Server} failed: {Error}", serverName, SasRedactor.Redact(health.ErrorMessage));
                // One line per poll, for the under-load gate (tools/gate-load claims): Commands counts the SQL
                // commands this poll really executed, so "one round trip" is measured, not asserted.
                _logger?.LogDebug("Health poll done: {Server} online={Online} measured={Measured}/{Parts} commands={Commands}",
                    serverName, health.IsOnline, read.Measured.Count, Enum.GetValues<HealthPart>().Length, read.Commands);
                await ApplyLastSeenAsync(serverName, health, read);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Health poll bookkeeping failed for {Server}", serverName);
            }
            finally
            {
                health.IsLoading = false;
                health.LastUpdated = DateTime.Now;
            }

            return health;
        }

        /// <summary>What one batch read found, part by part.</summary>
        internal sealed class BatchOutcome
        {
            public Dictionary<HealthPart, string> Failures { get; } = new();
            public HashSet<HealthPart> Measured { get; } = new();
            public HashSet<HealthPart> Refused { get; } = new();
            public (string? Type, decimal Seconds)? CumulativeTopWait { get; set; }

            /// <summary>SQL commands this poll executed (one batch: 1). Logged per poll.</summary>
            public int Commands { get; set; }

            public void Fail(HealthPart part, string reason, bool refused = false)
            {
                Measured.Remove(part);
                Failures[part] = reason;
                if (refused) Refused.Add(part); else Refused.Remove(part);
            }

            public void Measure(HealthPart part)
            {
                Failures.Remove(part);
                Refused.Remove(part);
                Measured.Add(part);
            }
        }

        /// <summary>Runs the ONE health batch on an open connection and applies each part's status row.</summary>
        private static async Task ReadBatchAsync(IDbConnection conn, ServerHealthStatus health, BatchOutcome read)
        {
            using var cmd = (DbCommand)conn.CreateCommand();
            // Fixed probe timeout (D4 allow-list, CheckTimeoutCensusTests): the dashboard health batch, not an Audit Assessment check.
            cmd.CommandTimeout = CommandTimeoutSeconds;
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + BatchSections;
            read.Commands++;
            using var reader = await cmd.ExecuteReaderAsync();
            do
            {
                if (!await reader.ReadAsync()) continue;
                var part = PartOf(reader.IsDBNull(0) ? null : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture));
                if (part == null) continue;
                try
                {
                    if (!reader.IsDBNull(1))
                    {
                        var number = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                        var message = reader.IsDBNull(2) ? null : Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture);
                        read.Fail(part.Value, ReasonForServerError(number, message), IsRefusal(number));
                        continue;
                    }
                    var reason = ApplyPart(health, part.Value, reader, read);
                    if (reason == null) read.Measure(part.Value);
                    else read.Fail(part.Value, reason);
                }
                catch (Exception ex) when (ex is not DbException)
                {
                    // C5 reader side: a cast error in OUR code for this part marks only this part unmeasured.
                    read.Fail(part.Value, HealthCheckWording.ReasonReadFailed);
                }
            }
            while (await reader.NextResultAsync());
        }

        private static HealthPart? PartOf(string? name)
        {
            foreach (var (part, n) in BatchParts)
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return part;
            return null;
        }

        /// <summary>Writes ONE measured part's values (all read first, then assigned, so a cast error never half-writes
        /// a part). Returns a reason when the row is present but carries no reading. Never writes an unmeasured part (C2).</summary>
        private static string? ApplyPart(ServerHealthStatus health, HealthPart part, DbDataReader r, BatchOutcome read)
        {
            switch (part)
            {
                case HealthPart.Memory:
                {
                    var bp = Dec(r, 3); var gm = Dec(r, 4); var rw = Int(r, 5) ?? 0;
                    health.BufferPoolMb = bp;
                    health.GrantedMemoryMb = gm;
                    health.RequestsWaitingForMemory = rw;
                    return null;
                }
                case HealthPart.Blocking:
                {
                    var tb = Long(r, 3) ?? 0; var lb = Dec(r, 4) ?? 0;
                    health.TotalBlocked = tb;
                    health.LongestBlockedSeconds = lb;
                    return null;
                }
                case HealthPart.Threads:
                {
                    var tt = Int(r, 3) ?? 0; var at = Int(r, 4) ?? 0; var tr = Int(r, 5) ?? 0; var rt = Int(r, 6) ?? 0;
                    health.TotalThreads = tt;
                    health.AvailableThreads = at;
                    health.ThreadsWaitingForCpu = tr;
                    health.RequestsWaitingForThreads = rt;
                    return null;
                }
                case HealthPart.Deadlocks:
                {
                    var dc = Long(r, 3);
                    if (dc == null) return HealthCheckWording.ReasonNoAnswerForPart;
                    health.DeadlockCount = dc.Value;   // cumulative counter; delta tracked by ServerHealthStatus
                    return null;
                }
                case HealthPart.TopWait:
                {
                    var tw = r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3), CultureInfo.InvariantCulture);
                    var ts = Dec(r, 4) ?? 0;
                    read.CumulativeTopWait = (tw, ts);   // applied by ApplyTopWaitAsync: the stored window wins
                    return null;
                }
                case HealthPart.Cpu:
                {
                    var rec = r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3), CultureInfo.InvariantCulture);
                    if (!CpuRingRecord.TryParse(rec, out var cp, out _))
                        return HealthCheckWording.ReasonNoCpuSample;
                    health.CpuPercent = cp;
                    return null;
                }
                default:
                    return HealthCheckWording.ReasonNoAnswerForPart;
            }
        }

        private static decimal? Dec(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDecimal(r.GetValue(i), CultureInfo.InvariantCulture);
        private static int? Int(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);
        private static long? Long(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

        /// <summary>I5/C4/R3: the top wait from the stored 5-minute window when it exists, else the batch's
        /// since-restart total, with the source recorded either way.</summary>
        private async Task ApplyTopWaitAsync(string serverName, ServerHealthStatus health, BatchOutcome read)
        {
            SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals? window = null;
            if (_waitHistory != null)
            {
                var history = _waitHistory;
                var windowRead = await Task.Run(() => history.GetWindowTotals(serverName, TopWaitWindowMinutes));
                if (!windowRead.CouldNotRead)
                    window = windowRead.Value;
            }

            if (window != null)
            {
                var top = window.Waits.Where(w => w.WaitMs > 0).OrderByDescending(w => w.WaitMs).FirstOrDefault();
                health.TopWaitType = top?.WaitType;
                health.TopWaitDurationSeconds = top == null ? 0m : top.WaitMs / 1000m;
                health.TopWaitWindowMinutes = window.Minutes;
                health.TopWaitSource = TopWaitSource.Window;
                read.Measure(HealthPart.TopWait);
                return;
            }

            if (read.Measured.Contains(HealthPart.TopWait) && read.CumulativeTopWait is { } since)
            {
                health.TopWaitType = since.Type;
                health.TopWaitDurationSeconds = since.Seconds;
                health.TopWaitWindowMinutes = null;
                health.TopWaitSource = TopWaitSource.SinceRestart;
            }
        }

        /// <summary>What the poll's outcome did to the server's online state.</summary>
        internal enum OnlineDecision
        {
            /// <summary>The server answered: IsOnline true, unread parts named.</summary>
            Online,
            /// <summary>The server did not answer (before open), or the connection died (severity 20+).</summary>
            Offline,
            /// <summary>SQLTriage's own side failed before open: no evidence about the server, IsOnline untouched.</summary>
            Unchanged
        }

        /// <summary>
        /// THE I1 DECISION, in ONE place, and the ONLY writer of <c>ServerHealthStatus.IsOnline</c> (census:
        /// HealthCheckOnlineWriterCensusTests; table: HealthCheckHonestOnlineTests). The poll and the tests both call it.
        /// <list type="table">
        /// <item>before open, SqlException (from OpenAsync or the pool's own open) -&gt; Offline, as before.</item>
        /// <item>before open, any other exception (the pool's TimeoutException at its per-server cap, ObjectDisposed at
        /// shutdown, InvalidOperation from a bad connection string) -&gt; Unchanged: our side, not evidence about the
        /// server (house rule B-prime, WaitStatsService); every part unmeasured with the reason.</item>
        /// <item>after open, no failure -&gt; Online.</item>
        /// <item>after open, ServerAnswerClassifier.ServerAnswered(ex, connectionWasOpen: true) (refusals
        /// 229/262/297/300, user errors, any statement error under severity 20) -&gt; Online.</item>
        /// <item>after open, command timeout (-2) -&gt; Online, "timed out". This DEPARTS from the classifier ON
        /// PURPOSE (queue item healthcheck-single-batch-and-honest-online, Done 1).</item>
        /// <item>after open, severity 20+ -&gt; Offline (ruling R1: a broken connection is not an answer).</item>
        /// <item>after open, a non-SqlException (a cast error in our reader) -&gt; Online, never offline.</item>
        /// </list>
        /// Unmeasured: Online -&gt; each part's own reason from its status row, and for parts with no row the reason
        /// of the failure that ended the batch; Offline / Unchanged -&gt; every part, with that outcome's reason.
        /// </summary>
        internal static OnlineDecision ApplyPollOutcome(
            ServerHealthStatus health,
            bool connectionWasOpen,
            Exception? failure,
            IReadOnlyDictionary<HealthPart, string>? partFailures = null,
            IReadOnlyCollection<HealthPart>? partsMeasured = null)
        {
            OnlineDecision decision;
            if (!connectionWasOpen)
                decision = failure is SqlException ? OnlineDecision.Offline : OnlineDecision.Unchanged;
            else if (failure == null)
                decision = OnlineDecision.Online;
            else if (ServerAnswerClassifier.ServerAnswered(failure, connectionWasOpen: true))
                decision = OnlineDecision.Online;
            else if (failure is SqlException sql)
                decision = HasFatalError(sql) ? OnlineDecision.Offline : OnlineDecision.Online;   // -2 timeout: Online on purpose
            else
                decision = OnlineDecision.Online;   // our reader's failure, never the server's absence

            string fallback = decision switch
            {
                OnlineDecision.Offline => connectionWasOpen && failure is SqlException lost
                    ? HealthCheckWording.ReasonConnectionLost(FirstNumber(lost))
                    : HealthCheckWording.ReasonNotConnected,
                OnlineDecision.Unchanged => failure is TimeoutException
                    ? HealthCheckWording.ReasonPoolBusy
                    : HealthCheckWording.ReasonOwnSide,
                _ => failure == null ? HealthCheckWording.ReasonNoAnswerForPart : ReasonFor(failure),
            };

            var unmeasured = new Dictionary<HealthPart, string>();
            foreach (var (part, _) in BatchParts)
            {
                if (decision != OnlineDecision.Online)
                    unmeasured[part] = fallback;
                else if (partFailures != null && partFailures.TryGetValue(part, out var reason))
                    unmeasured[part] = reason;
                else if (partsMeasured == null || !partsMeasured.Contains(part))
                    unmeasured[part] = fallback;
            }

            switch (decision)
            {
                case OnlineDecision.Online:
                    health.IsOnline = true;
                    health.ErrorMessage = null;
                    break;
                case OnlineDecision.Offline:
                    health.IsOnline = false;
                    health.ErrorMessage = failure?.Message;
                    break;
                default:
                    health.ErrorMessage = failure?.Message;   // IsOnline left as it was (C1)
                    break;
            }
            health.Unmeasured = unmeasured;
            return decision;
        }

        private static bool HasFatalError(SqlException sql)
        {
            foreach (SqlError e in sql.Errors)
                if (e.Class >= ServerAnswerClassifier.FirstFatalSeverity) return true;
            return false;
        }

        private static int FirstNumber(SqlException sql) => sql.Errors.Count > 0 ? sql.Errors[0].Number : sql.Number;

        private static bool IsRefusal(int number) => ServerAnswerClassifier.PermissionRefusalNumbers.Contains(number);

        /// <summary>The reason wording for a failure that ended the batch after open.</summary>
        internal static string ReasonFor(Exception failure)
        {
            if (failure is SqlException sql && sql.Errors.Count > 0)
            {
                var e = sql.Errors[0];
                if (HasFatalError(sql)) return HealthCheckWording.ReasonConnectionLost(e.Number);
                return ReasonForServerError(e.Number, e.Message);
            }
            if (failure is SqlException bare) return ReasonForServerError(bare.Number, bare.Message);
            return HealthCheckWording.ReasonReadFailed;
        }

        /// <summary>The reason wording for one server error number (a section's status row, or the batch's end).</summary>
        internal static string ReasonForServerError(int number, string? message)
        {
            if (number == ServerAnswerClassifier.CommandTimeoutNumber) return HealthCheckWording.ReasonTimedOut(CommandTimeoutSeconds);
            if (IsRefusal(number))
                return SQLTriage.Data.Services.PermissionReason.IsServerStateRefusal(message)   // D1: the one permission-text reader
                    ? HealthCheckWording.ReasonNoViewServerStateNumbered(number)
                    : HealthCheckWording.ReasonPermission(number);
            if (number == 1222) return HealthCheckWording.ReasonLockTimeout(number);
            return HealthCheckWording.ReasonServerError(number);
        }

        /// <summary>I4/C7: last blocking / deadlock from SQLTriage's own store (newest first, one row). Three outcomes:
        /// a row -&gt; minutes ago; no row AND this poll measured that part AND the "Watch my servers" switch is on
        /// -&gt; none within the retention; otherwise -&gt; not recorded, with the reason. The store swallows its own
        /// read failures into an empty list, so "none" is claimed ONLY under those two conditions.</summary>
        private async Task ApplyLastSeenAsync(string serverName, ServerHealthStatus health, BatchOutcome read)
        {
            if (_blockingHistory == null)
            {
                health.SetLastBlocking(null, null, null);
                health.SetLastDeadlock(null, null, null);
                return;
            }

            var toUtc = DateTime.UtcNow;
            var days = _blockingHistory.RetentionDays;
            var fromUtc = toUtc.AddDays(-days);
            var watchOn = AlertEngineGate.CommunitySwitchAllows(IsCommunity, _alertDefinitions);

            // K14 exempt from CappedRows.NoteOf (CappedHistoryReadCensusTests): a cap of 1 asks for the newest row and cannot hide it; only the newest blocking event's time is shown.
            var eventsRead = await _blockingHistory.GetEventsAsync(serverName, fromUtc, toUtc, maxRows: 1);
            if (eventsRead.CouldNotRead)
            {
                health.SetLastBlocking(null, null, eventsRead.NoteText);
            }
            else
            {
                var events = eventsRead.Value;
                DateTime? lastBlocking = events.Count > 0 ? AsUtc(events[0].CapturedUtc) : null;
                var (bm, bn, br) = LastSeen(lastBlocking, toUtc, days, health, HealthPart.Blocking, watchOn, read,
                    HealthCheckWording.ReasonLoginCannotSeeBlocking);
                health.SetLastBlocking(bm, bn, br);
            }

            // K14 exempt from CappedRows.NoteOf (CappedHistoryReadCensusTests): a cap of 1 asks for the newest row and cannot hide it; only the newest deadlock's time is shown.
            var deadlocksRead = await _blockingHistory.GetDeadlocksAsync(serverName, fromUtc, toUtc, maxRows: 1);
            if (deadlocksRead.CouldNotRead)
            {
                health.SetLastDeadlock(null, null, deadlocksRead.NoteText);
            }
            else
            {
                var deadlocks = deadlocksRead.Value;
                DateTime? lastDeadlock = null;
                if (deadlocks.Rows.Count > 0 && deadlocks.Rows[0]["event_time"] is string text
                    && DateTime.TryParse(text, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    lastDeadlock = parsed;
                var (dm, dn, dr) = LastSeen(lastDeadlock, toUtc, days, health, HealthPart.Deadlocks, watchOn, read,
                    HealthCheckWording.ReasonLoginCannotSeeDeadlocks);
                health.SetLastDeadlock(dm, dn, dr);
            }
        }

        private static (int? MinutesAgo, int? NoneWithinDays, string? Reason) LastSeen(
            DateTime? lastUtc, DateTime nowUtc, int days, ServerHealthStatus health, HealthPart part, bool watchOn,
            BatchOutcome read, string refusedReason)
        {
            if (lastUtc.HasValue)
                return (Math.Max(0, (int)(nowUtc - lastUtc.Value).TotalMinutes), null, null);
            if (!watchOn)
                return (null, null, HealthCheckWording.ReasonWatchOff);
            if (health.IsOnline == true && health.IsMeasured(part))
                return (null, days, null);
            if (read.Refused.Contains(part))
                return (null, null, refusedReason);
            return (null, null, health.Unmeasured.TryGetValue(part, out var why) ? why : HealthCheckWording.ReasonNotConnected);
        }

        private static DateTime AsUtc(DateTime t) => t.Kind switch
        {
            DateTimeKind.Utc => t,
            DateTimeKind.Local => t.ToUniversalTime(),
            _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
        };
    }
}
