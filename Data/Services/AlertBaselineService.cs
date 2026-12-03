/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:AlertBaselineService.Class — collects alert samples and computes IQR-based dynamic thresholds
    /// <summary>
    /// Collects alert metric samples and computes per-server IQR-based dynamic thresholds.
    ///
    /// Lifecycle:
    ///   1. On startup — aggressive seeding mode: runs every seedable alert (enabled, canBaseline,
    ///      not handler-routed, frequencySeconds at most SeedHorizonSeconds) every 15s until each
    ///      alert/server pair is terminal: MinSeedSamples (10) samples, or MaxSeedAttempts (12)
    ///      attempts in this process, whatever they returned. Worst case about 5 minutes.
    ///   2. Normal mode — collects one sample per alert evaluation (piggybacked from
    ///      AlertEvaluationService, no extra SQL queries).
    ///   3. Nightly — recomputes IQR stats (P25/P50/P75/P95) from rolling 30-day window.
    ///
    /// Thresholds (Median + IQR), computed in BOTH directions and selected by the alert's own
    /// operator — see <see cref="SelectFences"/> and the note on <see cref="ComputeStats"/>:
    ///   greater_than: Warning  = max(P75 + 1.5 × IQR, P95); Critical = max(P75 + 3.0 × IQR, Warning)
    ///   less_than:    Warning  = min(P25 - 1.5 × IQR, P05); Critical = min(P25 - 3.0 × IQR, Warning)
    ///   Minimum 10 samples required before thresholds are trusted.
    ///   IQR of zero produces NO fence in either direction (ruling 2026-08-23 #2) - only the
    ///   alert's fixed thresholds apply. Nor does a pair with no warning band (crit not beyond
    ///   warn), whatever the IQR (invariant A, 2026-09-19). See <see cref="SelectFences"/>.
    /// </summary>
    [CollectorCadence("Alert baseline recompute", CostClass.Unmeasured, "", NormalIntervalSeconds, CadenceUnit.Seconds,
        MeasureItem = "queue/collector-cadence-unmeasured-collectors.md",
        Note = "After start it seeds every 15 s, up to 12 attempts, then recomputes hourly.")]
    public class AlertBaselineService : IDisposable, IDeferrableEngine
    {
        // ── Constants ────────────────────────────────────────────────────────

        internal const int MinSeedSamples = 10;
        private const int SeedIntervalSeconds = 15;    // aggressive seed cadence
        private const int NormalIntervalSeconds = 3600;  // recompute stats hourly

        /// <summary>
        /// S1 TERMINATION (lane own-query-cost-trace-and-tune, 2026-10-13). Every (alert, server) pair the seeder
        /// visits is TERMINAL once it holds <see cref="MinSeedSamples"/> stored samples OR has used this many seed
        /// attempts in this process, whatever each attempt returned: a value, NULL / no row, no sample (a cumulative
        /// counter's first reading), an exception or a timeout. "Seeding complete" means every tracked pair is
        /// terminal, so the 15 s seed timer always stops. Before this, a query that returned NULL on an idle server
        /// stored nothing and counted nothing, and the seeder re-ran it every 15 s for ever (PROVED on AG2 2026-10-13:
        /// six alerts never stopped, index_fragmentation 40 seeder runs in 10 minutes at ~120k reads each).
        /// <para>Why MinSeedSamples + 2 = 12: room for a cumulative counter's first no-sample reading plus one
        /// transient failure, and it caps a NULL-prone pair at 12 runs per start. WORST CASE per pair per start:
        /// MaxSeedAttempts x max(15 s seed interval, 10 s default connect timeout (ServerConnection) + 15 s command
        /// timeout) = 12 x 25 s = about 5 minutes. The counter is in memory and per process, so a restart or a
        /// <see cref="ResetBaselineAsync"/> grants a fresh 12.</para>
        /// Guards, by real name: BaselineSeederTerminationTests.Seeding_completes_and_stops_its_timer_after_MaxSeedAttempts_cycles_against_a_dead_endpoint,
        /// BaselineSeederTerminationTests.Completion_through_RecordSample_stops_the_seed_timer and
        /// BaselineSeederTerminationTests.A_null_result_counts_as_an_attempt_and_stores_no_sample.
        /// </summary>
        internal const int MaxSeedAttempts = MinSeedSamples + 2;

        /// <summary>
        /// S2 COST BOUND (2026-10-13): the seeder never runs an alert whose own schedule is slower than this horizon.
        /// Such an alert learns its baseline from the evaluator's own samples (<see cref="RecordSample"/>) at its shipped
        /// cadence instead. Seeding an 86,400 s alert every 15 s ran a ~120k-read fragmentation scan 40 times in ten
        /// minutes (PROVED on AG2, 2026-10-13). Enforced ONLY inside <see cref="SeedableAlerts"/>; since lane
        /// alert-cadence-tiers (2026-10-15) it binds an alert with no cadence tier, and a tiered alert is bound on cost
        /// instead (<see cref="AlertCadence.SeedableByCost"/>). Guard:
        /// BaselineSeederTerminationTests.Every_shipped_seedable_alert_runs_inside_the_seed_horizon.
        /// </summary>
        internal const int SeedHorizonSeconds = 300;
        private const int RetentionDays = 30;
        private const double WarnMultiplier = 1.5;
        private const double CritMultiplier = 3.0;

        // Trend detection: minimum samples needed for a meaningful slope, and the
        // window of recent samples to regress over (avoids ancient data skewing slope).
        private const int TrendMinSamples = 20;
        private const int TrendWindowHours = 72;   // look back 3 days for slope
        // A slope is "trending" when it exceeds this fraction of the median per hour.
        // e.g. 0.005 = alert if rising > 0.5% of median per hour = ~12% per day.
        private const double TrendWarnSlopeRatio = 0.005;
        private const double TrendCritSlopeRatio = 0.015;
        // alerts-r2-13: a slope alone is a fabricated shape when the points do not actually lie on a
        // line — noise around a flat mean produces a non-zero OLS slope that fits nothing. The trend
        // fire is the one basis that prints no threshold a reader could sanity-check, so it must also
        // require the regression to explain the data. Same reliability floor ForecastService uses
        // (ForecastService.ForecastResult.IsReliable gates on RSquared >= 0.3).
        private const double TrendMinRSquared = 0.3;

        // ── Fields ───────────────────────────────────────────────────────────

        private readonly ILogger<AlertBaselineService> _logger;
        private readonly AlertDefinitionService _definitions;
        private readonly ServerConnectionManager _connections;
        private readonly liveQueriesCacheStore _cache;
        private readonly IUserSettingsService _settings;

        private readonly System.Timers.Timer _seedTimer;
        private readonly System.Timers.Timer _computeTimer;
        private readonly SemaphoreSlim _lock = new(1, 1);

        // alert_id:server_name -> sample count (for progress)
        private readonly ConcurrentDictionary<string, int> _sampleCounts = new(StringComparer.OrdinalIgnoreCase);

        // alert_id:server_name -> seed attempts made in THIS process (S1; keyed exactly like _sampleCounts)
        private readonly ConcurrentDictionary<string, int> _seedAttempts = new(StringComparer.OrdinalIgnoreCase);

        // alert_id:server_name -> computed stats (in-memory cache, refreshed hourly)
        private readonly ConcurrentDictionary<string, BaselineStats> _stats = new(StringComparer.OrdinalIgnoreCase);

        private bool _seedingComplete;
        private bool _disposed;

        // ── Public surface ───────────────────────────────────────────────────

        /// <summary>True once every tracked alert/server pair is terminal (S1): it holds MinSeedSamples stored samples or
        /// has used MaxSeedAttempts seed attempts in this process. It does NOT mean every pair has a learned baseline:
        /// <see cref="SeededCount"/> says how many do.</summary>
        public bool SeedingComplete => _seedingComplete;

        /// <summary>
        /// alerts-r1-11: whether the learned-baseline feature is switched on at all. When it is off,
        /// <see cref="StartAsync"/> returns before loading sample counts, so <see cref="SeedingComplete"/>
        /// never flips and a naive "show the banner until seeding is complete" renders a seeding
        /// progress bar forever for a feature nobody turned on. The banner reads this so it does not
        /// claim an ongoing measurement that is not happening.
        /// </summary>
        public bool IsBaselineEnabled => _settings.GetAlertBaselineEnabled();

        /// <summary>
        /// Progress 0.0–1.0 across the alert/server pairs the seeder is seeding
        /// (<see cref="TrackedSampleCounts"/>).
        /// Useful for showing a progress bar during initial seeding.
        /// </summary>
        public double SeedingProgress
        {
            get
            {
                // A terminal pair (S1) is done seeding whether or not it filled, so it counts as complete here.
                var keys = TrackedSampleKeys();
                if (keys.Count == 0) return 0;
                var total = keys.Count * MinSeedSamples;
                var current = keys.Sum(k => IsSeedTerminal(k) ? MinSeedSamples : Math.Min(SampleCount(k), MinSeedSamples));
                return total == 0 ? 0 : Math.Min(1.0, (double)current / total);
            }
        }

        /// <summary>Number of seeded pairs (<see cref="TrackedSampleCounts"/>) that have reached the minimum sample threshold.
        /// Still "pairs with at least MinSeedSamples stored samples", not "terminal pairs" (the banner states it).</summary>
        public int SeededCount => TrackedSampleCounts().Count(v => v >= MinSeedSamples);
        /// <summary>Total alert/server pairs being seeded (<see cref="TrackedSampleCounts"/>).</summary>
        public int TotalPairCount => TrackedSampleCounts().Count;
        /// <summary>S1: tracked pairs that are terminal WITHOUT MinSeedSamples (attempts used up). Their learned baseline
        /// fills from the evaluator's own samples later; their fixed thresholds apply meanwhile.</summary>
        internal int CouldNotSeedCount => TrackedSampleKeys().Count(k => IsSeedTerminal(k) && SampleCount(k) < MinSeedSamples);

        public event Action? OnProgressChanged;

        // ── Constructor ──────────────────────────────────────────────────────

        public AlertBaselineService(
            ILogger<AlertBaselineService> logger,
            AlertDefinitionService definitions,
            ServerConnectionManager connections,
            liveQueriesCacheStore cache,
            IUserSettingsService settings)
        {
            _logger = logger;
            _definitions = definitions;
            _connections = connections;
            _cache = cache;
            _settings = settings;

            _seedTimer = new System.Timers.Timer(SeedIntervalSeconds * 1000) { AutoReset = true };
            _seedTimer.Elapsed += async (_, _) => { if (_disposed) return; await RunSeedCycleAsync(); };

            _computeTimer = new System.Timers.Timer(NormalIntervalSeconds * 1000) { AutoReset = true };
            _computeTimer.Elapsed += async (_, _) => { if (_disposed) return; await RunComputeTickAsync(); };
        }

        // ── Startup ──────────────────────────────────────────────────────────

        /// <summary>
        /// Marker for the one-shot purge below. Dated, so a later repair of the same table gets
        /// its own marker instead of being swallowed by this one.
        /// </summary>
        internal const string CumulativePurgeMarker = "purge-cumulative-baselines-2026-08-23";

        /// <summary>
        /// Throws away every learned sample and fence belonging to an alert that has just been
        /// reclassified as a cumulative counter, exactly once per database.
        ///
        /// <para>Those rows are measurements of a DIFFERENT quantity. A page_splits sample of
        /// 1,554,744 was a since-startup total; from now on the same alert records a rate of a
        /// few per second. Keeping them would poison the baseline two ways. The fences computed
        /// from totals sit millions above any real rate, so a genuine breach would never fire -
        /// stale-quiet. Worse, a series of running totals only ever climbs, which is a textbook
        /// rising trend: <c>is_trend_critical</c> is persisted in alert_baseline_stats and the
        /// evaluator promotes it to Critical without consulting the value at all, so the first
        /// honest rate sample after the upgrade would fire a Critical off a slope measured on
        /// totals. Purging is the only way the first post-upgrade cycle is quiet AND honest.</para>
        ///
        /// <para>Cost of the purge: these alerts re-seed from scratch, so their learned fences are
        /// unavailable for roughly the seeding window. Their fixed thresholds keep working
        /// throughout - and those are now compared to a real rate.</para>
        /// </summary>
        internal async Task PurgeStaleCumulativeBaselinesAsync()
        {
            try
            {
                var cumulative = _definitions.GetAllAlerts()
                    .Where(a => a.IsCumulativeCounter)
                    .Select(a => a.Id)
                    .ToList();
                if (cumulative.Count == 0) return;

                if (!await _cache.TryClaimSchemaMarkerAsync(CumulativePurgeMarker)) return;

                foreach (var id in cumulative)
                    await ResetBaselineAsync(id);

                _logger.LogInformation(
                    "Discarded the learned baseline for {N} alerts now measured as rates: their stored samples were since-startup totals, a different quantity. These alerts re-seed from scratch; their fixed thresholds are unaffected",
                    cumulative.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not purge the stale cumulative baselines");
            }
        }

        /// <summary>
        /// Marker for the one-shot purge below (L1 stage B, lane service-first-U2). Dated, like
        /// <see cref="CumulativePurgeMarker"/>, so a later repair gets its own marker.
        /// </summary>
        internal const string LatencyNoIoPurgeMarker = "purge-latency-no-io-samples-2026-09-28";

        /// <summary>The alerts whose stored learned samples measured something else before L1 stage B:
        /// the three windowed latency alerts stored a 0 whenever no I/O completed in the window (INV-D2
        /// now records no value under 20 I/Os), and long_running_query counted background waits and its
        /// own request (E25). Pinned by LatencyPurgeTests.PurgesOnceUnderItsMarker.</summary>
        internal static readonly IReadOnlyList<string> LatencyNoIoPurgeIds = new[]
        {
            "disk_latency_read", "disk_latency_write", "io_stall_time", "long_running_query",
        };

        /// <summary>
        /// Throws away the learned samples and fences of <see cref="LatencyNoIoPurgeIds"/>, exactly once per
        /// database. Shaped exactly like <see cref="PurgeStaleCumulativeBaselinesAsync"/>: the rows are a
        /// measurement of a different quantity, so keeping them would teach the fence zeros (or background
        /// waits) as normal. Cost: these alerts re-seed from scratch; their fixed thresholds are unaffected.
        /// </summary>
        internal async Task PurgeLatencyNoIoSamplesAsync()
        {
            try
            {
                if (!await _cache.TryClaimSchemaMarkerAsync(LatencyNoIoPurgeMarker)) return;

                foreach (var id in LatencyNoIoPurgeIds)
                    await ResetBaselineAsync(id);

                _logger.LogInformation(
                    "Discarded the learned baseline for four alerts whose measurement changed: the three latency alerts stored zeros when no I/O happened, and Long-Running Query counted background waits. They re-seed from scratch; fixed thresholds are unaffected");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not purge the latency baselines that stored zeros");
            }
        }

        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>FR-2 (C2-18's class): the gate as the collection report reads it (CollectorCadenceRegistry.GateOpen), the
        /// same AlertEngineGate.MayRun the seed and compute ticks consult. Tests: CollectionReportTests.S17j_*, S17k_*.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _definitions);

        public async Task StartAsync()
        {
            // Runs before the enabled check: the stale rows are wrong whether or not the learned
            // baseline is switched on today, and switching it on later must not resurrect them.
            await PurgeStaleCumulativeBaselinesAsync();
            await PurgeLatencyNoIoSamplesAsync();

            if (!_settings.GetAlertBaselineEnabled()) return;

            // Load existing sample counts from DB so we know where we left off
            await LoadSampleCountsAsync();

            // Initial stat computation from any existing data
            await RecomputeAllStatsAsync();

            // Start aggressive seeding if not yet complete
            CheckSeedingComplete(announce: false);
            if (!_seedingComplete)
            {
                _logger.LogInformation("Alert baseline seeding started — target {N} samples per alert/server pair", MinSeedSamples);
                _seedTimer.Start();
                // Run one cycle immediately
                _ = Task.Run(RunSeedCycleAsync);
            }
            else
            {
                _logger.LogInformation("Alert baseline already seeded — {N} pairs ready", SeededCount);
            }

            _computeTimer.Start();
        }

        // ── Sample recording (called by AlertEvaluationService) ──────────────

        /// <summary>
        /// Record a raw metric value for the given alert/server.
        /// Called after every successful alert query execution — no extra SQL needed.
        /// </summary>
        public void RecordSample(string alertId, string serverName, double value)
        {
            if (!_settings.GetAlertBaselineEnabled()) return;

            var alert = _definitions.GetAlert(alertId);
            if (alert == null || !alert.CanBaseline) return;

            var key = Key(alertId, serverName);
            var now = DateTime.UtcNow;

            // Fire-and-forget persist — don't block the evaluation thread
            _ = Task.Run(() => PersistSampleAsync(alertId, serverName, value, now));

            // Update in-memory count
            _sampleCounts.AddOrUpdate(key, 1, (_, old) => old + 1);

            if (!_seedingComplete)
            {
                CheckSeedingComplete();   // M2: completion here stops the seed timer too (CompleteSeeding)
                OnProgressChanged?.Invoke();
            }
        }

        // ── Threshold lookup (called by AlertEvaluationService) ──────────────

        /// <summary>
        /// Returns computed warning/critical thresholds for this alert/server, or null if
        /// insufficient samples exist. Respects per-server vs global setting.
        /// Data view for tests and display. NOT a firing decision: the evaluator calls EvaluateAdaptive.
        /// EvaluatorAdaptiveCallCensusTests fails if product code calls this.
        /// </summary>
        public (double? warn, double? crit) GetThresholds(string alertId, string serverName)
        {
            if (!_settings.GetAlertBaselineEnabled()) return (null, null);

            var alert = _definitions.GetAlert(alertId);
            if (alert == null || !alert.CanBaseline) return (null, null);

            var lookupKey = _settings.GetAlertBaselinePerServer()
                ? Key(alertId, serverName)
                : Key(alertId, "__global__");

            if (_stats.TryGetValue(lookupKey, out var s) && s.SampleCount >= MinSeedSamples)
                return SelectFences(s, alert.Operator);

            return (null, null);
        }

        /// <summary>
        /// Picks the fence pair that sits on the side of the data the alert calls bad: the LOWER
        /// pair for a <c>less_than</c> alert, the UPPER pair for everything else -- and returns NO
        /// fence at all when the window has no spread.
        ///
        /// <para>The whole B defect (2026-08-22) was that this decision did not exist. The
        /// evaluator applies whichever number it is handed through
        /// <c>AlertEvaluationService.IsThresholdBreached</c>, which reads the same operator, so a
        /// fence computed on the wrong side is not a mis-tuned threshold -- it is a fence that
        /// almost every sample is already past.</para>
        ///
        /// <para>ZERO SPREAD PRODUCES NO FENCE. Adrian's ruling, decisions 2026-08-23 05:00 #2:
        /// when the sample spread is zero the learned path produces no fence in either direction
        /// and only the alert's fixed thresholds apply. The measured case is buffer_cache_hit on
        /// server ".": 67 of 68 readings exactly 100, so the iqr is 0, p05 is 100, both lower
        /// fences land on 100, and a reading of 99.99096983926314 read Critical.</para>
        ///
        /// <para>ZERO SPREAD MEANS <c>Iqr &lt;= 0</c>, the ruling's literal (p25 == p75), and that
        /// is also the exact condition under which this method cannot return a fence PAIR at all.
        /// With iqr 0 the multiplier term vanishes from every one of the four fences, so
        /// warn and crit both collapse onto <c>max(p75, p95)</c> upward and onto
        /// <c>min(p25, p05)</c> downward: warn == crit, there is no warning band, and the first
        /// breach of any size is Critical. Two narrower readings were considered and rejected
        /// because each leaves a degenerate pair live: <c>min == max</c> does not even cover the
        /// ruled case (that window has a sample at 99.9909, so min != max), and <c>p05 == p95</c>
        /// misses a 95/5 split whose iqr is 0 while p95 is far from p75 -- warn and crit are still
        /// equal there. Both rejections are pinned in AlertBaselineFenceDirectionTests tier 6.
        /// A spread that is tiny but non-zero still produces a fence: the ruling says zero, and a
        /// tolerance would need a magic number chosen per metric scale.</para>
        ///
        /// <para>The gate is here and not in <see cref="ComputeStats"/> for three reasons. This is
        /// the only place a nullable fence can be expressed -- <see cref="BaselineStats"/> holds
        /// the four fences as non-nullable doubles in NOT NULL columns, so "no fence" cannot be
        /// stored without a schema change. Being on the READ side it also neutralises the rows an
        /// installed database has ALREADY persisted with iqr 0, at the next read rather than at
        /// the next nightly recompute. And the arithmetic in ComputeStats stays honest: the
        /// percentiles and both fence pairs are still measured and still recorded, because the
        /// ruling is a policy about whether to APPLY a learned fence, not a claim that the
        /// numbers are wrong. <see cref="ApplyTrendDirection"/> is the same shape for the same
        /// reason.</para>
        ///
        /// <para>INVARIANT A (lane alert-correctness, 2026-09-19): A LEARNED BASELINE NEVER RETURNS
        /// A FENCE PAIR WITH NO WARNING BAND. The harm is "crit does not exceed warn": the evaluator
        /// tests the two fences independently, so when they are equal every learned fire is
        /// Critical and Warning can never be the answer. <c>Iqr &lt;= 0</c> is only a PROXY for
        /// that. With spread, the P95 floor (or the P05 cap, for the lower pair) can still swallow
        /// the critical multiplier: <c>[40x0, 35x1, 20x2, 5x500]</c> has iqr 1.25 and warn = crit
        /// = 26.9. So the pair about to be returned must itself have a strict band: crit &gt; warn
        /// for the upper pair, critLower &lt; warnLower for the lower pair. Only that pair is
        /// gated. A window whose OTHER pair is degenerate keeps its fence:
        /// <c>[6x0, 25x99, 44x100, 25x101]</c> keeps its upper fence (102.125 / 104) although its
        /// lower pair is 0 / 0. The comparison is exact on purpose. <c>Math.Max</c> and
        /// <c>Math.Min</c> hand back one of their inputs unchanged, so a collapsed pair is
        /// bit-identical and needs no tolerance. The negated form also refuses a row persisted
        /// before the clamp existed (crit below warn) and a NaN. The multipliers are unchanged.
        /// Census: AlertBaselineFenceBandCensusTests, which sweeps generated windows through
        /// <see cref="ComputeStats"/> and this method for both operators and goes red on any
        /// returned pair without a strict band. This is the only method that hands a learned
        /// fence to the evaluator: AdaptiveBounds.Decide reads its WARNING fence for a firing
        /// decision (L1, INV-B3), and <see cref="GetThresholds"/> hands the pair to the data view.</para>
        /// </summary>
        internal static (double? warn, double? crit) SelectFences(BaselineStats s, string op)
        {
            // Ruling 2026-08-23 #2. No spread, no learned fence, either direction.
            if (s.Iqr <= 0) return (null, null);

            // Invariant A: never a pair with no warning band. Gate ONLY the pair being returned,
            // and in the negated form, so an inverted row persisted before the clamp and a NaN
            // fence are refused too. Exact comparison, no epsilon: see the para above.
            if (op == "less_than")
                return s.ThresholdCritLower < s.ThresholdWarnLower
                    ? (s.ThresholdWarnLower, s.ThresholdCritLower)
                    : (null, null);

            return s.ThresholdCrit > s.ThresholdWarn
                ? (s.ThresholdWarn, s.ThresholdCrit)
                : (null, null);
        }

        /// <summary>
        /// Returns trend signals (warn/crit) for this alert/server based on OLS slope detection.
        /// Both can be false when insufficient samples exist or the slope is within normal bounds.
        /// Data view for tests and display. NOT a firing decision: the evaluator calls EvaluateAdaptive.
        /// EvaluatorAdaptiveCallCensusTests fails if product code calls this.
        /// </summary>
        public (bool trendWarn, bool trendCrit) GetTrendSignal(string alertId, string serverName)
        {
            if (!_settings.GetAlertBaselineEnabled()) return (false, false);

            var alert = _definitions.GetAlert(alertId);
            if (alert == null || !alert.CanBaseline) return (false, false);

            var lookupKey = _settings.GetAlertBaselinePerServer()
                ? Key(alertId, serverName)
                : Key(alertId, "__global__");

            if (_stats.TryGetValue(lookupKey, out var s) && IsTrendCurrent(s, DateTime.UtcNow))
                return ApplyTrendDirection(s, alert.Operator);

            return (false, false);
        }

        /// <summary>THE stats-row choice for a firing decision (INV-B1): enabled, CanBaseline, per-server or
        /// __global__ key. The only product caller is AlertEvaluationService.ApplyObservedValueAsync.</summary>
        internal FiringBasis? EvaluateAdaptive(AlertDefinition alert, string serverName, double value, DateTime nowUtc)
        {
            if (!_settings.GetAlertBaselineEnabled() || !alert.CanBaseline) return null;
            var perServer = _settings.GetAlertBaselinePerServer();
            _stats.TryGetValue(perServer ? Key(alert.Id, serverName) : Key(alert.Id, "__global__"), out var row);
            return AdaptiveBounds.Decide(alert, value, row, AdaptiveFloors.For(alert.Id), nowUtc, acrossAllServers: !perServer);
        }

        /// <summary>
        /// alerts-r1-12: whether a stored trend signal still describes the present. GetThresholds
        /// gates on <c>SampleCount &gt;= MinSeedSamples</c>; GetTrendSignal had no such gate, so a
        /// stale <c>is_trend_critical</c> could survive a data gap and fire Critical on the first new
        /// sample, naming "the last 72 h of samples" when that window held zero. RecomputeAllStatsAsync
        /// only touches pairs that HAVE rows in the retention window — a pair with none is never
        /// revisited, so its stat (and its LastComputed) freeze at the last time it had data. A trend
        /// summarises <see cref="TrendWindowHours"/> of samples, so a stat computed longer ago than
        /// that window no longer overlaps now and must not fire. This is the read-side equivalent of
        /// the retention purge the finding names as missing, and it also neutralises a stale row
        /// reloaded from the database at startup before the first recompute.
        /// </summary>
        internal static bool IsTrendCurrent(BaselineStats s, DateTime nowUtc)
            => s.TrendSampleCount >= TrendMinSamples
               && (nowUtc - s.LastComputed) <= TimeSpan.FromHours(TrendWindowHours);

        /// <summary>INV-B4 (L1): the regression explains the data. The same fit gate the stored
        /// IsTrendWarning / IsTrendCritical carry, read here so AdaptiveBounds.Decide keeps it.</summary>
        internal static bool TrendFitAccepted(BaselineStats s)
            => s.TrendSampleCount >= TrendMinSamples && s.TrendRSquared >= TrendMinRSquared;

        /// <summary>
        /// Suppresses a trend signal whose slope points the way the alert calls GOOD.
        ///
        /// <para>B-trend, 2026-08-22. <see cref="ComputeStats"/> measures trend strength as
        /// <c>Math.Abs(slope) / p50</c>, so a metric falling fast and a metric rising fast produce
        /// the same signal, and <c>AlertEvaluationService</c> then sets Critical from it without
        /// consulting the direction or the value. A page life expectancy climbing steadily -- the
        /// best thing that metric can do -- fired a critical trend alert on a <c>greater_than</c>
        /// definition. The magnitude is still computed and stored honestly; this is the read-side
        /// gate that decides whether the shape is bad NEWS, and it is the one thing the stored
        /// booleans cannot know because they never saw the alert's operator.</para>
        ///
        /// <para>A slope of exactly zero points nowhere and fires nothing.</para>
        /// </summary>
        internal static (bool trendWarn, bool trendCrit) ApplyTrendDirection(BaselineStats s, string op)
        {
            var badDirection = op == "less_than"
                ? s.TrendSlopePerHour < 0     // this alert fears the metric FALLING
                : s.TrendSlopePerHour > 0;    // every other operator fears it RISING

            return badDirection
                ? (s.IsTrendWarning, s.IsTrendCritical)
                : (false, false);
        }

        // ── Seeding cycle ────────────────────────────────────────────────────

        /// <summary>
        /// The alerts whose query the seeder may run: enabled, <c>canBaseline</c>, and NOT routed to a
        /// built-in handler.
        ///
        /// <para><b>Why the third clause (change Q14, 2026-09-18).</b> <see cref="SeedOnePairAsync"/>
        /// executes <c>alert.Query</c> and records whatever the first result set holds as a baseline
        /// sample. A handler-routed alert's query field is inert text nobody else runs (the
        /// connectivity alerts ship <c>SELECT 1 AS value</c>), so seeding one would learn fences over
        /// the constant 1.
        /// <c>sql_response_time</c> shipped <c>canBaseline: true</c> when it became handler-routed in that
        /// lane; no handler-routed alert shipped with <c>canBaseline: true</c> before it, and lane
        /// alert-correctness 2 (2026-09-19, A2) turned it off. INVARIANT: no SHIPPED handler-routed alert
        /// declares a learned baseline, enforced by
        /// AlertRoutedBaselineCensusTests.No_shipped_handler_routed_alert_declares_a_learned_baseline; this
        /// clause stays as the guard for an operator's own routed alert. The routing
        /// test is the evaluator's own <see cref="AlertEvaluationService.IsRoutedToBuiltInHandler"/>,
        /// not a restatement, so the seeder and the evaluator cannot disagree about which text runs.
        /// Guarded by
        /// SpecialAlertPathNeverFiresTests.The_baseline_seeder_never_runs_a_handler_routed_alerts_inert_query,
        /// which drives <see cref="RunSeedCycleAsync"/> itself.</para>
        /// <para><b>S2 COST BOUND (2026-10-13).</b> An alert whose own <c>frequencySeconds</c> exceeds
        /// <see cref="SeedHorizonSeconds"/> is not seedable: the seeder would run it every 15 s, far more often than
        /// its own schedule. It learns from the evaluator's samples instead. This is the ONE place the bound is
        /// enforced; it reads the live catalogue value, so an operator's edited schedule is honoured.
        /// <b>A4 (lane alert-cadence-tiers, 2026-10-15):</b> the cadence tiers moved 23 of the 27 seeded alerts above this
        /// horizon without making their queries any dearer, so for a TIERED alert the bound is keyed on cost, not on
        /// frequency: <see cref="AlertCadence.SeedableByCost"/> never seeds an allow-listed alert shipped slower than
        /// hourly (index_fragmentation), and an alert with no tier keeps this horizon on its own frequency. Guard:
        /// BaselineSeederTerminationTests.Every_shipped_seedable_alert_runs_inside_the_seed_horizon.</para>
        /// </summary>
        internal static List<AlertDefinition> SeedableAlerts(IEnumerable<AlertDefinition> alerts) =>
            alerts
                .Where(a => a.Enabled && a.CanBaseline && !AlertEvaluationService.IsRoutedToBuiltInHandler(a))
                .Where(a => AlertCadence.SeedableByCost(a, SeedHorizonSeconds))
                .ToList();

        /// <summary>
        /// THE ONE SEEDING SET: every (seedable alert, enabled server) pair the seeder visits, in the
        /// order it visits them. <see cref="RunSeedCycleAsync"/> iterates it, and
        /// <see cref="TrackedSampleCounts"/> filters progress and completion to it, so the seeder and
        /// the "seeding complete" answer cannot disagree about which pairs count.
        /// </summary>
        private List<(AlertDefinition Alert, ServerConnection Conn, string Server)> SeedTargets()
        {
            var serverPairs = _connections.GetConnections()
                .Where(c => c.IsEnabled)
                .SelectMany(c => c.GetServerList().Select(s => (Conn: c, Server: s)))
                .ToList();

            return SeedableAlerts(_definitions.GetAllAlerts())
                .SelectMany(a => serverPairs.Select(p => (Alert: a, p.Conn, p.Server)))
                .ToList();
        }

        /// <summary>
        /// The sample counts of the tracked pairs that are also seed targets. Every reader of seeding
        /// progress calls this: <see cref="CheckSeedingComplete"/>, <see cref="SeedingProgress"/>,
        /// <see cref="SeededCount"/> and <see cref="TotalPairCount"/>.
        ///
        /// <para><b>Why (change Q14 fix round, 2026-09-18).</b> These four used to read every key in
        /// <c>_sampleCounts</c>, and <see cref="LoadSampleCountsAsync"/> fills that from every row in
        /// the samples table. A pair the seeder will never visit could therefore hold completion false
        /// so an upgraded install holding 1 to 9 of its old samples for a server never finished seeding.
        /// PROVED live by the Q14 gate on <c>.\NEW2022</c> (3 stale samples: SeedingComplete false after
        /// 12 cycles, against true on the base engine). The same rule covers the older members: a
        /// removed or disabled server, and an alert since disabled or no longer <c>canBaseline</c>.
        /// A pair the seeder visits and cannot fill, such as an unreachable server or a query that returns NULL, is
        /// still tracked; since S1 (2026-10-13) it stops holding completion false once it has used
        /// <see cref="MaxSeedAttempts"/> attempts in this process (<see cref="IsSeedTerminal"/>).
        /// Guarded by
        /// SpecialAlertPathNeverFiresTests.Seeding_completes_when_stale_samples_belong_to_pairs_the_seeder_never_visits.</para>
        /// </summary>
        private List<int> TrackedSampleCounts() => TrackedSampleKeys().Select(SampleCount).ToList();

        /// <summary>The keys behind <see cref="TrackedSampleCounts"/>: tracked pairs that are also seed targets.</summary>
        private List<string> TrackedSampleKeys()
        {
            var targets = new HashSet<string>(
                SeedTargets().Select(t => Key(t.Alert.Id, t.Server)), StringComparer.OrdinalIgnoreCase);
            return _sampleCounts.Keys
                .Where(targets.Contains)
                .ToList();
        }

        private int SampleCount(string key) => _sampleCounts.GetValueOrDefault(key, 0);

        /// <summary>
        /// S1, THE ONE TERMINAL TEST: a pair is done seeding when it holds <see cref="MinSeedSamples"/> stored samples
        /// or has used <see cref="MaxSeedAttempts"/> seed attempts in this process. <see cref="CheckSeedingComplete"/>,
        /// <see cref="SeedingProgress"/>, <see cref="CouldNotSeedCount"/> and the per-pair skip in
        /// <see cref="RunSeedCycleAsync"/> all read it. Guard:
        /// BaselineSeederTerminationTests.Seeding_completes_and_stops_its_timer_after_MaxSeedAttempts_cycles_against_a_dead_endpoint.
        /// </summary>
        private bool IsSeedTerminal(string key)
            => SampleCount(key) >= MinSeedSamples || _seedAttempts.GetValueOrDefault(key, 0) >= MaxSeedAttempts;

        /// <summary>Seed attempts this process has made for one pair (S1). Read by tests.</summary>
        internal int SeedAttempts(string alertId, string serverName) => _seedAttempts.GetValueOrDefault(Key(alertId, serverName), 0);

        /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Nothing to do:
        /// the baselines it computes go to the shared liveQueriesCacheStore (F17), and a seed cycle that stood by simply seeds later.
        /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() { /* nothing to do */ }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed() { /* nothing to do */ }

        /// <summary>S2-1: this engine's own CURRENT base tick (IDeferrableEngine.LiveTickInterval): the 15 s seed tick while
        /// seeding, the hourly compute tick once seeding is complete. S5 HOST HAND-OFF (2026-10-13): a host whose seeding is
        /// terminal keeps stamping at the compute cadence (<see cref="StampLiveTickWhenSeeded"/>), so a deferring desktop
        /// still sees this twin live (HostRole.TwinTick: fresh within 3 x the stamped tick) and does not restart seeding.</summary>
        public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(_seedingComplete ? NormalIntervalSeconds : SeedIntervalSeconds);

        /// <summary>
        /// S5 HOST HAND-OFF: stamps this twin live once seeding is complete, after its gate (the house pattern;
        /// DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate). Called at completion
        /// (<see cref="CompleteSeeding"/>, which a start that is already seeded also reaches) and on every hourly compute tick.
        /// </summary>
        private void StampLiveTickWhenSeeded()
        {
            if (!AlertEngineGate.MayRun(this, IsCommunity, _definitions)) return;
            if (!_seedingComplete || !_settings.GetAlertBaselineEnabled()) return;
            HostRole.StampLiveTick(this);
        }

        /// <summary>The hourly compute tick: S5's live stamp once seeding is complete, then the stats recompute (local store
        /// only, so it runs whatever the gate says, as it always has).</summary>
        private async Task RunComputeTickAsync()
        {
            StampLiveTickWhenSeeded();
            await RecomputeAllStatsAsync();
        }

        private async Task RunSeedCycleAsync()
        {
            // INV-N1: the seeder runs its own alert queries against servers, so it is the engine's twin and
            // is off in a community build until "Watch my servers and pop up alerts" is on. Guards:
            // NotifyPolicyCensusTests (item 6) and CommunityBackgroundQueryCensusTests.
            if (!AlertEngineGate.MayRun(this, IsCommunity, _definitions)) return;
            if (_seedingComplete || !_settings.GetAlertBaselineEnabled()) return;
            HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)

            await _lock.WaitAsync();
            try
            {
                // M2: completion can land between the check above and the lock (RecordSample on the evaluator thread).
                if (_seedingComplete) return;

                var targets = SeedTargets();

                if (targets.Count == 0)
                {
                    CompleteSeeding(announce: false);
                    return;
                }

                // Initialise tracking keys
                foreach (var t in targets)
                    _sampleCounts.TryAdd(Key(t.Alert.Id, t.Server), 0);

                // Only seed pairs that are not yet terminal (S1: filled, or out of attempts)
                var tasks = new List<Task>();
                foreach (var t in targets)
                {
                    if (IsSeedTerminal(Key(t.Alert.Id, t.Server))) continue;

                    tasks.Add(SeedOnePairAsync(t.Alert, t.Conn, t.Server));
                }

                await Task.WhenAll(tasks);
                await RecomputeAllStatsAsync();

                CheckSeedingComplete();   // stops the timer and logs the outcome when every pair is terminal
                OnProgressChanged?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Baseline seed cycle failed");
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// Turns one raw seed reading into a stored baseline sample, or into nothing.
        ///
        /// <para>Internal, and the substitution happens on the way in rather than inside
        /// PersistSampleAsync, so a test can drive the real path from a raw counter reading:
        /// storing the reading instead of the rate here teaches the baseline a quantity the
        /// evaluator will never produce again, and the test that reads the stored sample back
        /// goes red.</para>
        /// </summary>
        internal async Task<bool> RecordSeedObservationAsync(
            AlertDefinition alert, string serverName, double raw, DateTime nowUtc)
        {
            var observed = await ObserveForBaselineAsync(alert, serverName, raw, nowUtc);
            if (observed == null) return false;   // no rate yet: seed nothing rather than seed a total

            await PersistSampleAsync(alert.Id, serverName, observed.Value, nowUtc);
            _sampleCounts.AddOrUpdate(Key(alert.Id, serverName), 1, (_, old) => old + 1);
            return true;
        }

        /// <summary>What one seed attempt produced (S1 counts every one of them; S4 stores a sample only for
        /// <c>Sample</c>). NULL and a cumulative counter's first reading stay separate on purpose (L4).</summary>
        internal enum SeedOutcome
        {
            /// <summary>A value was stored as a baseline sample.</summary>
            Sample,
            /// <summary>The query returned a value but it produced no sample (a cumulative counter's first reading,
            /// a counter reset, or no elapsed time).</summary>
            NoSample,
            /// <summary>The query returned NULL, DBNull or no row. Never stored, never 0 (S4).</summary>
            Null,
            /// <summary>The attempt threw or timed out (including LOCK_TIMEOUT's error 1222).</summary>
            Error,
        }

        /// <summary>
        /// S1 + S4, THE ONE CLASSIFIER for a seed query's scalar: NULL / DBNull / no row stores nothing and never
        /// becomes 0; a value goes through <see cref="RecordSeedObservationAsync"/>. Either way the attempt is counted
        /// (<see cref="CountSeedAttempt"/>). Internal so a test drives the real path without a server. Guard:
        /// BaselineSeederTerminationTests.A_null_result_counts_as_an_attempt_and_stores_no_sample.
        /// </summary>
        internal async Task<SeedOutcome> SeedFromResultAsync(
            AlertDefinition alert, string serverName, object? result, DateTime nowUtc)
        {
            var outcome = result == null || result == DBNull.Value
                ? SeedOutcome.Null
                : await RecordSeedObservationAsync(alert, serverName, Convert.ToDouble(result), nowUtc)
                    ? SeedOutcome.Sample
                    : SeedOutcome.NoSample;
            CountSeedAttempt(alert.Id, serverName, outcome, null);
            return outcome;
        }

        /// <summary>
        /// S1: counts one seed attempt for a pair, and logs ONCE (Information) when the pair becomes terminal without
        /// <see cref="MinSeedSamples"/> samples, so an operator can see an alert this server could not baseline.
        /// </summary>
        private void CountSeedAttempt(string alertId, string serverName, SeedOutcome outcome, string? error)
        {
            var key = Key(alertId, serverName);
            var attempts = _seedAttempts.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (attempts != MaxSeedAttempts) return;
            var samples = SampleCount(key);
            if (samples >= MinSeedSamples) return;
            _logger.LogInformation(
                "Baseline seeding stopped for alert {AlertId} on {Server} after {Attempts} attempts with {Samples} of {Min} samples (last attempt: {Outcome}{Error}). Its learned baseline fills from the alert's own schedule; its fixed thresholds apply meanwhile",
                alertId, LogAnon.S(serverName), attempts, samples, MinSeedSamples, outcome,
                error == null ? "" : " - " + error);
        }

        /// <summary>
        /// The rate a raw reading represents, or null when this cycle cannot produce one (no
        /// previous sample, a counter reset, or no elapsed time). Non-cumulative alerts pass
        /// straight through. The arithmetic and the three not-measured cases are
        /// <see cref="AlertEvaluationService.ObserveValue"/>, so the seeder and the evaluator
        /// cannot drift apart on what a rate is.
        /// </summary>
        private async Task<double?> ObserveForBaselineAsync(
            AlertDefinition alert, string serverName, double raw, DateTime nowUtc)
        {
            if (!alert.IsCumulativeCounter) return raw;

            var previous = await _cache.GetLastRawSampleAsync(alert.Id, serverName);
            var observed = AlertEvaluationService.ObserveValue(
                alert, raw, previous?.Raw, previous?.SampledAtUtc, nowUtc);
            await _cache.SaveLastRawSampleAsync(alert.Id, serverName, raw, nowUtc);

            if (observed.Value == null)
                _logger.LogDebug("Baseline seed for {AlertId}/{Server} produced no sample: {Reason}",
                    alert.Id, serverName, observed.NotMeasuredReason);

            return observed.Value;
        }

        /// <summary>Seeds one (alert, server) pair from one run of the alert's own query. Internal so
        /// AlertQueryBudgetTests can drive it through the policy's seam (InternalsVisibleTo SQLTriage.Tests).</summary>
        internal async Task SeedOnePairAsync(AlertDefinition alert, ServerConnection conn, string serverName)
        {
            try
            {
                var connString = conn.GetConnectionString(serverName, "master");
                using var sqlConn = new SqlConnection(connString);
                await sqlConn.OpenAsync();

                // S3 SAME SESSION AS THE EVALUATOR (2026-10-13): the evaluator runs alert.Query behind
                // SqlSessionSafety.DefaultPrefix (READ UNCOMMITTED, LOCK_TIMEOUT 5000), so the seeder does too: since
                // lane alerts-blind-under-load (2026-10-14) through the SAME executor, which loads that prefix itself.
                // Guard: SessionSafetyCensusTests. Brief R9: the seeder's own base budget (15 s) and NO retry, because it
                // runs on its own 15 s timer; a timeout throws AlertQueryUnderLoadException into the catch below.
                // AlertQueryBudgetCensusTests refuses a direct command or command timeout anywhere in this type.
                var result = (await AlertQueryBudget.ExecuteScalarAsync(
                    sqlConn, alert.Query, AlertQuerySite.BaselineSeed, retry: null, CancellationToken.None)).Scalar;

                // The seeder is a SECOND path into the learned baseline, independent of the
                // evaluator, and it runs the same query. A cumulative counter has to be
                // differenced here too, or the fences this baseline learns are fences over
                // since-startup totals and every later rate sits absurdly below them. It shares
                // the evaluator's stored previous sample deliberately: both read the same counter
                // on the same server, so whichever sampled last is the correct thing to difference
                // against, and the shorter of the two cadences (15 s here, 60-300 s there) only
                // makes the interval tighter. SeedFromResultAsync also counts the attempt (S1),
                // NULL included (S4).
                await SeedFromResultAsync(alert, serverName, result, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Seed failed: alert={A} server={S}", alert.Id, serverName);
                // S1: a throw or a timeout is an attempt too. SeedFromResultAsync counts last, so an exception never
                // reaches here after the attempt was already counted.
                // The type and SQL error number only: a message can carry a login or server name, and this one is logged
                // at Information.
                // The policy's under-load exception carries the driver's own timeout; the recorded detail stays what it
                // was before the policy existed ("SqlException -2").
                var cause = ex is AlertQueryUnderLoadException underLoad ? underLoad.LastTimeout : ex;
                CountSeedAttempt(alert.Id, serverName, SeedOutcome.Error,
                    cause is SqlException se ? "SqlException " + se.Number : cause.GetType().Name);
            }
        }

        // ── Stats computation ────────────────────────────────────────────────

        /// <summary>
        /// Recomputes IQR-based thresholds from the last 30 days of samples.
        /// Also computes OLS trend slope over the last TrendWindowHours.
        /// Runs hourly in normal operation; also called after each seed cycle.
        /// </summary>
        public async Task RecomputeAllStatsAsync()
        {
            if (!_settings.GetAlertBaselineEnabled()) return;
            try
            {
                var cutoff = DateTime.UtcNow.AddDays(-RetentionDays).ToString("o");
                var rows = await LoadAllSamplesAsync(cutoff);
                var trendCutoff = DateTime.UtcNow.AddHours(-TrendWindowHours);

                // Per-server stats
                var perServer = rows
                    .GroupBy(r => Key(r.AlertId, r.ServerName))
                    .ToList();

                foreach (var g in perServer)
                {
                    var sorted = g.Select(r => r.Value).OrderBy(v => v).ToList();
                    var trendRows = g.Where(r => r.SampledAt >= trendCutoff)
                                    .OrderBy(r => r.SampledAt).ToList();
                    var stats = ComputeStats(g.First().AlertId, g.First().ServerName, sorted, trendRows,
                        firstSampleUtc: g.Min(r => r.SampledAt), lastSampleUtc: g.Max(r => r.SampledAt));
                    _stats[g.Key] = stats;
                    await PersistStatsAsync(stats);
                }

                // Global (cross-server) for non-per-server mode
                var byAlert = rows.GroupBy(r => r.AlertId).ToList();

                foreach (var g in byAlert)
                {
                    var sorted = g.Select(r => r.Value).OrderBy(v => v).ToList();
                    var trendRows = g.Where(r => r.SampledAt >= trendCutoff)
                                    .OrderBy(r => r.SampledAt).ToList();
                    var stats = ComputeStats(g.Key, "__global__", sorted, trendRows,
                        firstSampleUtc: g.Min(r => r.SampledAt), lastSampleUtc: g.Max(r => r.SampledAt));
                    _stats[Key(g.Key, "__global__")] = stats;
                    await PersistStatsAsync(stats);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Baseline stats recomputation failed");
            }
        }

        /// <summary>
        /// Computes the IQR fence pair, in BOTH directions, for one alert/server pair.
        ///
        /// <para>⚠ B, 2026-08-22. This used to compute the UPPER fences only. The evaluator then
        /// applied them through the alert definition's own operator, so for every <c>less_than</c>
        /// alert the learned fence sat ABOVE essentially every sample and <c>value &lt; fence</c>
        /// was true almost always. Worse, the critical fence was further from the data than the
        /// warning fence, so under <c>less_than</c> the critical band was a strict SUPERSET of the
        /// warning band and the computed level was Critical every single time. That is what put
        /// "Buffer Cache Hit Ratio on .\NEW2022 (Critical) - value: 100" in the service log at
        /// 2026-08-22 18:17:39, alongside Page Life Expectancy 410 and Disk Space Low 549762 in
        /// the same second: three less_than alerts, none of them a fixed-threshold breach.</para>
        ///
        /// <para>Both pairs are computed and persisted; <see cref="SelectFences"/> picks the pair
        /// that matches the alert's operator, so the fence is always on the side the alert calls
        /// bad. The upper critical fence is additionally clamped at or beyond the upper warning
        /// fence: warn carries a P95 floor and crit did not, so on a skewed distribution
        /// (P95 above P75 + 3 x IQR) crit landed INSIDE warn and inverted the bands for
        /// greater_than alerts too. Not observed live, asserted anyway.</para>
        /// </summary>
        internal static BaselineStats ComputeStats(
            string alertId,
            string serverName,
            List<double> sorted,
            List<(string AlertId, string ServerName, double Value, DateTime SampledAt)> trendRows,
            DateTime? firstSampleUtc = null,
            DateTime? lastSampleUtc = null)
        {
            var n = sorted.Count;
            var p05 = Percentile(sorted, 0.05);
            var p25 = Percentile(sorted, 0.25);
            var p50 = Percentile(sorted, 0.50);
            var p75 = Percentile(sorted, 0.75);
            var p95 = Percentile(sorted, 0.95);
            var iqr = p75 - p25;

            // Upper fences, for a greater_than alert: Warn = P75 + 1.5 x IQR, Crit = P75 + 3.0 x IQR.
            // Floor warn at P95 so thresholds are never lower than the 95th percentile, then clamp
            // crit at warn so the critical band can never be the wider of the two.
            var warn = Math.Max(p75 + WarnMultiplier * iqr, p95);
            var crit = Math.Max(p75 + CritMultiplier * iqr, warn);

            // Lower fences, for a less_than alert: the mirror image. Cap warn at P05 so it is never
            // higher than the 5th percentile, then clamp crit at or below warn.
            var warnLower = Math.Min(p25 - WarnMultiplier * iqr, p05);
            var critLower = Math.Min(p25 - CritMultiplier * iqr, warnLower);

            // OLS linear regression on recent trend window
            var (slope, rSquared) = ComputeTrend(trendRows);
            var trendCount = trendRows.Count;

            // Slope ratio relative to median (0 guard)
            var slopeRatio = p50 > 0 ? Math.Abs(slope) / p50 : 0;
            // alerts-r2-13: gate on the regression fit as well as the slope magnitude and sample
            // count. Without the rSquared floor a noisy series with no real trend still fires, and a
            // trend fire carries no threshold to sanity-check against.
            var hasTrendShape = trendCount >= TrendMinSamples && rSquared >= TrendMinRSquared;
            var trendWarn = hasTrendShape && slopeRatio >= TrendWarnSlopeRatio;
            var trendCrit = hasTrendShape && slopeRatio >= TrendCritSlopeRatio;

            return new BaselineStats
            {
                AlertId = alertId,
                ServerName = serverName,
                SampleCount = n,
                P05 = p05,
                P25 = p25,
                P50 = p50,
                P75 = p75,
                P95 = p95,
                Iqr = iqr,
                ThresholdWarn = warn,
                ThresholdCrit = crit,
                ThresholdWarnLower = warnLower,
                ThresholdCritLower = critLower,
                LastComputed = DateTime.UtcNow,
                TrendSlopePerHour = slope,
                TrendRSquared = rSquared,
                TrendSampleCount = trendCount,
                IsTrendWarning = trendWarn,
                IsTrendCritical = trendCrit,
                // so a service down for six of seven days has a 1-day span and does not learn.
                SpanHours = firstSampleUtc is DateTime f && lastSampleUtc is DateTime l ? Math.Max(0, (l - f).TotalHours) : 0,
            };
        }

        /// <summary>
        /// OLS linear regression: x = hours since first sample, y = metric value.
        /// Returns (slope units/hour, R²). Returns (0, 0) if fewer than 2 points.
        /// </summary>
        private static (double Slope, double RSquared) ComputeTrend(
            List<(string AlertId, string ServerName, double Value, DateTime SampledAt)> rows)
        {
            if (rows.Count < 2) return (0, 0);

            var origin = rows[0].SampledAt;
            double sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0;
            var n = rows.Count;

            foreach (var r in rows)
            {
                var x = (r.SampledAt - origin).TotalHours;
                var y = r.Value;
                sumX += x;
                sumY += y;
                sumXY += x * y;
                sumX2 += x * x;
            }

            var denom = n * sumX2 - sumX * sumX;
            if (Math.Abs(denom) < 1e-12) return (0, 0);

            var slope = (n * sumXY - sumX * sumY) / denom;
            var intercept = (sumY - slope * sumX) / n;

            // R² = 1 - SS_res / SS_tot
            var yMean = sumY / n;
            double ssTot = 0, ssRes = 0;
            foreach (var r in rows)
            {
                var x = (r.SampledAt - origin).TotalHours;
                var yHat = slope * x + intercept;
                ssTot += (r.Value - yMean) * (r.Value - yMean);
                ssRes += (r.Value - yHat) * (r.Value - yHat);
            }

            var rSquared = ssTot < 1e-12 ? 0 : Math.Max(0, 1.0 - ssRes / ssTot);
            return (slope, rSquared);
        }

        private static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0;
            if (sorted.Count == 1) return sorted[0];
            var idx = p * (sorted.Count - 1);
            var lo = (int)Math.Floor(idx);
            var hi = (int)Math.Ceiling(idx);
            var frac = idx - lo;
            return sorted[lo] + frac * (sorted[hi] - sorted[lo]);
        }

        // ── SQLite persistence ───────────────────────────────────────────────

        private async Task PersistSampleAsync(string alertId, string serverName, double value, DateTime sampledAt)
        {
            try
            {
                using var conn = _cache.CreateExternalConnection();
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR REPLACE INTO alert_baseline_samples
                        (alert_id, server_name, sampled_at, value, hour_of_day, day_of_week, fetched_at)
                    VALUES
                        (@aid, @srv, @sat, @val, @hod, @dow, @fat)";
                cmd.Parameters.AddWithValue("@aid", alertId);
                cmd.Parameters.AddWithValue("@srv", serverName);
                cmd.Parameters.AddWithValue("@sat", sampledAt.ToString("o"));
                cmd.Parameters.AddWithValue("@val", value);
                cmd.Parameters.AddWithValue("@hod", sampledAt.Hour);
                cmd.Parameters.AddWithValue("@dow", (int)sampledAt.DayOfWeek);
                cmd.Parameters.AddWithValue("@fat", sampledAt.ToString("o"));
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist baseline sample {AlertId}/{Server}", alertId, serverName);
            }
        }

        private async Task PersistStatsAsync(BaselineStats s)
        {
            try
            {
                using var conn = _cache.CreateExternalConnection();
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR REPLACE INTO alert_baseline_stats
                        (alert_id, server_name, sample_count, p25, p50, p75, p95,
                         iqr, threshold_warn, threshold_crit, last_computed, baseline_locked,
                         trend_slope, trend_r_squared, trend_sample_count,
                         is_trend_warning, is_trend_critical,
                         p05, threshold_warn_lower, threshold_crit_lower)
                    VALUES
                        (@aid, @srv, @sc, @p25, @p50, @p75, @p95,
                         @iqr, @tw, @tc, @lc,
                         COALESCE((SELECT baseline_locked FROM alert_baseline_stats
                                   WHERE alert_id=@aid AND server_name=@srv), 0),
                         @tslope, @trsq, @tsc, @tiw, @tic,
                         @p05, @twl, @tcl)";
                cmd.Parameters.AddWithValue("@aid", s.AlertId);
                cmd.Parameters.AddWithValue("@srv", s.ServerName);
                cmd.Parameters.AddWithValue("@sc", s.SampleCount);
                cmd.Parameters.AddWithValue("@p05", s.P05);
                cmd.Parameters.AddWithValue("@twl", s.ThresholdWarnLower);
                cmd.Parameters.AddWithValue("@tcl", s.ThresholdCritLower);
                cmd.Parameters.AddWithValue("@p25", s.P25);
                cmd.Parameters.AddWithValue("@p50", s.P50);
                cmd.Parameters.AddWithValue("@p75", s.P75);
                cmd.Parameters.AddWithValue("@p95", s.P95);
                cmd.Parameters.AddWithValue("@iqr", s.Iqr);
                cmd.Parameters.AddWithValue("@tw", s.ThresholdWarn);
                cmd.Parameters.AddWithValue("@tc", s.ThresholdCrit);
                cmd.Parameters.AddWithValue("@lc", s.LastComputed.ToString("o"));
                cmd.Parameters.AddWithValue("@tslope", s.TrendSlopePerHour);
                cmd.Parameters.AddWithValue("@trsq", s.TrendRSquared);
                cmd.Parameters.AddWithValue("@tsc", s.TrendSampleCount);
                cmd.Parameters.AddWithValue("@tiw", s.IsTrendWarning ? 1 : 0);
                cmd.Parameters.AddWithValue("@tic", s.IsTrendCritical ? 1 : 0);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist baseline stats {AlertId}/{Server}", s.AlertId, s.ServerName);
            }
        }

        private async Task<List<(string AlertId, string ServerName, double Value, DateTime SampledAt)>> LoadAllSamplesAsync(string cutoff)
        {
            var result = new List<(string, string, double, DateTime)>();
            try
            {
                using var conn = _cache.CreateExternalConnection();
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT alert_id, server_name, value, sampled_at
                    FROM alert_baseline_samples
                    WHERE sampled_at >= @cutoff
                    ORDER BY alert_id, server_name, sampled_at";
                cmd.Parameters.AddWithValue("@cutoff", cutoff);
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var sampledAt = DateTime.Parse(reader.GetString(3), null,
                        System.Globalization.DateTimeStyles.RoundtripKind);
                    result.Add((reader.GetString(0), reader.GetString(1), reader.GetDouble(2), sampledAt));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load baseline samples");
            }
            return result;
        }

        private async Task LoadSampleCountsAsync()
        {
            try
            {
                using var conn = _cache.CreateExternalConnection();
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT alert_id, server_name, COUNT(*) AS cnt
                    FROM alert_baseline_samples
                    GROUP BY alert_id, server_name";
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var key = Key(reader.GetString(0), reader.GetString(1));
                    _sampleCounts[key] = reader.GetInt32(2);
                }

                // Also load persisted stats into memory
                using var cmd2 = conn.CreateCommand();
                cmd2.CommandText = @"
                    SELECT alert_id, server_name, sample_count, p25, p50, p75, p95,
                           iqr, threshold_warn, threshold_crit, last_computed,
                           trend_slope, trend_r_squared, trend_sample_count,
                           is_trend_warning, is_trend_critical,
                           p05, threshold_warn_lower, threshold_crit_lower
                    FROM alert_baseline_stats";
                using var r2 = await cmd2.ExecuteReaderAsync();
                while (await r2.ReadAsync())
                {
                    var s = new BaselineStats
                    {
                        AlertId = r2.GetString(0),
                        ServerName = r2.GetString(1),
                        SampleCount = r2.GetInt32(2),
                        P25 = r2.GetDouble(3),
                        P50 = r2.GetDouble(4),
                        P75 = r2.GetDouble(5),
                        P95 = r2.GetDouble(6),
                        Iqr = r2.GetDouble(7),
                        ThresholdWarn = r2.GetDouble(8),
                        ThresholdCrit = r2.GetDouble(9),
                        LastComputed = DateTime.Parse(r2.GetString(10)),
                        TrendSlopePerHour = r2.IsDBNull(11) ? 0 : r2.GetDouble(11),
                        TrendRSquared = r2.IsDBNull(12) ? 0 : r2.GetDouble(12),
                        TrendSampleCount = r2.IsDBNull(13) ? 0 : r2.GetInt32(13),
                        IsTrendWarning = !r2.IsDBNull(14) && r2.GetInt32(14) == 1,
                        IsTrendCritical = !r2.IsDBNull(15) && r2.GetInt32(15) == 1,
                        // B (2026-08-22). A row written before the lower-fence migration carries
                        // the column default 0, and a lower fence of 0 fires nothing until the
                        // next hourly recompute replaces it with a measured one.
                        P05 = r2.IsDBNull(16) ? 0 : r2.GetDouble(16),
                        ThresholdWarnLower = r2.IsDBNull(17) ? 0 : r2.GetDouble(17),
                        ThresholdCritLower = r2.IsDBNull(18) ? 0 : r2.GetDouble(18),
                    };
                    _stats[Key(s.AlertId, s.ServerName)] = s;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load baseline counts from DB");
            }
        }

        /// <summary>
        /// Reset baseline for a specific alert/server pair (or all servers if serverName is null).
        /// Wipes samples and stats so re-seeding begins fresh.
        /// </summary>
        public async Task ResetBaselineAsync(string alertId, string? serverName = null)
        {
            try
            {
                using var conn = _cache.CreateExternalConnection();
                await conn.OpenAsync();

                using var cmd1 = conn.CreateCommand();
                cmd1.CommandText = serverName == null
                    ? "DELETE FROM alert_baseline_samples WHERE alert_id = @aid"
                    : "DELETE FROM alert_baseline_samples WHERE alert_id = @aid AND server_name = @srv";
                cmd1.Parameters.AddWithValue("@aid", alertId);
                if (serverName != null) cmd1.Parameters.AddWithValue("@srv", serverName);
                await cmd1.ExecuteNonQueryAsync();

                using var cmd2 = conn.CreateCommand();
                cmd2.CommandText = serverName == null
                    ? "DELETE FROM alert_baseline_stats WHERE alert_id = @aid"
                    : "DELETE FROM alert_baseline_stats WHERE alert_id = @aid AND server_name = @srv";
                cmd2.Parameters.AddWithValue("@aid", alertId);
                if (serverName != null) cmd2.Parameters.AddWithValue("@srv", serverName);
                await cmd2.ExecuteNonQueryAsync();

                // Clear in-memory
                var prefix = serverName == null ? $"{alertId}:" : Key(alertId, serverName);
                foreach (var k in _sampleCounts.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    _sampleCounts.TryRemove(k, out _);
                // S1: a reset pair seeds afresh, so its attempts reset with its samples.
                foreach (var k in _seedAttempts.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    _seedAttempts.TryRemove(k, out _);
                foreach (var k in _stats.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    _stats.TryRemove(k, out _);

                _seedingComplete = false;
                if (!_seedTimer.Enabled) _seedTimer.Start();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ResetBaseline failed for {AlertId}", alertId);
            }
        }

        /// <summary>Returns all computed stats (for UI display).</summary>
        public IReadOnlyDictionary<string, BaselineStats> GetAllStats() => _stats;

        // ── Helpers ──────────────────────────────────────────────────────────

        private static string Key(string alertId, string serverName)
            => $"{alertId}:{serverName}".ToLowerInvariant();

        /// <summary>Reads S1's terminal test (<see cref="IsSeedTerminal"/>) over every tracked pair; when all are terminal,
        /// completes seeding through <see cref="CompleteSeeding"/>, which also stops the timer.</summary>
        private void CheckSeedingComplete(bool announce = true)
        {
            var keys = TrackedSampleKeys();
            if (keys.Count == 0) return;
            if (keys.All(IsSeedTerminal)) CompleteSeeding(announce);
            else _seedingComplete = false;
        }

        /// <summary>
        /// M2 (2026-10-13), THE ONE PLACE seeding completes: it sets completion AND stops the seed timer, so no path can
        /// leave the timer ticking after completion (RecordSample used to). Re-entry is harmless. Then S5's live stamp at
        /// the new cadence, and the completion line, which reports seeded and could-not-seed pairs separately (H3).
        /// Guard: BaselineSeederTerminationTests.Completion_through_RecordSample_stops_the_seed_timer.
        /// </summary>
        private void CompleteSeeding(bool announce)
        {
            var wasComplete = _seedingComplete;
            _seedingComplete = true;
            _seedTimer.Stop();
            StampLiveTickWhenSeeded();
            if (announce && !wasComplete)
                _logger.LogInformation(
                    "Alert baseline seeding complete: {Seeded} of {Total} pairs seeded; {CouldNot} could not be seeded within {Max} attempts and learn from their own schedule",
                    SeededCount, TotalPairCount, CouldNotSeedCount, MaxSeedAttempts);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _seedTimer.Dispose();
            _computeTimer.Dispose();
        }
    }

    /// <summary>Computed IQR-based baseline statistics for one alert/server pair.</summary>
    public class BaselineStats
    {
        public string AlertId { get; init; } = "";
        public string ServerName { get; init; } = "";
        public int SampleCount { get; init; }
        public double P05 { get; init; }
        public double P25 { get; init; }
        public double P50 { get; init; }
        public double P75 { get; init; }
        public double P95 { get; init; }
        public double Iqr { get; init; }
        /// <summary>UPPER warning fence, for a greater_than alert. See <see cref="AlertBaselineService.SelectFences"/>.</summary>
        public double ThresholdWarn { get; init; }
        /// <summary>UPPER critical fence, clamped at or beyond <see cref="ThresholdWarn"/>.</summary>
        public double ThresholdCrit { get; init; }
        /// <summary>LOWER warning fence, for a less_than alert (B, 2026-08-22).</summary>
        public double ThresholdWarnLower { get; init; }
        /// <summary>LOWER critical fence, clamped at or below <see cref="ThresholdWarnLower"/>.</summary>
        public double ThresholdCritLower { get; init; }
        public DateTime LastComputed { get; init; }
        public bool BaselineLocked { get; init; }
        // Trend detection (OLS linear regression over rolling TrendWindowHours)
        public double TrendSlopePerHour { get; init; }   // units/hour
        public double TrendRSquared { get; init; }   // 0–1 fit quality
        public int TrendSampleCount { get; init; }   // samples used for slope
        public bool IsTrendWarning { get; init; }
        public bool IsTrendCritical { get; init; }
        /// <summary>Hours from the window's first sample to its last sample. 0 for a constructed or loaded row,
        /// which fails the 7-day gate (INV-B5). Not persisted: stats are recomputed at startup straight after load.</summary>
        public double SpanHours { get; init; }
    }
}
