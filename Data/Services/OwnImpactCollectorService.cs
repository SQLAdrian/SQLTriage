/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// and 7 with the critic rulings C1-02, C1-19, C1-20, C2-07, C2-08, C2-11, C2-19 and the Method ruling M1-M4). Measures a FLOOR of
// SQLTriage's own share of SQL Server's CPU on each monitored server and stores one row per server per finished UTC hour in
// governance-history.db (HistoricalPerformanceService.WriteOwnImpactHour). It creates NO object on any server.
//
// INVARIANTS (C2-20; OwnImpactMath holds the math):
//  I1  every enabled server has ONE stored row per finished UTC hour: a floor of the share, or "not measured: <reason>".
//  I3  ONE held, non-pooled connection per server named SQLTriage-OwnImpact (Connect Timeout 5, CommandTimeout 5, C2-08); a
//      server whose attempt fails is not tried again for 60 s; a STANDING reason (Azure SQL Database, needs SQL Server 2016 or
//      later, needs VIEW SERVER STATE) closes the connection and is asked again once an hour (C2-19).
//  R5  gated exactly as ResourceHistoryCollectorService: MayRunNow first, then HostRole.StampLiveTick. Guards, by real name:
//      CommunityBackgroundQueryCensusTests.Gated, DesktopDefersCensusTests (HostRole.TwinSet), CommunityCollectorsOffTests,
//      DesktopStartBlockCensusTests.BaseBlock, ServiceHostParityTests.
//  A host that stands down (deferred to the service, or the community switch off) closes every held connection and drops every
//  server's state, so it holds nothing on a client server and the next allowed sample is a first sample (S8, C2-19).
//  The cadence: [CollectorCadence] below, guarded by CollectorCadenceCensusTests (MeasuredRows holds the measured row) and
//  CollectionReportTests; CollectorCadenceDefaultsTests pins the K rows.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>What one server's attempt did (the tests and the live harness read it).</summary>
    internal sealed record OwnImpactOutcome(string Server, bool Attempted, bool Good, string? Reason, IReadOnlyList<OwnImpactHourRow> Closed);

    // Light by measure: 39 CPU-s a day per server at the 10 s default, the built collector for an hour on `.` (2026-11-24, GR-1);
    // the figures and their evidence are CollectorCadenceCensusTests.MeasuredRows["Own impact sample"].
    [CollectorCadence("Own impact sample", CostClass.Light, "OwnImpact:SampleSeconds", DefaultSampleSeconds, CadenceUnit.Seconds,
        ConfiguredReader = nameof(ConfiguredSampleInterval),
        Note = "Measures at least how much of SQL Server's CPU SQLTriage itself uses on each server, from its own sessions' counters, on one held connection named SQLTriage-OwnImpact. It creates nothing on the server.")]
    public sealed class OwnImpactCollectorService : IDisposable, IDeferrableEngine
    {
        /// <summary>OwnImpact:SampleSeconds' default (M2). A value under <see cref="SampleFloorSeconds"/>, or not a number,
        /// reads as this.</summary>
        internal const int DefaultSampleSeconds = 10;

        /// <summary>The least period OwnImpact:SampleSeconds may set (M2).</summary>
        internal const int SampleFloorSeconds = 5;

        /// <summary>The most (C2-14): 11 windows of 300 s are 3300 s, the partial bar.</summary>
        internal const int SampleCeilingSeconds = 300;

        /// <summary>The first sample runs this long after Start (the ResourceHistory shape).</summary>
        internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

        /// <summary>C2-08: connect and command timeout of the held connection, in seconds.</summary>
        internal const int TimeoutSeconds = 5;

        /// <summary>C2-08: a server whose attempt failed is not tried again for this long.</summary>
        internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(60);

        /// <summary>C2-19: a server whose answer is a standing reason is asked again after this long.</summary>
        internal static readonly TimeSpan RetryAfterStandingReason = TimeSpan.FromHours(1);

        private const int MaxConcurrentReads = 7;

        private readonly ILogger<OwnImpactCollectorService> _logger;
        private readonly ServerConnectionManager _connections;
        private readonly HistoricalPerformanceService _history;
        private readonly AlertDefinitionService? _alertDefinitions;
        private readonly TimeSpan _period;
        private readonly SemaphoreSlim _throttle = new(MaxConcurrentReads, MaxConcurrentReads);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, string> _lastFailure = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, OwnImpactServerState> _states = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DbConnection> _held = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _nextAttemptUtc = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>C2-04: judges each closed hour BEFORE it is written, so the row carries the governor's state_after. Null
        /// (a test) writes normal.</summary>
        private readonly OwnImpactGovernor? _governor;

        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;
        private bool _isRunning;

        public OwnImpactCollectorService(
            ILogger<OwnImpactCollectorService> logger,
            ServerConnectionManager connections,
            HistoricalPerformanceService history,
            IConfiguration? configuration = null,
            AlertDefinitionService? alertDefinitions = null,
            OwnImpactGovernor? governor = null)
        {
            _logger = logger;
            _connections = connections;
            _history = history;
            _alertDefinitions = alertDefinitions;
            _governor = governor;
            _period = ConfiguredSampleInterval(configuration);
        }

        /// <summary>OwnImpact:SampleSeconds as this collector runs it: absent, empty, not a number or under 5 reads as 10; over
        /// 300 reads as 300 (M2, C2-14). The constructor and the collection report read it here.</summary>
        internal static TimeSpan ConfiguredSampleInterval(IConfiguration? configuration)
        {
            var seconds = ConfigInt.Read(configuration, "OwnImpact:SampleSeconds", DefaultSampleSeconds);
            if (seconds < SampleFloorSeconds) seconds = DefaultSampleSeconds;
            if (seconds > SampleCeilingSeconds) seconds = SampleCeilingSeconds;
            return TimeSpan.FromSeconds(seconds);
        }

        // INV-N1: off in a community build until "Watch my servers and pop up alerts" is on, re-read on every tick.
        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

        /// <summary>C2-19: a host that stands down holds nothing on a client server: every held connection is closed and every
        /// server's state dropped, so the next allowed sample is a first sample (S8). Guard:
        /// DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() => StandDown();

        /// <summary>Nothing to do: OnDeferred dropped the state, so the next sample is a first sample.</summary>
        public void OnResumed() { /* nothing to do: the state was dropped on deferral */ }

        /// <summary>This engine's own base tick (IDeferrableEngine.LiveTickInterval): the sample period.</summary>
        public TimeSpan LiveTickInterval => _period;

        /// <summary>Test seams. Production never sets them.</summary>
        internal TimeSpan? StartDelayForTests { get; set; }
        internal Func<IEnumerable<(ServerConnection Conn, string Server)>>? ServersForTests { get; set; }
        internal Func<string, CancellationToken, Task<OwnImpactSample>>? SampleForTests { get; set; }
        internal Func<string, IReadOnlyList<byte[]>, CancellationToken, Task<IReadOnlyList<OwnImpactStatRow>>>? StatementsForTests { get; set; }
        internal Func<DateTime>? UtcNowForTests { get; set; }
        internal OwnImpactIdentity? IdentityForTests { get; set; }

        /// <summary>C1-19: applied to each batch's now_utc (and to a failed attempt's app clock) before the sample is bucketed,
        /// so a test can close an hour without waiting for one. Null in production.</summary>
        internal Func<DateTime, DateTime>? HourClockForTests { get; set; }

        /// <summary>
        /// GR-2, row S8c: the connection-factory seam. EVERY held-connection open goes through <see cref="HeldAsync"/>, which
        /// calls this when a test sets it, else <see cref="OpenSqlAsync"/>; it runs on every attempt that finds no open held
        /// connection, before the sample (the test seams above included), so a test counts opens and closes here. Production
        /// never sets it. Tests: OwnImpactCollectorTests.S8c_the_normal_path_opens_one_held_connection_and_reuses_it, and the
        /// stand-down, gate-closed and standing-answer tests, which assert 0 opens and 0 open connections through it.
        /// </summary>
        internal Func<ServerConnection, string, CancellationToken, Task<DbConnection>>? OpenForTests { get; set; }

        /// <summary>Test view (GR-3, row S34): which of a server's four per-server entries this collector holds.</summary>
        internal (bool Held, bool State, bool NextAttempt, bool LastFailure) EntriesForTests(string server) =>
            (_held.ContainsKey(server), _states.ContainsKey(server), _nextAttemptUtc.ContainsKey(server), _lastFailure.ContainsKey(server));

        private DateTime UtcNow() => UtcNowForTests?.Invoke() ?? DateTime.UtcNow;
        private DateTime HourClock(DateTime utc) => HourClockForTests?.Invoke(utc) ?? utc;
        private OwnImpactIdentity Identity => IdentityForTests ?? new OwnImpactIdentity(Environment.MachineName, Environment.ProcessId);

        /// <summary>measured_by: which host measured, and its process id (C1-10).</summary>
        private string MeasuredBy => (HostRole.IsHeadlessHost ? "service " : "desktop ") + Identity.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            _logger.LogInformation("Own impact sampler started (one sample every {Seconds} s per server, the first in {Delay} min)",
                (int)_period.TotalSeconds, (int)(StartDelayForTests ?? StartDelay).TotalMinutes);
            AlertEngineGate.AnnounceIfClosed(_logger, "Own impact sampler", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));
        }

        /// <summary>Stops the loop and stands down (GR-6, row S10f; SB-6): every held connection closed and every server's
        /// state dropped, so a host that stops mid-hour writes NO row for the hour in progress and cannot overwrite a peer's.
        /// Test: OwnImpactCollectorTests.S10f_a_host_that_stops_mid_hour_writes_no_row_for_that_hour.</summary>
        public void Stop()
        {
            _isRunning = false;
            _cts.Cancel();
            StandDown();
            _logger.LogInformation("Own impact sampler stopped");
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(StartDelayForTests ?? StartDelay, ct).ConfigureAwait(false);
                try { await CollectAllAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); if (ct.IsCancellationRequested) return; }
                catch (Exception ex) { _logger.LogError(ex, "The first own impact sample failed"); }

                using var timer = new PeriodicTimer(_period);
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    try { await CollectAllAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); if (ct.IsCancellationRequested) break; }
                    catch (Exception ex) { _logger.LogError(ex, "An own impact sample failed"); }
                }
            }
            catch (OperationCanceledException) { /* stopped */ }
        }

        /// <summary>
        /// One sample across every enabled server, bounded to <see cref="MaxConcurrentReads"/> at once. The gate is the FIRST
        /// act (R5, INV-N1); a closed gate stands the host down (C2-19).
        /// </summary>
        internal async Task CollectAllAsync(CancellationToken ct)
        {
            if (!MayRunNow) { StandDown(); return; }   // INV-N1: off until "Watch my servers" is on; deferred while the service runs it
            HostRole.StampLiveTick(this);   // S2-1 (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            if (_governor is { } governor) governor.MeasuresHere = true;   // RB1-4 / S17e: this process decides; no re-read
            var servers = Servers();
            ForgetServersNotIn(servers);
            var tasks = new List<Task>();
            foreach (var (conn, server) in servers)
            {
                if (ct.IsCancellationRequested) break;
                tasks.Add(CollectThrottledAsync(conn, server, ct));
            }
            if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>
        /// Every enabled server ONCE (GR-4, row S35): a server string in two connection records is sampled once per tick and
        /// the FIRST record wins, compared trimmed and OrdinalIgnoreCase as ServerConnectionManager.CountInstances counts
        /// instances. Test: OwnImpactCollectorTests.S35_the_same_server_in_two_records_is_sampled_once_first_record_wins.
        /// </summary>
        private List<(ServerConnection Conn, string Server)> Servers()
        {
            var all = new List<(ServerConnection Conn, string Server)>();
            if (ServersForTests is { } seam) all.AddRange(seam());
            else
                foreach (var conn in _connections.GetEnabledConnections())
                    foreach (var server in conn.GetServerList())
                        all.Add((conn, server));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var servers = new List<(ServerConnection Conn, string Server)>();
            foreach (var (conn, server) in all)
            {
                var key = server?.Trim();
                if (string.IsNullOrEmpty(key) || !seen.Add(key)) continue;   // S35: the first record wins
                servers.Add((conn, server!));
            }
            return servers;
        }

        /// <summary>
        /// GR-3, row S34: a server removed or disabled since the last allowed tick has its held connection closed and its four
        /// per-server entries (_held, _states, _nextAttemptUtc, _lastFailure) dropped, so nothing is held on a server this
        /// collector no longer samples. Test: OwnImpactCollectorTests.S34_a_removed_server_is_closed_and_forgotten_on_the_next_tick.
        /// </summary>
        private void ForgetServersNotIn(List<(ServerConnection Conn, string Server)> servers)
        {
            var keep = new HashSet<string>(servers.Select(s => s.Server), StringComparer.OrdinalIgnoreCase);
            var known = _held.Keys.Concat(_states.Keys).Concat(_nextAttemptUtc.Keys).Concat(_lastFailure.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var server in known)
                if (!keep.Contains(server)) ForgetServer(server);
        }

        private void ForgetServer(string server)
        {
            CloseHeld(server);
            _states.TryRemove(server, out _);
            _nextAttemptUtc.TryRemove(server, out _);
            _lastFailure.TryRemove(server, out _);
        }

        private async Task CollectThrottledAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            await _throttle.WaitAsync(ct).ConfigureAwait(false);
            try { await CollectServerAsync(connection, serverName, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "Own impact sample failed for {Server}", serverName); }
            finally { _throttle.Release(); }
        }

        /// <summary>
        /// One server's attempt: the sample batch on the held connection (one round trip), the statement-stats read when it is
        /// due (C2-07), then the math (OwnImpactServerState) and the write of any hour it closed. A failure (S10, S2c) records
        /// its reason in its hour, closes the connection and waits 60 s (C2-08); a standing reason (S2, S2b, S4) closes the
        /// connection and waits an hour (C2-19). One Warning per change of reason, one Information on recovery (E1).
        /// </summary>
        internal async Task<OwnImpactOutcome> CollectServerAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var now = UtcNow();
            if (_nextAttemptUtc.TryGetValue(serverName, out var next) && now < next)
                return new OwnImpactOutcome(serverName, false, false, null, Array.Empty<OwnImpactHourRow>());
            var state = _states.GetOrAdd(serverName, s => new OwnImpactServerState(s, Identity, MeasuredBy, (int)_period.TotalSeconds));

            OwnImpactSample sample;
            DbConnection held;
            try
            {
                held = await HeldAsync(connection, serverName, ct).ConfigureAwait(false);   // every open goes through the seam (S8c)
                sample = SampleForTests is { } seam
                    ? await seam(serverName, ct).ConfigureAwait(false)
                    : await ReadSampleAsync(held, ct).ConfigureAwait(false);
                if (OwnImpactMath.StandingReason(sample.EngineEdition, sample.Major, sample.CanRead) is null && !sample.SetsRead)
                    throw new InvalidOperationException("the sample batch returned no server CPU row");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
            catch (Exception ex)
            {
                var reason = ex is SqlException sql ? $"SQL error {sql.Number}" : ex.GetType().Name;
                CloseHeld(serverName);
                _nextAttemptUtc[serverName] = now + RetryAfterFailure;
                NoteFailure(serverName, reason, ex);
                return await WriteAsync(serverName, false, reason, state.NotMeasured(HourClock(now), reason, standing: false), ct).ConfigureAwait(false);
            }

            sample = sample with { NowUtc = HourClock(sample.NowUtc) };
            if (OwnImpactMath.StandingReason(sample.EngineEdition, sample.Major, sample.CanRead) is { } standing)
            {
                CloseHeld(serverName);
                _nextAttemptUtc[serverName] = now + RetryAfterStandingReason;
                NoteFailure(serverName, standing, null);
                return await WriteAsync(serverName, false, standing, state.NotMeasured(sample.NowUtc, standing, standing: true), ct).ConfigureAwait(false);
            }
            _nextAttemptUtc.TryRemove(serverName, out _);
            NoteRecovered(serverName);

            if (state.StatementsDue(sample.NowUtc))
            {
                var handles = state.SeenHandles();
                IReadOnlyList<OwnImpactStatRow> rows = Array.Empty<OwnImpactStatRow>();
                try
                {
                    if (handles.Count > 0)
                        rows = StatementsForTests is { } seam
                            ? await seam(serverName, handles, ct).ConfigureAwait(false)
                            : await ReadStatementsAsync(held, handles, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
                catch (Exception ex)
                {
                    // The plan-cache read only names the top three; the sample itself still counts.
                    _logger.LogDebug(ex, "Own impact statement read failed for {Server}", serverName);
                }
                state.Statements(handles, rows, sample.NowUtc);
            }

            return await WriteAsync(serverName, true, null, state.Good(sample), ct).ConfigureAwait(false);
        }

        /// <summary>Writes the hours this attempt closed, in hour order. C2-04: the governor judges each row FIRST and the row is
        /// stored with the state it returns (state_after), so both hosts read the state from the store. Test:
        /// OwnImpactCollectorTests.C2_04_the_collector_stores_the_governors_state_after.</summary>
        private async Task<OwnImpactOutcome> WriteAsync(string server, bool good, string? reason, IReadOnlyList<OwnImpactHourRow> closed, CancellationToken ct)
        {
            if (closed.Count > 0)
            {
                if (_governor is { } governor)
                    closed = closed.Select(row => row with { StateAfter = governor.Decide(server, row) }).ToList();
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try { foreach (var row in closed) _history.WriteOwnImpactHour(row); }
                finally { _writeLock.Release(); }
            }
            return new OwnImpactOutcome(server, true, good, reason, closed);
        }

        /// <summary>I3, C2-08: the sampler's connection string: the record's own (credentials, encryption) for ONE server in
        /// master, named SQLTriage-OwnImpact, NOT pooled, Connect Timeout 5.</summary>
        internal static string ConnectionStringFor(ServerConnection connection, string serverName) =>
            new SqlConnectionStringBuilder(connection.GetConnectionString(serverName, "master"))
            {
                ApplicationName = OwnImpactSql.ApplicationName,
                Pooling = false,
                ConnectTimeout = TimeoutSeconds,
            }.ConnectionString;

        /// <summary>The server's held connection: the open one, else a new one opened through <see cref="OpenForTests"/> when a
        /// test set it, else <see cref="OpenSqlAsync"/> (GR-2, S8c: the ONE place a held connection is opened).</summary>
        private async Task<DbConnection> HeldAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            if (_held.TryGetValue(serverName, out var held) && held.State == ConnectionState.Open) return held;
            CloseHeld(serverName);
            var opened = OpenForTests is { } open
                ? await open(connection, serverName, ct).ConfigureAwait(false)
                : await OpenSqlAsync(connection, serverName, ct).ConfigureAwait(false);
            _held[serverName] = opened;
            return opened;
        }

        /// <summary>Production's open: the sampler's own connection string (<see cref="ConnectionStringFor"/>), opened.</summary>
        private static async Task<DbConnection> OpenSqlAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var sql = new SqlConnection(ConnectionStringFor(connection, serverName));
            try { await sql.OpenAsync(ct).ConfigureAwait(false); }
            catch { sql.Dispose(); throw; }
            return sql;
        }

        /// <summary>The sample batch (one round trip) on the held connection: <see cref="SqlSessionSafety.DefaultPrefix"/> then
        /// <see cref="OwnImpactSql.Sample"/>, which runs <see cref="OwnImpactSql.SampleSets"/> (the parameter @sets) only on a
        /// server that can be measured.</summary>
        private static async Task<OwnImpactSample> ReadSampleAsync(DbConnection held, CancellationToken ct)
        {
            var sql = (SqlConnection)held;
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + OwnImpactSql.Sample;
            cmd.CommandTimeout = TimeoutSeconds;
            cmd.Parameters.Add("@sets", SqlDbType.NVarChar, -1).Value = OwnImpactSql.SampleSets;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapSampleAsync(r, ct).ConfigureAwait(false);
        }

        /// <summary>The statement-stats read (C2-06, C2-07) on the same held connection: varbinary(64) parameters, never a
        /// handle written into the text, padded with NULL fillers to the next power of two (SB-9, OwnImpactSql.PaddedHandles).</summary>
        private static async Task<IReadOnlyList<OwnImpactStatRow>> ReadStatementsAsync(DbConnection held, IReadOnlyList<byte[]> handles, CancellationToken ct)
        {
            if (held.State != ConnectionState.Open) return Array.Empty<OwnImpactStatRow>();
            var sql = (SqlConnection)held;
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + OwnImpactSql.StatementStatsFor(handles.Count);
            cmd.CommandTimeout = TimeoutSeconds;
            var padded = OwnImpactSql.PaddedHandles(handles);
            for (var i = 0; i < padded.Count; i++)
                cmd.Parameters.Add("@h" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), SqlDbType.VarBinary, 64).Value = (object?)padded[i] ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapStatementsAsync(r, ct).ConfigureAwait(false);
        }

        private static long? NLong(DbDataReader r, int i) =>
            r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

        private static int? NInt(DbDataReader r, int i) =>
            r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The sample batch's result sets as an <see cref="OwnImpactSample"/>: set 1 always; sets 2-4 when the batch
        /// ran them (set 2's fourth column is the CPU count, SB-11). Test: OwnImpactCollectorTests.The_sample_reader_maps_set_1_alone_and_all_four_sets.</summary>
        internal static async Task<OwnImpactSample> MapSampleAsync(DbDataReader r, CancellationToken ct)
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("the sample batch returned no first row");
            var ee = NInt(r, 0);
            var major = NInt(r, 1);
            var now = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
            var canRead = NInt(r, 3) == 1;
            if (!await r.NextResultAsync(ct).ConfigureAwait(false))
                return new OwnImpactSample(ee, major, now, canRead, false, null, null, null, Array.Empty<OwnImpactSessionRow>(), Array.Empty<OwnImpactRequestRow>());

            long? sched = null, process = null;
            DateTime? start = null;
            int? cpuCount = null;
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                sched = NLong(r, 0);
                process = NLong(r, 1);
                start = r.IsDBNull(2) ? null : r.GetDateTime(2);
                cpuCount = NInt(r, 3);   // SB-11: sys.dm_os_sys_info.cpu_count
            }
            var sessions = new List<OwnImpactSessionRow>();
            if (await r.NextResultAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    sessions.Add(new OwnImpactSessionRow(
                        Convert.ToInt32(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), r.GetDateTime(1),
                        r.IsDBNull(2) ? null : r.GetString(2), NInt(r, 3), r.IsDBNull(4) ? null : r.GetString(4),
                        NLong(r, 5) ?? 0, NLong(r, 6) ?? 0, NLong(r, 7) ?? 0, NLong(r, 8) ?? 0, NLong(r, 9),
                        r.IsDBNull(10) ? null : (byte[])r.GetValue(10)));
            var requests = new List<OwnImpactRequestRow>();
            if (await r.NextResultAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    requests.Add(new OwnImpactRequestRow(
                        Convert.ToInt32(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                        r.IsDBNull(1) ? null : (byte[])r.GetValue(1), NInt(r, 2) ?? 0, NInt(r, 3) ?? -1, NLong(r, 4) ?? 0));
            return new OwnImpactSample(ee, major, now, canRead, true, sched, process, start, sessions, requests, cpuCount);
        }

        /// <summary>The statement-stats rows as <see cref="OwnImpactStatRow"/>s.</summary>
        internal static async Task<IReadOnlyList<OwnImpactStatRow>> MapStatementsAsync(DbDataReader r, CancellationToken ct)
        {
            var rows = new List<OwnImpactStatRow>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new OwnImpactStatRow((byte[])r.GetValue(0), NInt(r, 1) ?? 0, NInt(r, 2) ?? -1, r.GetDateTime(3),
                    NLong(r, 4) ?? 0, NLong(r, 5) ?? 0, NLong(r, 6) ?? 0, NLong(r, 7) ?? 0,
                    r.IsDBNull(8) ? null : (byte[])r.GetValue(8), r.IsDBNull(9) ? null : r.GetString(9)));
            return rows;
        }

        private void CloseHeld(string serverName)
        {
            if (_held.TryRemove(serverName, out var sql))
                try { sql.Dispose(); } catch { /* best effort */ }
        }

        private void CloseAllHeld()
        {
            foreach (var server in _held.Keys.ToList()) CloseHeld(server);
        }

        /// <summary>C2-19: close every held connection and drop every server's state and retry time.</summary>
        private void StandDown()
        {
            if (_governor is { } governor) governor.MeasuresHere = false;   // RB1-4 / S17c: the governor follows the store
            CloseAllHeld();
            _states.Clear();
            _nextAttemptUtc.Clear();
        }

        /// <summary>E1: one Warning when a server starts failing or fails for a new reason; silent while it keeps failing the
        /// same way.</summary>
        private void NoteFailure(string server, string reason, Exception? ex)
        {
            var previous = _lastFailure.TryGetValue(server, out var p) ? p : null;
            _lastFailure[server] = reason;
            if (previous == reason) return;
            _logger.LogWarning(ex, "Own impact cannot be measured on {Server} ({Reason}); its hours say not measured until a sample works", server, reason);
        }

        /// <summary>E1: one Information line when a server that was failing answers again.</summary>
        private void NoteRecovered(string server)
        {
            if (_lastFailure.TryRemove(server, out var reason))
                _logger.LogInformation("Own impact measures {Server} again (it was failing: {Reason})", server, reason);
        }

        public void Dispose()
        {
            Stop();
            try { if (_loopTask?.Wait(TimeSpan.FromSeconds(5)) == false) _logger.LogWarning("The own impact collector loop did not stop within 5 seconds of Dispose"); } catch { /* best effort */ }
            CloseAllHeld();   // a sample in flight at Stop may have opened one after it
            _cts.Dispose();
            _throttle.Dispose();
            _writeLock.Dispose();
        }
    }
}
