/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// How a keyed collection inside <see cref="AlertEvaluationService"/> is SCOPED - what tuple
    /// its keys identify. Declared ON THE FIELD so the invariant sits where the next person to add
    /// a collection is already typing, not in a document they will never open.
    /// </summary>
    internal enum AlertKeyScopeKind
    {
        /// <summary>Keyed by alert id alone. Correct ONLY for state that genuinely has no server
        /// dimension - the due-check clock, a once-per-process log flag. NEVER correct for anything
        /// that guards, times or judges a per-(alert, server) state.</summary>
        PerAlert,

        /// <summary>Keyed by <see cref="AlertEvaluationService.StateKey"/>, i.e. by
        /// (alert, server). The scope of <c>_activeStates</c>, and therefore the required scope of
        /// everything that guards it.</summary>
        PerAlertServer,
    }

    /// <summary>
    /// Declares one collection's key scope. EVERY <c>ConcurrentDictionary&lt;string, ...&gt;</c>
    /// field on <see cref="AlertEvaluationService"/> must carry this attribute:
    /// <c>AlertStampKeyCensusTests</c> enumerates those fields by REFLECTION and fails naming any
    /// that arrives unclassified, so a sixth collection cannot be added silently.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    internal sealed class AlertKeyScopeAttribute : Attribute
    {
        public AlertKeyScopeAttribute(AlertKeyScopeKind kind) => Kind = kind;
        public AlertKeyScopeKind Kind { get; }
    }

    /// <summary>
    /// Declares that a method deliberately touches BOTH a per-(alert, server) collection and a
    /// per-alert one, and why. The census treats an UNDECLARED mix as a finding, because that
    /// combination is the exact shape of the defect this lane fixed: a method holding a per-server
    /// state in one hand and a per-alert clock in the other, and judging the first by the second.
    /// Declaring a mix does not make it safe - it makes it REVIEWED.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class AlertKeyScopeMixAttribute : Attribute
    {
        public AlertKeyScopeMixAttribute(string reason) => Reason = reason;
        public string Reason { get; }
    }

    /// <summary>
    /// Timer-based engine that periodically evaluates alert definitions against all configured servers.
    /// Runs each alert's T-SQL query, compares the result to thresholds, manages the state machine
    /// (Active → Acknowledged → Resolved), and dispatches notifications via AlertingService.
    /// </summary>
    // BM:AlertEvaluationService.Class — timer-based alert engine
    // Measured 2026-11-17 on the default instance `.` (meta evidence/service-heavy-collectors-cadence-and-history-size-2026-11-17):
    // job_duration_unusual 235 ms CPU and 47,535 reads a run.
    [CollectorCadence("Alert engine base tick", CostClass.Heavy, "AlertEvaluation:BaseTickSeconds", DefaultBaseTickSeconds, CadenceUnit.Seconds,
        ConfiguredReader = nameof(ConfiguredBaseTick),
        Note = "Each alert runs at its own frequencySeconds (alerts[] below); the tick only finds the ones that are due. Measured on a test server: job_duration_unusual 235 ms CPU and 47,535 reads a run.")]
    public class AlertEvaluationService : IDisposable, IDeferrableEngine
    {
        /// <summary>AlertEvaluation:BaseTickSeconds' default; 0 or less, or not a number, reads as this.</summary>
        internal const int DefaultBaseTickSeconds = 30;

        private readonly ILogger<AlertEvaluationService> _logger;
        private readonly AlertDefinitionService _definitions;
        private readonly AlertHistoryService _history;
        private readonly AlertingService _alerting;
        private readonly ServerConnectionManager _connections;
        private readonly ToastBroadcast _toast;   // INV-T2: engine toasts go to every admitted circuit (ToastRoutingCensusTests)
        private readonly NotificationChannelService _channels;
        private readonly liveQueriesCacheStore _cache;
        private readonly AlertBaselineService? _baseline;
        private readonly ConnectionHealthService? _health;
        private readonly IQueryOrchestrator _orchestrator;
        private readonly SqlConnectionPoolService? _pool;
        private readonly ServerCircuitBreakerService? _breaker;

        // Part G (lane service-heavy-collectors-cadence-and-history-size, brief 4.3): the ONE shared own-impact governor. This
        // class is declared CostClass.Heavy, so it consults the governor for each (alert, server) pair it is about to read
        // (DecideOwnImpactSkip). Guard: OwnImpactGovernorCensusTests. Null (a test, or a host without one) never skips.
        private readonly OwnImpactGovernor? _ownImpact;

        // eval-failure-visible (ruling 2026-09-06): an evaluation failure is a durable, audited fact,
        // not a fire-and-forget in-memory flag. This optional audit sink records ONE entry when a
        // failure episode opens and ONE when it recovers (never per tick); null on a build/host that
        // registers no AuditLogService. See RecordEvaluationFailure / ClearEvaluationFailure.
        private readonly AuditLogService? _audit;

        // =======================================================================================
        // THE KEYING INVARIANT (alert-stamp-key-per-server, 2026-09-15)
        //
        // EVERY READ AND EVERY WRITE OF A FRESHNESS STAMP MUST BE KEYED BY THE SAME TUPLE AS THE
        // STATE IT GUARDS. _activeStates is per (alert, server), so anything that guards, times or
        // judges one of its entries is per (alert, server) too.
        //
        // This is not a style note - it shipped broken. One dictionary, _lastEvaluation, was keyed
        // by alert id ALONE, and ResolveCleared read it to decide whether a PER-SERVER state had
        // recently been measured. A clean run of the same alert on one server therefore refreshed
        // the freshness used to judge every OTHER server, and silently reaped alerts still breaching
        // on a server nothing had looked at. Of at least 16 silent reaps seen live, 14 were on the
        // single server whose circuit breaker had opened.
        //
        // Every ConcurrentDictionary<string, ...> field below MUST carry [AlertKeyScope].
        // AlertStampKeyCensusTests enumerates these fields BY REFLECTION - never from a hand-typed
        // list, because a hand-typed list is what failed here twice - and goes red on any field that
        // arrives unclassified, and on any method that holds a per-server state and a per-alert
        // clock at once without declaring the mix.
        //
        // AND EVERY PerAlertServer COLLECTION MUST BE PRUNED WHEN ITS KEY LEAVES THE ENABLED SET
        // (fix round 2, owner's ruling 2026-09-17). PruneUnmonitoredAlertKeys removes each key that is
        // no longer StateKey(enabled alert, enabled server). It names the collections one by one, so a
        // NEW PerAlertServer collection is not pruned until someone adds it there. That is guarded by
        // behaviour, not by this comment:
        // AlertStampKeyPerServerTests.I2_aServerRemovedFromMonitoringLeavesNoKeyInAnyPerServerCollection
        // enumerates the collections through AlertStampKeyCensusTests.KeyedCollections(), requires its
        // drive to have populated every one of them, and goes red on any that still holds a key for
        // the removed server.
        // =======================================================================================

        // In-memory state: key = StateKey(alertId, serverName).
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, AlertState> _activeStates = new(StringComparer.OrdinalIgnoreCase);

        // THE SCHEDULER CLOCK - per ALERT, and deliberately so: "when was this alert last
        // DUE-CHECKED". The due decision is taken once per alert, in catalogue order, BEFORE the
        // alert fans out across its servers; serverName is not in scope there and must not be, or a
        // 60 s alert would become due once PER SERVER per cycle.
        //
        // Renamed from _lastEvaluation on 2026-09-15. The old name read as "when was this alert
        // last evaluated", which is precisely what invited a reader to use it as a per-server
        // measurement guard. It is not one and never was. It answers only "is it time to ask
        // again?". "Did we actually get an answer from THIS server" is _lastServerEvaluation's
        // question, below, and the two must never be merged again.
        [AlertKeyScope(AlertKeyScopeKind.PerAlert)]
        private readonly ConcurrentDictionary<string, DateTime> _lastDueCheck = new(StringComparer.OrdinalIgnoreCase);

        // THE MEASUREMENT CLOCK - per (alert, server): "when did this alert last get an ANSWER from
        // this server". Written ONLY by RecordServerEvaluation, and only on a route on which the
        // server answered: a standard query that COMPLETED without throwing, whether it produced a
        // value or a NULL (owner's ruling 2026-09-17, "a completed query counts"), or a special
        // handler that produced a value. Never from a query that threw, timed out or was cancelled,
        // a refused socket on the standard path, an open breaker, the RequiresOnPrem skip, or an
        // attempt that never ran. This is the only stamp ResolveCleared is entitled to read, because
        // it is the only one keyed like the state ResolveCleared removes.
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, DateTime> _lastServerEvaluation = new(StringComparer.OrdinalIgnoreCase);

        // Part G, brief 4.3 with C1-05/C1-06: when the own-impact slow-down last SKIPPED this (alert, server) pair on a due
        // cycle, keyed StateKey(alert, server). Written ONLY by DecideOwnImpactSkip; read beside _lastServerEvaluation (the
        // pair's last ANSWER, the only evaluation clock: none is added) so each answer taken in a slowed hour costs exactly one
        // skipped due cycle. Removed by PruneUnmonitoredAlertKeys when the key leaves the enabled set (populated by
        // AlertStampKeyPerServerTests.SeedEveryPerServerCollectionAsync).
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, DateTime> _ownImpactSkippedUtc = new(StringComparer.OrdinalIgnoreCase);

        // Alert ids whose log-scan frequency clamp has already been warned about in this process.
        // Its own collection since 2026-09-15: this sentinel used to live INSIDE _lastEvaluation
        // under a "__logwarn__{id}" key, sharing one dictionary and one KEYSPACE with the freshness
        // stamps. Two key grammars in one dictionary is how the defect above was born, and it makes
        // any re-key of the stamps either orphan the sentinel - so the once-per-run warning fires
        // every cycle forever - or leave the two grammars side by side. A flag is not a clock: it
        // gets its own collection and its own value type, so the two cannot be confused again.
        [AlertKeyScope(AlertKeyScopeKind.PerAlert)]
        private readonly ConcurrentDictionary<string, byte> _frequencyClampWarned = new(StringComparer.OrdinalIgnoreCase);

        // Tracks last notification time per alert+server for cooldown
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, DateTime> _lastNotified = new(StringComparer.OrdinalIgnoreCase);

        // Tracks timestamps of each hit within the escalation window, keyed by "alertId:serverName"
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, Queue<DateTime>> _hitTimes = new(StringComparer.OrdinalIgnoreCase);

        // special-alerts-escalation-parity (2026-09-11): the escalations this process has already
        // sent, keyed by "alertId:serverName", with the instant each was sent. This OUTLIVES the
        // AlertState, and that is the entire point - see ApplyEscalationForFiringCycle. An entry is
        // removed by EndEscalationEpisode when the alert was MEASURED and found not to be breaching,
        // and - since fix round 2 of alert-stamp-key-per-server, 2026-09-17 - by
        // PruneUnmonitoredAlertKeys when its alert or server has left the enabled set, because
        // nothing will ever measure that key again. It is deliberately NOT removed by ResolveCleared,
        // which reaps an alert that stopped being measured while still breaching. Bounded by alerts x
        // servers, and only ever written when an alert actually escalates.
        //
        // KNOWN, BOUNDED LEAK (recorded by the fix round, 2026-09-11, NARROWED 2026-09-17). One
        // entry survives for the process lifetime when an alert escalates, is then reaped by
        // ResolveCleared for want of measurement, and is NEVER MEASURED AGAIN while its alert and
        // server both stay enabled - a handler that stops returning a value forever. No measured-clear
        // cycle ever runs, so nothing calls EndEscalationEpisode. The two other routes this note used
        // to name - the definition deleted, the server decommissioned - are no longer leaks: both take
        // the key out of the enabled set, and the prune removes it. The ceiling is one DateTime per
        // (alert x server) that has escalated at least once - the same ceiling _activeStates and
        // _lastNotified already carry - so it is a bounded retention, not an unbounded growth. It is
        // left alone on purpose: the only safe pruner for a key that is still monitored is one driven
        // by a MEASUREMENT, and by definition this route has none. A time-based sweep would be exactly
        // the bug this fix round removed, wearing a clock.
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, DateTime> _escalatedEpisodes = new(StringComparer.OrdinalIgnoreCase);

        // AlertDefinition.HoldSeconds, keyed StateKey(alert, server). Written by ObserveBreachForHold on
        // every breaching measurement of every alert, a hold of 0 included, so the run is always current;
        // only an alert with a hold consults it. Removed by EndBreachRun when a measurement does NOT
        // breach, marked broken (never removed) by BreakBreachRun when an attempt produces no value, and
        // removed by PruneUnmonitoredAlertKeys when the key leaves the enabled set.
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, BreachRun> _breachRuns = new(StringComparer.OrdinalIgnoreCase);

        // #68 LEG 2: an alert whose query THREW on its last attempt, keyed by "alertId:serverName".
        // Cleared the instant that same query succeeds again. Drives AlertsNoc's Unknown/degraded
        // card state so a server whose alert evaluation is silently erroring every cycle reads as
        // "we don't know", never as a clean, healthy Ok.
        [AlertKeyScope(AlertKeyScopeKind.PerAlertServer)]
        private readonly ConcurrentDictionary<string, AlertEvalFailure> _evalFailures = new(StringComparer.OrdinalIgnoreCase);

        // eval-failure-visible: _evalFailures is durable now. The dictionary above is the live copy;
        // this JSON file (default Config/eval-failures.json beside the exe) is its on-disk mirror, so
        // the "N alerts cannot be evaluated" panel and the "failing since" timestamp survive a
        // restart instead of resetting to a false all-clear on every process start. The path is
        // injectable so a test can point it at a throwaway directory; every read/write holds _storeLock.
        private readonly string _evalFailureStorePath;
        private readonly object _storeLock = new();

        // eval-failures-store-replace-fails (2026-09-10). Three pieces of persist state, all read and
        // written under _storeLock.
        //
        // _storeDirty  — a CHANGE THAT IS NOT YET ON DISK. Set by the deferred path (a repeat failure
        //                on an episode the store already carries) AND by a write that SURRENDERED, so
        //                the next flush retries it instead of dropping it; cleared only by a physical
        //                write that actually landed.
        // _persistEpisodeOpen — whether the store is currently UNWRITABLE, so the log can obey the same
        //                cardinality the failure log already obeys: one Warning naming the cause when the
        //                episode opens, Debug for every repeat, one Information line when it recovers.
        //                Without it a store that cannot be written logs a stack trace on every attempt —
        //                119 of them on 2026-09-09 — which is the same unreadability defect as a silent
        //                failure, in the opposite direction.
        // _storeWriteCount — successful PHYSICAL writes. Internal so a test can MEASURE the coalescing
        //                claim ("seven failing pairs in one cycle write the store once, not seven times")
        //                instead of asserting it by reading the code.
        private bool _storeDirty;
        private bool _persistEpisodeOpen;
        private long _storeWriteCount;

        /// <summary>Successful physical writes of the evaluation-failure store since construction.
        /// Internal for EvalFailureStorePersistTests; nothing in the product reads it.</summary>
        internal long StoreWriteCount { get { lock (_storeLock) return _storeWriteCount; } }

        /// <summary>Test seam: invoked with the 1-based attempt number immediately BEFORE each
        /// write+replace attempt, inside <c>_storeLock</c>. It exists so a test can make attempt 1 fail
        /// against a REAL held file handle and attempt 2 succeed, deterministically — a retry pin that
        /// slept and hoped would be exactly the flaky test this codebase keeps paying for. Null in
        /// production; the product never sets it.</summary>
        internal Action<int>? StoreWriteAttemptHookForTests;

        /// <summary>
        /// How many times a single persist tries the write+replace before it surrenders, and how long it
        /// waits between tries.
        ///
        /// <para><b>Why a retry at all (2026-09-10).</b> The live service logged 119 Win32 1175
        /// (ERROR_UNABLE_TO_REMOVE_REPLACED) failures on 2026-09-09, in ADJACENT PAIRS 17–107 ms apart
        /// with ~300 s between clusters: a short-lived contention on the destination, not a broken path.
        /// MEASURED on this box: no static holder of any share mode produces 1175 (a plain reader
        /// produces ERROR_SHARING_VIOLATION 32, a full-sharing scanner produces nothing at all), while
        /// CONCURRENT destination-mutating operations do. Either way the contention clears in
        /// milliseconds, so the budget below — 20 + 60 + 180 ms across four attempts — covers the whole
        /// observed cluster width with room to spare while staying far inside one 30 s tick.</para>
        /// </summary>
        internal const int StoreWriteAttempts = 4;
        private static readonly int[] StoreWriteBackoffMs = { 20, 60, 180 };

        private bool _isRunning;
        private bool _dryRun;
        private readonly int _baseTickSeconds;

        /// <summary>
        /// How many alerts may be in flight at once inside one evaluation cycle. Each still fans out
        /// across every enabled server, so the real ceiling on concurrent queries is this times the
        /// server count, and QueryOrchestrator's global limit (45) sits underneath it.
        ///
        /// <para><b>Why this exists (2026-08-28).</b> The cycle was serial ACROSS alerts:
        /// <c>foreach (var alert in alerts) { ...; await Task.WhenAll(tasks); }</c>, parallel only
        /// across the servers of ONE alert. Three re-based alerts - io_stall_time, disk_latency_read,
        /// disk_latency_write - each embed <c>WAITFOR DELAY '00:00:05'</c> to sample
        /// sys.dm_io_virtual_file_stats twice, and each ships frequencySeconds 60. MEASURED on
        /// .\NEW2022: 5181 ms, 5194 ms and 5218 ms individually, 15,593 ms run back to back. Against
        /// the default 30-second tick that is HALF the budget spent waiting before any other alert
        /// runs, and if the remainder takes another 15 s the loop logs "Evaluation tick overran
        /// interval; next tick dropped" and every 30-second alert - deadlock, cluster_failover -
        /// misses its cadence. Four is chosen so the three windowed alerts overlap with room to
        /// spare, and so the added concurrency stays well inside the orchestrator's own limit.</para>
        /// </summary>
        internal const int DefaultMaxConcurrentAlerts = 4;

        private readonly int _maxConcurrentAlerts;
        private readonly SemaphoreSlim _evaluationLock = new(1, 1);

        // lane alert-restart-refire (INV-RR1, 2026-10-07): RehydrateOpenEpisodes has run for THIS engine instance.
        // Per instance, not per process start, so a community engine switched off then on reloads once, on the
        // first cycle the switch allows. Read and written only under _evaluationLock.
        private bool _rehydrated;

        /// <summary>How many times <see cref="RehydrateOpenEpisodes"/> has read the history store. Internal for
        /// AlertRestartRefireTests (T12: zero reads while the community switch is off); nothing in the product reads it.</summary>
        internal int RehydrationPasses { get; private set; }
        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;

        public event Action? OnAlertsChanged;

        /// <summary>
        /// When true, alerts fire and appear in-memory but no notifications are dispatched and nothing is persisted.
        /// Useful for testing alert rules without spamming notifications.
        /// </summary>
        public bool DryRun
        {
            get => _dryRun;
            set
            {
                _dryRun = value;
                _logger.LogInformation("Alert dry-run mode: {Mode}", value ? "ON" : "OFF");
            }
        }

        /// <summary>
        /// All currently active/acknowledged alert states (for UI binding).
        /// </summary>
        /// <remarks>Lane desktop-defers-to-service (INV-DS5): while this window stands by for the service, this is the
        /// service's open episodes from the shared alert history (refreshed every tick), never this engine's empty memory.</remarks>
        public IReadOnlyCollection<AlertState> ActiveAlerts => _deferredToHost
            ? (IReadOnlyCollection<AlertState>?)_deferredSnapshot ?? Array.Empty<AlertState>()
            : _activeStates.Values.Where(s => s.Status != AlertStatus.Resolved).OrderByDescending(s => s.LastTriggered).ToList();

        public int ActiveCount => _deferredToHost
            ? (_deferredSnapshot?.Count(s => s.Status == AlertStatus.Active) ?? 0)
            : _activeStates.Values.Count(s => s.Status == AlertStatus.Active);

        /// <summary>True if the given server has at least one alert whose query threw on its most
        /// recent evaluation attempt and hasn't since succeeded — i.e. we genuinely don't know that
        /// server's alert state. #68 LEG 2.</summary>
        public bool HasEvaluationFailure(string serverName) =>
            _evalFailures.Values.Any(f => f.ServerName.Equals(serverName, StringComparison.OrdinalIgnoreCase));

        /// <summary>Snapshot of every alert currently failing to evaluate. Drives the AlertsNoc Unknown
        /// tile and the eval-failure-visible "N alerts cannot be evaluated" panel on the Alerts and
        /// landing pages. Durable: reloaded from disk on startup, so it does not reset on a restart.</summary>
        public IReadOnlyCollection<AlertEvalFailure> EvaluationFailures => _evalFailures.Values.ToList();

        public bool IsRunning => _isRunning;

        /// <summary>
        /// Lane framework-m5 (O6b): true once this engine has COMPLETED at least one evaluation tick in this process. An
        /// empty alert list before that is not a clean result: nothing has been measured yet. Pages pass this (with
        /// <see cref="IsRunning"/> and no evaluation failure) as the proof CleanClaimGuard needs before an all-clear.
        /// </summary>
        public bool HasCompletedEvaluation => System.Threading.Volatile.Read(ref _ticksCompleted) > 0;

        private int _ticksCompleted;

        /// <summary>Test seam: mark that an evaluation tick completed (render tests of the clean-claim pages).</summary>
        internal void MarkTickCompletedForTests() => System.Threading.Interlocked.Increment(ref _ticksCompleted);

        /// <summary>The Details["Category"] value on every evaluation-failure audit entry, on both the
        /// episode-open and the recovery record, so an auditor (or a test) can select exactly these out
        /// of the shared SecurityEvent stream. eval-failure-visible.</summary>
        internal const string EvalFailureAuditCategory = "AlertEvaluationFailure";

        /// <summary>
        /// Records — or refreshes — an evaluation-failure EPISODE for one alert+server, and is the ONLY
        /// place an evaluation failure is written. Episode semantics (ruling 2026-09-06):
        /// <list type="bullet">
        /// <item>the FIRST failing tick for a key OPENS the episode — first-seen is stamped, the record
        /// is persisted, and exactly ONE audit entry (Warning, Phase=Opened) is written;</item>
        /// <item>every later failing tick only refreshes last-seen/reason and increments the count — it
        /// re-persists but does NOT audit, so a server unreachable for an hour produces one audit entry,
        /// not one per 30-second tick.</item>
        /// </list>
        /// This method NEVER calls <see cref="DispatchNotification"/> or <see cref="DispatchEscalation"/>:
        /// a monitoring gap is made visible and audited, never paged. That guarantee is pinned by
        /// <c>EvalFailureVisibleTests</c> — adding a dispatch call to this body (or to
        /// <see cref="ClearEvaluationFailure"/>) turns that test red.
        ///
        /// <para><b>Returns TRUE exactly when this call OPENED the episode</b> (logon-failure-unmeasurable,
        /// 2026-09-09). The episode notion already lived here, in the <c>TryAdd</c> above the audit — it is
        /// now surrendered to the caller so the failure LOG can obey the same cardinality as the audit
        /// (one Warning naming the cause per episode, then Debug per cycle) instead of inventing a second,
        /// drifting notion of "first time". Note the value is computed before the <c>_dryRun</c> test, so a
        /// dry run still logs once per episode even though it persists and audits nothing.</para>
        /// </summary>
        internal bool RecordEvaluationFailure(string stateKey, string alertId, string serverName, string reason)
        {
            // An attempt that produced no value: whatever was breaching is no longer known to be.
            BreakBreachRun(stateKey);

            var now = DateTime.UtcNow;
            var opened = _evalFailures.TryAdd(
                stateKey,
                new AlertEvalFailure(alertId, serverName, now, reason)
                {
                    FirstFailureUtc = now,
                    FailureCount = 1
                });

            if (!opened)
            {
                // Key already present = the episode is ongoing. Refresh last-seen/reason and bump the
                // count; leave FirstFailureUtc untouched so "failing since" and the single audit stand.
                _evalFailures.AddOrUpdate(
                    stateKey,
                    // Add branch is unreachable here (TryAdd already proved the key present) but the API
                    // demands it; build the same open-shape defensively rather than throw.
                    _ => new AlertEvalFailure(alertId, serverName, now, reason) { FirstFailureUtc = now, FailureCount = 1 },
                    (_, existing) => existing with
                    {
                        LastFailureUtc = now,
                        ErrorSummary = reason,
                        FailureCount = existing.FailureCount + 1
                    });
            }

            // DryRun's contract is "in-memory only — nothing persisted, nothing dispatched", so the
            // dictionary above still drives the live panel during a dry run, but the durable store and
            // the audit entry (both persisted side effects) are held back until the engine runs for real.
            if (!_dryRun)
            {
                // eval-failures-store-replace-fails (2026-09-10): write ONLY when the set of failures
                // changed. An opening episode is a new row the panel is about to show, so it goes to
                // disk now — the durability contract is unchanged. A repeat tick only refreshes count,
                // last-seen and reason on a row the store already carries, so it defers to the one
                // flush at the end of the cycle. With seven failing pairs that is one write per cycle
                // instead of seven, and seven times less exposure to whatever briefly holds the file.
                if (opened) PersistFailures();
                else MarkStoreDirty();

                if (opened)
                {
                    _audit?.Enqueue(
                        AuditEventType.SecurityEvent,
                        AuditSeverity.Warning,
                        $"Alert '{alertId}' can no longer be evaluated on server '{serverName}': {reason}",
                        new Dictionary<string, string>
                        {
                            ["Category"] = EvalFailureAuditCategory,
                            ["Phase"] = "Opened",
                            ["AlertId"] = alertId,
                            ["ServerName"] = serverName,
                            ["Reason"] = reason,
                            ["FirstFailureUtc"] = now.ToString("o"),
                        });
                }
            }

            return opened;
        }

        /// <summary>
        /// The one place an evaluation-failure reason is worded, so the durable record
        /// (<c>Config/eval-failures.json</c> → <see cref="AlertEvalFailure.ErrorSummary"/>), the audit
        /// entry, the operator panel and the Warning log line all carry the SAME text.
        ///
        /// <para><b>logon-failure-unmeasurable (2026-09-09).</b> The reason used to be a bare
        /// <c>ex.Message</c>, which drops the exception TYPE — and the type is often the whole diagnosis:
        /// a <c>SqlException</c> ("could not open a connection"), an <c>InvalidCastException</c>
        /// ("Specified cast is not valid") and a <c>TaskCanceledException</c> (a command timeout) are three
        /// different faults whose messages read alike, and one of them is not about the server at all.
        /// Prefixing the type costs nothing and is what tells an operator which of the three they have.</para>
        ///
        /// <para><b>alerts-blind-under-load (2026-10-14).</b> One exception is worded differently: the alert query
        /// budget's <see cref="AlertQueryUnderLoadException"/>, whose message IS the one wording of "cannot evaluate
        /// under load" (<see cref="AlertQueryBudget.DescribeUnderLoad"/>, brief R7). Its type name would add nothing an
        /// operator can use, and the driver's "Execution Timeout Expired" under it is the generic text it replaces.</para>
        ///
        /// <para><b>INV-RA (lane handled-exception-text-in-results-and-api, 2026-10-27).</b> The reason is written to
        /// the audit log and served by /api/v1/audit-log, so the message half is user-independent: the type name, then
        /// <see cref="SafeErrorText.ForResult(Exception, ILogger?, FixContext, string?, string)"/> (a FixHint, else the
        /// house sentence; the whole exception goes to the log under its reference). The under-load exception is an
        /// authored refusal (<see cref="SafeErrorText.AuthoredRefusals"/>, F16), so its one wording passes unchanged.</para>
        ///
        /// <para><b>INV-AUTH (build round 2, 2026-10-27).</b> A SqlException whose NUMBER is one of the product's own
        /// THROW guards (<see cref="ProductThrowSentences"/>) is worded by that table, BEFORE any composer: the sentence
        /// is the product's, written in Config/alert-definitions.json and here, never the server's reply. The phase-A
        /// build composed these into the house sentence, so "the login lacks ALTER TRACE" became "That did not work".</para>
        /// </summary>
        internal static string DescribeEvaluationFailure(Exception ex) =>
            ex is AlertQueryUnderLoadException underLoad
                ? SafeErrorText.ForResult(underLoad, null, FixContext.CheckRun, null, "alert evaluation")
                : ProductThrowSentenceFor(ex) is { } own
                    ? ex.GetType().Name + ": " + own
                    : ex.GetType().Name + ": " + SafeErrorText.ForResult(ex, null, FixContext.CheckRun, null, "alert evaluation");

        /// <summary>
        /// INV-AUTH (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27). The product's own
        /// number-to-sentence mapping for the THROW guards the shipped alert queries open with (Config/alert-definitions.json):
        /// 50001 the integrity alert's unreadable DBCC date; 50002/50003 guards G1/G2 (database visibility); 50004 the
        /// fragmentation walk's 40-second stop; 50005 guard G4 (other sessions); 50006/50007 the three autogrow alerts'
        /// default-trace guards; 50008 guard G5 (event sessions, lane gemini-tables-build batch 3); 50009-50012 the job history
        /// limiter alert's not-evaluated shapes (Managed Instance, Linux, the procedure not visible, another engine edition; lane
        /// bundle-sp-triage-and-alerts, ruling R-A6). Keyed on the NUMBER only, never
        /// on the server's message text: the sentence returned is this table's constant. Each value must equal the
        /// literal the shipped query THROWs: <c>AlertProductThrowSentenceTests</c> parses every shipped query's syntax tree
        /// and goes red when a THROW number in 50000-50999 has no entry here or its literal differs. These sentences are
        /// members of SafeErrorText's closed set (behind the "SqlException: " type prefix), so a stored reason passes
        /// <see cref="SafeErrorText.ForPersisted"/> and the audit page unchanged.
        /// </summary>
        internal static readonly IReadOnlyDictionary<int, string> ProductThrowSentences = new Dictionary<int, string>
        {
            [50001] = "SQLTriage could not read the date of the last clean DBCC CHECKDB for any online user database. This alert cannot tell how overdue an integrity check is.",
            [50002] = "SQLTriage cannot see every database on this server. The monitoring login lacks VIEW ANY DATABASE, so this alert cannot give a reading. Grant it VIEW ANY DATABASE, and remove any DENY of VIEW ANY DATABASE on the login or on public.",
            [50003] = "SQLTriage can see this server's user databases but cannot enter any of them, so this alert cannot give a reading. The monitoring login needs a user in each database it should read.",
            // 50004 (index_fragmentation's 40-second walk) THROWs a sentence BUILT in T-SQL from two counts, so the table holds
            // the constant sentence without them; the server's own text, counts included, is in the Warning the catch logs.
            [50004] = "SQLTriage stopped this check after 40 seconds with some online databases not yet examined, so it gives no reading this cycle rather than a reading over part of the server.",
            [50005] = "SQLTriage cannot see other sessions' requests on this server, so this alert cannot give a reading. The monitoring login needs VIEW SERVER STATE.",
            [50006] = "SQLTriage cannot read file growth on this server: the monitoring login lacks ALTER TRACE, which reading the default trace needs.",
            [50007] = "SQLTriage cannot see file growth on this server: the default trace is not running (server option default trace enabled is 0).",
            [50008] = "SQLTriage cannot see the event sessions on this server, so this alert cannot give a reading. The monitoring login needs VIEW SERVER STATE.",
            [50009] = "SQLTriage does not evaluate this alert on Azure SQL Managed Instance: reading the SQL Agent job history limiter there is not proved, so this alert gives no reading.",
            [50010] = "SQLTriage does not evaluate this alert on SQL Server on Linux: reading the SQL Agent job history limiter there is not proved, so this alert gives no reading.",
            [50011] = "SQLTriage cannot see msdb.dbo.sp_jobhistory_row_limiter on this server, so this alert cannot tell whether the SQL Agent job history limiter is running.",
            [50012] = "SQLTriage does not evaluate this alert on this engine edition: reading the SQL Agent job history limiter there is not proved, so this alert gives no reading.",
        };

        /// <summary>The <see cref="ProductThrowSentences"/> entry for the first SqlException in the chain, by its NUMBER; else null.</summary>
        internal static string? ProductThrowSentenceFor(Exception? ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if (e is SqlException sql)
                    return ProductThrowSentences.TryGetValue(sql.Number, out var own) ? own : null;
            return null;
        }

        /// <summary>
        /// What ONE special-alert handler produced this cycle: the measurement it made (or null for
        /// "could not measure"), and — new — the exception it caught getting there.
        ///
        /// <para><b>Why a pair and not a rethrow (logon-failure-unmeasurable, 2026-09-09).</b> Every
        /// special handler caught its own exception, logged it at Debug and returned null, so the
        /// exception died inside the handler and <c>EvaluateSpecialAlertAsync</c>'s <c>handlerError</c>
        /// was ALWAYS null — which is why the live service recorded 76 consecutive
        /// <c>logon_failure</c> failures whose entire stated reason was the caller's fallback string,
        /// "queryMode 'error_log_scan' produced no measurement this cycle". Rethrowing would have
        /// surrendered the exception but CHANGED A MEASUREMENT:
        /// <see cref="CheckConnectivityAsync"/> deliberately turns a refused connection into the value
        /// <c>1</c> ("unreachable"), the reading that makes <c>instance_unreachable</c> fire, so a
        /// rethrow there would convert a DOWN instance from a fired Critical into an unmeasurable
        /// Unknown. Returning the pair lets a handler hand up its exception while its
        /// <see cref="Value"/> stays byte-for-byte what it was: null stays null, 1 stays 1, 0 stays 0.</para>
        /// </summary>
        internal readonly record struct SpecialHandlerOutcome(double? Value, Exception? Error, string? NotYetMeasurableReason = null)
        {
            /// <summary>A measurement, with nothing caught on the way.</summary>
            internal static SpecialHandlerOutcome Measured(double value) => new(value, null);

            /// <summary>The query COMPLETED but no value can be computed yet (lane alerts-blind-under-load, brief R3: the
            /// deadlock counter's first sample, a stale history or a counter reset). Not a failure and never a 0: the
            /// caller handles it as the standard path handles a cumulative counter's first sample.</summary>
            internal static SpecialHandlerOutcome NotYetMeasurable(string reason) => new(null, null, reason);

            /// <summary>No measurement and no exception — a non-throwing failure (SQL NULL, or an id
            /// this mode does not map). There is nothing to name beyond the mode itself.</summary>
            internal static SpecialHandlerOutcome NotMeasured() => new(null, null);

            /// <summary>No measurement, and here is the exception that stopped it.</summary>
            internal static SpecialHandlerOutcome Failed(Exception ex) => new(null, ex);
        }

        /// <summary>
        /// Closes the evaluation-failure episode for one alert+server (the recovery point: its query
        /// measured cleanly again). Removes the record, re-persists, and — only if a record was actually
        /// present — writes exactly ONE audit entry (Info, Phase=Recovered). A clear on a key with no open
        /// episode is a no-op with no audit, so calling it on every clean tick is safe. Like
        /// <see cref="RecordEvaluationFailure"/> it NEVER dispatches; see EvalFailureVisibleTests.
        /// </summary>
        internal void ClearEvaluationFailure(string stateKey)
        {
            if (_evalFailures.TryRemove(stateKey, out var cleared) && !_dryRun)
            {
                // Same DryRun contract as RecordEvaluationFailure: the in-memory removal above always
                // happens (so the panel clears live), but the persisted store and audit are held back
                // while dry-running.
                PersistFailures();
                _audit?.Enqueue(
                    AuditEventType.SecurityEvent,
                    AuditSeverity.Info,
                    $"Alert '{cleared.AlertId}' on server '{cleared.ServerName}' is no longer failing to "
                        + $"evaluate (it measured cleanly, or is no longer monitored) after "
                        + $"{cleared.FailureCount} failing check(s)",
                    new Dictionary<string, string>
                    {
                        ["Category"] = EvalFailureAuditCategory,
                        ["Phase"] = "Recovered",
                        ["AlertId"] = cleared.AlertId,
                        ["ServerName"] = cleared.ServerName,
                        ["FirstFailureUtc"] = cleared.FirstFailureUtc.ToString("o"),
                        ["FailureCount"] = cleared.FailureCount.ToString(),
                    });
            }
        }

        /// <summary>
        /// Clears any durable evaluation failure whose alert or server has left the enabled set — the
        /// operator disabled the alert, or removed the server from monitoring. Nothing evaluates such a
        /// key any more, so its natural recovery (a clean measurement) can never arrive; this is the
        /// honest close. Each prune goes through <see cref="ClearEvaluationFailure"/>, so it audits
        /// exactly one recovery and re-persists. Callers must invoke this only with a genuinely-known
        /// enabled set (past the no-server / no-alert guards) so a transient empty read cannot wipe the
        /// whole set.
        ///
        /// <para>Its sibling for every OTHER per-(alert, server) collection is
        /// <see cref="PruneUnmonitoredAlertKeys"/>, called immediately after this one (2026-09-17).</para>
        /// </summary>
        private void ReconcileEvaluationFailures(List<AlertDefinition> enabledAlerts, List<ServerConnection> enabledServers)
        {
            if (_evalFailures.IsEmpty) return;
            var liveAlerts = new HashSet<string>(enabledAlerts.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            var liveServers = new HashSet<string>(enabledServers.SelectMany(c => c.GetServerList()), StringComparer.OrdinalIgnoreCase);
            foreach (var f in _evalFailures.Values.ToList())
            {
                if (!liveAlerts.Contains(f.AlertId) || !liveServers.Contains(f.ServerName))
                    ClearEvaluationFailure(StateKey(f.AlertId, f.ServerName));
            }
        }

        /// <summary>
        /// Drops every per-(alert, server) key the enabled set no longer evaluates - the operator
        /// removed or disabled the server, or disabled or deleted the alert - from every collection
        /// declared <see cref="AlertKeyScopeKind.PerAlertServer"/>. Invariant I2 of
        /// alert-stamp-key-per-server, fix round 2 (owner's ruling 2026-09-17, "prune in fix round 2").
        ///
        /// <para><b>Why it exists.</b> Once ResolveCleared judged a state by a PER-SERVER clock, an
        /// alert state on a server nobody evaluates any more could never be reaped: nothing stamps its
        /// clock, so ShouldAutoResolveAsCleared declines forever. Before the lane it WAS reaped, after
        /// three intervals, through the alert-wide clock the alert's other servers refreshed - the very
        /// the regression live. Nothing will measure such a key again, so it is closed here, the same
        /// honest close for "no longer monitored" that <see cref="ReconcileEvaluationFailures"/>
        /// already gives a failure record.</para>
        ///
        /// <para><b>What is LIVE, and must never be pruned.</b> The live set is
        /// <see cref="StateKey"/>(enabled alert id, enabled server name) over the two enabled sets. It
        /// is COMPOSED, never parsed back out of a key, because a server name carries backslashes and
        /// commas. A key in that set survives here UNCONDITIONALLY: an alert whose server is
        /// unreachable this cycle, skipped by an open breaker, not yet due or suppressed by a window is
        /// still monitored. Whether such an alert still breaches is ResolveCleared's question, and its
        /// answer rests on a measurement; this method never asks it. Pinned by
        /// AlertStampKeyPerServerTests.I2_anEnabledServerThatWasNotMeasuredThisCycleIsNeverPruned.</para>
        ///
        /// <para><b>A disabled or deleted ALERT is closed too, on every server, and that is accepted
        /// rather than incidental.</b> The live set is a cross product, so an alert that left the
        /// enabled set has no live key anywhere - exactly as ReconcileEvaluationFailures already closes
        /// that alert's failure records. An operator who disables an alert has stopped monitoring it,
        /// and a state nothing will measure should not stay on the wall. The consequence: an alert
        /// re-enabled while still breaching fires again as a new state, and may escalate again, because
        /// its escalation episode was dropped with it.</para>
        ///
        /// <para><b>One caller:</b> <see cref="EvaluateAllAsync"/>, immediately after
        /// ReconcileEvaluationFailures and behind the same guards - past the engine-disabled,
        /// no-server and no-alert returns - so a transient empty or damaged configuration read, which
        /// returns early, can never prune the whole set. That matters because ServerConnectionManager
        /// turns a damaged server-connections store into an EMPTY enabled list: called above the
        /// guards, this method would close every alert state and resolve every open history row across
        /// the estate. Pinned by
        /// AlertStampKeyPerServerTests.I2_anEmptyEnabledSetIsNotEvidenceThatAnythingWasRemoved.</para>
        ///
        /// <para><b>THE LIMIT THAT GUARD BUYS, stated plainly.</b> The guard cannot tell "nothing is
        /// configured" from "the store is damaged", so it treats both alike and returns. So removing
        /// the LAST enabled server, or disabling EVERY alert, closes nothing: the cycle returns before
        /// this method and before ResolveCleared, and the states on the wall stay there, with their
        /// open history rows and every other per-(alert, server) key, until a cycle with a non-empty
        /// enabled server set and a non-empty enabled alert set runs. That is the price of never
        /// wiping the estate on a damaged read, and it is accepted.</para>
        ///
        /// <para><b>The collections are named one by one below.</b> That is a hand list, so it is
        /// guarded by
        /// AlertStampKeyPerServerTests.I2_aServerRemovedFromMonitoringLeavesNoKeyInAnyPerServerCollection,
        /// which enumerates every PerAlertServer collection by reflection. <c>_evalFailures</c> is the
        /// one collection NOT removed from here: ReconcileEvaluationFailures owns it, because that
        /// removal must audit one recovery and re-persist the durable store, and it has already run.</para>
        ///
        /// <para>No [AlertKeyScopeMix]: this touches PerAlertServer collections only and no PerAlert
        /// one, and AlertStampKeyCensusTests.Axis2_noMethodHoldsAPerServerStateAndAPerAlertClockWithoutSayingWhy
        /// flags a method only when it reaches both scopes.</para>
        /// </summary>
        private void PruneUnmonitoredAlertKeys(List<AlertDefinition> enabledAlerts, List<ServerConnection> enabledServers)
        {
            var live = LiveAlertKeys(enabledAlerts, enabledServers);

            // The alert states first, Active and Acknowledged alike. Each is closed the way
            // ResolveCleared closes one - status, instant, history row - and said once at
            // Information, because this close has no measurement behind it and nothing else will
            // explain why the alert left the wall.
            foreach (var entry in _activeStates)
            {
                if (live.Contains(entry.Key)) continue;
                if (!_activeStates.TryRemove(entry.Key, out var closed)) continue;   // closed concurrently

                closed.Status = AlertStatus.Resolved;
                closed.ResolvedAt = DateTime.UtcNow;
                HistoryResolve(closed.AlertId, closed.ServerName);
                _logger.LogInformation(
                    "Alert {AlertId} on {Server} closed without a measurement: the alert or the server is no longer monitored, so nothing will evaluate it again",
                    closed.AlertId, LogAnon.S(closed.ServerName));
            }

            // Every other PerAlertServer collection, except _evalFailures (see the summary).
            foreach (var key in _lastServerEvaluation.Keys)
                if (!live.Contains(key)) _lastServerEvaluation.TryRemove(key, out _);
            foreach (var key in _lastNotified.Keys)
                if (!live.Contains(key)) _lastNotified.TryRemove(key, out _);
            foreach (var key in _hitTimes.Keys)
                if (!live.Contains(key)) _hitTimes.TryRemove(key, out _);
            foreach (var key in _escalatedEpisodes.Keys)
                if (!live.Contains(key)) _escalatedEpisodes.TryRemove(key, out _);
            foreach (var key in _breachRuns.Keys)
                if (!live.Contains(key)) _breachRuns.TryRemove(key, out _);
            foreach (var key in _ownImpactSkippedUtc.Keys)
                if (!live.Contains(key)) _ownImpactSkippedUtc.TryRemove(key, out _);
        }

        /// <summary>
        /// THE LIVE SET: every StateKey(enabled alert, server of an enabled connection). ONE function for the two
        /// readers that must agree on it (CLAUDE.md generation rule 2a): <see cref="PruneUnmonitoredAlertKeys"/> closes
        /// what is outside it, and <see cref="RehydrateOpenEpisodes"/> reloads only what is inside it. Keys are
        /// COMPOSED from the two sets, never parsed back out of a key (a server name carries backslashes and commas).
        /// </summary>
        private static HashSet<string> LiveAlertKeys(List<AlertDefinition> enabledAlerts, List<ServerConnection> enabledServers)
        {
            var serverNames = enabledServers.SelectMany(c => c.GetServerList()).ToList();
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var enabledAlert in enabledAlerts)
                foreach (var serverName in serverNames)
                    live.Add(StateKey(enabledAlert.Id, serverName));
            return live;
        }

        /// <summary>
        /// lane alert-restart-refire (INV-RR1, 2026-10-07): <b>a restart continues the open episodes; it does not
        /// start them again.</b> Before this, <c>_activeStates</c> was empty after every engine start, so every alert
        /// still breaching took the NEW-episode branch, and <c>newEpisode: true</c> sends unconditionally
        /// (<see cref="NotifyFiringCycle"/>). Measured on the U3b gate's lab: 78 of 79 active alerts fired again after
        /// one restart and 47 were sent again.
        ///
        /// <para><b>What it does.</b> Once per engine instance (<see cref="_rehydrated"/>), it reads every open
        /// alert_history row (<see cref="AlertHistoryService.GetOpenEpisodes"/>) and, for each row whose key is in the
        /// LIVE SET (<see cref="LiveAlertKeys"/>), rebuilds the in-memory episode: the state from the row (status,
        /// acknowledgement, first and last trigger, hit count, value, threshold, basis, message, escalation, withheld),
        /// <c>_lastNotified</c> from <c>last_notified_at</c> (or the reload instant for a row written before that column
        /// existed: INV-RR2's bounded exception, at most one cooldown or one check period late, whichever is longer,
        /// never early), and
        /// <c>_escalatedEpisodes</c> from <c>escalated_at</c>. A row with no <c>escalated_at</c> is NOT inferred to
        /// have escalated (ruling M3: a duplicate page beats a silence). Each state carries
        /// <see cref="AlertState.RehydratedAtUtc"/> until its first breaching measurement. It does NOT restore the
        /// scheduler clock (<c>_lastDueCheck</c>), so every reloaded alert is checked at once; INV-RN1 in
        /// <see cref="NotifyFiringCycle"/> makes that first check wait max(cooldown, check period) before a re-notify
        /// (AlertRestartRefireTests.HourlyCheckAcrossRestart_firstReNotifyIsNeverEarly).</para>
        ///
        /// <para><b>What it never does.</b> It writes nothing (INV-RR3: a read, so it runs in dry run too), dispatches
        /// nothing, and does not seed <c>_lastServerEvaluation</c>, <c>_breachRuns</c> or <c>_hitTimes</c>: an
        /// unmeasured reloaded state must never be reaped by <see cref="ResolveCleared"/>. A row OUTSIDE the live set
        /// is not loaded and stays open exactly as it did before this lane; closing it belongs to lane
        /// client-visible-triage, which can label the close (ruling H3). This lane adds no closure kind and no
        /// HistoryResolve call site.</para>
        ///
        /// <para><b>On a read failure</b> it logs one Warning, sets the latch and carries on as before this lane
        /// existed: every breaching alert then opens a new episode and sends (fail toward sending).</para>
        ///
        /// <para>Guards: AlertRestartRefireTests (T1-T12, T7b) and, for the portal urgent event,
        /// Portal/AlertRestartRefireUrgentTests (T14).</para>
        /// </summary>
        private void RehydrateOpenEpisodes(List<AlertDefinition> enabledAlerts, List<ServerConnection> enabledServers)
        {
            if (_rehydrated) return;
            _rehydrated = true;
            RehydrationPasses++;

            List<AlertHistoryService.OpenEpisode> rows;
            try
            {
                rows = _history.GetOpenEpisodes();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not reload the open alert episodes from the alert history; alerts still breaching will notify again as new episodes");
                return;
            }

            var live = LiveAlertKeys(enabledAlerts, enabledServers);
            var byId = new Dictionary<string, AlertDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in enabledAlerts) byId.TryAdd(a.Id, a);
            var now = DateTime.UtcNow;
            int loaded = 0, outside = 0;
            foreach (var row in rows)
            {
                var key = StateKey(row.AlertId, row.ServerName);
                if (!live.Contains(key) || !byId.TryGetValue(row.AlertId, out var alert)) { outside++; continue; }

                var lastNotified = row.LastNotifiedUtc ?? now;
                var state = StateFromOpenEpisode(row, alert.Id, alert.Name, now);
                if (!_activeStates.TryAdd(key, state)) continue;   // a state this engine already measured wins
                _lastNotified[key] = lastNotified;
                if (row.EscalatedAtUtc.HasValue) _escalatedEpisodes[key] = row.EscalatedAtUtc.Value;
                loaded++;
            }

            _logger.LogInformation(
                "Reloaded {Count} open alert episode(s) from the alert history; {Outside} open row(s) are for an alert or server not monitored now and were left as they are",
                loaded, outside);
        }

        /// <summary>One open history row as an in-memory alert state: the rehydration (INV-RR1) and the deferred snapshot
        /// (lane desktop-defers-to-service) share it.</summary>
        private static AlertState StateFromOpenEpisode(AlertHistoryService.OpenEpisode row, string alertId, string alertName, DateTime now)
            => new()
                {
                    AlertId = alertId,
                    AlertName = alertName,
                    ServerName = row.ServerName,
                    Severity = row.Severity,
                    Status = string.Equals(row.Status, nameof(AlertStatus.Acknowledged), StringComparison.OrdinalIgnoreCase)
                        ? AlertStatus.Acknowledged : AlertStatus.Active,
                    AcknowledgedAt = row.AcknowledgedAtUtc,
                    LastValue = row.Value,
                    ThresholdValue = row.ThresholdValue,
                    BasisKind = row.BasisKind,
                    HitCount = row.HitCount,
                    FirstTriggered = row.FirstTriggeredUtc,
                    LastTriggered = row.LastTriggeredUtc,
                    Message = row.Message,
                    EscalatedAt = row.EscalatedAtUtc,
                    NotifyWithheld = row.NotifyWithheld,
                    RehydratedAtUtc = now,
                };

        /// <summary>Writes the current failure set to <see cref="_evalFailureStorePath"/> as JSON,
        /// atomically (temp file + replace) so a crash mid-write cannot truncate the store. Best effort:
        /// a store that cannot be written must never take the evaluation loop down, so a failure here is
        /// logged and swallowed — the in-memory set is still correct for this run.</summary>
        private void PersistFailures()
        {
            lock (_storeLock) WriteStoreLocked();
        }

        /// <summary>
        /// Records that the store no longer matches memory, WITHOUT writing it — the deferred half of
        /// the coalescing described on <see cref="FlushFailureStore"/>. Used only where the change
        /// cannot alter which failures exist (a repeat tick on an episode the store already carries).
        /// </summary>
        private void MarkStoreDirty()
        {
            lock (_storeLock) _storeDirty = true;
        }

        /// <summary>
        /// Writes the store if, and only if, something deferred is waiting to go out. Called at the end
        /// of every evaluation cycle and again on <see cref="Dispose"/>.
        ///
        /// <para><b>Why coalesce (eval-failures-store-replace-fails, 2026-09-10).</b>
        /// <see cref="PersistFailures"/> is called once per FAILING ALERT+SERVER PAIR, not once per
        /// cycle. The live service had seven failing pairs, so one cycle rewrote the whole store seven
        /// times in a few milliseconds to publish one logical snapshot — and it was those rewrites that
        /// collided with whatever briefly holds the destination. Cutting seven writes to one cuts the
        /// exposure with them, which is a better answer than forgiving a collision we invited.</para>
        ///
        /// <para><b>The durability contract this must not break.</b> A crash mid-cycle must not lose a
        /// failure the panel is already showing. So the split is by WHAT CHANGED, not by when:
        /// <list type="bullet">
        /// <item>a change to WHICH failures exist — an episode opening in
        /// <see cref="RecordEvaluationFailure"/>, or one closing in
        /// <see cref="ClearEvaluationFailure"/> — is written SYNCHRONOUSLY, exactly as before;</item>
        /// <item>only a metadata refresh on an episode the store ALREADY carries (its
        /// <c>FailureCount</c>, <c>LastFailureUtc</c> and reason text) is deferred to this flush.</item>
        /// </list>
        /// So a crash between cycles can cost at most one cycle of failure-count and last-seen
        /// precision on failures that are already durable. It can never lose a failure the panel shows,
        /// and never resurrect one it does not, which is what
        /// <see cref="TryReadPersistedFailures"/> reads back.</para>
        /// </summary>
        internal void FlushFailureStore()
        {
            lock (_storeLock)
            {
                if (!_storeDirty) return;
                WriteStoreLocked();
            }
        }

        /// <summary>
        /// The one physical write. Caller must hold <see cref="_storeLock"/>.
        ///
        /// <para><b>Retry (2026-09-10).</b> The write is attempted up to
        /// <see cref="StoreWriteAttempts"/> times with the backoff in <see cref="StoreWriteBackoffMs"/>.
        /// Only <see cref="IOException"/> is retried: that is the shape the measured fault takes (Win32
        /// 1175, "Unable to remove the file to be replaced"), and it is the shape that clears on its own
        /// within milliseconds. Anything else — a permissions fault, a path that cannot exist — is
        /// permanent, so retrying it would only delay the log by a quarter of a second and hide nothing.
        /// A permanent IOException still surrenders after the last attempt: a retry loop that hid a real
        /// failure forever would be worse than the noise it replaced.</para>
        ///
        /// <para><b>ONE retry level (K12, W6-04).</b> The replace is <c>AtomicFileMover.ReplaceOverTargetOnce</c>: one
        /// attempt, no retry of its own. So this loop is the only retry, the sentence above is true again (an
        /// UnauthorizedAccessException surrenders at once), and the lock is held for at most the three backoff sleeps
        /// (20 + 60 + 180 ms) plus the writes. Guard: TransientHandleReplaceMoveCensusTests (a retrying mover inside
        /// a caller's retry loop is red).</para>
        ///
        /// <para>The snapshot is taken INSIDE the lock, per attempt. Outside it (where it used to be) a
        /// concurrent record could change the set between the snapshot and the write, and the write
        /// would then clear <c>_storeDirty</c> for a change it had not actually persisted.</para>
        /// </summary>
        private void WriteStoreLocked()
        {
            // I1 (fix round 1, 2026-09-10). DryRun's contract, stated on the DryRun property, is
            // "in-memory only - nothing is persisted". The test belongs HERE, at the one physical
            // write, and not at each caller: guarding only the callers that existed when this lane
            // landed is exactly what let a dry run write to disk. RecordEvaluationFailure and
            // ClearEvaluationFailure were guarded; FlushFailureStore - reached from the finally of
            // EvaluateAllAsync and from Dispose - was not, so a dirty flag carried out of a REAL
            // cycle was flushed to disk after DryRun was switched on. Guarding the chokepoint makes
            // every present and future write path honour it by construction.
            //
            // The dirty flag is deliberately left as it was. A change made before the dry run began
            // is still owed to disk; the flush that runs once DryRun goes off is the one that pays
            // it. What must not happen - and now cannot - is a write while DryRun is ON.
            if (_dryRun) return;

            Exception? last = null;

            for (var attempt = 1; attempt <= StoreWriteAttempts; attempt++)
            {
                try
                {
                    StoreWriteAttemptHookForTests?.Invoke(attempt);

                    var json = JsonSerializer.Serialize(_evalFailures.Values.ToList());
                    var dir = Path.GetDirectoryName(_evalFailureStorePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var tmp = _evalFailureStorePath + ".tmp";
                    File.WriteAllText(tmp, json);
                    AtomicFileMover.ReplaceOverTargetOnce(tmp, _evalFailureStorePath, null);

                    _storeWriteCount++;
                    _storeDirty = false;

                    // A retry that WORKED is not a failure and must not warn — but it is the only
                    // trace that the contention is still there, so it is stated at Debug.
                    if (attempt > 1)
                        _logger.LogDebug(
                            "Persisted the evaluation-failure store to {Path} on attempt {Attempt} of {Attempts}",
                            _evalFailureStorePath, attempt, StoreWriteAttempts);

                    if (_persistEpisodeOpen)
                    {
                        _persistEpisodeOpen = false;
                        _logger.LogInformation(
                            "The evaluation-failure store at {Path} is writable again", _evalFailureStorePath);
                    }
                    return;
                }
                catch (IOException ex)
                {
                    last = ex;
                    if (attempt < StoreWriteAttempts) Thread.Sleep(StoreWriteBackoffMs[attempt - 1]);
                }
                catch (Exception ex)
                {
                    // Not contention. Surrender now rather than sleeping through a fault that cannot clear.
                    last = ex;
                    break;
                }
            }

            // I2 (fix round 1, 2026-09-10). SURRENDERED, so memory and disk now disagree: say so, or
            // the change is dropped on the floor. Without this the end-of-cycle flush saw a clean
            // flag and did nothing, and the failure never reached disk until some unrelated set
            // change happened to write the store. Two measured consequences: a failure the panel was
            // showing stayed off disk across a Dispose, and a surrendered RECOVERY let a restart
            // reload a failure that no longer existed - the resurrection
            // ARecovery_isOnDiskImmediately_soARestartCannotResurrectIt exists to forbid.
            //
            // This cannot spin. The retry budget is bounded per call (StoreWriteAttempts, 260 ms of
            // backoff at worst), the flag causes at most ONE further attempt-set per flush, and the
            // Warning cardinality is owned by _persistEpisodeOpen and not by this flag - a store
            // that is permanently unwritable still logs one Warning for the episode and Debug
            // thereafter, however many flushes retry it. It is also unreachable under DryRun: the
            // guard at the top of this method returns before the attempt loop.
            _storeDirty = true;

            // Same cardinality the failure log itself obeys: name the cause once per episode at
            // Warning, repeat at Debug, and say so once when it recovers.
            if (!_persistEpisodeOpen)
            {
                _persistEpisodeOpen = true;
                _logger.LogWarning(last,
                    "Could not persist evaluation-failure store to {Path} after {Attempts} attempts; the "
                        + "in-memory set is still correct for this run, but a restart would not see it",
                    _evalFailureStorePath, StoreWriteAttempts);
            }
            else
            {
                _logger.LogDebug(last,
                    "Still could not persist evaluation-failure store to {Path} after {Attempts} attempts",
                    _evalFailureStorePath, StoreWriteAttempts);
            }
        }

        /// <summary>Reads the failure set on disk into a LOCAL list and says whether it READ the file. At start it is the
        /// set the previous process persisted, so the panel and the "failing since" timestamp are correct from the first
        /// render and a mid-episode restart does not re-audit. While this window stands by it is the SERVICE's set.
        ///
        /// <para><b>INVARIANT (round A3-5, row A3-5-L1, the eval-failure store):</b> a reader replaces
        /// <c>_evalFailures</c> ONLY after a read that succeeded (<see cref="ReplaceEvalFailuresFromStore"/>). The service
        /// writes this store with <c>AtomicFileMover.ReplaceOverTargetOnce</c>, a replace, and between a replace's two
        /// renames the name is ABSENT; the standing-by window reads it every tick. The product never deletes the store
        /// (<see cref="WriteStoreLocked"/> writes <c>[]</c> for an empty set), so a missing name means "never written" or
        /// "mid-replace", and an unreadable file means a sharing violation or a half-seen write: in every such case this
        /// answers false, the caller keeps the set it had, and the next tick reads again. False also for an empty file and
        /// for a literal <c>null</c>. Never throws. Guards: EvalFailureStorePersistTests
        /// .AStandingByWindow_keepsTheServicesFailures_whenTheStoreNameIsMissing; the writer's row in
        /// ReplaceLeavesNameAbsentCensusTests.</para></summary>
        private bool TryReadPersistedFailures(out List<AlertEvalFailure> loaded, bool atStart)
        {
            loaded = new List<AlertEvalFailure>();
            try
            {
                if (!File.Exists(_evalFailureStorePath)) return false;   // never written, or mid-replace: not a read
                string json;
                lock (_storeLock) json = File.ReadAllText(_evalFailureStorePath);
                if (string.IsNullOrWhiteSpace(json)) return false;
                var read = JsonSerializer.Deserialize<List<AlertEvalFailure>>(json);
                if (read == null) return false;
                foreach (var f in read)
                {
                    if (string.IsNullOrEmpty(f.AlertId) || string.IsNullOrEmpty(f.ServerName)) continue;
                    loaded.Add(f);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (atStart)
                    _logger.LogWarning(ex, "Could not reload evaluation-failure store from {Path}; starting with none", _evalFailureStorePath);
                else
                    _logger.LogDebug(ex, "Could not read the evaluation-failure store at {Path} this tick; the failures already shown are kept and the next tick reads again", _evalFailureStorePath);
                return false;
            }
        }

        /// <summary>THE ONE PLACE <c>_evalFailures</c> is replaced from the store (the invariant is at
        /// <see cref="TryReadPersistedFailures"/>): the set is cleared and refilled ONLY after a read that succeeded.
        /// False = the store was not read and <c>_evalFailures</c> is exactly what it was. Callers: the constructor,
        /// <see cref="RunDeferredTick"/> and <see cref="ApplyResumeIfPending"/>.</summary>
        private bool ReplaceEvalFailuresFromStore(bool atStart = false)
        {
            if (!TryReadPersistedFailures(out var loaded, atStart)) return false;   // ReplaceEvalFailuresFromStore: not read, so nothing is cleared
            _evalFailures.Clear();
            foreach (var f in loaded)
                _evalFailures[StateKey(f.AlertId, f.ServerName)] = f;
            return true;
        }

        public AlertEvaluationService(
            ILogger<AlertEvaluationService> logger,
            AlertDefinitionService definitions,
            AlertHistoryService history,
            AlertingService alerting,
            ServerConnectionManager connections,
            ToastBroadcast toast,
            NotificationChannelService channels,
            liveQueriesCacheStore cache,
            IQueryOrchestrator orchestrator,
            AlertBaselineService? baseline = null,
            ConnectionHealthService? health = null,
            SqlConnectionPoolService? pool = null,
            IConfiguration? configuration = null,
            ServerCircuitBreakerService? breaker = null,
            AuditLogService? audit = null,
            string? evalFailureStorePath = null,
            SQLTriage.Data.Services.Licensing.ILicenceLeaseStatus? leaseStatus = null,
            OwnImpactGovernor? ownImpact = null)
        {
            _logger = logger;
            _leaseStatus = leaseStatus;
            _ownImpact = ownImpact;
            _definitions = definitions;
            _history = history;
            _alerting = alerting;
            _connections = connections;
            _toast = toast;
            _channels = channels;
            _cache = cache;
            _orchestrator = orchestrator;
            _baseline = baseline;
            _breaker = breaker;
            _health = health;
            _pool = pool;

            _baseTickSeconds = (int)ConfiguredBaseTick(configuration).TotalSeconds;

            var maxConcurrentAlerts = configuration?.GetValue<int>("AlertEvaluation:MaxConcurrentAlerts", DefaultMaxConcurrentAlerts)
                                      ?? DefaultMaxConcurrentAlerts;
            if (maxConcurrentAlerts <= 0) maxConcurrentAlerts = DefaultMaxConcurrentAlerts;
            _maxConcurrentAlerts = maxConcurrentAlerts;

            _audit = audit;
            _evalFailureStorePath = evalFailureStorePath
                ?? Path.Combine(AppContext.BaseDirectory, "Config", "eval-failures.json");
            // Reload any failures the last process left behind, BEFORE the loop starts, so the panel
            // and "failing since" are correct from the first render and a mid-episode restart does not
            // re-open (and so re-audit) an episode that was already open — TryAdd below sees the
            // reloaded key and stays quiet until the alert actually recovers.
            ReplaceEvalFailuresFromStore(atStart: true);

            AnnounceHonouredPrimaryChannelPicks();
        }

        /// <summary>
        /// I-8 (ARW-D8=A, ruled 2026-09-25): a Primary Channel pick that goes live on upgrade is
        /// ANNOUNCED. Until lane alert-routing-wiring the Primary Channel picker was saved and read by
        /// nothing, so an install may carry picks an operator set long ago that did nothing. From this
        /// build they route that alert to that channel, and to email as well when Send email on trigger
        /// is ticked. So once per process, at construction
        /// (the engine is a singleton built at startup), this logs ONE Information line per alert
        /// definition with a non-blank pick, naming the alert and its pick. It rewrites nothing, and
        /// logs nothing when every pick is blank (all 80 shipped alerts). Never throws: a startup
        /// announcement must not stop the engine being built. Pinned by
        /// <c>EscalationChannelRoutingTests.APickThatGoesLiveOnUpgrade_isAnnouncedAtStartup</c>.
        /// </summary>
        private void AnnounceHonouredPrimaryChannelPicks()
        {
            try
            {
                foreach (var alert in _definitions.GetAllAlerts())
                {
                    var pick = AlertRouting.FiringPick(alert);
                    if (pick == null) continue;
                    _logger.LogInformation(
                        "Alert routing: the Primary Channel on {AlertName} ({AlertId}) is now honoured. Before this build the pick was saved but did nothing. Its notifications now go to {Channel}, and to email as well when Send email on trigger is ticked; if {Channel} cannot deliver, the alert goes on the global route with a Warning each time. Clear the pick on the Alerts page to use the global route.",
                        alert.Name, alert.Id, pick, pick);   // {Channel} appears twice: placeholders bind by position
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Alert routing: could not list the alerts with a Primary Channel at startup ({ExType}); routing is unaffected.",
                    ex.GetType().Name);
            }
        }

        /// <summary>Test seam (the house pattern, like StandardQueryOverrideForTests): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }

        /// <summary>True in a community build (INV-N1). Read by the engine gate and by ShowEngineToast.</summary>
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>FR-2 (C2-18's class): the gate as the collection report reads it (CollectorCadenceRegistry.GateOpen), the
        /// same AlertEngineGate.MayRun the tick consults. Tests: CollectionReportTests.S17j_*, S17k_*.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _definitions);

        // ALR-5 minimal (INV-M1): the engine says when it was not running or has stalled. Guard: EngineHealthNoticeTests.
        private DateTime _lastTickCompletedUtc = DateTime.UtcNow;
        private DateTime _lastHeartbeatWrittenUtc = DateTime.MinValue;
        private bool _stallNotified;
        private System.Threading.Timer? _watchdog;

        /// <summary>Which host this process is ("desktop" or "service"); set once per process by
        /// WindowsServiceHost.InitializeHostDiagnostics, which both hosts pass through. Each host reads and writes
        /// only its own heartbeat file, so a desktop's clean close cannot mask the service's unclean gap.</summary>
        internal static string HostKind { get; set; } = "unset";

        /// <summary>Test seam: this instance's host name, instead of the process-wide <see cref="HostKind"/>.</summary>
        internal string? HostKindForTests { get; set; }

        private string HeartbeatPath => Path.Combine(Path.GetDirectoryName(_evalFailureStorePath)!,
            $"alert-engine-heartbeat.{HostKindForTests ?? HostKind}.json");

        /// <summary>An unclean gap in evaluation longer than this is notified at the next start (gap G3-2).</summary>
        internal static readonly TimeSpan GapWorthNotifying = TimeSpan.FromMinutes(15);

        /// <summary>No finished evaluation cycle for this long, while running and allowed to run, is a stall.</summary>
        internal TimeSpan StallAfter => TimeSpan.FromSeconds(Math.Max(600, 10 * _baseTickSeconds));

        internal Func<DateTime>? EngineHealthClockForTests { get; set; }
        private DateTime Now => EngineHealthClockForTests?.Invoke() ?? DateTime.UtcNow;
        internal void CheckStallForTests() => CheckStall();
        internal void CheckForUncleanGapForTests() => CheckForUncleanGap();
        internal void CompleteTickForTests() => CompleteTick();
        internal void MarkRunningForTests() { _isRunning = true; _lastTickCompletedUtc = Now; }
        internal void WriteCleanStopForTests() => WriteHeartbeat(clean: true, force: true);

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            CheckForUncleanGap();
            _lastTickCompletedUtc = Now;
            _watchdog = new System.Threading.Timer(_ => WatchdogTick(), null, 60_000, 60_000);
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            var gate = AlertEngineGate.Gate(this, IsCommunity, _definitions);   // F6: the line names the reason
            if (gate == EngineGate.CommunitySwitchOff)
                _logger.LogInformation("Alert checks are off in this edition until '{Switch}' is switched on in Settings > General",
                    AlertEngineGate.SwitchLabel);
            else if (gate == EngineGate.DeferredToHost)
                _logger.LogInformation("Alert evaluation engine started ({IntervalS}s tick) and stands by: the SQLTriage service of this install runs alert checks, and this window resumes them if the service stops",
                    _baseTickSeconds);
            else
                _logger.LogInformation("Alert evaluation engine started ({IntervalS}s tick)", _baseTickSeconds);
        }

        public void Stop()
        {
            var wasRunning = _isRunning;
            _isRunning = false;
            _cts.Cancel();
            try { _watchdog?.Dispose(); } catch (Exception) { /* best effort */ }
            _watchdog = null;
            if (wasRunning) WriteHeartbeat(clean: true, force: true);   // a clean stop of a started engine only
            _logger.LogInformation("Alert evaluation engine stopped");
        }

        /// <summary>After each tick: stamp it, write the heartbeat at most once a minute, and say when checks resume.</summary>
        private void CompleteTick()
        {
            _lastTickCompletedUtc = Now;
            System.Threading.Interlocked.Increment(ref _ticksCompleted);
            WriteHeartbeat(clean: false, force: false);
            if (_stallNotified)
            {
                _stallNotified = false;
                _logger.LogInformation("Alert checks resumed on {Machine}", Environment.MachineName);
            }
        }

        /// <summary>Best effort: a failed write logs Debug. Written to a temp file, then moved into place.</summary>
        private void WriteHeartbeat(bool clean, bool force)
        {
            var now = Now;
            if (!force && now - _lastHeartbeatWrittenUtc < TimeSpan.FromSeconds(60)) return;
            try
            {
                var path = HeartbeatPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new EngineHeartbeat
                {
                    LastTickUtc = _lastTickCompletedUtc.ToString("o", CultureInfo.InvariantCulture),
                    CleanStop = clean,
                }));
                AtomicFileMover.MoveOverTarget(tmp, path);
                _lastHeartbeatWrittenUtc = now;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not write the alert engine heartbeat");
            }
        }

        /// <summary>At start: an unclean gap longer than <see cref="GapWorthNotifying"/> since this host's last finished
        /// tick is notified once, naming both times.</summary>
        private void CheckForUncleanGap()
        {
            try
            {
                var path = HeartbeatPath;
                if (!File.Exists(path)) return;
                var beat = JsonSerializer.Deserialize<EngineHeartbeat>(File.ReadAllText(path));
                if (beat == null || beat.CleanStop) return;
                if (!DateTime.TryParse(beat.LastTickUtc, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last)) return;
                var now = Now;
                if (now - last <= GapWorthNotifying) return;
                NotifyEngineHealth("SQLTriage alert checks were not running",
                    $"No alert was evaluated on {Environment.MachineName} from {last:u} to {now:u} ({Pretty(now - last)}). Anything that went wrong in that time was not detected.");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read the alert engine heartbeat");
            }
        }

        /// <summary>The watchdog: once per stall, while running and allowed to run.</summary>
        private void CheckStall()
        {
            if (!_isRunning || _stallNotified) return;
            if (!AlertEngineGate.MayRun(this, IsCommunity, _definitions)) return;
            if (Now - _lastTickCompletedUtc <= StallAfter) return;
            _stallNotified = true;
            _logger.LogError("Alert checks have stalled on {Machine}: no evaluation cycle has finished since {Since:u}",
                Environment.MachineName, _lastTickCompletedUtc);
            NotifyEngineHealth("SQLTriage alert checks have stalled",
                $"No evaluation cycle has finished on {Environment.MachineName} since {_lastTickCompletedUtc:u}. Alerts are not being checked.");
        }

        /// <summary>The engine's own health notice: a toast and a dispatch, never an alert definition. The second,
        /// non-alert caller of DispatchAndSurfaceAsync (NotifyPolicyCensusTests).</summary>
        private void NotifyEngineHealth(string title, string message)
        {
            if (!AlertEngineGate.MayRun(this, IsCommunity, _definitions)) return;
            ShowEngineToast(true, title, message, duration: 10000);
            if (_dryRun) return;
            LastEngineHealthDispatch = DispatchAndSurfaceAsync(new AlertNotification
            {
                AlertName = title,
                Metric = "sqltriage_alert_checks",
                Severity = "critical",
                InstanceName = Environment.MachineName,
                Message = message,
                TriggeredAt = DateTime.UtcNow,
                BasisKind = "",
                SendEmail = _definitions.GetGlobalDefaults().EmailNotifyingAlerts == true,
            });
        }

        /// <summary>The engine's once-a-minute watchdog tick: the stall check, then the licence notice check.</summary>
        private void WatchdogTick()
        {
            CheckStall();
            NotifyLicence();
        }

        /// <summary>The leased licence's state (LicenseService). Null in every composition that does not register it, and
        /// in the tests that build the engine without it: then <see cref="NotifyLicence"/> does nothing.</summary>
        private readonly SQLTriage.Data.Services.Licensing.ILicenceLeaseStatus? _leaseStatus;

        // The three titles are LeaseWording's (INV-L8): T-7d, hold start (= Full off for a lapse), key removed.
        internal const string LicenceEndingTitle = SQLTriage.Data.Services.Licensing.LeaseWording.AlertTitleEnding;
        internal const string LicenceKeyRemovedTitle = SQLTriage.Data.Services.Licensing.LeaseWording.AlertTitleKeyRemoved;
        internal const string LicenceHoldTitle = SQLTriage.Data.Services.Licensing.LeaseWording.AlertTitleHold;

        internal void NotifyLicenceForTests() => NotifyLicence();

        /// <summary>
        /// INV (lane licence-leases-and-revocation, stage 2 C; semantics per the owner ruling in fix brief v3): each of three
        /// transitions of a LEASED licence sends ONE notice through the configured alert channels, once per transition,
        /// across restarts, from the ONE host that runs alerts: (1) ending soon, from LeaseGate.EndingSoonWindow before
        /// notAfterUtc ("warning", LeaseWording.EndingSoon); (2) the hold start, which for a lapse IS the stop (Full off)
        /// ("critical", LapseHold or ClockJumpHold); (3) the key removed, at the wipe ("critical", LeaseWording.Revoked).
        /// For a revocation Full off and the key removal coincide, so (3) is sent and there is no hold notice. The key
        /// removed notice is keyed by the store's wipe record (INV-L12), so a restart before this tick still sends it once.
        /// Gated by AlertEngineGate.MayRun (a deferred desktop and a community build with the
        /// switch off say nothing) and, like <see cref="NotifyEngineHealth"/>, NOT by globalDefaults.Enabled: a notice
        /// about losing the key outranks "alerts off". Once-only comes from ILicenceLeaseStatus.TryClaimNotice, claimed
        /// only when the notice is about to be sent. No history row, no LogAlertFired line. The fourth non-alert caller of
        /// DispatchAndSurfaceAsync (NotifyPolicyCensusTests.Item3_TheDispatchChainAndBothDecisions). Guard: LicenceNoticeTests.
        /// </summary>
        private void NotifyLicence()
        {
            try
            {
                var status = _leaseStatus;
                if (status is null) return;
                if (!AlertEngineGate.MayRun(this, IsCommunity, _definitions)) return;
                if (_dryRun) return;
                if (status.Current is not { } s) return;
                var now = status.EffectiveNowUtc;

                SQLTriage.Data.Services.Licensing.LicenceNoticePhase phase;
                DateTime key;
                string title, severity, message;
                if (s.KeyRemoved)
                {
                    (phase, key, title, severity, message) = (SQLTriage.Data.Services.Licensing.LicenceNoticePhase.Stopped, s.KeyRemovedUtc ?? s.NotAfterUtc,
                        LicenceKeyRemovedTitle, "critical", SQLTriage.Data.Services.Licensing.LeaseWording.Revoked);
                }
                else if (s.HoldStartedUtc is { } started)
                {
                    (phase, key, title, severity, message) = (SQLTriage.Data.Services.Licensing.LicenceNoticePhase.HoldStarted, started,
                        LicenceHoldTitle, "critical",
                        s.JumpSeen ? SQLTriage.Data.Services.Licensing.LeaseWording.ClockJumpHold : SQLTriage.Data.Services.Licensing.LeaseWording.LapseHold);
                }
                else if (now >= s.NotAfterUtc - SQLTriage.Data.Services.Licensing.LeaseGate.EndingSoonWindow && now < s.StopsUtc)
                {
                    (phase, key, title, severity, message) = (SQLTriage.Data.Services.Licensing.LicenceNoticePhase.EndingSoon, s.NotAfterUtc,
                        LicenceEndingTitle, "warning", SQLTriage.Data.Services.Licensing.LeaseWording.EndingSoon(s.NotAfterUtc, s.StopsUtc));
                }
                else return;

                if (!status.TryClaimNotice(s.LicenseId, phase, key)) return;
                ShowEngineToast(severity == "critical", title, message, duration: 10000);
                LastLicenceDispatch = DispatchAndSurfaceAsync(new AlertNotification
                {
                    AlertName = title,
                    Metric = "sqltriage_licence_lease",
                    Severity = severity,
                    InstanceName = Environment.MachineName,
                    Message = message,
                    TriggeredAt = DateTime.UtcNow,
                    BasisKind = "",
                    SendEmail = _definitions.GetGlobalDefaults().EmailNotifyingAlerts == true,
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The licence notice check failed; it runs again on the next watchdog tick");
            }
        }

        /// <summary>The last licence-notice dispatch, kept so a test can await it (production discards it).</summary>
        internal Task<IReadOnlyList<ChannelDispatchResult>> LastLicenceDispatch { get; private set; }
            = Task.FromResult<IReadOnlyList<ChannelDispatchResult>>(Array.Empty<ChannelDispatchResult>());

        /// <summary>The last engine-health dispatch, kept so a test can await it (production discards it).</summary>
        internal Task<IReadOnlyList<ChannelDispatchResult>> LastEngineHealthDispatch { get; private set; }
            = Task.FromResult<IReadOnlyList<ChannelDispatchResult>>(Array.Empty<ChannelDispatchResult>());

        private static string Pretty(TimeSpan t)
            => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, (int)t.TotalMinutes)} min";

        private sealed class EngineHeartbeat
        {
            [System.Text.Json.Serialization.JsonPropertyName("lastTickUtc")]
            public string LastTickUtc { get; set; } = "";
            [System.Text.Json.Serialization.JsonPropertyName("cleanStop")]
            public bool CleanStop { get; set; }
        }

        /// <summary>
        /// Marker for the one-shot repair below. Dated, so a later repair of the same table gets
        /// its own marker instead of being swallowed by this one.
        /// </summary>
        internal const string StrandedCumulativeMarker = "resolve-stranded-cumulative-alerts-2026-08-24";

        /// <summary>
        /// Resolves the alert-history rows a cumulative alert left behind when it was firing on a
        /// running total, exactly once per database.
        ///
        /// <para>WHY IT IS NEEDED. Purging the poisoned baselines cleans what the defect taught
        /// the software; these rows are what the defect showed the CLIENT, and nothing else can
        /// clear them. An alert leaves the active list only through the resolve branch of an
        /// evaluation cycle, and that branch is gated on removing the alert from
        /// <c>_activeStates</c> - an in-memory dictionary a restart empties. After this fix the
        /// six alerts correctly fire nothing, so they never re-enter that dictionary, so they are
        /// never removed, so ResolveAlert is never called. The Alerts page reads
        /// AlertHistoryService.GetActiveAlerts and would go on showing the old fabricated
        /// Criticals - os_paging at 98,250,865 against a threshold of 50, read out of a real
        /// install's alert-history.db on 2026-08-24 - with the numbers now known to be wrong and
        /// no path in the product that removes them.</para>
        ///
        /// <para>WHY RESOLVING ALL OF THEM IS SAFE. It runs once, before this process evaluates
        /// anything, and every row it can see was written by a build that compared a running
        /// total to a rate threshold - because that is what every build before this one did. A
        /// genuinely firing alert cannot be among them: the first honest measurement of these six
        /// happens after this returns.</para>
        ///
        /// <para>The loop re-reads rather than paging: resolving removes rows from the active
        /// set, so each pass makes progress. The pass ceiling is a guard against a resolve that
        /// silently does nothing, not an expected count.</para>
        ///
        /// <para>K14 (ruling T3-R11, lane antigravity-waves-1-7-land; census
        /// CappedHistoryReadCensusTests). GetActiveAlerts is a CAPPED read, newest first, and the
        /// stranded rows are the OLD ones: on a store holding more active rows than the cap, a cut
        /// list can hold none of them, the loop would stop at "nothing stranded", and the marker
        /// is already claimed, so they would stay on the client's screen for good. So a read that
        /// came back cut (<c>CappedRows.NoteOf</c>) is read again past the cap
        /// (<c>GetAllActiveAlerts</c>) wherever the list decides what is resolved or counted.
        /// Guard: AlertCumulativeRateTests.Stranded_rows_older_than_the_newest_thousand_active_rows_are_still_resolved.</para>
        /// </summary>
        internal async Task<int> ResolveStrandedCumulativeAlertsAsync()
        {
            try
            {
                if (_dryRun) return 0;

                var cumulative = new HashSet<string>(
                    _definitions.GetAllAlerts().Where(a => a.IsCumulativeCounter).Select(a => a.Id),
                    StringComparer.OrdinalIgnoreCase);
                if (cumulative.Count == 0) return 0;

                if (!await _cache.TryClaimSchemaMarkerAsync(StrandedCumulativeMarker)) return 0;

                // alerts-r1-14: count DISTINCT pairs actually cleared, not once-per-row-per-pass.
                // The old loop incremented `resolved` on every row of every pass, so if ResolveAlert
                // silently failed to clear a row (it swallows its own exception and returns void) the
                // same rows were recounted up to 20 times — six stranded rows logged as resolved=120
                // with the table unchanged. Track every pair seen, stop the moment a pass makes no
                // progress, and report only the pairs that are genuinely no longer stranded.
                static string StrandedKey(string alertId, string serverName) => StateKey(alertId, serverName);
                var everStranded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (var pass = 0; pass < 20; pass++)
                {
                    var activeRead = _history.GetActiveAlerts();
                    // K14 (T3-R11): a cut list can miss the stranded rows, which are the oldest; read past the cap.
                    if (!activeRead.CouldNotRead && CappedRows.NoteOf(activeRead.Value) != null) activeRead = _history.GetAllActiveAlerts();
                    if (activeRead.CouldNotRead)
                    {
                        _logger.LogWarning("Skipping stranded cumulative alert check: {Note}", activeRead.NoteText);
                        return 0;
                    }
                    var stranded = activeRead.Value
                        .Where(r => cumulative.Contains(r.AlertId))
                        .Select(r => (r.AlertId, r.ServerName))
                        .Distinct()
                        .ToList();
                    if (stranded.Count == 0) break;

                    foreach (var (alertId, serverName) in stranded)
                    {
                        everStranded.Add(StrandedKey(alertId, serverName));
                        HistoryResolve(alertId, serverName);
                    }

                    // If a full pass of resolves did not shrink the stranded set, ResolveAlert is not
                    // clearing these rows — stop rather than spin 20 times recounting the same ones.
                    // K14 exempt from reading past the cap (CappedHistoryReadCensusTests): this list only decides whether to stop early; a cut list can undercount what remains, which runs one more pass, and cannot change what resolves.
                    var afterPassRead = _history.GetActiveAlerts();
                    if (afterPassRead.CouldNotRead) break;
                    var remainingAfterPass = afterPassRead.Value
                        .Count(r => cumulative.Contains(r.AlertId)
                                    && stranded.Any(s => s.AlertId == r.AlertId && s.ServerName == r.ServerName));
                    if (remainingAfterPass >= stranded.Count) break;
                }

                var stillStrandedRead = _history.GetActiveAlerts();
                // K14 (T3-R11): a cut list would hide a row that is still stranded and count it as resolved; read past the cap.
                if (!stillStrandedRead.CouldNotRead && CappedRows.NoteOf(stillStrandedRead.Value) != null) stillStrandedRead = _history.GetAllActiveAlerts();
                if (stillStrandedRead.CouldNotRead)
                {
                    _logger.LogWarning("Could not confirm stranded cumulative alerts were cleared: {Note}", stillStrandedRead.NoteText);
                    return 0;
                }
                var stillStranded = stillStrandedRead.Value
                    .Where(r => cumulative.Contains(r.AlertId))
                    .Select(r => StrandedKey(r.AlertId, r.ServerName))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var resolved = everStranded.Count(k => !stillStranded.Contains(k));

                if (resolved > 0)
                    _logger.LogInformation(
                        "Resolved {N} unresolved alert(s) that were firing on a raw counter total rather than a rate. Their values were never the quantity the alert is named for, so they are cleared once here; from now on these alerts measure the difference between two samples",
                        resolved);

                return resolved;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not resolve the stranded cumulative alerts");
                return 0;
            }
        }

        // ── Lane desktop-defers-to-service (INV-DS2, F5, A1) ───────────────────────────────────────────────────────
        // AlertEngineGate calls OnDeferred/OnResumed when this window's decision flips. They only set flags, because
        // the gate can be called from any thread (Start, the watchdog); EvaluateAllAsync applies them under
        // _evaluationLock, which is the lock _rehydrated and the per-server collections are kept under.
        private volatile bool _deferredToHost;
        private volatile bool _deferClearPending;
        private volatile bool _resumePending;
        private volatile List<AlertState>? _deferredSnapshot;
        private HashSet<long>? _toastedServiceRows;   // under _evaluationLock

        /// <summary>The engine's cycle length (F1).</summary>
        internal int BaseTickSeconds => _baseTickSeconds;

        /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
        public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(_baseTickSeconds);

        /// <summary>AlertEvaluation:BaseTickSeconds as the engine runs it: 0 or less, or not a number, reads as the default.
        /// The constructor and the collection report read it here (gate G-3).</summary>
        internal static TimeSpan ConfiguredBaseTick(IConfiguration? configuration)
        {
            var baseTickSeconds = ConfigInt.Read(configuration, "AlertEvaluation:BaseTickSeconds", DefaultBaseTickSeconds);
            return TimeSpan.FromSeconds(baseTickSeconds <= 0 ? DefaultBaseTickSeconds : baseTickSeconds);
        }

        /// <summary>True while this window stands by for this install's headless host.</summary>
        internal bool DeferredToHost => _deferredToHost;

        /// <summary>F5. Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine, DesktopDefersHandBackTests.</summary>
        public void OnDeferred()
        {
            _deferClearPending = true;
            _deferredToHost = true;
        }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed()
        {
            _deferredToHost = false;
            _deferredSnapshot = null;
            _resumePending = true;
        }

        /// <summary>
        /// One tick while the service runs alert checks (under _evaluationLock). First time: forget every per-(alert,
        /// server) collection (found by the same attribute AlertStampKeyCensusTests.KeyedCollections reads), so nothing
        /// measured before the deferral is shown or acted on. Every time: show the service's open episodes from the shared
        /// history and its evaluation failures from the shared eval-failures.json, and pop up each NEW episode the service
        /// recorded (A1, through <see cref="ShowEngineToast"/> only, skipping a withheld one). Reaches no server.
        /// </summary>
        private void RunDeferredTick()
        {
            if (_deferClearPending)
            {
                _deferClearPending = false;
                ClearPerAlertServerState();
                _toastedServiceRows = null;
            }

            List<AlertHistoryService.OpenEpisode> rows;
            try { rows = _history.GetOpenEpisodes(); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read the service's open alert episodes from the alert history");
                return;
            }
            var now = DateTime.UtcNow;
            _deferredSnapshot = rows.Select(r => StateFromOpenEpisode(r, r.AlertId, r.AlertName, now))
                .OrderByDescending(s => s.LastTriggered).ToList();

            // The service's on-disk mirror; nothing here marks the store dirty, so nothing is written. Round A3-5: the set
            // is replaced only after a read that succeeded. A missing name (the service is mid-replace) or an unreadable
            // file keeps the failures already shown for this tick (the invariant is at TryReadPersistedFailures).
            ReplaceEvalFailuresFromStore();

            ToastServiceRecordedAlerts(rows);
            OnAlertsChanged?.Invoke();
        }

        /// <summary>A1 (Adrian 2026-10-07): the desktop pops up each NEW episode the service records, once. Rows already open
        /// at the first deferred tick are seeded, not shown (no storm). A row the service has not decided yet (no delivery
        /// stamp) is looked at again next tick; a withheld row is never shown.</summary>
        private void ToastServiceRecordedAlerts(List<AlertHistoryService.OpenEpisode> rows)
        {
            if (_toastedServiceRows == null)
            {
                _toastedServiceRows = new HashSet<long>(rows.Select(r => r.Id));
                return;
            }
            foreach (var r in rows.OrderBy(r => r.Id))
            {
                if (_toastedServiceRows.Contains(r.Id)) continue;
                if (r.LastNotifiedUtc == null && !r.NotifyWithheld) continue;
                _toastedServiceRows.Add(r.Id);
                if (r.NotifyWithheld) continue;
                if (!string.Equals(r.Status, nameof(AlertStatus.Active), StringComparison.OrdinalIgnoreCase)) continue;
                ShowEngineToast(false, $"{r.AlertName} — {r.ServerName}", r.Message,   // voice-lint:allow the engine's own firing toast title
                    critical: r.Severity == "Critical", duration: 6000);
            }
            _toastedServiceRows.IntersectWith(rows.Select(r => r.Id));
        }

        /// <summary>F5, under _evaluationLock: back from standing by. Reload what the service changed while this window
        /// stood by: the evaluation failures, and the open episodes (the rehydration latch reset, so INV-RR1 runs again and
        /// a pair the service left open takes the re-fire branch, not a new-episode send).</summary>
        private void ApplyResumeIfPending()
        {
            if (!_resumePending) return;
            _resumePending = false;
            _toastedServiceRows = null;
            // Round A3-5: ClearPerAlertServerState clears _evalFailures with every other per-(alert, server) collection.
            // The failures come back from the store when it reads; when it does not (a missing name, an unreadable file)
            // the set this window held is put back, so a failure is never dropped on a read that told us nothing.
            var failuresHeld = _evalFailures.ToArray();
            ClearPerAlertServerState();
            if (!ReplaceEvalFailuresFromStore())
                foreach (var kv in failuresHeld) _evalFailures[kv.Key] = kv.Value;
            _rehydrated = false;
            _logger.LogInformation("Alert checks resume in this window: the SQLTriage service of this install no longer runs them");
        }

        /// <summary>Clears every field marked <see cref="AlertKeyScopeKind.PerAlertServer"/>, found by reflection on the
        /// attribute, so a collection added later is cleared without anyone remembering this method.</summary>
        private void ClearPerAlertServerState()
        {
            foreach (var f in typeof(AlertEvaluationService).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
            {
                var scope = (AlertKeyScopeAttribute?)Attribute.GetCustomAttribute(f, typeof(AlertKeyScopeAttribute));
                if (scope?.Kind != AlertKeyScopeKind.PerAlertServer) continue;
                if (f.GetValue(this) is System.Collections.IDictionary d) d.Clear();
            }
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            // Before the first tick, never after: a cycle that runs first could fire one of these
            // alerts honestly, and the repair would then clear a real alert.
            await ResolveStrandedCumulativeAlertsAsync();

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_baseTickSeconds));
            while (await timer.WaitForNextTickAsync(ct))
            {
                var tickStart = DateTime.UtcNow;
                try
                {
                    await EvaluateAllAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                // K5: a cancel that arrives in another shape is still the cancel. The loop stops only when its OWN token
                // is cancelled: an inner timeout or another caller's cancel must never end alert evaluation for good.
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) break; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Alert evaluation cycle failed");
                }
                CompleteTick();
                var elapsed = DateTime.UtcNow - tickStart;
                if (elapsed.TotalSeconds > _baseTickSeconds)
                    _logger.LogWarning("[ALERT] Evaluation tick overran interval ({ElapsedMs}ms > {IntervalS}s); next tick dropped",
                        (int)elapsed.TotalMilliseconds, _baseTickSeconds);
            }
        }

        /// <summary>
        /// Run a single evaluation cycle across all enabled alerts and all enabled servers.
        /// </summary>
        [AlertKeyScopeMix("The cycle legitimately holds both clocks: it reads the PER-ALERT due "
            + "clock to decide which alerts to run, and separately walks PER-SERVER _activeStates "
            + "to auto-acknowledge stale ones. The two never judge each other - no _activeStates "
            + "entry's fate is decided here from _lastDueCheck. That judgement lives in "
            + "ResolveCleared, which reads the per-server measurement clock only.")]
        public async Task EvaluateAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _evaluationLock.WaitAsync(0, cancellationToken)) return; // skip if already running

            try
            {
                // The cycle the alert query budget's retry allowance is measured from, and its token (lane
                // alerts-blind-under-load, brief R2 / critic C7 and C14). Under _evaluationLock: one cycle at a time.
                _cycleStartedUtc = DateTime.UtcNow;
                _cycleToken = cancellationToken;

                _definitions.RefreshGlobalDefaultsIfChanged();   // E17a: the other host's switch, no restart needed
                var globalDefaults = _definitions.GetGlobalDefaults();
                if (!globalDefaults.Enabled) return;
                if (!AlertEngineGate.MayRun(this, IsCommunity, globalDefaults))   // INV-N1: community off until opted in
                {
                    // INV-DS2: this install's headless host runs alert checks. Show what it records, reach no server.
                    if (_deferredToHost) RunDeferredTick();
                    return;
                }
                ApplyResumeIfPending();   // F5: back from standing by, so reload before anything is measured
                HostRole.StampLiveTick(this);   // F1, S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)

                var alerts = _definitions.GetEnabledAlerts();
                var serverConnections = _connections.GetEnabledConnections();
                // no-server-idle ruling: zero configured servers is an idle posture, not a fault. The
                // cycle is already a no-op here; announce the idle line once (host-agnostic safety net —
                // the shared latch keeps it to a single line) and produce no per-tick noise.
                if (serverConnections.Count == 0)
                {
                    SQLTriage.Data.NoServerIdleNotice.AnnounceOnce(_logger);
                    return;
                }
                if (alerts.Count == 0) return;

                // lane alert-restart-refire (INV-RR1): continue the episodes the last engine left open, ONCE per
                // engine instance. HERE and nowhere else: past the Enabled, MayRun (INV-N1, and the per-tick switch
                // re-read above), no-server and no-alert returns, so a community engine with the switch off reads
                // nothing and a damaged empty configuration reloads nothing; under _evaluationLock, so a manual run
                // cannot race it; after LoopAsync's stranded repair; and BEFORE the prune and the first measurement,
                // so a reloaded pair takes the re-fire branch (no new-episode send) instead of the new one.
                // Guards: AlertRestartRefireTests (T1, T12).
                RehydrateOpenEpisodes(alerts, serverConnections);

                // eval-failure-visible: prune durable failures whose alert or server has left the
                // enabled set. Such a record can never see a fresh success to clear it (nothing
                // evaluates it any more), so without this it would linger on the panel forever; clearing
                // it here audits one recovery, the honest close for "no longer monitored". Runs only past
                // the two guards above, so a transient empty/damaged config (which returns early) can
                // never false-prune the whole set.
                ReconcileEvaluationFailures(alerts, serverConnections);

                // alert-stamp-key-per-server fix round 2 (owner's ruling 2026-09-17): the same close
                // for every OTHER per-(alert, server) collection - the alert states themselves and the
                // clocks that judge them. Immediately after the line above, behind the same guards,
                // for the same reason. See PruneUnmonitoredAlertKeys.
                PruneUnmonitoredAlertKeys(alerts, serverConnections);

                var now = DateTime.UtcNow;

                // B0-1: a retention or auto-acknowledge value outside its range (a hand edit, an older build that saved
                // an emptied box as 0) SKIPS that action this cycle, with one Warning per distinct value. 0 would purge
                // or acknowledge every alert. Never clamped: a guessed value must not delete or acknowledge anything.
                // Ranges: AlertGlobalRanges. Guard: AlertGlobalRangeEngineTests.
                var retentionOk = DestructiveSettingInRange(_warnedRetention, globalDefaults.RetentionDays,
                    AlertGlobalRanges.RetentionMin, AlertGlobalRanges.RetentionMax, RetentionOutOfRangeWarning);
                var autoAckOk = DestructiveSettingInRange(_warnedAutoAcknowledge, globalDefaults.AutoAcknowledgeHours,
                    AlertGlobalRanges.AutoAcknowledgeMin, AlertGlobalRanges.AutoAcknowledgeMax, AutoAcknowledgeOutOfRangeWarning);

                // Enforce retention policy from global defaults
                if (retentionOk) HistoryEnforceRetention(globalDefaults.RetentionDays);

                // Auto-acknowledge stale alerts
                var autoAcked = autoAckOk ? HistoryAutoAcknowledge(globalDefaults.AutoAcknowledgeHours) : 0;
                if (autoAcked > 0)
                {
                    _logger.LogInformation("Auto-acknowledged {Count} stale alerts", autoAcked);
                    // Also update in-memory states
                    foreach (var state in _activeStates.Values.Where(s => s.Status == AlertStatus.Active
                        && (now - s.FirstTriggered).TotalHours >= globalDefaults.AutoAcknowledgeHours))
                    {
                        state.Status = AlertStatus.Acknowledged;
                        state.AcknowledgedAt = now;
                    }
                }

                // Check operational/maintenance windows once per cycle
                var windows = _channels.GetAlertWindows();

                // Evaluate each alert that is due. The per-alert work is COLLECTED here and run
                // below with a bounded degree of parallelism: the due checks, the window checks and
                // the _lastDueCheck stamp stay strictly sequential and in catalogue order, and
                // only the querying overlaps. See DefaultMaxConcurrentAlerts for the measurement
                // that made this necessary.
                var dueAlerts = new List<Func<Task>>();
                var dueStandard = new List<AlertDefinition>();   // lane bundle-alert-round-trips: the batch groups meet among these
                // Part G, brief 4.3 (C1-05, C1-07, C2-16): this cycle's own-impact skips, StateKey(alert, server), decided ONCE
                // per pair below, in the sequential part of the loop, and only READ by the fan-out and the batch filter. A
                // HashSet, never a Dictionary, so AlertStampKeyCensusTests does not enumerate it.
                var ownImpactSkips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var alert in alerts)
                {
                    // Enforce minimum 300s for log-scan alert types (xp_readerrorlog is expensive)
                    var effectiveFrequency = EffectiveFrequencySeconds(alert);
                    // The once-per-process clamp warning. TryAdd both tests and sets the flag in
                    // one atomic step, in a collection of its own - it used to be a "__logwarn__"
                    // key inside the freshness dictionary, which put two key grammars in one
                    // keyspace and made any re-key of the stamps orphan this sentinel.
                    if (effectiveFrequency != alert.FrequencySeconds
                        && _frequencyClampWarned.TryAdd(alert.Id, 0))
                    {
                        _logger.LogWarning("Alert '{AlertId}' FrequencySeconds ({Stored}s) is below log-scan minimum; effective frequency clamped to {Min}s",
                            alert.Id, alert.FrequencySeconds, LogScanMinFrequencySeconds);
                    }

                    // Skip if not due yet based on frequency. PER ALERT on purpose: the due
                    // decision is taken once, here, before the alert fans out across its servers.
                    // This clock says "is it time to ask again"; it says NOTHING about whether any
                    // particular server answered, and nothing may read it as if it did.
                    var dueKey = alert.Id;
                    if (_lastDueCheck.TryGetValue(dueKey, out var lastDue)
                        && (now - lastDue).TotalSeconds < effectiveFrequency)
                    {
                        // pair-exit-exempt: NotDue (the cycle did not mean to evaluate this alert's pairs; AlertPairExitCensusTests)
                        continue;
                    }

                    // Suppress based on operational / maintenance windows
                    if (!windows.ShouldFire(alert.AlwaysAlert))
                    {
                        _logger.LogDebug("Alert '{AlertId}' suppressed by window config (maintenance={M}, operational={O}, alwaysAlert={A})",
                            alert.Id, windows.IsMaintenanceActive, windows.OperationalWindow.IsActive(), alert.AlwaysAlert);
                        // pair-exit-exempt: MaintenanceWindow (suppressed by configuration, not meant to run; AlertPairExitCensusTests)
                        continue;
                    }

                    // Route special query modes to dedicated handlers
                    var isSpecial = IsRoutedToBuiltInHandler(alert);

                    RecordEvaluationAttempt(dueKey, now);
                    if (!isSpecial) dueStandard.Add(alert);

                    // Part G, brief 4.3: which of this alert's pairs the own-impact slow-down skips this cycle. No exit here
                    // (AlertPairExitCensusTests enumerates this loop); the ONE new exit is the fan-out's OwnImpactSlowed.
                    if (_ownImpact != null && !isSpecial)
                        DecideOwnImpactSkips(alert, serverConnections, now, ownImpactSkips);

                    var due = alert;    // captured per iteration, not by reference to the loop
                    dueAlerts.Add(async () =>
                    {
                        // Run against each server. This half is unchanged: one alert still fans out
                        // across its servers and waits for all of them.
                        var tasks = new List<Task>();
                        foreach (var conn in serverConnections)
                        {
                            foreach (var serverName in conn.GetServerList())
                            {
                                // The breaker skips a server in back-off for every alert EXCEPT one whose measurement
                                // IS reachability (MeasuresReachability): that alert is how a dead server is reported,
                                // so the breaker must never be what keeps it from looking. Guard:
                                // InstanceUnreachableBreakerBypassTests. A skipped pair still leaves a failure record
                                // (lane bundle-alerts-small M2), so its tile reads Unknown, not a stale Ok.
                                if (_breaker != null && !MeasuresReachability(due) && !_breaker.ShouldAttempt(serverName))
                                {
                                    RecordPairNotEvaluated(due, serverName, orchestratorResult: null, cancellationToken);
                                    continue;
                                }
                                // Part G, brief 4.3: a slowable pair on a server over SQLTriage's own-impact ceiling, whose last
                                // answer was taken in a slowed hour and that has not been skipped since. It records nothing: its
                                // last answer is under two due intervals old, inside ShouldAutoResolveAsCleared's three periods.
                                if (ownImpactSkips.Contains(StateKey(due.Id, serverName)))
                                {
                                    // pair-exit-exempt: OwnImpactSlowed (the server is over SQLTriage's own-impact ceiling and the pair is slowable; AlertPairExitCensusTests)
                                    continue;
                                }
                                tasks.Add(isSpecial
                                    ? ThrottledSpecialEvaluateAsync(due, conn, serverName, globalDefaults, cancellationToken)
                                    : ThrottledEvaluateAsync(due, conn, serverName, globalDefaults, cancellationToken));
                            }
                        }

                        await Task.WhenAll(tasks);
                    });
                }

                // lane bundle-alert-round-trips (member B, brief B-2): this cycle's shared-DMV batches, built from the
                // standard alerts due on it and discarded in the finally below. Null when no group has two due members.
                _cycleBatches = AlertBatchCycle.For(dueStandard);
                _cycleOwnImpactSkips = ownImpactSkips;   // C1-07: TakeBatchedAnswerAsync leaves a skipped member out of its batch

                await RunBoundedAsync(dueAlerts, _maxConcurrentAlerts, cancellationToken);

                // Resolve alerts that are no longer triggering
                ResolveCleared();

                OnAlertsChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                // Shutdown, not a defect. LoopAsync catches this to break out of its timer loop;
                // folding it into the LogError below would announce a false failure on every stop
                // and keep the loop spinning through it.
                throw;
            }
            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, cancellationToken)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, cancellationToken); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Alert evaluation cycle failed");
            }
            finally
            {
                // The coalescing point (eval-failures-store-replace-fails, 2026-09-10). Every deferred
                // metadata refresh from this cycle goes out here as ONE write. In the finally, so a
                // cycle that threw still persists what it learned before it threw.
                FlushFailureStore();
                _cycleStartedUtc = null;
                _cycleToken = default;
                _cycleBatches = null;
                _cycleOwnImpactSkips = null;
                _evaluationLock.Release();
            }
        }

        /// <summary>
        /// Runs every unit of work, at most <paramref name="maxConcurrent"/> of them at a time, and
        /// completes when all have. The scheduler the alert cycle uses across alerts; internal so a
        /// test can MEASURE it (InternalsVisibleTo SQLTriage.Tests) rather than assert it by reading.
        ///
        /// <para>The bound is real and not decorative: the work here opens SQL connections, so
        /// "run them all at once" would multiply a client's concurrent query count by the number of
        /// due alerts. Peak concurrency is asserted, not just wall-clock time, by
        /// <c>AlertCycleConcurrencyTests</c>.</para>
        /// </summary>
        internal static async Task RunBoundedAsync(
            IReadOnlyList<Func<Task>> work, int maxConcurrent, CancellationToken cancellationToken = default)
        {
            if (work is null || work.Count == 0) return;
            if (maxConcurrent <= 0) maxConcurrent = 1;

            using var slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
            var running = new List<Task>(work.Count);

            foreach (var unit in work)
            {
                running.Add(RunOneAsync(unit));
            }

            await Task.WhenAll(running);

            async Task RunOneAsync(Func<Task> unit)
            {
                await slots.WaitAsync(cancellationToken);
                try
                {
                    await unit();
                }
                finally
                {
                    slots.Release();
                }
            }
        }

        /// <summary>Runs one standard alert evaluation through the orchestrator and applies what it
        /// learned about the server to the circuit breaker. Internal rather than private so a test can
        /// drive the whole path — wrapper, evaluation, exception handling, breaker — against a real
        /// unreachable endpoint (InternalsVisibleTo SQLTriage.Tests).</summary>
        internal async Task ThrottledEvaluateAsync(
            AlertDefinition alert,
            ServerConnection connection,
            string serverName,
            AlertGlobalDefaults globalDefaults,
            CancellationToken cancellationToken)
        {
            // Per-attempt sink. EvaluateAlertOnServerAsync writes into it what it actually observed
            // about the SERVER; see ServerReachabilityProbe for why result.Success cannot tell us.
            var reach = new ServerReachabilityProbe();

            var result = await _orchestrator.EnqueueAsync(new QueryRequest
            {
                QueryId = $"alert:{alert.Id}:{serverName}",
                Work = async _ => await EvaluateAlertOnServerAsync(alert, connection, serverName, globalDefaults, reach),
                CancellationToken = cancellationToken
            }, QueryPriority.P1_Alert, cancellationToken);

            if (!result.Success)
            {
                RecordPairNotEvaluated(alert, serverName, result, cancellationToken);
                return;
            }

            ApplyBreakerOutcome(_breaker, serverName, reach);
        }

        /// <summary>
        /// What one evaluation attempt learned about the SERVER, as opposed to what it learned about
        /// the orchestrator. Written by the evaluation, read by the throttling wrapper.
        ///
        /// <para><b>The defect this exists to fix (2026-08-01).</b> The wrappers used to call
        /// <c>_breaker.RecordSuccess(serverName)</c> whenever <c>result.Success</c> was true. That flag
        /// answers "did the work delegate throw", not "did we reach SQL Server" — and the delegate never
        /// throws, because every evaluation path catches its own <see cref="SqlException"/>, logs it and
        /// returns (deliberately: the recorded failure is what makes AlertsNoc render Unknown instead of
        /// a clean Ok). So polling a DEAD server reported success, ConsecutiveFailures reset to 0, and
        /// the circuit closed on the very next tick. The live log shows 143 "circuit OPENED" and 143
        /// "circuit CLOSED", perfectly paired: ConnectionHealthService — which sees real failures —
        /// opened the breaker, and the alert loop immediately closed it again. Two subsystems sharing
        /// one breaker with contradictory definitions of success. The breaker consequently never
        /// suppressed the expensive path, so a dead server burned a full login timeout on every tick.</para>
        ///
        /// <para><b><see cref="ServerReachability.Undetermined"/> is a first-class state, not a
        /// synonym for success.</b> An attempt that was skipped (alert not supported on Azure SQL) or
        /// that failed for a reason which is not the server's fault says nothing about reachability,
        /// and must leave the breaker exactly as it found it. Recording success there would be the same
        /// false-signal bug in a smaller costume; recording failure there would suppress polling of a
        /// perfectly healthy server because of a defect in our own alert logic.</para>
        /// </summary>
        internal enum ServerReachability
        {
            /// <summary>Nothing was learned about the server this attempt. Leave the breaker alone.</summary>
            Undetermined = 0,
            /// <summary>A query completed against the server — it is up and answering.</summary>
            Reached,
            /// <summary>The connection or query failed at the SQL layer — treat as a real failure.</summary>
            Unreachable
        }

        /// <summary>
        /// The per-attempt sink. <b>It has no public setter, deliberately (invariant B,
        /// 2026-09-19).</b> The only ways to write it are <see cref="MarkReached"/> and
        /// <see cref="MarkFailed"/>, so the compiler enumerates every writer, and a failure cannot
        /// be recorded without the exception that caused it. The defect this closes: the SQL catch
        /// in EvaluateAlertOnServerAsync wrote <c>Unreachable</c> for EVERY SqlException, so a
        /// permission refusal from a healthy server fed the breaker like a dead one, and
        /// <see cref="ApplyBreakerOutcome"/> saw only the enum, with no exception in scope to ask
        /// about. The cause now travels with the verdict, and the verdict is
        /// <see cref="ServerAnswerClassifier"/>'s.
        /// </summary>
        internal sealed class ServerReachabilityProbe
        {
            public ServerReachability Reachability { get; private set; } = ServerReachability.Undetermined;

            /// <summary>The exception behind the last <see cref="MarkFailed"/>; null otherwise.</summary>
            public Exception? Cause { get; private set; }

            /// <summary>INV-R11b (ledger row 11): true once the standard query holds an OPEN connection, so an
            /// error after this point is one the server raised while running our statement.</summary>
            public bool ConnectionOpened { get; private set; }

            /// <summary>Called by ExecuteAlertQueryAsync straight after the rent returns an open connection (and
            /// in the test seam's arm, which stands for a command on an open connection). Never before the rent:
            /// AlertQueryConnectionPhaseCensusTests.MarkConnectionOpened_followsTheRent.</summary>
            public void MarkConnectionOpened() => ConnectionOpened = true;

            /// <summary>A query completed against the server.</summary>
            public void MarkReached()
            {
                Reachability = ServerReachability.Reached;
                Cause = null;
            }

            /// <summary>The attempt against the server ended in <paramref name="cause"/>. The shared
            /// classifier decides what that means: a server that ANSWERED with a refusal or a
            /// user-defined error is Reached (it is up), anything else is Unreachable.</summary>
            public void MarkFailed(Exception cause)
            {
                Cause = cause;
                Reachability = ServerAnswerClassifier.ServerAnswered(cause, ConnectionOpened)
                    ? ServerReachability.Reached
                    : ServerReachability.Unreachable;
            }
        }

        /// <summary>Applies one attempt's observed reachability to the shared circuit breaker, WITH the
        /// exception that produced it (invariant B, 2026-09-19): the enum alone cannot tell a refusal
        /// from a dead server, so the probe carries its cause and the breaker's own classifier reads it.
        /// Internal test seam (InternalsVisibleTo SQLTriage.Tests).</summary>
        internal static void ApplyBreakerOutcome(
            ServerCircuitBreakerService? breaker, string serverName, ServerReachabilityProbe reach)
        {
            if (breaker == null) return;
            switch (reach.Reachability)
            {
                case ServerReachability.Reached:
                    breaker.RecordSuccess(serverName);
                    break;
                case ServerReachability.Unreachable:
                    // MarkFailed is the only way to reach Unreachable, and it always sets the cause.
                    breaker.RecordFailure(serverName, reach.Cause
                        ?? new InvalidOperationException("Reachability was Unreachable with no cause recorded."));
                    break;
                default:
                    break; // Undetermined — say nothing rather than say something false.
            }
        }

        internal const string NoSlotReason =
            "SQLTriage was too busy to run this check this cycle: no query slot came free in time, so the server was not asked. "
            + "This is SQLTriage's own load, not a fault on the server.";

        internal const string BreakerBackOffReason =
            "Not checked this cycle: SQLTriage is giving this server a rest after repeated connection failures (circuit-breaker back-off).";

        /// <summary>
        /// THE one place a pair the cycle meant to evaluate, and could not, writes its failure record (lane
        /// bundle-alerts-small M2). <b>Invariant:</b> every (alert, server) pair the cycle meant to evaluate either
        /// measures or writes a failure record, so the NOC Unknown tile and the "cannot be evaluated" panel show it; no
        /// path drops it with only a log line. Callers: both orchestrator wrappers (<see cref="ThrottledEvaluateAsync"/>,
        /// <see cref="ThrottledSpecialEvaluateAsync"/>) and the breaker skip in the per-pair fan-out. Census from the
        /// syntax tree: AlertPairExitCensusTests (every return/continue/break in those scopes calls this, or
        /// <see cref="RecordEvaluationFailure"/>, or carries a <c>pair-exit-exempt:</c> name from its closed list).
        /// Behaviour: AlertOrchestratorFailureRecordedTests.
        /// <list type="bullet">
        /// <item><paramref name="orchestratorResult"/> null = the breaker skipped the pair. A pair with no open episode
        /// records <see cref="BreakerBackOffReason"/>; a pair that already has one keeps its real cause, prefixed once,
        /// so the panel never trades the SQL error for "back-off". One episode per pair, de-duplicated by
        /// <see cref="RecordEvaluationFailure"/> (one audit and one store write when it opens), so a long back-off does
        /// not flood.</item>
        /// <item>A slot the orchestrator never granted (<see cref="QueryResult.FailedBeforeWorkStarted"/>) records
        /// <see cref="NoSlotReason"/>, and the breaker is still left alone (invariant B-prime, in
        /// <see cref="ApplyOrchestratorFailure"/>).</item>
        /// <item>Any other orchestrator failure records the cause, worded by <see cref="DescribeEvaluationFailure"/>.</item>
        /// <item>Named exemption, Shutdown: a request cancelled by the cycle's own token. A cancellation normally throws
        /// out of <c>EnqueueAsync</c> (it never reaches here); a failure that arrives while the token is cancelled
        /// breaks the breach run and records nothing, because stopping is not a fault.</item>
        /// </list>
        /// </summary>
        internal void RecordPairNotEvaluated(AlertDefinition alert, string serverName, QueryResult? orchestratorResult,
            CancellationToken cancellationToken)
        {
            var stateKey = StateKey(alert.Id, serverName);
            if (orchestratorResult != null)
                ApplyOrchestratorFailure(_breaker, serverName, orchestratorResult);

            if (cancellationToken.IsCancellationRequested)
            {
                BreakBreachRun(stateKey);
                _logger.LogDebug("Alert {AlertId} on {Server} not evaluated: the cycle is stopping", alert.Id, LogAnon.S(serverName));
                return;
            }

            string reason;
            if (orchestratorResult == null)
            {
                reason = !_evalFailures.TryGetValue(stateKey, out var existing)
                    ? BreakerBackOffReason
                    : existing.ErrorSummary.StartsWith(BreakerBackOffReason, StringComparison.Ordinal)
                        ? existing.ErrorSummary
                        : BreakerBackOffReason + " Last error: " + existing.ErrorSummary;
            }
            else if (orchestratorResult.FailedBeforeWorkStarted)
                reason = NoSlotReason;
            else
                reason = orchestratorResult.Exception != null
                    ? DescribeEvaluationFailure(orchestratorResult.Exception)
                    : "The query orchestrator reported a failure and carried no exception.";

            if (RecordEvaluationFailure(stateKey, alert.Id, serverName, reason))
                _logger.LogError(orchestratorResult?.Exception,
                    "Alert {AlertId} can no longer be evaluated on {Server}: {Reason}. Its state reads Unknown, not Ok, until it measures again",
                    alert.Id, LogAnon.S(serverName), reason);
            else
                _logger.LogDebug(orchestratorResult?.Exception,
                    "Alert {AlertId} still cannot be evaluated on {Server}: {Reason}", alert.Id, LogAnon.S(serverName), reason);
        }

        /// <summary>
        /// What the circuit breaker learns when the query orchestrator reports a failure instead of
        /// running the evaluation to completion. <b>Invariant B-prime (2026-09-19): our own fault is
        /// not evidence about the server.</b> A concurrency slot the orchestrator could not grant
        /// (<see cref="QueryResult.FailedBeforeWorkStarted"/>, set at its origin in QueryOrchestrator)
        /// means OUR resources were exhausted and the server was never asked, so the breaker is left
        /// alone. Anything else keeps its old meaning and goes to the breaker with its cause, where
        /// the shared classifier decides. A COMMAND timeout never arrives here: it is a SqlException
        /// inside the work, caught by the evaluation and carried by the reachability probe. The two
        /// wrappers, standard and special, both reach this through RecordPairNotEvaluated; neither decides for itself.
        /// </summary>
        internal static void ApplyOrchestratorFailure(
            ServerCircuitBreakerService? breaker, string serverName, QueryResult result)
        {
            if (breaker == null || result.FailedBeforeWorkStarted) return;
            breaker.RecordFailure(serverName, result.Exception
                ?? new InvalidOperationException("The query orchestrator reported a failure and carried no exception."));
        }

        /// <summary>The special-path twin of <see cref="ThrottledEvaluateAsync"/>. Internal so a test can drive it
        /// (AlertOrchestratorFailureRecordedTests).</summary>
        internal async Task ThrottledSpecialEvaluateAsync(
            AlertDefinition alert,
            ServerConnection connection,
            string serverName,
            AlertGlobalDefaults globalDefaults,
            CancellationToken cancellationToken)
        {
            var result = await _orchestrator.EnqueueAsync(new QueryRequest
            {
                QueryId = $"alert:special:{alert.Id}:{serverName}",
                Work = async _ => await EvaluateSpecialAlertAsync(alert, connection, serverName, globalDefaults),
                CancellationToken = cancellationToken
            }, QueryPriority.P1_Alert, cancellationToken);

            if (!result.Success)
            {
                RecordPairNotEvaluated(alert, serverName, result, cancellationToken);
                return;
            }

            // No RecordSuccess here — deliberately. The special path itself records nothing: the handlers
            // convert unreachability into a VALUE rather than an error (CheckConnectivityAsync catches
            // everything and returns 1 = unreachable), so a delegate that did not throw proves nothing.
            // The connectivity handler records a SUCCESS on a completed SELECT 1 and never a FAILURE
            // (INVARIANT B, M2 of lane bundle-circuit-breaker-truth; ServerCircuitBreakerService.
            // RecordReachabilityAnswer), so it cannot extend another alert's back-off and cannot be what
            // suppresses its own polling.
        }

        /// <summary>
        /// Evaluates one non-<c>standard</c> <c>queryMode</c> alert against one server.
        /// Internal rather than private so a test can drive the fail-closed contract below without
        /// standing up the whole loop (InternalsVisibleTo SQLTriage.Tests).
        ///
        /// <para><b>r2-09 / r2-01 (2026-08-26): a handler that cannot measure now fails CLOSED and
        /// LOUD.</b> Every special handler catches its own SQL error and returns <c>null</c>, and an
        /// unrecognised <c>queryMode</c> falls to <c>_ =&gt; null</c>. The old body then did
        /// <c>if (value == null) return;</c> — no state, no history row, no <c>_evalFailures</c>
        /// entry, no log line at any level. A non-sysadmin monitoring login that <c>xp_readerrorlog</c>
        /// and <c>dm_io_virtual_file_stats</c> refuse made five alerts fail every cycle forever while
        /// <c>AlertsNoc</c> read "All Clear"; a shipped alert whose <c>queryMode</c> had no case
        /// (<c>windows_power_plan</c>'s <c>registry_check</c>) read as a correct power plan. A null is
        /// "we could not measure", so it now records an <c>_evalFailures</c> entry — the same signal
        /// the standard path writes — which is what drives the NOC's Unknown state instead of a false
        /// Ok. A measured value clears any prior failure, exactly as the standard path does.</para>
        /// </summary>
        internal async Task EvaluateSpecialAlertAsync(
            AlertDefinition alert,
            ServerConnection connection,
            string serverName,
            AlertGlobalDefaults globalDefaults)
        {
            var stateKey = StateKey(alert.Id, serverName);

            double? value = null;
            Exception? handlerError = null;
            string? notYetMeasurable = null;
            try
            {
                // Each handler hands back its measurement AND anything it caught reaching for it, so a
                // swallowed exception no longer dies inside the handler (SpecialHandlerOutcome).
                var specialOverride = SpecialValueOverrideForTests;
                var outcome = specialOverride != null ? SpecialHandlerOutcome.Measured(await specialOverride(alert, serverName)) : alert.QueryMode switch
                {
                    "connectivity_check" => await CheckConnectivityAsync(alert, connection, serverName),
                    "host_connectivity_check" => await CheckConnectivityAsync(alert, connection, serverName),
                    "error_log_scan" => await ScanErrorLogAsync(alert, connection, serverName),
                    "io_error_check" => await CheckIoErrorsAsync(alert, connection, serverName),
                    "deadlock_count" => await CountDeadlocksAsync(alert, connection, serverName),
                    "registry_check" => await CheckPowerPlanAsync(alert, connection, serverName),
                    "response_time_probe" => await MeasureResponseTimeAsync(alert, connection, serverName),
                    _ => SpecialHandlerOutcome.NotMeasured()
                };
                value = outcome.Value;
                handlerError = outcome.Error;
                notYetMeasurable = outcome.NotYetMeasurableReason;
            }
            catch (Exception ex)
            {
                // The handlers catch their own SQL errors (and now surrender them above), so a throw
                // that escapes to here is unusual — but it is still "we could not measure", not
                // evidence the server is healthy.
                handlerError = ex;
            }

            if (value == null && notYetMeasurable != null)
            {
                // The query COMPLETED and the server answered, but no value can be computed yet: the deadlock counter's
                // first sample, a gap longer than its window, or a counter reset (lane alerts-blind-under-load, brief R3).
                // Handled exactly as the standard path handles a cumulative counter's first sample
                // (EvaluateAlertOnServerAsync + ObserveAndApplyAsync): the server answered, so any failure record is
                // cleared and the measurement clock is stamped ("a completed query counts", ruling 2026-09-17); nothing
                // is compared, no alert state changes, and the reason is said out loud. Never a 0.
                ClearEvaluationFailure(stateKey);
                RecordServerEvaluation(alert.Id, serverName, DateTime.UtcNow);
                _logger.LogInformation(
                    "Alert {AlertId} on {Server} not measured this cycle: {Reason}. Nothing was compared and no alert state changed",
                    alert.Id, LogAnon.S(serverName), notYetMeasurable);
                BreakBreachRun(stateKey);
                return;
            }

            if (value == null && handlerError is AlertQueryUnderLoadException underLoad)
            {
                // brief R7: the server is busy, not broken. Same record, audit and panel as any failure, worded by the
                // one function, and a Warning ONCE per episode whose text IS that wording. No exception object on the
                // line: the driver's "Execution Timeout Expired" is exactly the generic text this state replaces.
                if (RecordEvaluationFailure(stateKey, alert.Id, serverName, DescribeEvaluationFailure(underLoad))) // INV-RA
                    _logger.LogWarning("Alert {AlertId} (queryMode '{Mode}') on {Server}: {Reason}",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), underLoad.Message);
                else
                    _logger.LogDebug("Alert {AlertId} (queryMode '{Mode}') still under load on {Server}: {Reason}",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), underLoad.Message);
                return;
            }

            if (value == null)
            {
                // Fail closed and loud: record the failure so AlertsNoc renders Unknown, never a
                // clean Ok, for a special alert that could not evaluate this cycle (#68 LEG 2 parity).
                // Durable + audited once per episode via the shared sink (eval-failure-visible).
                //
                // logon-failure-unmeasurable (2026-09-09): the reason now NAMES THE CAUSE — exception
                // type and message — and the same text goes to the durable record, the audit entry, the
                // operator panel and, ONCE PER EPISODE, a Warning line. Production emits no Debug, so
                // the old pair of LogDebug calls meant an alert could fail 76 times running and state
                // nothing anywhere an operator reads but the caller's own fallback sentence. The
                // per-cycle repeat stays at Debug so a week-long outage is one Warning, not 20,000.
                var reason = handlerError != null
                    ? DescribeEvaluationFailure(handlerError)
                    : $"queryMode '{alert.QueryMode}' produced no measurement this cycle";

                var opened = RecordEvaluationFailure(stateKey, alert.Id, serverName, reason);

                if (opened)
                    _logger.LogWarning(handlerError,
                        "Alert {AlertId} (queryMode '{Mode}') can no longer be evaluated on {Server}: {Reason}. Its state reads Unknown, not Ok, until it measures again",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), reason);
                else
                    _logger.LogDebug(handlerError,
                        "Alert {AlertId} (queryMode '{Mode}') still cannot be evaluated on {Server}: {Reason}",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), reason);
                return;
            }

            // A value was measured — clear any prior failure record, exactly as the standard path does.
            ClearEvaluationFailure(stateKey);

            // ...and stamp the measurement clock for THIS server. Below this line a value is in
            // hand; above it every route is "we could not measure" and stamps nothing, which is
            // what stops a failed cycle from looking like a clean one to ResolveCleared.
            RecordServerEvaluation(alert.Id, serverName, DateTime.UtcNow);

            try
            {
                var isTriggered = IsThresholdBreached(value.Value, alert.Thresholds.Warning, alert.Operator)
                    || (alert.Thresholds.Critical.HasValue && IsThresholdBreached(value.Value, alert.Thresholds.Critical, alert.Operator));

                if (isTriggered)
                {
                    // The hold (AlertDefinition.HoldSeconds), on this path exactly as on the standard one:
                    // a breach that has not lasted long enough opens no episode. An active alert still
                    // updates below.
                    if (!ObserveBreachForHold(alert, stateKey) && !_activeStates.ContainsKey(stateKey))
                    {
                        LogBreachHeld(alert, serverName, value.Value, stateKey);
                        return;
                    }

                    var isCritical = alert.Thresholds.Critical.HasValue
                        && IsThresholdBreached(value.Value, alert.Thresholds.Critical, alert.Operator);
                    // Which numeric threshold fired, kept separate from the alert's severity so the
                    // message names the real threshold even when the declared-severity floor (r1-07)
                    // routes it at Critical.
                    var thresholdTier = isCritical ? "Critical" : "Warning";
                    // INV-B3 needs no cap here: this path is fixed-only (it never consults a baseline). Pinned by
                    // EvaluatorAdaptiveCallCensusTests.TheSpecialPathConsultsNoBaseline.
                    var severity = RuntimeSeverity(alert, isCritical);

                    // 2026-08-05, the same class as the main path with a different shape: this
                    // defaulted to `?? 1` when Warning was null, so the message named a threshold
                    // of 1 that no definition carried. These special modes fire on a fixed
                    // threshold or not at all, so a null Warning with no Critical breach means
                    // nothing measured a threshold, and none is printed.
                    var firingBasis = isCritical
                        ? FiringBasis.Fixed(alert.Thresholds.Critical!.Value)
                        : alert.Thresholds.Warning.HasValue
                            ? FiringBasis.Fixed(alert.Thresholds.Warning.Value)
                            : FiringBasis.Unknown();

                    // findings-name-the-object (2026-10-14): what this fire is ABOUT, resolved on a firing cycle only,
                    // on its own rented connection, fail-open inside a 3 s deadline (AlertSubjectResolver).
                    var subject = await ResolveSubjectAsync(alert, serverName, connection);

                    if (!_activeStates.TryGetValue(stateKey, out var existing))
                    {
                        existing = new AlertState
                        {
                            AlertId = alert.Id,
                            AlertName = alert.Name,
                            ServerName = serverName,
                            Severity = severity,
                            Status = AlertStatus.Active,
                            LastValue = value.Value,
                            ThresholdValue = firingBasis.Threshold,
                            BasisKind = firingBasis.Kind.ToString(),
                            ThresholdTier = thresholdTier,
                            HitCount = 1,
                            FirstTriggered = DateTime.UtcNow,
                            LastTriggered = DateTime.UtcNow,
                            Message = ComposeAlertMessage(alert, serverName, value.Value, firingBasis, thresholdTier, subject)
                        };
                        _activeStates[stateKey] = existing;
                        HistoryUpsert(existing);
                        NotifyFiringCycle(alert, existing, stateKey, newEpisode: true);
                        // special-alerts-fire-silently (2026-09-10): this branch built the state,
                        // wrote the history row and dispatched the notification while logging
                        // NOTHING at any level, so seven alerts - instance_unreachable and
                        // machine_unreachable among them - fired invisibly in the service log. Same
                        // helper, same template, same level, same cardinality as the standard path.
                        LogAlertFired(alert, serverName, severity, value.Value, firingBasis);
                    }
                    else
                    {
                        existing.HitCount++;
                        existing.LastValue = value.Value;
                        existing.LastTriggered = DateTime.UtcNow;
                        // C3 (2026-08-05): this branch re-DISPATCHES, and it used to carry the
                        // FIRST fire's basis, threshold and sentence into the new notification.
                        // A re-fire that crossed Critical was paged out naming the Warning
                        // threshold from an hour earlier. The main evaluation path already
                        // refreshed these on re-fire; this one is now the same shape.
                        existing.Severity = severity;
                        existing.ThresholdValue = firingBasis.Threshold;
                        existing.BasisKind = firingBasis.Kind.ToString();
                        existing.ThresholdTier = thresholdTier;
                        existing.Message = ComposeAlertMessage(alert, serverName, value.Value, firingBasis, thresholdTier, subject);
                        NotifyFiringCycle(alert, existing, stateKey, newEpisode: false);
                        HistoryUpsert(existing);
                    }

                    // special-alerts-escalation-parity (2026-09-11): THE fix. Placement is the fix
                    // as much as the call is - this sits OUTSIDE the new-vs-re-fire if/else and
                    // INSIDE the "it is breaching" arm, exactly where the standard path puts it, so
                    // it runs on EVERY firing cycle. A time-based escalation is false on the first
                    // cycle by construction and only becomes true on a later one; inside the
                    // first-fire arm this call would be dead for every alert on earth.
                    ApplyEscalationForFiringCycle(alert, stateKey, serverName);
                }
                else
                {
                    // MEASURED, and not breaching. THE EPISODE ENDS HERE - outside and BEFORE the
                    // "was there a state left to resolve" question (fix round, 2026-09-11).
                    //
                    // It used to sit inside the TryRemove arm, which is reached ONLY when a state
                    // SURVIVED to be resolved. After ResolveCleared reaps a still-breaching alert
                    // for want of measurement - which deliberately does NOT end the episode - there
                    // is no state left. A later, genuinely-clear measurement then removed nothing,
                    // ended nothing, and _escalatedEpisodes[stateKey] outlived the process: the
                    // next real outbreak had the OLD EscalatedAt restored by the guard, was forced
                    // to Critical, and NEVER PAGED AGAIN.
                    //
                    // MEASUREMENT that found the alert clear, and never on a reap. ResolveCleared
                    // still does not call this - reaching this line means a value was measured on
                    // this cycle and did not breach.
                    EndEscalationEpisode(stateKey);
                    EndBreachRun(stateKey);

                    if (_activeStates.TryRemove(stateKey, out var cleared))
                    {
                        CloseEpisode(alert, cleared, stateKey);
                        // The SAME defect wearing the other hat, and fixing only the fire would have
                        // made it worse: a log that says "Alert fired: Instance unreachable" and never
                        // says it cleared reads as a server still down. The standard path has said
                        // "Alert resolved" since it was written; this one never did.
                        LogAlertResolved(alert, serverName);
                    }
                }
            }
            catch (Exception ex)
            {
                // A fault APPLYING a measured value (history write, dispatch, threshold maths) is
                // still "we do not know this alert's state" — record it rather than swallow it.
                // Same episode discipline as the no-measurement arm: the type and message are named
                // at Warning once, then the repeat drops to Debug.
                var reason = DescribeEvaluationFailure(ex);
                if (RecordEvaluationFailure(stateKey, alert.Id, serverName, reason))
                    _logger.LogWarning(ex, "Special alert {AlertId} ({Mode}) failed applying its result on {Server}: {Reason}",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), reason);
                else
                    _logger.LogDebug(ex, "Special alert {AlertId} ({Mode}) is still failing to apply its result on {Server}: {Reason}",
                        alert.Id, alert.QueryMode, LogAnon.S(serverName), reason);
            }
        }

        /// <summary>
        /// The T-SQL <see cref="CheckPowerPlanAsync"/> runs, extracted as an internal static so a test
        /// can pin the fail-closed shape without a live server.
        ///
        /// <para><b>r2-01 fail-closed arm (2026-08-26).</b> <c>xp_instance_regread</c> does not throw
        /// when the registry key or value is absent — it prints an informational message
        /// (severity &lt;= 10, so no <c>SqlException</c>) and leaves <c>@scheme</c> NULL, and the batch
        /// runs on. Without the explicit <c>WHEN @scheme IS NULL THEN NULL</c> arm the CASE fell
        /// straight to <c>ELSE 2.0</c> and returned a fire, asserting "not High Performance" about a
        /// host whose plan was never read (and clearing any prior evaluation-failure record while doing
        /// it). The NULL arm makes that non-throwing failure surface as SQL NULL, which
        /// <see cref="CheckPowerPlanAsync"/>'s DBNull guard turns into a null return = evaluation
        /// failure = Unknown, never a fabricated Critical. Proved on <c>.\new2022</c>: an absent
        /// key/value returned scalar 2.0 without this arm and SQL NULL with it.</para>
        /// </summary>
        internal static string BuildPowerPlanCheckSql() => @"
                    DECLARE @scheme NVARCHAR(255);
                    EXEC master.dbo.xp_instance_regread
                        N'HKEY_LOCAL_MACHINE',
                        N'SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes',
                        N'ActivePowerScheme',
                        @scheme OUTPUT;
                    SELECT CASE WHEN @scheme IS NULL THEN NULL
                                WHEN LOWER(LTRIM(RTRIM(@scheme))) = N'8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c'
                                     THEN 0.0 ELSE 2.0 END;";

        /// <summary>
        /// Reads the SQL Server host's active Windows power scheme through the registry and reports
        /// whether it is High Performance.
        ///
        /// <para><b>r2-01 (ruling 2026-08-25 06:53 #3): this alert now has a real handler.</b>
        /// <c>windows_power_plan</c> ships enabled with <c>queryMode: registry_check</c>, but no case
        /// existed for it — it fell to <c>_ =&gt; null</c> and read as a correct power plan on every
        /// server, forever. Its own shipped <c>query</c> could not have rescued it either: it named
        /// <c>...\Control\PowerUser\PowerSchemes</c>, and the real key is
        /// <c>...\Control\Power\User\PowerSchemes</c>. This reads the correct key with
        /// <c>xp_instance_regread</c> over the existing connection — so it measures the monitored SQL
        /// server's own power plan, which is the machine whose plan matters — and compares the active
        /// scheme GUID to High Performance (<c>8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c</c>).</para>
        ///
        /// <para>Returns 0 when High Performance is active (healthy) and 2 when it is not — above the
        /// shipped <c>warning: 1</c> fire threshold. A read that fails returns null, which the caller
        /// records as an evaluation failure rather than a clean Ok: an unreadable power plan is
        /// unknown, not high-performance. Two failure shapes reach that null: a thrown exception (the
        /// proc is refused, the connection drops) is caught below; a non-throwing failure (the key or
        /// value is absent — <c>xp_instance_regread</c> only prints an informational message and
        /// leaves <c>@scheme</c> NULL) is turned into SQL NULL by the query's own
        /// <c>WHEN @scheme IS NULL THEN NULL</c> arm. Without that arm the CASE fell to <c>ELSE 2.0</c>
        /// and fired a false Critical about a host whose plan was never read — see
        /// <see cref="BuildPowerPlanCheckSql"/>.</para>
        /// </summary>
        private async Task<SpecialHandlerOutcome> CheckPowerPlanAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");
                var sql = BuildPowerPlanCheckSql();
                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    var result = (await RunAlertQueryAsync(alert, sqlConn, sql)).Scalar;
                    // An unreadable plan surfaces as SQL NULL (the query's WHEN @scheme IS NULL arm),
                    // which ExecuteScalar returns as DBNull — "we could not read the plan", not "High
                    // Performance". Fail closed to unknown so the NOC does not read a healthy Ok.
                    if (result == null || result == DBNull.Value) return SpecialHandlerOutcome.NotMeasured();
                    return SpecialHandlerOutcome.Measured(Convert.ToDouble(result));
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (Exception ex)
            {
                // Debug here is the PER-CYCLE repeat. The caller names this exception at Warning once
                // per episode (logon-failure-unmeasurable), so the cause is readable without Debug.
                _logger.LogDebug(ex, "Power plan registry check failed on {Server}", LogAnon.S(serverName));
                return SpecialHandlerOutcome.Failed(ex);
            }
        }

        // Helper: get a connection — from pool if available, else direct.
        // Caller must call ReturnOrDispose when done.
        private async Task<(System.Data.IDbConnection Conn, bool Pooled)> RentConnectionAsync(string connStr, CancellationToken ct = default)
        {
            if (_pool != null)
                return (await _pool.GetConnectionAsync(connStr, ct), true);
            var c = new SqlConnection(connStr);
            await c.OpenAsync(ct);
            return (c, false);
        }

        private void ReturnOrDispose(System.Data.IDbConnection conn, string connStr, bool pooled)
        {
            if (pooled && _pool != null)
                _pool.ReturnConnection(conn, connStr);
            else
                try { conn.Dispose(); } catch { /* best effort */ }
        }

        // ── The alert query budget (lane alerts-blind-under-load, 2026-10-14) ──────────────────────────────
        // Every alert query in this type runs through AlertQueryBudget.ExecuteScalarAsync, by way of
        // RunAlertQueryAsync below: no command is created and no command timeout is set anywhere else in this
        // type (AlertQueryBudgetCensusTests reads the IL and refuses either). The connection handed over is
        // already OPEN, so a -2 the policy sees is a command timeout and never a connect timeout.

        /// <summary>The per-server counter history the deadlock alert measures from (brief R3).</summary>
        private readonly DeadlockCounterWindow _deadlockWindow = new();

        /// <summary>When the running evaluation cycle started, and its token. Written at the top of
        /// <see cref="EvaluateAllAsync"/> under <c>_evaluationLock</c>, so one cycle at a time. A handler called
        /// outside a cycle (a test, a manual run) sees the default token and "now" as its cycle start.</summary>
        private DateTime? _cycleStartedUtc;
        private CancellationToken _cycleToken;

        /// <summary>The running cycle's shared-DMV batches (lane bundle-alert-round-trips, member B), or null outside a cycle
        /// or when no group met on it. Written at the top of <see cref="EvaluateAllAsync"/>, cleared in its finally.</summary>
        private volatile AlertBatchCycle? _cycleBatches;

        /// <summary>Part G (C1-07, C2-16): the running cycle's own-impact skips, StateKey(alert, server), or null outside a cycle.
        /// Written beside <see cref="_cycleBatches"/> and cleared in the same finally; filled before the fan-out starts and only
        /// read after, so concurrent reads see a set nobody writes.</summary>
        private volatile HashSet<string>? _cycleOwnImpactSkips;

        private long _ownImpactSkippedPairs;

        /// <summary>How many (alert, server) pairs the own-impact slow-down has skipped in this process (the live proof's
        /// count, C2-05).</summary>
        internal long OwnImpactSkippedPairs => Interlocked.Read(ref _ownImpactSkippedPairs);

        /// <summary>Part G, brief 4.3: decides, for each server of the cycle, whether this due standard alert's pair is skipped
        /// by the own-impact slow-down, and adds each skipped pair to <paramref name="skips"/>. Called ONCE per alert per cycle
        /// from the sequential part of <see cref="EvaluateAllAsync"/>'s per-alert loop.</summary>
        private void DecideOwnImpactSkips(AlertDefinition alert, List<ServerConnection> serverConnections, DateTime nowUtc, HashSet<string> skips)
        {
            foreach (var conn in serverConnections)
                foreach (var serverName in conn.GetServerList())
                    if (DecideOwnImpactSkip(alert, serverName, nowUtc)) skips.Add(StateKey(alert.Id, serverName));
        }

        /// <summary>
        /// Part G, brief 4.3 (C1-05): the ONE per-pair decision. True when the governor says this pair is skipped on this due
        /// cycle (its last ANSWER, <see cref="_lastServerEvaluation"/>, lies in a slowed hour and it has not been skipped
        /// since); it then stamps <see cref="_ownImpactSkippedUtc"/> with <paramref name="nowUtc"/>. Internal so
        /// AlertStampKeyPerServerTests' seeder populates the skip clock through the method the cycle calls.
        /// </summary>
        internal bool DecideOwnImpactSkip(AlertDefinition alert, string serverName, DateTime nowUtc)
        {
            if (_ownImpact == null) return false;
            var key = StateKey(alert.Id, serverName);
            DateTime? lastAnswer = _lastServerEvaluation.TryGetValue(key, out var a) ? a : null;
            DateTime? lastSkipped = _ownImpactSkippedUtc.TryGetValue(key, out var s) ? s : null;
            if (!_ownImpact.ShouldSkipPair(alert, serverName, lastAnswer, lastSkipped)) return false;
            _ownImpactSkippedUtc[key] = nowUtc;
            Interlocked.Increment(ref _ownImpactSkippedPairs);
            return true;
        }

        /// <summary>A standard alert's answer taken from its group's batch: the scalar, and the answer as the single executor
        /// would shape it (attempt 1, the batch's SHARED elapsed; critic C12).</summary>
        private sealed class BatchedAnswer
        {
            internal BatchedAnswer(object? scalar, AlertQueryAnswer answer) { Scalar = scalar; Answer = answer; }
            internal object? Scalar { get; }
            internal AlertQueryAnswer Answer { get; }
        }

        /// <summary>
        /// The batch half of the standard path (lane bundle-alert-round-trips, member B, brief B-2/B-5, critic C5/C6). Returns
        /// this alert's answer from the batch its group runs on this server this cycle, or null when it must run ALONE: it is
        /// not grouped, no other member of its group is due here, or the batch could not answer it (an error in its own scope,
        /// critic C4, or a whole-batch fault, critic C6). The batch starts on the first member's call, inside that member's
        /// own orchestrator work item; a peer awaits it here, BEFORE it rents a connection. A failed RENT of the batch's
        /// connection faults the shared task, and every member rethrows it as its own failed rent: it is the same rent, on the
        /// same connection string, that each would have made alone (builder's choice, stated in the lane notes).
        /// <para>Takes no <see cref="ServerReachabilityProbe"/> on purpose: the connection-opened mark stays in
        /// <see cref="ExecuteAlertQueryAsync"/>, where <c>AlertQueryConnectionPhaseCensusTests</c> can see it.</para>
        /// </summary>
        private async Task<BatchedAnswer?> TakeBatchedAnswerAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            var cycle = _cycleBatches;
            if (cycle == null) return null;
            var skips = _cycleOwnImpactSkips;
            // C1-07: a member whose pair the own-impact slow-down skips on this server this cycle is not eligible, so its query is
            // not sent in a peer's batch (row S25). Test: OwnImpactSlowDownEngineTests.S25_*.
            var batch = cycle.BatchFor(alert.Id, connection.Id + "|" + serverName,
                m => !(m.RequiresOnPrem && _health != null && _health.IsAzureSql(serverName))
                     && (skips == null || !skips.Contains(StateKey(m.Id, serverName))),
                members => RunBatchAsync(members, connection, serverName));
            if (batch == null) return null;
            var answer = await batch;
            return answer.AnswerFor(alert.Id) is AlertQueryAnswer a ? new BatchedAnswer(a.Scalar, a) : null;
        }

        /// <summary>Runs one batch: rents ONE connection for the server, hands the members' BARE queries to
        /// <see cref="AlertQueryBudget.ExecuteBatchAsync"/> (the budget, the prefix, the one command), returns the connection.</summary>
        private async Task<AlertBatchAnswer> RunBatchAsync(IReadOnlyList<AlertDefinition> members, ServerConnection connection, string serverName)
        {
            var connStr = connection.GetConnectionString(serverName, "master");
            var (sqlConn, pooled) = await RentConnectionAsync(connStr);
            try
            {
                var batchMembers = members.Select(m => new AlertBatchMember(m.Id, m.Query)).ToList();
                var answer = await AlertQueryBudget.ExecuteBatchAsync((SqlConnection)sqlConn, batchMembers, _cycleToken);
                if (answer.Fault != null)
                    _logger.LogDebug("Alert batch of {Count} ({Ids}) on {Server} faulted as a whole after {Ms} ms ({Fault}); every member runs alone",
                        members.Count, string.Join(",", members.Select(m => m.Id)), LogAnon.S(serverName), (long)answer.Elapsed.TotalMilliseconds, answer.Fault.Message);
                else if (answer.AnsweredCount < members.Count)
                    _logger.LogDebug("Alert batch on {Server}: {Answered} of {Count} members answered; the rest run alone ({Why})",
                        LogAnon.S(serverName), answer.AnsweredCount, members.Count,
                        string.Join("; ", members.Where(m => answer.WhyAlone(m.Id) != null).Select(m => m.Id + ": " + answer.WhyAlone(m.Id))));
                return answer;
            }
            finally { ReturnOrDispose(sqlConn, connStr, pooled); }
        }

        /// <summary>The site this alert's query runs at. Every shipped queryMode maps to one
        /// (AlertQueryBudgetCensusTests); an unknown one never reaches a handler (the dispatch switch's default arm).</summary>
        private static AlertQuerySite SiteOf(AlertDefinition alert) =>
            AlertQueryBudget.SiteForQueryMode(alert.QueryMode)
            ?? throw new InvalidOperationException($"queryMode '{alert.QueryMode}' has no declared query budget site");

        /// <summary>The retry this alert may take this cycle (brief R2): its EFFECTIVE frequency, and an allowance of
        /// a third of <see cref="StallAfter"/> measured from the cycle's start (critic C7). Internal for
        /// AlertQueryBudgetTests.</summary>
        internal AlertQueryRetry RetryFor(AlertDefinition alert) =>
            new(EffectiveFrequencySeconds(alert), _cycleStartedUtc ?? DateTime.UtcNow, TimeSpan.FromTicks(StallAfter.Ticks / 3));

        /// <summary>Runs one alert query through the policy, on the already-open <paramref name="openConnection"/>.</summary>
        private Task<AlertQueryAnswer> RunAlertQueryAsync(AlertDefinition alert, System.Data.IDbConnection openConnection, string bareSql) =>
            AlertQueryBudget.ExecuteScalarAsync((SqlConnection)openConnection, bareSql, SiteOf(alert), RetryFor(alert), _cycleToken);

        private async Task<SpecialHandlerOutcome> CheckConnectivityAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");
                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    await RunAlertQueryAsync(alert, sqlConn, "SELECT 1");
                    // INVARIANT B, M2 (lane bundle-circuit-breaker-truth): the server ANSWERED, so the breaker closes in
                    // this call and every other alert for it is attempted no later than the next cycle (except a busy
                    // server's -2 back-off, ruling R6: see RecordReachabilityAnswer). Only a COMPLETED SELECT 1 feeds the
                    // breaker; neither catch below feeds it anything. Rows: InstanceUnreachableBreakerBypassTests.
                    _breaker?.RecordReachabilityAnswer(serverName);
                    return SpecialHandlerOutcome.Measured(0); // 0 = reachable (below threshold of 1 = unreachable)
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (AlertQueryUnderLoadException underLoad)
            {
                // brief R6 (critic C6): the server ACCEPTED the connection and then did not answer SELECT 1 within the
                // base budget or the retry. That is a busy server, not a down one, so it reads Unknown under load
                // (no value: the caller records the failure with R7's text), never the value 1 that fires
                // instance_unreachable. A failure at the rent or the open still lands in the catch below and is 1.
                _logger.LogDebug("Connectivity check on {Server}: {Reason}", LogAnon.S(serverName), underLoad.Message);
                return SpecialHandlerOutcome.Failed(underLoad);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Connectivity check failed for {Server} — treating as unreachable", LogAnon.S(serverName));
                // THE VALUE IS UNCHANGED AND MUST STAY UNCHANGED: for this handler a refused connection
                // IS the measurement (1 = unreachable), and that reading is what makes
                // instance_unreachable / machine_unreachable fire. The exception rides beside it purely
                // so a caller could name it; because the value is non-null the caller records no
                // failure at all, so nothing about this alert's behaviour moves.
                return new SpecialHandlerOutcome(1, ex);
            }
        }

        /// <summary>
        /// THE ONE ROUTING PREDICATE. True when the evaluator hands this alert to a built-in handler
        /// (<see cref="EvaluateSpecialAlertAsync"/>) and its <c>query</c> field is text nobody
        /// executes. Every site that must agree with the evaluator about that calls this, rather than
        /// restating the test: the dispatch decision in the evaluation loop,
        /// <see cref="QueryValueShape"/> (and through it <see cref="SmallestAlertableValue"/> and the
        /// alert editor's threshold hint), and <c>AlertBaselineService.SeedableAlerts</c>, the
        /// baseline seeder's filter, which used to run the inert text of any alert with
        /// <c>canBaseline</c> set and would have learned fences over the constant 1 once
        /// SpecialAlertPathNeverFiresTests.The_baseline_seeder_never_runs_a_handler_routed_alerts_inert_query.
        /// Every component that reads or writes an AlertDefinition.Query must call this: AlertQueryRoutingPredicateCensusTests.
        ///
        /// <para>The semantics are the evaluator's own, unchanged: a null or empty mode, or exactly
        /// <c>standard</c>, runs the query field; anything else is routed.</para>
        /// </summary>
        internal static bool IsRoutedToBuiltInHandler(AlertDefinition alert) =>
            !string.IsNullOrEmpty(alert.QueryMode) && alert.QueryMode != "standard";

        /// <summary>
        /// THE ONE BREAKER-BYPASS PREDICATE (lane instance-unreachable-starved-by-breaker, 2026-10-14). True exactly when
        /// this alert's measurement IS whether the server can be reached: today <c>connectivity_check</c>
        /// (<c>instance_unreachable</c>) and <c>host_connectivity_check</c> (<c>machine_unreachable</c>).
        ///
        /// <para><b>The invariant.</b> Every path by which an instance becomes unreachable raises
        /// <c>instance_unreachable</c>, including a server whose circuit breaker is already open. The breaker gate in
        /// <see cref="EvaluateAllAsync"/> is the ONLY place the breaker stops an alert evaluation, and it asks this
        /// predicate first. Before this lane the gate skipped these alerts too: on a steadily dead server the four
        /// standard alerts that run ahead of them in catalogue order opened the breaker inside the first cycle, so
        /// <c>instance_unreachable</c> (32nd of 74 enabled) and <c>machine_unreachable</c> (74th) did not measure it; in
        /// each half-open window the first failure re-opened it, so they measured it only when they happened to win that
        /// race (once in 9.5 minutes on the 4564 lane copy).</para>
        ///
        /// <para><b>Coupling, stated.</b> It is keyed on the alert query budget's site table
        /// (<see cref="AlertQueryBudget.SiteForQueryMode"/> == <see cref="AlertQuerySite.Connectivity"/>), not on a list
        /// of ids: a new mode mapped to the Connectivity site joins the bypass, and a mode moved off it leaves. Sites
        /// are static singletons, so reference equality is exact.</para>
        ///
        /// <para><b>What it does NOT change.</b> The connectivity handler never feeds the breaker a FAILURE
        /// (<see cref="ThrottledSpecialEvaluateAsync"/>), so it cannot extend another alert's back-off; a completed
        /// <c>SELECT 1</c> records a success (INVARIANT B, M2: <see cref="ServerCircuitBreakerService.RecordReachabilityAnswer"/>),
        /// which closes the breaker for every other alert. While the breaker is open and no such answer has come, every other
        /// alert is still skipped. Guards: InstanceUnreachableBreakerBypassTests (the recovery rows C1-C9,
        /// shipped-catalogue cycle with the breaker open, the first-cycle race, the census over shipped modes, and
        /// recovery while the breaker is still open).</para>
        /// </summary>
        internal static bool MeasuresReachability(AlertDefinition alert) =>
            ReferenceEquals(AlertQueryBudget.SiteForQueryMode(alert.QueryMode), AlertQuerySite.Connectivity);

        /// <summary>
        /// <c>response_time_probe</c>: how long this app waits for a <c>SELECT 1</c> round trip,
        ///
        /// <para><b>What was wrong.</b> <c>sql_response_time</c> shipped the standard query
        /// <c>DECLARE @t DATETIME = GETDATE(); SELECT 1; SELECT DATEDIFF(MILLISECOND, @t, GETDATE()) AS value</c>.
        /// <see cref="ExecuteAlertQueryAsync"/> reads the FIRST result set, which is the constant 1,
        /// against thresholds of 1000 and 2000 ms, so the alert could never fire. PROVED live on
        /// <c>.\NEW2022</c> and <c>.\OLD2017</c> (scout wf_ee2a97c4-5b3, 2026-09-17). A server-side
        /// timing in one result set was rejected by the ruling: it reads 0-1 ms, because the server
        /// never waits on itself.</para>
        ///
        /// <para><b>What it measures.</b> The connection comes over the SAME path a standard alert query
        /// takes: the same connection string, <see cref="RentConnectionAsync"/> (the pool when there is
        /// one), the same <see cref="SqlSessionSafety.DefaultPrefix"/> and the same 15 second command
        /// timeout. The clock starts only once that connection is IN HAND, immediately before
        /// <c>ExecuteScalarAsync</c>, and stops when it completes. So the number is the round trip:
        /// the network both ways and the server finding a worker to run the batch.</para>
        ///
        /// <para><b>INVARIANT: NO WAIT FOR A SQLTRIAGE CONNECTION SLOT, AND NO LOGIN, IS IN THE
        /// NUMBER.</b> The first version started the clock before the rent.
        /// <see cref="SqlConnectionPoolService.GetConnectionAsync"/> blocks for up to 30 s when the
        /// per-server cap is reached, and that pool is shared with check execution, diagnostics and wait
        /// stats, so a busy SQLTriage made a healthy server read slow. PROVED live by the Q14 gate
        /// (2026-09-18) on <c>.\NEW2022</c>: 13 held pooled connections gave a 2,604 ms reading and a
        /// Critical at the shipped thresholds, against 2.8 ms after release. Login time is outside the
        /// clock for the same reason: whether a rent logs in at all depends on the pool's state, not the
        /// server's. A rent that never gets a connection throws, which is the failure outcome below,
        /// never a reading. Guarded by
        /// SpecialAlertPathNeverFiresTests.Sql_response_time_does_not_count_a_wait_for_the_apps_own_pool_on_a_live_instance.</para>
        ///
        /// <para><b>WHAT IS STILL IN THE NUMBER: SQLTriage's own scheduling.</b> The clock runs inside
        /// this process, so a starved thread pool delays the continuation after
        /// <c>ExecuteScalarAsync</c> and that delay reads as latency. No timing taken in the app can
        /// exclude it. PROVED by Q14 gate 2 (2026-09-18, probe X1b): with the app's thread pool flooded
        /// and no load on a healthy <c>.\NEW2022</c>, one cycle read 1,418.6 ms and went Warning, and on
        /// a second build 2,117.99 ms and went Critical. So the shipped alert carries
        /// 2026-09-18 04:21): one stalled cycle opens no episode, and its description says a stalled
        /// SQLTriage process reads slow too.</para>
        ///
        /// <para><b>A probe that fails is NOT a latency.</b> Any exception, a timeout included,
        /// returns <see cref="SpecialHandlerOutcome.Failed"/>: no value, so the caller records an
        /// evaluation failure and the alert reads Unknown. It never fabricates a large reading and
        /// never fires a latency alert from an exception; reachability is the connectivity alerts'
        /// job. Guarded by
        /// SpecialAlertPathNeverFiresTests.Sql_response_time_against_a_dead_endpoint_is_unknown_and_never_a_latency.</para>
        /// </summary>
        private async Task<SpecialHandlerOutcome> MeasureResponseTimeAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");
                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    // After the rent, never before it: see the invariant in the summary above. The clock is the
                    // policy's, started around the Execute call of the attempt that ANSWERED (lane
                    // alerts-blind-under-load, brief R4): a first attempt that timed out and was retried is not in the
                    // number, because a probe that fails is not a latency. Two timeouts throw the under-load state,
                    // which the catch below hands up as Unknown.
                    var answer = await RunAlertQueryAsync(alert, sqlConn, "SELECT 1");
                    return SpecialHandlerOutcome.Measured(answer.LastAttemptElapsed.TotalMilliseconds);
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (Exception ex)
            {
                // Debug is the per-cycle repeat; the caller names this exception at Warning once per
                // episode, exactly as it does for the other measuring handlers.
                _logger.LogDebug(ex, "Response time probe failed on {Server}", LogAnon.S(serverName));
                return SpecialHandlerOutcome.Failed(ex);
            }
        }

        /// <summary>
        /// The T-SQL each <c>error_log_scan</c> mode actually runs, extracted as an internal static
        /// so a test can assert the executed text against a live server or without one.
        ///
        /// <para><b>r1-01 (2026-08-26).</b> The executed <c>error_log_severity</c> query applied no
        /// severity filter at all — a bare <c>NOT LIKE '%Backup%'</c> that counted every
        /// non-backup line in the window, while the catalogue showed, and the Definitions dialog
        /// let an admin edit, a <c>Severity &gt;= 17</c> filter that nothing ran. Proved on
        /// <c>.\new2022</c>: over a 9-day capture the executed query returned 61,217 rows where the
        /// sev&gt;=17 filter returns 1,139, and 32,727 of those counted rows carry no
        /// <c>Severity:</c> string at all. The executed text now matches the shipped catalogue
        /// query: pre-filter <c>xp_readerrorlog</c> to <c>Severity:</c> lines and count only
        /// <c>Severity: 17..29</c> (SQL Server tops out at 25). <c>error_log_fatal</c> and
        /// <c>logon_failure</c> are left exactly as they were — a separate finding owns them.</para>
        ///
        /// <para><b>logon-failure-root-cause (2026-09-09). Every string argument here must be
        /// nvarchar.</b> <c>logon_failure</c> passed the bare literal <c>'Login failed'</c> and was
        /// unmeasurable on all three monitored instances, every cycle, from the 2026-09-08 deploy.
        /// <c>xp_readerrorlog</c> is an ODS extended procedure that validates its search-string
        /// parameter's TDS type and rejects varchar with <c>Msg 22004, Level 12: "Error executing
        /// extended stored procedure: Invalid Parameter Type"</c> — PROVED on <c>.\OLD2017</c> and
        /// <c>.\NEW2022</c> for a bare literal, a VARCHAR variable and a SqlDbType.VarChar parameter
        /// alike. That message is raised onto the TDS stream, not through the engine: an Extended
        /// Events capture of <c>error_reported</c> at severity &gt;= 11 saw NOTHING and the ERRORLOG
        /// is silent. Wrapped in <c>INSERT INTO @r EXEC</c> the error token is swallowed by the
        /// INSERT and only the DONE server-error bit escapes, which SqlClient reports as
        /// <c>SqlException</c> number 0 / class 11 — "A severe error occurred on the current
        /// command" — naming nothing. sqlcmd (ODBC) ignores that bit entirely and returns
        /// <c>Matches = 0</c>, a silent FALSE ZERO, which is why six sqlcmd runs could not reproduce
        /// it. The 2x2 isolates the cause: bare <c>'Severity:'</c> FAILS, <c>N'Login failed'</c>
        /// SUCCEEDS — the literal's type, not which lines match. The two siblings survived only
        /// because they pass <c>N'Severity:'</c> and <c>NULL</c>.</para>
        ///
        /// <para><b>minpriv-doc-errorlog-wrapper (2026-10-08). A login without sysadmin now reads the
        /// error log through <c>sys.sp_readerrorlog</c>.</b> <c>xp_readerrorlog</c> refused every
        /// non-sysadmin test login measured with Msg 229: PROVED on <c>.\OLD2017</c> and
        /// <c>.\NEW2022</c> for logins holding <c>VIEW SERVER STATE</c>, <c>VIEW ANY DEFINITION</c> or
        /// neither, and on <c>.\AG2</c> for a <c>VIEW SERVER STATE</c> login before and after that grant
        /// was revoked. So these three alerts read Unknown for a login set up with the minimum-privilege
        /// guide. A <c>securityadmin</c> member and a <c>CONTROL SERVER</c> login are UNTESTED.
        /// <c>sys.sp_readerrorlog</c> admits <c>VIEW SERVER STATE</c> (and <c>securityadmin</c>; also
        /// <c>VIEW ANY ERROR LOG</c> on 2022 and later), read from its definition on all three. Each
        /// statement now branches on <c>HAS_PERMS_BY_NAME</c> for EXECUTE on
        /// <c>master.sys.xp_readerrorlog</c>, which read 1 for sysadmin and 0 for every test login.
        /// Six rules hold for every <c>error_log_scan</c> alert, and
        /// <c>ErrorLogScanWrapperCensusTests</c> enforces each one from the ScriptDom syntax tree.
        /// (1) When the login may run <c>xp_readerrorlog</c>, the statement is the old one: its
        /// declarations, its single <c>xp_readerrorlog</c> insert and its final count are the pre-lane
        /// text unchanged. (2) Every <c>sys.sp_readerrorlog</c> call sits in a TRY whose CATCH only
        /// rethrows, so a refused login (Msg 27219) gets an exception, the handler fails closed and the
        /// alert reads Unknown; an empty CATCH would return a FALSE ZERO instead (PROVED on both rigs).
        /// (3) <c>sys.sp_readerrorlog</c> takes no start or end date, so the wrapper branch ends by
        /// deleting every row stamped outside the window. (4) Every string argument to either procedure
        /// is an N-prefixed literal, <c>NULL</c> or a variable: the 2026-09-09 rule above for
        /// <c>xp_readerrorlog</c>, and house consistency only for <c>sys.sp_readerrorlog</c>, whose
        /// search string is already nvarchar. (5) Where the wrapper branch issues more than one search,
        /// each later search lands in a staging table and reaches the result only through a filter that
        /// drops every line an earlier search already returned, compared case-insensitively, so no line
        /// counts twice. (6) Every line the final count can count is read by the wrapper branch from the
        /// same log as the sysadmin branch, and nothing in that branch removes or changes a read line
        /// except the window filter (<c>ErrorLogScanWrapperCensusTests</c> rule (viii)).
        /// <c>ErrorLogScanWrapperLiveTests</c> runs each statement on <c>.\OLD2017</c>
        /// and <c>.\NEW2022</c> as sysadmin, as a <c>VIEW SERVER STATE</c> login and as a login without
        /// it. MEASURED CAVEAT: <c>xp_readerrorlog</c>'s own start and end arguments are not a per-line
        /// filter. On out-of-order stretches of the log it returned lines stamped outside the window, and
        /// no simple model reproduces it, so near a window edge the two paths can count differently.
        /// Over 632 windows (605 placed at log-line edges, five per anchor line: before, after, at,
        /// end-exclusive, start-exclusive; and 27 whole-log windows), on <c>.\OLD2017</c>,
        /// <c>.\NEW2022</c> and <c>.\AG2</c>, the two paths agreed in 533. All 99 differences were on
        /// <c>.\NEW2022</c> and <c>.\AG2</c>, each with a window edge inside an out-of-order stretch;
        /// <c>.\OLD2017</c>'s logs had no out-of-order lines and no difference. The differences were up
        /// to 8 lines, most often 1. COST: the wrapper branch has no date filter, so it reads every
        /// matching line in the current log. Measured through the probe harness as the
        /// <c>VIEW SERVER STATE</c> login on <c>.\NEW2022</c>'s archived 16.6 MB log 20, median of
        /// three runs: high-severity 1.0 s, fatal 0.4 s, failed-login 3.7 s (27,302 lines; slowest
        /// single run 6.3 s). The handler's command timeout is 15 s, and a timeout fails closed
        /// <c>evidence/minpriv-doc-errorlog-wrapper-2026-10-08/</c>.</para>
        /// <para><b>errorlog-fatal-predicate (2026-10-09). <c>error_log_fatal</c> now matches severity 20 to 25 on both
        /// paths.</b> Its severity arm read <c>severity 2[0-5]</c> with no colon, but SQL Server writes
        /// <c>Error: N, Severity: S, State: T.</c>, so the arm matched 0 lines in every error-log file read on
        /// <c>.\OLD2017</c>, <c>.\NEW2022</c> and <c>.\AG2</c>, and the wrapper branch's search <c>N'severity 2'</c>
        /// cannot find such a line either. The Critical alert counted only lines containing "Fatal". Both now use the colon form
        /// <c>Severity: 2</c> (search) and <c>Severity: 2[0-5]</c> (count). The Warning sibling
        /// <c>error_log_severity</c> also fires on the same line, by Adrian's ruling of 2026-10-08. Evidence:
        /// the internal evidence record <c>errorlog-fatal-predicate-2026-10-09</c>.</para>
        /// <para><b>bundle-alert-windows (2026-10-26, Q3 built on the recommended answer). <c>error_log_fatal</c>'s
        /// "Fatal" arm no longer counts "This is not fatal." lines.</b> SQL Server's version cleaner writes lines such as
        /// "[VersionCleaner] ... This is not fatal." On <c>.\NEW2022</c> all 43 lines containing "Fatal" across its 101
        /// false Critical. The arm stays, for a fatal line that carries no "Severity:" text (whether one occurs is
        /// untested); it now reads <c>([Text] LIKE '%Fatal%' AND [Text] NOT LIKE '%This is not fatal%')</c>. Census
        /// rule (viii) A reads exactly that shape (ErrorLogScanWrapperCensusTests).</para>
        /// <para><b>bundle-alert-windows (2026-10-26). The window is <paramref name="lookbackSeconds"/>, not a fixed 5
        /// minutes.</b> It was <c>DATEADD(MINUTE,-5,GETDATE())</c>, so the three alerts had to be checked every 5 minutes
        /// whatever their tier. The window is now <c>DATEADD(SECOND,-n,GETDATE())</c> with n from
        /// <see cref="EventWindowSeconds"/> (the period plus <see cref="AlertCadence.LookbackToleranceSeconds"/>), and the
        /// alerts run at their tier. Every caller goes through <see cref="ExecutedTextFor"/>, the ONE place the handler,
        /// the two alert editors and the census get the executed text. Census rule (vii) pins the window to the lookback,
        /// read from the syntax tree (ErrorLogScanWrapperCensusTests); EventWindowLookbackCensusTests checks it for
        /// every event alert. Still the CURRENT log only (rule (viii) pins log 0): a log cycled inside the window
        /// (sp_cycle_errorlog, a restart) hides the lines before the cycle, and a longer window makes that more
        /// likely (review F19; not fixed here).</para>
        /// </summary>
        internal static string? BuildErrorLogScanSql(string alertId, int lookbackSeconds)
        {
            if (lookbackSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(lookbackSeconds), lookbackSeconds, "an error-log window must be positive");
            var window = "DATEADD(SECOND,-" + lookbackSeconds.ToString(CultureInfo.InvariantCulture) + ",GETDATE())";
            return alertId switch
        {
            // Pre-filter to lines containing "Severity:", then keep 17-19 and 2x (SQL Server
            // severity never exceeds 25). The sysadmin branch's xp_readerrorlog params 5 & 6 must be
            // datetime variables, not inline expressions. The wrapper branch has no such filter: it
            // searches 'Severity: 17', '18', '19' and '2' separately, keeps each line once, then
            // deletes the rows outside the window.
            "error_log_severity" => "DECLARE @f DATETIME = " + window + ", @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); IF HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE') = 1 BEGIN INSERT INTO @r EXEC xp_readerrorlog 0, 1, N'Severity:', NULL, @f, @t; END ELSE BEGIN DECLARE @w TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); BEGIN TRY INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Severity: 17'; INSERT INTO @w EXEC sys.sp_readerrorlog 0, 1, N'Severity: 18'; INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM @w WHERE [Text] NOT LIKE N'%Severity: 17%' COLLATE Latin1_General_CI_AS; DELETE FROM @w; INSERT INTO @w EXEC sys.sp_readerrorlog 0, 1, N'Severity: 19'; INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM @w WHERE [Text] NOT LIKE N'%Severity: 17%' COLLATE Latin1_General_CI_AS AND [Text] NOT LIKE N'%Severity: 18%' COLLATE Latin1_General_CI_AS; DELETE FROM @w; INSERT INTO @w EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2'; INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM @w WHERE [Text] NOT LIKE N'%Severity: 17%' COLLATE Latin1_General_CI_AS AND [Text] NOT LIKE N'%Severity: 18%' COLLATE Latin1_General_CI_AS AND [Text] NOT LIKE N'%Severity: 19%' COLLATE Latin1_General_CI_AS; END TRY BEGIN CATCH THROW; END CATCH; DELETE FROM @r WHERE LogDate < @f OR LogDate > @t; END; SELECT COUNT(*) FROM @r WHERE [Text] LIKE '%Severity: 1[7-9]%' OR [Text] LIKE '%Severity: 2%'",
            "error_log_fatal" => "DECLARE @f DATETIME = " + window + ", @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); DECLARE @r2 TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); IF HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE') = 1 BEGIN INSERT INTO @r EXEC xp_readerrorlog 0, 1, NULL, NULL, @f, @t; END ELSE BEGIN BEGIN TRY INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Fatal'; INSERT INTO @r2 EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2'; END TRY BEGIN CATCH THROW; END CATCH; INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM @r2 WHERE [Text] NOT LIKE N'%fatal%' COLLATE Latin1_General_CI_AS; DELETE FROM @r WHERE LogDate < @f OR LogDate > @t; END; SELECT COUNT(*) FROM @r WHERE ([Text] LIKE '%Fatal%' AND [Text] NOT LIKE '%This is not fatal%') OR [Text] LIKE '%Severity: 2[0-5]%'",
            "logon_failure" => "DECLARE @f DATETIME = " + window + ", @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); IF HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE') = 1 BEGIN INSERT INTO @r EXEC xp_readerrorlog 0, 1, N'Login failed', NULL, @f, @t; END ELSE BEGIN BEGIN TRY INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Login failed'; END TRY BEGIN CATCH THROW; END CATCH; DELETE FROM @r WHERE LogDate < @f OR LogDate > @t; END; SELECT COUNT(*) FROM @r",
            _ => null
        };
        }

        /// <summary>
        /// THE event window an alert's C# reader uses, in seconds (lane bundle-alert-windows, 2026-10-26):
        /// <see cref="AlertCadence.LookbackSeconds"/> of the alert's EFFECTIVE frequency, so an operator's own frequency is
        /// followed (R1: the engine reads <c>frequencySeconds</c>). Read by <see cref="ExecutedTextFor"/> (the three
        /// error-log scans) and by <see cref="CountDeadlocksAsync"/> (the deadlock counter window). Guard:
        /// EventWindowLookbackCensusTests.
        /// </summary>
        internal static int EventWindowSeconds(AlertDefinition alert) =>
            AlertCadence.LookbackSeconds(EffectiveFrequencySeconds(alert));

        /// <summary>
        /// THE ONE SOURCE of the T-SQL a routed <c>error_log_scan</c> alert actually runs (lane bundle-alert-windows,
        /// <see cref="ScanErrorLogAsync"/> (what runs), by Pages/Alerts.razor and Pages/CheckValidator.razor (the
        /// read-only "what runs" box under the routed-query notice) and by the censuses, so the three cannot disagree.
        /// Null for every other alert: their catalogue query is what runs, or (another built-in handler) they read no
        /// window. Guards: EventWindowLookbackCensusTests, Gated/AlertsPagerAndRoutedQueryRenderTests.
        /// </summary>
        internal static string? ExecutedTextFor(AlertDefinition alert) =>
            string.Equals(alert.QueryMode, "error_log_scan", StringComparison.Ordinal)
                ? BuildErrorLogScanSql(alert.Id, EventWindowSeconds(alert))
                : null;

        private async Task<SpecialHandlerOutcome> ScanErrorLogAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");

                // Count matching error-log lines from the alert's window (its period plus the tolerance,
                // EventWindowSeconds): through xp_readerrorlog when the login may execute it (sysadmin),
                // else through sys.sp_readerrorlog (VIEW SERVER STATE). See BuildErrorLogScanSql's doc
                // comment for both paths.
                var sql = ExecutedTextFor(alert);

                // An id this mode does not map is a non-throwing failure: there is no exception to
                // name, and the caller's fallback sentence about the queryMode is the whole truth.
                if (sql == null) return SpecialHandlerOutcome.NotMeasured();

                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    var result = (await RunAlertQueryAsync(alert, sqlConn, sql)).Scalar;
                    return SpecialHandlerOutcome.Measured(
                        result == null || result == DBNull.Value ? 0 : Convert.ToDouble(result));
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (Exception ex)
            {
                // THIS is the catch that hid the live logon_failure defect: it logged at Debug — which
                // production never emits — and returned a bare null, so the caller had no exception to
                // report and fell back to "queryMode 'error_log_scan' produced no measurement this
                // cycle" for 76 consecutive cycles on three instances. The exception now goes up.
                _logger.LogDebug(ex, "Error log scan failed for alert {AlertId} on {Server}: {Msg}", alert.Id, LogAnon.S(serverName), ex.Message);
                return SpecialHandlerOutcome.Failed(ex);
            }
        }

        /// <summary>
        /// The T-SQL <see cref="CheckIoErrorsAsync"/> runs, extracted as an internal static so a test
        /// can pin the measurement without a live server.
        ///
        /// <para><b>strings-r2-04b (2026-08-28).</b> This handler used to run
        /// <c>SELECT COUNT(*) FROM sys.dm_io_virtual_file_stats(NULL, NULL) WHERE io_stall_read_ms &gt;
        /// 5000 OR io_stall_write_ms &gt; 5000</c>, a count of files whose LIFETIME cumulative stall
        /// exceeds five seconds, which every server accumulates simply by running. Against the
        /// <c>io_error</c> definition's unit "event", operator greater_than and warning threshold 1,
        /// that made a Critical alert named "SQL Server has encountered an I/O error on a database
        /// file" fire continuously on healthy instances. PROVED on <c>.\new2022</c> 2026-08-28: the old
        /// query returned 14 of 33 files on an instance that had been up 96 minutes, while
        /// <c>msdb.dbo.suspect_pages</c>, the record SQL Server actually writes when it cannot read a
        /// page, held zero rows. A permanent Critical on a healthy server trains operators to ignore
        /// the alert, so it is worse than no alert.</para>
        ///
        /// <para>What it measures now: unrepaired suspect pages. SQL Server inserts a row here on
        /// error 823 or 824, and event types 1, 2 and 3 are the unresolved ones (I/O error, bad
        /// checksum, torn page); 4, 5 and 7 mean restored, repaired by DBCC, or deallocated and are
        /// deliberately excluded, so a page that has been fixed stops firing. PROVED on
        /// <c>.\new2022</c> in a rolled-back transaction: zero on the healthy instance, 1 with one
        /// event-type-2 row seeded, still 1 after adding an event-type-5 row (the repaired row does not
        /// count), and back to zero after rollback.</para>
        ///
        /// <para>BOUNDARY, stated rather than hidden: this does not see error 825, the transient
        /// read-retry that succeeded, because SQL Server records that in the error log and never in
        /// this table. The alert's description says so in the same words.</para>
        ///
        /// <para>This handler is reached only by an INSTALLED definition that still carries
        /// <c>queryMode: "io_error_check"</c>. The shipped definition no longer does: its honest SQL
        /// now lives in the config's own <c>query</c> field, where an operator editing it changes what
        /// runs. The handler is fixed all the same, because an install whose <c>io_error</c> was edited
        /// matches no superseded signature and is therefore never re-based.</para>
        /// </summary>
        internal static string BuildIoErrorCheckSql() =>
            "SELECT COUNT(*) FROM msdb.dbo.suspect_pages WHERE event_type IN (1, 2, 3)";

        private async Task<SpecialHandlerOutcome> CheckIoErrorsAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");
                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    var result = (await RunAlertQueryAsync(alert, sqlConn, BuildIoErrorCheckSql())).Scalar;
                    return SpecialHandlerOutcome.Measured(
                        result == null || result == DBNull.Value ? 0 : Convert.ToDouble(result));
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (Exception ex)
            {
                // Reading msdb can fail on permissions alone. That is "we could not measure", which
                // the caller turns into Unknown - never a fabricated zero that would read as healthy.
                //
                // Demoted Warning -> Debug deliberately (logon-failure-unmeasurable): this ran on EVERY
                // cycle, so a permissions problem wrote one Warning every 30 seconds for as long as it
                // lasted. The caller now writes one Warning per EPISODE carrying this same exception's
                // type and message, so the operator gains the cause and loses the flood.
                _logger.LogDebug(ex, "I/O error check failed on {Server}", LogAnon.S(serverName));
                return SpecialHandlerOutcome.Failed(ex);
            }
        }

        /// <summary>
        /// The SQL <see cref="CountDeadlocksAsync"/> runs: ONE row, the running total of the
        /// <c>Number of Deadlocks/sec</c> <c>_Total</c> counter (the same predicate the standard <c>deadlock_rate</c>
        /// alert reads). Internal so a test can pin it.
        ///
        /// <para><b>Why not the system_health ring buffer any more (lane alerts-blind-under-load, brief R3, critic
        /// C1).</b> The query this replaced counted <c>xml_deadlock_report</c> events in the ring buffer's XML. PROVED
        /// 2026-10-14 on <c>MSI\NEW2022</c> and <c>MSI\OLD2017</c>: the ring buffer's <c>target_data</c> is truncated
        /// on both (OLD2017 8,382,384 bytes) and its XML view drops the NEWEST events, so of 7 deadlocks made on
        /// NEW2022 it showed 0, and the alert's own query read 0 at 132 s after a deadlock, while this counter rose by
        /// exactly 1 per deadlock. Under load it also timed out (17 of 34 "can no longer be evaluated" episodes in the
        /// 2026-10-13 W2 run). A counter read is one row and does not time out. Evidence: meta
        /// <c>C:\temp\lanes\alerts-blind-under-load\critic\p1*.out</c>.</para>
        /// </summary>
        internal static string BuildDeadlockCounterSql() =>
            "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE object_name LIKE N'%Locks%' AND counter_name = N'Number of Deadlocks/sec' AND instance_name = N'_Total'";

        /// <summary>
        /// <c>deadlock_count</c>: deadlocks since the previous check, measured from the counter
        /// (<see cref="BuildDeadlockCounterSql"/>) through <see cref="DeadlockCounterWindow"/> over the alert's window,
        /// <see cref="EventWindowSeconds"/> (its period plus the tolerance; lane bundle-alert-windows, 2026-10-26, it was a
        /// fixed 5 minutes, which at a 15-minute period pruned every earlier sample and read Unknown for ever). With
        /// samples one period apart the baseline is the previous sample, so the value is the counter's rise since then
        /// (an event count against the shipped thresholds). The first sample after a start, a gap longer than the window,
        /// or a counter reset reads NOT-YET-MEASURABLE, never 0 (<see cref="SpecialHandlerOutcome.NotYetMeasurable"/>).
        /// </summary>
        private async Task<SpecialHandlerOutcome> CountDeadlocksAsync(AlertDefinition alert, ServerConnection connection, string serverName)
        {
            try
            {
                var connStr = connection.GetConnectionString(serverName, "master");
                var (sqlConn, pooled) = await RentConnectionAsync(connStr);
                try
                {
                    var result = (await RunAlertQueryAsync(alert, sqlConn, BuildDeadlockCounterSql())).Scalar;
                    // No row (the counter is absent, e.g. a platform without it) is "we could not measure": no value
                    // and nothing caught, so the caller records the failure and the alert reads Unknown.
                    if (result == null || result == DBNull.Value) return SpecialHandlerOutcome.NotMeasured();

                    var reading = _deadlockWindow.Observe(serverName, Convert.ToDouble(result), DateTime.UtcNow,
                        TimeSpan.FromSeconds(EventWindowSeconds(alert)));
                    if (reading.Count is double count)
                    {
                        if (reading.CoveredSeconds < EffectiveFrequencySeconds(alert))
                            _logger.LogDebug("Deadlock count on {Server} covers a partial window of {Seconds:F0} s (history is still filling)",
                                LogAnon.S(serverName), reading.CoveredSeconds);
                        return SpecialHandlerOutcome.Measured(count);
                    }
                    return SpecialHandlerOutcome.NotYetMeasurable(reading.NotMeasuredReason!);
                }
                finally { ReturnOrDispose(sqlConn, connStr, pooled); }
            }
            catch (Exception ex)
            {
                // Debug, not Warning, for the same reason as CheckIoErrorsAsync above: this is the
                // per-cycle repeat. The caller names this exception once per episode at Warning.
                _logger.LogDebug(ex, "Deadlock count check failed on {Server}", LogAnon.S(serverName));
                return SpecialHandlerOutcome.Failed(ex);
            }
        }

        private async Task EvaluateAlertOnServerAsync(
            AlertDefinition alert,
            ServerConnection connection,
            string serverName,
            AlertGlobalDefaults globalDefaults,
            ServerReachabilityProbe? reach = null)
        {
            var stateKey = StateKey(alert.Id, serverName);

            try
            {
                // Skip alerts tagged as unsupported on Azure SQL DB / Managed Instance
                if (alert.RequiresOnPrem && _health != null && _health.IsAzureSql(serverName))
                {
                    // Reachability stays Undetermined: nothing was attempted against the server.
                    _logger.LogDebug("Skipping alert {AlertId} on {Server} — not supported on Azure SQL", alert.Id, LogAnon.S(serverName));
                    return;
                }

                var raw = await ExecuteAlertQueryAsync(alert, connection, serverName, reach);

                // A query completed — this is the one place in this method that proves the server is
                // up and answering, and it is the ONLY thing entitled to close the circuit.
                reach?.MarkReached();

                // THE MEASUREMENT CLOCK, stamped HERE: the first point at which the standard query has
                // COMPLETED without throwing, and ABOVE the value/no-value split below, so both of
                // those routes carry it (owner's ruling 2026-09-17, "a completed query counts"). Every
                // route that does not reach this line stamps nothing: the RequiresOnPrem skip above,
                // and a throw, timeout or cancellation inside ExecuteAlertQueryAsync, which lands in
                // the catches below. An open breaker never enqueues this method at all.
                //
                // A result emptied by PERMISSIONS would also complete. So the shipped alerts that read
                // other sessions open with guard G4 (THROW 50005 when the login cannot see other
                // sessions' requests), and the one that reads the event sessions with guard G5 (THROW
                // 50008): a login without VIEW SERVER STATE lands in the SqlException catch
                // below and reads Unknown, never a NULL or a 0. Guarded by
                // AlertServerStateGuardCensusTests.
                //
                // The value path stamps AGAIN, in ApplyObservedValueAsync. That double write is
                // intended and harmless (the same instant, give or take the apply): that method is a
                // firing path in its own right, also reached directly through ObserveAndApplyAsync, and
                // AlertStampKeyCensusTests.Axis4_everyFiringPathWritesTheMeasurementClock requires
                // every firing path to reach RecordServerEvaluation itself.
                RecordServerEvaluation(alert.Id, serverName, DateTime.UtcNow);

                ClearEvaluationFailure(stateKey); // query succeeded — clear any prior failure record

                if (raw == null)
                {
                    // The query COMPLETED and returned no value: no rows, or a NULL scalar. That is
                    // NOT zero and NOT a reading within threshold, so nothing is compared and no alert
                    // state changes - not its value, not its hit count, not the fire or clear decision
                    // (strings-r2-05: the windowed latency alerts reach this path legitimately whenever
                    // fewer than 20 I/Os completed in the window (INV-D2)). The reason is said out loud, because an absence
                    // that states no reason is indistinguishable from an alert that measured a clean
                    // result.
                    //
                    // But the server ANSWERED, and the auto-clear clock was stamped above, by the
                    // owner's ruling of 2026-09-17: "a completed query counts". Shipped alerts return
                    // NULL precisely when the server is healthy - blocking_process and
                    // agent_job_long_running take a MAX over an empty set - so an alert that fired and
                    // then went quiet arrives here on every healthy cycle. While only a value stamped,
                    // before, because this is the normal cycle of every such alert.
                    _logger.LogDebug(
                        "Alert {AlertId} on {Server}: its query completed and returned no value (no rows, or a NULL scalar). No comparison was made and the alert's state is unchanged, and this is not evidence the server is healthy against this alert's thresholds. The server answered, so the auto-clear clock was refreshed (ruling 2026-09-17: a completed query counts)",
                        alert.Id, LogAnon.S(serverName));
                    BreakBreachRun(stateKey);   // no value: a breach in progress is no longer known to last
                    return;
                }

                await ObserveAndApplyAsync(alert, serverName, raw.Value, DateTime.UtcNow, connection);

            }
            catch (AlertQueryUnderLoadException underLoad)
            {
                // lane alerts-blind-under-load (brief R1/R7): the server held the connection open and did not answer
                // within the base budget (and the retry, when one was allowed). The record and the once-per-episode
                // Warning carry the one wording; no exception object rides the line, because the driver's "Execution
                // Timeout Expired" is the generic text this state replaces.
                //
                // R8, REPORT ONLY, NOTHING CHANGED: the breaker is told exactly what it was told before this lane, the
                // driver's own -2 SqlException. ServerAnswerClassifier reads a command timeout as NOT an answer
                // (ServerAnswerClassifier.cs, CommandTimeoutNumber), so this still counts toward opening the circuit.
                reach?.MarkFailed(underLoad.LastTimeout);
                if (RecordEvaluationFailure(stateKey, alert.Id, serverName, DescribeEvaluationFailure(underLoad))) // INV-RA
                    _logger.LogWarning("Alert {AlertId} on {Server}: {Reason}", alert.Id, LogAnon.S(serverName), underLoad.Message);
                else
                    _logger.LogDebug("Alert {AlertId} still under load on {Server}: {Reason}", alert.Id, LogAnon.S(serverName), underLoad.Message);
            }
            catch (Microsoft.Data.SqlClient.SqlException sqlEx)
            {
                // Connection failures and SQL errors are expected (server offline, AG not configured, etc.)
                // Log at Debug to avoid spamming the log on every evaluation cycle — but still record the
                // failure so AlertsNoc can render this server as Unknown instead of silently Ok (#68 LEG 2).
                // This handler deliberately does NOT rethrow; the breaker is told via `reach` instead.
                // logon-failure-unmeasurable (2026-09-09): the STANDARD path had the same readability
                // hole as the special path — Debug per cycle, and a durable reason with no exception
                // type. It now names the cause at Warning once per episode and repeats at Debug.
                //
                // Invariant B (2026-09-19): this catch used to write Unreachable for EVERY SqlException,
                // so a healthy server that REFUSED a login without VIEW SERVER STATE (42 of 65 standard
                // alerts on NEW2022) counted three refusals as three breaker failures and was backed
                // off. The probe now carries the exception and the shared classifier decides: refused
                // or answered-with-a-THROW is Reached; transport, login and command-timeout errors stay
                // Unreachable. The failure record below is unconditional either way, so a refused alert
                // still reads Unknown, never Ok.
                reach?.MarkFailed(sqlEx);
                var sqlReason = DescribeEvaluationFailure(sqlEx);
                if (RecordEvaluationFailure(stateKey, alert.Id, serverName, sqlReason))
                    _logger.LogWarning(sqlEx, "Alert {AlertId} can no longer be evaluated on {Server}: {Reason}. Its state reads Unknown, not Ok, until it measures again",
                        alert.Id, LogAnon.S(serverName), sqlReason);
                else
                    _logger.LogDebug(sqlEx, "Alert query failed (SQL) {AlertId} on {Server}: {Msg}", alert.Id, LogAnon.S(serverName), sqlEx.Message);
            }
            catch (Exception ex)
            {
                // Reachability stays whatever it already was. A non-SQL exception here is a fault in OUR
                // logic (threshold maths, notification dispatch, history write), not evidence about the
                // server — opening the circuit on it would suppress polling of a healthy instance.
                var reason = DescribeEvaluationFailure(ex);
                if (RecordEvaluationFailure(stateKey, alert.Id, serverName, reason))
                    _logger.LogWarning(ex, "Failed to evaluate alert {AlertId} on {Server}: {Reason}", alert.Id, LogAnon.S(serverName), reason);
                else
                    _logger.LogDebug(ex, "Alert {AlertId} is still failing to evaluate on {Server}: {Reason}", alert.Id, LogAnon.S(serverName), reason);
            }
        }

        /// <summary>
        /// Returns the average value of a cached time-series metric over the last 7 days,
        /// excluding the most recent hour (so today's spike doesn't inflate the baseline).
        /// Returns null if insufficient data.
        /// </summary>
        private async Task<double?> GetBaselineAverageAsync(string queryId, string serverName, string? seriesFilter)
        {
            try
            {
                var to = DateTime.UtcNow.AddHours(-1);
                var from = to.AddDays(-7);
                // INVARIANT (A3 gate MUT-04; guard CappedHistoryReadCensusTests): an alert baseline is never computed
                // from a cut read. The average comes from a store aggregate that has no row cap and filters the series
                // in SQL. Until this fix it was taken from the chart read (GetTimeSeriesAsync), which hands back only
                // the newest chart-cap points of ALL series: a window holding more than the cap gave an average of the
                // newest points, or no baseline at all once the series filter ran after the cut.
                var (average, count) = await _cache.GetTimeSeriesAverageAsync(queryId, serverName, from, to, seriesFilter);
                if (count < 10) return null; // not enough data for a meaningful baseline
                return average;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Baseline lookup failed for queryId={QueryId} server={Server}", queryId, LogAnon.S(serverName));
                return null;
            }
        }

        /// <summary>
        /// The one place a number read off a server becomes an alert decision.
        ///
        /// <para>A cumulative counter is a RUNNING TOTAL, not the rate its thresholds describe,
        /// so it is differenced HERE - before the fixed thresholds, the learned fences, the trend
        /// signal, the baseline sampler, the history row and the notification can see anything.
        /// The raw total never becomes the alert's value. Four shipped alerts fired a permanent
        /// Critical after every service restart because it did (2026-08-22 18:17 live burst:
        /// 44,239,320,670 ms of since-startup wait compared to a 15,000 ms threshold).</para>
        ///
        /// <para>When no rate can be computed the cycle produces NO measurement: nothing is
        /// compared, no history row is written, no sample is fed to the baseline, and the reason
        /// is logged. The raw sample is still stored, because it is what the NEXT cycle differences
        /// against. (The auto-clear clock is a different matter: on the standard path the caller
        /// already stamped it when the query completed, because the server answered - owner's
        /// ruling 2026-09-17, "a completed query counts".)</para>
        ///
        /// <para>Internal, and the substitution lives at this call site rather than inside the
        /// decision method, so a test can drive the real path from a raw reading: removing the
        /// substitution here hands the running total straight to the comparison and the test that
        /// asserts a first sample does not fire goes red.</para>
        /// </summary>
        internal async Task ObserveAndApplyAsync(
            AlertDefinition alert, string serverName, double raw, DateTime nowUtc,
            ServerConnection? connection = null)
        {
            AlertObservation observed;
            if (alert.IsCumulativeCounter)
            {
                var previous = await _cache.GetLastRawSampleAsync(alert.Id, serverName);
                observed = ObserveValue(alert, raw, previous?.Raw, previous?.SampledAtUtc, nowUtc);

                // A store that cannot take this sample never gives the next cycle a previous one,
                // so the alert reports not-yet-measured forever: no history row, no active alert,
                // a UI that reads as healthy. Honest, and invisible unless it is said out loud.
                if (!await _cache.SaveLastRawSampleAsync(alert.Id, serverName, raw, nowUtc))
                    _logger.LogWarning(
                        "Alert {AlertId} on {Server} could not store its raw counter sample. Until the cache store is writable this alert can produce NO reading at all, so it cannot fire. It can still clear: its query completes, which refreshes the auto-clear clock, so an Active alert it raised earlier auto-resolves once it has gone three intervals without firing. Neither its silence nor that clear is evidence that the server is healthy",
                        alert.Id, LogAnon.S(serverName));
            }
            else
            {
                observed = new AlertObservation(raw, null);
            }

            if (observed.Value == null)
            {
                _logger.LogInformation(
                    "Alert {AlertId} on {Server} not measured this cycle: {Reason}. Its query returns a cumulative counter, so nothing was compared and no alert state changed",
                    alert.Id, LogAnon.S(serverName), observed.NotMeasuredReason);
                BreakBreachRun(StateKey(alert.Id, serverName));
                return;
            }

            await ApplyObservedValueAsync(alert, serverName, observed.Value.Value, connection);
        }

        /// <summary>
        /// Everything an evaluation cycle does once it HAS a measurement: record the baseline
        /// sample, work out which of the four bases fired, and update state, history and
        /// notifications. <paramref name="value"/> is the quantity the alert's thresholds
        /// describe - for a cumulative alert that is the computed rate, never the raw counter.
        /// </summary>
        private async Task ApplyObservedValueAsync(AlertDefinition alert, string serverName, double value,
            ServerConnection? connection = null)
        {
            var stateKey = StateKey(alert.Id, serverName);

            // The firing step's own measurement stamp. On the shipped standard cycle this is the
            // SECOND write of the same clock: EvaluateAlertOnServerAsync already stamped it the moment
            // ExecuteAlertQueryAsync returned, a NULL included (owner's ruling 2026-09-17, "a
            // completed query counts"). It stays because this method is a firing path in its own
            // right - ObserveAndApplyAsync reaches it without that caller - and
            // AlertStampKeyCensusTests.Axis4_everyFiringPathWritesTheMeasurementClock requires every
            // firing path to reach RecordServerEvaluation. The double write is intended.
            RecordServerEvaluation(alert.Id, serverName, DateTime.UtcNow);

            // Record sample for IQR baseline (fire-and-forget, no latency impact)
            _baseline?.RecordSample(alert.Id, serverName, value);

            // -- Which of the four bases fired ---------------------------------------
            // 2026-08-05: the message printed alert.Thresholds regardless of what actually
            // fired, so a TREND-only fire on an alert with no fixed thresholds configured
            // rendered "above 0.0" -- a threshold that exists nowhere. The basis is now
            // carried out of the decision block and NAMED in the message.
            FiringBasis? basis = null;

            // 1. Fixed thresholds from the alert definition.
            var isWarning = IsThresholdBreached(value, alert.Thresholds.Warning, alert.Operator);
            var isCritical = alert.Thresholds.Critical.HasValue
                && IsThresholdBreached(value, alert.Thresholds.Critical, alert.Operator);
            if (isWarning || isCritical)
                basis = FiringBasis.Fixed(isCritical
                    ? alert.Thresholds.Critical!.Value
                    : alert.Thresholds.Warning!.Value);

            // 2+3. Learned fence and forecast trend: ONE decision (L1, INV-B1..B7). AlertBaselineService.EvaluateAdaptive
            //      picks the stats row and calls AdaptiveBounds.Decide; this file reads no learned number itself.
            //      Warning only: an adaptive basis never sets isCritical. Census: EvaluatorAdaptiveCallCensusTests.
            if (!isWarning && !isCritical && _baseline != null)
            {
                var adaptive = _baseline.EvaluateAdaptive(alert, serverName, value, DateTime.UtcNow);
                if (adaptive != null) { isWarning = true; basis = adaptive; }
            }

            // Legacy baseline deviation (kept for backwards compat with existing alert configs)
            if (!isWarning && !isCritical
                && alert.BaselineDeviationPercent > 0
                && !string.IsNullOrEmpty(alert.BaselineQueryId))
            {
                var baseline = await GetBaselineAverageAsync(alert.BaselineQueryId, serverName, alert.BaselineSeries);
                if (baseline.HasValue && baseline.Value > 0)
                {
                    var deviationPct = ((value - baseline.Value) / baseline.Value) * 100.0;
                    if (deviationPct >= alert.BaselineDeviationPercent)
                    {
                        isWarning = true;
                        // 4. Legacy deviation: the breach is a PERCENTAGE off a measured
                        //    baseline average, not a level, so both numbers are carried.
                        basis = FiringBasis.Deviation(baseline.Value, deviationPct, alert.BaselineDeviationPercent);
                        _logger.LogDebug("Baseline deviation: {AlertId} on {Server} - current={V:N1}, baseline={B:N1}, deviation={D:N1}%",
                            alert.Id, LogAnon.S(serverName), value, baseline.Value, deviationPct);
                    }
                }
            }

            // Track hit times for escalation window
            var hits = _hitTimes.GetOrAdd(stateKey, _ => new Queue<DateTime>());

            if (isWarning || isCritical)
            {
                // The hold (AlertDefinition.HoldSeconds): a breach that has not lasted long enough opens
                // no episode, whichever basis breached. An alert that is already active updates below.
                if (!ObserveBreachForHold(alert, stateKey) && !_activeStates.ContainsKey(stateKey))
                {
                    LogBreachHeld(alert, serverName, value, stateKey);
                    return;
                }

                // Which numeric threshold actually fired, kept separate from the routed severity so
                // the message names the real threshold even when the declared-severity floor (r1-07)
                // lifts an alert to Critical on its warning threshold.
                var thresholdTier = isCritical ? "Critical" : "Warning";
                // (database_space_full, log_space_full). A deliberate exception to the r1-07 floor, which lifts every
                // other fire of a declared-Critical alert. Guard:
                // AdaptiveBoundsPropertyTests.LearnedAndTrendFiresAreWarning_evenWhenDeclaredCritical.
                // ApplyEscalationForFiringCycle's two severity writes (the restore and the escalate) make any
                // active basis Critical when the operator set escalate: true, because escalation is the
                // operator's own "page harder if unacknowledged" policy for every basis. INV-B3 holds at fire
                // time. Pinned by AdaptiveBoundsPropertyTests.EscalationStillLiftsALearnedFire_byOperatorPolicy.
                var severity = basis?.Kind is AlertBasisKind.LearnedBaseline or AlertBasisKind.TrendAnomaly
                    ? "Warning"
                    : RuntimeSeverity(alert, isCritical);
                // Should be unreachable: every branch above that sets a flag also sets the
                // basis. Unknown() prints no threshold at all rather than inventing one.
                var firingBasis = basis ?? FiringBasis.Unknown();

                // The hit that feeds the escalation window is recorded by
                // ApplyEscalationForFiringCycle at the end of this block, alongside the decision
                // that reads it (special-alerts-escalation-parity, 2026-09-11). Enqueue still
                // happens before the decision; nothing between here and there reads _hitTimes.

                // findings-name-the-object (2026-10-14): the subject of this fire, as on the special path. Null
                // connection (every direct ObserveAndApplyAsync caller in the tests) = no resolver.
                var subject = await ResolveSubjectAsync(alert, serverName, connection);

                if (_activeStates.TryGetValue(stateKey, out var existing))
                {
                    // Already active — increment hit count, update value
                    existing.HitCount++;
                    existing.LastValue = value;
                    existing.LastTriggered = DateTime.UtcNow;
                    existing.Severity = severity;
                    existing.ThresholdValue = firingBasis.Threshold;
                    existing.BasisKind = firingBasis.Kind.ToString();
                    existing.ThresholdTier = thresholdTier;
                    existing.Message = ComposeAlertMessage(alert, serverName, value, firingBasis, thresholdTier, subject);

                    NotifyFiringCycle(alert, existing, stateKey, newEpisode: false);

                    HistoryUpsert(existing);
                }
                else
                {
                    // New alert
                    var state = new AlertState
                    {
                        AlertId = alert.Id,
                        AlertName = alert.Name,
                        ServerName = serverName,
                        Severity = severity,
                        Status = AlertStatus.Active,
                        LastValue = value,
                        ThresholdValue = firingBasis.Threshold,
                        BasisKind = firingBasis.Kind.ToString(),
                        ThresholdTier = thresholdTier,
                        HitCount = 1,
                        FirstTriggered = DateTime.UtcNow,
                        LastTriggered = DateTime.UtcNow,
                        Message = ComposeAlertMessage(alert, serverName, value, firingBasis, thresholdTier, subject)
                    };
                    _activeStates[stateKey] = state;
                    HistoryUpsert(state);

                    NotifyFiringCycle(alert, state, stateKey, newEpisode: true);

                    LogAlertFired(alert, serverName, severity, value, firingBasis);
                }

                // ── Escalation check ───────────────────────────────────
                // Was inline here until special-alerts-escalation-parity (2026-09-11). It is now the
                // shared callee both firing paths call, in the same position it occupied inline.
                ApplyEscalationForFiringCycle(alert, stateKey, serverName);
            }
            else
            {
                // Condition cleared — mark as resolved if was active.
                //
                // THE EPISODE ENDS HERE, outside and BEFORE the TryRemove (fix round, 2026-09-11),
                // for the reason spelt out on the special path: reaching this branch means a value
                // WAS measured this cycle and did not breach, and that ends the episode whether or
                // not a state survived ResolveCleared to be resolved. Inside the arm, a measurement
                // gap followed by a genuine clear left _escalatedEpisodes[stateKey] set forever and
                // the next outbreak could never page. ResolveCleared still does not call this, so
                EndEscalationEpisode(stateKey);
                EndBreachRun(stateKey);

                if (_activeStates.TryRemove(stateKey, out var cleared))
                {
                    CloseEpisode(alert, cleared, stateKey);
                    lock (hits) { hits.Clear(); }

                    LogAlertResolved(alert, serverName);
                }
            }
        }

        /// <summary>
        /// TEST SEAM (InternalsVisibleTo SQLTriage.Tests), the house pattern
        /// <c>ServerConfigScriptService.ConnectionFactoryOverride</c> uses. FOR TESTS ONLY: production
        /// never sets it, so it is null on every shipped path and <see cref="ExecuteAlertQueryAsync"/>
        /// builds its connection string, opens its real connection and runs its real command.
        ///
        /// <para><b>What it replaces: the raw scalar, and nothing else.</b> When set,
        /// <see cref="ExecuteAlertQueryAsync"/> consults it at the one point where the real path takes
        /// the object <c>ExecuteScalarAsync</c> returns, and uses what it yields as that object: a boxed
        /// number, <c>DBNull.Value</c> (a query that returned a NULL scalar), or null (a query that
        /// returned no rows). Whatever it throws escapes from that same point, as the real call's
        /// exception would. No connection string is built and no connection is opened. Everything
        /// after that point in <see cref="ExecuteAlertQueryAsync"/> runs for real: the null and DBNull
        /// mapping, <c>Convert.ToDouble</c>, and the finally, which then has no connection to return.
        /// So does everything around the method: the reachability verdict and the breaker in
        /// <see cref="ThrottledEvaluateAsync"/>, the measurement stamp,
        /// <see cref="ClearEvaluationFailure"/>, both catches and the whole value path.</para>
        ///
        /// <para><b>Why it yields the RAW object (fix round 2 review, 2026-09-17).</b> Its first shape
        /// returned an already-mapped reading from the top of the method, so no test that used it ran
        /// the mapping. That mapping is load-bearing: a reviewer measured the shipped blocking_process and
        /// agent_job_long_running queries returning DBNull from ExecuteScalar on a healthy server, on
        /// both local instances, and Convert.ToDouble of DBNull throws InvalidCastException. If the
        /// mapping tested for null alone, every healthy cycle of those alerts would land in the general
        /// catch as an evaluation failure and stamp nothing, and a seam above the mapping would keep
        /// every test green. The R1 test therefore answers DBNull.Value, and null as a second case.</para>
        ///
        /// <para><b>Why it exists (alert-stamp-key-per-server fix round 2, 2026-09-17).</b> Invariant
        /// I1 is about which ROUTES out of a standard query stamp the measurement clock - completed
        /// with a value, completed with NULL, threw - and a unit test cannot make a real server return
        /// NULL, or throw, on demand. Used by these tests in AlertStampKeyPerServerTests:
        /// R1_aStandardQueryThatCompletesWithNullStampsTheClock_soAStaleStateIsCleared,
        /// I1_aStandardQueryThatThrowsStampsNothing_soAStaleStateSurvives,
        /// I2_aServerRemovedFromMonitoringLeavesNoKeyInAnyPerServerCollection,
        /// I2_anEnabledServerThatWasNotMeasuredThisCycleIsNeverPruned and
        /// I2_anEmptyEnabledSetIsNotEvidenceThatAnythingWasRemoved.</para>
        /// </summary>
        internal Func<AlertDefinition, string, Task<object?>>? StandardQueryOverrideForTests { get; set; }

        /// <summary>Test seam (the house pattern, like <see cref="StandardQueryOverrideForTests"/>; production never sets
        /// it): the special path's measured value, so a test can drive a built-in-handler alert to a measured CLEAR without
        /// a server (lane alert-cadence-tiers, AlertReminderCadenceTests). Null = the real handler runs.</summary>
        internal Func<AlertDefinition, string, Task<double>>? SpecialValueOverrideForTests { get; set; }

        /// <summary>
        /// Runs a standard alert's query and returns the value its thresholds are compared against.
        ///
        /// <para><b>INVARIANT: THE VALUE IS THE FIRST COLUMN OF THE FIRST ROW OF THE FIRST RESULT SET,
        /// AND NOTHING ELSE.</b> <c>ExecuteScalarAsync</c> never reads past the first result set, and
        /// nothing in this file calls <c>NextResult</c>. A query that returns an earlier result set -
        /// a stray <c>SELECT 1</c>, a <c>SELECT</c> of a variable, a bare <c>EXEC</c> - hands that
        /// earlier value to the thresholds, whatever its last statement computes.
        /// fire. So every ENABLED shipped standard query must return at most one client-visible result
        /// set on any path, and at least one on some path, whose first column is the value:
        /// AlertQueryResultSetCensusTests walks each
        /// one with ScriptDom and goes red otherwise, and AlertQueryPropertyNameCensusTests refuses a
        /// <c>SERVERPROPERTY</c>-family name that nobody proved returns non-NULL (the
        /// <c>connection_count</c> half of the same lane). A new site that executes alert query text
        /// must read the same value this method reads, or say why it does not.</para>
        /// </summary>
        private async Task<double?> ExecuteAlertQueryAsync(
            AlertDefinition alert,
            ServerConnection connection,
            string serverName,
            ServerReachabilityProbe? reach = null)
        {
            // The test seam, read once. It is null in production, so the else branch below is the
            // only one ever taken there. When a test sets it, it stands in for the SQL round trip
            // ALONE - no connection string, no connection, no command - and the object it yields
            // goes through the same mapping below as a real scalar. See StandardQueryOverrideForTests.
            var scalarOverrideForTests = StandardQueryOverrideForTests;
            string? connString = null;
            System.Data.IDbConnection? sqlConn = null;
            var pooled = false;
            try
            {
                object? result;
                if (scalarOverrideForTests != null)
                {
                    // The seam stands for a command on an OPEN connection (INV-R11b).
                    reach?.MarkConnectionOpened();
                    result = await scalarOverrideForTests(alert, serverName);
                }
                else
                {
                    // lane bundle-alert-round-trips (member B): a member of a shared-DMV group due with a peer on this server
                    // this cycle takes its answer from ONE batched round trip. Batching is OFF while the seam above is set
                    // (critic C16). Null = run alone, below, exactly as before the lane.
                    var batched = await TakeBatchedAnswerAsync(alert, connection, serverName);
                    if (batched is not null)
                    {
                        // An answer exists only if the batch's rent returned an OPEN connection and its query completed, so
                        // the mark is as true here as after the rent below (INV-R11b; AlertQueryConnectionPhaseCensusTests).
                        reach?.MarkConnectionOpened();
                        result = batched.Scalar;
                    }
                    else
                    {
                        connString = connection.GetConnectionString(serverName, "master");
                        (sqlConn, pooled) = await RentConnectionAsync(connString);
                        reach?.MarkConnectionOpened();
                        // The one executor (lane alerts-blind-under-load): it loads the session-safety prefix, owns the
                        // budget and the one retry, and throws AlertQueryUnderLoadException when it gives up on a timeout.
                        result = (await RunAlertQueryAsync(alert, sqlConn, alert.Query)).Scalar;
                    }
                }

                if (result == null || result == DBNull.Value) return null;
                return Convert.ToDouble(result);
            }
            finally
            {
                if (sqlConn != null) ReturnOrDispose(sqlConn, connString!, pooled);
            }
        }

        /// <summary>
        /// What a single evaluation cycle actually observed. <see cref="Value"/> null means the
        /// cycle produced NO measurement - not zero, and never the raw counter total. Nothing
        /// downstream (fixed thresholds, learned fences, trend, history, notifications, the
        /// baseline sampler) may run on a null observation.
        /// </summary>
        internal readonly record struct AlertObservation(double? Value, string? NotMeasuredReason);

        /// <summary>
        /// How many seconds of counter movement one unit of this alert's threshold represents.
        /// Taken from the definition's own declared unit, so the number the operator set keeps
        /// the meaning the definition already gave it: "per_minute" thresholds are compared to a
        /// per-minute rate, everything else to a per-second rate. This reads the shipped unit; it
        /// does not retune a shipped threshold.
        /// </summary>
        internal static double RateWindowSeconds(AlertDefinition alert) =>
            string.Equals(alert.Unit, "per_minute", StringComparison.OrdinalIgnoreCase) ? 60.0 : 1.0;

        /// <summary>
        /// Turns a raw reading into the quantity this alert's thresholds describe.
        ///
        /// <para>For an ordinary alert the reading already IS that quantity and comes straight
        /// back. For a cumulative counter (see <see cref="AlertDefinition.IsCumulativeCounter"/>)
        /// the reading is a running total since the SQL Server service started, so the rate is
        /// the difference against the previous sample over the elapsed wall-clock time.</para>
        ///
        /// <para>Three cases produce no measurement rather than a number:</para>
        /// <list type="bullet">
        /// <item>no previous sample - the first cycle after a start, an upgrade, or a purge;</item>
        /// <item>the reading is BELOW the previous one, so the counter reset and the difference
        /// is meaningless. The reason line says that and no more. A SQL Server restart is the
        /// usual explanation but it is not the only one, and it is not what was observed: a
        /// multi-row scalar whose first row changes identity between samples produces the same
        /// signal, and claiming a restart there would be a specific false statement about the
        /// server in a client-facing log;</item>
        /// <item>no wall-clock time elapsed between the samples - dividing by it would be a
        /// fabricated rate (or an infinity).</item>
        /// </list>
        ///
        /// <para>Caveat, stated rather than hidden: these counters move in whole units, so over a
        /// very short interval the computed rate carries the counter's own quantisation error.
        /// The evaluator samples at the alert's frequency (60 s to 6 h in the shipped definitions since the cadence
        /// tiers, lane alert-cadence-tiers 2026-10-15; index_fragmentation once a day) and the baseline seeder at 15 s,
        /// so the shortest real interval is ~15 s.</para>
        /// </summary>
        internal static AlertObservation ObserveValue(
            AlertDefinition alert, double raw, double? prevRaw, DateTime? prevUtc, DateTime nowUtc)
        {
            if (!alert.IsCumulativeCounter) return new AlertObservation(raw, null);

            if (!prevRaw.HasValue || !prevUtc.HasValue)
                return new AlertObservation(null, "first sample since start - a rate needs two");

            if (raw < prevRaw.Value)
                return new AlertObservation(null, "counter reset - the counter is lower than the previous sample, which a SQL Server restart usually explains");

            var seconds = (nowUtc - prevUtc.Value).TotalSeconds;
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
                return new AlertObservation(null, "no wall-clock time elapsed since the previous sample");

            return new AlertObservation((raw - prevRaw.Value) / seconds * RateWindowSeconds(alert), null);
        }

        internal static bool IsThresholdBreached(double value, double? threshold, string op)
        {
            if (!threshold.HasValue) return false;
            return op == "less_than"
                ? value < threshold.Value
                : value > threshold.Value;
        }

        /// <summary>
        /// The range of numbers an alert's own SQL can hand back, read off the query text. Used by the
        /// alert editor (to stop presenting a threshold band where there is no band) and by
        /// AlertNeverFiresTests (to refuse a catalogue whose thresholds no value can reach).
        /// </summary>
        internal enum AlertValueShape
        {
            /// <summary>Anything else. Nothing here can be said about the reachable range.</summary>
            Unknown,

            /// <summary>A yes/no: <c>CASE WHEN ... THEN 1 ELSE 0 END</c>. Only 0 and 1 are reachable.</summary>
            BooleanFlag,

            /// <summary>A cardinality: a <c>COUNT(*)</c>. Zero and one are both reachable.</summary>
            OccurrenceCount,

            /// <summary>A literal. Exactly one value is reachable, whatever the thresholds say.</summary>
            Constant,

            /// <summary>An elapsed time in the alert's unit: continuous, zero upwards, with no "one
            /// occurrence". Its thresholds are a band an author chose, so there is no smallest alertable
            /// value to test against (change Q14, <c>response_time_probe</c>).</summary>
            Duration
        }

        /// <summary>
        /// True for a yes/no-shaped query that answers a LEVEL: its critical threshold is 1 or more, so
        /// 0, 1 and 2 all mean something (os_paging, "Memory Pressure Signal", L1 Q-c: 0 = neither signal,
        /// 1 = one, 2 = both). The alert editor's hint reads this, so the hint can never tell an operator
        /// that such an alert "fires at 0 and stays silent at anything higher". Keyed on DATA (the
        /// thresholds), never on the alert id. Pinned by OsPagingLevelFlagTests.
        /// </summary>
        internal static bool AnswersALevel(AlertDefinition alert)
            => QueryValueShape(alert) == AlertValueShape.BooleanFlag && alert.Thresholds.Critical is >= 1;

        /// <summary>
        /// WHY THIS EXISTS (strings-r2-06, 2026-08-28). <see cref="IsThresholdBreached"/> is STRICT:
        /// <c>value &gt; threshold</c>, never <c>&gt;=</c>. Combine that with a query that can only
        /// return 0 or 1 and a shipped <c>warning: 1</c>, and the alert is silent for ever - 1 is not
        /// greater than 1, and no number an operator can type helps except one below 1. Sixteen shipped
        /// alerts were in exactly that state, four of the enabled ones announcing conditions a DBA
        /// would page on. PROVED live on .\new2022: high_risk_linked_servers returned 1 - the condition
        /// present - and could not fire; implicit_column_conversions likewise; low_compression_success_
        /// rates shipped the literal <c>SELECT 0</c>.
        ///
        /// <para>A further fifteen counted real occurrences with the same <c>warning: 1</c>, so they
        /// needed TWO before saying anything while their own description named one ("A user database
        /// is not in ONLINE state", Critical). Same arithmetic, milder shape, same remedy.</para>
        ///
        /// <para>THIS IS A TEXT READING AND IT IS DELIBERATELY CONSERVATIVE. It answers Unknown for
        /// anything it does not recognise, so the lint that consumes it can only ever fail on a shape
        /// it positively identified. It is not a SQL parser and must not be used as a security or
        /// correctness boundary - it exists to make one specific, mechanical mistake impossible to
        /// re-introduce silently.</para>
        /// </summary>
        internal static AlertValueShape QueryValueShape(AlertDefinition alert)
        {
            if (alert is null) return AlertValueShape.Unknown;

            // alert routed to a built-in handler never executes its query field, so reading that text
            // describes nothing. It did harm: the alert editor shows this reader's answer under the
            // threshold box, and the inert "SELECT 1 AS value" read as Constant, so instance_unreachable
            // and machine_unreachable (both Critical) told the operator no threshold could make them
            // fire and to turn them off. The handler's own range is the answer instead. Guarded by
            // AlertNeverFiresTests.The_shape_reader_answers_for_the_handler_on_every_routed_alert.
            if (IsRoutedToBuiltInHandler(alert)) return SpecialHandlerValueShape(alert.QueryMode);

            var sql = alert.Query;
            if (string.IsNullOrWhiteSpace(sql)) return AlertValueShape.Unknown;

            // Collapse runs of whitespace so the patterns below do not depend on formatting.
            var flat = System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ").Trim();

            // A literal: "SELECT 0", "SELECT 1 AS value", with or without a trailing comment.
            if (System.Text.RegularExpressions.Regex.IsMatch(
                    flat, @"^SELECT\s+-?\d+(\.\d+)?\s*(AS\s+\[?\w+\]?\s*)?(;|--.*)?$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return AlertValueShape.Constant;

            // A yes/no in EITHER direction. The first version of this reader matched the literal
            // substring "THEN 1 ELSE 0 END" and nothing else, which made it blind to the inverted
            // form - and one shipped alert uses it: failed_login_xevent_session answers
            // CASE WHEN EXISTS (...) THEN 0 ELSE 1 END, a boolean capped at 1, against warning 1.
            // The reader returned Unknown, SmallestAlertableValue returned null, and all four lints
            // skipped it, so the guard written to make this class impossible reported green with a
            // member of the class still in the file. Matching both directions is the whole fix.
            if (System.Text.RegularExpressions.Regex.IsMatch(
                    flat, @"\bTHEN\s+(0\s+ELSE\s+1|1\s+ELSE\s+0)\s+END\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return AlertValueShape.BooleanFlag;

            if (System.Text.RegularExpressions.Regex.IsMatch(
                    flat, @"\bCOUNT\s*\(\s*\*\s*\)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return AlertValueShape.OccurrenceCount;

            return AlertValueShape.Unknown;
        }

        /// <summary>
        /// The smallest value that should make this alert speak, or null when nothing useful can be
        /// said about it.
        ///
        /// <para>A yes/no answers 1 when its condition holds, and that is the ONLY value it can ever
        /// hand back, so 1 is definitionally the smallest alertable one.</para>
        ///
        /// <para>A COUNT is only "one occurrence" when the number really is a cardinality, so the
        /// alert's declared unit is consulted as well as its query. <c>connection_count</c> is why:
        /// its SQL reads <c>CAST(COUNT(*) AS FLOAT) * 100.0 /</c> the configured user-connection limit,
        /// which the text reader sees as a count and which is in fact a PERCENTAGE with a deliberate
        /// band at 80. Treating 1 as its smallest alertable value would have called a correct alert
        /// which is not a property, so the value was NULL on every server and the alert could never
        /// fire; AlertQueryPropertyNameCensusTests now refuses a property name nobody proved live.)</para>
        /// </summary>
        /// <summary>
        /// The range a BUILT-IN handler can hand back, per <c>queryMode</c>. Read off the handlers in
        /// this file, each named beside its mode, so the lint can see the alerts whose query field is
        /// dead text.
        ///
        /// <para>WHY THIS EXISTS (2026-08-28, the fix round on this lane's own cluster 1). The first
        /// version of <see cref="SmallestAlertableValue"/> returned null for every queryMode alert,
        /// on the true observation that the query field is text nobody executes. But "we cannot read
        /// the shape off the query" is not "the alert has no shape" - the shape is in the HANDLER.
        /// Exempting the whole class by construction hid three members of the very defect the lint
        /// was written for: <c>instance_unreachable</c> and <c>machine_unreachable</c> (both Critical,
        /// both enabled) shipped warning 1 while <see cref="CheckConnectivityAsync"/> returns exactly
        /// 1 for an unreachable server, so 1 &gt; 1 was false and a down instance produced silence;
        /// and <c>deadlock</c> shipped warning 1 while <c>CountDeadlocksAsync</c> returns 1 for a
        /// single deadlock, under a description reading "One or more deadlocks detected". PROVED by
        /// execution, not read: <c>SpecialAlertPathNeverFiresTests</c> drives the shipped definitions
        /// through <see cref="EvaluateSpecialAlertAsync"/> against a dead endpoint.</para>
        ///
        /// <para><c>registry_check</c> is Unknown DELIBERATELY and is the reason this returns a shape
        /// rather than a bool. <see cref="CheckPowerPlanAsync"/> answers 0.0 healthy, 2.0 unhealthy and
        /// SQL NULL when the scheme cannot be read - a two-state code with a gap, not a 0/1 flag and
        /// not a cardinality. <c>windows_power_plan</c>'s warning of 1 sits in that gap on purpose, so
        /// calling it a BooleanFlag would make the "no threshold of exactly 1" lint cry wolf on a
        /// correct alert.</para>
        /// </summary>
        internal static AlertValueShape SpecialHandlerValueShape(string? queryMode) => queryMode switch
        {
            // CheckConnectivityAsync: return 0 on a successful SELECT 1, return 1 from the catch.
            "connectivity_check" => AlertValueShape.BooleanFlag,
            "host_connectivity_check" => AlertValueShape.BooleanFlag,

            // CountDeadlocksAsync / ScanErrorLogAsync / CheckIoErrorsAsync: a COUNT(*), zero upwards.
            "deadlock_count" => AlertValueShape.OccurrenceCount,
            "error_log_scan" => AlertValueShape.OccurrenceCount,
            "io_error_check" => AlertValueShape.OccurrenceCount,

            // MeasureResponseTimeAsync: elapsed milliseconds for a SELECT 1 round trip, timed in the app
            // on a connection already in hand.
            // Continuous and zero upwards; a failed probe is null, never a reading. A band, not a flag.
            "response_time_probe" => AlertValueShape.Duration,

            // CheckPowerPlanAsync: 0.0 / 2.0 / null. See the paragraph above.
            "registry_check" => AlertValueShape.Unknown,

            _ => AlertValueShape.Unknown
        };

        internal static double? SmallestAlertableValue(AlertDefinition alert)
        {
            if (alert is null) return null;

            // QueryValueShape answers for what the evaluator runs: for an alert routed by queryMode
            // (IsRoutedToBuiltInHandler) that is the handler's range, SpecialHandlerValueShape, never the
            // inert query field. One reader, so this lint and the alert editor's hint cannot disagree.
            return QueryValueShape(alert) switch
            {
                AlertValueShape.BooleanFlag => 1.0,
                AlertValueShape.OccurrenceCount when IsCardinalityUnit(alert.Unit) => 1.0,
                // A duration is a band: there is no single occurrence whose smallest value to test.
                AlertValueShape.Duration => null,
                _ => null
            };
        }

        private static bool IsCardinalityUnit(string? unit) =>
            string.Equals(unit, "count", StringComparison.OrdinalIgnoreCase)
            || string.Equals(unit, "event", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The severity a fired alert is routed and displayed at. The critical threshold escalates
        /// it to Critical, and — the r1-07 fix — the alert's own declared catalogue severity is a
        /// FLOOR beneath it: an alert the catalogue calls Critical never fires below Critical.
        ///
        /// <para><b>Why (2026-08-26).</b> Runtime severity was <c>isCritical ? "Critical" :
        /// "Warning"</c> from thresholds alone, and the per-alert Severity control persisted to
        /// <c>alert-definitions.json</c> was read by nothing. 34 of 74 enabled alerts carry only a
        /// warning threshold, so a shipped-Critical alert — <c>instance_unreachable</c>,
        /// <c>database_unavailable</c>, <c>machine_unreachable</c>, <c>ag_failover</c> — could never
        /// produce runtime Critical, and every severity-gated channel (PagerDuty, ServiceNow,
        /// WhatsApp default <c>MinimumSeverity: "critical"</c>) dropped it silently. Honouring the
        /// declared severity as a floor makes the control real and stops the silent drop; it fails
        /// safe (a severity is only ever raised, never lowered — see the third-state-downgrade
        /// lesson), so it cannot suppress delivery. Only an explicit "critical" declaration lifts the
        /// floor; reconciling the catalogue vocabulary with the 2-level runtime tier
        /// (Warning/Critical) beyond that is left to the owner.</para>
        ///
        /// <para><b>Correction (special-alerts-escalation-parity, 2026-09-11).</b> This paragraph
        /// used to name the catalogue vocabulary as "Info/Low/Medium/High/Critical". Measured against
        /// the shipped <c>Config/alert-definitions.json</c> that is wrong twice over: the 80 seeded
        /// alerts declare exactly two severities, <c>Warning</c> (66) and <c>Critical</c> (14), so the
        /// level 66 of them actually use was the one level the sentence omitted, and the four it did
        /// name are used by none. A reader sizing "5-level catalogue vs 2-level runtime" as a real gap
        /// was reading a gap that does not exist in the shipped data.</para>
        /// </summary>
        internal static string RuntimeSeverity(AlertDefinition alert, bool criticalThresholdCrossed)
        {
            var declaredCritical = string.Equals(alert.Severity, "critical", StringComparison.OrdinalIgnoreCase);
            return criticalThresholdCrossed || declaredCritical ? "Critical" : "Warning";
        }

        /// <summary>
        /// THE ONE PLACE the "Alert fired" line is written, for every path that fires an alert.
        ///
        /// <para><b>special-alerts-fire-silently (2026-09-10).</b> Until this lane there was a single
        /// inline emit, in <c>EvaluateAlertAsync</c>&#39;s new-alert branch, and the special/queryMode
        /// path in <c>EvaluateSpecialAlertAsync</c> had none - it upserted history and dispatched a
        /// notification in total log silence. Seven shipped alerts route through that path, four of them
        /// Critical (instance_unreachable, machine_unreachable, error_log_fatal, windows_power_plan), so
        /// an unreachable instance paged the operator and left NOTHING in the log a support engineer
        /// could read afterwards. It also cost this project a working conclusion: the lane that found it
        /// first read the log silence as "the alert does not fire", and was wrong.</para>
        ///
        /// <para><b>Why a helper rather than a second copy of the line.</b> A duplicated format string
        /// is how two paths drift, and a log PARSER must see one format - today the shape is
        /// <c>Alert fired: {AlertName} on {Server} ({Severity}) - value: {Value} - basis: {Basis}{Threshold}{DryRun}</c>.
        /// Everything up to and including the value is unchanged from the older shape quoted in this
        /// repo&#39;s own test prose (AlertBaselineFenceDirectionTests) off real service output, so a
        /// reader that matches the start of the line still finds it. Routing both paths through here
        /// also makes <see cref="LogAnon"/> non-optional: a future path cannot leak a real server name
        /// into the log by forgetting to anonymise. The parameters are the caller&#39;s own locals rather
        /// than the AlertState, as they were when the emit was first moved here (2026-09-10).</para>
        ///
        /// <para><b>Why the line names its basis (alert-learning-L0, 2026-09-27).</b> The alert store
        /// overwrites basis_kind on every breach cycle, so once an alert has fired again no stored
        /// record says which rule sent its FIRST notification (stage A, finding F1); this line is
        /// written once, at that first fire, so it is the one place that can. <c>{Basis}</c> is the
        /// <see cref="AlertBasisKind"/> member name as a STRING - the store&#39;s own vocabulary, so a
        /// log line joins to a history row with no mapping - and never the enum itself, which the
        /// service&#39;s Serilog renderer (<c>{Message:lj}</c>) prints inside quotes. <c>{Threshold}</c> is
        /// <c>, threshold: N</c> in invariant culture when that basis carries a threshold (fixed and
        /// learned) and empty otherwise; it is a string because a null double renders differently in
        /// the two logging renderers. Each caller passes the SAME <see cref="FiringBasis"/> it stored
        /// into the new AlertState for this fire. The parameter is required, with no default and no
        /// overload, so the compiler makes every caller choose one. What the compiler cannot see - a
        /// caller passing the wrong basis - is caught by pins that compare the line with the state the
        /// evaluator built: on the special path by
        /// SpecialAlertFireIsVisibleTests.SpecialCriticalTierFire_namesTheCriticalThresholdItCrossed
        /// (a critical-tier fire, so the right basis differs from a Fixed(0) placeholder), and on the
        /// standard path by AlertFiredLineNamesItsBasisTests (one pin per basis; one rendered through
        /// Serilog, which catches the enum passed unconverted; one under de-DE, which catches a
        /// current-culture threshold). The source checks in SpecialAlertFireIsVisibleTests scan
        /// characters: tripwires, not the guarantee.</para>
        ///
        /// <para><b>Cardinality is deliberate: FIRST FIRE ONLY.</b> Neither re-fire branch logs, on
        /// either path. That is the standard path&#39;s behaviour as written and this lane matches it
        /// rather than inventing: an alert re-evaluating every 60 s would otherwise write a Warning per
        /// cycle for the life of the incident. The line is written under dry run too, tagged [DRY RUN],
        /// because dry run suppresses the SIDE EFFECTS and not the account of them.</para>
        /// </summary>
        private void LogAlertFired(AlertDefinition alert, string serverName, string severity, double value, FiringBasis basis)
        {
            _logger.LogWarning("Alert fired: {AlertName} on {Server} ({Severity}) - value: {Value} - basis: {Basis}{Threshold}{DryRun}",
                alert.Name, LogAnon.S(serverName), severity, value,
                basis.Kind.ToString(),
                basis.Threshold is double threshold ? ", threshold: " + threshold.ToString(CultureInfo.InvariantCulture) : "",
                _dryRun ? " [DRY RUN]" : "");
        }

        /// <summary>
        /// The counterpart, and the same lane: the one place "Alert resolved" is written by an
        /// evaluation path. The special path cleared its state, resolved the history row and removed the
        /// notify stamp without a word, so an operator reading the log saw a fire that never ended.
        /// <para>NOT covered by this helper, and left deliberately: <see cref="ResolveCleared"/>, the
        /// stale-state sweeper, also resolves silently. It is silent for BOTH paths, so it is symmetric
        /// and outside this lane - recorded rather than fixed here.</para>
        /// </summary>
        private void LogAlertResolved(AlertDefinition alert, string serverName) =>
            _logger.LogInformation("Alert resolved: {AlertName} on {Server}", alert.Name, LogAnon.S(serverName));

        /// <summary>
        /// THE ONE PLACE an episode that was MEASURED clear, or swept as stale, is closed (I4, lane alert-cadence-tiers,
        /// 2026-10-15): status, instant, history row, notify stamp, and the resolved note. Its callers are exactly the
        /// three closes that may tell a channel: the special path's measured clear, the standard path's measured clear
        /// and <see cref="ResolveCleared"/>. <see cref="PruneUnmonitoredAlertKeys"/> (nothing measured it) and the startup
        /// repair of stranded cumulative rows (no state in this process) close without a note and do not call this.
        /// <para><b>Exactly once.</b> Every caller calls this only when its own <c>_activeStates.TryRemove</c> returned
        /// true, and only one caller can win that removal, so two paths racing one episode send one note.</para>
        /// <para><b>Who gets a note.</b> Only an episode that NOTIFIED a channel: it has a send stamp, its last decision
        /// was not withheld (a quiet cause alert), the alert is not an event alert (<see cref="AlertCadence.EventAlertIds"/>)
        /// and this is not a dry run. It goes to the same routing as the opening (<see cref="AlertRouting.FiringPick"/>),
        /// with no toast. Guards: AlertReminderCadenceTests; the call-site census
        /// AlertEpisodeCloseCensusTests.HistoryResolve_is_called_only_from_the_three_named_closes.</para>
        /// </summary>
        private void CloseEpisode(AlertDefinition alert, AlertState closed, string stateKey)
        {
            var now = NotifyNow();
            closed.Status = AlertStatus.Resolved;
            closed.ResolvedAt = now;
            HistoryResolve(closed.AlertId, closed.ServerName);
            var notified = _lastNotified.TryRemove(stateKey, out _);
            if (!notified || closed.NotifyWithheld || !AlertCadence.SendsResolvedNote(alert.Id) || _dryRun) return;
            _logger.LogInformation("Alert resolved note sent: {AlertName} on {Server}", alert.Name, LogAnon.S(closed.ServerName));
            LastResolvedDispatch = DispatchResolved(alert, closed, now);
        }

        /// <summary>The resolved note's dispatch: the opening's routing, no toast. Only <see cref="CloseEpisode"/> calls it.</summary>
        private Task<IReadOnlyList<ChannelDispatchResult>> DispatchResolved(AlertDefinition alert, AlertState closed, DateTime nowUtc)
            => DispatchAndSurfaceAsync(
                BuildEpisodeNotification(alert, closed, _definitions.GetGlobalDefaults().EmailNotifyingAlerts,
                    AlertNotificationKind.Resolved, nowUtc, reminderEvery: null),
                AlertRouting.FiringPick(alert));

        /// <summary>The last resolved-note dispatch, for a test to await (production discards it).</summary>
        internal Task<IReadOnlyList<ChannelDispatchResult>> LastResolvedDispatch { get; private set; }
            = Task.FromResult<IReadOnlyList<ChannelDispatchResult>>(Array.Empty<ChannelDispatchResult>());

        /// <summary>
        /// TEST SEAM (InternalsVisibleTo SQLTriage.Tests): the clock of the notify cadence, read by
        /// <see cref="NotifyFiringCycle"/> and <see cref="CloseEpisode"/> only. Null in production (DateTime.UtcNow). A test
        /// steps it to compress six hours into one run.
        /// </summary>
        internal Func<DateTime>? NotifyClockForTests { get; set; }

        private DateTime NotifyNow() => NotifyClockForTests?.Invoke() ?? DateTime.UtcNow;

        /// <summary>A7: whether an acknowledged episode stops reminding. Production reads the one constant; a test flips it
        /// to prove Adrian's other answer.</summary>
        internal bool AcknowledgeStopsReminders { get; set; } = AlertCadence.AcknowledgeStopsReminders;

        private static int SeverityRank(string? severity) => severity?.Trim().ToLowerInvariant() switch
        {
            "critical" => 3,
            "warning" => 2,
            _ => 1,
        };

        /// <summary>
        /// Sends the FIRING notification, for every firing path (the four call sites in
        /// <c>EvaluateSpecialAlertAsync</c> and <c>ApplyObservedValueAsync</c> all come through here).
        /// <b>The routing decision is one argument:</b> <see cref="AlertRouting.FiringPick"/>, the
        /// alert's Primary Channel, goes to
        /// <see cref="NotificationChannelService.DispatchAsync(AlertNotification, string?)"/>, where a
        /// blank pick is the global route and a pick is that channel, and email as well when Send
        /// email on trigger is ticked (alert-routing-wiring, 2026-09-25). Remove the argument and
        /// <c>EscalationChannelRoutingTests.TheEngineHandsTheAlertsPrimaryChannelToTheFiringDispatcher</c>
        /// goes red. Only <see cref="NotifyFiringCycle"/> calls this (NotifyPolicyCensusTests). The toast is shown
        /// whether or not the channels are withheld; <paramref name="send"/> false (a quiet cause alert) stops at the toast.
        /// </summary>
        private void DispatchNotification(AlertDefinition alert, AlertState state, bool send,
                                          AlertNotificationKind kind, DateTime nowUtc, TimeSpan reminderEvery)
        {
            ShowEngineToast(false, $"{alert.Name} — {state.ServerName}", state.Message,   // voice-lint:allow pre-existing toast title, unchanged; only the call moved
                critical: state.Severity == "Critical", duration: 6000);        // shown whether or not it is sent
            if (!send) return;
            LastFiringDispatch = DispatchAndSurfaceAsync(
                BuildEpisodeNotification(alert, state, _definitions.GetGlobalDefaults().EmailNotifyingAlerts, kind, nowUtc, reminderEvery),
                AlertRouting.FiringPick(alert));
        }

        /// <summary>THE ONE PLACE a firing cycle decides whether to toast and dispatch (INV-Q1, Q2), for all four
        /// fire sites (new and re-fire, special and standard paths). Due on a new episode, when the cooldown has
        /// elapsed, or at once when this cycle's decision is "send" and the last one withheld (a quiet cause alert
        /// breaking through). Stamps the cooldown whenever it acts, so the toast cadence is the cooldown, as before.
        /// <para>INV-Q2a: the alert's own next-alert delay is the cooldown only when it is above zero. Every shipped
        /// alert carries 0, which the edit form cannot set (its minimum is 1), so 0 means "not set" and falls to the
        /// alert's cooldown or the global one. Before this, 0 made the cooldown zero and an active alert re-sent on
        /// every evaluation.</para>
        /// <para>INV-Q4: the breakthrough reads <c>state.BasisKind</c> and <c>state.ThresholdTier</c>, set by the
        /// caller from THIS cycle's firing basis, never the history row. The <c>Alert sent:</c> line is the
        /// which-rule record of a dispatch. Guards: QuietCauseDispatchTests (QuietThenCriticalBreaksThroughAtOnce among
        /// them) and BreakthroughReadsThisCyclesBasisTests.</para>
        /// <para>INV-RN1 (lane restart-renotify-frequency, 2026-10-09): after the engine reloads an open episode (engine
        /// start, or a hand-back after standing by), its first re-notify is never sent before L + max(cooldown,
        /// EffectiveFrequencySeconds), where L is the episode's last send. The reload restores L but not the scheduler
        /// clock (<c>_lastDueCheck</c>), so the first check after it comes at once; for an alert checked less often than
        /// its cooldown (an hourly check, a 5-minute cooldown) that check re-sent early. The raise applies only to the
        /// first breaching measurement after the reload (<see cref="AlertState.RehydratedAtUtc"/> still set); new
        /// episodes, the breakthrough of a withheld cause alert and escalations are unchanged. The re-notify is at most
        /// one check period later than an uninterrupted engine's, never earlier. Guards:
        /// AlertRestartRefireTests.HourlyCheckAcrossRestart_firstReNotifyIsNeverEarly and
        /// AlertRestartRefireTests.HourlyCheckAcrossHandBack_firstReNotifyWaitsForTheNextCheck.</para></summary>
        private void NotifyFiringCycle(AlertDefinition alert, AlertState state, string stateKey, bool newEpisode)
        {
            // lane alert-restart-refire: every fire site reaches this line on every BREACHING measurement, so this is
            // the one place a reloaded state stops being "never measured in this process" (AlertState.RehydratedAtUtc).
            // INV-RN1 reads it first: this is the first breaching measurement since the reload.
            var firstSinceReload = state.RehydratedAtUtc != null;
            state.RehydratedAtUtc = null;
            // An escalated episode notifies at the cooldown, as before U3, and is never marked withheld.
            var send = state.IsEscalated || AlertRouting.ShouldNotify(alert, _definitions.GetGlobalDefaults().QuietCauseAlerts,
                                                 state.ThresholdTier, state.BasisKind, isEscalation: false);
            var cooldown = alert.NextAlertDelayMinutes is > 0
                ? TimeSpan.FromMinutes(alert.NextAlertDelayMinutes.Value) : _definitions.GetCooldown(alert);
            // INV-RN1: the reload restored the last send but not the scheduler clock, so a continued episode waits at
            // least one check period too. Without this an hourly alert re-sent at once after a restart.
            if (!newEpisode && firstSinceReload)
            {
                var period = TimeSpan.FromSeconds(EffectiveFrequencySeconds(alert));
                if (period > cooldown) cooldown = period;
            }
            // A2 (lane alert-cadence-tiers): due one base tick early. The due clock is stamped at the cycle START and this
            // stamp after the dispatch, so a cycle that ran faster than the opening one measured 21,599 s at the 6 h
            // evaluation and slipped a whole period (to 12 h for a hygiene alert). The tick absorbs that latency.
            var now = NotifyNow();
            var cooldownElapsed = !_lastNotified.TryGetValue(stateKey, out var last)
                || (now - last) >= cooldown - TimeSpan.FromSeconds(_baseTickSeconds);
            // A7: an acknowledged episode gets no reminder (one constant, AlertCadence.AcknowledgeStopsReminders).
            var reminderDue = cooldownElapsed && !(AcknowledgeStopsReminders && state.Status == AlertStatus.Acknowledged);
            // A9: a severity rise inside an open episode is sent at once, as an opening, and restarts the reminder clock.
            var severityRose = !newEpisode && state.LastNotifiedSeverity != null
                && SeverityRank(state.Severity) > SeverityRank(state.LastNotifiedSeverity);
            if (!(newEpisode || reminderDue || severityRose || (send && state.NotifyWithheld))) return;

            if (!send && !state.NotifyWithheld)
                _logger.LogInformation("Alert not sent: {AlertName} on {Server} - a cause alert while quiet cause alerts is on; it is recorded and shown",
                    alert.Name, LogAnon.S(state.ServerName));
            var brokeThrough = send && state.NotifyWithheld;
            // I3/I5: a reminder is a send on an open episode for no other reason than the cooldown; an opening, a
            // breakthrough and a severity rise are all openings (A9).
            var kind = newEpisode || brokeThrough || severityRose ? AlertNotificationKind.Opened : AlertNotificationKind.Reminder;
            state.NotifyWithheld = !send;
            if (send)
                _logger.LogInformation("Alert sent: {AlertName} on {Server} - tier: {Tier} - basis: {Basis}{Why}{DryRun}",
                    alert.Name, LogAnon.S(state.ServerName), state.ThresholdTier, state.BasisKind,
                    brokeThrough ? " - breakthrough" : newEpisode ? "" : severityRose ? " - severity rise" : " - re-notify",
                    _dryRun ? " [DRY RUN]" : "");
            if (!_dryRun) DispatchNotification(alert, state, send, kind, now, cooldown);
            var decidedAt = NotifyNow();
            state.LastNotifiedSeverity = state.Severity;
            _lastNotified[stateKey] = decidedAt;
            // lane alert-restart-refire (INV-RR1): the same instant and the same withheld flag, on the open row, so the
            // next engine continues this cooldown and this breakthrough instead of starting a new episode.
            HistoryStampDelivery(state, lastNotifiedUtc: decidedAt, notifyWithheld: state.NotifyWithheld, escalatedAtUtc: null);
        }

        /// <summary>Every toast the engine raises goes through here, and the community switch-off line is added HERE,
        /// so no caller can forget it (INV-N1). NotifyPolicyCensusTests item (5): ToastBroadcast is called from no other
        /// method of this type (lambdas folded to their owner). Behaviour: CommunityEngineOffTests.</summary>
        private void ShowEngineToast(bool asError, string title, string message, bool critical = false, int duration = 6000,
            bool remoteFailureText = false)
        {
            // INV-LE (lane bundle-lan-error-text): remote failure text (a channel's dispatch detail) is logged once by
            // ToastBroadcast and shows in full only in the desktop window's circuit (each receiving circuit composes it,
            // ToastService.ComposeForThisCircuit); the community switch-off line stays visible either way.
            if (remoteFailureText)
            {
                _toast.ShowErrorDetail(title, message, duration: duration, suffix: IsCommunity ? AlertEngineGate.CommunitySwitchOffLine : null);
                return;
            }
            var text = IsCommunity ? message + " " + AlertEngineGate.CommunitySwitchOffLine : message;
            if (asError) _toast.ShowError(title, text, duration);
            else _toast.ShowAlert(title, text, critical, duration);
        }

        /// <summary>
        /// The last FIRING dispatch, the exact mirror of <see cref="LastEscalationDispatch"/> and kept
        /// for the same reason: production discards it (nothing on the evaluation thread awaits
        /// it), and the escalation on the same cycle is fire-and-forget too, so counting sockets
        /// cannot tell the two dispatches apart. A test awaits this to read where the firing
        /// notification went. Only ever overwritten by the next firing dispatch.
        /// </summary>
        internal Task<IReadOnlyList<ChannelDispatchResult>> LastFiringDispatch { get; private set; }
            = Task.FromResult<IReadOnlyList<ChannelDispatchResult>>(Array.Empty<ChannelDispatchResult>());

        /// <summary>
        /// The notification a FIRST FIRE sends. Extracted 2026-08-23 so the plumb below is
        /// reachable from a test: deleting <c>HitCount = state.HitCount</c> was invisible to the
        /// whole suite while it lived inside a private void.
        /// </summary>
        /// <summary>
        /// I5: THE ONE PLACE <see cref="AlertNotification.Kind"/> is set (lane alert-cadence-tiers). The opening, a
        /// reminder and a resolved note are the firing notification with their kind, the instant, the episode's opening
        /// and the reminder period; the words are added later, once, by <see cref="AlertCadence.LabelForDispatch"/>.
        /// </summary>
        internal static AlertNotification BuildEpisodeNotification(AlertDefinition alert, AlertState state, bool? emailNotifyingAlerts,
            AlertNotificationKind kind, DateTime nowUtc, TimeSpan? reminderEvery)
        {
            var n = BuildFiringNotification(alert, state, emailNotifyingAlerts);
            n.Kind = kind;
            // A4 (R-H4): every episode note names its episode, the opening included, so ServiceNow can find the incident
            // the opening created. FirstTriggered is carried by the history row across a restart.
            n.EpisodeOpenedAtUtc = state.FirstTriggered;
            if (kind == AlertNotificationKind.Opened) return n;
            n.TriggeredAt = nowUtc;
            n.ReminderEvery = kind == AlertNotificationKind.Reminder ? reminderEvery : null;
            return n;
        }

        internal static AlertNotification BuildFiringNotification(AlertDefinition alert, AlertState state, bool? emailNotifyingAlerts = null)
            => new()
            {
                AlertName = alert.Name,
                Metric = alert.Id,
                CurrentValue = state.LastValue,
                ThresholdValue = state.ThresholdValue,
                BasisKind = state.BasisKind,
                // N-1 (2026-08-22): the real count, which this state has always held and never
                // passed on. The rendered email printed a hard-coded "1" before this line existed.
                HitCount = state.HitCount,
                Severity = state.Severity.ToLowerInvariant(),
                InstanceName = state.ServerName,
                Message = state.Message,
                TriggeredAt = state.LastTriggered,
                // INV-E1: the one email rule. With the global route undecided (null) this is the alert's own tick.
                SendEmail = AlertRouting.FiringEmailWanted(alert, emailNotifyingAlerts),
                // A4 (R-H3): the unlabelled name an incident channel keys its incident on (IncidentChannelLifecycleTests).
                IncidentKey = alert.Name,
            };

        /// <summary>
        /// THE ONE PLACE escalation is decided, for every path that fires an alert - and the one
        /// place the escalation-window hit is recorded, so the count and the decision that reads it
        /// cannot drift apart.
        ///
        /// <para><b>THE INVARIANT, and it is the whole lane:</b> <i>every evaluation path that can
        /// fire an alert must call this method, on every firing cycle.</i> Not on first fire - on
        /// EVERY firing cycle, because a time-based escalation is false by construction on the cycle
        /// that creates the state and can only become true on a later one. So the call belongs
        /// OUTSIDE the new-vs-re-fire branch and INSIDE the "it is breaching" arm, which is where
        /// both call sites put it (EvaluateSpecialAlertAsync, ApplyObservedValueAsync).</para>
        ///
        /// <para><b>The census that enforces it is real and is named here on purpose:</b>
        /// <c>EscalationParityCensusTests.EveryFiringPathEvaluatesEscalation</c> in
        /// <c>Tests/SQLTriage.Tests/EscalationParityCensusTests.cs</c>. It enumerates the firing
        /// paths FROM THE SOURCE - every method under Data/ that calls <c>LogAlertFired</c> or
        /// creates an <c>_activeStates</c> entry - and fails naming any that does not call this.
        /// Add a third firing path without a call to this method and that test goes red.</para>
        ///
        /// <para><b>special-alerts-escalation-parity (2026-09-11).</b> Until this lane the block
        /// below lived inline in <c>ApplyObservedValueAsync</c> and nowhere else, so the seven
        /// queryMode alerts - <c>instance_unreachable</c> and <c>machine_unreachable</c> among them -
        /// could be ticked "escalate" in the UI and never escalate. Two paths carrying parallel
        /// copies of one behaviour is how that defect was born, so this is a shared callee and not a
        /// second copy.</para>
        ///
        /// <para><b>Episode continuity (Adrian's ruling, 2026-09-10 21:15).</b> An alert escalates
        /// ONCE PER EPISODE. An episode ends when the alert is MEASURED and found not to be
        /// breaching (<see cref="EndEscalationEpisode"/>), never when <see cref="ResolveCleared"/>
        /// reaps it for want of measurement. Without that distinction a Critical alert on a host
        /// whose measurement fails - <c>windows_power_plan</c> reads a registry key every 3600 s -
        /// is reaped after 3x its frequency, rebuilt by the next successful read with
        /// <c>EscalatedAt = null</c>, and pages again. That route is PROVED, not assumed, by
        /// <c>SpecialAlertEscalationTests.EscalationSurvivesAMeasurementGapReap_oneEpisodeOnePage</c>.</para>
        ///
        /// <para><b>THE OTHER HALF OF THAT RULING, and where the fix round put it (2026-09-11).</b>
        /// The invariant is two-sided and BOTH sides must hold: an episode must NOT end on a reap,
        /// and it MUST end on a measured not-breaching cycle <b>whether or not an AlertState
        /// survived to be resolved</b>. The <c>EndEscalationEpisode</c> calls used to sit inside the
        /// <c>_activeStates.TryRemove</c> arm on both paths, which meant reap-then-clear ended
        /// nothing and this guard then suppressed EVERY future escalation for that alert, forever,
        /// while reporting the new outbreak as already-escalated and Critical. They now sit OUTSIDE
        /// that arm, at the top of the not-breaching branch on both paths. Pinned by
        /// <c>SpecialAlertEscalationTests.AReapThenAMeasuredClear_endsTheEpisode_standardPath_soANewOutbreakPagesAgain</c>,
        /// <c>...AReapThenAMeasuredClear_endsTheEpisode_specialPath_soANewOutbreakPagesAgain</c>, and
        /// <c>...AfterAReapAndAMeasuredClear_theNewOutbreakDoesNotInheritTheOldEpisode</c>. Move a
        /// call back inside a TryRemove arm and those three go red.</para>
        /// </summary>
        private void ApplyEscalationForFiringCycle(AlertDefinition alert, string stateKey, string serverName)
        {
            // Record this hit for escalation window tracking. Trim to the longest escalation window
            // we care about so the queue cannot grow forever while an alert stays firing. Default
            // 60min cap is plenty. Unconditional, exactly as it was inline: dry run and a cleared
            // Escalate flag suppress the ESCALATION, never the accounting of the hits.
            var hits = _hitTimes.GetOrAdd(stateKey, _ => new Queue<DateTime>());
            var trimWindow = alert.EscalationWindowMinutes > 0
                ? alert.EscalationWindowMinutes
                : 60;
            var trimCutoff = DateTime.UtcNow.AddMinutes(-trimWindow);
            lock (hits)
            {
                hits.Enqueue(DateTime.UtcNow);
                while (hits.Count > 0 && hits.Peek() < trimCutoff) hits.Dequeue();
            }

            if (!alert.Escalate || _dryRun) return;
            if (!_activeStates.TryGetValue(stateKey, out var activeState)) return;

            // THE GUARD. This state may be a REBUILD of one ResolveCleared reaped while it was still
            // breaching, in which case EscalatedAt is null again and the gate below would happily
            // page a second time for the same unbroken episode. Restore what we already sent. The
            // severity is restored with it because that is what the escalation itself did (below);
            // leaving it at Warning would report an escalated alert as un-escalated to every
            // severity-gated channel.
            if (!activeState.IsEscalated
                && _escalatedEpisodes.TryGetValue(stateKey, out var alreadyEscalatedAt))
            {
                activeState.EscalatedAt = alreadyEscalatedAt;
                activeState.Severity = "Critical";
            }

            if (activeState.IsEscalated || activeState.Status == AlertStatus.Acknowledged) return;

            bool shouldEscalate;
            if (alert.EscalationThresholdEvents > 0 && alert.EscalationWindowMinutes > 0)
            {
                // Event-count based: N events within M minutes
                var windowStart = DateTime.UtcNow.AddMinutes(-alert.EscalationWindowMinutes);
                int recentHits;
                lock (hits) { recentHits = hits.Count(t => t >= windowStart); }
                shouldEscalate = recentHits >= alert.EscalationThresholdEvents;
            }
            else
            {
                // Time-based: unacknowledged for X minutes
                shouldEscalate = (DateTime.UtcNow - activeState.FirstTriggered).TotalMinutes >= alert.EscalationAfterMinutes;
            }

            if (shouldEscalate)
            {
                activeState.EscalatedAt = DateTime.UtcNow;
                activeState.Severity = "Critical"; // escalate severity
                _escalatedEpisodes[stateKey] = activeState.EscalatedAt.Value;
                DispatchEscalation(alert, activeState);
                // lane alert-restart-refire (INV-RR1): the escalation instant on the open row, so the next engine never
                // pages this episode again. The escalated time and withheld=false ONLY, never a last-notified time.
                HistoryStampDelivery(activeState, lastNotifiedUtc: null, notifyWithheld: false, escalatedAtUtc: activeState.EscalatedAt.Value);
                _logger.LogWarning("Alert escalated: {AlertName} on {Server}", alert.Name, LogAnon.S(serverName));
            }
        }

        /// <summary>
        /// Ends an escalation episode: the next outbreak of this alert on this server may escalate
        /// again. The hit queue goes with it so a stale hit cannot count towards the next episode's
        /// event-count window.
        ///
        /// <para><b>THE INVARIANT, both halves (Adrian's ruling 2026-09-10 21:15; placement fixed
        /// 2026-09-11).</b> Call this from a MEASURED not-breaching cycle, from nowhere else, and
        /// from EVERY such cycle. <see cref="ResolveCleared"/> is the caller that must not exist -
        /// it reaps an alert that stopped being measured while still breaching. And every call site
        /// must sit OUTSIDE any <c>_activeStates.TryRemove</c> arm: a measured clear ends the
        /// episode even when the reaper already took the state, or the episode never ends and
        /// <see cref="ApplyEscalationForFiringCycle"/>'s guard silences the alert for the life of
        /// the process. Both call sites are the top of the not-breaching branch, one per firing
        /// path. Pinned by SpecialAlertEscalationTests' three reap-then-clear tests, named in full
        /// on <see cref="ApplyEscalationForFiringCycle"/>.</para>
        ///
        /// <para><b>The one other remover of these two entries (2026-09-17)</b> is
        /// <see cref="PruneUnmonitoredAlertKeys"/>, and it deliberately does not call this method. It
        /// runs only for a key whose alert or server has LEFT the enabled set: that is not an episode
        /// ending on a measurement, it is the end of monitoring, and nothing will ever measure the
        /// key again. A key that is still monitored is never touched by it.</para>
        /// </summary>
        private void EndEscalationEpisode(string stateKey)
        {
            _escalatedEpisodes.TryRemove(stateKey, out _);
            _hitTimes.TryRemove(stateKey, out _);
        }


        /// <summary>One unbroken run of breaching measurements for one (alert, server).</summary>
        internal readonly record struct BreachRun(DateTime FirstUtc, DateTime LastUtc, bool Broken);

        /// <summary>The minimum frequency the log-scan alerts are clamped to (xp_readerrorlog is expensive).</summary>
        internal const int LogScanMinFrequencySeconds = 300;

        /// <summary>
        /// The frequency an alert is actually due at. ONE definition, read by the scheduler in
        /// <see cref="EvaluateAllAsync"/> and by the hold's gap rule, so the two cannot disagree about
        /// how often a measurement arrives.
        /// </summary>
        internal static int EffectiveFrequencySeconds(AlertDefinition alert) =>
            alert.Id is "error_log_severity" or "error_log_fatal" or "logon_failure"
                ? Math.Max(alert.FrequencySeconds, LogScanMinFrequencySeconds)
                : alert.FrequencySeconds;

        /// <summary>
        /// TEST SEAM (InternalsVisibleTo SQLTriage.Tests), read ONLY by the hold. Null in production,
        /// where the hold reads <see cref="DateTime.UtcNow"/>. A test sets it to step time across a hold
        /// without waiting for it; the live proof of the hold runs in real time.
        /// </summary>
        internal Func<DateTime>? BreachHoldClockForTests { get; set; }

        private DateTime BreachHoldNow() => BreachHoldClockForTests?.Invoke() ?? DateTime.UtcNow;

        /// <summary>
        /// The longest gap between two breaching measurements that still counts as ONE run: two due
        /// intervals plus one tick. The scheduler measures an alert no more often than once per
        /// max(effective frequency, tick) and can slip by a tick, so consecutive measurements of a
        /// running evaluator are at most frequency + 2 ticks apart, which is inside this bound: the
        /// rule does not stop a sustained breach that is measured every cycle from firing. A longer
        /// gap is a stretch with no measurement at all (a maintenance window, an open breaker, a cycle
        /// that overran badly), and nothing seen then can prove the value stayed high.
        /// </summary>
        internal double BreachRunMaxGapSeconds(AlertDefinition alert) =>
            2.0 * Math.Max(EffectiveFrequencySeconds(alert), _baseTickSeconds) + _baseTickSeconds;

        /// <summary>
        /// Called on EVERY breaching measurement, on the standard path and the built-in-handler path
        /// alike, before the fire decision. Extends this key's run, or starts a new one when there is
        /// none, it was broken, or the gap since its last breach exceeds
        /// <see cref="BreachRunMaxGapSeconds"/>. Returns true when the alert may open a new episode now:
        /// it has no hold, or the run has lasted at least <see cref="AlertDefinition.HoldSeconds"/>.
        ///
        /// <para>INVARIANT (see <see cref="AlertDefinition.HoldSeconds"/>): an alert with a hold opens an
        /// episode only on a breaching measurement taken at least HoldSeconds after the first breaching
        /// measurement of an unbroken run. The routes that end or break a run are
        /// <see cref="EndBreachRun"/> (a measured value that did not breach, both paths),
        /// <see cref="BreakBreachRun"/> (every attempt that produced no value: the shared
        /// <see cref="RecordEvaluationFailure"/>, a completed standard query that returned NULL, a
        /// cumulative first sample, and an orchestrator failure on either path) and the gap rule. Each
        /// route is driven by AlertBreachHoldTests.</para>
        /// </summary>
        private bool ObserveBreachForHold(AlertDefinition alert, string stateKey)
        {
            var now = BreachHoldNow();
            var maxGap = BreachRunMaxGapSeconds(alert);
            var run = _breachRuns.AddOrUpdate(
                stateKey,
                _ => new BreachRun(now, now, false),
                (_, previous) => previous.Broken
                                 || now < previous.LastUtc
                                 || (now - previous.LastUtc).TotalSeconds > maxGap
                    ? new BreachRun(now, now, false)
                    : previous with { LastUtc = now });

            return alert.HoldSeconds <= 0 || (now - run.FirstUtc).TotalSeconds >= alert.HoldSeconds;
        }

        /// <summary>A measured value that did not breach: the run is over.</summary>
        private void EndBreachRun(string stateKey) => _breachRuns.TryRemove(stateKey, out _);

        /// <summary>
        /// An attempt that produced no value: the run is BROKEN, so the next breach starts a new one.
        /// The key is kept, not removed, because a failed attempt keeps every per-server key it had
        /// (AlertStampKeyPerServerTests); only a measurement or the prune removes one.
        /// </summary>
        private void BreakBreachRun(string stateKey)
        {
            if (_breachRuns.TryGetValue(stateKey, out var run) && !run.Broken)
                _breachRuns.TryUpdate(stateKey, run with { Broken = true }, run);
        }

        private void LogBreachHeld(AlertDefinition alert, string serverName, double value, string stateKey)
        {
            var heldFor = _breachRuns.TryGetValue(stateKey, out var run) ? (BreachHoldNow() - run.FirstUtc).TotalSeconds : 0;
            _logger.LogDebug(
                "Alert {AlertId} on {Server} is over its threshold ({Value}) and has been for {HeldSeconds:N0} of the {HoldSeconds} seconds it must last, so it has not fired",
                alert.Id, LogAnon.S(serverName), value, heldFor, alert.HoldSeconds);
        }

        /// <summary>
        /// The ONE key shape for anything scoped to (alert, server). Every per-(alert, server)
        /// collection on this class is keyed through here, so the tuple, the separator and the
        /// casing cannot drift between a collection and the guard that reads it - which is exactly
        /// how alert-stamp-key-per-server was born. The dictionaries are additionally
        /// OrdinalIgnoreCase, so the ToLowerInvariant is belt and braces, not the guarantee.
        /// </summary>
        internal static string StateKey(string alertId, string serverName) =>
            $"{alertId}:{serverName}".ToLowerInvariant();

        /// <summary>
        /// Stamps THE SCHEDULER CLOCK: "this alert was due-checked at this instant". Per ALERT.
        ///
        /// <para><b>This is not a measurement and nothing may read it as one</b>
        /// (alert-stamp-key-per-server, 2026-09-15). It is written BEFORE the query, unconditionally,
        /// once per alert for all of that alert's servers at once. A cycle whose query timed out,
        /// was refused, or was skipped by an open breaker stamps this clock exactly like a cycle
        /// that succeeded. It answers one question - "is it time to ask again?" - and it is the
        /// input to nothing else.</para>
        ///
        /// <para>Before this lane this method wrote the clock <see cref="ResolveCleared"/> read, so
        /// an INTENTION to evaluate counted as a MEASUREMENT, and an alert-wide stamp counted as a
        /// per-server one. Both halves are fixed: the reaper now reads
        /// <see cref="RecordServerEvaluation"/>'s clock instead. Kept as a named method, and with
        /// its original signature, because it is a seam the shipped cycle uses and existing tests
        /// drive.</para>
        /// </summary>
        internal void RecordEvaluationAttempt(string alertId, DateTime whenUtc) =>
            _lastDueCheck[alertId] = whenUtc;

        /// <summary>
        /// Stamps THE MEASUREMENT CLOCK: "this alert got an ANSWER from this server at this instant".
        /// Per (alert, server) - the same tuple as the <c>_activeStates</c> entry it exists to guard,
        /// which is the invariant this lane restored.
        ///
        /// <para><b>THE RULE FOR CALLERS (invariant I1; owner's ruling 2026-09-17, "a completed query
        /// counts"):</b> stamp on EVERY route on which a query against this server COMPLETED without
        /// throwing - on the standard path whether it produced a value or not, a NULL scalar or no
        /// rows included - and on NO route on which it threw, timed out, was cancelled, was skipped
        /// (the RequiresOnPrem skip on Azure SQL, an open breaker) or never ran. Those are "the server
        /// did not answer", and the honest consequence of not stamping is that
        /// <see cref="ShouldAutoResolveAsCleared"/> declines to auto-resolve - the alert stays visible
        /// instead of silently clearing. That is the safe direction: a stale alert on the wall is a
        /// nuisance, a false all-clear is a missed outage.</para>
        ///
        /// <para><b>Why a NULL counts.</b> Shipped standard alerts return NULL precisely when the
        /// server is healthy - <c>blocking_process</c> and <c>agent_job_long_running</c> take a MAX
        /// over an empty set. While this clock was stamped only with a value in hand, such an alert,
        /// once fired, could never auto-resolve: every healthy cycle completed, stamped nothing, and
        /// engine, which reaped it after three intervals. A NULL is still no comparison and changes no
        /// state; it records only that the server answered.</para>
        ///
        /// <para><b>THE CALLERS - three sites, two paths.</b>
        /// <see cref="EvaluateAlertOnServerAsync"/>, the standard path, at the point
        /// <c>ExecuteAlertQueryAsync</c> has returned and above its value/no-value split.
        /// <see cref="ApplyObservedValueAsync"/>, the standard path's firing step, which stamps a
        /// second time on the value route - intended, because it is a firing path in its own right and
        /// axis 4 below requires it. <see cref="EvaluateSpecialAlertAsync"/>, the queryMode path, once
        /// its handler produced a value - for connectivity_check that includes a refused connection,
        /// because there the refusal IS the measurement (1 = unreachable). A special handler's null is
        /// NOT stamped, and is not a twin of the standard NULL: on that path a null means the handler
        /// could not measure, and it is recorded as an evaluation failure (fail closed). The two
        /// firing paths are the same two
        /// <see cref="ApplyEscalationForFiringCycle"/> names.</para>
        ///
        /// <para><b>A THIRD FIRING PATH MUST CALL THIS TOO, and that is GUARDED, not merely asked
        /// for.</b> <c>AlertStampKeyCensusTests.Axis4_everyFiringPathWritesTheMeasurementClock</c>
        /// decodes this class's IL, recognises a firing path by its call to <c>LogAlertFired</c> or
        /// <c>ApplyEscalationForFiringCycle</c>, and goes RED on any such method that never reaches
        /// this one. It reads CALL TOKENS, not source characters, so a wrapped line or a comment
        /// quoting the name cannot fool it either way. What it CANNOT see is which branch the call
        /// sits on, or whether the query had completed when it ran; those are behavioural and belong
        /// to <c>AlertStampKeyPerServerTests.H1_aCleanRunOnOneServerDoesNotRefreshTheFreshnessUsedToJudgeAnother</c>,
        /// <c>H2_anAttemptThatMeasuredNothingDoesNotCountAsAMeasurement</c>,
        /// <c>R1_aStandardQueryThatCompletesWithNullStampsTheClock_soAStaleStateIsCleared</c> and
        /// <c>I1_aStandardQueryThatThrowsStampsNothing_soAStaleStateSurvives</c>, which drive the real
        /// engine.</para>
        ///
        /// <para>The other axes of that census do NOT guard this sentence and never did. Axis 1
        /// notices a COLLECTION added without a scope; axis 2 a METHOD holding both scopes without
        /// saying why; axis 3 a scope DECLARED wrongly. A PATH that fires an alert and forgets to
        /// stamp is invisible to all three, which is why axis 4 exists.</para>
        /// </summary>
        internal void RecordServerEvaluation(string alertId, string serverName, DateTime whenUtc) =>
            _lastServerEvaluation[StateKey(alertId, serverName)] = whenUtc;

        /// <summary>
        /// The last escalation dispatch, kept so a test can AWAIT and READ what production
        /// deliberately discards. Production behaviour is unchanged - nothing on the evaluation
        /// thread awaits this - but "the engine passed the operator's channel pick to the
        /// dispatcher" is otherwise unobservable WITHOUT A RACE, because the FIRING notification on
        /// the same cycle is fire-and-forget too and its requests interleave with the escalation's.
        /// Counting sockets cannot separate them; this can. That wiring is the entire risk of the
        /// EscalationChannel change, so it gets an exact instrument rather than an approximate one.
        /// Only ever overwritten by the next escalation.
        /// </summary>
        internal Task<IReadOnlyList<ChannelDispatchResult>> LastEscalationDispatch { get; private set; }
            = Task.FromResult<IReadOnlyList<ChannelDispatchResult>>(Array.Empty<ChannelDispatchResult>());

        /// <summary>
        /// Sends the escalation. <b>The routing decision is one argument and it is load-bearing:</b>
        /// <see cref="AlertRouting.EscalationPick"/> (the alert's Escalation Channel, else its
        /// Primary Channel) goes to
        /// <see cref="NotificationChannelService.DispatchAsync(AlertNotification, string?)"/>, where
        /// a blank pick means EVERY admitted channel and a pick means that channel only.
        ///
        /// <para><b>special-alerts-escalation-parity (2026-09-11)</b> wired
        /// <c>AlertDefinition.EscalationChannel</c> here; before it the property was read by nothing,
        /// so the Alerts page offered every one of the 80 alerts a channel picker the dispatcher
        /// could not honour. <b>alert-routing-wiring (2026-09-25, ARW-D4=A)</b> made a blank
        /// escalation pick follow the Primary Channel, as the model always documented. Remove the
        /// argument and
        /// <c>EscalationChannelRoutingTests.TheEngineHandsTheAlertsEscalationChannelToTheDispatcher</c>
        /// goes red; drop the Primary Channel fallback and
        /// <c>EscalationChannelRoutingTests.ABlankEscalationChannel_followsThePrimaryPick</c> goes red.</para>
        /// </summary>
        private void DispatchEscalation(AlertDefinition alert, AlertState state)
        {
            var msg = $"ESCALATED — {alert.Name} on {state.ServerName} has been active for {(DateTime.UtcNow - state.FirstTriggered).TotalMinutes:N0} min without acknowledgement. {state.Message}";
            var send = AlertRouting.ShouldNotify(alert, _definitions.GetGlobalDefaults().QuietCauseAlerts,
                                                 state.ThresholdTier, state.BasisKind, isEscalation: true);   // always true
            state.NotifyWithheld = !send;
            ShowEngineToast(true, $"ESCALATED: {alert.Name} — {state.ServerName}", msg, duration: 10000);   // voice-lint:allow pre-existing toast title, unchanged; only the call moved

            LastEscalationDispatch = DispatchAndSurfaceAsync(
                BuildEscalationNotification(alert, state, msg, _definitions.GetGlobalDefaults().EmailNotifyingAlerts),
                AlertRouting.EscalationPick(alert));
        }

        /// <summary>
        /// The notification an ESCALATION sends. The message is composed by the caller and passed
        /// in; everything else about the shape is decided here.
        ///
        /// <para>Note that this shape sets <c>SendEmail</c> only when the global email route is on
        /// (<c>emailNotifyingAlerts</c>, AlertRouting.EscalationEmailWanted). With the route undecided or off, an
        /// escalation on the blank (global) route never reaches the SMTP channel. An escalation whose pick is Email
        /// (SMTP), set directly or inherited from the Primary Channel, DOES send the email, because
        /// a pick of SMTP means email is the route (ARW-D3=A, 2026-09-25;
        /// <c>NotificationChannelService.EmailWanted</c>). Before that ruling such an escalation sent
        /// nothing and logged nothing. SMTP is the only surface that renders a hit count at all, and
        /// the count is carried honestly here, so an escalation that goes by email prints the
        /// measured one.</para>
        /// </summary>
        internal static AlertNotification BuildEscalationNotification(
            AlertDefinition alert, AlertState state, string message, bool? emailNotifyingAlerts = null)
            => new()
            {
                AlertName = $"[ESCALATED] {alert.Name}",
                Metric = alert.Id,
                CurrentValue = state.LastValue,
                ThresholdValue = state.ThresholdValue,
                BasisKind = state.BasisKind,
                HitCount = state.HitCount,   // N-1 (2026-08-22), same fix on the escalation path
                Severity = "critical",
                InstanceName = state.ServerName,
                Message = message,
                TriggeredAt = DateTime.UtcNow,
                SendEmail = AlertRouting.EscalationEmailWanted(emailNotifyingAlerts),
                // A4 (R-H3, R-H4): an escalation reaches the episode's own incident, not a new one keyed "[ESCALATED] ...".
                IncidentKey = alert.Name,
                EpisodeOpenedAtUtc = state.FirstTriggered,
            };

        /// <summary>Awaits the channel dispatch and toasts if any channel failed. #68 LEG 1: the old
        /// call site was `_ = _channels.DispatchAsync(notification);` — fire-and-forget with no way
        /// to know a channel silently failed. DispatchAsync itself now records per-channel delivery
        /// health (visible on the Alerting Config page); this adds an immediate, loud signal at the
        /// point an alert actually fires.</summary>
        private async Task<IReadOnlyList<ChannelDispatchResult>> DispatchAndSurfaceAsync(
            AlertNotification notification, string? restrictToChannelId = null)
        {
            try
            {
                var results = await _channels.DispatchAsync(notification, restrictToChannelId);
                if (results.Count == 0) NoteNowhereToGo(notification, restrictToChannelId);
                var failures = results.Where(r => !r.Success).ToList();
                if (failures.Count > 0)
                {
                    // INV-LE: a channel's detail is remote failure text; each admitted circuit composes it for its own host (ShowEngineToast, remoteFailureText).
                    ShowEngineToast(true, $"Alert delivery failed: {notification.AlertName}",
                        string.Join("; ", failures.Select(f => $"{f.Channel}: {f.Detail}")), duration: 8000, remoteFailureText: true);
                }

                return results;
            }
            catch (Exception ex)
            {
                // DispatchAsync itself should never throw (each channel catches its own), but this is
                // the fire-and-forget boundary — never let an unexpected fault vanish silently.
                _logger.LogError(ex, "Unexpected error dispatching alert notification for {AlertName}", notification.AlertName);
                return Array.Empty<ChannelDispatchResult>();
            }
        }

        // INV-E2 (narrowed in U3 fix round 1, GATE-U3-4; widened by lane alert-nowhere-to-go-silent, 2026-10-10):
        // EVERY due notification that reaches ZERO channels is said out loud, once an hour per process, with a count,
        // UNLESS every switched-on channel's own minimum severity excluded it (the operator chose that, so it says nothing).
        // Two causes are said: (1) no channel is switched on; (2) channels are on for this severity but the routing admitted
        // none of them - today that is Email (SMTP) as the only one, with a notification that does not send email (a firing
        // with Send email on trigger unticked and the global email route undecided or off; an escalation or engine notice
        // with the route not on - the tick plays no part there, so the message must not blame it: gate finding 1).
        // U3 left (2) silent (gate probe P2). Every alert path reaches this one predicate: DispatchAndSurfaceAsync is the
        // engine's only caller of DispatchAsync (NotifyPolicyCensusTests.Item1_DispatchAsyncHasOnlyTheEngineFunnelAndTheTaskEmail).
        // The other caller, the scheduled-task email in ScheduledTaskEngine, is not an alert and is not covered here.
        // Lane bundle-alert-channels-and-sealed-secrets (A1, R-H1/R-H2): the cause is NotificationChannelService.RouteVerdict,
        // read from the SAME routing judgement dispatch used (the banner counts with it too), never a second predicate here.
        // Its third variant ("not on their route") is gone: it arose only through the Opened-only ChannelTakes, which A4
        // removed, and a pick that cannot deliver falls back to the global route.
        // Guards: NowhereToGoTests and NowhereToGoRoutingBannerTests.
        private readonly object _nowhereLock = new();
        private int _nowhereCount;
        private DateTime _nowhereLastLoggedUtc = DateTime.MinValue;
        internal Func<DateTime>? NowhereClockForTests { get; set; }

        private void NoteNowhereToGo(AlertNotification notification, string? pick)
        {
            var verdict = _channels.RouteVerdict(notification.Severity, notification.SendEmail, pick, notification.Kind);
            // Reaches (the table changed since the send) and every channel's minimum severity excluding it (the operator's
            // choice) say nothing.
            if (verdict is NowhereVerdict.Reaches or NowhereVerdict.OperatorExcluded) return;
            var now = NowhereClockForTests?.Invoke() ?? DateTime.UtcNow;
            lock (_nowhereLock)
            {
                _nowhereCount++;
                if (now - _nowhereLastLoggedUtc < TimeSpan.FromHours(1)) return;
                if (verdict == NowhereVerdict.NoChannelOn)
                    _logger.LogWarning("Alert notifications have nowhere to go: {Count} alert notification(s) were due since the last notice, but no notification channel is switched on. Set one up in Alerting Config.", _nowhereCount);
                else
                    _logger.LogWarning("Alert notifications have nowhere to go: {Count} alert notification(s) were due since the last notice, but none was sent. Email (SMTP) is the only channel switched on for their severity, and they did not go by email: a firing alert emails only when its Send email on trigger is ticked or the global email route is on, and an escalation or engine notice only when the global email route is on. Turn the email route on, or switch on another channel in Alerting Config.", _nowhereCount);
                _nowhereCount = 0;
                _nowhereLastLoggedUtc = now;
            }
        }

        /// <summary>
        /// Resolve any in-memory states that haven't been refreshed in 3x their frequency
        /// (the alert condition has likely cleared but was never re-evaluated to confirm).
        /// </summary>
        /// <summary>
        /// alerts-r1-05: auto-resolving a stale Active alert means "we re-checked and it stopped
        /// firing", NOT "we stopped looking". An alert skipped by a maintenance window, an
        /// operational window, an open circuit breaker or a paused engine has a stale LastTriggered
        /// because nothing measured it — resolving it there turns a suppressed alert into a clean Ok
        /// on the NOC wall that no measurement supports (a 60 s alert would auto-resolve three
        /// minutes into a maintenance window). Only resolve when the alert was actually EVALUATED
        /// within the same stale window and simply did not re-fire.
        /// </summary>
        internal static bool ShouldAutoResolveAsCleared(
            AlertStatus status, DateTime lastTriggeredUtc, DateTime? lastEvaluatedUtc,
            int frequencySeconds, DateTime nowUtc)
        {
            if (status != AlertStatus.Active) return false;
            var staleCutoff = TimeSpan.FromSeconds(frequencySeconds * 3);
            if ((nowUtc - lastTriggeredUtc) <= staleCutoff) return false; // not stale enough to clear
            // Never evaluated, or not evaluated inside the stale window ⇒ we do not know it cleared.
            if (!lastEvaluatedUtc.HasValue || (nowUtc - lastEvaluatedUtc.Value) > staleCutoff) return false;
            return true;
        }

        /// <summary>INV-R11a (ledger row 11): the ONLY evaluator methods that mutate the alert history store. Dry run writes
        /// nothing. Census: HistoryWriteCensusTests (IL, nested state machines folded). Operator acknowledgements (AcknowledgeAlert,
        /// AcknowledgeAll) are exempt by name: a person pressed a button. Behaviour: DryRunWritesNoHistoryTests.</summary>
        private void HistoryUpsert(AlertState s) { if (!_dryRun) _history.UpsertAlert(s); }
        private void HistoryResolve(string alertId, string serverName) { if (!_dryRun) _history.ResolveAlert(alertId, serverName); }
        // B0-1: the distinct out-of-range values already warned about, one Warning each (AlertGlobalRanges).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _warnedRetention = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _warnedAutoAcknowledge = new();

        private const string RetentionOutOfRangeWarning =
            "Alert history retention is {Value} days, outside {Min}..{Max}; old alerts were not purged. Fix it in Alerts > Global Settings.";
        private const string AutoAcknowledgeOutOfRangeWarning =
            "Alert auto-acknowledge is {Value} hours, outside {Min}..{Max}; no alert was auto-acknowledged. Fix it in Alerts > Global Settings.";

        private bool DestructiveSettingInRange(System.Collections.Concurrent.ConcurrentDictionary<int, byte> warned, int value, int min, int max, string warning)
        {
            if (AlertGlobalRanges.InRange(value, min, max)) return true;
            if (warned.TryAdd(value, 0)) _logger.LogWarning(warning, value, min, max);
            return false;
        }

        private void HistoryEnforceRetention(int days) { if (!_dryRun) _history.EnforceRetention(days); }
        private int HistoryAutoAcknowledge(int hours) => _dryRun ? 0 : _history.AutoAcknowledge(hours);
        // lane alert-restart-refire (2026-10-07): the fifth wrapper, shaped exactly like the four above, and listed in
        // HistoryWriteCensusTests.Wrappers. Called from two places only: the end of NotifyFiringCycle and the escalation
        // in ApplyEscalationForFiringCycle. Dry run stamps nothing: DryRunWritesNoHistoryTests.
        private void HistoryStampDelivery(AlertState s, DateTime? lastNotifiedUtc, bool notifyWithheld, DateTime? escalatedAtUtc) { if (!_dryRun) _history.StampDelivery(s.AlertId, s.ServerName, lastNotifiedUtc, notifyWithheld, escalatedAtUtc); }

        /// <summary>
        /// <para><b>special-alerts-escalation-parity (2026-09-11).</b> This reaper deliberately does
        /// NOT call <see cref="EndEscalationEpisode"/>. It removes an alert that is very possibly
        /// STILL BREACHING and has merely stopped being measured, so treating it as the end of an
        /// escalation episode is what let one unbroken outage page an operator once per measurement
        /// gap. Pinned by
        /// SpecialAlertEscalationTests.EscalationSurvivesAMeasurementGapReap_oneEpisodeOnePage.</para>
        /// <para>internal, not private, so that pin can drive the REAL reaper rather than a
        /// re-implementation of it.</para>
        /// </summary>
        internal void ResolveCleared()
        {
            var now = DateTime.UtcNow;
            foreach (var kvp in _activeStates)
            {
                var state = kvp.Value;
                var alert = _definitions.GetAlert(state.AlertId);
                if (alert == null) continue;

                // Keyed by the SAME tuple as the state being judged - kvp.Key IS that state's key.
                // This read used to be _lastEvaluation[state.AlertId], an ALERT-wide clock used to
                // decide the fate of a PER-SERVER state, so a clean run of this alert on any other
                // server presented as fresh evidence about THIS one. It is now the per-server
                // measurement clock, which is stamped only when THIS server answered: a standard query
                // that completed, NULL included (ruling 2026-09-17), or a special handler that produced
                // a value - never an attempt that threw, timed out, was cancelled or was skipped. A
                // state whose server left the enabled set never reaches this loop; it is closed first,
                // by PruneUnmonitoredAlertKeys.
                DateTime? lastEval = _lastServerEvaluation.TryGetValue(kvp.Key, out var le)
                    ? le : (DateTime?)null;

                // R9 (lane alert-cadence-tiers): the EFFECTIVE frequency, as the scheduler uses, so a clamped log-scan
                // alert's staleness window is three of its real periods, not three of its stored ones.
                if (ShouldAutoResolveAsCleared(state.Status, state.LastTriggered, lastEval,
                        EffectiveFrequencySeconds(alert), now))
                {
                    // A5: only the caller whose TryRemove wins closes the episode, so a measured clear racing this sweep
                    // cannot resolve it twice or send two resolved notes.
                    if (_activeStates.TryRemove(kvp.Key, out var stale))
                        CloseEpisode(alert, stale, kvp.Key);
                }
            }
        }

        public void AcknowledgeAlert(string alertId, string serverName)
        {
            var key = StateKey(alertId, serverName);
            if (_activeStates.TryGetValue(key, out var state))
            {
                state.Status = AlertStatus.Acknowledged;
                state.AcknowledgedAt = DateTime.UtcNow;
            }
            _history.AcknowledgeAlert(alertId, serverName);
            OnAlertsChanged?.Invoke();
        }

        public void AcknowledgeAll()
        {
            foreach (var state in _activeStates.Values.Where(s => s.Status == AlertStatus.Active))
            {
                state.Status = AlertStatus.Acknowledged;
                state.AcknowledgedAt = DateTime.UtcNow;
            }
            _history.AcknowledgeAll();
            OnAlertsChanged?.Invoke();
        }

        /// <summary>
        /// THE ONE COMPOSER of a fired alert's message (lane findings-name-the-object, 2026-10-14). Every firing site
        /// (both arms of <c>EvaluateSpecialAlertAsync</c> and of <c>ApplyObservedValueAsync</c>) sets
        /// <see cref="AlertState.Message"/> from this method and nothing else calls <see cref="FormatMessage(AlertDefinition, string, double, FiringBasis, string)"/>;
        /// AlertMessageComposerCallSiteCensusTests pins both from the IL. With no subject it returns FormatMessage's
        /// sentence byte for byte (the never-checked arm included). With one it appends the object the fire is about and
        /// what to do: "{FormatMessage}. {subject}. What to do: {advice}". The subject sentence is capped at
        /// <see cref="AlertSubjectResolver.MaxSentenceChars"/>. Invariant and census: <see cref="AlertSubjectCatalogue"/>.
        /// </summary>
        internal static string ComposeAlertMessage(AlertDefinition alert, string server, double value,
            FiringBasis basis, string severity, AlertSubject? subject)
        {
            var core = FormatMessage(alert, server, value, basis, severity);
            if (subject is null || string.IsNullOrWhiteSpace(subject.Sentence)) return core;

            var sentence = AlertSubjectResolver.Cap(subject.Sentence);
            if (!sentence.EndsWith(".", StringComparison.Ordinal)) sentence += ".";
            var head = core.TrimEnd();
            var text = head + (head.EndsWith(".", StringComparison.Ordinal) ? " " : ". ") + sentence;
            return string.IsNullOrWhiteSpace(subject.Advice) ? text : text + " What to do: " + subject.Advice!.Trim();
        }

        /// <summary>
        /// Test seam for the subject resolver (the house pattern, like <see cref="StandardQueryOverrideForTests"/>):
        /// production never sets it. When set it stands in for the resolver ALONE, on both firing paths and for any
        /// alert id, and it runs inside the same fail-open wrapper and deadline as the real one
        /// (<see cref="AlertSubjectResolver.RunFailOpenAsync"/>), so a seam that throws, times out or is cancelled
        /// proves the alert still fires unchanged. Used by AlertSubjectFailOpenTests. No unit test opens a real
        /// connection through the resolver.
        /// </summary>
        internal Func<AlertDefinition, string, Task<AlertSubject?>>? SubjectResolverOverrideForTests { get; set; }

        private AlertSubjectResolver? _subjectResolver;

        /// <summary>The subject of a FIRING cycle, or null. Never throws; never waits past the resolver's deadline, whether
        /// the work stalls asynchronously or blocks synchronously (AlertSubjectFailOpenTests.FiringPath_firesAtTheDeadline_whenTheSeamBlocksSynchronously). A null
        /// connection (the standard path reached directly through ObserveAndApplyAsync) or an alert with no resolver in
        /// <see cref="AlertSubjectCatalogue"/> resolves nothing. The resolver rents through this class's own
        /// <see cref="RentConnectionAsync"/> and returns through <see cref="ReturnOrDispose"/>.</summary>
        private Task<AlertSubject?> ResolveSubjectAsync(AlertDefinition alert, string serverName, ServerConnection? connection)
        {
            var seam = SubjectResolverOverrideForTests;
            if (seam != null)
                return AlertSubjectResolver.RunFailOpenAsync(alert.Id, _logger, _ => seam(alert, serverName));
            if (connection == null || !AlertSubjectCatalogue.HasResolver(alert.Id))
                return Task.FromResult<AlertSubject?>(null);
            _subjectResolver ??= new AlertSubjectResolver(RentConnectionAsync, ReturnOrDispose, _logger);
            return _subjectResolver.ResolveAsync(alert, connection, serverName);
        }

        /// <summary>
        /// Builds the sentence beside a fired alert. Conditioned on the basis that ACTUALLY fired
        /// (2026-08-05): this used to take a bare double read from <c>alert.Thresholds</c> whatever
        /// the basis was, so a trend-only fire on an alert with no fixed thresholds rendered
        /// "above 0.0", naming a threshold that exists in no definition. Each branch prints only
        /// numbers its own basis measured, and the trend branch prints no threshold at all,
        /// because a slope has none.
        /// </summary>
        internal static string FormatMessage(AlertDefinition alert, string server, double value,
            FiringBasis basis, string severity)
            => FormatMessage(alert, server, value, basis, severity, DateTime.UtcNow);

        /// <summary>The same, against a stated clock, so the never-checked sentinel can be tested
        /// at any instant. See <see cref="IsNeverCheckedReading"/>.</summary>
        internal static string FormatMessage(AlertDefinition alert, string server, double value,
            FiringBasis basis, string severity, DateTime nowUtc)
        {
            // Invariant D (2026-09-19): a reading an operator cannot interpret is not a reading.
            // Ruled by Adrian 2026-09-19, "keep the number, fix the message": the value, the firing
            // decision and the severity are untouched; only this sentence changes.
            if (IsNeverCheckedReading(alert, value, nowUtc))
                return NeverCheckedMessage(value, severity);
            if (IsFixedNeverMarker(alert, value)) return NoBackupOnRecordMessage(alert, value, severity);

            var direction = alert.Operator == "less_than" ? "below" : "above";
            var unit = alert.Unit switch
            {
                "percent" => "%",
                "seconds" => "s",
                "milliseconds" => "ms",
                "megabytes" => " MB",
                "hours" => " hrs",
                "minutes" => " min",
                "count" => "",
                "per_second" => "/s",
                "per_minute" => "/min",
                // strings-r2-07: these two shipped units fell to the empty default, so an alert
                // declaring them was paged out as a bare number with no quantity named at all
                // ("245.0 (above the 200.0 warning threshold)" - of what?). job_duration_unusual
                // still ships percent_difference; percent_of_average is kept because the editor's
                // Unit control can now produce it, and a unit the operator can select must render.
                "percent_of_average" => "% of average",
                "percent_difference" => "% difference",
                _ => ""
            };

            // A cumulative alert's value is a RATE, so the rendered number must carry a rate
            // unit. Definitions whose declared unit is already a rate ("/s", "/min") say so;
            // one that declares a plain quantity (wait_time_anomaly declares milliseconds) would
            // otherwise print "44,239,320,670.0 ms" for something measured per second. The
            // suffix is appended, never substituted, so the quantity stays named.
            if (alert.IsCumulativeCounter && !unit.EndsWith("/s", StringComparison.Ordinal)
                                          && !unit.EndsWith("/min", StringComparison.Ordinal))
                unit += "/s";

            var sev = severity.ToLowerInvariant();

            return basis.Kind switch
            {
                AlertBasisKind.FixedThreshold =>
                    $"{value:N1}{unit} ({direction} the {basis.Threshold!.Value:N1}{unit} {sev} threshold)",

                // INV-B6 (L1): a learned or trend fire states the numbers it rests on. An adaptive basis
                // with no explanation falls to the "not recorded" arm below; no product path builds one
                // (AdaptiveExplanationCensusTests).
                AlertBasisKind.LearnedBaseline when basis.Why is { } w =>
                    $"{value:N1}{unit} is {Ratio(value, w)}{Usual(w)} {w.Median:N1}{unit} (median, last {w.WindowDays:N0} days); "
                    + $"{direction} the {w.Floor:N1}{unit} floor; the fixed warning is {w.FixedWarning:N1}{unit}",

                AlertBasisKind.TrendAnomaly when basis.Why is { } w =>
                    $"{value:N1}{unit}, {(w.SlopePerHour < 0 ? "falling" : "rising")} {Math.Abs(w.SlopePerHour ?? 0):N1}{unit}/h "
                    + $"over 72 h; at this rate it passes the {w.FixedWarning:N1}{unit} warning in about {w.EtaHours:N0} h; "
                    + $"{direction} the {w.Floor:N1}{unit} floor",

                AlertBasisKind.BaselineDeviation =>
                    $"{value:N1}{unit} ({basis.DeviationPercent!.Value:N1}% above the "
                    + $"{basis.BaselineAverage!.Value:N1}{unit} baseline average, over the "
                    + $"{basis.DeviationLimitPercent!.Value:N1}% deviation limit)",

                _ =>
                    $"{value:N1}{unit} ({sev}; the condition that fired was not recorded, so no "
                    + $"threshold is named here)",
            };
        }

        /// <summary>"1.4x " when the median is positive; "past " when a ratio would divide by zero or flip sign.</summary>
        private static string Ratio(double value, AdaptiveExplanation w) => w.Median > 0 ? $"{value / w.Median:N1}x " : "past ";

        /// <summary>Whose usual the median is: this server's, or every server's in global mode.</summary>
        private static string Usual(AdaptiveExplanation w) => w.AcrossAllServers ? "the usual across all servers of" : "this server's usual";

        /// <summary>The shipped alert whose "never" reading this recognises.</summary>
        internal const string IntegrityCheckOverdueId = "integrity_check_overdue";

        /// <summary>
        /// Fixed "never backed up" markers written in the shipped alert queries in <c>Config/alert-definitions.json</c>
        /// (<c>ISNULL(DATEDIFF(HOUR, ...), 9999)</c> for <c>backup_full_overdue</c> and <c>backup_diff_overdue</c>;
        /// <c>ISNULL(DATEDIFF(MINUTE, ...), 99999)</c> for <c>backup_log_overdue</c>), keyed by alert id (ordinal ignore
        /// case). A real backup exactly 9,999 hours (or 99,999 minutes) old reads as "never" for that one hour: accepted.
        /// Census: AlertNeverMarkerCensusTests.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, (string Unit, double Marker)> FixedNeverMarkers =
            new Dictionary<string, (string Unit, double Marker)>(StringComparer.OrdinalIgnoreCase)
            {
                ["backup_full_overdue"] = ("hours", 9999),
                ["backup_diff_overdue"] = ("hours", 9999),
                ["backup_log_overdue"] = ("minutes", 99999),
            };

        /// <summary>True when <paramref name="alert"/> is in <see cref="FixedNeverMarkers"/>, its declared unit matches
        /// the entry's unit (ordinal ignore case), and <paramref name="value"/> equals the declared marker. A real backup
        /// exactly 9,999 hours (or 99,999 minutes) old reads as "never" for that one hour; any other reading, including a
        /// real age above the marker, renders as an age. Census: AlertNeverMarkerCensusTests.</summary>
        internal static bool IsFixedNeverMarker(AlertDefinition alert, double value) =>
            alert != null
            && !string.IsNullOrEmpty(alert.Id)
            && FixedNeverMarkers.TryGetValue(alert.Id, out var entry)
            && string.Equals(alert.Unit, entry.Unit, StringComparison.OrdinalIgnoreCase)
            && value == entry.Marker;

        /// <summary>The operator-facing sentence for a fixed "never backed up" marker reading. Three sentences at most,
        /// no em-dash, straight quotes (dev/VOICE_GUIDE.md).</summary>
        internal static string NoBackupOnRecordMessage(AlertDefinition alert, double value, string severity)
        {
            var reason = alert != null
                && !string.IsNullOrEmpty(alert.Id)
                && AlertSubjectResolver.WorstDatabaseSpecs.TryGetValue(alert.Id, out var spec)
                && !string.IsNullOrWhiteSpace(spec.NeverReason)
                ? spec.NeverReason!
                : "no backup on record";
            var head = char.ToUpperInvariant(reason[0]) + reason.Substring(1);
            var unitWord = alert?.Unit ?? "hours";
            return $"{head} ({severity.ToLowerInvariant()}) for at least one database. "
                + $"The alert query marks that as {value:N0} {unitWord}, so the reading is not an age. "
                + "Back up every database the alert lists.";
        }

        /// <summary>SQL Server's placeholder for "no date": what <c>DATABASEPROPERTYEX(...,
        /// 'LastGoodCheckDbTime')</c> and <c>dbi_dbccLastKnownGood</c> report for a database that has
        /// never had a clean DBCC CHECKDB.</summary>
        internal static readonly DateTime SqlServerNoDate = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        /// <summary>How far past 1900-01-01 an implied date may land and still be the placeholder.
        /// Two days, because the reading is <c>DATEDIFF(HOUR, last_good, GETDATE())</c> on the SERVER's
        /// local clock and this check runs on ours: the server may sit anywhere from 12 hours behind
        /// UTC to 14 hours ahead, DATEDIFF counts whole hour boundaries (up to 1 hour off), and the
        /// message may be built a little after the query ran. That puts the placeholder within about
        /// 15 hours of 1900-01-01 as seen from here. Two days covers that with room for a drifting
        /// clock, and no real CHECKDB date can be anywhere near 1900.</summary>
        internal static readonly TimeSpan NeverCheckedMargin = TimeSpan.FromDays(2);

        /// <summary>
        /// True when an <c>integrity_check_overdue</c> reading is SQL Server's "never checked"
        /// placeholder rather than an age.
        ///
        /// <para><b>INVARIANT D (lane alert-correctness, 2026-09-19): a reading an operator cannot
        /// interpret is not a reading.</b> For a database that has never had a clean CHECKDB the
        /// query counts hours from 1900-01-01, and the message used to say "1,110,757.0 hrs". The
        /// placeholder is recognised by the date it IMPLIES (now minus the hours, at or before
        /// 1900-01-01 plus <see cref="NeverCheckedMargin"/>), never by a magic number: the reading grows
        /// by one every hour (1,110,750 on 2026-09-18, 1,110,757 seven hours later), so any fixed
        /// number is wrong within the hour. A reading too large to subtract from now at all implies
        /// a date before year 1 and is the placeholder too.</para>
        ///
        /// <para>Scope, stated: only this alert. The three backup-overdue alerts mark "never backed
        /// up" with a fixed literal in their queries (9999 or 99999, unlike the integrity reading,
        /// which grows every hour) and are handled by <see cref="FixedNeverMarkers"/>, which declares
        /// their fixed markers (census: AlertNeverMarkerCensusTests). Exports and history still carry
        /// the raw number (the ruled cost). Census: IntegrityNeverCheckedMessageTests.</para>
        /// </summary>
        internal static bool IsNeverCheckedReading(AlertDefinition alert, double hours, DateTime nowUtc)
        {
            if (!string.Equals(alert.Id, IntegrityCheckOverdueId, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(alert.Unit, "hours", StringComparison.OrdinalIgnoreCase)) return false;
            if (double.IsNaN(hours) || hours <= 0) return false;

            var sinceFloor = nowUtc - (SqlServerNoDate + NeverCheckedMargin);
            return hours >= sinceFloor.TotalHours;
        }

        /// <summary>The operator-facing sentence for a never-checked reading. Three sentences at most,
        /// no em-dash, straight quotes (dev/VOICE_GUIDE.md).</summary>
        internal static string NeverCheckedMessage(double hours, string severity) =>
            $"Never checked ({severity.ToLowerInvariant()}): at least one user database has no clean DBCC CHECKDB on record. "
            + $"SQL Server stores that as the date 1900-01-01, so the raw reading of {hours:N0} hours is not an age. "
            + "Schedule DBCC CHECKDB for every user database.";

        public void Dispose()
        {
            Stop();
            try
            {
                // K6: a stop that timed out leaves a trace (the bool Wait returns was dropped before).
                var loop = _loopTask;
                if (loop != null && !loop.Wait(TimeSpan.FromSeconds(5)))
                    _logger.LogWarning("Alert evaluation loop did not stop within 5 s of Dispose");
            }
            catch { /* best effort: a loop that faulted or was cancelled has stopped */ }
            // An orderly shutdown is the other end-of-cycle: flush anything the last cycle deferred so a
            // stop between cycles costs nothing at all. Best effort, like every other write here.
            try { FlushFailureStore(); } catch { /* a store that cannot be written never blocks shutdown */ }
            _cts?.Dispose();
            _evaluationLock?.Dispose();
        }
    }

    /// <summary>An alert query that could not be evaluated on its most recent attempt. #68 LEG 2.
    /// eval-failure-visible (2026-09-06): the record is durable and episode-aware now —
    /// <see cref="FirstFailureUtc"/> stamps when the current failing run began (carried unchanged across
    /// failing ticks so the panel shows "failing since" and the audit fires once) and
    /// <see cref="FailureCount"/> is how many consecutive failing checks this episode has seen. The four
    /// positional members keep their shape so every existing reader and the on-disk JSON round-trip
    /// unchanged.</summary>
    public sealed record AlertEvalFailure(string AlertId, string ServerName, DateTime LastFailureUtc, string ErrorSummary)
    {
        /// <summary>When the current failing episode first opened. default(DateTime) for a record built
        /// by the positional constructor alone; every record this service creates stamps it.</summary>
        public DateTime FirstFailureUtc { get; init; }

        /// <summary>Consecutive failing checks in the current episode (&gt;= 1).</summary>
        public int FailureCount { get; init; } = 1;
    }

    /// <summary>
    /// Which of the four conditions actually fired an alert. Four bases can trip one alert, and
    /// only two of them involve a threshold the definition carries, so the basis has to travel
    /// with the decision or the message ends up naming whatever number was nearest to hand.
    /// </summary>
    public enum AlertBasisKind
    {
        /// <summary>A fixed threshold from the alert definition was crossed.</summary>
        FixedThreshold,
        /// <summary>An IQR threshold learned from this alert's own recent samples was crossed.</summary>
        LearnedBaseline,
        /// <summary>A slope over the rolling 72 h window. Fires on shape, so there is NO threshold.</summary>
        TrendAnomaly,
        /// <summary>The legacy percentage-off-a-baseline-average rule. The numbers are a percentage and an average.</summary>
        BaselineDeviation,
        /// <summary>The firing condition was not recorded. Prints no number rather than a plausible one.</summary>
        Unrecorded,
    }

    /// <summary>
    /// The basis that fired, carried out of the decision block so the message can name it
    /// (2026-08-05). Every numeric field is nullable and null unless THIS basis measured it:
    /// <see cref="Threshold"/> is null for a trend fire because a slope has no threshold, and
    /// that null is the whole point — the old code substituted 0 and printed "above 0.0".
    /// </summary>
    public sealed record FiringBasis(
        AlertBasisKind Kind,
        double? Threshold = null,
        double? BaselineAverage = null,
        double? DeviationPercent = null,
        double? DeviationLimitPercent = null,
        AdaptiveExplanation? Why = null)
    {
        public static FiringBasis Fixed(double threshold)
            => new(AlertBasisKind.FixedThreshold, Threshold: threshold);

        /// <summary>A learned fire: <paramref name="threshold"/> is the fence IN FORCE (the learned
        /// fence or the product floor, whichever is further out; AdaptiveBounds.Decide).</summary>
        public static FiringBasis Learned(double threshold, AdaptiveExplanation why)
            => new(AlertBasisKind.LearnedBaseline, Threshold: threshold, Why: why);

        /// <summary>A trend forecast fire. A slope has no threshold; <paramref name="why"/> carries
        /// the slope and the hours until the fixed warning is crossed.</summary>
        public static FiringBasis Trend(AdaptiveExplanation why)
            => new(AlertBasisKind.TrendAnomaly, Why: why);

        public static FiringBasis Deviation(double baselineAverage, double deviationPercent, double limitPercent)
            => new(AlertBasisKind.BaselineDeviation,
                   BaselineAverage: baselineAverage,
                   DeviationPercent: deviationPercent,
                   DeviationLimitPercent: limitPercent);

        public static FiringBasis Unknown()
            => new(AlertBasisKind.Unrecorded);
    }

    /// <summary>The numbers a learned or trend fire states (INV-B6). Median and WindowDays come from the
    /// stats row; Floor and FixedWarning from AdaptiveFloors and the definition; Slope/Eta for trend only.
    /// Census: AdaptiveExplanationCensusTests.</summary>
    public sealed record AdaptiveExplanation(double Median, double WindowDays, double Floor, double FixedWarning,
        bool AcrossAllServers, double? SlopePerHour = null, double? EtaHours = null);
}
