/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Tile = SQLTriage.Components.Shared;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// INVARIANT (K15, ruling T3-R7, lane antigravity-waves-1-7-land): <b>Pain Now and the Live Timeline judge file
    /// latency with the SAME thresholds</b>, the two disk latency alerts' own (disk_latency_read, disk_latency_write),
    /// read through the same reader the Live Timeline uses (<c>LiveTileRules.From</c> over
    /// <c>AlertDefinitionService.GetAlert</c>) and coloured by the same rule (<c>LiveTileLayout.Level</c>).
    /// <see cref="PainNowService"/> reads them on every sample and passes them to <see cref="PainNowAnalyzer.Analyze"/>.
    /// A null alert is one that could not be read (a damaged store, or the alert is missing from it): that direction is
    /// judged with the analyser's constants and the result says so (<see cref="DefaultsNotice"/>). A DISABLED alert
    /// keeps its definition, so its thresholds are still used. Guard: A2Tail3SiteTests.
    /// </summary>
    public sealed record PainLatencyRules(Tile.LiveTileAlert? Read, Tile.LiveTileAlert? Write)
    {
        /// <summary>What Pain Now says when a file was judged with the constants because an alert could not be read.</summary>
        public const string DefaultsNotice =
            "Storage latency is judged with default thresholds: the disk latency alerts could not be read.";

        /// <summary>Neither alert could be read (a damaged alert store, or no alert store at all).</summary>
        public static readonly PainLatencyRules Unreadable = new(null, null);

        /// <summary>True when both alerts were read.</summary>
        public bool Readable => Read != null && Write != null;

        /// <summary>The two latency alerts exactly as the Live Timeline reads them: <paramref name="get"/> is
        /// AlertDefinitionService.GetAlert and <paramref name="storeDamaged"/> its IsStoreDamaged.</summary>
        public static PainLatencyRules From(Func<string, SQLTriage.Data.Models.AlertDefinition?> get, bool storeDamaged)
        {
            var rules = Tile.LiveTileRules.From(get, storeDamaged, baselineOn: false);
            return new PainLatencyRules(rules.LatencyRead, rules.LatencyWrite);
        }
    }

    /// <summary>
    /// The "What hurts now" judgement (lane live-pain-now, stage B, 2026-09-27). A PURE function:
    /// <c>(previous snapshot?, current snapshot) -> ranked items</c>. Every threshold is a named constant here.
    ///
    /// <para><b>Invariants</b> (pinned by PainNowAnalyzerTests and three declared mutations):
    /// INV-P1, every rate is a DELTA between two samples of the same server over the measured window, never a
    /// since-startup total; a counter that went DOWN, or a changed sqlserver_start_time, is a reset: that
    /// sample's delta is dropped and a notice says so. A key missing from the previous sample contributes no
    /// delta; a section unavailable in either sample is "warming up" for delta purposes (R-M6).
    /// INV-P2, idle/benign waits are filtered by the ONE classifier,
    /// <see cref="WaitCategoryClassifier.IsIdleBenign"/>; there is no idle list here.
    /// INV-P3, one failing section never blanks the others: each signal reads only its own section, and the
    /// empty state names ONLY the signals that answered (R-H4).</para>
    /// </summary>
    public static class PainNowAnalyzer
    {
        /// <summary>
        /// INV-F1 (fix round 1, 2026-09-28; widened 2026-10-26, lane bundle-dashboard-refresh-default, ruling R-PN): a
        /// delta is judged only over a WATCHED window, one of at most two scheduled refresh ticks, and never less than
        /// this many seconds (the floor). An older previous sample (the panel was off screen, the circuit slept, a tick
        /// was missed twice) is discarded and the delta signals warm up again, so a rate is never an average over a gap
        /// nobody watched. The bound in force is <see cref="WindowBoundFor"/> of the refresh interval, which
        /// PainNowPanel passes; the default argument of <see cref="Analyze"/> is this floor. Pinned by
        /// PainNowAnalyzerTests.A_window_of_300_s_is_judged_and_301_s_starts_a_fresh_window (the floor) and
        /// PainNowAnalyzerTests.At_a_300_s_refresh_a_320_s_window_is_judged_and_601_s_starts_fresh (two ticks).
        /// </summary>
        public const double MaxDeltaWindowSeconds = 300;

        /// <summary>
        /// The stale-window bound for a refresh interval: <c>max(300, 2 x interval)</c> seconds (R-PN). At the 300 s
        /// dashboard default consecutive samples sit about 300 s apart plus load jitter, so a bare 300 s bound would
        /// discard about half the windows, and every window at 600 or 900 s.
        /// </summary>
        public static double WindowBoundFor(int refreshIntervalSeconds) =>
            Math.Max(MaxDeltaWindowSeconds, 2.0 * refreshIntervalSeconds);

        // ── Signal 1: blocking, one item per HEAD blocker ─────────────────────────────
        public const double BlockingWarningSeconds = 30;
        public const double BlockingCriticalSeconds = 300;
        public const int InputBufferChars = 200;

        // ── Signal 2: top non-idle waits (delta) ─────────────────────────────────────
        // INV-R2 (fix round 2 C2, 2026-09-28, orchestrator ruling): Warning is half a session waiting continuously,
        // Critical two sessions. At 100 ms/s a 2-session blocking chain was outranked by PREEMPTIVE_OS_DEVICEOPS at
        // 101 ms/s ("about 0.1 sessions waiting") on AG2. Pinned by
        // PainNowAnalyzerTests.Wait_rate_thresholds_hold_at_the_boundaries.
        public const double WaitWarningMsPerSec = 500;
        public const double WaitCriticalMsPerSec = 2000;
        public const int MaxWaitItems = 3;

        // ── Signal 3: worker / CPU pressure ──────────────────────────────────────────
        // INV-E1 (stage E, 2026-09-28, orchestrator ruling): THREADPOOL pressure is judged by (a) THREADPOOL wait time
        // ACCRUED over the window (the wait-stats delta, ms/s) or (b) waiters present in BOTH samples of a usable
        // window (the smaller of the two counts). Never by one instant's waiter count and never by a THREADPOOL task's
        // wait_duration_ms: an IDLE default instance showed Critical "17 tasks ... longest 43.8 h" that never reached
        // wait stats (meta evidence/live-pain-now-2026-09-27/gateD/live/idle-DEFAULT.log). With no usable previous
        // sample THREADPOOL is not judged. THREADPOOL is reported ONLY by the Workers item, never in the top waits.
        // Pinned by PainNowAnalyzerTests.Worker_pressure_thresholds,
        // PainNowAnalyzerTests.The_B1_replay_17_waiters_in_one_sample_and_nothing_accrued_raises_nothing and
        // PainNowAnalyzerTests.THREADPOOL_is_reported_only_by_the_Workers_item.
        // Recorded, no code (ruled 2026-09-29, lane blocking-tree-chain-count): the two samples are consecutive refresh
        // ticks, R apart (the toolbar refresh, 300 s by default since 2026-10-26, 5 s to 15 min; 2R after a skipped
        // tick; at most WindowBoundFor(R)). "Both samples" locks in step with any burst whose period divides R: a once-a-minute
        // job at R = 60 s can read as persistent on every refresh when both samples land inside its run. UNTESTED,
        // never observed. The B1 job step's job, SQLWATCH-INTERNAL-CHECKS on lpc:MSI, runs every 1 minute, daily from
        // 00:00:43 (msdb freq_type 4, freq_subday_type 4, interval 1; measured 2026-09-29 01:04 NZDT). Other instances
        // are unmeasured, and whether each run produces waiters is UNTESTED. tempdb (signal 6) inherits the same
        // exposure.
        // COVERED SINCE 2026-11-25 (lane bundle-sp-triage-and-alerts, member painnow-one-instant-signals; orchestrator
        // RESOURCE_SEMAPHORE accrued over the window, or grant waiters in both samples) and for the CPU-QUEUE half of
        // Workers (the smaller of the two samples' runnable-per-scheduler averages). A signal with no usable two-sample
        // input (first sample, stale window, restart, the previous sample's section missing AND no usable wait delta) is
        // WARMING UP, never Checked. No minimum window (R-C1, as INV-E1 and INV-4). Pinned by PainNowAnalyzerTests rows
        // P1-P14 (P1_..., P14_...) and Gated/PainNowPanelRenderTests.Warming_up_state_says_what_is_waiting_for_a_second_sample.
        public const string ThreadpoolWaitType = "THREADPOOL";
        public const double ThreadpoolWarningMsPerSec = 100;
        public const double ThreadpoolCriticalMsPerSec = 1_000;
        public const int ThreadpoolWarningWaiters = 1;
        public const int ThreadpoolCriticalWaiters = 5;
        public const double RunnableWarningPerScheduler = 1;
        public const double RunnableCriticalPerScheduler = 4;
        public const double SignalShareWarning = 0.25;
        public const double SignalShareMinNonIdleMsPerSec = 1000;

        // ── Signal 4: memory grant waiters ───────────────────────────────────────────
        // INV-E1 for memory grants (Q1 hybrid, Q2 thresholds; see the COVERED note at signal 3). The wait type is matched
        // exactly: RESOURCE_SEMAPHORE, not RESOURCE_SEMAPHORE_QUERY_COMPILE. It is reported ONLY by this item, never in
        // the top waits. No single waiter's wait duration is judged. The accrued thresholds mirror THREADPOOL's and are a
        public const string GrantWaitType = "RESOURCE_SEMAPHORE";
        public const double GrantWarningMsPerSec = 100;
        public const double GrantCriticalMsPerSec = 1_000;
        public const int GrantWarningWaiters = 1;
        public const int GrantCriticalWaiters = 5;

        // ── Signal 5: storage latency per file (delta) ───────────────────────────────
        // K15 (T3-R7): the four latency constants below are the FALLBACK only. A file is judged with the disk latency
        // alerts' thresholds (PainLatencyRules, passed by PainNowService); a direction whose alert could not be read
        // uses these, and the result then carries PainLatencyRules.DefaultsNotice.
        public const int MinFileIosInWindow = 20;
        public const double DataLatencyWarningMs = 20;
        public const double DataLatencyCriticalMs = 50;
        public const double LogWriteWarningMs = 10;
        public const double LogWriteCriticalMs = 20;
        public const int MaxStorageItems = 5;

        // ── Signal 6: tempdb page contention ─────────────────────────────────────────
        // INV-4 (lane blocking-tree-chain-count, 2026-09-29; the twin of INV-E1): tempdb is judged by tasks waiting on
        // PAGELATCH_* for a tempdb page in BOTH samples of a usable window (the smaller of the two counts), bounded like
        // R-E1 (not stale, no restart, the previous sample's tempdb section answered). Never by one instant's count and
        // never by a task's wait duration (no duration is read). The predicate counts EVERY tempdb page, so the item
        // says "tempdb pages", never allocation pages. No accrued measure exists for tempdb: sys.dm_os_wait_stats has no
        // database dimension, and sys.dm_db_index_operational_stats(2, ...).page_latch_wait_in_ms is per heap or B-tree
        // (no allocation pages) and resets or vanishes when an object is dropped or leaves the metadata cache. With no
        // usable previous sample, tempdb is WARMING UP, never Checked. The lock-step exposure recorded beside INV-E1
        // applies here too (UNTESTED). Pinned by PainNowAnalyzerTests.Tempdb_contention_thresholds,
        // PainNowAnalyzerTests.A_B1_shaped_tempdb_replay_10_waiters_in_one_sample_raises_nothing and
        // PainNowAnalyzerTests.Tempdb_waiters_in_both_samples_count_only_inside_a_usable_window.
        public const int TempdbWarningTasks = 2;
        public const int TempdbCriticalTasks = 10;

        // ── Signal 7: log space (R-H3 replacement) ───────────────────────────────────
        public const int LogWarningPercent = 80;
        public const int LogCriticalPercent = 95;

        // ── Signal 8: availability ───────────────────────────────────────────────────
        /// <summary>Job runs that ENDED this many minutes ago or less (passed to the sampler's SQL).</summary>
        public const int JobWindowMinutes = 60;

        // ── Signal 9: the SQL Agent job history limiter ──────────────────────────────
        // Invariant (lane bundle-agent-job-history-limiter-checks, 2026-11-19): the limiter (msdb.dbo.sp_jobhistory_row_limiter,
        // run by SQL Server Agent after every job run) is reported when a run of it is in flight for long, when sessions
        // wait behind it for long, or when it used a lot of CPU over the watched window. The advice never says to KILL it:
        // its deletes are one open transaction. A section that failed is "not visible"; a section that does not apply
        // (no SQL Server Agent: PainNowSnapshot.Limiter is null with no reason) is not checked, not warming up and not
        // "not visible". Pinned by PainNowJobHistoryLimiterTests (one case per shape row L0 to L19).
        // The seconds are the Blocking thresholds, on the longer of a limiter request's elapsed time and its longest
        // waiter's wait.
        public const double LimiterWarningSeconds = 30;
        public const double LimiterCriticalSeconds = 300;
        // CPU time the limiter used per second of the watched window, from the sys.dm_exec_procedure_stats delta (a rank
        // among msdb procedures would double-count: those totals include nested calls). These two are SQLTriage's choice,
        // not a vendor limit. The arithmetic: the limiter's whole-table count measured 15 ms of CPU per run at 78,642
        // rows on SQL Server 2022 (meta evidence/corpus-check-agent-job-history-limiter-cost-2026-11-18/measure/m2.NEW2022.out).
        // Scaled by rows (BELIEVED, not measured) that is about 190 ms per run at 1,000,000 rows, so 20 ms/s is about six
        // job runs a minute on such a table. Critical is ten times that.
        public const double LimiterCpuWarningMsPerSec = 20;
        public const double LimiterCpuCriticalMsPerSec = 200;
        internal const string LimiterProcedure = "msdb.dbo.sp_jobhistory_row_limiter";
        internal const string LimiterRunningTitle = "SQL Agent job history limiter is running";
        internal const string LimiterCpuTitle = "SQL Agent job history limiter is using CPU";
        internal const string LimiterDoNotKill = "Do not KILL it blind: its deletes are one open transaction. Read the msdb log space and who waits behind it first, then turn the limiter off with msdb.dbo.sp_set_sqlagent_properties.";
        internal const string LimiterTurnOff = "Turn the limiter off with msdb.dbo.sp_set_sqlagent_properties.";

        public static string SignalName(PainSignal s) => s switch
        {
            PainSignal.Blocking => "blocking",
            PainSignal.Waits => "waits",
            PainSignal.Workers => "workers",
            PainSignal.MemoryGrants => "memory grants",
            PainSignal.Storage => "storage",
            PainSignal.Tempdb => "tempdb",
            PainSignal.Log => "log",
            PainSignal.Jobs => "jobs",
            PainSignal.Availability => "AG",
            PainSignal.JobHistoryLimiter => "job history limiter",
            _ => s.ToString(),
        };

        /// <summary>
        /// INV-F3 (fix round 1, 2026-09-28): what the subtitle adds after the server it sampled, so the panel never
        /// silently shows a server other than the one the dashboard's Instance selector names. Null when the two
        /// agree or nothing is selected. "ALL" samples what the dashboard's single-instance panels query and says so.
        /// Pinned by PainNowAnalyzerTests.The_subtitle_says_which_instance_it_shows_when_the_selector_names_another.
        /// </summary>
        public static string? SelectionNote(string? selectedInstance, string sampledServer)
        {
            var selected = selectedInstance?.Trim();
            if (string.IsNullOrEmpty(selected)) return null;
            if (string.Equals(selected, "ALL", StringComparison.OrdinalIgnoreCase))
                return $"(all instances selected; showing {sampledServer})";
            return string.Equals(selected, sampledServer?.Trim(), StringComparison.OrdinalIgnoreCase)
                ? null
                : $"(the Instance selector shows {selected}; showing {sampledServer})";
        }

        /// <summary>
        /// The subtitle's window phrase. "last N s on X" when a delta signal was judged over N s; while a delta signal
        /// warms up, "first sample on X" ONLY for a real first sample and "fresh window on X" after a stale window,
        /// a restart or a counter reset (fix round 2 G3; PROVED wrong before it, meta
        /// evidence/live-pain-now-2026-09-27/gate2/live/f1live-NEW2022.log row A2); otherwise "on X". Pinned by
        /// PainNowAnalyzerTests.The_window_phrase_says_first_sample_only_for_a_real_first_sample.
        /// </summary>
        public static string WindowPhrase(PainNowResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            if (result.WindowSeconds is double w) return $"last {Math.Round(w):0} s on {result.Server}";
            if (result.WarmingUp.Count > 0)
                return $"{(result.FirstSample ? "first sample" : "fresh window")} on {result.Server}; rates from the next refresh";
            return $"on {result.Server}";
        }

        /// <param name="maxWindowSeconds">The stale-window bound (INV-F1): <see cref="WindowBoundFor"/> of the refresh
        /// interval in force. Defaults to the 300 s floor.</param>
        /// <param name="latency">K15 (T3-R7): the disk latency alerts' thresholds, as <see cref="PainNowService"/> read
        /// them. Null: the caller has no alert rules to pass (a pure-function test), so the constants judge and nothing is
        /// said; a rule set with a missing alert judges that direction with the constants and adds
        /// <see cref="PainLatencyRules.DefaultsNotice"/>.</param>
        public static PainNowResult Analyze(PainNowSnapshot? previous, PainNowSnapshot current,
            double maxWindowSeconds = MaxDeltaWindowSeconds, PainLatencyRules? latency = null)
        {
            if (current == null) throw new ArgumentNullException(nameof(current));

            var items = new List<PainItem>();
            var checkedSignals = new List<PainSignal>();
            var warming = new List<PainSignal>();
            var gaps = new List<PainSignalGap>();
            var notices = new List<string>();

            double? window = previous == null ? null : (current.SampledUtc - previous.SampledUtc).TotalSeconds;
            var restarted = previous != null
                && previous.SqlServerStartTime.HasValue && current.SqlServerStartTime.HasValue
                && previous.SqlServerStartTime.Value != current.SqlServerStartTime.Value;
            if (restarted)
                notices.Add("SQL Server restarted since the last sample: rates resume at the next refresh.");
            var stale = previous != null && !restarted && window > maxWindowSeconds;
            if (stale)
                notices.Add($"The previous sample was {Math.Round(window!.Value):0} s old; starting a fresh window: rates resume at the next refresh.");
            var deltaUsable = previous != null && window > 0 && window <= maxWindowSeconds && !restarted;

            void Gap(PainSignal signal, string section) =>
                gaps.Add(new PainSignalGap(signal, current.Unavailable.TryGetValue(section, out var why) ? why : "unavailable"));

            // 1. Blocking
            if (!current.Has(PainNowSampler.Sections.Blocking)) Gap(PainSignal.Blocking, PainNowSampler.Sections.Blocking);
            else { checkedSignals.Add(PainSignal.Blocking); items.AddRange(Blocking(current)); }

            // 2. Waits (delta), which also feeds the signal-wait share of signal 3.
            WaitDelta? waits = null;
            if (!current.Has(PainNowSampler.Sections.Waits)) Gap(PainSignal.Waits, PainNowSampler.Sections.Waits);
            else if (!deltaUsable || !previous!.Has(PainNowSampler.Sections.Waits)) warming.Add(PainSignal.Waits);
            else
            {
                waits = WaitsDelta(previous.Waits, current.Waits, window!.Value);
                if (waits.Reset)
                {
                    notices.Add("Wait counters went down since the last sample (a restart or DBCC SQLPERF clear): wait rates resume at the next refresh.");
                    warming.Add(PainSignal.Waits);
                    waits = null;
                }
                else
                {
                    checkedSignals.Add(PainSignal.Waits);
                    items.AddRange(WaitItems(waits, window.Value));
                }
            }

            // 3. Workers / CPU
            if (!current.Has(PainNowSampler.Sections.Workers) || current.Workers == null) Gap(PainSignal.Workers, PainNowSampler.Sections.Workers);
            else
            {
                // R-E1: "both samples" is bounded like every delta (not stale, no restart, the previous sample answered).
                var previousWorkers = deltaUsable && previous!.Has(PainNowSampler.Sections.Workers) ? previous.Workers : null;
                // Q4 (A): judged only when a sub-measure has a usable two-sample input (the wait delta or the previous workers).
                if (previousWorkers == null && waits == null) warming.Add(PainSignal.Workers);
                else
                {
                    checkedSignals.Add(PainSignal.Workers);
                    var w = Workers(current.Workers, previousWorkers, waits, window);
                    if (w != null) items.Add(w);
                }
            }

            // 4. Memory grants (INV-E1 hybrid, Q1-Q4)
            if (!current.Has(PainNowSampler.Sections.Grants)) Gap(PainSignal.MemoryGrants, PainNowSampler.Sections.Grants);
            else
            {
                var previousGrants = deltaUsable && previous!.Has(PainNowSampler.Sections.Grants) ? previous.GrantWaiters : null;
                if (previousGrants == null && waits == null) warming.Add(PainSignal.MemoryGrants);
                else
                {
                    checkedSignals.Add(PainSignal.MemoryGrants);
                    var g = Grants(current.GrantWaiters, previousGrants, waits, window);
                    if (g != null) items.Add(g);
                }
            }

            // 5. Storage (delta)
            if (!current.Has(PainNowSampler.Sections.Storage)) Gap(PainSignal.Storage, PainNowSampler.Sections.Storage);
            else if (!deltaUsable || !previous!.Has(PainNowSampler.Sections.Storage)) warming.Add(PainSignal.Storage);
            else
            {
                var storage = StorageItems(previous.Files, current.Files, window!.Value, latency, out var reset, out var judgedWithDefaults);
                if (reset)
                {
                    notices.Add("File I/O counters went down since the last sample (a restart or a database brought online): storage latency resumes at the next refresh.");
                    warming.Add(PainSignal.Storage);
                }
                else
                {
                    checkedSignals.Add(PainSignal.Storage);
                    items.AddRange(storage);
                    // K15 (T3-R7): a file measured against the constants because an alert could not be read says so.
                    if (judgedWithDefaults) notices.Add(PainLatencyRules.DefaultsNotice);
                }
            }

            // 6. tempdb page contention (INV-4): waiters in both samples of a usable window; otherwise warming up.
            if (!current.Has(PainNowSampler.Sections.Tempdb) || current.Tempdb == null) Gap(PainSignal.Tempdb, PainNowSampler.Sections.Tempdb);
            else if (!deltaUsable || !previous!.Has(PainNowSampler.Sections.Tempdb) || previous.Tempdb == null) warming.Add(PainSignal.Tempdb);
            else
            {
                checkedSignals.Add(PainSignal.Tempdb);
                var t = Tempdb(previous.Tempdb, current.Tempdb);
                if (t != null) items.Add(t);
            }

            // 7. Log space
            if (!current.Has(PainNowSampler.Sections.Log)) Gap(PainSignal.Log, PainNowSampler.Sections.Log);
            else { checkedSignals.Add(PainSignal.Log); items.AddRange(LogItems(current.Logs)); }

            // 8a. Agent jobs
            if (!current.Has(PainNowSampler.Sections.Jobs)) Gap(PainSignal.Jobs, PainNowSampler.Sections.Jobs);
            else
            {
                checkedSignals.Add(PainSignal.Jobs);
                var j = Jobs(current.JobFailures);
                if (j != null) items.Add(j);
            }

            // 8b. AG health, only when HADR is enabled (off = nothing to check, and not claimed as checked).
            if (!current.Has(PainNowSampler.Sections.Ag) || current.HadrEnabled == null) Gap(PainSignal.Availability, PainNowSampler.Sections.Ag);
            else if (current.HadrEnabled == true)
            {
                checkedSignals.Add(PainSignal.Availability);
                items.AddRange(AgItems(current.AgUnhealthy));
            }

            // 9. The SQL Agent job history limiter. A null Limiter with no reason is "does not apply" (no SQL Server
            // Agent): not checked, not warming up, not "not visible". The CPU part is a delta, bounded like every delta
            // (not stale, no restart, the previous sample's section answered); the request part is judged every sample.
            if (!current.Has(PainNowSampler.Sections.Limiter)) Gap(PainSignal.JobHistoryLimiter, PainNowSampler.Sections.Limiter);
            else
            {
                if (current.Limiter != null) checkedSignals.Add(PainSignal.JobHistoryLimiter);
                var previousLimiter = deltaUsable && previous!.Has(PainNowSampler.Sections.Limiter) ? previous.Limiter : null;
                var l = current.Limiter == null ? null : JobHistoryLimiter(previousLimiter, current, window);
                if (l != null) items.Add(l);
            }

            string? cannotSee = null;
            if (checkedSignals.Count == 0 && warming.Count == 0)
            {
                var reasons = gaps.Select(g => g.Reason).Distinct(StringComparer.Ordinal).Take(2).ToList();
                cannotSee = reasons.Count == 0 ? "no signal answered" : string.Join("; ", reasons);
            }

            return new PainNowResult
            {
                Server = current.Server,
                SampledUtc = current.SampledUtc,
                FirstSample = previous == null,
                // INV-F1/F3: a window is shown only when a delta signal (waits, storage) was actually judged.
                WindowSeconds = deltaUsable && (checkedSignals.Contains(PainSignal.Waits) || checkedSignals.Contains(PainSignal.Storage))
                    ? window : null,
                Items = Rank(items),
                Checked = checkedSignals,
                WarmingUp = warming,
                NotVisible = gaps,
                Notices = notices,
                CannotSee = cannotSee,
            };
        }

        /// <summary>Critical, then Warning, then Info; inside a severity by impact, then signal order, then title.</summary>
        public static IReadOnlyList<PainItem> Rank(IEnumerable<PainItem> items) =>
            items.OrderBy(i => i.Severity)
                 .ThenByDescending(i => i.Impact)
                 .ThenBy(i => i.Signal)
                 .ThenBy(i => i.Title, StringComparer.Ordinal)
                 .ToList();

        // ── 1 ─────────────────────────────────────────────────────────────────────────
        private static IEnumerable<PainItem> Blocking(PainNowSnapshot s)
        {
            if (s.Blocked.Count == 0) yield break;

            var blockedSpids = new HashSet<int>(s.Blocked.Select(b => b.BlockedSpid));
            var edges = s.Blocked.Select(b => (Blocked: b.BlockedSpid, Blocker: b.BlockerSpid)).ToList();
            var heads = s.Blocked.Select(b => b.BlockerSpid).Where(spid => !blockedSpids.Contains(spid)).Distinct().OrderBy(x => x);

            foreach (var head in heads)
            {
                // Every session whose chain leads to this head (the ONE count: SQLTriage.Data.BlockingChainCount,
                // fix round 2 C3), and the longest wait among the blocked tasks of that chain.
                var seen = SQLTriage.Data.BlockingChainCount.Beneath(head, edges);
                var direct = SQLTriage.Data.BlockingChainCount.Direct(head, edges);
                long maxWait = s.Blocked
                    .Where(b => seen.Contains(b.BlockedSpid) && (b.BlockerSpid == head || seen.Contains(b.BlockerSpid)))
                    .Select(b => b.WaitMs).DefaultIfEmpty(0).Max();

                var n = seen.Count;
                var seconds = maxWait / 1000.0;
                var severity = seconds >= BlockingCriticalSeconds ? PainSeverity.Critical
                             : seconds >= BlockingWarningSeconds ? PainSeverity.Warning
                             : PainSeverity.Info;
                var info = s.Heads.FirstOrDefault(h => h.Spid == head);
                var idle = info != null && !info.HasRequest;
                var sessions = SQLTriage.Data.BlockingChainCount.Sessions(n, direct);
                var title = idle && info!.OpenTran > 0
                    ? $"SPID {head} is idle in an open transaction and blocks {sessions}"
                    : $"SPID {head} blocks {sessions}";
                var where = info == null ? "" : Join(", ", Join("@", info.Login, info.Host), info.Database);
                string? detail = null;
                if (idle && !string.IsNullOrWhiteSpace(info!.InputBuffer))
                {
                    var buffer = info.InputBuffer!.Trim();
                    if (buffer.Length > InputBufferChars) buffer = buffer.Substring(0, InputBufferChars);
                    detail = "Last batch: " + buffer;
                }
                if (idle && info!.IdleSec.HasValue)
                    detail = Join(" | ", $"idle for {Seconds(info.IdleSec.Value)}", detail);

                yield return new PainItem(severity, PainSignal.Blocking, title,
                    $"{n} blocked, longest {Seconds(seconds)}", where, "/sessions", n, null, detail);
            }
        }

        // ── 2 ─────────────────────────────────────────────────────────────────────────
        private sealed class WaitDelta
        {
            public bool Reset;
            public readonly List<(string Type, double MsPerSec)> NonIdle = new();
            public double NonIdleMsPerSec;
            public double SignalMsPerSec;
        }

        private static WaitDelta WaitsDelta(List<WaitStatRow> previous, List<WaitStatRow> current, double window)
        {
            var result = new WaitDelta();
            var prior = new Dictionary<string, WaitStatRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in previous) prior[p.WaitType] = p;

            foreach (var cur in current)
            {
                if (!prior.TryGetValue(cur.WaitType, out var before)) continue; // no previous value: no delta
                if (cur.WaitMs < before.WaitMs || cur.Tasks < before.Tasks || cur.SignalMs < before.SignalMs)
                {
                    result.Reset = true;
                    return result;
                }
                if (WaitCategoryClassifier.IsIdleBenign(cur.WaitType)) continue;
                var deltaMs = cur.WaitMs - before.WaitMs;
                var rate = deltaMs / window;
                result.NonIdleMsPerSec += rate;
                result.SignalMsPerSec += (cur.SignalMs - before.SignalMs) / window;
                result.NonIdle.Add((cur.WaitType, rate));
            }
            return result;
        }

        private static IEnumerable<PainItem> WaitItems(WaitDelta delta, double window) =>
            delta.NonIdle
                .Where(w => !string.Equals(w.Type, ThreadpoolWaitType, StringComparison.OrdinalIgnoreCase)) // R-E4: the Workers item reports it
                .Where(w => !string.Equals(w.Type, GrantWaitType, StringComparison.OrdinalIgnoreCase)) // P9: the MemoryGrants item reports it
                .Where(w => w.MsPerSec >= WaitWarningMsPerSec)
                .OrderByDescending(w => w.MsPerSec)
                .ThenBy(w => w.Type, StringComparer.Ordinal)
                .Take(MaxWaitItems)
                .Select(w => new PainItem(
                    w.MsPerSec >= WaitCriticalMsPerSec ? PainSeverity.Critical : PainSeverity.Warning,
                    PainSignal.Waits,
                    $"{w.Type} waits",
                    $"{w.MsPerSec.ToString("N0", CultureInfo.InvariantCulture)} ms/s (about {(w.MsPerSec / 1000).ToString("N1", CultureInfo.InvariantCulture)} sessions waiting)",
                    CategoryName(WaitCategoryClassifier.Classify(w.Type)),
                    "/dashboard/livewaits",
                    w.MsPerSec / 1000,
                    window,
                    null));

        // ── 3 ─────────────────────────────────────────────────────────────────────────
        private static PainItem? Workers(WorkerRow w, WorkerRow? previousWorkers, WaitDelta? waits, double? window)
        {
            // Q3 (A): the CPU queue is judged on the smaller of the two samples' runnable-per-scheduler averages (each
            // sample over its own scheduler count); with no usable previous workers sample it is not judged.
            static double PerScheduler(WorkerRow r) => r.Schedulers > 0 ? (double)r.Runnable / r.Schedulers : 0;
            double? persistentAvg = previousWorkers == null ? null : Math.Min(PerScheduler(previousWorkers), PerScheduler(w));
            double? share = waits != null && waits.NonIdleMsPerSec >= SignalShareMinNonIdleMsPerSec
                ? waits.SignalMsPerSec / waits.NonIdleMsPerSec
                : null;

            // INV-E1. (a) accrued: null when the wait delta is not usable (warming, reset, a Waits gap); a type absent
            // from either sample accrued nothing measurable (R-E7). (b) persistent: null unless the caller passed a
            // previous sample of a usable window (R-E1). Neither available: THREADPOOL is not judged.
            double? accrued = waits?.NonIdle
                .Where(t => string.Equals(t.Type, ThreadpoolWaitType, StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.MsPerSec);
            int? persistent = previousWorkers == null ? null : Math.Min(previousWorkers.ThreadpoolWaiters, w.ThreadpoolWaiters);
            var accruedFired = accrued >= ThreadpoolWarningMsPerSec;
            var persistentFired = persistent >= ThreadpoolWarningWaiters;
            PainSeverity? threadpool = accrued >= ThreadpoolCriticalMsPerSec || persistent >= ThreadpoolCriticalWaiters ? PainSeverity.Critical
                : accruedFired || persistentFired ? PainSeverity.Warning
                : null;
            var queueFired = persistentAvg >= RunnableWarningPerScheduler;
            var shareFired = share >= SignalShareWarning;
            PainSeverity? cpu = persistentAvg >= RunnableCriticalPerScheduler ? PainSeverity.Critical
                : queueFired || shareFired ? PainSeverity.Warning
                : null;
            if (threadpool == null && cpu == null) return null;
            // Critical sorts first (enum 0), so the worse of the two is the smaller value.
            var severity = threadpool == null ? cpu!.Value : cpu == null ? threadpool.Value
                : (PainSeverity)Math.Min((int)threadpool.Value, (int)cpu.Value);

            string? tpTitle = null, tpValue = null, cpuTitle = null, cpuValue = null;
            double impact = 0;
            double? itemWindow = null;
            if (threadpool != null)
            {
                // The value states what was measured, never a single task's duration (INV-E1).
                tpTitle = "Tasks are waiting for a worker thread (THREADPOOL)";
                tpValue = Join("; ",
                    accruedFired ? $"{accrued!.Value.ToString("N0", CultureInfo.InvariantCulture)} ms/s accrued over {Math.Round(window ?? 0):0} s" : null,
                    persistentFired ? $"{persistent} waiting in both samples" : null);
                // R-E4 (iii): accrued ms/s / 1,000 when (a) fired, else the persistent waiter count.
                impact = accruedFired ? accrued!.Value / 1000 : persistent!.Value;
                if (accruedFired) itemWindow = window;
            }
            if (cpu != null)
            {
                cpuTitle = queueFired ? "CPU queue: tasks are waiting for a scheduler"
                    : "Signal waits are a large share of non-idle waiting (CPU pressure)";
                // Q3 (A): when the runnable test and the signal share both fire, both reasons, joined with "; ".
                cpuValue = Join("; ",
                    queueFired ? $"{persistentAvg!.Value.ToString("N1", CultureInfo.InvariantCulture)} runnable per scheduler in both samples" : null,
                    shareFired ? $"{share!.Value.ToString("P0", CultureInfo.InvariantCulture)} of non-idle wait time" : null);
                if (shareFired) itemWindow = window;
                // C2-10: the CPU half's impact is the persistent average, never one sample's.
                impact = Math.Max(impact, persistentAvg ?? 0);
            }

            // INV-E2: the title names the condition that set the severity; on equal severity it names both (R-E4 ii).
            // Pinned by PainNowAnalyzerTests.The_Workers_title_names_the_condition_that_set_the_severity.
            var tpLeads = threadpool != null && (cpu == null || (int)threadpool.Value <= (int)cpu.Value);
            var cpuLeads = cpu != null && (threadpool == null || (int)cpu.Value <= (int)threadpool.Value);
            var title = tpLeads && cpuLeads ? $"{tpTitle}; {cpuTitle}" : tpLeads ? tpTitle! : cpuTitle!;
            var value = tpLeads ? Join("; ", tpValue, cpuValue) : Join("; ", cpuValue, tpValue);

            return new PainItem(severity, PainSignal.Workers, title, value,
                $"{w.Schedulers} visible online schedulers", "/live", impact, itemWindow, null);
        }

        // ── 4 ─────────────────────────────────────────────────────────────────────────
        // INV-E1 for memory grants (see signal 4's constants). (a) accrued: RESOURCE_SEMAPHORE ms/s over the window; null
        // when the wait delta is not usable; a type absent from either sample accrued nothing measurable. (b) persistent:
        // the smaller of the two samples' grant-waiter counts; null unless the caller passed the previous sample's waiters
        // of a usable window. The caller sends the signal to WarmingUp when both are null. All comparisons are >= (C2-10).
        private static PainItem? Grants(List<GrantWaiterRow> waiters, List<GrantWaiterRow>? previousWaiters, WaitDelta? waits, double? window)
        {
            double? accrued = waits?.NonIdle
                .Where(t => string.Equals(t.Type, GrantWaitType, StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.MsPerSec);
            int? persistent = previousWaiters == null ? null : Math.Min(previousWaiters.Count, waiters.Count);
            var accruedFired = accrued >= GrantWarningMsPerSec;
            var persistentFired = persistent >= GrantWarningWaiters;
            if (!accruedFired && !persistentFired) return null;
            var severity = accrued >= GrantCriticalMsPerSec || persistent >= GrantCriticalWaiters ? PainSeverity.Critical : PainSeverity.Warning;
            var value = Join("; ",
                accruedFired ? $"{accrued!.Value.ToString("N0", CultureInfo.InvariantCulture)} ms/s accrued over {Math.Round(window ?? 0):0} s" : null,
                persistentFired ? $"{persistent} waiting in both samples" : null);
            // P10: the requested memory (the item's Where line) is shown only when the current sample has waiters; else empty.
            var where = waiters.Count > 0 ? $"{waiters.Sum(g => g.RequestedKb).ToString("N0", CultureInfo.InvariantCulture)} KB requested" : string.Empty;
            // R-E4 (iii), as THREADPOOL: accrued ms/s / 1,000 when (a) fired, else the persistent waiter count.
            var impact = accruedFired ? accrued!.Value / 1000 : persistent!.Value;
            return new PainItem(severity, PainSignal.MemoryGrants, "Queries are waiting for a memory grant (RESOURCE_SEMAPHORE)",
                value, where, "/sessions", impact, accruedFired ? window : null, null);
        }

        // ── 5 ─────────────────────────────────────────────────────────────────────────
        /// <summary>A direction's latency counts only when it had enough I/Os in the window to mean something.</summary>
        private static bool EnoughIos(long ios) => ios >= MinFileIosInWindow;

        /// <summary>
        /// K15 (T3-R7): THE colour of one latency. With the alert read, the shared <c>LiveTileLayout.Level</c> decides
        /// (the alert's own operator and thresholds, as the Live Timeline tiles and /disk-io do); a disabled alert keeps
        /// its definition, so it is passed as enabled. With no alert (not read), the constants decide as they always did.
        /// </summary>
        private static Tile.LiveTileLevel LatencyLevel(double? ms, Tile.LiveTileAlert? alert, double defaultWarningMs, double defaultCriticalMs)
        {
            if (ms is not double v) return Tile.LiveTileLevel.None;
            if (alert != null) return Tile.LiveTileLayout.Level(v, alert with { Enabled = true });
            return v >= defaultCriticalMs ? Tile.LiveTileLevel.Critical
                : v >= defaultWarningMs ? Tile.LiveTileLevel.Warning
                : Tile.LiveTileLevel.None;
        }

        private static List<PainItem> StorageItems(List<FileIoRow> previous, List<FileIoRow> current, double window,
            PainLatencyRules? rules, out bool reset, out bool judgedWithDefaults)
        {
            reset = false;
            judgedWithDefaults = false;
            var prior = new Dictionary<(int, int), FileIoRow>();
            foreach (var p in previous) prior[(p.DatabaseId, p.FileId)] = p;

            var found = new List<(PainItem Item, double Latency)>();
            foreach (var cur in current)
            {
                if (!prior.TryGetValue((cur.DatabaseId, cur.FileId), out var before)) continue;
                if (cur.Reads < before.Reads || cur.Writes < before.Writes
                    || cur.ReadStallMs < before.ReadStallMs || cur.WriteStallMs < before.WriteStallMs)
                {
                    reset = true;
                    return new List<PainItem>();
                }

                var reads = cur.Reads - before.Reads;
                var writes = cur.Writes - before.Writes;
                double? readMs = EnoughIos(reads) ? (double)(cur.ReadStallMs - before.ReadStallMs) / reads : null;
                double? writeMs = EnoughIos(writes) ? (double)(cur.WriteStallMs - before.WriteStallMs) / writes : null;

                // K15 (T3-R7): each direction is judged by its own alert (reads by disk_latency_read, writes by
                // disk_latency_write, a log file's writes included); the constants only where that alert was not read.
                // A log file's reads are not judged, as before.
                var readLevel = cur.IsLog
                    ? Tile.LiveTileLevel.None
                    : LatencyLevel(readMs, rules?.Read, DataLatencyWarningMs, DataLatencyCriticalMs);
                var writeLevel = LatencyLevel(writeMs, rules?.Write,
                    cur.IsLog ? LogWriteWarningMs : DataLatencyWarningMs,
                    cur.IsLog ? LogWriteCriticalMs : DataLatencyCriticalMs);
                if (rules != null
                    && ((!cur.IsLog && readMs != null && rules.Read == null) || (writeMs != null && rules.Write == null)))
                    judgedWithDefaults = true;

                var level = readLevel > writeLevel ? readLevel : writeLevel;
                if (level == Tile.LiveTileLevel.None) continue;
                PainSeverity? severity = level == Tile.LiveTileLevel.Critical ? PainSeverity.Critical : PainSeverity.Warning;
                string what;
                double latency;
                if (cur.IsLog)
                {
                    latency = writeMs!.Value;
                    what = $"log writes {Ms(latency)} ms over {writes} writes";
                }
                else
                {
                    // The direction with the higher level is the one named; on a tie, the slower one (reads when equal).
                    var isRead = readLevel != writeLevel ? readLevel > writeLevel : (readMs ?? 0) >= (writeMs ?? 0);
                    latency = isRead ? readMs!.Value : writeMs!.Value;
                    what = isRead ? $"reads {Ms(latency)} ms over {reads} reads" : $"writes {Ms(latency)} ms over {writes} writes";
                }

                found.Add((new PainItem(severity.Value, PainSignal.Storage,
                    $"Slow {(cur.IsLog ? "log" : "data")} file {cur.FileName}",
                    what, cur.Database, null, latency, window, null), latency));
            }

            var ranked = found.OrderByDescending(f => f.Latency).Select(f => f.Item).ToList();
            if (ranked.Count > MaxStorageItems)
            {
                var more = ranked.Count - MaxStorageItems;
                ranked = ranked.Take(MaxStorageItems).ToList();
                var last = ranked[^1];
                ranked[^1] = last with { Detail = $"and {more} more slow file{(more == 1 ? "" : "s")}" };
            }
            return ranked;
        }

        // ── 6 ─────────────────────────────────────────────────────────────────────────
        private static PainItem? Tempdb(TempdbRow previous, TempdbRow current)
        {
            // INV-4: the smaller of the two samples' counts; one sample's count alone is never judged.
            var inBoth = Math.Min(previous.Tasks, current.Tasks);
            if (inBoth < TempdbWarningTasks) return null;
            var severity = inBoth >= TempdbCriticalTasks ? PainSeverity.Critical : PainSeverity.Warning;
            return new PainItem(severity, PainSignal.Tempdb,
                "Tasks are waiting on tempdb pages (PAGELATCH)",
                $"{inBoth} waiting on tempdb pages in both samples", "tempdb", "/dashboard/livetempdb", inBoth, null, null);
        }

        // ── 7 ─────────────────────────────────────────────────────────────────────────
        private static IEnumerable<PainItem> LogItems(List<LogSpaceRow> logs)
        {
            foreach (var l in logs)
            {
                if (l.PercentUsed >= LogCriticalPercent && !l.CanGrow)
                {
                    yield return new PainItem(PainSeverity.Critical, PainSignal.Log,
                        $"Log of {l.Database} is {l.PercentUsed}% full and cannot grow",
                        $"{l.PercentUsed}% used", $"waiting on {l.ReuseWait ?? "unknown"}", null, l.PercentUsed, null, null);
                }
                else if (l.PercentUsed >= LogWarningPercent
                         && !string.Equals(l.ReuseWait, "NOTHING", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(l.ReuseWait, "CHECKPOINT", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new PainItem(PainSeverity.Warning, PainSignal.Log,
                        $"Log of {l.Database} is {l.PercentUsed}% full and cannot be reused yet",
                        $"{l.PercentUsed}% used", $"waiting on {l.ReuseWait ?? "unknown"}", null, l.PercentUsed, null, null);
                }
            }
        }

        // ── 8 ─────────────────────────────────────────────────────────────────────────
        private static PainItem? Jobs(List<JobFailureRow> failures)
        {
            if (failures.Count == 0) return null;
            var names = failures.Select(f => f.JobName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var shown = string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
            var n = failures.Count;
            // K14 (W2R2): the read is TOP (PainNowSampler.JobFailureCap). A list that reached the cap is "at least N":
            // more runs may have failed in the window than the read returned.
            var atCap = n >= PainNowSampler.JobFailureCap;
            return new PainItem(PainSeverity.Warning, PainSignal.Jobs,
                atCap
                    ? $"At least {n} Agent job runs failed in the last {JobWindowMinutes} min"
                    : $"{n} Agent job run{(n == 1 ? "" : "s")} failed in the last {JobWindowMinutes} min",
                atCap ? $"at least {n} failed" : $"{n} failed", shown, "/dashboard/agent-jobs", n, null,
                failures.OrderByDescending(f => f.Ended).First().Message is string m && m.Length > 0
                    ? "Latest: " + (m.Length > InputBufferChars ? m.Substring(0, InputBufferChars) : m)
                    : null);
        }

        private static IEnumerable<PainItem> AgItems(List<AgHealthRow> rows) =>
            rows.GroupBy(r => r.AgName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new PainItem(PainSeverity.Critical, PainSignal.Availability,
                    $"Availability group {g.Key}: {g.Count()} database replica{(g.Count() == 1 ? " is" : "s are")} not healthy",
                    string.Join(", ", g.Select(r => r.Health).Distinct(StringComparer.OrdinalIgnoreCase)),
                    string.Join(", ", g.Take(3).Select(r => $"{r.Database} on {r.Replica}")) + (g.Count() > 3 ? $" and {g.Count() - 3} more" : ""),
                    "/dashboard/alwayson", g.Count(), null,
                    string.Join("; ", g.Take(3).Select(r => $"{r.Database} on {r.Replica}: {r.Health}{(r.State == null ? "" : ", " + r.State)}"))));

        // ── 9 ─────────────────────────────────────────────────────────────────────────
        /// <summary>
        /// ONE item for the limiter, or none. <paramref name="previous"/> is the previous sample's limiter row only when
        /// the window is usable (the caller passes null otherwise), so the CPU part is judged only as a delta.
        /// </summary>
        private static PainItem? JobHistoryLimiter(LimiterRow? previous, PainNowSnapshot current, double? window)
        {
            var lim = current.Limiter!;

            // The request part. A request with a negative elapsed or wait time is not judged. The head is the limiter
            // session that no other limiter session blocks (the limiter takes the table exclusively, so a second run
            // queues behind the first); among several, the longest.
            var judged = lim.Requests.Where(r => r.ElapsedMs >= 0 && r.LongestWaiterMs >= 0).ToList();
            var limiterSpids = new HashSet<int>(judged.Select(r => r.Spid));
            var heads = judged.Where(r => r.BlockerSpid == r.Spid || !limiterSpids.Contains(r.BlockerSpid)).ToList();
            if (heads.Count == 0) heads = judged;
            var head = heads.OrderByDescending(r => Math.Max(r.ElapsedMs, r.Waiters > 0 ? r.LongestWaiterMs : 0)).ThenBy(r => r.Spid).FirstOrDefault();
            var requestSeconds = head == null ? 0 : head.ElapsedMs / 1000.0;
            var waiterSeconds = head == null || head.Waiters <= 0 ? 0 : head.LongestWaiterMs / 1000.0;
            var seconds = Math.Max(requestSeconds, waiterSeconds);
            PainSeverity? request = seconds >= LimiterCriticalSeconds ? PainSeverity.Critical
                : seconds >= LimiterWarningSeconds ? PainSeverity.Warning
                : null;

            // The CPU part (INV-P1): a delta between two samples. No previous row, no row now, a total or run count that
            // went DOWN, or a changed cached_time (the plan left the cache and came back) is no delta.
            double? rate = null;
            long runs = 0;
            if (previous != null && window is double w && w > 0
                && lim.CpuMicroseconds is long cur && previous.CpuMicroseconds is long before
                && lim.Executions is long curRuns && previous.Executions is long beforeRuns)
            {
                var reset = cur < before || curRuns < beforeRuns || lim.CachedTime != previous.CachedTime;
                if (!reset)
                {
                    rate = (cur - before) / 1000.0 / w;
                    runs = curRuns - beforeRuns;
                }
            }
            PainSeverity? cpu = rate >= LimiterCpuCriticalMsPerSec ? PainSeverity.Critical
                : rate >= LimiterCpuWarningMsPerSec ? PainSeverity.Warning
                : null;

            if (request == null && cpu == null) return null;
            // Critical sorts first (enum 0), so the worse of the two is the smaller value.
            var severity = request == null ? cpu!.Value : cpu == null ? request.Value
                : (PainSeverity)Math.Min((int)request.Value, (int)cpu.Value);

            var value = request == null ? $"{rate!.Value.ToString("N0", CultureInfo.InvariantCulture)} ms CPU/s"
                : requestSeconds >= LimiterWarningSeconds ? $"session {head!.Spid}, {Seconds(requestSeconds)}"
                : $"{head!.Waiters} session(s) waiting {Seconds(waiterSeconds)}";

            // The detail: each part only when it has data, in this order.
            var parts = new List<string>();
            if (head != null)
            {
                var blocked = head.BlockerSpid <= 0 ? ""
                    : string.IsNullOrWhiteSpace(head.WaitType) ? $" and waits behind session {head.BlockerSpid}"
                    : $" and waits on {head.WaitType} behind session {head.BlockerSpid}";
                parts.Add($"Session {head.Spid} has run for {Seconds(requestSeconds)}{blocked}.");
                if (head.Waiters > 0) parts.Add($"{head.Waiters} session(s) wait behind it, the longest {Seconds(waiterSeconds)}.");
                var more = lim.Requests.Count - 1;
                if (more > 0) parts.Add($"{more} more limiter session(s).");
            }
            if (rate is double measured)
                parts.Add($"It used {measured.ToString("N0", CultureInfo.InvariantCulture)} ms of CPU per second over the last {Seconds(window!.Value)} ({runs} run(s)).");
            if (lim.HistoryRows is long rows)
                parts.Add($"msdb.dbo.sysjobhistory holds {rows.ToString("N0", CultureInfo.InvariantCulture)} row(s).");
            // The msdb log comes from the Log section's rows; the limiter section adds no log read of its own.
            var msdbLog = current.Has(PainNowSampler.Sections.Log)
                ? current.Logs.FirstOrDefault(l => string.Equals(l.Database, "msdb", StringComparison.OrdinalIgnoreCase))
                : null;
            parts.Add(msdbLog != null ? $"msdb log {msdbLog.PercentUsed}% used." : "msdb log space was not read.");
            // With no request in flight there is nothing to KILL, so the last sentence says only what to do.
            parts.Add(head != null ? LimiterDoNotKill : LimiterTurnOff);

            var impact = Math.Max(request != null ? seconds : 0, cpu != null ? rate!.Value / 1000 : 0);
            return new PainItem(severity, PainSignal.JobHistoryLimiter,
                head != null ? LimiterRunningTitle : LimiterCpuTitle,
                value, LimiterProcedure, head != null ? "/sessions" : null, impact, cpu != null ? window : null,
                string.Join(" ", parts));
        }

        // ── helpers ───────────────────────────────────────────────────────────────────
        private static string CategoryName(WaitCategory c) => c switch
        {
            WaitCategory.Cpu => "CPU",
            WaitCategory.Io => "I/O",
            WaitCategory.Tempdb => "tempdb",
            WaitCategory.IdleBenign => "idle",
            _ => c.ToString(),
        };

        internal static string Seconds(double seconds)
        {
            if (seconds < 1) return $"{Math.Max(0, seconds * 1000).ToString("N0", CultureInfo.InvariantCulture)} ms";
            if (seconds < 120) return $"{seconds.ToString("N0", CultureInfo.InvariantCulture)} s";
            if (seconds < 7200) return $"{(seconds / 60).ToString("N0", CultureInfo.InvariantCulture)} min";
            return $"{(seconds / 3600).ToString("N1", CultureInfo.InvariantCulture)} h";
        }

        private static string Ms(double ms) => ms.ToString("N0", CultureInfo.InvariantCulture);

        private static string Join(string separator, params string?[] parts) =>
            string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}
