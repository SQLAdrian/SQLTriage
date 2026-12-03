/* In the name of God, the Merciful, the Compassionate */
/*
 * MissingIndexSnapshotCollector: keeps SQL Server's missing-index suggestions across instance restarts (lane
 * missing-index-dmv-snapshots-survive-restart, design D6). Every run (6 h by default, MissingIndexHistory:CadenceHours,
 * 1..24) it reads each enabled server once (MissingIndexSnapshotReader), merges the read into that server's stored history
 * (MissingIndexHistory.Apply) and writes the result (MissingIndexHistoryStore, missing-index-history.db, the service's own
 * encrypted store; never a client database). It only READS the server.
 *
 * Compiled in BOTH editions (D1), like every collector. What keeps it from opening a server without the Remediation
 * licence is the LICENCE STOP in the tick: the full build registers it with a function that reads
 * IRemediationCapability.IsGranted on every tick; community passes none, so it never reads.
 *
 * INVARIANTS (TickAsync, in this order and no other, in its OWN body):
 *  (1) MayRunNow (AlertEngineGate.MayRun): off in community until "Watch my servers" is on, deferred while the service
 *      of this install runs it. Guards: CommunityBackgroundQueryCensusTests.Gated, NotifyPolicyCensusTests (item 7),
 *      CommunityCollectorsOffTests, DesktopDefersCensusTests (HostRole.TwinSet).
 *  (2) the licence stop; (3) HostRole.StampLiveTick; (4) one tick at a time.
 *  A per-server failure (the read, a run id that cannot be read, a store that cannot be read or written) stores nothing
 *  for that server, is logged once per change of state, and the next server still runs (rows M2-8, M2-19, M2-17b, M2-18).
 *  Proved in Tests/SQLTriage.Tests/MissingIndexSnapshotCollectorTests.cs.
 */

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

[CollectorCadence("Missing-index snapshot", CostClass.Unmeasured, "MissingIndexHistory:CadenceHours", DefaultCadenceHours, CadenceUnit.Hours,
    MeasureItem = "queue/collector-cadence-unmeasured-collectors.md",
    EffectiveMember = nameof(CadenceInterval),
    ConfiguredReader = nameof(ConfiguredCadenceInterval),
    Note = "Full edition with the Remediation licence only: without that licence this collector opens no server. Keeps missing-index suggestions across instance restarts in missing-index-history.db; one read per server per run.")]
public sealed class MissingIndexSnapshotCollector : IDisposable, IDeferrableEngine
{
    /// <summary>MissingIndexHistory:CadenceHours' default: one read every 6 hours. Absent or not a number reads as this;
    /// the key is clamped to <see cref="MinCadenceHours"/>..<see cref="MaxCadenceHours"/> (row C-3).</summary>
    internal const int DefaultCadenceHours = 6;
    internal const int MinCadenceHours = 1;
    internal const int MaxCadenceHours = 24;

    /// <summary>The first read runs this long after the collector is built, so a process that lives under one cadence
    /// still reads once (row C-4).</summary>
    internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    /// <summary>How often the first-read wait re-reads its delay, so a test seam set after construction is seen.</summary>
    private static readonly TimeSpan StartDelayPoll = TimeSpan.FromSeconds(1);

    private readonly ILogger<MissingIndexSnapshotCollector> _logger;
    private readonly ServerConnectionManager _connections;
    private readonly MissingIndexHistoryStore _store;
    private readonly AlertDefinitionService? _alertDefinitions;
    private readonly Func<bool>? _licensed;
    private readonly TimeSpan _cadence;
    private readonly System.Timers.Timer _timer;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, string> _lastFailure = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastPurgeUtc = DateTime.MinValue;
    private string? _licenceFailure;   // C-5b: the cause of the licence check's last throw; null while it answers

    public MissingIndexSnapshotCollector(
        ILogger<MissingIndexSnapshotCollector> logger,
        ServerConnectionManager connections,
        MissingIndexHistoryStore store,
        IConfiguration? configuration = null,
        AlertDefinitionService? alertDefinitions = null,
        Func<bool>? licensed = null)
    {
        _logger = logger;
        _connections = connections;
        _store = store;
        _alertDefinitions = alertDefinitions;
        _licensed = licensed;
        _cadence = ConfiguredCadenceInterval(configuration);

        // Builds the timer and schedules the first tick; reads no server list and opens nothing here
        // (CommunityBackgroundQueryCensusTests walks every constructor). Every tick passes the gate and the licence stop.
        _timer = new System.Timers.Timer(_cadence.TotalMilliseconds);
        _timer.Elapsed += (_, _) => _ = TickAsync(_cts.Token);
        _timer.AutoReset = true;
        _timer.Start();
        _ = Task.Run(() => FirstTickAsync(_cts.Token));
    }

    /// <summary>MissingIndexHistory:CadenceHours as this collector runs it, clamped 1..24; absent or not a number reads as
    /// 6 (row C-3). The constructor and the collection report read it here.</summary>
    internal static TimeSpan ConfiguredCadenceInterval(IConfiguration? configuration) =>
        TimeSpan.FromHours(Math.Clamp(ConfigInt.Read(configuration, "MissingIndexHistory:CadenceHours", DefaultCadenceHours),
            MinCadenceHours, MaxCadenceHours));

    /// <summary>The running cadence (the collection report's effective value).</summary>
    public TimeSpan CadenceInterval => _cadence;

    // INV-N1: off in a community build until "Watch my servers and pop up alerts" is on, re-read on every tick.
    /// <summary>Test seam (the house pattern): production never sets it.</summary>
    internal bool? CommunityBuildForTests { get; set; }
    private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

    /// <summary>The gate this collector's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
    internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

    /// <summary>Nothing to do: what was last stored is read from the store on every server's merge.
    /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
    public void OnDeferred() { /* nothing to do: no per-run memory */ }

    /// <inheritdoc cref="OnDeferred"/>
    public void OnResumed() { /* nothing to do: no per-run memory */ }

    /// <summary>This engine's own base tick (IDeferrableEngine.LiveTickInterval): the cadence.</summary>
    public TimeSpan LiveTickInterval => _cadence;

    /// <summary>Test seams (the house pattern, ResourceHistoryCollectorService): the read (server, connection string), the
    /// servers a run walks and the first-read delay. Production never sets them.</summary>
    internal Func<string, string, CancellationToken, Task<MissingIndexSnapshot>>? ReadForTests { get; set; }
    internal Func<IEnumerable<(ServerConnection Conn, string Server)>>? ServersForTests { get; set; }
    internal TimeSpan? StartDelayForTests { get; set; }

    /// <summary>Announces the gate when it is closed (the hosts call this at start). Starts nothing: the constructor did.</summary>
    public void EnsureStarted() =>
        AlertEngineGate.AnnounceIfClosed(_logger, "Missing-index snapshot collector", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));

    private async Task FirstTickAsync(CancellationToken ct)
    {
        try
        {
            var started = DateTime.UtcNow;
            while (true)
            {
                var wait = (StartDelayForTests ?? StartDelay) - (DateTime.UtcNow - started);
                if (wait <= TimeSpan.Zero) break;
                await Task.Delay(wait < StartDelayPoll ? wait : StartDelayPoll, ct).ConfigureAwait(false);
            }
            await TickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* disposed */ }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); }
        catch (Exception ex) { _logger.LogError(ex, "[MissingIndexHistory] the first missing-index read failed"); }
    }

    /// <summary>
    /// One run across every distinct enabled server (ordinal-ignore-case, row M2-10). In this order and no other: the gate
    /// (1), the licence stop (2), the live-tick stamp (3), one tick at a time (4). Then read, merge and write per server,
    /// and the daily purge after the loop (live entries were just re-stamped).
    /// </summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        if (!MayRunNow) return;   // (1) INV-N1: off until "Watch my servers" is on; deferred while the service runs it
        if (!IsLicensed()) return;   // (2) the licence stop: without the Remediation licence no server is opened (row C-5)
        HostRole.StampLiveTick(this);   // (3) S2-1 (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
        if (!await _tickGate.WaitAsync(0, ct).ConfigureAwait(false)) return;   // (4) a previous tick is still running
        try
        {
            foreach (var (conn, server) in DistinctServers())
            {
                if (ct.IsCancellationRequested) break;
                await CollectServerAsync(conn, server, ct).ConfigureAwait(false);
            }

            var now = DateTime.UtcNow;
            if ((now - _lastPurgeUtc).TotalHours >= 24)
            {
                _store.PurgeOlderThan(MissingIndexHistoryStore.RetentionDays);
                _lastPurgeUtc = now;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* stopped */ }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); }
        catch (Exception ex) { _logger.LogWarning(ex, "[MissingIndexHistory] a missing-index collection run failed"); }
        finally { _tickGate.Release(); }
    }

    /// <summary>The licence function's answer; no function (community), false, or a throw is "not licensed". A throw is
    /// logged once per change of state, and its end once (row C-5b).</summary>
    private bool IsLicensed()
    {
        bool granted;
        try { granted = _licensed?.Invoke() == true; }
        catch (Exception ex)
        {
            NoteLicenceFailure(ex);
            return false;
        }
        NoteLicenceRecovered();
        return granted;
    }

    /// <summary>C-5b: one Warning when the licence check starts throwing or throws for a new cause; silent while it keeps
    /// throwing the same way (the NoteFailure pattern). No server is opened meanwhile.</summary>
    private void NoteLicenceFailure(Exception ex)
    {
        var reason = ex.GetType().Name;
        var previous = Interlocked.Exchange(ref _licenceFailure, reason);
        if (string.Equals(previous, reason, StringComparison.Ordinal)) return;   // C-5b: silent while the cause is the same
        _logger.LogWarning(ex, "Missing-index history reads no server: the Remediation licence check failed ({Reason}); it is tried again every run",
            reason);
    }

    /// <summary>C-5b: one Information line when the licence check answers again after it threw.</summary>
    private void NoteLicenceRecovered()
    {
        if (Interlocked.Exchange(ref _licenceFailure, null) is { } reason)
            _logger.LogInformation("Missing-index history: the Remediation licence check answers again (it was failing: {Reason})", reason);
    }

    /// <summary>Each server once (M2-10: two records listing one server in different case read it once, under the first
    /// spelling, so one key space).</summary>
    private List<(ServerConnection Conn, string Server)> DistinctServers()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(ServerConnection, string)>();
        foreach (var (conn, server) in Servers())
            if (!string.IsNullOrWhiteSpace(server) && seen.Add(server)) list.Add((conn, server));
        return list;
    }

    private IEnumerable<(ServerConnection Conn, string Server)> Servers()
    {
        if (ServersForTests is { } seam)
        {
            foreach (var pair in seam()) yield return pair;
            yield break;
        }
        foreach (var conn in _connections.GetEnabledConnections())
            foreach (var server in conn.GetServerList())
                yield return (conn, server);
    }

    /// <summary>
    /// One server: read (one round trip), merge, write. Returns true when the merge was stored. A failed read (M2-8), a run
    /// id that cannot be read (M2-19), a store that cannot be read (M2-17b) or written (M2-18) stores nothing and is
    /// logged once per change of state; the caller goes on to the next server.
    /// </summary>
    internal async Task<bool> CollectServerAsync(ServerConnection connection, string server, CancellationToken ct)
    {
        MissingIndexSnapshot snapshot;
        try
        {
            var connectionString = connection.GetConnectionString(server, "master");
            snapshot = ReadForTests is { } seam
                ? await seam(server, connectionString, ct).ConfigureAwait(false)
                : await MissingIndexSnapshotReader.ReadAsync(connectionString, MissingIndexSnapshotReader.MaxReadTop, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
        catch (Exception ex)
        {
            NoteFailure(server, ex is SqlException sql ? $"SQL error {sql.Number}" : ex.GetType().Name, ex);
            return false;
        }

        if (string.IsNullOrEmpty(snapshot.StartRaw))
        {
            NoteFailure(server, "run id unreadable", null);   // M2-19: no merge, no write
            return false;
        }

        var stored = await _store.GetEntriesAsync(server, ct).ConfigureAwait(false);
        if (stored is null)
        {
            NoteFailure(server, "history store unreadable", null);   // M2-17b: null is unknown, never empty
            return false;
        }

        var merge = MissingIndexHistory.Apply(server, stored, snapshot);
        if (!await _store.SaveAsync(merge, ct).ConfigureAwait(false))
        {
            NoteFailure(server, "history store write failed", null);   // M2-18: the prior state stands; the next run retries
            return false;
        }
        NoteRecovered(server);
        return true;
    }

    /// <summary>One Warning when a server starts failing or fails for a new reason; silent while it keeps failing the same way.</summary>
    private void NoteFailure(string server, string reason, Exception? ex)
    {
        var previous = _lastFailure.TryGetValue(server, out var p) ? p : null;
        _lastFailure[server] = reason;
        if (previous == reason) return;
        _logger.LogWarning(ex, "Missing-index history cannot update {Server} ({Reason}); its stored suggestions stay as they were until a run works",
            server, reason);
    }

    /// <summary>One Information line when a server that was failing works again.</summary>
    private void NoteRecovered(string server)
    {
        if (_lastFailure.TryRemove(server, out var reason))
            _logger.LogInformation("Missing-index history updates {Server} again (it was failing: {Reason})", server, reason);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer.Stop();
        _timer.Dispose();
        _tickGate.Dispose();
    }
}
