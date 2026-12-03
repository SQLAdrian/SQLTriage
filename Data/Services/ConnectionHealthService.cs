/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:ConnectionHealthService.Class — background pinger for server connection health status
    /// <summary>
    /// Background singleton that pings each enabled server connection every 30 seconds
    /// and exposes a live up/down status dictionary for use in NavMenu and Dashboard.
    /// Uses PeriodicTimer + cancellation-driven loop; exceptions are observed per cycle.
    /// </summary>
    [CollectorCadence("Connection ping", CostClass.Unmeasured, "ConnectionHealth:PollIntervalSeconds", DefaultPollIntervalSeconds, CadenceUnit.Seconds,
        ConfiguredReader = nameof(ConfiguredPollInterval),
        MeasureItem = "queue/collector-cadence-unmeasured-collectors.md")]
    public class ConnectionHealthService : IDisposable, IDeferrableEngine
    {
        /// <summary>ConnectionHealth:PollIntervalSeconds' default; 0 or less, or not a number, reads as this.</summary>
        internal const int DefaultPollIntervalSeconds = 30;

        public enum ServerStatus { Unknown, Online, Offline }

        public record HealthEntry(ServerStatus Status, DateTime LastChecked, string? Error);

        private readonly TimeSpan PollInterval;

        private readonly ServerConnectionManager _connections;
        private readonly ILogger<ConnectionHealthService> _logger;
        private readonly ConcurrentDictionary<string, HealthEntry> _status = new(StringComparer.OrdinalIgnoreCase);

        // EngineEdition 5 = Azure SQL DB, 8 = Azure SQL Managed Instance
        private readonly ConcurrentDictionary<string, bool> _isAzure = new(StringComparer.OrdinalIgnoreCase);

        // Cached SQL Server major version + edition string per server.
        // Probed once on the first successful health-check; consumers (Query
        // Plan modal, NoPants index-create UI) read these to gate features
        // like ONLINE / RESUMABLE that have version/edition requirements.
        private readonly ConcurrentDictionary<string, ServerCapabilities> _caps =
            new(StringComparer.OrdinalIgnoreCase);

        // B1 (2026-07-13, ruling R-B1): canonical server identity, keyed by whatever
        // connection alias the user entered (".", "localhost", an IP, a DNS name).
        // Value = SERVERPROPERTY('ServerName'), probed once per alias alongside the
        // existing capability probe below. Two aliases that point at the SAME physical
        // instance resolve to the identical canonical value — live-verified 2026-07-13:
        // ".", "localhost", and the machine name all returned canonical "MSI" for the
        // default instance via sqlcmd. Consumers key their estate-aggregate dictionaries
        // on this value instead of the raw alias so a re-aliased server isn't double
        // counted; the alias itself is untouched everywhere else (display, navigation,
        // connection-status lookups all still use the alias).
        private readonly ConcurrentDictionary<string, string> _canonicalName =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Resolves a connection alias to its canonical server identity
        /// (SERVERPROPERTY('ServerName')), or returns the alias unchanged if it hasn't
        /// been probed yet (first few seconds after startup, or a breaker-skipped server).
        /// Safe by construction: an unresolved alias just behaves as its own canonical key,
        /// so no consumer can regress below current (alias-keyed) behaviour.
        /// </summary>
        public string ResolveCanonical(string serverName) =>
            _canonicalName.TryGetValue(serverName, out var canonical) && !string.IsNullOrWhiteSpace(canonical)
                ? canonical
                : serverName;

        /// <summary>SQL Server version + edition info exposed for feature-gating.</summary>
        /// <param name="MajorVersion">SQL Server major version (e.g. 14 = 2017, 15 = 2019, 16 = 2022). 0 if unknown.</param>
        /// <param name="Edition">Full edition string (e.g. "Enterprise Edition (64-bit)"). null if unknown.</param>
        /// <param name="IsEnterpriseClass">True for Enterprise / Developer / Evaluation editions, which support online/resumable index ops.</param>
        public record ServerCapabilities(int MajorVersion, string? Edition, bool IsEnterpriseClass);

        /// <summary>Returns capabilities for a server, or null if not yet probed.</summary>
        public ServerCapabilities? GetCapabilities(string serverName)
            => _caps.TryGetValue(serverName, out var v) ? v : null;

        private readonly CancellationTokenSource _cts = new();
        private readonly ServerCircuitBreakerService? _breaker;
        private Task? _loopTask;
        private bool _disposed;

        public event Action? OnStatusChanged;

        /// <summary>Returns true if the server is Azure SQL DB or Azure SQL MI.</summary>
        public bool IsAzureSql(string serverName)
            => _isAzure.TryGetValue(serverName, out var v) && v;

        public ConnectionHealthService(ServerConnectionManager connections, ILogger<ConnectionHealthService> logger,
            IConfiguration? configuration = null,
            ServerCircuitBreakerService? breaker = null,
            AlertDefinitionService? alertDefinitions = null)
        {
            _connections = connections;
            _logger = logger;
            _breaker = breaker;
            _alertDefinitions = alertDefinitions;
            PollInterval = ConfiguredPollInterval(configuration);
        }

        /// <summary>ConnectionHealth:PollIntervalSeconds as the ping runs it: 0 or less, or not a number, reads as the
        /// default. The constructor and the collection report read it here (gate G-3).</summary>
        internal static TimeSpan ConfiguredPollInterval(IConfiguration? configuration)
        {
            var intervalSeconds = ConfigInt.Read(configuration, "ConnectionHealth:PollIntervalSeconds", DefaultPollIntervalSeconds);
            return TimeSpan.FromSeconds(intervalSeconds > 0 ? intervalSeconds : DefaultPollIntervalSeconds);
        }

        // INV-N1 (lane service-first-U3): off in a community build until "Watch my servers and pop up alerts" is on.
        // Read on every tick, so the switch takes effect without a restart. Guards: CommunityCollectorsOffTests,
        // NotifyPolicyCensusTests (item 7) and CommunityBackgroundQueryCensusTests.
        private readonly AlertDefinitionService? _alertDefinitions;

        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

        /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Deferred: forget the up/down state, so a page reads Unknown rather than a stale Online. Resumed: the next tick measures again.
        /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() { _status.Clear(); }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed() { /* nothing to do */ }

        /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
        public TimeSpan LiveTickInterval => PollInterval;

        private void AnnounceGateIfClosed()
        {
            AlertEngineGate.AnnounceIfClosed(_logger, "Connection health monitor", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
        }

        /// <summary>Start polling. Called once from App startup after DI is ready.</summary>
        public void Start()
        {
            if (_loopTask != null) return;
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
            AnnounceGateIfClosed();
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            // Immediate first check
            try { await CheckAllAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) return; }
            catch (Exception ex) { _logger.LogError(ex, "Initial health check cycle failed"); }

            using var timer = new PeriodicTimer(PollInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try { await CheckAllAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) break; }
                    catch (Exception ex) { _logger.LogError(ex, "Health check cycle failed"); }
                }
            }
            catch (OperationCanceledException) { /* shutdown */ }
        }

        /// <summary>Returns the current health status for a server name (or Unknown if not yet checked).</summary>
        public HealthEntry GetStatus(string serverName)
            => _status.TryGetValue(serverName, out var e) ? e : new HealthEntry(ServerStatus.Unknown, DateTime.MinValue, null);

        /// <summary>Snapshot of all known statuses.</summary>
        public IReadOnlyDictionary<string, HealthEntry> AllStatuses => _status;

        /// <summary>Count of servers currently online.</summary>
        public int OnlineCount => CountByStatus(ServerStatus.Online);

        /// <summary>Count of servers currently offline.</summary>
        public int OfflineCount => CountByStatus(ServerStatus.Offline);

        private int CountByStatus(ServerStatus s)
        {
            int n = 0;
            foreach (var e in _status.Values) if (e.Status == s) n++;
            return n;
        }

        private async Task CheckAllAsync(CancellationToken ct = default)
        {
            if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on
            HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            var enabled = _connections.GetEnabledConnections();
            var tasks = new List<Task>();
            var currentServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var conn in enabled)
            {
                foreach (var server in conn.GetServerList())
                {
                    var s = server;
                    var c = conn;
                    currentServers.Add(s);
                    tasks.Add(CheckServerAsync(c, s, ct));
                }
            }

            await Task.WhenAll(tasks);

            // Micro-nit fix (2026-07-13): a deleted server's last-known status otherwise
            // persists in _status forever, so OnlineCount (surfaced as "N online" in NavMenu)
            // never decrements when a server is removed from /servers. Prune any tracked key
            // that's no longer in the current enabled server set before notifying subscribers
            // — NavMenu already subscribes to OnStatusChanged, so this self-heals within one
            // poll interval with no new event needed.
            foreach (var staleKey in _status.Keys)
            {
                if (!currentServers.Contains(staleKey))
                    _status.TryRemove(staleKey, out _);
            }

            OnStatusChanged?.Invoke();
        }

        private async Task CheckServerAsync(ServerConnection conn, string serverName, CancellationToken outerCt)
        {
            if (_breaker != null && !_breaker.ShouldAttempt(serverName))
                return;

            // Invariant B-prime (2026-09-19): our own fault is not evidence about the server. Building
            // the connection string is OUR code (a stored credential that will not decrypt, a missing
            // SQL-auth user name) and asks the server nothing, so a failure here neither counts against
            // the breaker nor marks the server Offline: it is Unknown, with the reason kept. It is done
            // BEFORE the try below because that try's catch must stay broad (see there).
            string connStr;
            try
            {
                connStr = conn.GetConnectionString(serverName, "master") +
                          ";Connect Timeout=5;Application Name=SQLTriage-HealthCheck";
            }
            catch (Exception ex)
            {
                var before = GetStatus(serverName);
                _status[serverName] = new HealthEntry(ServerStatus.Unknown, DateTime.UtcNow, ex.Message);
                if (before.Status != ServerStatus.Unknown || before.Error != ex.Message)
                    _logger.LogWarning("Health check could not be attempted for {Server}: {Error}. This is not evidence the server is down", serverName, ex.Message);
                return;
            }

            try
            {
                using var sql = new SqlConnection(connStr);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                await sql.OpenAsync(cts.Token);

                // Probe SERVERPROPERTY values once per session: EngineEdition
                // (Azure detection), ProductMajorVersion, Edition, and ServerName
                // (B1 canonical identity — see _canonicalName above).
                // EngineEdition: 3 = Enterprise, 5 = Azure SQL DB, 6 = DataWarehouse,
                //                8 = Azure SQL MI; Enterprise/Developer/Evaluation
                //                support online + resumable index operations.
                if (!_isAzure.ContainsKey(serverName))
                {
                    try
                    {
                        using var cmd = sql.CreateCommand();
                        cmd.CommandText = SqlSessionSafety.DefaultPrefix + @"
                            SELECT
                                CAST(SERVERPROPERTY('EngineEdition') AS int)        AS EngineEdition,
                                CAST(SERVERPROPERTY('ProductMajorVersion') AS int)  AS ProductMajorVersion,
                                CAST(SERVERPROPERTY('Edition') AS nvarchar(256))    AS Edition,
                                CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS CanonicalServerName";
                        cmd.CommandTimeout = 4;
                        using var rdr = await cmd.ExecuteReaderAsync(cts.Token);
                        int ee = 0, pmv = 0;
                        string? ed = null;
                        string? canonicalName = null;
                        if (await rdr.ReadAsync(cts.Token))
                        {
                            ee = rdr.IsDBNull(0) ? 0 : rdr.GetInt32(0);
                            pmv = rdr.IsDBNull(1) ? 0 : rdr.GetInt32(1);
                            ed = rdr.IsDBNull(2) ? null : rdr.GetString(2);
                            canonicalName = rdr.IsDBNull(3) ? null : rdr.GetString(3);
                        }
                        _isAzure[serverName] = ee == 5 || ee == 8;

                        if (!string.IsNullOrWhiteSpace(canonicalName))
                            _canonicalName[serverName] = canonicalName;

                        // Enterprise-class engines: 3 = Enterprise (incl. Developer/Evaluation),
                        // 5 = Azure SQL DB Premium tiers also expose ONLINE; 8 = Azure MI Business Critical.
                        // Conservative gate: anything except Standard/Web/Express.
                        bool isEnterpriseClass = ee == 3 || ee == 5 || ee == 8 ||
                            (ed != null && (ed.Contains("Enterprise", StringComparison.OrdinalIgnoreCase)
                                         || ed.Contains("Developer", StringComparison.OrdinalIgnoreCase)
                                         || ed.Contains("Evaluation", StringComparison.OrdinalIgnoreCase)));

                        _caps[serverName] = new ServerCapabilities(pmv, ed, isEnterpriseClass);

                        if (_isAzure[serverName])
                            _logger.LogInformation("Azure SQL detected: {Server} (EngineEdition={E})", serverName, ee);
                        _logger.LogDebug("Server caps probed: {Server} v{Ver} edition='{Ed}' enterpriseClass={Ent}",
                            serverName, pmv, ed, isEnterpriseClass);
                        // B1: log the alias→canonical resolution at Information so a live-probe
                        // can confirm two aliases for the same instance land on one canonical key.
                        _logger.LogInformation("B1 canonical identity: alias '{Alias}' → canonical '{Canonical}'",
                            serverName, canonicalName ?? "(unresolved)");
                    }
                    catch (Exception ex)
                    {
                        _isAzure[serverName] = false;
                        _logger.LogDebug(ex, "Server capability probe failed for {Server}", serverName);
                    }
                }

                _status[serverName] = new HealthEntry(ServerStatus.Online, DateTime.UtcNow, null);
                _breaker?.RecordSuccess(serverName);
                _logger.LogDebug("Health check OK: {Server}", serverName);
            }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
            {
                throw;
            }
            // K5: the classifier decides, and ONLY while the caller's own token is cancelled. This try opens on a linked 6 s timeout
            // (cts), and that timeout can reach here as a SqlException saying "Operation cancelled by user": a hung server,
            // which is the failure the catch below records. So the classifier's message rule must not answer for it.
            catch (Exception cancelEx) when (outerCt.IsCancellationRequested && CancellationClassifier.IsCancelled(cancelEx, outerCt)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, outerCt); }
            catch (Exception ex)
            {
                // The only server call left in the try above is OpenAsync, the login: the SERVERPROPERTY
                // probe has its own catch and needs no permission. So everything that lands here is a
                // failed login, and a failed login stays a breaker failure and stays Offline (ruled
                // 2026-09-19: a wrong or expired credential retried every poll can lock an Active
                // Directory account, and the breaker's back-off is what prevents that). The catch stays
                // broad ON PURPOSE: CancelAfter(6 s) turns a HUNG server into an
                // OperationCanceledException, a non-SQL exception that IS a genuine no-answer, so a
                // "non-SQL means ours" rule here would blind the breaker to hung servers. The cause goes
                // to the breaker, whose shared classifier finds nothing answered in a login failure.
                _breaker?.RecordFailure(serverName, ex);
                var prev = GetStatus(serverName);
                _status[serverName] = new HealthEntry(ServerStatus.Offline, DateTime.UtcNow, ex.Message);

                if (prev.Status != ServerStatus.Offline)
                    _logger.LogWarning("Server went offline: {Server} — {Error}", serverName, ex.Message);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _cts.Cancel(); } catch { /* already disposed: there is nothing left to cancel */ }

            try
            {
                if (_loopTask != null && !_loopTask.Wait(TimeSpan.FromSeconds(2)))
                    _logger.LogWarning("ConnectionHealthService loop did not exit within 2s");
            }
            catch { /* the loop ended by faulting or by its cancel: it has stopped, which is all Dispose needs */ }

            _cts.Dispose();
        }
    }
}
