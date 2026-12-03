/* In the name of God, the Merciful, the Compassionate */

// Lane resource-history-capture (2026-11-20; meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step1-resource-history-capture.md).
// Stores each monitored server's CPU (SQL Server against the whole machine) per minute while nobody is looking, from SQL
// Server's own per-minute records (sys.dm_os_ring_buffers, RING_BUFFER_SCHEDULER_MONITOR, about 256 minutes deep), read
// ONCE AN HOUR by default.
// Lane live-timeline-drive-capture-4c (step 4c, 2026-12-03; meta evidence/live-sessions-timeline-2026-11-19/
// BRIEF-step4c-live-timeline-drive-capture.md with its two critic rulings): and each server's DRIVE ACTIVITY (per volume: reads,
// writes, bytes and stall ms between two reads), read EVERY 5 MINUTES by default. ONE loop: its tick is the drive period;
// the CPU read runs on the tick when it is due (CpuDue, from the stored time of the last CPU batch that answered).
// The store, its rollups and its purge live in HistoricalPerformanceService (governance-history.db).
//
// INVARIANTS (brief section 2):
//  R4  one round trip per server per read, starting with SqlSessionSafety.DefaultPrefix; the record comes back as text and
//      is shredded in the app (CpuRingRecord); no XML method runs on the monitored server. Step 4c: the drive read is its
//      own round trip with the same prefix and the same 30 s timeout (I5), sent FIRST in a server's tick.
//  R5  gated exactly as HealthMetricsCollectorService: MayRunNow first, then HostRole.StampLiveTick. Guards, by real name:
//      CommunityBackgroundQueryCensusTests.Gated, DesktopDefersCensusTests (HostRole.TwinSet), CommunityCollectorsOffTests.
//      Every method that reaches a server stays under CollectAllAsync's call tree.
//  R6  no collector state in memory: what was last stored (the newest second and the ring mark, cpu_ring_mark; step 4c:
//      each file's counter baseline, the folder-to-volume map, the volume cursor and the last CPU read time) is read
//      from the store, the baselines inside each write's own transaction, so a deferred desktop, a resumed one and the
//      Windows service never write one record twice or lose one. The only memory is the last failure per server and read,
//      which decides when a log line is written (E1), never what is stored.
//  I1  could not read is never zero: a refused, failed or partial drive read writes no row for what it could not read.
//  The cadences: [CollectorCadence] below, guarded by CollectorCadenceCensusTests (MeasuredRows holds the measured rows)
//  and CollectionReportTests; CollectorCadenceDefaultsTests pins the K rows.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>The server's answer to one CPU history read: its UTC clock, its ms_ticks, whether it is Linux, the SQL Server
    /// run (sqlserver_start_time|sqlserver_start_time_ms_ticks; null when NULL or empty, C16), and the ring rows (timestamp,
    /// record text), all from ONE batch (C5).</summary>
    internal sealed record CpuRingBatch(DateTime UtcNow, long MsTicks, bool IsLinux, string? RunId, IReadOnlyList<(long Timestamp, string? Record)> Rows);

    /// <summary>What one server's read did (the live tests and the E1 log decision read it).</summary>
    internal sealed record CpuReadOutcome(string Server, int Records, int Skipped, int Written, bool StoreFailed, string? Failure);

    /// <summary>Step 4c: what one server's drive read did. <see cref="ServerUtc"/> is the batch's own clock, null when the
    /// batch threw (then <see cref="Failure"/> says why and nothing was stored). Rows: raw rows written, one per volume.</summary>
    internal sealed record DriveReadOutcome(string Server, DateTime? ServerUtc, int Rows, int Unplaced, bool Restarted, bool StoreFailed, string? Failure);

    // Measured 2026-11-20 on `.`, OLD2017 and NEW2022 (lane resource-history-capture, acceptance 4; meta
    // evidence/live-sessions-timeline-2026-11-19): see CollectorCadenceCensusTests.MeasuredRows["CPU history"].
    // Step 4c: the drive read, measured 2026-12-03 on NEW2022: see CollectorCadenceCensusTests.MeasuredRows["Drive activity"].
    [CollectorCadence("CPU history", CostClass.Light, "ResourceHistory:CpuReadMinutes", DefaultCpuReadMinutes, CadenceUnit.Minutes,
        ConfiguredReader = nameof(ConfiguredCpuReadInterval), EffectiveMember = nameof(CpuReadInterval),
        Note = "Measured on three test servers: about 5 ms CPU, 0 reads and about 5 ms a run. SQL Server keeps about 4 hours of per-minute CPU, so an hourly read loses none.")]
    [CollectorCadence("Drive activity", CostClass.Light, "ResourceHistory:DriveSampleMinutes", DefaultDriveSampleMinutes, CadenceUnit.Minutes,
        ConfiguredReader = nameof(ConfiguredDriveSampleInterval), EffectiveMember = nameof(LiveTickInterval),
        Note = "Measured on one test server (NEW2022, 45 database files in 3 folders): about 23 ms CPU, 2,400 reads and 24 ms a run. A read makes at most 8 drive lookups; the cost with all 8 was not reached on that server.")]
    public sealed class ResourceHistoryCollectorService : IDisposable, IDeferrableEngine
    {
        /// <summary>ResourceHistory:CpuReadMinutes' default: one read an hour (SQL Server keeps 256 minutes). A value under
        /// <see cref="CpuReadFloorMinutes"/>, or not a number, reads as this (K1, K2).</summary>
        internal const int DefaultCpuReadMinutes = 60;

        /// <summary>The least period ResourceHistory:CpuReadMinutes may set.</summary>
        internal const int CpuReadFloorMinutes = 5;

        /// <summary>The most: the ring holds 256 minutes, so a longer period would lose records (K3).</summary>
        internal const int CpuReadCeilingMinutes = 240;

        /// <summary>Step 4c: ResourceHistory:DriveSampleMinutes' default: one drive read every 5 minutes. A value under
        /// <see cref="DriveSampleFloorMinutes"/>, or not a number, reads as this (row S19).</summary>
        internal const int DefaultDriveSampleMinutes = 5;

        /// <summary>The least period ResourceHistory:DriveSampleMinutes may set: the default itself, so no setting reads more often than the
        /// measured 5-minute cadence (design rulings S6 and C2-14: the floor stays 5 until the orchestrator rules it from the
        /// measured cost; lane live-timeline-drive-capture-4c measured 23 ms CPU a read on NEW2022 below the 8-call cap).</summary>
        internal const int DriveSampleFloorMinutes = 5;

        /// <summary>The most ResourceHistory:DriveSampleMinutes may set: one read an hour, one point in every hourly bucket.</summary>
        internal const int DriveSampleCeilingMinutes = 60;

        /// <summary>Step 4c (design ruling C2-9): how far back a CPU read still finds every record. The ring holds about
        /// 256 minutes; a CPU read is never left later than this (K3).</summary>
        internal static readonly TimeSpan CpuRingReach = TimeSpan.FromMinutes(250);

        /// <summary>Step 4c (R4): timer jitter allowed before a CPU read counts as due.</summary>
        internal static readonly TimeSpan CpuDueSlack = TimeSpan.FromSeconds(30);

        /// <summary>S1: the first read runs this long after Start, so a process that lives under one period still collects.</summary>
        internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

        /// <summary>The batch after the prefix (R4): the server's clock, ms_ticks, platform and run (the ring mark's key,
        /// C13 to C17), then the ring records as text.</summary>
        internal const string CpuBatchSql =
            "SELECT SYSUTCDATETIME(), ms_ticks, CASE WHEN @@VERSION LIKE N'%Linux%' THEN 1 ELSE 0 END, "
            + SqlServerRun.IdSql + " "
            + "FROM sys.dm_os_sys_info;\n"
            + "SELECT [timestamp], CONVERT(nvarchar(max), record) FROM sys.dm_os_ring_buffers "
            + "WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%';";

        private const int MaxConcurrentReads = 7;

        /// <summary>The reads a failure is remembered for, per server (design ruling C2-18): a failing drive read beside a
        /// working CPU read must not log on every tick.</summary>
        private const string CpuRead = "cpu", DriveIoRead = "drive-io", DriveVolumeRead = "drive-volume", DriveGap = "drive-gap";

        private readonly ILogger<ResourceHistoryCollectorService> _logger;
        private readonly ServerConnectionManager _connections;
        private readonly HistoricalPerformanceService _history;
        private readonly AlertDefinitionService? _alertDefinitions;
        private readonly TimeSpan _period;      // the loop's tick: the drive period
        private readonly TimeSpan _cpuPeriod;   // ResourceHistory:CpuReadMinutes as configured
        private readonly SemaphoreSlim _throttle = new(MaxConcurrentReads, MaxConcurrentReads);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<(string Server, string Read), string> _lastFailure = new(FailureKeys.Instance);

        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;
        private bool _isRunning;

        public ResourceHistoryCollectorService(
            ILogger<ResourceHistoryCollectorService> logger,
            ServerConnectionManager connections,
            HistoricalPerformanceService history,
            IConfiguration? configuration = null,
            AlertDefinitionService? alertDefinitions = null)
        {
            _logger = logger;
            _connections = connections;
            _history = history;
            _alertDefinitions = alertDefinitions;
            _period = ConfiguredDriveSampleInterval(configuration);
            _cpuPeriod = ConfiguredCpuReadInterval(configuration);
        }

        private sealed class FailureKeys : IEqualityComparer<(string Server, string Read)>
        {
            public static readonly FailureKeys Instance = new();
            public bool Equals((string Server, string Read) x, (string Server, string Read) y) =>
                string.Equals(x.Server, y.Server, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Read, y.Read, StringComparison.Ordinal);
            public int GetHashCode((string Server, string Read) k) =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Server), StringComparer.Ordinal.GetHashCode(k.Read));
        }

        /// <summary>ResourceHistory:CpuReadMinutes as this collector runs it: absent, empty, not a number or under 5 reads as
        /// 60; over 240 reads as 240 (K1-K3). The constructor and the collection report read it here. The read itself runs on
        /// the drive tick: see <see cref="CpuReadInterval"/>.</summary>
        internal static TimeSpan ConfiguredCpuReadInterval(IConfiguration? configuration)
        {
            var minutes = ConfigInt.Read(configuration, "ResourceHistory:CpuReadMinutes", DefaultCpuReadMinutes);
            if (minutes < CpuReadFloorMinutes) minutes = DefaultCpuReadMinutes;
            if (minutes > CpuReadCeilingMinutes) minutes = CpuReadCeilingMinutes;
            return TimeSpan.FromMinutes(minutes);
        }

        /// <summary>Step 4c, row S19: ResourceHistory:DriveSampleMinutes as this collector runs it: absent, empty, not a
        /// number or under <see cref="DriveSampleFloorMinutes"/> reads as 5; over 60 reads as 60. The constructor and the
        /// collection report read it here.</summary>
        internal static TimeSpan ConfiguredDriveSampleInterval(IConfiguration? configuration)
        {
            var minutes = ConfigInt.Read(configuration, "ResourceHistory:DriveSampleMinutes", DefaultDriveSampleMinutes);
            if (minutes < DriveSampleFloorMinutes) minutes = DefaultDriveSampleMinutes;
            if (minutes > DriveSampleCeilingMinutes) minutes = DriveSampleCeilingMinutes;
            return TimeSpan.FromMinutes(minutes);
        }

        /// <summary>
        /// Step 4c (design ruling C2-9), THE one rule of how many ticks lie between two CPU reads: the CPU period rounded
        /// UP to whole ticks, never past the ring's reach (250 minutes), never under one tick:
        /// max(1, min(ceil(cpuPeriod / tick), floor(250 min / tick))). Rows S20 (CollectorCadenceDefaultsTests).
        /// </summary>
        internal static int CpuTicksPerRead(TimeSpan cpuPeriod, TimeSpan tick)
        {
            if (tick <= TimeSpan.Zero) return 1;
            var wanted = (long)Math.Ceiling(cpuPeriod.TotalSeconds / tick.TotalSeconds);
            var reach = (long)Math.Floor(CpuRingReach.TotalSeconds / tick.TotalSeconds);
            return (int)Math.Max(1, Math.Min(wanted, reach));
        }

        /// <summary>
        /// Step 4c (R4, C2-9): whether the CPU read is due on this tick. <paramref name="lastRead"/> is when the last CPU
        /// batch ANSWERED (the server's clock, from the store; the app's clock on a tick whose drive batch threw, C2-21):
        /// due when there is none, when it is at least <paramref name="cpuReadInterval"/> minus 30 s old, when waiting one
        /// more tick would leave it past the ring's reach, or when it lies in the future (a clock that went back must not
        /// stall the read; the store's ring mark keeps a record from being written twice).
        /// </summary>
        internal static bool CpuDue(DateTime? lastRead, DateTime now, TimeSpan cpuReadInterval, TimeSpan tick)
        {
            if (lastRead is not { } last) return true;
            var age = now - last;
            return age < TimeSpan.Zero || age >= cpuReadInterval - CpuDueSlack || age + tick > CpuRingReach;
        }

        // INV-N1: off in a community build until "Watch my servers and pop up alerts" is on, re-read on every tick.
        /// <summary>Test seam (the house pattern): production never sets it.</summary>
        internal bool? CommunityBuildForTests { get; set; }
        private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

        /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
        internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

        /// <summary>Nothing to do (R6): what was last stored is read from the store on every write.
        /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
        public void OnDeferred() { /* nothing to do: R6 */ }

        /// <inheritdoc cref="OnDeferred"/>
        public void OnResumed() { /* nothing to do: R6 */ }

        /// <summary>This engine's own base tick (IDeferrableEngine.LiveTickInterval): the DRIVE period since step 4c (the
        /// loop's one timer). The "Drive activity" cadence's running value.</summary>
        public TimeSpan LiveTickInterval => _period;

        /// <summary>The "CPU history" cadence's running value: the configured CPU period as the loop can run it, a whole
        /// number of ticks (<see cref="CpuTicksPerRead"/>).</summary>
        public TimeSpan CpuReadInterval => TimeSpan.FromTicks(_period.Ticks * CpuTicksPerRead(_cpuPeriod, _period));

        /// <summary>Test seams: the start delay, the servers a run walks, the batches a server returns (the drive seam's int
        /// is the @vol_skip sent) and the app's clock. Production never sets them.</summary>
        internal TimeSpan? StartDelayForTests { get; set; }
        internal Func<IEnumerable<(ServerConnection Conn, string Server)>>? ServersForTests { get; set; }
        internal Func<ServerConnection, string, CancellationToken, Task<CpuRingBatch>>? ReadBatchForTests { get; set; }
        internal Func<ServerConnection, string, int, CancellationToken, Task<DriveBatch>>? ReadDriveBatchForTests { get; set; }
        internal Func<DateTime>? AppUtcNowForTests { get; set; }
        private DateTime AppUtcNow() => AppUtcNowForTests?.Invoke() ?? DateTime.UtcNow;

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            _logger.LogInformation("CPU and drive history collector started (drive activity every {DriveMinutes} min, CPU every {CpuMinutes} min, the first read in {Delay} min)",
                (int)_period.TotalMinutes, (int)CpuReadInterval.TotalMinutes, (int)(StartDelayForTests ?? StartDelay).TotalMinutes);
            AlertEngineGate.AnnounceIfClosed(_logger, "CPU history collector", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));
        }

        public void Stop()
        {
            _isRunning = false;
            _cts.Cancel();
            _logger.LogInformation("CPU and drive history collector stopped");
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                // S1: the start read, about 2 minutes in, so a process that lives under one period still collects.
                await Task.Delay(StartDelayForTests ?? StartDelay, ct).ConfigureAwait(false);
                try { await CollectAllAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); if (ct.IsCancellationRequested) return; }
                catch (Exception ex) { _logger.LogError(ex, "The first resource history read failed"); }

                using var timer = new PeriodicTimer(_period);
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    try { await CollectAllAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); if (ct.IsCancellationRequested) break; }
                    catch (Exception ex) { _logger.LogError(ex, "A resource history read failed"); }
                }
            }
            catch (OperationCanceledException) { /* stopped */ }
        }

        /// <summary>
        /// One run across every enabled server, bounded to <see cref="MaxConcurrentReads"/> reads at once. A server that
        /// does not answer affects no other server (E1). The gate is the FIRST act (R5, INV-N1). Step 4c (row S25): the
        /// live tick is stamped again as the LAST statement of this body, so after a run longer than three ticks a deferred
        /// desktop measures the collector's age from the run's END (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate
        /// needs both stamps in THIS body, after the gate).
        /// </summary>
        internal async Task CollectAllAsync(CancellationToken ct)
        {
            if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on; deferred while the service runs it
            HostRole.StampLiveTick(this);   // S2-1 (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
            var tasks = new List<Task>();
            foreach (var (conn, server) in Servers())
            {
                if (ct.IsCancellationRequested) break;
                tasks.Add(CollectThrottledAsync(conn, server, ct));
            }
            if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
            HostRole.StampLiveTick(this);   // S25: the run's end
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

        private async Task CollectThrottledAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            await _throttle.WaitAsync(ct).ConfigureAwait(false);
            try { await CollectServerTickAsync(connection, serverName, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "Resource history read failed for {Server}", serverName); }
            finally { _throttle.Release(); }
        }

        /// <summary>
        /// Step 4c (design ruling C2-5): one server's tick. (1) The stored state (the volume cursor, the last CPU read
        /// time), read BEFORE the batches because the cursor is a parameter of the drive batch (C2-2). (2) The drive batch;
        /// its server clock is "now". (3) The CPU batch when due (<see cref="CpuDue"/>), judged on the server's clock, or on
        /// the app's clock against the app-clock stamp when the drive batch threw (row S20f). A tick where the CPU read is
        /// not due sends ONE batch (S30); one where it is due sends two, the drive batch first (S31).
        /// </summary>
        internal async Task CollectServerTickAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            var state = _history.ReadDriveServerState(serverName);
            var drive = await CollectDriveAsync(connection, serverName, state.VolSkip, ct).ConfigureAwait(false);
            var due = drive.ServerUtc is { } now
                ? CpuDue(state.CpuReadUtc, now, CpuReadInterval, _period)
                : CpuDue(state.CpuReadAppUtc, AppUtcNow(), CpuReadInterval, _period);
            if (due) await CollectServerAsync(connection, serverName, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Step 4c: one server's drive read: the batch (one round trip, <paramref name="volSkip"/> bound as @vol_skip, the cap
        /// <see cref="LiveTileMath.VolCallsMax"/> as @vol_max) and the store write (baselines, map, rows and rollups in ONE
        /// transaction, HistoricalPerformanceService.WriteDriveSample, with 3 x the period as the longest span one row may
        /// cover). A batch that threw stores nothing (I1, row S14e). Each kind of failure logs once per CHANGE of state, by
        /// (server, read): drive-io (the batch threw, or io_status is not 1), drive-volume (vol_status 2 or 4, or files that
        /// could not be placed for a named reason), drive-gap (one Information line when the span was over the limit and the
        /// baselines restarted, S16b).
        /// </summary>
        internal async Task<DriveReadOutcome> CollectDriveAsync(ServerConnection connection, string serverName, int volSkip, CancellationToken ct)
        {
            DriveBatch batch;
            try
            {
                batch = ReadDriveBatchForTests is { } seam
                    ? await seam(connection, serverName, volSkip, ct).ConfigureAwait(false)
                    : await ReadDriveBatchAsync(connection, serverName, volSkip, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
            catch (Exception ex)
            {
                var reason = ex is SqlException sql ? $"SQL error {sql.Number}" : ex.GetType().Name;
                NoteFailure(serverName, DriveIoRead, reason, ex);
                return new DriveReadOutcome(serverName, null, 0, 0, false, false, reason);
            }

            if (batch.IoStatus == LiveTileReadStatus.Read) NoteRecovered(serverName, DriveIoRead);
            else NoteFailure(serverName, DriveIoRead, StatusReason(batch.IoStatus, batch.IoError), null);

            var limit = 3 * _period.TotalSeconds;
            DriveWriteResult written;
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { written = _history.WriteDriveSample(serverName, batch, volSkip, limit); }
            finally { _writeLock.Release(); }

            var volReason = batch.VolStatus != LiveTileReadStatus.Read ? StatusReason(batch.VolStatus, batch.VolError)
                : written.Unplaced > 0 && batch.IoMode == 2 ? "needs VIEW ANY DATABASE"
                : written.NoVolume > 0 ? "a folder's drive could not be read"
                : null;
            if (volReason == null) NoteRecovered(serverName, DriveVolumeRead);
            else NoteFailure(serverName, DriveVolumeRead, volReason, null);

            if (written.GapSeconds is { } gap)
            {
                if (_lastFailure.TryAdd((serverName, DriveGap), "gap"))
                    _logger.LogInformation("Drive history for {Server} restarted: {Seconds} s since the last read, over the {Limit} s limit",
                        serverName, (long)gap, (long)limit);
            }
            else if (written.Rows > 0) _lastFailure.TryRemove((serverName, DriveGap), out _);

            return new DriveReadOutcome(serverName, batch.UtcNow, written.Rows, written.Unplaced, written.Restarted, written.Failed, null);
        }

        /// <summary>The reason text of a drive read's status that is not Read (C2-18): "not permitted", or the SQL error number.</summary>
        private static string StatusReason(LiveTileReadStatus status, int? error) =>
            status == LiveTileReadStatus.NotPermitted ? "not permitted"
            : error is { } n ? $"SQL error {n}"
            : "not read";

        /// <summary>
        /// One server's CPU read: the batch (one round trip, R4), the app-side shred, and the store write (the 30 s rule and
        /// the rollup in ONE transaction, HistoricalPerformanceService.WriteCpuSamples). A refused or failed batch stores
        /// nothing and logs once per CHANGE of state (E1); a store failure stores nothing and the next read retries (E2).
        /// Step 4c (C1-5): a batch that ANSWERED records its time (HistoricalPerformanceService.NoteCpuRead), new samples or
        /// none, so the next CPU read is one period later; a batch that failed records nothing and is retried on the next tick.
        /// </summary>
        internal async Task<CpuReadOutcome> CollectServerAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            CpuRingBatch batch;
            try
            {
                batch = ReadBatchForTests is { } seam
                    ? await seam(connection, serverName, ct).ConfigureAwait(false)
                    : await ReadBatchAsync(connection, serverName, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
            catch (Exception ex)
            {
                var reason = ex is SqlException sql ? $"SQL error {sql.Number}" : ex.GetType().Name;
                NoteFailure(serverName, CpuRead, reason, ex);
                return new CpuReadOutcome(serverName, 0, 0, 0, false, reason);
            }
            NoteRecovered(serverName, CpuRead);

            var shred = CpuRingRecord.Shred(batch.UtcNow, batch.MsTicks, batch.IsLinux, batch.Rows);
            if (shred.Skipped > 0)
                _logger.LogDebug("CPU history: {Server} sent {Skipped} ring record(s) that could not be read; skipped", serverName, shred.Skipped);

            CpuWriteResult? written = null;
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _history.NoteCpuRead(serverName, batch.UtcNow, AppUtcNow());
                if (shred.Samples.Count > 0) written = _history.WriteCpuSamples(serverName, shred.Samples, batch.RunId);
            }
            finally { _writeLock.Release(); }
            if (written == null)
                return new CpuReadOutcome(serverName, batch.Rows.Count, shred.Skipped, 0, false, null);   // C3: normal, no line
            return new CpuReadOutcome(serverName, batch.Rows.Count, shred.Skipped, written.Written, written.Failed, null);
        }

        /// <summary>The one round trip (R4): <see cref="SqlSessionSafety.DefaultPrefix"/> then <see cref="CpuBatchSql"/>.</summary>
        private static async Task<CpuRingBatch> ReadBatchAsync(ServerConnection connection, string serverName, CancellationToken ct)
        {
            await using var sql = new SqlConnection(connection.GetConnectionString(serverName, "master"));
            await sql.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + CpuBatchSql;
            cmd.CommandTimeout = 30;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapBatchAsync(r, ct).ConfigureAwait(false);
        }

        /// <summary>Step 4c, the drive read's one round trip (I5): <see cref="SqlSessionSafety.DefaultPrefix"/> then
        /// <see cref="DriveReadSql.DriveBatchSql"/>, with its two parameters.</summary>
        private static async Task<DriveBatch> ReadDriveBatchAsync(ServerConnection connection, string serverName, int volSkip, CancellationToken ct)
        {
            await using var sql = new SqlConnection(connection.GetConnectionString(serverName, "master"));
            await sql.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + DriveReadSql.DriveBatchSql;
            cmd.CommandTimeout = 30;
            cmd.Parameters.Add("@vol_skip", SqlDbType.Int).Value = volSkip;
            cmd.Parameters.Add("@vol_max", SqlDbType.Int).Value = LiveTileMath.VolCallsMax;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await DriveReadSql.MapDriveBatchAsync(r, ct).ConfigureAwait(false);
        }

        /// <summary>The batch's two result sets as a <see cref="CpuRingBatch"/>: the server's OWN clock, ms_ticks, Linux flag
        /// and run id from statement 1 (C5; never the app's clock), then the ring rows. Test:
        /// ResourceHistoryCollectorTests.The_batch_reader_keeps_the_servers_clock_ticks_platform_and_run_id.</summary>
        internal static async Task<CpuRingBatch> MapBatchAsync(DbDataReader r, CancellationToken ct)
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("sys.dm_os_sys_info returned no row");
            var utcNow = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
            var msTicks = Convert.ToInt64(r.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
            var isLinux = Convert.ToInt32(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture) == 1;
            var runId = r.IsDBNull(3) ? null : r.GetString(3);
            if (string.IsNullOrEmpty(runId)) runId = null;
            var rows = new List<(long, string?)>();
            if (await r.NextResultAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    rows.Add((Convert.ToInt64(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), r.IsDBNull(1) ? null : r.GetString(1)));
            return new CpuRingBatch(utcNow, msTicks, isLinux, runId, rows);
        }

        /// <summary>E1: one Warning when a server's read starts failing or fails for a new reason; silent while it keeps
        /// failing the same way. Keyed by (server, read) since step 4c (C2-18).</summary>
        private void NoteFailure(string server, string read, string reason, Exception? ex)
        {
            var key = (server, read);
            var previous = _lastFailure.TryGetValue(key, out var p) ? p : null;
            _lastFailure[key] = reason;
            if (previous == reason) return;
            if (read == CpuRead)
                _logger.LogWarning(ex, "CPU history cannot read {Server} ({Reason}); its CPU history has a gap until a read works", server, reason);
            else
                _logger.LogWarning(ex, "Drive history cannot read {Server} ({Reason}); its drive history has a gap until a read works", server, reason);
        }

        /// <summary>E1: one Information line when a server's read that was failing works again.</summary>
        private void NoteRecovered(string server, string read)
        {
            if (!_lastFailure.TryRemove((server, read), out var reason)) return;
            if (read == CpuRead)
                _logger.LogInformation("CPU history reads {Server} again (it was failing: {Reason})", server, reason);
            else
                _logger.LogInformation("Drive history reads {Server} again", server);
        }

        public void Dispose()
        {
            Stop();
            try { if (_loopTask?.Wait(TimeSpan.FromSeconds(5)) == false) _logger.LogWarning("The CPU and drive history collector loop did not stop within 5 seconds of Dispose"); } catch { /* best effort */ }
            _cts.Dispose();
            _throttle.Dispose();
            _writeLock.Dispose();
        }
    }
}
