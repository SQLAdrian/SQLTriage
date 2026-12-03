/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// 4.2 and 4.3 with the rulings C1-05, C1-08, C1-12, C1-13, C1-14, C2-03, C2-04, C2-16, C2-17, C2-22, M6 and SB-11; Adrian's
//
// THE ONE SHARED THING (generation rule 2a). Every [CollectorCadence(..., CostClass.Heavy, ...)] class consults THIS governor
// for each server it is about to read, through a ShouldSkip* member, and nothing else decides whether a heavy read is slowed.
// Guard, by real name: OwnImpactGovernorCensusTests (reflection over the attribute for the Heavy set, the syntax tree for the
// call). Behaviour: OwnImpactGovernorTests, OwnImpactSlowDownEngineTests, BlockingDeadlockReadGateTests (row S33).
//
// INVARIANTS:
//  - A server is OVER the ceiling for a finished, measured, non-partial hour only when SQLTriage's this-computer floor is MORE
//    than OwnImpact:CeilingPercent (5) of SQL Server's process CPU AND at least OwnImpact:MinMachinePercent (1) of the machine
//    (cores x covered seconds; 0 turns the machine bar off). With no CPU count the server is never flagged (R12).
//  - An over server is released when EITHER figure falls under 80% of its bar (R3, R11). A partial or not-measured hour
//    changes nothing (S15), except that a slowed server is released after 3 not-measured hours in a row, with one
//    Information line naming the last reason (S15b; OwnImpactGovernorTests.S15b_*).
//  - Slowing never makes a check blind (I5): only a SLOWABLE pair (IsSlowable) is ever skipped, and only once per answer taken
//    in a slowed hour, so the longest gap is two due intervals, inside the three periods of ShouldAutoResolveAsCleared.
//  - Known limit (C2-22): program_name and host_name are what a client sends, so another program using SQLTriage's name from
//    this computer's name counts as this computer. Effect: the warning and the safe slow-down only.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Judges each finished own-impact hour of each server against the ceiling (4.2, SB-11) and tells the heavy collectors which
    /// (alert, server) pairs and which servers' deadlock reads to skip on a due cycle (4.3). State per server is decided ONLY
    /// when a finished hour row is written (the collector calls <see cref="Decide"/> first and stores the state it returns,
    /// C2-04); a process that starts loads the last 49 hours of a server from the store on first use of that server.
    /// Guard: OwnImpactGovernorCensusTests.
    /// </summary>
    public sealed class OwnImpactGovernor
    {
        /// <summary>OwnImpact:CeilingPercent's default (Adrian 2026-11-23). Under 1, over 50, or not a number reads as this.</summary>
        internal const int DefaultCeilingPercent = 5;
        internal const int CeilingFloorPercent = 1;
        internal const int CeilingMaxPercent = 50;

        /// <summary>OwnImpact:MinMachinePercent's default (Adrian 2026-11-24, R10). 0 turns the machine bar off; under 0, over
        /// 100, or not a number reads as this.</summary>
        internal const int DefaultMinMachinePercent = 1;
        internal const int MinMachineMaxPercent = 100;

        /// <summary>OwnImpact:SlowAtCeiling's default, read through ConfigInt as 1 or 0 (C1-14): 0 warns only; absent, not a
        /// number or any other value reads as 1.</summary>
        internal const int DefaultSlowAtCeiling = 1;

        /// <summary>R3 / R11: a figure under this fraction of its bar releases a slowed or flagged server.</summary>
        internal const double ReleaseFraction = 0.8;

        /// <summary>FR-3 (row S15b, N ruled 3): a slowed server whose last this many decided hours were all not measured is
        /// released to normal; 1 or 2 keep it slowed (S15). A measured hour, partial or not, starts the count again.</summary>
        internal const int ReleaseAfterNotMeasuredHours = 3;

        /// <summary>C1-05: how many hours of slowed hours the governor keeps per server.</summary>
        internal const int SlowedHoursDepth = 49;

        /// <summary>C1-13: the time functions that mark a look-back window in an alert the event-window table cannot know (an
        /// operator's own). A TRIPWIRE on text, not the guarantee (AlertCadence.EventWindowAlerts is): a false hit only means
        /// "not slowed".</summary>
        internal static readonly string[] TimeFunctions =
            { "DATEADD", "DATEDIFF", "GETDATE", "GETUTCDATE", "SYSDATETIME", "SYSUTCDATETIME", "CURRENT_TIMESTAMP" };

        private enum State { Normal, Flagged, Slowed }

        private sealed class ServerState
        {
            internal State State = State.Normal;
            internal readonly SortedSet<DateTime> SlowedHours = new();
            /// <summary>FR-3: the not-measured hours decided in a row (in this process).</summary>
            internal int NotMeasuredHours;
        }

        private readonly ILogger<OwnImpactGovernor> _logger;
        private readonly HistoricalPerformanceService? _history;
        private readonly AlertDefinitionService? _definitions;
        private readonly object _gate = new();
        private readonly Dictionary<string, ServerState> _servers = new(StringComparer.OrdinalIgnoreCase);

        public OwnImpactGovernor(
            ILogger<OwnImpactGovernor> logger,
            IConfiguration? configuration = null,
            HistoricalPerformanceService? history = null,
            AlertDefinitionService? definitions = null)
        {
            _logger = logger;
            _history = history;
            _definitions = definitions;
            CeilingPercent = ConfiguredCeilingPercent(configuration);
            MinMachinePercent = ConfiguredMinMachinePercent(configuration);
            SlowAtCeiling = ConfiguredSlowAtCeiling(configuration);
        }

        /// <summary>The ceiling in percent of SQL Server's process CPU this governor judges (row S18).</summary>
        public int CeilingPercent { get; }

        /// <summary>The machine bar in percent of cores x covered seconds; 0 = off (SB-11).</summary>
        public int MinMachinePercent { get; }

        /// <summary>False when OwnImpact:SlowAtCeiling is 0: an over server is flagged (warned) and nothing is slowed (S18b).</summary>
        public bool SlowAtCeiling { get; }

        internal static int ConfiguredCeilingPercent(IConfiguration? configuration)
        {
            var c = ConfigInt.Read(configuration, "OwnImpact:CeilingPercent", DefaultCeilingPercent);
            return c < CeilingFloorPercent || c > CeilingMaxPercent ? DefaultCeilingPercent : c;
        }

        internal static int ConfiguredMinMachinePercent(IConfiguration? configuration)
        {
            var m = ConfigInt.Read(configuration, "OwnImpact:MinMachinePercent", DefaultMinMachinePercent);
            return m < 0 || m > MinMachineMaxPercent ? DefaultMinMachinePercent : m;
        }

        internal static bool ConfiguredSlowAtCeiling(IConfiguration? configuration) =>
            ConfigInt.Read(configuration, "OwnImpact:SlowAtCeiling", DefaultSlowAtCeiling) != 0;

        /// <summary>Test seam (the house pattern): the clock the store load reads. Production never sets it.</summary>
        internal Func<DateTime>? UtcNowForTests { get; set; }

        private DateTime UtcNow() => UtcNowForTests?.Invoke() ?? DateTime.UtcNow;

        // ── The decision (4.2) ──────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Judges one finished hour row of <paramref name="server"/> and returns the state to store with it
        /// (<c>normal | flagged | slowed</c>, C2-04). A measured, non-partial hour: over the ceiling (share AND machine, SB-11)
        /// flags it, and slows it when <see cref="SlowAtCeiling"/>; a flagged or slowed server is released when EITHER figure
        /// is under 80% of its bar. A partial or not-measured hour changes nothing (S15), except the
        /// <see cref="ReleaseAfterNotMeasuredHours"/>th not-measured hour in a row of a slowed server, which releases it (S15b).
        /// When the state after is slowed the hour and the next one join the slowed hours (C2-03); a partial or not-measured
        /// hour decided while slowed adds the next one. One Warning per transition to over, one Information per release.
        /// </summary>
        internal string Decide(string server, OwnImpactHourRow hour)
        {
            EnsureLoaded(server);
            State before, after;
            double? share = null, machine = null;
            var notMeasuredRelease = false;
            lock (_gate)
            {
                var s = Get(server);
                before = s.State;
                after = before;
                s.NotMeasuredHours = OwnImpactMath.IsMeasured(hour.Status) ? 0 : s.NotMeasuredHours + 1;
                if (OwnImpactMath.IsMeasured(hour.Status) && !hour.Partial)
                {
                    share = OwnImpactMath.SharePercent(hour);
                    machine = OwnImpactMath.MachinePercent(hour.ComputerCpuMs, hour.ServerCpuCount, hour.CoveredSeconds);
                    var over = IsOver(share, machine);
                    if (before == State.Normal) { if (over) after = SlowAtCeiling ? State.Slowed : State.Flagged; }
                    else if (IsReleased(share, machine)) after = State.Normal;
                    else after = SlowAtCeiling ? State.Slowed : State.Flagged;
                    if (after == State.Slowed) { Add(s, hour.HourUtc); Add(s, hour.HourUtc.AddHours(1)); }
                }
                else if (before == State.Slowed && s.NotMeasuredHours >= ReleaseAfterNotMeasuredHours)
                {
                    after = State.Normal;   // S15b: it cannot be judged, so it is not kept slowed
                    notMeasuredRelease = true;
                }
                else if (before == State.Slowed)
                    Add(s, hour.HourUtc.AddHours(1));   // the state stands for the hour now running
                s.State = after;
            }

            if (before == State.Normal && after != State.Normal) WarnOver(server, hour, share, machine, after == State.Slowed);
            else if (before != State.Normal && after == State.Normal)
            {
                if (notMeasuredRelease) InformReleasedNotMeasured(server, hour);
                else InformReleased(server, hour, share, machine);
            }
            return Text(after);
        }

        /// <summary>SB-11: share MORE than the ceiling AND machine at least the bar; no CPU count (machine null) is never over
        /// while the bar is on (R12); a bar of 0 is off.</summary>
        private bool IsOver(double? share, double? machine)
        {
            if (share is not { } sh || sh <= CeilingPercent) return false;
            if (MinMachinePercent == 0) return true;
            return machine is { } m && m >= MinMachinePercent;
        }

        /// <summary>R3 / R11: released when EITHER figure is under 80% of its bar. With the machine bar on and no CPU count the
        /// server cannot be over (R12), so it is released.</summary>
        private bool IsReleased(double? share, double? machine)
        {
            if (share is not { } sh || sh < ReleaseFraction * CeilingPercent) return true;
            if (MinMachinePercent == 0) return false;
            return machine is not { } m || m < ReleaseFraction * MinMachinePercent;
        }

        private static void Add(ServerState s, DateTime hourUtc)
        {
            var h = OwnImpactMath.HourStart(hourUtc);
            s.SlowedHours.Add(h);
            var oldest = s.SlowedHours.Max.AddHours(-SlowedHoursDepth);
            while (s.SlowedHours.Count > 0 && s.SlowedHours.Min < oldest) s.SlowedHours.Remove(s.SlowedHours.Min);
        }

        private ServerState Get(string server)
        {
            if (!_servers.TryGetValue(server, out var s)) _servers[server] = s = new ServerState();
            return s;
        }

        private static string Text(State s) => s switch
        {
            State.Slowed => OwnImpactMath.StateSlowed,
            State.Flagged => OwnImpactMath.StateFlagged,
            _ => OwnImpactMath.StateNormal,
        };

        private static State Parse(string? text) => text switch
        {
            OwnImpactMath.StateSlowed => State.Slowed,
            OwnImpactMath.StateFlagged => State.Flagged,
            _ => State.Normal,
        };

        /// <summary>The server's state now (after its last decided hour).</summary>
        public bool IsSlowed(string server)
        {
            EnsureLoaded(server);
            lock (_gate) return _servers.TryGetValue(server, out var s) && s.State == State.Slowed;
        }

        /// <summary>The server's state text now: normal, flagged or slowed.</summary>
        internal string StateOf(string server)
        {
            EnsureLoaded(server);
            lock (_gate) return Text(_servers.TryGetValue(server, out var s) ? s.State : State.Normal);
        }

        /// <summary>C2-03: true when the UTC hour of <paramref name="utc"/> is one of the server's slowed hours.</summary>
        internal bool WasSlowedAt(string server, DateTime utc)
        {
            EnsureLoaded(server);
            var h = OwnImpactMath.HourStart(utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc);
            lock (_gate) return _servers.TryGetValue(server, out var s) && s.SlowedHours.Contains(h);
        }

        /// <summary>Test seam (C2-05, C2-10): marks one UTC hour of a server as slowed, as a decision would. Production never
        /// calls it.</summary>
        internal void MarkSlowedForTests(string server, DateTime hourUtc)
        {
            EnsureLoaded(server);
            lock (_gate) Add(Get(server), hourUtc);
        }

        // ── The slow predicate (4.3) ────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 4.3 with C1-12, C1-13: a pair may be slowed only when ALL hold: the alert is not on the urgent tier; it is a
        /// standard alert (not routed to a built-in handler: no error-log scan, deadlock counter, connectivity, registry or
        /// probe mode); it does not measure reachability; it has no hold; it is not a cumulative counter; it is not in
        /// <see cref="AlertCadence.EventWindowAlerts"/>; it has no event-count escalation window; and its query text carries
        /// none of <see cref="TimeFunctions"/> (the TRIPWIRE for an operator's own windowed alert). Pure.
        /// </summary>
        internal static bool IsSlowable(AlertDefinition alert)
        {
            if (string.Equals(alert.CadenceTier, AlertCadence.Urgent, StringComparison.OrdinalIgnoreCase)) return false;
            if (AlertEvaluationService.IsRoutedToBuiltInHandler(alert)) return false;
            if (AlertEvaluationService.MeasuresReachability(alert)) return false;
            if (alert.HoldSeconds != 0) return false;
            if (alert.IsCumulativeCounter) return false;
            if (alert.Id is { } id && AlertCadence.EventWindowAlerts.ContainsKey(id)) return false;
            if (alert.EscalationThresholdEvents > 0 && alert.EscalationWindowMinutes > 0) return false;
            return !HasTimeFunction(alert.Query);
        }

        /// <summary>C1-13's tripwire on text (case-insensitive).</summary>
        internal static bool HasTimeFunction(string? query) =>
            query is not null && TimeFunctions.Any(f => query.Contains(f, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// C1-05 with C2-03: skip this slowable pair on this due cycle when its last ANSWER (the engine's
        /// _lastServerEvaluation) lies in a slowed hour AND it has not been skipped since that answer. A pair that never
        /// answered is never skipped. The caller stamps its skip clock when this returns true.
        /// </summary>
        internal bool ShouldSkipPair(AlertDefinition alert, string server, DateTime? lastAnswerUtc, DateTime? lastSkippedUtc)
        {
            if (lastAnswerUtc is not { } answer) return false;
            if (lastSkippedUtc is { } skipped && skipped >= answer) return false;
            if (!IsSlowable(alert)) return false;
            return WasSlowedAt(server, answer);
        }

        /// <summary>
        /// C2-17: skip this server's deadlock read on this due tick when its last read lies in a slowed hour AND it has not
        /// been skipped since that read. A server never read is never skipped. The caller stamps its skip clock when this
        /// returns true (row S33: read 14:05, skipped 15:05, read 16:05).
        /// </summary>
        internal bool ShouldSkipDeadlockRead(string server, DateTime? lastReadUtc, DateTime? lastSkippedUtc)
        {
            if (lastReadUtc is not { } read) return false;
            if (lastSkippedUtc is { } skipped && skipped >= read) return false;
            return WasSlowedAt(server, read);
        }

        // ── The texts (C1-08, M6, SB-11) ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>C1-08: how many of the enabled alerts are slowable (N) and how many are enabled (M), from the loaded
        /// definitions; (0, 0) when none are loaded.</summary>
        internal (int Slowable, int Enabled) SlowableCount()
        {
            try
            {
                return CountSlowable(_definitions?.GetEnabledAlerts() ?? new List<AlertDefinition>());
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Own impact: the alert definitions could not be counted");
                return (0, 0);
            }
        }

        /// <summary>N of M over <paramref name="enabled"/> (the enabled alerts): the one count the warning, the Scheduler Health
        /// card and the collection report name (RB1-1).</summary>
        internal static (int Slowable, int Enabled) CountSlowable(IReadOnlyCollection<AlertDefinition> enabled) =>
            (enabled.Count(IsSlowable), enabled.Count);

        private static string Pct(double? v, string format) =>
            v is { } x ? x.ToString(format, CultureInfo.InvariantCulture) + "%" : "an unknown share";

        private void WarnOver(string server, OwnImpactHourRow hour, double? share, double? machine, bool slowed)
        {
            var hourTo = hour.HourUtc.AddHours(1).ToString("HH", CultureInfo.InvariantCulture) + ":00";
            if (slowed)
            {
                var (n, m) = SlowableCount();
                _logger.LogWarning(
                    "SQLTriage used at least {Share} of SQL Server's CPU and {Machine} of the machine on {Server} in the hour to {HourTo} UTC (a floor: the true share can be higher), over the {Ceiling}% ceiling. Until it falls under {ShareRelease}% of SQL Server's CPU or {MachineRelease}% of the machine, {Slowable} of its {Enabled} alert checks there and its deadlock read run every second time; urgent, windowed, held and rate checks keep their rate.",
                    Pct(share, "0.0"), Pct(machine, "0.00"), LogAnon.S(server), hourTo, CeilingPercent,
                    (ReleaseFraction * CeilingPercent).ToString("0.#", CultureInfo.InvariantCulture),
                    (ReleaseFraction * MinMachinePercent).ToString("0.##", CultureInfo.InvariantCulture), n, m);
            }
            else
            {
                _logger.LogWarning(
                    "SQLTriage used at least {Share} of SQL Server's CPU and {Machine} of the machine on {Server} in the hour to {HourTo} UTC (a floor: the true share can be higher), over the {Ceiling}% ceiling. OwnImpact:SlowAtCeiling is 0, so it warns only and slows nothing.",
                    Pct(share, "0.0"), Pct(machine, "0.00"), LogAnon.S(server), hourTo, CeilingPercent);
            }
        }

        private void InformReleased(string server, OwnImpactHourRow hour, double? share, double? machine)
        {
            var hourTo = hour.HourUtc.AddHours(1).ToString("HH", CultureInfo.InvariantCulture) + ":00";
            _logger.LogInformation(
                "SQLTriage used at least {Share} of SQL Server's CPU and {Machine} of the machine on {Server} in the hour to {HourTo} UTC, under the release line; its alert checks and deadlock read there run at their full rate again within one period.",
                Pct(share, "0.0"), Pct(machine, "0.00"), LogAnon.S(server), hourTo);
        }

        /// <summary>FR-3 (row S15b): the one Information line of a release after not-measured hours, naming the last reason.</summary>
        private void InformReleasedNotMeasured(string server, OwnImpactHourRow hour)
        {
            var reason = hour.Status.StartsWith(OwnImpactMath.NotMeasuredPrefix, StringComparison.Ordinal)
                ? hour.Status.Substring(OwnImpactMath.NotMeasuredPrefix.Length)
                : hour.Status;
            _logger.LogInformation(
                "SQLTriage's own impact on {Server} was not measured for {Hours} hours: {Reason}; its alert checks and deadlock read there run at their full rate again within one period.",
                LogAnon.S(server), ReleaseAfterNotMeasuredHours, reason);
        }

        // ── The restart (C2-04, row S16) ──────────────────────────────────────────────────────────────────────────────────

        private readonly HashSet<string> _loaded = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>RB1-4: per server, the last closed hour whose stored row this governor has read (the load or a re-read).</summary>
        private readonly Dictionary<string, DateTime> _settledHour = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>RB1-4: a closed hour is re-read this long after its close, so the measuring host has written it.</summary>
        internal static readonly TimeSpan ReReadAfterClose = TimeSpan.FromMinutes(2);

        private volatile bool _measuresHere;

        /// <summary>
        /// RB1-4, rows S17c and S17e: true while THIS process's OwnImpactCollectorService has its gate open (it measures and
        /// calls <see cref="Decide"/> itself); false while it stands down (deferred to the service, or the community switch
        /// off), and in a process whose collector never ran. Set only by the collector.
        /// </summary>
        internal bool MeasuresHere
        {
            get => _measuresHere;
            set => _measuresHere = value;
        }

        /// <summary>The newest closed hour whose row a peer has had <see cref="ReReadAfterClose"/> to write.</summary>
        private static DateTime SettledHour(DateTime nowUtc) => OwnImpactMath.HourStart(nowUtc - ReReadAfterClose).AddHours(-1);

        /// <summary>
        /// C2-04 / S16: on first use of a server in this process, load its state_after and slowed hours of the last 49 hours
        /// from the store (TryGetOwnImpactHours). A read that fails starts Normal and logs one Warning. No store (a test, or a
        /// host without one): nothing is loaded.
        /// <para>RB1-4 (rows S17c, S17d, S17e): in a process that does not measure (<see cref="MeasuresHere"/> false), the first
        /// use of a server after each hour's close plus <see cref="ReReadAfterClose"/> re-reads the same 49 hours, so the state
        /// follows the state_after the measuring host stored (S17c). A re-read that fails keeps the last state, logs once at
        /// Debug and is tried again the next hour; it never changes the state (S17d). A process that measures never re-reads:
        /// its own decision is the state (S17e). Every consult (Decide, IsSlowed, StateOf, WasSlowedAt and the two ShouldSkip
        /// members) comes through here. Tests: OwnImpactGovernorTests.S17c_*, S17d_*, S17e_*.</para>
        /// </summary>
        private void EnsureLoaded(string server)
        {
            if (_history is null) return;
            var now = UtcNow();
            var settled = SettledHour(now);
            bool first;
            lock (_gate)
            {
                first = !_loaded.Contains(server);
                if (!first && (_measuresHere || (_settledHour.TryGetValue(server, out var had) && had >= settled))) return;
            }
            var read = _history.TryGetOwnImpactHours(server, now.AddHours(-SlowedHoursDepth), now);
            lock (_gate)
            {
                if (first) { if (!_loaded.Add(server)) return; }
                else if (_settledHour.TryGetValue(server, out var had) && had >= settled) return;   // another consult re-read it
                _settledHour[server] = settled;
                if (read.CouldNotRead)
                {
                    if (first)
                        _logger.LogWarning("Own impact: the stored hours of {Server} could not be read, so its slow-down starts at normal", LogAnon.S(server));
                    else
                        _logger.LogDebug("Own impact: the stored hours of {Server} could not be re-read; its slow-down state stands and is re-read next hour", LogAnon.S(server));
                    return;   // S17d: the state stands
                }
                var s = Get(server);
                OwnImpactHourRow? newest = null;
                foreach (var row in read.Value.OrderBy(r => r.HourUtc))
                {
                    if (row.StateAfter == OwnImpactMath.StateSlowed) { Add(s, row.HourUtc); Add(s, row.HourUtc.AddHours(1)); }
                    newest = row;
                }
                if (newest is not null) s.State = Parse(newest.StateAfter);
            }
        }
    }
}
