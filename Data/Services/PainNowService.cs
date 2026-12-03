/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// "What hurts now" for the server the panels are looking at (lane live-pain-now, stage B, 2026-09-27).
    /// DI singleton; REGISTERED only, never started: it samples when a panel asks (R-M1).
    ///
    /// <para>Per server (keyed by the connection's <c>DataSource</c>) it keeps the previous snapshot and the
    /// last result, so every rate is a delta between two of ITS OWN samples (INV-P4: it never calls
    /// <see cref="WaitStatsService"/>.GetSnapshotAsync, whose shared _lastCumulative the 30 s trend owns, nor
    /// DiskIoService.GetSnapshotAsync, which sleeps a 5 s window). Sampling is single-flight per server, and a
    /// result younger than <see cref="CacheFor"/> is returned as is, so two routes or tabs never double-sample
    /// (R-M4). Pinned by PainNowServiceTests.</para>
    /// </summary>
    public sealed class PainNowService
    {
        /// <summary>A result younger than this is shared rather than re-sampled.</summary>
        public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

        private readonly Func<PainNowProbe> _open;
        private readonly Func<DateTime> _utcNow;
        private readonly ILogger<PainNowService> _logger;
        private readonly ConcurrentDictionary<string, ServerState> _servers = new(StringComparer.OrdinalIgnoreCase);

        private sealed class ServerState
        {
            public readonly SemaphoreSlim Gate = new(1, 1);
            public PainNowSnapshot? Previous;
            public PainNowResult? Result;
            public DateTime ResultAtUtc;
        }

        /// <summary>K15 (T3-R7): the alert store the latency thresholds are read from. Null only where none is wired.</summary>
        private readonly AlertDefinitionService? _alertDefinitions;

        public PainNowService(IDbConnectionFactory connectionFactory, ILogger<PainNowService> logger,
            AlertDefinitionService? alertDefinitions = null)
            : this(() => PainNowSampler.Open(connectionFactory), () => DateTime.UtcNow, logger, alertDefinitions)
        {
        }

        internal PainNowService(Func<PainNowProbe> open, Func<DateTime> utcNow, ILogger<PainNowService> logger,
            AlertDefinitionService? alertDefinitions = null)
        {
            _open = open;
            _utcNow = utcNow;
            _logger = logger;
            _alertDefinitions = alertDefinitions;
        }

        /// <summary>
        /// K15 (ruling T3-R7): the disk latency alerts' thresholds for this sample, from the same source the Live
        /// Timeline reads (<see cref="PainLatencyRules.From"/>: <c>LiveTileRules.From</c> over
        /// <c>AlertDefinitionService.GetAlert</c>). Read on every sample, so an edit on the Alerts page takes effect at the
        /// next refresh. No alert store, a damaged one, or a read that throws gives
        /// <see cref="PainLatencyRules.Unreadable"/>: the analyser then judges with its constants and SAYS so.
        /// </summary>
        internal PainLatencyRules LatencyRules()
        {
            if (_alertDefinitions == null) return PainLatencyRules.Unreadable;
            try
            {
                return PainLatencyRules.From(_alertDefinitions.GetAlert, _alertDefinitions.IsStoreDamaged);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "What hurts now: the disk latency alerts could not be read; storage latency is judged with the default thresholds");
                return PainLatencyRules.Unreadable;
            }
        }

        /// <summary>
        /// The current judgement for the selected server. Throws only when the server cannot be reached or read
        /// at all; a section this login cannot read is reported INSIDE the result, never thrown.
        /// <paramref name="maxWindowSeconds"/> is the analyser's stale-window bound (INV-F1, ruling R-PN): the panel
        /// passes <see cref="PainNowAnalyzer.WindowBoundFor"/> of the refresh interval in force.
        /// </summary>
        public async Task<PainNowResult> GetAsync(CancellationToken ct = default,
            double maxWindowSeconds = PainNowAnalyzer.MaxDeltaWindowSeconds)
        {
            using var probe = _open();
            var state = _servers.GetOrAdd(probe.Server, _ => new ServerState());

            await state.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (state.Result != null && _utcNow() - state.ResultAtUtc < CacheFor)
                    return state.Result;

                var snapshot = await probe.SampleAsync(ct).ConfigureAwait(false);
                var result = PainNowAnalyzer.Analyze(state.Previous, snapshot, maxWindowSeconds, LatencyRules());
                state.Previous = snapshot;
                state.Result = result;
                state.ResultAtUtc = _utcNow();
                if (result.NotVisible.Count > 0)
                    _logger.LogDebug("What hurts now on {Server}: {Count} signal(s) not visible", probe.Server, result.NotVisible.Count);
                return result;
            }
            finally
            {
                state.Gate.Release();
            }
        }
    }
}
