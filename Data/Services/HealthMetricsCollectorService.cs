/* In the name of God, the Merciful, the Compassionate */

// #57 (2026-07-15): the DBA dashboard's "Per-Server Health" cards (CPU / Memory / Blocked /
// Deadlocks / Top-Wait) rendered "--" forever because nothing ever called
// HealthCheckService.GetHealthStatusAsync — it was dead code. This is the background collector
// that calls it, on a timer, across every enabled server, mirroring the AlertEvaluationService /
// BlockingForensicsService lifecycle (PeriodicTimer loop, Start()/Stop(), registered in
// AddSharedServices, started from both App.xaml.cs and WindowsServiceHost.cs).
//
// The one thing this class exists to get right: it ALWAYS resolves the owning ServerConnection
// and passes it into GetHealthStatusAsync, so each server gets its OWN connection — never the
// arg-less single-instance factory (see HealthCheckService.GetHealthStatusAsync's XML doc for why
// that would silently show every server the same numbers under different names).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Timer-based background collector that keeps <see cref="HealthCheckService"/>'s per-server
    /// live metrics fresh across the whole enabled estate.
    /// </summary>
    // Measured 2026-11-17 on the default instance `.` (meta evidence/service-heavy-collectors-cadence-and-history-size-2026-11-17):
    // 16 ms CPU and 2,358 reads a run, 69 CPU-s a day at the old 20 s.
    [CollectorCadence("Health metrics", CostClass.Light, "HealthMetrics:CollectSeconds", DefaultCollectSeconds, CadenceUnit.Seconds,
        ConfiguredReader = nameof(ConfiguredCollectInterval),
        Note = "Measured on a test server: 16 ms CPU and 2,358 reads a run.")]
    public class HealthMetricsCollectorService : IDisposable, IDeferrableEngine
    {
        /// <summary>C4 (Adrian 2026-11-17, "Stricter"): HealthMetrics:CollectSeconds' default, was 20. A value under 10, or
        /// not a number, reads as this.</summary>
        internal const int DefaultCollectSeconds = 60;

        private readonly ILogger<HealthMetricsCollectorService> _logger;
        private readonly ServerConnectionManager _connections;
        private readonly HealthCheckService _healthCheck;
        private readonly int _collectSeconds;

        /// <summary>Caps concurrent per-server collections so a large estate can't be stormed
        /// all at once — mirrors CheckExecutionService's per-instance SemaphoreSlim(7) pattern.</summary>
        private const int MaxConcurrentCollections = 7;
        private readonly SemaphoreSlim _throttle = new(MaxConcurrentCollections, MaxConcurrentCollections);

        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;
        private bool _isRunning;

        public HealthMetricsCollectorService(
            ILogger<HealthMetricsCollectorService> logger,
            ServerConnectionManager connections,
            HealthCheckService healthCheck,
            IConfiguration? configuration = null,
            AlertDefinitionService? alertDefinitions = null)
        {
            _logger = logger;
            _connections = connections;
            _healthCheck = healthCheck;
            _alertDefinitions = alertDefinitions;

            _collectSeconds = (int)ConfiguredCollectInterval(configuration).TotalSeconds;
        }

        /// <summary>HealthMetrics:CollectSeconds as this collector runs it: under 10, or not a number, reads as the default.
        /// The constructor and the collection report read it here (gate G-3).</summary>
        internal static TimeSpan ConfiguredCollectInterval(IConfiguration? configuration)
        {
            var seconds = ConfigInt.Read(configuration, "HealthMetrics:CollectSeconds", DefaultCollectSeconds);
            return TimeSpan.FromSeconds(seconds < 10 ? DefaultCollectSeconds : seconds);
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

        /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Nothing to do here: what it last collected lives in HealthCheckService, and the pages that show it carry the one notice (LiveDataOffNotice).
        /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() { /* nothing to do */ }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed() { /* nothing to do */ }

        /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
        public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(_collectSeconds);

        private void AnnounceGateIfClosed()
        {
            AlertEngineGate.AnnounceIfClosed(_logger, "Health metrics collector", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
        }

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            _logger.LogInformation("Health metrics collector started ({IntervalS}s tick)", _collectSeconds);
            AnnounceGateIfClosed();
        }

        public void Stop()
        {
            _isRunning = false;
            _cts.Cancel();
            _logger.LogInformation("Health metrics collector stopped");
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_collectSeconds));

            // Collect once immediately on startup so the dashboard has real numbers on first
            // load instead of waiting a full tick.
            try { await CollectAllAsync(ct); }
            catch (OperationCanceledException) { return; }
            // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); return; }
            catch (Exception ex) { _logger.LogError(ex, "Initial health metrics collection failed"); }

            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await CollectAllAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
                {
                    CancellationClassifier.LogCoincident(_logger, ex);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Health metrics collection cycle failed");
                }
            }
        }

        /// <summary>
        /// One full pass across every enabled connection's server list, bounded to
        /// <see cref="MaxConcurrentCollections"/> concurrent per-server polls. A server that does not
        /// answer is marked offline inside HealthCheckService (ApplyPollOutcome, the one I1 decision:
        /// a refusal after the connection opened is NOT offline) and does not affect any other server's result.
        /// </summary>
        private async Task CollectAllAsync(CancellationToken ct)
        {
            if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on
            HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            var tasks = new List<Task>();
            foreach (var conn in _connections.GetEnabledConnections())
            {
                foreach (var serverName in conn.GetServerList())
                {
                    if (ct.IsCancellationRequested) break;
                    tasks.Add(CollectOneThrottledAsync(conn, serverName, ct));
                }
            }

            if (tasks.Count > 0)
                await Task.WhenAll(tasks);
        }

        private async Task CollectOneThrottledAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            await _throttle.WaitAsync(ct);
            try
            {
                // GetHealthStatusAsync already catches every exception internally and records the
                // outcome (online with parts unmeasured, offline, or unchanged) on the persisted health
                // object, so this try/catch is defensive only.
                await _healthCheck.GetHealthStatusAsync(serverName, connection);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Health metrics collection failed for {Server}", serverName);
            }
            finally
            {
                _throttle.Release();
            }
        }

        /// <summary>
        /// On-demand refresh of a single server, used by the Health page's "Refresh" button so it
        /// triggers a real poll instead of only reading whatever the last timer tick cached.
        /// </summary>
        public async Task CollectServerAsync(string serverName, CancellationToken ct = default)
        {
            var connection = _connections.GetEnabledConnections()
                .FirstOrDefault(c => c.GetServerList().Any(s => string.Equals(s, serverName, StringComparison.OrdinalIgnoreCase)));
            if (connection == null) return;

            await CollectOneThrottledAsync(connection, serverName, ct);
        }

        public void Dispose()
        {
            Stop();
            // K6 (CancelledReadLoggedAsFailureCensusTests.No_timed_Wait_result_is_thrown_away): a stop that timed out leaves a trace.
            try
            {
                if (_loopTask is { } loop && !loop.Wait(TimeSpan.FromSeconds(5)))
                    _logger.LogWarning("Health metrics collector did not stop within 5 seconds; its last poll is still running");
            }
            catch { /* best effort: a loop that ended by cancellation throws here, and that is the stop working */ }
            _cts?.Dispose();
            _throttle?.Dispose();
        }
    }
}
