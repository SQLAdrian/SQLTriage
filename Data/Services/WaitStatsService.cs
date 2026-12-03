/* In the name of God, the Merciful, the Compassionate */
/*
 * WaitStatsService — orchestrator for the wait-stats workbench (WAIT_STATS_DESIGN.md).
 * P1 surface: GetSnapshotAsync only. Other methods (trend, scheduler pressure,
 * session waits, query waits) land in P2-P4.
 *
 * Persistence delegated to WaitStatsHistoryService. Background snapshot loop
 * runs every 30s per connected server (configurable). User owns the SQL —
 * the DMV query is a default that can be overridden via SqlQueryRepository.
 */

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services;

// Measured 2026-11-17 on the default instance `.` (meta evidence/service-heavy-collectors-cadence-and-history-size-2026-11-17):
// 0 ms CPU, 0 reads, 1 ms a run.
[CollectorCadence("Wait stats snapshot", CostClass.Light, "WaitStats:SnapshotIntervalSeconds", DefaultSnapshotIntervalSeconds, CadenceUnit.Seconds,
    ConfiguredReader = nameof(ConfiguredSnapshotInterval),
    Note = "Measured on a test server: 0 ms CPU, 0 reads, 1 ms a run.")]
public class WaitStatsService : IDisposable, IDeferrableEngine
{
    /// <summary>WaitStats:SnapshotIntervalSeconds' default. Its two readers (this ctor and the rollup's factory in
    /// ServiceCollectionExtensions) read it through ConfigInt with this const.</summary>
    internal const int DefaultSnapshotIntervalSeconds = 30;

    private readonly int SnapshotIntervalSeconds;

    // Default DMV query. User can override by replacing this with a config-driven
    // query later (per CLAUDE.md "User owns SQL"). Read-only system catalog access.
    private const string DefaultWaitStatsQuery = @"
        SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms
        FROM sys.dm_os_wait_stats
        WHERE wait_time_ms > 0;
    ";

    private readonly ILogger<WaitStatsService> _logger;
    private readonly ServerConnectionManager _connections;
    private readonly WaitStatsHistoryService _history;
    private readonly SqlConnectionPoolService? _pool;
    private readonly ServerCircuitBreakerService? _breaker;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, Dictionary<string, (long WaitMs, long Tasks, long SignalMs)>> _lastCumulative
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastReadAtUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateLock = new();
    private bool _started;

    public WaitStatsService(
        ILogger<WaitStatsService> logger,
        ServerConnectionManager connections,
        WaitStatsHistoryService history,
        IConfiguration? configuration = null,
        SqlConnectionPoolService? pool = null,
        ServerCircuitBreakerService? breaker = null,
        AlertDefinitionService? alertDefinitions = null)
    {
        _logger = logger;
        _connections = connections;
        _history = history;
        _pool = pool;
        _breaker = breaker;
        _alertDefinitions = alertDefinitions;
        SnapshotIntervalSeconds = (int)ConfiguredSnapshotInterval(configuration).TotalSeconds;
    }

    /// <summary>WaitStats:SnapshotIntervalSeconds as this service reads it (not a number reads as the default). The
    /// constructor and the collection report read it here (gate G-3).</summary>
    internal static TimeSpan ConfiguredSnapshotInterval(IConfiguration? configuration) =>
        TimeSpan.FromSeconds(ConfigInt.Read(configuration, "WaitStats:SnapshotIntervalSeconds", DefaultSnapshotIntervalSeconds));

    // INV-N1 (lane service-first-U3): off in a community build until "Watch my servers and pop up alerts" is on.
    // Read on every tick, so the switch takes effect without a restart. Guards: CommunityCollectorsOffTests,
    // NotifyPolicyCensusTests (item 7) and CommunityBackgroundQueryCensusTests.
    private readonly AlertDefinitionService? _alertDefinitions;

    /// <summary>Test seam (the house pattern): production never sets it.</summary>
    internal bool? CommunityBuildForTests { get; set; }
    private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

    /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
    internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

    /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Both ways: drop the last cumulative reading per server, else the gap records as one spike (F5).
    /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
    public void OnDeferred() { lock (_stateLock) _lastCumulative.Clear(); }

    /// <inheritdoc cref="OnDeferred"/>
    public void OnResumed() { lock (_stateLock) _lastCumulative.Clear(); }

    /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
    public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(SnapshotIntervalSeconds);

    private void AnnounceGateIfClosed()
    {
        AlertEngineGate.AnnounceIfClosed(_logger, "WaitStats background loop", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
    }

    /// <summary>
    /// Kicks off the background snapshot loop. Idempotent. Call once at app start.
    /// </summary>
    public void StartBackgroundLoop()
    {
        lock (_stateLock)
        {
            if (_started) return;
            _started = true;
        }
        _ = Task.Run(async () => await LoopAsync(_cts.Token));
        _logger.LogInformation("WaitStats background loop started ({Interval}s cadence)", SnapshotIntervalSeconds);
        AnnounceGateIfClosed();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(SnapshotIntervalSeconds));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!MayRunNow) continue;   // INV-N1: off until "Watch my servers" is on
            HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            var tickStart = DateTime.UtcNow;
            try
            {
                var conns = _connections.GetEnabledConnections();
                foreach (var c in conns)
                {
                    foreach (var srv in c.GetServerList())
                    {
                        if (_breaker != null && !_breaker.ShouldAttempt(srv))
                            continue;

                        // Invariant B-prime (2026-09-19): our own fault is not evidence about the
                        // server. This used to be ONE catch (Exception) that recorded a breaker
                        // failure for anything, so an exception from our delta code, our SQLite
                        // history write or our own connection pool (a TimeoutException when every
                        // pooled connection is in use) counted against a healthy server. Only a
                        // SqlException comes from the server round trip, and it goes to the breaker
                        // with its cause; the shared classifier then counts a refusal (no VIEW SERVER
                        // STATE) as the answer it is. That split is sound HERE because nothing on this
                        // path turns a hung server into a non-SQL exception: there is no CancelAfter,
                        // the token is only the loop's shutdown token, and the connect and command
                        // timeouts both surface as SqlException. Add a CancelAfter and it stops being
                        // sound (ConnectionHealthService is the counter-example).
                        // Defect class refused-query-marks-server-offline (meta): once the connection has opened,
                        // a refusal or a statement error is an answer, so the breaker is told whether it opened.
                        WaitStatsSnapshot snap;
                        var attempt = new SnapshotAttempt();
                        try
                        {
                            snap = await GetSnapshotAsync(c, srv, attempt, ct);
                        }
                        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct))
                        {
                            CancellationClassifier.LogCoincident(_logger, cex);
                            if (ct.IsCancellationRequested) return;   // shutting down: nothing was learned about the server
                            continue;   // another caller cancelled this command: not a failure, and the breaker is not told
                        }
                        catch (SqlException ex)
                        {
                            _breaker?.RecordFailure(srv, ex, attempt.ConnectionOpened);
                            _logger.LogDebug(ex, "WaitStats snapshot failed for {Server} (connection opened: {Opened})", srv, attempt.ConnectionOpened ? "true" : "false");
                            continue;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "WaitStats snapshot could not be taken for {Server}, for a reason on our side; the circuit breaker is not told", srv);
                            continue;
                        }

                        // The server answered the read. What follows is ours.
                        _breaker?.RecordSuccess(srv);
                        try
                        {
                            if (snap.Deltas.Count > 0)
                                await _history.RecordSnapshotAsync(srv, snap, ct);
                        }
                        catch (Exception) when (ct.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "WaitStats history write failed for {Server}; the circuit breaker is not told", srv);
                        }
                    }
                }
            }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WaitStats loop iteration failed");
            }
            var elapsed = DateTime.UtcNow - tickStart;
            if (elapsed.TotalSeconds > SnapshotIntervalSeconds)
                _logger.LogWarning("WaitStats tick overran interval ({ElapsedMs}ms > {IntervalS}s); next tick dropped", (int)elapsed.TotalMilliseconds, SnapshotIntervalSeconds);
        }
    }

    /// <summary>
    /// Read sys.dm_os_wait_stats once, compute deltas vs the previous reading
    /// for this server, classify each wait, and return a snapshot ready for
    /// persistence. Returns empty Deltas on first call (need two samples to compute delta).
    /// </summary>
    public Task<WaitStatsSnapshot> GetSnapshotAsync(
        SQLTriage.Data.Models.ServerConnection conn,
        string serverName,
        CancellationToken ct = default)
        => GetSnapshotAsync(conn, serverName, new SnapshotAttempt(), ct);

    /// <summary>Whether one snapshot attempt got as far as an open connection. Set straight after the rent or
    /// the open returns, never before (RefusedQueryReachabilityCensusTests).</summary>
    internal sealed class SnapshotAttempt
    {
        public bool ConnectionOpened { get; private set; }
        public void MarkConnectionOpened() => ConnectionOpened = true;
    }

    internal async Task<WaitStatsSnapshot> GetSnapshotAsync(
        SQLTriage.Data.Models.ServerConnection conn,
        string serverName,
        SnapshotAttempt attempt,
        CancellationToken ct)
    {
        var snap = new WaitStatsSnapshot();
        var current = new Dictionary<string, (long WaitMs, long Tasks, long SignalMs)>(StringComparer.OrdinalIgnoreCase);

        var connStr = conn.GetConnectionString(serverName, "master");
        System.Data.IDbConnection? rentedConn = null;
        bool pooled = false;
        if (_pool != null)
        {
            rentedConn = await _pool.GetConnectionAsync(connStr, ct);
            pooled = true;
        }
        else
        {
            var direct = new SqlConnection(connStr);
            await direct.OpenAsync(ct);
            rentedConn = direct;
        }
        attempt.MarkConnectionOpened();
        try
        {
            var sqlConn = (SqlConnection)rentedConn;
            using var cmd = sqlConn.CreateCommand();
            // S-1 + lane bundle-alert-round-trips (critic C3b): this read runs on a RENTED connection, and SqlClient's pool
            // reset does not restore the isolation level a previous borrower set (PROVED, brief F3), so it sets its own.
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + DefaultWaitStatsQuery;
            cmd.CommandTimeout = 10;
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var wt = r.GetString(0);
                if (WaitCategoryClassifier.IsIdleBenign(wt)) continue;
                current[wt] = (
                    r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2)),
                    r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1)),
                    r.IsDBNull(3) ? 0 : Convert.ToInt64(r.GetValue(3))
                );
            }
        }
        finally
        {
            if (pooled && _pool != null)
                _pool.ReturnConnection(rentedConn!, connStr);
            else
                try { rentedConn?.Dispose(); } catch { /* best effort */ }
        }

        Dictionary<string, (long WaitMs, long Tasks, long SignalMs)>? previous;
        DateTime? previousAtUtc = null;
        var readAtUtc = DateTime.UtcNow;
        lock (_stateLock)
        {
            _lastCumulative.TryGetValue(serverName, out previous);
            if (_lastReadAtUtc.TryGetValue(serverName, out var at)) previousAtUtc = at;
            _lastCumulative[serverName] = current;
            _lastReadAtUtc[serverName] = readAtUtc;
        }

        if (previous == null) return snap; // first reading — no delta yet
        // A baseline older than MaxGapIntervals intervals (Watch my servers switched off and on, a breaker skip, a failed
        // read) gives no delta: it is treated as a first reading. So every stored snapshot covers at most that many
        // intervals, which is the premise WaitWindowSummer's gap cap rests on (lane live-wait-stats, re-gate R1).
        // Guard: WaitWindowReaderTests.
        if (SQLTriage.Data.Services.WaitAnalysis.WaitWindowSummer.BaselineTooOld(previousAtUtc, readAtUtc, SnapshotIntervalSeconds))
            return snap;

        foreach (var (wt, cur) in current)
        {
            if (!previous.TryGetValue(wt, out var prev)) continue;
            var dWait = cur.WaitMs - prev.WaitMs;
            var dTasks = cur.Tasks - prev.Tasks;
            var dSignal = cur.SignalMs - prev.SignalMs;
            if (dWait <= 0 && dTasks <= 0) continue;
            // Negative deltas can occur if DBCC SQLPERF cleared the stats — skip.
            if (dWait < 0 || dTasks < 0 || dSignal < 0) continue;
            snap.Deltas.Add(new WaitDelta
            {
                WaitType = wt,
                Category = WaitCategoryClassifier.Classify(wt),
                DeltaWaitMs = dWait,
                DeltaTasks = dTasks,
                DeltaSignalMs = dSignal,
            });
        }
        return snap;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* best effort */ }
        _cts.Dispose();
    }
}
