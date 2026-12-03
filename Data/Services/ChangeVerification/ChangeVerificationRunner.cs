/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services.ChangePlan;
using SQLTriage.Data.Services.GuardedCapture;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// RUNS THE DUE CHECKS (brief R7, I5, I6) on the scheduled task engine's tick, through <see cref="IChangeVerificationTick"/>:
/// the engine calls <see cref="RunDueAsync"/> after its gate and live-tick stamp and before its evaluation lock, started and
/// not awaited, so a 120 s capture never holds that lock and it runs on an install with no scheduled tasks. No timer of its
/// own (DesktopDefersCensusTests). Single-flight twice over: an in-process flag (a tick that finds a sweep running returns),
/// and the store's durable claim (desktop and service share the store). A singleton with no per-user state.
/// <para>TimeProvider decides only WHEN a check is due (I5); every server-side window is bounded by stored server times
/// (<see cref="CaptureContext.QueryStoreWindow"/>, <see cref="CaptureContext.EventWindow"/>). Running due checks of a plan already stored does not re-test FixSteps (C6).</para>
/// </summary>
public sealed class ChangeVerificationRunner : IChangeVerificationTick
{
    private readonly ILogger<ChangeVerificationRunner> _logger;
    private readonly ChangeVerificationStore _store;
    private readonly IServerConnectionManager _connections;
    private readonly TimeProvider _clock;
    private readonly IWindowedCaptureFactory? _windowed;
    private readonly IDataProfilerFactory? _profiling;
    private int _busy;

    public ChangeVerificationRunner(ILogger<ChangeVerificationRunner> logger, ChangeVerificationStore store,
        IServerConnectionManager connections, TimeProvider? clock = null, IWindowedCaptureFactory? windowed = null,
        IDataProfilerFactory? profiling = null)
    {
        _logger = logger;
        _store = store;
        _connections = connections;
        _clock = clock ?? TimeProvider.System;
        _windowed = windowed;
        _profiling = profiling;
    }

    /// <summary>Test seam: the source for a server (production builds the SQL source from the one saved connection).</summary>
    internal Func<string, IChangeVerificationSource?>? SourceForTests { get; set; }

    /// <summary>Test seam (lane change-plan-4): the saved connection a test's server resolves to, for the windowed capture
    /// and the opt-ins (production: <see cref="ChangePlanService.ConnectionFor"/>).</summary>
    internal Func<string, SQLTriage.Data.Models.ServerConnection?>? ConnectionForTests { get; set; }

    /// <summary>Test seam: the capture window in seconds (production: <see cref="ChangeVerificationCapture.WindowSeconds"/>).</summary>
    internal int WindowSecondsForTests { get; set; } = ChangeVerificationCapture.WindowSeconds;

    public async Task RunDueAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try { await SweepAsync(ct).ConfigureAwait(false); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>One sweep: fail stale Running rows, log the per-server due count, then claim and run each due capture.</summary>
    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var (row, left) in _store.FailStale(now))
            _logger.LogWarning("Change check failed: plan={Plan} kind={Kind} server={Server} state={State}",
                row.PlanId, row.Kind, LogAnon.S(_store.GetPlan(row.PlanId)?.Plan.Server), ChangeVerificationText.CaptureDidNotFinish);

        var plans = _store.GetPlans().ToDictionary(p => p.Plan.PlanId, StringComparer.Ordinal);
        var due = _store.GetDue(now).Where(d => plans.ContainsKey(d.PlanId)).ToList();
        if (plans.Count == 0)
            _logger.LogInformation("Change checks swept: due=0");
        else
            foreach (var server in plans.Values.Select(p => p.Plan.Server).Distinct(StringComparer.OrdinalIgnoreCase))
                _logger.LogInformation("Change checks swept: due={Due} server={Server}",
                    due.Count(d => string.Equals(plans[d.PlanId].Plan.Server, server, StringComparison.OrdinalIgnoreCase)), LogAnon.S(server));

        var ran = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            if (!_store.TryClaim(row.Id, _clock.GetUtcNow().UtcDateTime)) continue;
            await RunOneAsync(plans[row.PlanId], row, ct).ConfigureAwait(false);
            ran++;
        }
        return ran;
    }

    private IChangeVerificationSource? SourceFor(string server)
    {
        if (SourceForTests is { } f) return f(server);
        var conn = ConnectionFor(server);
        return conn is null ? null : new SqlChangeVerificationSource(conn, server);
    }

    private SQLTriage.Data.Models.ServerConnection? ConnectionFor(string server)
    {
        if (ConnectionForTests is { } f) return f(server);
        var (conn, _) = ChangePlanService.ConnectionFor(_connections.GetConnections(), server);
        return conn;
    }

    private async Task RunOneAsync(PlanRow plan, CaptureRow row, CancellationToken ct)
    {
        var server = plan.Plan.Server;
        var sw = Stopwatch.StartNew();
        var appStart = _clock.GetUtcNow().UtcDateTime;
        try
        {
            var source = SourceFor(server);
            if (source is null) { Failed(plan, row, ChangeVerificationText.NoSingleConnection); return; }
            CaptureRow? baseline = null;
            if (row.Kind != CaptureKind.Before)
            {
                baseline = ChangeVerificationReport.BaselineOf(_store.GetCaptures(plan.Plan.PlanId));
                if (baseline is null || plan.AppliedServerUtc is null) { Failed(plan, row, ChangeVerificationText.RefuseNoBaseline); return; }
            }
            var interval = Math.Min(ChangeVerificationCapture.IntervalSeconds, Math.Max(1, WindowSecondsForTests));
            // Lane change-plan-4 (R4, H1): the windowed capture gets the connection; the opt-in check is ITS entry, not here.
            var conn = ConnectionFor(server);
            var windowed = conn is null ? null : _windowed?.Open(conn, server);
            // Stage B1b: the data profiler, the same way: it checks the ProfileData opt-in at its own entry, not here.
            var profiler = conn is null ? null : _profiling?.Open(conn, server);
            var result = await ChangeVerificationCapture.RunAsync(source, plan.Plan, row.Kind, baseline, plan.AppliedServerUtc, plan.AppliedUtc,
                ct, WindowSecondsForTests, interval, windowed, conn?.ProfileData == true, conn?.XeCapture == true, profiler).ConfigureAwait(false);
            _store.Complete(row.Id, _clock.GetUtcNow().UtcDateTime, appStart, result.ServerStart, result.ServerEnd, result.SqlServerStartTime, result.Metrics);
            var measured = result.Metrics.Readings.Count(r => r.State is null);
            _logger.LogInformation("Change check ran: plan={Plan} kind={Kind} server={Server} outcome={Outcome} seconds={Seconds}",
                plan.Plan.PlanId, row.Kind, LogAnon.S(server), $"done measured={measured} named={result.Metrics.Readings.Count - measured}",
                (int)sw.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // left Running: the stale sweep names it after 10 minutes and it retries once (I6)
        }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Change check exception: plan={Plan} kind={Kind}", plan.Plan.PlanId, row.Kind);
            Failed(plan, row, ChangeVerificationFailure.Classify(ex));
        }
    }

    private void Failed(PlanRow plan, CaptureRow row, string state)
    {
        var left = _store.Fail(row.Id, _clock.GetUtcNow().UtcDateTime, state);
        _logger.LogWarning("Change check failed: plan={Plan} kind={Kind} server={Server} state={State}",
            plan.Plan.PlanId, row.Kind, LogAnon.S(plan.Plan.Server), state + (left == CaptureState.Due ? " (retries at the next tick)" : ""));
    }
}
