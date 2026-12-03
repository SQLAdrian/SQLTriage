/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>Builds one <see cref="XeCaptureSession"/> per change check (registered in DI under the change-plan switch).</summary>
public sealed class XeWindowedCaptureFactory : IWindowedCaptureFactory
{
    private readonly INoPantsGate _gate;
    private readonly DdlJournal? _journal;
    private readonly CaptureOverheadRegistry? _registry;
    private readonly ILogger<XeCaptureSession> _logger;

    public XeWindowedCaptureFactory(INoPantsGate gate, ILogger<XeCaptureSession> logger, DdlJournal? journal = null, CaptureOverheadRegistry? registry = null)
    {
        _gate = gate;
        _logger = logger;
        _journal = journal;
        _registry = registry;
    }

    public IWindowedCapture Open(ServerConnection connection, string server) =>
        new XeCaptureSession(connection, server, new SqlXeCaptureServer(connection, server), _gate, _logger, _journal, _registry);
}

/// <summary>
/// THE GUARDED EXTENDED EVENTS CAPTURE of one change check (lane change-plan-4; brief I1-I5, I7, R5, R7, H1-H3, H8, H10,
/// M2, M3, M10, M12). In order, at <see cref="StartAsync"/>: (1) the connection's <see cref="ServerConnection.XeCapture"/>
/// opt-in, (2) a plan that names a database, (3) No-Pants mode open NOW (H8 option A: a session is a write to a client
/// server; with No-Pants off it records the state and never asks), (4) the database ids, (5) ALTER ANY EVENT SESSION,
/// (6) the followed queries (Before: frozen from the plan cache; a check: the baseline's), (7) the orphan sweep, (8) the
/// guard's first load reading. At the first interval the guard decides START or REFUSE; while running it may STOP. At
/// <see cref="StopAndMeasureAsync"/> the order is FIXED (H3): read the ring buffer and its loss counters WHILE STARTED,
/// then STOP, then DROP in a finally. <see cref="DisposeAsync"/> drops anything still there.
/// <para>Every CREATE/START/STOP/DROP goes through <see cref="DdlJournal"/> on the
/// <see cref="AuditLogService.DdlSurfaces.XEventLifecycle"/> surface, and the running session sits in
/// <see cref="CaptureOverheadRegistry"/> (the overhead banner) from START to DROP (I7), the way <see cref="XEventService"/>
/// does it. Each guard decision writes one line: <c>Guarded capture: xe &lt;started|refused|stopped&gt; on &lt;server&gt;:
/// cpu=&lt;n&gt;% runnable=&lt;n&gt; active=&lt;n&gt; (&lt;reason&gt;)</c>.</para>
/// <para>Stage B1b (d): the start phase (4)-(8) and the CREATE/START at the first interval share ONE cumulative budget,
/// <see cref="GuardedCaptureBudget.XeStartPhaseSeconds"/>; out of time = the named state and nothing created after it. Every
/// round trip is also bounded with its connection open (<see cref="SqlXeCaptureServer"/>).</para>
/// <para>LANE bundle-xe-ring-buffer-panels (M4, rulings M4-a/b/c): with followed queries the capture is a PAIR of sessions. At
/// the START decision the histogram session (<see cref="XeSessionSql.BuildCreateHistogram"/>, exact runs, name + "_h") is
/// created and started; at the next guard interval its counts calibrate k (<see cref="XeSampling.SampleEvery"/>) and the
/// sampled ring session is created with that k. Both are read while started, then each is stopped and dropped (each drop in
/// its own finally); a guard stop or a failure drops both. Without followed queries there is one ring session, as before.
/// Tests: <c>SQLTriage.Tests.Gated.GuardedXeSampledCaptureTests</c>.</para>
/// <para>Tests: <c>SQLTriage.Tests.Gated.GuardedXeCaptureTests</c> (mutations m1, m3, m6, m10; the start budget in
/// <c>The_start_phase_stops_at_its_time_budget_and_creates_nothing</c>).</para>
/// </summary>
public sealed class XeCaptureSession : IWindowedCapture
{
    private const string Surface = AuditLogService.DdlSurfaces.XEventLifecycle;
    private const string RegistryKind = "change-check";

    /// <summary>Test seam (B2's refuse and trip proofs): lowered thresholds, never an edit of <see cref="GuardThresholds.Default"/>.</summary>
    internal static GuardThresholds? ThresholdsForTests { get; set; }

    /// <summary>At most this many expired sessions are dropped per capture (each drop has its own 15 s timeout), so a
    /// server littered with orphans cannot stretch one change check toward the 10-minute stale limit; the rest go next time.</summary>
    internal const int MaxOrphanDropsPerSweep = 5;

    private static readonly MetricFamily[] Families =
        { MetricFamily.XeQueryAvgDurationMs, MetricFamily.XeQueryAvgCpuMs, MetricFamily.XeSpillsPerMin, MetricFamily.XeRecompilesPerMin };

    private enum Phase { NotStarted, AwaitingStart, Calibrating, Running, Done }

    private readonly ServerConnection _conn;
    private readonly string _server;
    private readonly IXeCaptureServer _sql;
    private readonly INoPantsGate _gate;
    private readonly ILogger _logger;
    private readonly DdlJournal? _journal;
    private readonly CaptureOverheadRegistry? _registry;
    private readonly CaptureLoadGuard _guard;
    private readonly TimeProvider _clock;
    private TimeBudget _start;

    private Phase _phase = Phase.NotStarted;
    private string? _state;              // the capture-wide named state (all four families), or null
    private string? _queryState;         // a named state for the two per-query families only
    private CaptureKind _kind;
    private List<WatchedDatabase> _dbs = new();
    private readonly List<string> _missingDbs = new();
    private List<FollowedQuery> _followed = new();
    private List<FrozenQuery> _frozen = new();
    private string? _name;
    private bool _created;
    private long _startTicks;
    // M4-a/b: the histogram session of the pair, the ticks it started at, and the k the ring was created with.
    private string? _histName;
    private bool _histCreated;
    private long _histStartTicks;
    private DateTime _histServerUtc;
    private int _sampleEvery = 1;

    internal XeCaptureSession(ServerConnection conn, string server, IXeCaptureServer sql, INoPantsGate gate, ILogger logger,
        DdlJournal? journal = null, CaptureOverheadRegistry? registry = null, TimeProvider? clock = null)
    {
        _conn = conn;
        _server = server;
        _sql = sql;
        _gate = gate;
        _logger = logger;
        _journal = journal;
        _registry = registry;
        _guard = new CaptureLoadGuard(ThresholdsForTests);
        _clock = clock ?? TimeProvider.System;
        _start = new TimeBudget(_clock, TimeSpan.FromSeconds(GuardedCaptureBudget.XeStartPhaseSeconds));
    }

    /// <summary>Test seam (stage B1b (d)): a different start-phase budget for one capture (instance-level, so parallel test
    /// classes cannot see it). Production: <see cref="GuardedCaptureBudget.XeStartPhaseSeconds"/>.</summary>
    internal TimeSpan StartBudgetForTests { set => _start = new TimeBudget(_clock, value); }

    /// <summary>Stage B1b (d): one call of the start phase, charged to its cumulative budget. No per-call limit of its own
    /// (each round trip has its deadline in <see cref="SqlXeCaptureServer"/>), so a cancel here is always the budget's.</summary>
    private Task<T> Starting<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) => _start.RunAsync(call, TimeSpan.MaxValue, ct);
    private Task Starting(Func<CancellationToken, Task> call, CancellationToken ct) => _start.RunAsync(call, TimeSpan.MaxValue, ct);

    /// <summary>The sampled session's name once created, else the histogram session's (tests and the log).</summary>
    internal string? SessionName => _name ?? _histName;
    /// <summary>The histogram session's name once created (tests).</summary>
    internal string? HistogramSessionName => _histName;
    /// <summary>The k the ring session was created with (1 = no sampling).</summary>
    internal int SampleEvery => _sampleEvery;

    public async Task StartAsync(StoredPlan plan, CaptureKind kind, CaptureMetrics? baseline, CancellationToken ct)
    {
        _kind = kind;
        _phase = Phase.Done;
        // (1) I1: the opt-in, in ONE place, first. Nothing is sent to the server without it (mutation m1).
        if (!_conn.XeCapture) { _state = GuardedCaptureText.NotOptedInXe; _logger.LogDebug("Guarded capture: xe not opted in on {Server}", LogAnon.S(_server)); return; }

        // (2) M12: a plan that names no database never builds a predicate from an empty list.
        var names = plan.Steps.Select(s => s.Database).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) { Refuse(GuardedCaptureText.NoDatabase, null, "this plan changes no database"); return; }

        // (3) H8 option A: No-Pants mode open at capture time, read from the persisted setting (never asked).
        if (!_gate.IsOpen) { Refuse(GuardedCaptureText.NoPantsOff, null, "No-Pants mode is off"); return; }

        // (4)-(8) talk to the server: every call is charged to the start phase's ONE cumulative budget (stage B1b (d)).
        try { await StartOnServerAsync(names, kind, baseline, ct).ConfigureAwait(false); }
        catch (TimeBudgetExceededException) { Refuse(GuardedCaptureText.XeOutOfTime, null, "the start phase ran out of its time budget"); }
    }

    private async Task StartOnServerAsync(List<string> names, CaptureKind kind, CaptureMetrics? baseline, CancellationToken ct)
    {
        // (4) the database ids.
        var ids = await Starting(t => _sql.ReadDatabaseIdsAsync(t), ct).ConfigureAwait(false);
        if (ids.State is { } idState) { Refuse(idState, null, "the database list could not be read"); return; }
        foreach (var n in names)
            if (ids.Ids.TryGetValue(n, out var id)) _dbs.Add(new WatchedDatabase(n, id)); else _missingDbs.Add(n);
        if (_dbs.Count == 0) { Refuse(ChangeVerificationText.DatabaseNotFound, null, "no database of the plan is on the server"); return; }

        // (5) the permission: missing = a named state.
        var can = await Starting(t => _sql.CanManageSessionsAsync(t), ct).ConfigureAwait(false);
        if (can != true)
        {
            Refuse(can is null ? ChangeVerificationText.ReadFailed : GuardedCaptureText.NoXePermission, null,
                can is null ? "the permission check failed" : "the login cannot create an Extended Events session");
            return;
        }

        // (6) H10/M6: the followed queries. Before = the top 10 by elapsed time in the plan's databases, frozen; a check
        // follows exactly the baseline's.
        if (kind == CaptureKind.Before)
        {
            var (rows, state) = await Starting(t => _sql.ReadTopQueriesAsync(_dbs, t), ct).ConfigureAwait(false);
            if (state is not null) _queryState = state;
            _followed = rows.Where(r => XeSessionSql.SignedHash(r.QueryHash) is { } h && h != 0)
                .GroupBy(r => (r.Database.Id, r.QueryHash), r => r).Select(g => g.OrderByDescending(r => r.TotalElapsedMs).First())
                .OrderByDescending(r => r.TotalElapsedMs).ThenBy(r => r.QueryHash, StringComparer.Ordinal)
                .Take(SqlXeCaptureServer.FollowTop).Select(r => new FollowedQuery(r.Database, r.QueryHash)).ToList();
            _frozen = _followed.Select(f => new FrozenQuery(f.Database.Name, f.Database.Id, f.QueryHash)).ToList();
        }
        else
        {
            var frozen = baseline?.FrozenXeQueries ?? new List<FrozenQuery>();
            _followed = frozen.Select(q => (q, db: _dbs.FirstOrDefault(d => string.Equals(d.Name, q.Database, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.db is not null).Select(x => new FollowedQuery(x.db!, x.q.QueryHash)).ToList();
        }
        if (_followed.Count == 0) _queryState ??= GuardedCaptureText.XeNoFrozenQueries;

        // (7) M10: drop our own sessions whose expiry passed on the SERVER's clock.
        await SweepOrphansAsync(ct).ConfigureAwait(false);

        // (8) I2: the guard's first reading (CPU needs a second, one interval later).
        var first = _guard.First(await Starting(t => _sql.ReadLoadAsync(t), ct).ConfigureAwait(false));
        if (first.Verdict == GuardVerdict.Refuse) { Refuse(GuardedCaptureText.GuardUnreadable, first, first.Reason); return; }
        _phase = Phase.AwaitingStart;
    }

    public async Task IntervalAsync(CancellationToken ct)
    {
        if (_phase == Phase.AwaitingStart)
        {
            LoadSample? sample;
            try { sample = await Starting(t => _sql.ReadLoadAsync(t), ct).ConfigureAwait(false); }
            catch (TimeBudgetExceededException) { Refuse(GuardedCaptureText.XeOutOfTime, null, "the start phase ran out of its time budget"); return; }
            var d = _guard.StartDecision(sample);   // mutation m6 skips this read
            if (d.Verdict != GuardVerdict.Start)
            {
                Refuse(d.Over is { } over ? GuardedCaptureText.GuardRefused(over) : GuardedCaptureText.GuardUnreadable, d, d.Reason);
                _phase = Phase.Done;
                return;
            }
            if (_followed.Count > 0) await CreateAndStartHistogramAsync(sample!, ct).ConfigureAwait(false);
            else await CreateAndStartAsync(sample!.MsTicks, sample.ServerUtc, ct).ConfigureAwait(false);
            if (_phase is Phase.Running or Phase.Calibrating) Log("started", d);
            return;
        }
        if (_phase is Phase.Running or Phase.Calibrating)
        {
            var load = await _sql.ReadLoadAsync(ct).ConfigureAwait(false);
            var d = _guard.Running(load);
            if (d.Verdict != GuardVerdict.Stop)
            {
                if (_phase == Phase.Calibrating) await CalibrateAndStartRingAsync(load, ct).ConfigureAwait(false);
                return;
            }
            _state = d.Over is { } over ? GuardedCaptureText.GuardStopped(over) : GuardedCaptureText.GuardUnreadableStopped;
            Log("stopped", d);
            _phase = Phase.Done;
            await StopAndDropAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAndMeasureAsync(CaptureMetrics into, CancellationToken ct)
    {
        if (_kind == CaptureKind.Before) into.FrozenXeQueries.AddRange(_frozen);
        if (_phase != Phase.Running)
        {
            // Calibrating = the ring never started (the window ended first): nothing to average; drop the histogram session.
            if (_phase == Phase.Calibrating) { _phase = Phase.Done; await StopAndDropAsync().ConfigureAwait(false); }
            AddStates(into, _state ?? GuardedCaptureText.XeReadFailed);
            return;
        }
        _phase = Phase.Done;
        XeRingRead? read = null;
        XeHistogramRead? hist = null;
        try
        {
            // H3: READ while started; after STOP the ring buffer and the loss counters no longer exist (mutation m10).
            read = await _sql.ReadRingAsync(_name!, ct).ConfigureAwait(false);
            if (_histCreated) hist = await _sql.ReadHistogramAsync(_histName!, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { _logger.LogDebug(ex, "Guarded capture: xe read failed on {Server}", LogAnon.S(_server)); }
        finally
        {
            await StopAndDropAsync().ConfigureAwait(false);
        }
        if (read is null) { AddStates(into, GuardedCaptureText.XeReadFailed); return; }
        Measure(read, hist, into);
        _logger.LogInformation("Guarded capture: xe read on {Server}: events={Events} lost={Lost}", LogAnon.S(_server), read.Events.Count, read.Lost);
    }

    public async ValueTask DisposeAsync()
    {
        if (_created || _histCreated) await StopAndDropAsync().ConfigureAwait(false);
    }

    // ── internals ──

    private void Measure(XeRingRead read, XeHistogramRead? hist, CaptureMetrics into)
    {
        var minutes = (read.MsTicks - _startTicks) / 60000.0;
        MetricReading Mark(MetricReading r) =>
            read.Lost && r.Value is { } v ? MetricReading.Missing(r.Family, GuardedCaptureText.EventsDroppedWith(ChangeVerificationText.Value(r.Family, v, r.Executions)), r.Database, r.Object) : r;

        foreach (var q in _followed)
        {
            var hash = q.HashSigned;
            var runs = read.Events.Where(e => XeSessionSql.StatementEvents.Contains(e.Name) && e.QueryHashSigned == hash && e.DatabaseId == q.Database.Id).ToList();
            if (_sampleEvery > 1)
            {
                MeasureSampled(q, runs, read, hist, into);
                continue;
            }
            if (runs.Count == 0)
            {
                into.Readings.Add(MetricReading.Missing(MetricFamily.XeQueryAvgDurationMs, read.Lost ? GuardedCaptureText.EventsDropped : GuardedCaptureText.XeQueryDidNotRun, q.Database.Name, q.QueryHash));
                into.Readings.Add(MetricReading.Missing(MetricFamily.XeQueryAvgCpuMs, read.Lost ? GuardedCaptureText.EventsDropped : GuardedCaptureText.XeQueryDidNotRun, q.Database.Name, q.QueryHash));
                continue;
            }
            // M2: XE durations and CPU are MICROseconds.
            into.Readings.Add(Mark(MetricReading.Of(MetricFamily.XeQueryAvgDurationMs, runs.Average(e => (e.DurationUs ?? 0) / 1000.0), q.Database.Name, q.QueryHash, runs.Count)));
            into.Readings.Add(Mark(MetricReading.Of(MetricFamily.XeQueryAvgCpuMs, runs.Average(e => (e.CpuUs ?? 0) / 1000.0), q.Database.Name, q.QueryHash, runs.Count)));
        }
        if (_followed.Count == 0)
        {
            into.Readings.Add(MetricReading.Missing(MetricFamily.XeQueryAvgDurationMs, _queryState ?? GuardedCaptureText.XeNoFrozenQueries));
            into.Readings.Add(MetricReading.Missing(MetricFamily.XeQueryAvgCpuMs, _queryState ?? GuardedCaptureText.XeNoFrozenQueries));
        }
        foreach (var db in _dbs)
        {
            if (minutes <= 0)
            {
                into.Readings.Add(MetricReading.Missing(MetricFamily.XeSpillsPerMin, GuardedCaptureText.XeReadFailed, db.Name));
                into.Readings.Add(MetricReading.Missing(MetricFamily.XeRecompilesPerMin, GuardedCaptureText.XeReadFailed, db.Name));
                continue;
            }
            var spills = read.Events.Count(e => (e.Name == XeSessionSql.SortWarning || e.Name == XeSessionSql.HashWarning) && e.DatabaseId == db.Id);
            var recompiles = read.Events.Count(e => e.Name == XeSessionSql.Recompile && e.DatabaseId == db.Id);
            into.Readings.Add(Mark(MetricReading.Of(MetricFamily.XeSpillsPerMin, spills / minutes, db.Name)));
            into.Readings.Add(Mark(MetricReading.Of(MetricFamily.XeRecompilesPerMin, recompiles / minutes, db.Name)));
        }
        foreach (var missing in _missingDbs)
            foreach (var f in Families)
                into.Readings.Add(MetricReading.Missing(f, ChangeVerificationText.DatabaseNotFound, missing));
    }

    /// <summary>M4-b, R2 (b): a 1-in-k sampled average carries its method (k) and the histogram's EXACT run count, State null,
    /// and is judged per <see cref="XeSampleMethod.Judging"/>. Lost ring, unreadable histogram or a hash shared by two followed
    /// databases (the histogram counts per hash only) = a named state, never a number that looks exact.</summary>
    private void MeasureSampled(FollowedQuery q, List<XeEvent> sample, XeRingRead read, XeHistogramRead? hist, CaptureMetrics into)
    {
        var shared = _followed.Count(f => f.HashSigned == q.HashSigned) > 1;
        long? exact = hist is { Truncated: false } && !shared ? (long?)(hist.Runs.TryGetValue(q.HashSigned, out var n) ? n : 0) : null;
        foreach (var (family, pick) in new (MetricFamily, Func<XeEvent, long?>)[] { (MetricFamily.XeQueryAvgDurationMs, e => e.DurationUs), (MetricFamily.XeQueryAvgCpuMs, e => e.CpuUs) })
        {
            if (read.Lost) { into.Readings.Add(MetricReading.Missing(family, GuardedCaptureText.EventsDropped, q.Database.Name, q.QueryHash)); continue; }
            if (exact is not { } runsExact) { into.Readings.Add(MetricReading.Missing(family, GuardedCaptureText.XeReadFailed, q.Database.Name, q.QueryHash)); continue; }
            if (runsExact == 0) { into.Readings.Add(MetricReading.Missing(family, GuardedCaptureText.XeQueryDidNotRun, q.Database.Name, q.QueryHash)); continue; }
            if (sample.Count == 0) { into.Readings.Add(MetricReading.Missing(family, GuardedCaptureText.XeQueryNotSampled(runsExact, _sampleEvery), q.Database.Name, q.QueryHash)); continue; }
            into.Readings.Add(new MetricReading(family, q.Database.Name, q.QueryHash, sample.Average(e => (pick(e) ?? 0) / 1000.0), null,
                Executions: runsExact, Method: XeSampleMethod.MethodFor(_sampleEvery)));
        }
    }

    private static void AddStates(CaptureMetrics into, string state)
    {
        foreach (var f in Families) into.Readings.Add(MetricReading.Missing(f, state));
    }

    /// <summary>M4-a: the histogram session first (exact runs, no sample), at the START decision.</summary>
    private async Task CreateAndStartHistogramAsync(LoadSample decided, CancellationToken ct)
    {
        _histServerUtc = decided.ServerUtc;
        var name = XeSessionSql.HistogramNameOf(XeSessionSql.NewName(decided.ServerUtc.AddSeconds(ChangeVerificationCapture.WindowSeconds) + XeSessionSql.ExpiryMargin));
        var create = XeSessionSql.BuildCreateHistogram(name, _dbs.Select(d => d.Id).ToList(), _followed.Select(f => f.HashSigned).ToList());
        try
        {
            await Starting(t => DdlAsync("create", create, name, t), ct).ConfigureAwait(false);
            _histName = name;
            _histCreated = true;
            await Starting(t => DdlAsync("start", XeSessionSql.BuildStart(name), name, t), ct).ConfigureAwait(false);
            _registry?.Add(_server, name, RegistryKind);
            _histStartTicks = decided.MsTicks;
            _phase = Phase.Calibrating;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // K5 (CancelledReadLoggedAsFailureCensusTests): the CALLER's token is asked first. The DDL runs under the start budget's linked token
        // (Starting -> TimeBudget.RunAsync); when that fires SqlClient can raise "Operation cancelled by user" with the caller's token not
        // cancelled, and that is the budget running out: a failure the next catch reports, never a quiet cancel.
        catch (Exception cancelEx) when (ct.IsCancellationRequested && CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { await FailedToStartAsync(ex).ConfigureAwait(false); }
    }

    /// <summary>M4-b: at the first guard interval after the histogram started, k from its counts so far, projected to the window
    /// over the MEASURED elapsed server time; then the sampled ring session. An unreadable histogram = k 1 (as before M4).</summary>
    private async Task CalibrateAndStartRingAsync(LoadSample? load, CancellationToken ct)
    {
        XeHistogramRead? h = null;
        try { h = await _sql.ReadHistogramAsync(_histName!, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { _logger.LogDebug(ex, "Guarded capture: xe calibration read failed on {Server}", LogAnon.S(_server)); }
        var elapsed = load is { } l ? l.MsTicks - _histStartTicks : 0;
        _sampleEvery = XeSampling.SampleEvery(h?.Total, elapsed, ChangeVerificationCapture.WindowSeconds);
        _logger.LogInformation("Guarded capture: xe calibrated on {Server}: runs={Runs} in {ElapsedMs} ms, 1 in {K}", LogAnon.S(_server), h?.Total, elapsed, _sampleEvery);
        await CreateAndStartAsync(load?.MsTicks ?? _histStartTicks, _histServerUtc, ct, _sampleEvery).ConfigureAwait(false);
    }

    private async Task CreateAndStartAsync(long startTicks, DateTime serverUtc, CancellationToken ct, int sampleEvery = 1)
    {
        // M4-a: the pair shares one stem (the histogram is stem + "_h"), so both carry the same expiry.
        var name = _histName is { } hn ? hn[..^XeSessionSql.HistogramSuffix.Length]
            : XeSessionSql.NewName(serverUtc.AddSeconds(ChangeVerificationCapture.WindowSeconds) + XeSessionSql.ExpiryMargin);
        var create = XeSessionSql.BuildCreate(name, _dbs.Select(d => d.Id).ToList(), _followed.Select(f => f.HashSigned).ToList(), sampleEvery);
        var starting = _phase == Phase.AwaitingStart;
        try
        {
            if (starting) await Starting(t => DdlAsync("create", create, name, t), ct).ConfigureAwait(false);
            else await DdlAsync("create", create, name, ct).ConfigureAwait(false);
            _name = name;
            _created = true;
            if (starting) await Starting(t => DdlAsync("start", XeSessionSql.BuildStart(name), name, t), ct).ConfigureAwait(false);
            else await DdlAsync("start", XeSessionSql.BuildStart(name), name, ct).ConfigureAwait(false);
            _registry?.Add(_server, name, RegistryKind);
            _startTicks = startTicks;
            _phase = Phase.Running;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // K5 (CancelledReadLoggedAsFailureCensusTests): the CALLER's token is asked first. The DDL runs under the start budget's linked token
        // (Starting -> TimeBudget.RunAsync); when that fires SqlClient can raise "Operation cancelled by user" with the caller's token not
        // cancelled, and that is the budget running out: a failure the next catch reports, never a quiet cancel.
        catch (Exception cancelEx) when (ct.IsCancellationRequested && CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { await FailedToStartAsync(ex).ConfigureAwait(false); }
    }

    private async Task FailedToStartAsync(Exception ex)
    {
        _state = ex is TimeBudgetExceededException ? GuardedCaptureText.XeOutOfTime
            : ex is SqlException { Number: 15247 or 229 or 262 or 297 or 300 or 916 or 8189 }
            ? GuardedCaptureText.NoXePermission : GuardedCaptureText.XeReadFailed;
        _phase = Phase.Done;
        _logger.LogWarning("Guarded capture: xe refused on {Server}: cpu=-% runnable=- active=- (create or start failed: {Error})", LogAnon.S(_server), ex.GetType().Name);
        if (_created || _histCreated) await StopAndDropAsync().ConfigureAwait(false);
    }

    /// <summary>STOP, then DROP in a finally (I4): the drop runs whether or not the stop succeeded. Cleanup is never cancelled
    /// by the capture's token: each statement has its own CommandTimeout.</summary>
    private async Task StopAndDropAsync()
    {
        // M4-a: BOTH sessions of the pair, each with its own stop-then-drop-in-a-finally; the ring first (it is read first).
        if (_created && _name is not null) { await StopAndDropOneAsync(_name, () => _created = false).ConfigureAwait(false); }
        if (_histCreated && _histName is not null) { await StopAndDropOneAsync(_histName, () => _histCreated = false).ConfigureAwait(false); }
    }

    private async Task StopAndDropOneAsync(string name, Action dropped)
    {
        try
        {
            await DdlAsync("stop", XeSessionSql.BuildStop(name), name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Guarded capture: xe stop failed on {Server}", LogAnon.S(_server)); }
        finally
        {
            try
            {
                await DdlAsync("drop", XeSessionSql.BuildDrop(name), name, CancellationToken.None).ConfigureAwait(false);
                dropped();
                _registry?.Remove(_server, name);
            }
            catch (Exception ex) { _logger.LogWarning("Guarded capture: xe drop failed on {Server}: the next check on this server removes it ({Error})", LogAnon.S(_server), ex.GetType().Name); }
        }
    }

    private async Task SweepOrphansAsync(CancellationToken ct)
    {
        var list = await Starting(t => _sql.ListOwnSessionsAsync(t), ct).ConfigureAwait(false);
        if (list is not { } l) return;
        foreach (var orphan in XeSessionSql.Expired(l.Names, l.ServerUtc).Take(MaxOrphanDropsPerSweep))
        {
            try
            {
                await Starting(t => DdlAsync("drop", XeSessionSql.BuildDrop(orphan), orphan, t), ct).ConfigureAwait(false);
                _registry?.Remove(_server, orphan);
                _logger.LogInformation("Guarded capture: xe orphan removed on {Server}: {Session}", LogAnon.S(_server), orphan);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // K5 (CancelledReadLoggedAsFailureCensusTests): the CALLER's token is asked first. The DDL runs under the start budget's linked token
            // (Starting -> TimeBudget.RunAsync); when that fires SqlClient can raise "Operation cancelled by user" with the caller's token not
            // cancelled, and that is the budget running out: a failure the next catch reports, never a quiet cancel.
            catch (Exception cancelEx) when (ct.IsCancellationRequested && CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
            catch (Exception ex) when (ex is not TimeBudgetExceededException) { _logger.LogWarning("Guarded capture: xe orphan drop failed on {Server}: {Session} ({Error})", LogAnon.S(_server), orphan, ex.GetType().Name); }
        }
    }

    private async Task DdlAsync(string operation, string sql, string name, CancellationToken ct)
    {
        _journal?.RecordAttempt(Surface, operation, _server, sql, $"SessionName={name}; Source=change-check");
        try
        {
            await _sql.ExecuteDdlAsync(sql, ct).ConfigureAwait(false);
            if (_journal is not null) await _journal.RecordOutcomeAsync(Surface, operation, _server, sql, AuditLogService.DdlOutcomes.Succeeded).ConfigureAwait(false);
        }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct))
        {
            // K5 (CancelledReadLoggedAsFailureCensusTests): the statement was cancelled after it was sent, by the token it ran under
            // (the caller's, or the start budget's linked token). The journal row closes as Cancelled (server-side effect unknown),
            // never Failed, and the cancel goes on to the caller, which decides what the run reports.
            CancellationClassifier.LogCoincident(_logger, cancelEx);
            if (_journal is not null) await _journal.RecordOutcomeAsync(Surface, operation, _server, sql, AuditLogService.DdlOutcomes.Cancelled).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (_journal is not null) await _journal.RecordOutcomeAsync(Surface, operation, _server, sql, AuditLogService.DdlOutcomes.Failed, SafeErrorText.ForResult(ex, _logger)).ConfigureAwait(false);
            throw;
        }
    }

    private void Refuse(string state, GuardDecision? d, string reason)
    {
        _state = state;
        _phase = Phase.Done;
        _logger.LogInformation("Guarded capture: xe refused on {Server}: {Readings} ({Reason})", LogAnon.S(_server), d?.Reading?.LogText ?? "cpu=-% runnable=- active=-", reason);
    }

    private void Log(string what, GuardDecision d)
    {
        var readings = d.Reading?.LogText ?? "cpu=-% runnable=- active=-";
        if (what == "started") _logger.LogInformation("Guarded capture: xe started on {Server}: {Readings} ({Reason})", LogAnon.S(_server), readings, d.Reason);
        else _logger.LogWarning("Guarded capture: xe stopped on {Server}: {Readings} ({Reason})", LogAnon.S(_server), readings, d.Reason);
    }
}
