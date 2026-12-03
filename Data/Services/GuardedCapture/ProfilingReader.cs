/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>
/// THE PROFILING SEAM (lane change-plan-4 stage B1b, brief I8/M4) between the read-only verification loop and data
/// profiling. Code in <c>SQLTriage.Data.Services.ChangeVerification</c> may call only this factory and
/// <see cref="IDataProfiler"/> here; <c>SQLTriage.Tests.Gated.ChangeVerificationReadOnlyCensusTests</c> reads the IL and goes
/// RED for any other callee in this namespace. Change-plan scope: Compile-Removed in community (SQLTExcludeReportChangePlan).
/// </summary>
public interface IDataProfilerFactory
{
    /// <summary>A profiler for ONE check on <paramref name="server"/>. Opening sends nothing; the opt-in is checked at
    /// <see cref="IDataProfiler.MeasureAsync"/>.</summary>
    IDataProfiler Open(ServerConnection connection, string server);
}

/// <summary>Data profiling of one change check. Runs AFTER the window, as a metric (critic H1). Never throws for a
/// server-side refusal or failure: each becomes a named state in the capture's metrics.</summary>
public interface IDataProfiler
{
    Task MeasureAsync(StoredPlan plan, CaptureKind kind, CaptureMetrics? baseline, CaptureMetrics into, CancellationToken ct);
}

/// <summary>Builds one <see cref="ProfilingReader"/> per change check (registered in DI under the change-plan switch).</summary>
public sealed class ProfilingReaderFactory : IDataProfilerFactory
{
    private readonly ILogger<ProfilingReader> _logger;

    public ProfilingReaderFactory(ILogger<ProfilingReader> logger) => _logger = logger;

    public IDataProfiler Open(ServerConnection connection, string server) =>
        new ProfilingReader(connection, server, () => new SqlProfilingServer(connection, server), _logger);
}

/// <summary>
/// OPT-IN DATA PROFILING of one change check (lane change-plan-4 stage B1b; brief I1, I2, I3, I5, R6, H9, M1, M6, M12, L7).
/// In order: (1) the connection's <see cref="ServerConnection.ProfileData"/> opt-in, in ONE place, first: without it nothing
/// is sent (mutation m2); (2) a plan that names a database (M12); a check also needs columns the baseline froze; (3) the
/// load guard (<see cref="CaptureLoadGuard"/>, the thresholds in ONE place): two readings
/// <see cref="GuardedCaptureBudget.ProfilingGuardStartGapSeconds"/> apart decide START or REFUSE (an unreadable reading
/// refuses), then a re-read before each column (at most every <see cref="GuardedCaptureBudget.ProfilingGuardMinGapSeconds"/>)
/// may STOP it; (4) the columns: a Before capture lists them in each plan database (R6: large text columns, at most
/// <see cref="ProfilingSql.MaxColumns"/>, largest tables first) and FREEZES them with their method (M6); a check re-measures
/// exactly those. (5) Per column the METHOD LADDER: SCAN (exact) when the table is at or under
/// <see cref="ProfilingSql.ScanCeilingPages"/>; otherwise STATISTICS when an unfiltered statistics object leads on the column
/// and its histogram has rows; otherwise SAMPLE. Every reading carries its method; only scan-against-scan is judged (H9).
/// <para>CAPS (I3): every call has a deadline; ONE cumulative <see cref="GuardedCaptureBudget.ProfilingTotalSeconds"/>
/// budget over everything (mutation m13); <see cref="GuardedCaptureBudget.ProfilingStatementSeconds"/> per statement; own
/// CPU (this session's cpu_time delta) at most <see cref="GuardedCaptureBudget.ProfilingOwnCpuMs"/>. A cap reached gives the
/// columns not yet read its named state; the columns read keep their readings. No retry in the same capture.</para>
/// <para>I5: only lengths, counts and NULL counts come back (<see cref="ProfilingSql"/>); no value leaves the server.</para>
/// <para>Each guard decision writes one line: <c>Guarded capture: profiling &lt;started|refused|stopped&gt; on &lt;server&gt;:
/// cpu=&lt;n&gt;% runnable=&lt;n&gt; active=&lt;n&gt; (&lt;reason&gt;)</c>.</para>
/// <para>Tests: <c>SQLTriage.Tests.Gated.GuardedProfilingTests</c> (mutations m2, m12, m13) and
/// <c>SQLTriage.Tests.Gated.ProfilingSqlShapeTests</c> (mutation m5).</para>
/// </summary>
public sealed class ProfilingReader : IDataProfiler
{
    internal static readonly MetricFamily[] Families = { MetricFamily.ProfiledMaxLength, MetricFamily.ProfiledNullPercent };

    /// <summary>Test seam (B2's refuse and trip proofs): lowered thresholds, never an edit of <see cref="GuardThresholds.Default"/>.</summary>
    internal GuardThresholds? ThresholdsForTests { get; set; }

    private readonly ServerConnection _conn;
    private readonly string _server;
    private readonly Func<IProfilingServer> _open;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    internal ProfilingReader(ServerConnection conn, string server, Func<IProfilingServer> open, ILogger logger, TimeProvider? clock = null)
    {
        _conn = conn;
        _server = server;
        _open = open;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task MeasureAsync(StoredPlan plan, CaptureKind kind, CaptureMetrics? baseline, CaptureMetrics into, CancellationToken ct)
    {
        // (1) I1: the opt-in, in ONE place, first. Nothing is sent to the server without it (mutation m2).
        if (!_conn.ProfileData)
        {
            AddStates(into, GuardedCaptureText.NotOptedInProfiling);
            _logger.LogDebug("Guarded capture: profiling not opted in on {Server}", LogAnon.S(_server));
            return;
        }

        // (2) M12: a plan that names no database profiles nothing (never "the whole server").
        var names = plan.Steps.Select(s => s.Database).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) { Refused(into, GuardedCaptureText.NoDatabase, null, "this plan changes no database"); return; }
        var frozen = kind == CaptureKind.Before ? null : baseline?.FrozenColumns ?? new List<FrozenColumn>();
        if (frozen is { Count: 0 }) { AddStates(into, GuardedCaptureText.BaselineFoundNoColumns); return; }

        var budget = new TimeBudget(_clock, TimeSpan.FromSeconds(GuardedCaptureBudget.ProfilingTotalSeconds));
        await using var sql = _open();
        var pass = new Pass(this, sql, budget, ct);
        try
        {
            await pass.RunAsync(kind, names, frozen, into).ConfigureAwait(false);
        }
        catch (TimeBudgetExceededException)
        {
            // Before any column was read (the guard or the list ran out of time): one capture-wide state.
            if (!pass.AnyColumn) AddStates(into, GuardedCaptureText.ProfilingOutOfTime);
        }
    }

    internal static void AddStates(CaptureMetrics into, string state, string? db = null, string? obj = null)
    {
        foreach (var f in Families) into.Readings.Add(MetricReading.Missing(f, state, db, obj));
    }

    private void Refused(CaptureMetrics into, string state, GuardDecision? d, string reason)
    {
        AddStates(into, state);
        _logger.LogInformation("Guarded capture: profiling refused on {Server}: {Readings} ({Reason})", LogAnon.S(_server),
            d?.Reading?.LogText ?? "cpu=-% runnable=- active=-", reason);
    }

    /// <summary>One pass over the server: the guard, the columns, the ladder, the caps.</summary>
    private sealed class Pass
    {
        private readonly ProfilingReader _r;
        private readonly IProfilingServer _sql;
        private readonly TimeBudget _budget;
        private readonly CancellationToken _ct;
        private readonly CaptureLoadGuard _guard;
        private DateTimeOffset _lastGuardRead;
        private long _cpuSpent;
        private long? _cpuLast;

        public bool AnyColumn { get; private set; }

        public Pass(ProfilingReader r, IProfilingServer sql, TimeBudget budget, CancellationToken ct)
        {
            _r = r;
            _sql = sql;
            _budget = budget;
            _ct = ct;
            _guard = new CaptureLoadGuard(r.ThresholdsForTests);
        }

        private static readonly TimeSpan Statement = TimeSpan.FromSeconds(GuardedCaptureBudget.ProfilingStatementSeconds);
        private static readonly ProfileResult TimedOut = ProfileResult.Failed(ChangeVerificationText.TimedOut);
        private static readonly ProfileList TimedOutList = new(Array.Empty<ProfileColumn>(), ChangeVerificationText.TimedOut);

        /// <summary>One statement under the pass's budget. A statement that passed its own 15 s limit (budget left) gives
        /// <paramref name="onTimeout"/>; the budget running out throws <see cref="TimeBudgetExceededException"/>.</summary>
        private async Task<T> Call<T>(Func<CancellationToken, Task<T>> body, T onTimeout)
        {
            try { return await _budget.RunAsync(body, Statement, _ct).ConfigureAwait(false); }
            catch (TimeoutException) { return onTimeout; }
        }

        public async Task RunAsync(CaptureKind kind, List<string> names, List<FrozenColumn>? frozen, CaptureMetrics into)
        {
            // (3) I2: the guard before anything is read; CPU is a delta, so two readings a stated gap apart.
            var first = _guard.First(await ReadLoadAsync().ConfigureAwait(false));
            if (first.Verdict == GuardVerdict.Refuse) { _r.Refused(into, GuardedCaptureText.GuardUnreadable, first, first.Reason); return; }
            await _budget.RunAsync(t => _sql.DelayAsync(TimeSpan.FromSeconds(GuardedCaptureBudget.ProfilingGuardStartGapSeconds), t),
                TimeSpan.FromSeconds(GuardedCaptureBudget.ProfilingGuardStartGapSeconds + 1), _ct).ConfigureAwait(false);
            var start = _guard.StartDecision(await ReadLoadAsync().ConfigureAwait(false));
            if (start.Verdict != GuardVerdict.Start)
            {
                _r.Refused(into, start.Over is { } over ? GuardedCaptureText.GuardRefused(over) : GuardedCaptureText.GuardUnreadable, start, start.Reason);
                return;
            }
            // The own-CPU cap needs its own baseline; unreadable = the cap cannot be enforced, so do not start (M12's rule).
            _cpuLast = await Call(t => _sql.OwnCpuMsAsync(t), null).ConfigureAwait(false);
            if (_cpuLast is null) { _r.Refused(into, GuardedCaptureText.GuardUnreadable, start, "own CPU could not be read"); return; }
            _r._logger.LogInformation("Guarded capture: profiling started on {Server}: {Readings} ({Reason})", LogAnon.S(_r._server), start.Reading?.LogText, start.Reason);

            // (4) the columns.
            var work = kind == CaptureKind.Before
                ? await ChooseAsync(names, into).ConfigureAwait(false)
                : await RelistAsync(frozen!, into).ConfigureAwait(false);
            if (kind == CaptureKind.Before && work.Count == 0 && !into.Readings.Any(x => Families.Contains(x.Family)))
                AddStates(into, GuardedCaptureText.NoColumnsToProfile);

            // (5) per column, guard re-read between them, caps after each.
            string? stopped = null;
            int read = 0;
            foreach (var (column, frozenAs) in work)
            {
                if (stopped is not null) { AddStates(into, stopped, frozenAs.Database, frozenAs.Object); Freeze(kind, into, frozenAs, null); continue; }
                try
                {
                    if (read > 0 && _r._clock.GetUtcNow() - _lastGuardRead >= TimeSpan.FromSeconds(GuardedCaptureBudget.ProfilingGuardMinGapSeconds))
                    {
                        var d = _guard.Running(await ReadLoadAsync().ConfigureAwait(false));
                        if (d.Verdict == GuardVerdict.Stop)
                        {
                            stopped = d.Over is { } over ? GuardedCaptureText.ProfilingStopped(over) : GuardedCaptureText.ProfilingUnreadableStopped;
                            _r._logger.LogWarning("Guarded capture: profiling stopped on {Server}: {Readings} ({Reason})", LogAnon.S(_r._server),
                                d.Reading?.LogText ?? "cpu=-% runnable=- active=-", d.Reason);
                            AddStates(into, stopped, frozenAs.Database, frozenAs.Object);
                            Freeze(kind, into, frozenAs, null);
                            continue;
                        }
                    }
                    var method = column is null ? null : await MeasureAsync(column, frozenAs, into).ConfigureAwait(false);
                    if (column is null) AddStates(into, GuardedCaptureText.ColumnNotFound, frozenAs.Database, frozenAs.Object);
                    Freeze(kind, into, frozenAs, method);
                    read++;
                    AnyColumn = true;
                    // I3: own CPU after each column (a new session after a broken connection starts from 0).
                    var cpu = await Call(t => _sql.OwnCpuMsAsync(t), null).ConfigureAwait(false);
                    if (cpu is not { } now)
                    {
                        // The cap cannot be enforced blind: stop, like an unreadable guard.
                        stopped = GuardedCaptureText.ProfilingUnreadableStopped;
                        _r._logger.LogWarning("Guarded capture: profiling stopped on {Server}: cpu=-% runnable=- active=- (own CPU could not be read)", LogAnon.S(_r._server));
                        continue;
                    }
                    _cpuSpent += _cpuLast is { } last && now >= last ? now - last : now;
                    _cpuLast = now;
                    if (_cpuSpent >= GuardedCaptureBudget.ProfilingOwnCpuMs)
                    {
                        stopped = GuardedCaptureText.ProfilingOutOfCpu;
                        _r._logger.LogWarning("Guarded capture: profiling stopped on {Server}: cpu=-% runnable=- active=- (own CPU {Cpu} ms at or over {Limit} ms)",
                            LogAnon.S(_r._server), _cpuSpent, GuardedCaptureBudget.ProfilingOwnCpuMs);
                    }
                }
                catch (TimeBudgetExceededException)
                {
                    stopped = GuardedCaptureText.ProfilingOutOfTime;
                    _r._logger.LogWarning("Guarded capture: profiling stopped on {Server}: cpu=-% runnable=- active=- (the {Seconds} s budget ran out)",
                        LogAnon.S(_r._server), GuardedCaptureBudget.ProfilingTotalSeconds);
                    if (!into.Readings.Any(x => Families.Contains(x.Family) && Eq(x.Database, frozenAs.Database) && Eq(x.Object, frozenAs.Object)))
                    {
                        AddStates(into, stopped, frozenAs.Database, frozenAs.Object);
                        Freeze(kind, into, frozenAs, null);
                    }
                    AnyColumn = true;
                }
            }
            _r._logger.LogInformation("Guarded capture: profiling read on {Server}: columns={Columns} of {Total} own_cpu_ms={Cpu} seconds={Seconds}",
                LogAnon.S(_r._server), read, work.Count, _cpuSpent, (int)_budget.Spent.TotalSeconds);
        }

        private async Task<LoadSample?> ReadLoadAsync()
        {
            var s = await Call(t => _sql.ReadLoadAsync(t), null).ConfigureAwait(false);
            _lastGuardRead = _r._clock.GetUtcNow();
            return s;
        }

        private static void Freeze(CaptureKind kind, CaptureMetrics into, FrozenColumn f, string? method)
        {
            if (kind == CaptureKind.Before) into.FrozenColumns.Add(f with { Method = method });
        }

        /// <summary>Before: list every plan database, then take the largest tables' columns first, at most MaxColumns.</summary>
        private async Task<List<(ProfileColumn? Column, FrozenColumn Frozen)>> ChooseAsync(List<string> names, CaptureMetrics into)
        {
            var all = new List<ProfileColumn>();
            foreach (var db in names)
            {
                var list = await Call(t => _sql.ListColumnsAsync(db, t), TimedOutList).ConfigureAwait(false);
                if (list.State is { } s) { AddStates(into, s, db); continue; }
                all.AddRange(list.Columns);
            }
            return all.OrderByDescending(c => c.UsedPages).ThenBy(c => c.Database, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Object, StringComparer.Ordinal).Take(ProfilingSql.MaxColumns)
                .Select(c => ((ProfileColumn?)c, new FrozenColumn(c.Database, c.Schema, c.Table, c.Column, null, c.Binary))).ToList();
        }

        /// <summary>A check: the frozen columns, matched by name against each database's list now (pages and statistics
        /// change); a frozen column no longer listed is the named state "not in the database now".</summary>
        private async Task<List<(ProfileColumn? Column, FrozenColumn Frozen)>> RelistAsync(List<FrozenColumn> frozen, CaptureMetrics into)
        {
            var now = new Dictionary<string, ProfileColumn>(StringComparer.OrdinalIgnoreCase);
            var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var db in frozen.Select(f => f.Database).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var list = await Call(t => _sql.ListColumnsAsync(db, t), TimedOutList).ConfigureAwait(false);
                if (list.State is { } s) { failed[db] = s; continue; }
                foreach (var c in list.Columns) now[c.Database + "|" + c.Object] = c;
            }
            var work = new List<(ProfileColumn?, FrozenColumn)>();
            foreach (var f in frozen)
            {
                if (failed.TryGetValue(f.Database, out var s)) { AddStates(into, s, f.Database, f.Object); continue; }
                work.Add((now.TryGetValue(f.Database + "|" + f.Object, out var c) ? c : null, f));
            }
            return work;
        }

        /// <summary>The ladder for one column; adds its two readings (or their state) and returns the method used.</summary>
        private async Task<string?> MeasureAsync(ProfileColumn c, FrozenColumn f, CaptureMetrics into)
        {
            ProfileResult result;
            string method;
            if (c.UsedPages <= ProfilingSql.ScanCeilingPages)
            {
                method = ProfileMethod.Scan;
                result = await Call(t => _sql.MeasureAsync(c, method, t), TimedOut).ConfigureAwait(false);
            }
            else
            {
                // Over the ceiling: statistics when a usable histogram leads on the column; otherwise (none, empty, or its
                // read failed) a sample.
                method = ProfileMethod.Statistics;
                result = c.StatsId is null ? TimedOut
                    : await Call(t => _sql.MeasureAsync(c, ProfileMethod.Statistics, t), TimedOut).ConfigureAwait(false);
                if (c.StatsId is null || result.State is not null || !(result.Rows > 0))
                {
                    method = ProfileMethod.Sample;
                    result = await Call(t => _sql.MeasureAsync(c, ProfileMethod.Sample, t), TimedOut).ConfigureAwait(false);
                }
            }
            if (result.State is { } state) { AddStates(into, state, f.Database, f.Object); return null; }
            if (!(result.Rows > 0))
            {
                AddStates(into, method == ProfileMethod.Scan ? GuardedCaptureText.TableHasNoRows : GuardedCaptureText.SampleNoRows, f.Database, f.Object);
                return method;
            }
            var rows = result.Rows!.Value;
            var nulls = Math.Clamp(result.NullRows ?? 0, 0, rows);
            // A column whose every value is NULL has no longest value: 0, the length of nothing.
            into.Readings.Add(MetricReading.Profiled(MetricFamily.ProfiledMaxLength, result.MaxLength ?? 0, f.Database, f.Object, method, c.Binary));
            into.Readings.Add(MetricReading.Profiled(MetricFamily.ProfiledNullPercent, 100.0 * nulls / rows, f.Database, f.Object, method, c.Binary));
            return method;
        }

        private static bool Eq(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
