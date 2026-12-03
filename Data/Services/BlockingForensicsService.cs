/* In the name of God, the Merciful, the Compassionate */

// Active blocking/deadlock forensics: queries a chosen SQL Server directly (read-only) for
// deadlocks (system_health ring buffer), the live blocking chain, and Query Store lock-wait
// history — and runs a background collector that captures blocking + deadlocks across all enabled
// instances on a timer so the forensics page has data even when no live view is open.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>One query's accumulated lock-wait time from Query Store (survives restarts).</summary>
    public sealed class QueryStoreLockWait
    {
        public string Database { get; set; } = "";
        public long QueryId { get; set; }
        public string? SqlText { get; set; }
        public double TotalLockWaitMs { get; set; }
        public double AvgLockWaitMs { get; set; }
    }

    /// <summary>What one deadlock pull did: how many new deadlocks it stored, and the cannot-see sentence when the source it
    /// read could not be fully seen (the system_health ring buffer fallback, truncated or wrapped), else null. Lane
    /// bundle-xe-ring-buffer-panels, invariant I-1; test SQLTriage.Tests.BlockingForensicsRingCoverageTests.</summary>
    public sealed record DeadlockCapture(int Inserted, string? CannotSee);

    [CollectorCadence("Blocking chain", CostClass.Unmeasured, "Blocking:CollectSeconds", DefaultCollectSeconds, CadenceUnit.Seconds,
        ConfiguredReader = nameof(ConfiguredTick),
        MeasureItem = "queue/collector-cadence-unmeasured-collectors.md")]
    [CollectorCadence("Deadlock read (system_health)", CostClass.Heavy, "Blocking:DeadlockReadMinutes", DefaultDeadlockReadMinutes, CadenceUnit.Minutes,
        EffectiveMember = nameof(DeadlockReadInterval),
        ConfiguredReader = nameof(ConfiguredDeadlockReadInterval),
        Note = "Read inside the blocking tick, no more often than the tick; the newest 500 deadlocks per read are kept.")]
    public sealed class BlockingForensicsService : IDisposable, IDeferrableEngine
    {
        /// <summary>The blocking tick's default (Blocking:CollectSeconds); a value under 15 reads as this.</summary>
        internal const int DefaultCollectSeconds = 60;

        /// <summary>C1 (Adrian 2026-11-17, "Stricter"): the deadlock read's default period, Blocking:DeadlockReadMinutes. Was
        /// every blocking tick (60 s). A value under <see cref="DeadlockReadFloorMinutes"/>, or not a number, reads as this.
        /// Measured on `.` 2026-11-17: 531 ms CPU a read of the system_health .xel files.</summary>
        internal const int DefaultDeadlockReadMinutes = 60;

        /// <summary>The least period Blocking:DeadlockReadMinutes may set.</summary>
        internal const int DeadlockReadFloorMinutes = 5;

        /// <summary>Maximum deadlock rows read per capture from system_health (.xel or ring_buffer).</summary>
        public const int DeadlockReadCap = 500;

        /// <summary>
        /// INVARIANT (K14): the cap notice fires only when rows were really left unread: the read came back FULL
        /// (<paramref name="rowsRead"/> counts every row the server returned, and equals <see cref="DeadlockReadCap"/>)
        /// AND none of those rows was already stored. The read is newest first with no time window, so a row that was
        /// already stored proves the read reached back into what earlier captures hold: nothing older is new. Guards:
        /// DeadlockReadCapCensusTests (the shape rows) and CappedHistoryReadCensusTests (both call sites).
        /// </summary>
        internal static string? CapNoticeFor(int rowsRead, int alreadyStored, string? innerCannotSee)
        {
            if (rowsRead < DeadlockReadCap || alreadyStored > 0) return innerCannotSee;
            var capMsg = $"Deadlock read reached its {DeadlockReadCap}-event cap; older deadlocks in this window may not be stored.";
            return string.IsNullOrEmpty(innerCannotSee) ? capMsg : innerCannotSee + " " + capMsg;
        }

        private readonly ILogger<BlockingForensicsService> _logger;
        private readonly ServerConnectionManager _connections;
        private readonly BlockingHistoryService _history;
        private readonly int _collectSeconds;
        private readonly int _deadlockReadMinutes;

        /// <summary>D1: when the background tick last read deadlocks (in memory, so a restart reads once at start). Null
        /// until the first due tick. Set after the read is attempted, whatever it returned (D8: no retry storm).</summary>
        private DateTime? _lastDeadlockReadUtc;

        // Part G (lane service-heavy-collectors-cadence-and-history-size, brief 4.3 with C2-17): the ONE shared own-impact
        // governor. The deadlock read is declared CostClass.Heavy, so each server's read on a due tick consults it first.
        // Guard: OwnImpactGovernorCensusTests; behaviour: BlockingDeadlockReadGateTests (row S33). Null never skips.
        private readonly OwnImpactGovernor? _ownImpact;

        // C2-17: per server, when its deadlock read was last attempted and when the slow-down last skipped it. Plain
        // dictionaries touched only inside CollectAllAsync's loop (one tick at a time); a due tick drops the entries of
        // servers no longer walked. The global D1 clock above is unchanged.
        private readonly Dictionary<string, DateTime> _deadlockReadUtc = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _deadlockSkippedUtc = new(StringComparer.OrdinalIgnoreCase);

        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;
        private bool _isRunning;

        public BlockingForensicsService(
            ILogger<BlockingForensicsService> logger,
            ServerConnectionManager connections,
            BlockingHistoryService history,
            IConfiguration? configuration = null,
            AlertDefinitionService? alertDefinitions = null,
            OwnImpactGovernor? ownImpact = null)
        {
            _logger = logger;
            _connections = connections;
            _history = history;
            _alertDefinitions = alertDefinitions;
            _ownImpact = ownImpact;
            _collectSeconds = ConfiguredCollectSeconds(configuration);
            _deadlockReadMinutes = ConfiguredDeadlockReadMinutes(configuration);
        }

        /// <summary>Blocking:CollectSeconds as the tick runs it: under 15, or not a number, reads as the default.</summary>
        private static int ConfiguredCollectSeconds(IConfiguration? configuration)
        {
            var s = ConfigInt.Read(configuration, "Blocking:CollectSeconds", DefaultCollectSeconds);
            return s < 15 ? DefaultCollectSeconds : s;
        }

        /// <summary>Blocking:DeadlockReadMinutes after its floor: under 5, or not a number, reads as the default.</summary>
        private static int ConfiguredDeadlockReadMinutes(IConfiguration? configuration)
        {
            var d = ConfigInt.Read(configuration, "Blocking:DeadlockReadMinutes", DefaultDeadlockReadMinutes);
            return d < DeadlockReadFloorMinutes ? DefaultDeadlockReadMinutes : d;
        }

        /// <summary>The blocking tick this configuration gives (the collection report's static reader, gate G-3).</summary>
        internal static TimeSpan ConfiguredTick(IConfiguration? configuration) =>
            TimeSpan.FromSeconds(ConfiguredCollectSeconds(configuration));

        /// <summary>The deadlock read's real period this configuration gives: the longer of its period and the tick (K6;
        /// the collection report's static reader, gate G-3).</summary>
        internal static TimeSpan ConfiguredDeadlockReadInterval(IConfiguration? configuration) =>
            TimeSpan.FromSeconds(Math.Max(ConfiguredDeadlockReadMinutes(configuration) * 60, ConfiguredCollectSeconds(configuration)));

        /// <summary>The deadlock read's period as configured (Blocking:DeadlockReadMinutes after its floor). The page's
        /// line and the collection report show it.</summary>
        public int DeadlockReadMinutes => _deadlockReadMinutes;

        /// <summary>K6: the deadlock read's real period. It runs inside the blocking tick, so it can never run more often
        /// than that tick: the longer of the two.</summary>
        public TimeSpan DeadlockReadInterval =>
            TimeSpan.FromSeconds(Math.Max(_deadlockReadMinutes * 60, _collectSeconds));

        /// <summary>Test seam (the house pattern): the clock the D1 gate reads. Production never sets it.</summary>
        internal Func<DateTime> UtcNowForTests { get; set; } = () => DateTime.UtcNow;

        /// <summary>Test seams: the servers a tick walks and the two captures it runs. Production never sets them.</summary>
        internal Func<IEnumerable<(ServerConnection Conn, string Server)>>? ServersForTests { get; set; }
        internal Func<ServerConnection, string, CancellationToken, Task>? BlockingCaptureForTests { get; set; }
        internal Func<ServerConnection, string, CancellationToken, Task>? DeadlockCaptureForTests { get; set; }

        /// <summary>
        /// D1 (lane collector-cadence-and-report, CC5): is the background deadlock read due at <paramref name="nowUtc"/>?
        /// Due on the first tick after start, then when <see cref="DeadlockReadMinutes"/> of wall time have passed since
        /// the last read (wall time, not a tick count, so a client's Blocking:CollectSeconds changes nothing: K5). Decided
        /// ONCE per tick, before the server loop. The on-demand <see cref="PullDeadlocksAsync"/> is not gated and does not
        /// move this clock (it reads one server, on a person's request). Guard: BlockingDeadlockReadGateTests.
        /// </summary>
        internal bool DeadlockReadDue(DateTime nowUtc) =>
            _lastDeadlockReadUtc is not { } last || nowUtc - last >= TimeSpan.FromMinutes(_deadlockReadMinutes);

        // ── Background collector ────────────────────────────────────────────────────

        // INV-N1 (lane service-first-U3): off in a community build until "Watch my servers and pop up alerts" is on.
        // Read on every tick, so the switch takes effect without a restart. Guards: CommunityCollectorsOffTests,
        // NotifyPolicyCensusTests (item 7) and CommunityBackgroundQueryCensusTests.
        private readonly AlertDefinitionService? _alertDefinitions;

        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

        /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Nothing to do: it keeps no per-run memory that goes stale while it stands by (its history is the shared blocking-history.db).
        /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() { /* nothing to do */ }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed() { /* nothing to do */ }

        /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
        public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(_collectSeconds);

        private void AnnounceGateIfClosed()
        {
            AlertEngineGate.AnnounceIfClosed(_logger, "Blocking forensics collector", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
        }

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            _logger.LogInformation("Blocking forensics collector started ({IntervalS}s tick; deadlocks read every {DeadlockMinutes} min)", _collectSeconds, _deadlockReadMinutes);
            AnnounceGateIfClosed();
        }

        public void Stop()
        {
            _isRunning = false;
            _cts.Cancel();
            _logger.LogInformation("Blocking forensics collector stopped");
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_collectSeconds));
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await CollectAllAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) break; }
                catch (Exception ex) { _logger.LogError(ex, "Blocking forensics collection cycle failed"); }
            }
        }

        internal async Task CollectAllAsync(CancellationToken ct)
        {
            if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on. D12: a tick that stops here reads no deadlocks and leaves the D1 clock alone.
            HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            var now = UtcNowForTests();
            var readDeadlocks = DeadlockReadDue(now);   // D1/CC5: once per tick, before the server loop; every server is read on a due tick
            var servers = (ServersForTests?.Invoke() ?? EnabledServers()).ToList();
            if (readDeadlocks) ForgetDeadlockServersNotIn(servers);
            foreach (var (conn, serverName) in servers)
            {
                if (ct.IsCancellationRequested) return;
                // Each source is independently guarded so one bad server never stalls the sweep.
                try { await (BlockingCaptureForTests?.Invoke(conn, serverName, ct) ?? CaptureBlockingAsync(conn, serverName, ct)); }
                catch (Exception ex) { _logger.LogDebug(ex, "Blocking capture failed for {Server}", serverName); }
                if (!readDeadlocks) continue;
                // Part G, C2-17: a server whose last deadlock read lies in an hour it was over SQLTriage's own-impact ceiling,
                // and that has not been skipped since, skips this due tick's read (row S33: a slowed server reads every 2 h).
                if (_ownImpact != null && _ownImpact.ShouldSkipDeadlockRead(serverName, LastOf(_deadlockReadUtc, serverName), LastOf(_deadlockSkippedUtc, serverName)))
                {
                    _deadlockSkippedUtc[serverName] = now;
                    continue;
                }
                try { await (DeadlockCaptureForTests?.Invoke(conn, serverName, ct) ?? CaptureDeadlocksAsync(conn, serverName, ct)); }
                catch (Exception ex) { _logger.LogDebug(ex, "Deadlock capture failed for {Server}", serverName); }
                _deadlockReadUtc[serverName] = now;   // D8's rule per server: after the attempt, whatever it returned
            }
            if (readDeadlocks) _lastDeadlockReadUtc = now;   // D8: after the attempt, whatever it returned
        }

        private static DateTime? LastOf(Dictionary<string, DateTime> map, string server) =>
            map.TryGetValue(server, out var t) ? t : null;

        /// <summary>C2-17: a due tick drops the per-server deadlock clocks of servers it no longer walks.</summary>
        private void ForgetDeadlockServersNotIn(List<(ServerConnection Conn, string Server)> servers)
        {
            var keep = new HashSet<string>(servers.Select(s => s.Server), StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _deadlockReadUtc.Keys.Concat(_deadlockSkippedUtc.Keys).Where(k => !keep.Contains(k)).ToList())
            {
                _deadlockReadUtc.Remove(gone);
                _deadlockSkippedUtc.Remove(gone);
            }
        }

        /// <summary>Test view (C2-17): whether this service holds a per-server deadlock read or skip clock for a server.</summary>
        internal (bool Read, bool Skipped) DeadlockClocksForTests(string server) =>
            (_deadlockReadUtc.ContainsKey(server), _deadlockSkippedUtc.ContainsKey(server));

        private IEnumerable<(ServerConnection Conn, string Server)> EnabledServers()
        {
            foreach (var conn in _connections.GetEnabledConnections())
                foreach (var serverName in conn.GetServerList())
                    yield return (conn, serverName);
        }

        // ── On-demand pulls (used by the page's "Query server now") ──────────────────

        /// <summary>Live blocking chain for a chosen instance; also persists pairs to history.</summary>
        public async Task<List<BlockingInfo>> GetLiveBlockingAsync(string serverName, CancellationToken ct = default)
        {
            var resolved = Resolve(serverName);
            if (resolved == null) return new List<BlockingInfo>();
            return await CaptureBlockingAsync(resolved.Value.conn, resolved.Value.server, ct);
        }

        /// <summary>
        /// Live execution plan for a SPID on the chosen instance, or null when there is nothing
        /// to show — the session is sleeping, has no compiled plan yet, or the instance is not
        /// resolvable. Read-only: one DMV SELECT, no state touched.
        /// <para>
        /// A blocking row carries only SPIDs (no sql_handle/plan_handle), which is fine because
        /// the DMV resolves the plan from the request itself. Note the asymmetry the UI must
        /// live with: the BLOCKED session almost always has a live request, while the BLOCKER
        /// is frequently idle-with-an-open-transaction and will legitimately return null.
        /// </para>
        /// </summary>
        public async Task<string?> GetLivePlanForSpidAsync(string serverName, int spid, CancellationToken ct = default)
        {
            var resolved = Resolve(serverName);
            if (resolved == null) return null;

            try
            {
                using var sqlConn = new SqlConnection(
                    resolved.Value.conn.GetConnectionString(resolved.Value.server, "master"));
                await sqlConn.OpenAsync(ct);
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + SessionDataService.LivePlanForSpidSql, sqlConn)
                {
                    CommandTimeout = 10
                };
                cmd.Parameters.AddWithValue("@Spid", spid);
                var result = await cmd.ExecuteScalarAsync(ct);
                return result as string;
            }
            catch (Exception ex)
            {
                // Never let a plan lookup break the forensics page — it is a side panel.
                _logger.LogDebug(ex, "Live plan lookup failed for SPID {Spid} on {Server}", spid, serverName);
                return null;
            }
        }

        /// <summary>
        /// Pull deadlocks from the chosen instance's system_health event file (the ring buffer only when the file
        /// cannot be read) and persist any new ones. Returns how many new deadlocks were stored, and the cannot-see
        /// sentence when the ring fallback could not see every event.
        /// </summary>
        public async Task<DeadlockCapture> PullDeadlocksAsync(string serverName, CancellationToken ct = default)
        {
            var resolved = Resolve(serverName);
            if (resolved == null) return new DeadlockCapture(0, null);
            return await CaptureDeadlocksAsync(resolved.Value.conn, resolved.Value.server, ct);
        }

        /// <summary>Top Query-Store queries by accumulated Lock wait, across QS-enabled databases.</summary>
        public async Task<List<QueryStoreLockWait>> GetQueryStoreLockWaitsAsync(
            string serverName, int topPerDb = 20, CancellationToken ct = default)
        {
            var results = new List<QueryStoreLockWait>();
            var resolved = Resolve(serverName);
            if (resolved == null) return results;
            var conn = resolved.Value.conn;
            var server = resolved.Value.server;

            // Enumerate user databases with Query Store on.
            var dbs = new List<string>();
            try
            {
                using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
                await c.OpenAsync(ct);
                using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix +
                    @"SELECT name FROM sys.databases
                      WHERE is_query_store_on = 1 AND state_desc = 'ONLINE' AND database_id > 4", c)
                    { CommandTimeout = 15 };
                using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) dbs.Add(r.GetString(0));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "QS database enumeration failed for {Server}", serverName);
                return results;
            }

            foreach (var db in dbs)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    using var c = new SqlConnection(conn.GetConnectionString(server, db));
                    await c.OpenAsync(ct);
                    using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryStoreLockWaitsSql, c) { CommandTimeout = 20 };
                    cmd.Parameters.AddWithValue("@top", topPerDb);
                    using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        results.Add(new QueryStoreLockWait
                        {
                            Database = db,
                            QueryId = r.IsDBNull(0) ? 0 : Convert.ToInt64(r.GetValue(0)),
                            SqlText = r.IsDBNull(1) ? null : r.GetString(1),
                            TotalLockWaitMs = r.IsDBNull(2) ? 0 : Convert.ToDouble(r.GetValue(2)),
                            AvgLockWaitMs = r.IsDBNull(3) ? 0 : Convert.ToDouble(r.GetValue(3)),
                        });
                    }
                }
                catch (Exception ex)
                {
                    // QS off / pre-2017 / no permission on this DB — skip it.
                    _logger.LogDebug(ex, "QS lock-wait query failed for {Server}.{Db}", serverName, db);
                }
            }

            results.Sort((a, b) => b.TotalLockWaitMs.CompareTo(a.TotalLockWaitMs));
            return results;
        }

        // ── Capture helpers (shared by collector + on-demand) ────────────────────────

        private async Task<List<BlockingInfo>> CaptureBlockingAsync(
            ServerConnection conn, string serverName, CancellationToken ct)
        {
            var blockers = new List<BlockingInfo>();
            using var sqlConn = new SqlConnection(conn.GetConnectionString(serverName, "master"));
            await sqlConn.OpenAsync(ct);
            using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + BlockingChainSql, sqlConn) { CommandTimeout = 15 })
            using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    blockers.Add(new BlockingInfo
                    {
                        BlockingSPID = reader.GetInt32(reader.GetOrdinal("BlockingSPID")),
                        BlockedSPID = reader.GetInt32(reader.GetOrdinal("BlockedSPID")),
                        WaitDurationMs = reader.GetInt64(reader.GetOrdinal("WaitDurationMs")),
                        WaitType = reader.IsDBNull(reader.GetOrdinal("WaitType")) ? null : reader.GetString(reader.GetOrdinal("WaitType")),
                        BlockerLogin = reader.IsDBNull(reader.GetOrdinal("BlockerLogin")) ? null : reader.GetString(reader.GetOrdinal("BlockerLogin")),
                        BlockedLogin = reader.IsDBNull(reader.GetOrdinal("BlockedLogin")) ? null : reader.GetString(reader.GetOrdinal("BlockedLogin")),
                        BlockerDatabase = reader.IsDBNull(reader.GetOrdinal("BlockerDatabase")) ? null : reader.GetString(reader.GetOrdinal("BlockerDatabase")),
                        BlockedDatabase = reader.IsDBNull(reader.GetOrdinal("BlockedDatabase")) ? null : reader.GetString(reader.GetOrdinal("BlockedDatabase")),
                        BlockerSqlText = reader.IsDBNull(reader.GetOrdinal("BlockerSqlText")) ? null : reader.GetString(reader.GetOrdinal("BlockerSqlText")),
                        BlockedSqlText = reader.IsDBNull(reader.GetOrdinal("BlockedSqlText")) ? null : reader.GetString(reader.GetOrdinal("BlockedSqlText")),
                    });
                }
            }

            if (blockers.Count > 0)
            {
                var capturedUtc = DateTime.UtcNow;
                foreach (var b in blockers)
                {
                    await _history.RecordBlockingEventAsync(new BlockingEvent
                    {
                        ServerName = serverName,
                        CapturedUtc = capturedUtc,
                        BlockerSpid = b.BlockingSPID,
                        BlockedSpid = b.BlockedSPID,
                        WaitType = b.WaitType,
                        DurationSeconds = (int)(b.WaitDurationMs / 1000),
                        BlockerLogin = b.BlockerLogin,
                        BlockedLogin = b.BlockedLogin,
                        BlockerDatabase = b.BlockerDatabase,
                        BlockedDatabase = b.BlockedDatabase,
                        BlockerSqlText = b.BlockerSqlText,
                        BlockedSqlText = b.BlockedSqlText,
                    });
                }
            }
            return blockers;
        }

        private async Task<DeadlockCapture> CaptureDeadlocksAsync(
            ServerConnection conn, string serverName, CancellationToken ct)
        {
            using var sqlConn = new SqlConnection(conn.GetConnectionString(serverName, "master"));
            await sqlConn.OpenAsync(ct);
            try
            {
                var (inserted, rowsRead, alreadyStored) = await ReadAndRecordDeadlocksAsync(sqlConn, DeadlockXelFileSql, serverName, ringHeader: null, ct);
                var cannotSee = CapNoticeFor(rowsRead, alreadyStored, null);
                if (cannotSee != null)
                    _logger.LogWarning("Deadlock capture for {Server} hit the {Cap}-event read cap ({Inserted} new): {CannotSee}",
                        serverName, DeadlockReadCap, inserted, cannotSee);
                return new DeadlockCapture(inserted, cannotSee);
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, ex);
                if (ex is OperationCanceledException) throw;
                throw new OperationCanceledException("Operation cancelled", ex, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No .xel file-target access (permissions / hosted platforms). The ring buffer's XML view is capped and
                // keeps the OLDEST events, so it is read with its header and says out loud when it cannot see (I-1).
                _logger.LogWarning(ex, "system_health .xel read failed for {Server}; falling back to the ring buffer, which may not show the newest deadlocks", serverName);
                var header = new XeRingCoverage.Header?[1];
                var (inserted, rowsRead, alreadyStored) = await ReadAndRecordDeadlocksAsync(sqlConn, DeadlockRingBufferSql, serverName, header, ct);
                var cannotSee = CapNoticeFor(rowsRead, alreadyStored, CoverageOf(header[0]));
                if (cannotSee != null)
                    _logger.LogWarning("Deadlock capture for {Server} read the system_health ring buffer and cannot see every event: {CannotSee}", serverName, cannotSee);
                return new DeadlockCapture(inserted, cannotSee);
            }
        }

        /// <summary>The cannot-see sentence for the ring fallback's header, null when every event is visible
        /// (<see cref="XeRingCoverage"/>, the one rule). No header at all (all NULL: no ring target, the session stopped) is
        /// the NotReachable sentence: the fallback read nothing, so "0 new" would be a none from a source it could not open
        /// (brief v3 B3-2). Test: SQLTriage.Tests.BlockingForensicsRingCoverageTests.</summary>
        internal static string? CoverageOf(XeRingCoverage.Header? header) =>
            header is null ? CannotSeeText.Describe(CannotSeeState.NotReachable, "the system_health ring buffer")
            : XeRingCoverage.CannotSeeSentence(header);

        /// <summary>Reads the rows (event_time, deadlock_xml). With <paramref name="ringHeader"/>, the FIRST result set is the
        /// ring header (truncated, eventCount, totalEventsProcessed), stored in ringHeader[0]. Returns the newly inserted
        /// count, EVERY row the server returned (an empty one too: it took a place under the TOP cap, W2-13) and the rows
        /// the store refused as already held, so <see cref="CapNoticeFor"/> can tell a full read that left rows unread
        /// from a full read of rows it already had (K14).</summary>
        private async Task<(int Inserted, int RowsRead, int AlreadyStored)> ReadAndRecordDeadlocksAsync(
            SqlConnection sqlConn, string sql, string serverName, XeRingCoverage.Header?[]? ringHeader, CancellationToken ct)
        {
            using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, sqlConn) { CommandTimeout = 30 };
            using var reader = await cmd.ExecuteReaderAsync(ct);
            return await ConsumeDeadlockRowsAsync(reader, serverName, ringHeader, ct);
        }

        internal async Task<(int Inserted, int RowsRead, int AlreadyStored)> ConsumeDeadlockRowsAsync(
            System.Data.Common.DbDataReader reader, string serverName, XeRingCoverage.Header?[]? ringHeader, CancellationToken ct)
        {
            int inserted = 0, rowsRead = 0, alreadyStored = 0;
            if (ringHeader != null)
            {
                if (await reader.ReadAsync(ct))
                    ringHeader[0] = XeRingCoverage.FromValues(
                        reader.IsDBNull(0) ? null : Convert.ToInt32(reader.GetValue(0)),
                        reader.IsDBNull(1) ? null : Convert.ToInt64(reader.GetValue(1)),
                        reader.IsDBNull(2) ? null : Convert.ToInt64(reader.GetValue(2)));
                if (!await reader.NextResultAsync(ct)) return (0, 0, 0);
            }
            while (await reader.ReadAsync(ct))
            {
                rowsRead++;   // W2-13: every row the server returned counts toward the cap, an empty one too
                if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                // Store event_time as ISO-8601 UTC so the history range filter (string compare on
                // the same format as blocking_events.captured_utc) and the dedup key are consistent.
                var raw = reader.GetValue(0);
                var eventTime = raw is DateTime dt
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("o")
                    : raw?.ToString();
                var xml = reader.GetString(1);
                if (string.IsNullOrWhiteSpace(eventTime) || string.IsNullOrWhiteSpace(xml)) continue;
                if (await _history.RecordDeadlockAsync(serverName, eventTime!, xml!)) inserted++;
                else alreadyStored++;
            }
            return (inserted, rowsRead, alreadyStored);
        }

        // ── Resolve an instance name back to its ServerConnection ────────────────────

        private (ServerConnection conn, string server)? Resolve(string instance)
        {
            if (string.IsNullOrWhiteSpace(instance)) return null;
            foreach (var c in _connections.GetConnections())
                foreach (var s in c.GetServerList())
                    if (string.Equals(s, instance, StringComparison.OrdinalIgnoreCase))
                        return (c, s);
            return null;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { /* already disposed: there is nothing left to cancel */ }
            _cts.Dispose();
        }

        // ── SQL ──────────────────────────────────────────────────────────────────────

        // Same shape as SessionDataService.GetBlockingChainAsync (read-only, NOLOCK).
        private const string BlockingChainSql = @"
            SELECT
                CAST(wt.blocking_session_id AS INT) AS BlockingSPID,
                CAST(wt.session_id AS INT)          AS BlockedSPID,
                wt.wait_duration_ms             AS WaitDurationMs,
                wt.wait_type                    AS WaitType,
                s_blocker.login_name            AS BlockerLogin,
                s_blocked.login_name            AS BlockedLogin,
                DB_NAME(r_blocker.database_id)  AS BlockerDatabase,
                DB_NAME(r_blocked.database_id)  AS BlockedDatabase,
                LEFT(CONVERT(NVARCHAR(MAX), ib_blocker.[event_info]), 2000) AS BlockerSqlText,
                LEFT(CONVERT(NVARCHAR(MAX), ib_blocked.[event_info]),  2000) AS BlockedSqlText
            FROM sys.dm_os_waiting_tasks wt WITH (NOLOCK)
            LEFT JOIN sys.dm_exec_sessions   s_blocker WITH (NOLOCK) ON s_blocker.session_id = wt.blocking_session_id
            LEFT JOIN sys.dm_exec_requests   r_blocker WITH (NOLOCK) ON r_blocker.session_id = wt.blocking_session_id
            LEFT JOIN sys.dm_exec_sessions   s_blocked WITH (NOLOCK) ON s_blocked.session_id = wt.session_id
            LEFT JOIN sys.dm_exec_requests   r_blocked WITH (NOLOCK) ON r_blocked.session_id = wt.session_id
            OUTER APPLY sys.dm_exec_input_buffer(wt.blocking_session_id, NULL) ib_blocker
            OUTER APPLY sys.dm_exec_input_buffer(wt.session_id,          NULL) ib_blocked
            WHERE wt.blocking_session_id IS NOT NULL
              AND wt.blocking_session_id > 0";

        // Deadlocks from the system_health event_file (.xel) target — the durable source. The
        // ring-buffer target's serialized XML view is size-capped and silently drops events, so
        // the files are authoritative. Returns (event_time, deadlock_xml-as-text) newest-first.
        private const string DeadlockXelFileSql = @"
            SELECT TOP (500)
                x.xed.value('(event/@timestamp)[1]', 'datetime2')                                        AS event_time,
                CAST(x.xed.query('(event/data[@name=""xml_report""]/value/deadlock)[1]') AS NVARCHAR(MAX)) AS deadlock_xml
            FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) f
            CROSS APPLY (SELECT CAST(f.event_data AS XML)) x(xed)
            WHERE f.object_name = N'xml_deadlock_report'
            ORDER BY event_time DESC";

        // Ring-buffer fallback (used only when the .xel read fails, e.g. no file access on hosted
        // platforms). The target is cast to XML ONCE. Result set 1 = the RingBufferTarget header (truncated: the XML
        // view's cap hid the newest events; totalEventsProcessed > eventCount: the ring wrapped), judged by
        // XeRingCoverage; result set 2 = (event_time, deadlock_xml-as-text). Pinned ring reader in
        // AlertEventSourceRecordedCensusTests.CSharpRingReaders.
        internal const string DeadlockRingBufferSql = @"
            DECLARE @td XML = (
                SELECT CAST(st.target_data AS XML)
                FROM sys.dm_xe_session_targets st WITH (NOLOCK)
                JOIN sys.dm_xe_sessions s WITH (NOLOCK) ON s.address = st.event_session_address
                WHERE s.name = N'system_health' AND st.target_name = N'ring_buffer');
            SELECT @td.value('(RingBufferTarget/@truncated)[1]', 'int')                AS truncated,
                   @td.value('(RingBufferTarget/@eventCount)[1]', 'bigint')            AS event_count,
                   @td.value('(RingBufferTarget/@totalEventsProcessed)[1]', 'bigint')  AS total_events_processed;
            SELECT TOP (500)
                xed.value('(@timestamp)[1]', 'datetime2')                                         AS event_time,
                CAST(xed.query('(data[@name=""xml_report""]/value/deadlock)[1]') AS NVARCHAR(MAX)) AS deadlock_xml
            FROM @td.nodes('RingBufferTarget/event[@name=""xml_deadlock_report""]') xe(xed)
            ORDER BY event_time DESC;";

        // Leaves out monitoring and system-catalogue statements (any tool, SQLTriage included) by the shared rule, MonitoringStatementRule.
        // Guard: BlockingForensicsQsExclusionTests.
        internal const string QueryStoreLockWaitsSql = @"
                SELECT TOP (@top)
                       q.query_id,
                       SUBSTRING(qt.query_sql_text, 1, 200)   AS sql_text,
                       SUM(ws.total_query_wait_time_ms)        AS total_lock_wait_ms,
                       AVG(ws.avg_query_wait_time_ms)          AS avg_lock_wait_ms
                FROM sys.query_store_wait_stats ws
                JOIN sys.query_store_plan p        ON p.plan_id      = ws.plan_id
                JOIN sys.query_store_query q       ON q.query_id     = p.query_id
                JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
                WHERE ws.wait_category = 3   -- Lock
                  AND q.is_internal_query = 0
                  AND qt.query_sql_text NOT LIKE N'" + MonitoringStatementRule.SysTerm + @"'
                  AND qt.query_sql_text NOT LIKE N'" + MonitoringStatementRule.MarkerTerm + @"'  /* QS-RULES:QS-TOOLING-EXCLUSION */
                GROUP BY q.query_id, SUBSTRING(qt.query_sql_text, 1, 200)
                ORDER BY total_lock_wait_ms DESC";
    }
}
