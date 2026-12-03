/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

/// <summary>
/// D3 small build — captures statement-grain snapshots of sys.dm_exec_query_stats
/// into a local SQLite cache so the /code-hotspots page can render deltas
/// ("what executed in the last hour") instead of cumulative-since-plan-cache.
///
/// This slice ships ONLY the snapshot writer + schema. The timer, retention
/// prune, delta math, and UI toggle land in the big build after the writer is
/// verified end-to-end via the DevBridge hand-trigger endpoint.
///
/// Mirrors WaitStatsHistoryService for cipher/journal pragmas + write-lock
/// pattern (see Data/Services/WaitStatsHistoryService.cs).
/// </summary>
// Measured 2026-11-17 on the default instance `.` (meta evidence/service-heavy-collectors-cadence-and-history-size-2026-11-17):
// 16 ms CPU and 192 reads a capture.
[CollectorCadence("Code Hotspots capture", CostClass.Light, "CodeHotspots:CaptureIntervalMinutes", DefaultCaptureIntervalMinutes, CadenceUnit.Minutes,
    ConfiguredReader = nameof(ConfiguredCaptureInterval),
    Note = "Measured on a test server: 16 ms CPU and 192 reads a capture. Snapshots are kept for CodeHotspots:RetentionHours; the Delta needs two.")]
public sealed class CodeHotspotsCacheService : IDisposable, IDeferrableEngine
{
    /// <summary>C2 (Adrian 2026-11-17, "Stricter"): CodeHotspots:CaptureIntervalMinutes' default, 12 h (was 5 min). A value
    /// of 0 or less, or not a number, reads as this.</summary>
    internal const int DefaultCaptureIntervalMinutes = 720;

    /// <summary>C2r: CodeHotspots:RetentionHours' default, 36 h (was 24), so the two newest 12-hour snapshots stay inside
    /// it. A value of 0 or less, or not a number, reads as this.</summary>
    internal const int DefaultRetentionHours = 36;

    private readonly ILogger<CodeHotspotsCacheService> _logger;
    private readonly string _connectionString;
    private readonly string _dbPath;
    private readonly object _writeLock = new();

    /// <summary>INV-B1 (bound; lane hotspots-cache-db-size, 2026-10-21). After any committed write the
    /// <c>snapshots</c> table holds at most this many distinct <c>captured_at</c> values per <c>server</c>: the newest
    /// ones. Every reader (<see cref="ReadHasDelta"/>, <see cref="LoadLatestPair"/>) uses
    /// only the two newest, so older snapshots were dead weight (stage 1: 288 kept, 2 read). The age prune
    /// (<c>CodeHotspots:RetentionHours</c>) stays as a maximum age on top. Applied in <see cref="WriteSnapshot"/>, in
    /// the SAME transaction as the insert. Guards: CodeHotspotsCacheSizeTests.Twenty_writes_keep_two_snapshots_per_server_and_stay_under_the_ceiling,
    /// CodeHotspotsCacheSizeTests.Same_captured_at_builds_one_snapshot_and_an_older_clock_write_is_dropped.</summary>
    internal const int KeepSnapshotsPerServer = 2;

    /// <summary>INV-B5: a file at or below this many pages is "near-empty" (a fresh file is 2 pages: the header and
    /// <c>_sqlcipher_init</c>; the empty schema is about 5), so <c>VACUUM</c> on it costs milliseconds. A file above it
    /// that is not at auto_vacuum=INCREMENTAL is deleted and recreated, never vacuumed in place.</summary>
    internal const long NearEmptyMaxPages = 32;

    /// <summary>INV-B3: per-connection <c>PRAGMA journal_size_limit</c> on the writing connection (8 MiB). Not
    /// persistent; SQLite trims the <c>-wal</c> to it at the first write after a checkpoint. Guard:
    /// CodeHotspotsCacheSizeTests.The_wal_is_trimmed_to_the_journal_size_limit_after_a_checkpoint.</summary>
    internal const long JournalSizeLimitBytes = 8388608;
    private readonly TimeSpan _captureInterval;
    private readonly TimeSpan _retention;
    private readonly ServerConnectionManager? _connections;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private bool _disposed;

    public CodeHotspotsCacheService(
        ILogger<CodeHotspotsCacheService> logger,
        ServerConnectionManager? connections = null,
        IConfiguration? configuration = null,
        AlertDefinitionService? alertDefinitions = null)
        : this(
            logger,
            Path.Combine(AppContext.BaseDirectory, "code-hotspots-cache.db"),
            connections,
            configuration,
            alertDefinitions)
    { }

    /// <summary>Test-seam constructor — lets unit tests point at a temp DB file
    /// so the production cache isn't polluted (per feedback_test_seam_pattern).</summary>
    public CodeHotspotsCacheService(
        ILogger<CodeHotspotsCacheService> logger,
        string dbPath,
        ServerConnectionManager? connections = null,
        IConfiguration? configuration = null,
        AlertDefinitionService? alertDefinitions = null)
    {
        _logger = logger;
        _connections = connections;
        _alertDefinitions = alertDefinitions;
        _dbPath = dbPath;
        _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";

        (_captureInterval, _retention) = ReadSettings(configuration);
        MinCaptureSpacing = TimeSpan.FromTicks(_captureInterval.Ticks / 2);

        EnsureIncrementalVacuumFormat();
        InitializeSchema();
    }

    /// <summary>
    /// INV-B4 (format) and INV-B5 (upgrade, non-blocking); lane hotspots-cache-db-size, 2026-10-21.
    /// <para><b>INV-B4.</b> The store must read <c>PRAGMA auto_vacuum = 2</c> (INCREMENTAL), or a prune frees pages
    /// inside the file and the file never shrinks (stage 1 measured 0 on a brand-new file). Since lane
    /// bundle-history-stores-honest (D1) a fresh file is born INCREMENTAL: <see cref="SqliteCipherHelper.OpenEncrypted"/>'s
    /// key check sets the pragma before it creates <c>_sqlcipher_init</c>, so this method finds 2 and returns. An OLD
    /// file at NONE still needs <c>PRAGMA auto_vacuum=INCREMENTAL; VACUUM;</c> (or the replacement below); this store owns
    /// that (registry flag OwnsFormat), so the start step's rewrite skips it. Guards:
    /// CodeHotspotsCacheSizeTests.A_fresh_file_reads_back_auto_vacuum_incremental (read back on a real SQLCipher file)
    /// and CodeHotspotsCacheSizeTests.A_fresh_file_through_OpenEncrypted_is_born_incremental.</para>
    /// <para><b>INV-B5.</b> A file already at 2 is never touched. Otherwise: release this process's pooled handles;
    /// if the file is above <see cref="NearEmptyMaxPages"/>, delete the <c>.db</c> FIRST and only then its
    /// <c>-wal</c>/<c>-shm</c> (a hot WAL of a file we keep must survive); reopen and VACUUM the now near-empty file;
    /// read back 2 or log an error. If the delete fails (another process holds the file: a desktop and the service can
    /// share the exe folder) log ONE warning, NEVER VACUUM the big file (a multi-GB startup stall), keep the old file
    /// (INV-B1 still bounds the rows) and retry on the next start. Never throws: this runs in a DI singleton's
    /// constructor. Store is <c>ReinitFallback.EmptyOk</c>, so the delta view is empty for one capture cycle after the
    /// replacement. Guards: CodeHotspotsCacheSizeTests.A_big_auto_vacuum_none_file_is_replaced_on_construction,
    /// CodeHotspotsCacheSizeTests.A_held_file_is_kept_with_one_warning_and_still_bounded.</para>
    /// </summary>
    private void EnsureIncrementalVacuumFormat()
    {
        try
        {
            long autoVacuum, pageCount, pageSize;
            using (var conn = SqliteCipherHelper.OpenEncrypted(_connectionString))
            {
                autoVacuum = PragmaLong(conn, "PRAGMA auto_vacuum;");
                pageCount = PragmaLong(conn, "PRAGMA page_count;");
                pageSize = PragmaLong(conn, "PRAGMA page_size;");
            }
            if (autoVacuum == 2) return;

            SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
            var replace = pageCount > NearEmptyMaxPages;
            if (replace)
            {
                try
                {
                    File.Delete(_dbPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The logical size (page_count x page_size) is the real one: in WAL mode the .db file lags it until a
                    // checkpoint (gate finding F5: the file length alone logged 8192 bytes in the held-file test). Guard:
                    // CodeHotspotsCacheSizeTests.A_held_file_is_kept_with_one_warning_and_still_bounded.
                    long fileBytes = 0;
                    try { fileBytes = new FileInfo(_dbPath).Length; } catch { /* size is for the log line only */ }
                    _logger.LogWarning(ex,
                        "CodeHotspots cache {File} ({Bytes} bytes: {Pages} pages of {PageSize}; {FileBytes} bytes in the .db file, auto_vacuum {Mode}) "
                        + "is held open elsewhere and was not replaced; it keeps its size but stops growing (two snapshots per server). "
                        + "Retried on the next start.",
                        _dbPath, pageCount * pageSize, pageCount, pageSize, fileBytes, autoVacuum);
                    return;
                }
                foreach (var side in new[] { _dbPath + "-wal", _dbPath + "-shm" })
                {
                    try { File.Delete(side); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "CodeHotspots cache: could not delete {File} after replacing the cache", side);
                    }
                }
            }

            using (var conn = SqliteCipherHelper.OpenEncrypted(_connectionString))
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; VACUUM;";
                    cmd.ExecuteNonQuery();
                }
                var after = PragmaLong(conn, "PRAGMA auto_vacuum;");
                if (after != 2)
                    _logger.LogError("CodeHotspots cache {File}: auto_vacuum reads {Mode} after VACUUM, expected 2; the file will not give disk back",
                        _dbPath, after);
                else
                    _logger.LogInformation("CodeHotspots cache {File}: set to auto_vacuum=INCREMENTAL ({How}, was {Pages} pages)",
                        _dbPath, replace ? "replaced" : "vacuumed while near-empty", pageCount);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CodeHotspots cache {File}: could not set auto_vacuum=INCREMENTAL", _dbPath);
        }
    }

    private static long PragmaLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>The free-page numbers INV-B3 works from, read on one connection after a write's COMMIT.</summary>
    internal readonly record struct FreePageState(long PageCount, long FreelistCount, long Reserve);

    /// <summary>
    /// INV-B3 (shrink; lane hotspots-cache-db-size, 2026-10-21, critic C3+C4). The free-page reserve is the pages of the
    /// largest single snapshot now stored, plus 8: <c>used = page_count - freelist_count</c>;
    /// <c>reserve = ceil(used * maxRows / totalRows) + 8</c> where maxRows is the most rows in one (server, captured_at)
    /// and totalRows all rows. Stateless, so it survives a restart. The next write fills the reserve before the INV-B1
    /// delete frees the oldest snapshot, so the file neither grows nor churns at steady state. Shared with the live probe
    /// CodeHotspotsCacheSizeLiveProbe so the two never compute it differently.
    /// </summary>
    internal static FreePageState ReadFreePageState(SqliteConnection conn)
    {
        var pageCount = PragmaLong(conn, "PRAGMA page_count;");
        var free = PragmaLong(conn, "PRAGMA freelist_count;");
        var totalRows = PragmaLong(conn, "SELECT COUNT(*) FROM snapshots;");
        var maxRows = PragmaLong(conn, "SELECT COALESCE(MAX(n), 0) FROM (SELECT COUNT(*) AS n FROM snapshots GROUP BY server, captured_at);");
        var used = pageCount - free;
        var reserve = (totalRows > 0 ? (used * maxRows + totalRows - 1) / totalRows : 0) + 8;
        return new FreePageState(pageCount, free, reserve);
    }

    /// <summary>INV-B3: releases every free page above <see cref="ReadFreePageState"/>'s reserve, through the ONE
    /// helper <see cref="SqliteIncrementalVacuum"/>. Returns the pages released. Guard:
    /// CodeHotspotsCacheSizeTests.Shrink_reaches_the_small_ceiling_within_two_writes.</summary>
    private static long ReleaseFreePagesAboveReserve(SqliteConnection conn)
    {
        var s = ReadFreePageState(conn);
        return s.FreelistCount > s.Reserve ? SqliteIncrementalVacuum.Run(conn, s.FreelistCount - s.Reserve) : 0;
    }

    // INV-N1 (lane service-first-U3): off in a community build until "Watch my servers and pop up alerts" is on.
    // Read on every tick, so the switch takes effect without a restart. Guards: CommunityCollectorsOffTests,
    // NotifyPolicyCensusTests (item 7) and CommunityBackgroundQueryCensusTests.
    private readonly AlertDefinitionService? _alertDefinitions;

    /// <summary>Test seam (the house pattern): production never sets it.</summary>
    internal bool? CommunityBuildForTests { get; set; }
    private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

    /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
    internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

    /// <summary>Lane bundle-hotspots-collector (I1): this service is a twin (<see cref="HostRole.TwinSet"/>), so the gate
    /// calls these when this window's decision flips. Both are deliberately empty: the loop keeps NO per-run memory that
    /// goes stale while it stands down (every capture reads the full DMV afresh and writes it whole; the delta compares two
    /// stored snapshots, and the I5 spacing guard in <see cref="WriteSnapshot"/> handles a snapshot the other process
    /// wrote). Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
    public void OnDeferred() { /* no per-run state: see the summary */ }

    /// <inheritdoc cref="OnDeferred"/>
    public void OnResumed() { /* no per-run state: see the summary */ }

    /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval), the capture interval.</summary>
    public TimeSpan LiveTickInterval => _captureInterval;

    /// <summary>The capture interval and the snapshot retention as the readers use them (K1-K4): ONE reader for the
    /// constructor and the collection report. A value of 0 or less, or not a number, reads as the default.</summary>
    internal static (TimeSpan Interval, TimeSpan Retention) ReadSettings(IConfiguration? configuration)
    {
        var captureMins = ConfigInt.Read(configuration, "CodeHotspots:CaptureIntervalMinutes", DefaultCaptureIntervalMinutes);
        var retentionHrs = ConfigInt.Read(configuration, "CodeHotspots:RetentionHours", DefaultRetentionHours);
        return (TimeSpan.FromMinutes(captureMins > 0 ? captureMins : DefaultCaptureIntervalMinutes),
                TimeSpan.FromHours(retentionHrs > 0 ? retentionHrs : DefaultRetentionHours));
    }

    /// <summary>The capture interval this configuration gives (the collection report's static reader, gate G-3).</summary>
    internal static TimeSpan ConfiguredCaptureInterval(IConfiguration? configuration) => ReadSettings(configuration).Interval;

    /// <summary>How often a capture runs (the page's cadence line).</summary>
    public TimeSpan CaptureInterval => _captureInterval;

    /// <summary>How long a snapshot is kept (CodeHotspots:RetentionHours).</summary>
    public TimeSpan Retention => _retention;

    /// <summary>The capture times of <paramref name="server"/>'s stored snapshots, newest first (at most two: INV-B1).
    /// INV-H2 (<see cref="HistoryRead"/>): a failed read is <c>CouldNotRead</c>, never an empty list that reads as "none
    /// stored". The page shows the span the Delta covers from these, or the could-not-read sentence.</summary>
    public HistoryRead<IReadOnlyList<DateTimeOffset>> ReadCaptureTimes(string server)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT captured_at FROM snapshots WHERE server = $server ORDER BY captured_at DESC LIMIT 2;";
            cmd.Parameters.AddWithValue("$server", server);
            var times = new List<DateTimeOffset>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) times.Add(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)));
            return HistoryRead.Read<IReadOnlyList<DateTimeOffset>>(times);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReadCaptureTimes failed for {Server}", server);
            return HistoryRead.Failed<IReadOnlyList<DateTimeOffset>>(Array.Empty<DateTimeOffset>(), ex);
        }
    }

    /// <summary>Test convenience only: product code calls ReadCaptureTimes/ReadHasDelta (HistoryReadCensusTests asserts
    /// no product method calls this wrapper). Empty on a failed read.</summary>
    internal IReadOnlyList<DateTimeOffset> LatestCaptureTimes(string server) => ReadCaptureTimes(server).Value;

    /// <summary>I5 (lane bundle-hotspots-collector, review F6): the least age the newest snapshot of a server in the cache
    /// FILE may have before a capture writes a new one; a capture younger than this is skipped and logged. Default: half
    /// the capture interval. Test seam: settable. See <see cref="WriteSnapshot"/>.</summary>
    internal TimeSpan MinCaptureSpacing { get; set; }

    /// <summary>True once <see cref="Start"/> has started the loop (test seam for the headless start path).</summary>
    internal bool LoopStarted => _loopTask != null;

    private void AnnounceGateIfClosed()
    {
        AlertEngineGate.AnnounceIfClosed(_logger, "CodeHotspots cache loop", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
    }

    /// <summary>Start the background capture loop. Idempotent; safe to call twice. Called by BOTH hosts after DI is
    /// ready: the desktop (App.xaml.cs startup) and the headless host (WindowsServiceHost.InitializeBackgroundServices,
    /// lane bundle-hotspots-collector I1). The gate in each tick decides which of the two actually captures.</summary>
    public void Start()
    {
        if (_loopTask != null) return;
        if (_connections == null)
        {
            _logger.LogWarning("CodeHotspots cache loop NOT started — no ServerConnectionManager in DI");
            return;
        }
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        _logger.LogInformation("CodeHotspots cache loop started (every {Mins}m, retention {Hrs}h)",
            _captureInterval.TotalMinutes, _retention.TotalHours);
        AnnounceGateIfClosed();
    }

    /// <summary>Stop the background loop. Called from App shutdown.</summary>
    public void Stop()
    {
        try { _cts.Cancel(); } catch { /* already disposed: there is nothing left to cancel */ }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Immediate first cycle so a delta becomes available after one interval
        // instead of waiting two.
        try { await CaptureAllAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) return; }
        catch (Exception ex) { _logger.LogError(ex, "CodeHotspots initial capture cycle failed"); }

        using var timer = new PeriodicTimer(_captureInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await CaptureAllAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); if (ct.IsCancellationRequested) break; }
                catch (Exception ex) { _logger.LogError(ex, "CodeHotspots capture cycle failed"); }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }

    private async Task CaptureAllAsync(CancellationToken ct)
    {
        if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on; and INV-DS2: a verified host runs it
        HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
        if (_connections == null) return;

        // Retention prune first — cheap and keeps the file bounded even if a
        // later capture fails per-server.
        PruneOld();

        foreach (var conn in _connections.GetEnabledConnections())
        {
            foreach (var server in conn.GetServerList())
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    await CaptureSnapshotAsync(conn, server, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "CodeHotspots capture failed for {Server} — cycle continues",
                        server);
                }
            }
        }
    }

    private void PruneOld()
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(_retention).ToUnixTimeMilliseconds();
        try
        {
            lock (_writeLock)
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM snapshots WHERE captured_at < $cutoff;";
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                var deleted = cmd.ExecuteNonQuery();
                if (deleted > 0)
                {
                    // INV-B3: after the AGE prune, release every free page (no reserve: a stale server's pages are
                    // not coming back). Guard: CodeHotspotsCacheSizeTests.Age_prune_of_a_stale_server_shrinks_the_file.
                    var released = SqliteIncrementalVacuum.Run(conn);
                    _logger.LogInformation("CodeHotspots retention prune: removed {N} rows older than {Cutoff}, released {Pages} pages",
                        deleted, cutoff, released);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CodeHotspots retention prune failed");
        }
    }

    /// <summary>Schema version of <c>snapshots</c>, held in <c>PRAGMA user_version</c>. Version 2 (lane
    /// code-hotspots-unknown-database): <c>db_id</c> is the id from <see cref="CodeHotspotsSql.Rows"/> (plan-context
    /// database for ad-hoc and prepared work, system databases included) and <c>vad_at_capture</c> records the login's
    /// VIEW ANY DATABASE at capture. A file below this version is an older table on a client's disk: it is DROPPED and
    /// recreated, because this is a 24-hour cache that may be empty (SqliteCipherHelper's EmptyOk list), and old rows
    /// count under a different rule, so a delta mixing the two would be wrong. The first delta after the upgrade is
    /// therefore empty for one capture cycle. Guard: CodeHotspotsCacheServiceTests.An_old_shape_table_is_rebuilt_on_init.
    /// Version 3 (lane hotspots-own-queries, 2026-10-13): <c>is_monitoring</c> holds the flag from
    /// <see cref="MonitoringStatementRule.IsMonitoring"/>, computed in SQL from the FULL statement at capture. A version-2
    /// file is dropped and recreated the same way, so after the upgrade the delta view is empty for one capture
    /// cycle. Without the bump every INSERT would fail on an upgraded install and <c>CaptureAllAsync</c> would swallow it
    /// as a warning: the delta view would go silently empty forever. The <c>PRAGMA user_version</c> the schema
    /// script writes is built FROM this constant, never typed. Guard:
    /// CodeHotspotsCacheServiceTests.A_version_2_table_is_rebuilt_on_init_and_takes_the_flag.
    /// Version 4 (lane hotspots-cache-key-drops-plans, 2026-10-16): <c>db_key</c> INTEGER NOT NULL = DbId ?? -1 added
    /// and included in PRIMARY KEY (server, captured_at, sql_handle_hex, statement_start_offset, db_key). A file below
    /// this version is dropped and recreated so old rows do not collide under the new key definition and schema. Guard:
    /// CodeHotspotsPlanMergeTests.Version_3_table_is_rebuilt_on_init_as_version_4.</summary>
    internal const int SchemaVersion = 4;

    private void InitializeSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            long version;
            using (var v = conn.CreateCommand())
            {
                v.CommandText = "PRAGMA user_version;";
                version = Convert.ToInt64(v.ExecuteScalar() ?? 0L);
            }
            if (version < SchemaVersion)
            {
                using var drop = conn.CreateCommand();
                drop.CommandText = "DROP TABLE IF EXISTS snapshots;";
                drop.ExecuteNonQuery();
            }
            // auto_vacuum before journal_mode (INV-B4). On this store it is a no-op by the time it runs: the format is
            // set by EnsureIncrementalVacuumFormat's VACUUM, because OpenEncrypted has already created a table.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA auto_vacuum=INCREMENTAL;
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;

                CREATE TABLE IF NOT EXISTS snapshots (
                    server                  TEXT    NOT NULL,
                    captured_at             INTEGER NOT NULL,
                    sql_handle_hex          TEXT    NOT NULL,
                    statement_start_offset  INTEGER NOT NULL,
                    statement_end_offset    INTEGER NOT NULL,
                    db_id                   INTEGER,
                    db_key                  INTEGER NOT NULL,
                    db_name                 TEXT,
                    object_id               INTEGER,
                    object_kind             TEXT,
                    schema_qualified        TEXT,
                    snippet_first200        TEXT,
                    execution_count         INTEGER NOT NULL,
                    total_worker_time_us    INTEGER NOT NULL,
                    total_logical_reads     INTEGER NOT NULL,
                    total_logical_writes    INTEGER NOT NULL,
                    vad_at_capture          INTEGER,
                    is_monitoring           INTEGER NOT NULL,
                    PRIMARY KEY (server, captured_at, sql_handle_hex, statement_start_offset, db_key)
                ) WITHOUT ROWID;

                CREATE INDEX IF NOT EXISTS idx_snapshots_server_time
                    ON snapshots (server, captured_at);

                PRAGMA user_version = " + SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) + @";
            ";
            cmd.ExecuteNonQuery();
            _logger.LogInformation("CodeHotspots cache schema initialised");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialise code-hotspots cache schema");
        }
    }

    /// <summary>
    /// Captures one snapshot of the statement-grain DMV view into local SQLite. Returns the number of rows KEPT for this
    /// capture after INV-B1 (equal to the rows written, unless the clock moved back behind the newest two snapshots).
    /// INVARIANT (lane code-hotspots-unknown-database, I3/I4): the capture reads <see cref="CodeHotspotsSql.Capture"/>,
    /// built on the same <see cref="CodeHotspotsSql.Rows"/> source as <see cref="CodeHotspotsService"/>, so the query
    /// filters no statement out (ad-hoc and prepared work counts under its plan-context database; system databases are
    /// kept) and both views use one rule. Guard: CodeHotspotsSharedRuleTests.
    /// INVARIANT (lane hotspots-cache-key-drops-plans, INV-1): within one capture, the cache keeps one row per
    /// (statement, database): key = (server, captured_at, sql_handle_hex, statement_start_offset, db_key). Rows of the
    /// same capture that share that key (several cached plans of one statement in one database) are merged before insert:
    /// execution_count, total_worker_time_us, total_logical_reads, total_logical_writes are summed; non-metric columns
    /// come from the first row. Nothing is dropped by INSERT OR REPLACE. Guard: CodeHotspotsPlanMergeTests.
    /// </summary>
    public async Task<int> CaptureSnapshotAsync(ServerConnection conn, string server, CancellationToken ct = default)
    {
        var capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rows = new List<SnapshotRow>();
        var sqlClock = System.Diagnostics.Stopwatch.StartNew();   // phase 1 of the snapshot log line: the SQL read

        await using (var sql = new SqlConnection(conn.GetConnectionString(server, "master")))
        {
            await sql.OpenAsync(ct);
            // Session-safety prefix (SessionSafetyCensusTests). DefaultPrefix is static readonly, so CodeHotspotsSql.Capture
            // stays one ldstr for CodeHotspotsSharedRuleTests.
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.Capture, sql) { CommandTimeout = 60 };
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                rows.Add(new SnapshotRow
                {
                    SqlHandleHex = rdr.IsDBNull(0) ? "" : rdr.GetString(0),
                    StatementStartOffset = rdr.IsDBNull(1) ? 0 : rdr.GetInt32(1),
                    StatementEndOffset = rdr.IsDBNull(2) ? 0 : rdr.GetInt32(2),
                    DbId = rdr.IsDBNull(3) ? (int?)null : Convert.ToInt32(rdr.GetValue(3)),
                    DbName = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                    ObjectId = rdr.IsDBNull(5) ? (int?)null : rdr.GetInt32(5),
                    SchemaQualified = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                    SnippetFirst200 = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    ExecutionCount = rdr.IsDBNull(8) ? 0 : Convert.ToInt64(rdr.GetValue(8)),
                    TotalWorkerTimeUs = rdr.IsDBNull(9) ? 0 : Convert.ToInt64(rdr.GetValue(9)),
                    TotalLogicalReads = rdr.IsDBNull(10) ? 0 : Convert.ToInt64(rdr.GetValue(10)),
                    TotalLogicalWrites = rdr.IsDBNull(11) ? 0 : Convert.ToInt64(rdr.GetValue(11)),
                    CanViewAnyDatabase = !rdr.IsDBNull(12) && Convert.ToInt32(rdr.GetValue(12)) == 1,
                    IsMonitoring = !rdr.IsDBNull(13) && Convert.ToInt32(rdr.GetValue(13)) == 1,
                });
            }
        }

        sqlClock.Stop();

        if (rows.Count == 0)
        {
            _logger.LogInformation("CodeHotspots snapshot for {Server}: 0 rows (DMV returned empty)", server);
            return 0;
        }

        return WriteCapture(server, capturedAt, rows, sqlClock.ElapsedMilliseconds);
    }

    /// <summary>The write half of a CAPTURE (<see cref="CaptureSnapshotAsync"/>, and the test seam
    /// <see cref="InsertTestCapture"/>): <see cref="WriteSnapshot"/> with the I5 spacing guard on.</summary>
    private int WriteCapture(string server, long capturedAt, List<SnapshotRow> rows, long? sqlMs)
        => WriteSnapshot(server, capturedAt, rows, MinCaptureSpacing, sqlMs);

    /// <summary>
    /// The one writer (INV-B2). <paramref name="minSpacing"/> non-null applies I5 (lane bundle-hotspots-collector, critic
    /// F6): the desktop and the service of one install write the SAME file (<c>AppContext.BaseDirectory</c>) and
    /// <c>_writeLock</c> is in-process only, so when both capture (the lease is unverified: a build mismatch, another
    /// folder, or the support override) INV-B1 would keep one snapshot from each, seconds apart, and the Delta would
    /// silently cover seconds. So, INSIDE the write transaction (Microsoft.Data.Sqlite's BeginTransaction() is
    /// BEGIN IMMEDIATE, which takes the file's write lock before the read, so two processes cannot both pass the check), a
    /// capture whose clock is within <paramref name="minSpacing"/> of this server's newest stored snapshot, on EITHER side,
    /// is skipped and logged with the gap; nothing is written and the stored pair is untouched. Either side, because a
    /// capture's clock is stamped before its SQL read: two processes whose ticks start a second apart can finish in reverse
    /// order, so the OLDER clock can be the second to write (fix round 1, gate F1: keep-2 would then hold a pair one second
    /// apart). A write at the SAME clock is exempt: rows written under one captured_at are one snapshot (INV-B1 keeps them
    /// together, and the row-level seams build a snapshot in several calls); it adds no second snapshot, so it cannot
    /// shorten the Delta. LIMIT, stated: a racing capture's clock trails its write by at most its connect plus its read
    /// (CommandTimeout 60 s), so the guard covers the race only while the spacing exceeds that (the default 6 h does; a
    /// capture interval under about 2.5 minutes may not). The row-level test seams pass null (they build snapshots at
    /// arbitrary clocks). Guards: CodeHotspotsCacheServiceTests.A_capture_ten_seconds_after_another_process_captured_is_skipped_and_the_delta_keeps_the_first_pair,
    /// CodeHotspotsCacheServiceTests.An_older_capture_landing_after_a_newer_one_within_the_spacing_is_skipped.
    /// </summary>
    private int WriteSnapshot(string server, long capturedAt, List<SnapshotRow> rows, TimeSpan? minSpacing = null, long? sqlMs = null)
    {
        var mergeClock = System.Diagnostics.Stopwatch.StartNew();   // phase 2: the in-memory merge
        // INV-1: Pre-merge rows of the same capture sharing (sql_handle_hex, statement_start_offset, db_key).
        // Several cached plans of one statement in one database sum execution and resource metrics;
        // non-metric attributes are preserved from the first encountered row.
        var merged = new List<SnapshotRow>();
        var dict = new Dictionary<(string Handle, int Offset, int DbKey), SnapshotRow>();
        foreach (var r in rows)
        {
            var key = (r.SqlHandleHex, r.StatementStartOffset, r.DbId ?? -1);
            if (dict.TryGetValue(key, out var existing))
            {
                existing.ExecutionCount += r.ExecutionCount;
                existing.TotalWorkerTimeUs += r.TotalWorkerTimeUs;
                existing.TotalLogicalReads += r.TotalLogicalReads;
                existing.TotalLogicalWrites += r.TotalLogicalWrites;
            }
            else
            {
                var copy = new SnapshotRow
                {
                    SqlHandleHex = r.SqlHandleHex,
                    StatementStartOffset = r.StatementStartOffset,
                    StatementEndOffset = r.StatementEndOffset,
                    DbId = r.DbId,
                    DbName = r.DbName,
                    ObjectId = r.ObjectId,
                    SchemaQualified = r.SchemaQualified,
                    SnippetFirst200 = r.SnippetFirst200,
                    ExecutionCount = r.ExecutionCount,
                    TotalWorkerTimeUs = r.TotalWorkerTimeUs,
                    TotalLogicalReads = r.TotalLogicalReads,
                    TotalLogicalWrites = r.TotalLogicalWrites,
                    CanViewAnyDatabase = r.CanViewAnyDatabase,
                    IsMonitoring = r.IsMonitoring
                };
                dict[key] = copy;
                merged.Add(copy);
            }
        }
        mergeClock.Stop();

        // INV-B2 (one writer; lane hotspots-cache-db-size, 2026-10-21): EVERY insert into `snapshots` goes through this
        // method (CaptureSnapshotAsync, InsertTestRow, InsertTestSnapshot), which applies INV-B1 in the same transaction
        // as the insert and INV-B3 after the commit. No other product code writes this file (the only other statement
        // on `snapshots` is PruneOld's age DELETE). Guard: CodeHotspotsCacheSizeTests (every test writes through it).
        lock (_writeLock)
        {
            var writeClock = System.Diagnostics.Stopwatch.StartNew();   // phase 3: the SQLite write (open to release)
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using (var limit = conn.CreateCommand())
            {
                limit.CommandText = "PRAGMA journal_size_limit=" + JournalSizeLimitBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
                limit.ExecuteNonQuery();
            }
            using var tx = conn.BeginTransaction();

            // I5: the spacing guard, inside the transaction (see the summary).
            if (minSpacing is { } spacing && spacing > TimeSpan.Zero)
            {
                using var newestCmd = conn.CreateCommand();
                newestCmd.Transaction = tx;
                newestCmd.CommandText = "SELECT MAX(captured_at) FROM snapshots WHERE server = $server;";
                newestCmd.Parameters.AddWithValue("$server", server);
                var newestObj = newestCmd.ExecuteScalar();
                if (newestObj is not null and not DBNull)
                {
                    var newest = Convert.ToInt64(newestObj);
                    var ageMs = capturedAt - newest;
                    if (ageMs != 0 && Math.Abs(ageMs) < (long)spacing.TotalMilliseconds)
                    {
                        tx.Rollback();
                        // States the fact only: the file may have been written by this process (a slow server loop) or by
                        // another one sharing it (gate F2).
                        _logger.LogInformation("CodeHotspots snapshot for {Server}: skipped; the cache file already holds a snapshot of this server taken {AgeSeconds:0.0}s {Direction} this capture, inside the minimum spacing of {SpacingSeconds:0}s",
                            server, Math.Abs(ageMs) / 1000.0, ageMs > 0 ? "before" : "after", spacing.TotalSeconds);
                        return 0;
                    }
                }
            }

            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = @"
                INSERT OR REPLACE INTO snapshots
                  (server, captured_at, sql_handle_hex, statement_start_offset, statement_end_offset,
                   db_id, db_key, db_name, object_id, object_kind, schema_qualified, snippet_first200,
                   execution_count, total_worker_time_us, total_logical_reads, total_logical_writes, vad_at_capture,
                   is_monitoring)
                VALUES
                  ($server, $captured_at, $sql_handle_hex, $start_offset, $end_offset,
                   $db_id, $db_key, $db_name, $object_id, NULL, $schema_qualified, $snippet,
                   $exec_count, $worker_us, $reads, $writes, $vad, $monitoring);";

            var pServer = insert.Parameters.Add("$server", SqliteType.Text);
            var pCaptured = insert.Parameters.Add("$captured_at", SqliteType.Integer);
            var pSqlHandle = insert.Parameters.Add("$sql_handle_hex", SqliteType.Text);
            var pStart = insert.Parameters.Add("$start_offset", SqliteType.Integer);
            var pEnd = insert.Parameters.Add("$end_offset", SqliteType.Integer);
            var pDbId = insert.Parameters.Add("$db_id", SqliteType.Integer);
            var pDbKey = insert.Parameters.Add("$db_key", SqliteType.Integer);
            var pDbName = insert.Parameters.Add("$db_name", SqliteType.Text);
            var pObjectId = insert.Parameters.Add("$object_id", SqliteType.Integer);
            var pSchemaQ = insert.Parameters.Add("$schema_qualified", SqliteType.Text);
            var pSnippet = insert.Parameters.Add("$snippet", SqliteType.Text);
            var pExec = insert.Parameters.Add("$exec_count", SqliteType.Integer);
            var pWorker = insert.Parameters.Add("$worker_us", SqliteType.Integer);
            var pReads = insert.Parameters.Add("$reads", SqliteType.Integer);
            var pWrites = insert.Parameters.Add("$writes", SqliteType.Integer);
            var pVad = insert.Parameters.Add("$vad", SqliteType.Integer);
            var pMonitoring = insert.Parameters.Add("$monitoring", SqliteType.Integer);

            pServer.Value = server;
            pCaptured.Value = capturedAt;

            int written = 0;
            foreach (var r in merged)
            {
                pSqlHandle.Value = r.SqlHandleHex;
                pStart.Value = r.StatementStartOffset;
                pEnd.Value = r.StatementEndOffset;
                pDbId.Value = (object?)r.DbId ?? DBNull.Value;
                pDbKey.Value = r.DbId ?? -1;
                pDbName.Value = (object?)r.DbName ?? DBNull.Value;
                pObjectId.Value = (object?)r.ObjectId ?? DBNull.Value;
                pSchemaQ.Value = (object?)r.SchemaQualified ?? DBNull.Value;
                pSnippet.Value = (object?)r.SnippetFirst200 ?? DBNull.Value;
                pExec.Value = r.ExecutionCount;
                pWorker.Value = r.TotalWorkerTimeUs;
                pReads.Value = r.TotalLogicalReads;
                pWrites.Value = r.TotalLogicalWrites;
                pVad.Value = r.CanViewAnyDatabase ? 1 : 0;
                pMonitoring.Value = r.IsMonitoring ? 1 : 0;
                written += insert.ExecuteNonQuery();
            }

            // INV-B1: keep only the newest KeepSnapshotsPerServer captured_at values of THIS server, same transaction.
            // Rows of the same captured_at written by several calls stay together (one snapshot). A write OLDER than the
            // newest two (the clock moved back) is removed here at once, and the newer two are untouched. Other servers'
            // rows are never touched.
            using var bound = conn.CreateCommand();
            bound.Transaction = tx;
            bound.CommandText = @"
                DELETE FROM snapshots
                WHERE server = $server
                  AND captured_at NOT IN (SELECT DISTINCT captured_at FROM snapshots
                                          WHERE server = $server ORDER BY captured_at DESC LIMIT $keep);";
            bound.Parameters.AddWithValue("$server", server);
            bound.Parameters.AddWithValue("$keep", KeepSnapshotsPerServer);
            var dropped = bound.ExecuteNonQuery();

            using var keptCmd = conn.CreateCommand();
            keptCmd.Transaction = tx;
            keptCmd.CommandText = "SELECT COUNT(*) FROM snapshots WHERE server = $server AND captured_at = $captured_at;";
            keptCmd.Parameters.AddWithValue("$server", server);
            keptCmd.Parameters.AddWithValue("$captured_at", capturedAt);
            var kept = Convert.ToInt32(keptCmd.ExecuteScalar() ?? 0);

            tx.Commit();

            // INV-B3: after the COMMIT, give back free pages above one snapshot's reserve. A failure here loses no data
            // (the write is committed), so it is a warning, never an exception out of the capture.
            long released = 0;
            try { released = ReleaseFreePagesAboveReserve(conn); }
            catch (Exception ex) { _logger.LogWarning(ex, "CodeHotspots cache: releasing free pages failed after a write for {Server}", server); }

            writeClock.Stop();

            // Per-phase elapsed time (lane bundle-hotspots-collector, M2 "measure first"): sql = open + execute + read of
            // the DMV (n/a for a test seam), merge = the in-memory plan merge, write = the SQLite transaction and the
            // free-page release. The prefix up to "kept N" is unchanged: the gate's under-load claim matches it.
            _logger.LogInformation("CodeHotspots snapshot for {Server}: kept {Kept} of {Rows} rows at {Captured}; removed {Dropped} older rows; released {Pages} pages; phases sql {SqlMs} ms, merge {MergeMs} ms, write {WriteMs} ms",
                server, kept, written, capturedAt, dropped, released,
                sqlMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a", mergeClock.ElapsedMilliseconds, writeClock.ElapsedMilliseconds);
            return kept;
        }
    }

    // ── Delta query API (consumed by /code-hotspots when ViewMode = "delta") ──

    /// <summary>True when at least two snapshots exist for <paramref name="server"/>
    /// within the retention window — required for a delta computation. INV-H2: a failed read is <c>CouldNotRead</c>
    /// (Value false), never a silent "no delta".</summary>
    public HistoryRead<bool> ReadHasDelta(string server)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(DISTINCT captured_at) FROM snapshots WHERE server = $server;";
            cmd.Parameters.AddWithValue("$server", server);
            var count = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            return HistoryRead.Read(count >= 2);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReadHasDelta failed for {Server}", server);
            return HistoryRead.Failed(false, ex);
        }
    }

    /// <summary>Test convenience only: product code calls ReadCaptureTimes/ReadHasDelta (HistoryReadCensusTests asserts
    /// no product method calls this wrapper). False on a failed read.</summary>
    internal bool HasDelta(string server) => ReadHasDelta(server).Value;

    /// <summary>Delta row used by the /code-hotspots Delta view. Same shape
    /// regardless of grain (db / object / statement).</summary>
    public sealed record DeltaRow(
        string Key,
        long DeltaExecs,
        double DeltaTotalCpuMs,
        double DeltaAvgCpuMs,
        long DeltaReads,
        long DeltaWrites,
        string? DisplayName,
        string? Kind)
    {
        /// <summary>Database id (database grain), the drill key; -1 = not recorded.</summary>
        public int? DbId { get; init; }
        /// <summary>Object id (object grain); null for the ad-hoc pseudo-object.</summary>
        public int? ObjectId { get; init; }
        /// <summary>Why a database row has no name, or null (<see cref="DatabaseLabel.Reason"/>).</summary>
        public string? Reason { get; init; }
    }

    /// <summary>Delta aggregated to the database grain. Uses the two newest
    /// snapshots in the retention window. Returns empty list if no delta.</summary>
    public List<DeltaRow> ComputeDeltaDatabases(string server)
        => ComputeDelta(server, grain: DeltaGrain.Database, dbFilter: null, objFilter: false, objectId: null);

    /// <summary>Delta aggregated to the object grain, filtered to one database BY ID (a database with no name
    /// still drills). Statements with no object form the "Ad-hoc and prepared statements" row.</summary>
    public List<DeltaRow> ComputeDeltaObjects(string server, int databaseId)
        => ComputeDelta(server, grain: DeltaGrain.Object, dbFilter: databaseId, objFilter: false, objectId: null);

    /// <summary>Delta at the statement grain for one object inside one database, by id;
    /// <paramref name="objectId"/> null is the database's ad-hoc pseudo-object.</summary>
    public List<DeltaRow> ComputeDeltaStatements(string server, int databaseId, int? objectId)
        => ComputeDelta(server, grain: DeltaGrain.Statement, dbFilter: databaseId, objFilter: true, objectId: objectId);

    private enum DeltaGrain { Database, Object, Statement }

    /// <summary>What the delta grains left out on this server: the moved statements whose capture flagged them as
    /// monitoring (<see cref="MonitoringStatementRule"/>), their delta CPU and the per-database split. Server-wide,
    /// whatever grain the page shows, because the grains filter by database and object. Guard:
    /// CodeHotspotsCacheServiceTests.The_delta_leaves_monitoring_out_at_every_grain_and_counts_it.</summary>
    public CodeHotspotsService.LeftOutSummary ComputeDeltaLeftOut(string server)
    {
        var dbs = MovedStatements(server, dbFilter: null, objFilter: false, objectId: null)
            .Where(d => d.Row.IsMonitoring)
            .GroupBy(d => d.Row.DbId ?? -1)
            .Select(g => new CodeHotspotsService.LeftOutDb
            {
                // ONE label rule for both views (DatabaseLabel; guard CodeHotspotsSharedRuleTests).
                Name = DatabaseLabel.For(g.Key, g.Select(x => x.Row.DbName).FirstOrDefault(n => n != null),
                    g.First().Row.CanViewAnyDatabase),
                DbId = g.Key,
                Statements = g.Count(),
                CpuMs = g.Sum(x => x.DeltaCpuMs),
            })
            .OrderByDescending(d => d.CpuMs)
            .ToList();
        return new CodeHotspotsService.LeftOutSummary { Databases = dbs };
    }

    private List<DeltaRow> ComputeDelta(string server, DeltaGrain grain, int? dbFilter, bool objFilter, int? objectId)
    {
        // Monitoring is left out of every grain, by statement (MonitoringStatementRule); ComputeDeltaLeftOut counts it.
        var deltas = MovedStatements(server, dbFilter, objFilter, objectId)
            .Where(d => !d.Row.IsMonitoring)
            .ToList();
        return Aggregate(grain, dbFilter, deltas);
    }

    /// <summary>Every statement that moved between the two newest snapshots, monitoring included.</summary>
    private List<(SnapshotRow Row, long DeltaExecs, double DeltaCpuMs, long DeltaReads, long DeltaWrites)> MovedStatements(
        string server, int? dbFilter, bool objFilter, int? objectId)
    {
        var deltas = new List<(SnapshotRow Row, long DeltaExecs, double DeltaCpuMs, long DeltaReads, long DeltaWrites)>();
        var pair = LoadLatestPair(server, dbFilter, objFilter, objectId);
        if (pair == null) return deltas;
        var (s1, s2) = pair.Value;

        // Skip-first-seen semantics (Adrian 2026-05-26): a key that appears in
        // S2 but not S1 represents a plan compiled between captures. We wait
        // one cycle before showing it so the delta truly means "moved between
        // snapshots". Plan evictions (S1 only) drop silently.
        var s1Lookup = s1.ToDictionary(r => StatementKey(r));
        foreach (var r in s2)
        {
            if (!s1Lookup.TryGetValue(StatementKey(r), out var prev)) continue;
            var dExecs = r.ExecutionCount - prev.ExecutionCount;
            var dCpuMs = (r.TotalWorkerTimeUs - prev.TotalWorkerTimeUs) / 1000.0;
            var dReads = r.TotalLogicalReads - prev.TotalLogicalReads;
            var dWrites = r.TotalLogicalWrites - prev.TotalLogicalWrites;
            // Counter resets (plan recompile under same key) show as negative
            // deltas — drop them; treat as no-activity rather than guessing.
            if (dExecs <= 0 && dCpuMs <= 0 && dReads <= 0 && dWrites <= 0) continue;
            if (dExecs < 0 || dCpuMs < 0 || dReads < 0 || dWrites < 0) continue;
            deltas.Add((r, dExecs, dCpuMs, dReads, dWrites));
        }
        return deltas;
    }

    private static List<DeltaRow> Aggregate(DeltaGrain grain, int? dbFilter,
        List<(SnapshotRow Row, long DeltaExecs, double DeltaCpuMs, long DeltaReads, long DeltaWrites)> deltas)
    {
        // Aggregate up to the requested grain.
        return grain switch
        {
            DeltaGrain.Database => deltas
                .GroupBy(d => d.Row.DbId ?? -1)
                .Select(g =>
                {
                    // ONE label rule for both views (DatabaseLabel; guard CodeHotspotsSharedRuleTests).
                    var dbName = g.Select(x => x.Row.DbName).FirstOrDefault(n => n != null);
                    var vad = g.First().Row.CanViewAnyDatabase;
                    var label = DatabaseLabel.For(g.Key, dbName, vad);
                    var totalCpu = g.Sum(x => x.DeltaCpuMs);
                    var totalExecs = g.Sum(x => x.DeltaExecs);
                    return new DeltaRow(
                        Key: g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        DeltaExecs: totalExecs,
                        DeltaTotalCpuMs: totalCpu,
                        DeltaAvgCpuMs: totalExecs > 0 ? totalCpu / totalExecs : 0,
                        DeltaReads: g.Sum(x => x.DeltaReads),
                        DeltaWrites: g.Sum(x => x.DeltaWrites),
                        DisplayName: label,
                        Kind: null)
                    {
                        DbId = g.Key,
                        Reason = DatabaseLabel.Reason(g.Key, dbName, vad),
                    };
                })
                .OrderByDescending(r => r.DeltaTotalCpuMs)
                .ToList(),

            DeltaGrain.Object => deltas
                .GroupBy(d => d.Row.ObjectId ?? -1)
                .Select(g =>
                {
                    int? oid = g.Key == -1 ? null : g.Key;
                    var label = CodeHotspotsService.ObjectLabel(oid,
                        g.Select(x => x.Row.SchemaQualified).FirstOrDefault(n => n != null));
                    var totalCpu = g.Sum(x => x.DeltaCpuMs);
                    var totalExecs = g.Sum(x => x.DeltaExecs);
                    return new DeltaRow(
                        Key: oid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? CodeHotspotsService.AdHocKey,
                        DeltaExecs: totalExecs,
                        DeltaTotalCpuMs: totalCpu,
                        DeltaAvgCpuMs: totalExecs > 0 ? totalCpu / totalExecs : 0,
                        DeltaReads: g.Sum(x => x.DeltaReads),
                        DeltaWrites: g.Sum(x => x.DeltaWrites),
                        DisplayName: label,
                        Kind: oid is null ? "AdHoc" : null)
                    {
                        DbId = dbFilter,
                        ObjectId = oid,
                    };
                })
                .OrderByDescending(r => r.DeltaTotalCpuMs)
                .ToList(),

            DeltaGrain.Statement => deltas
                .Select(d => new DeltaRow(
                    Key: $"{d.Row.SqlHandleHex}:{d.Row.StatementStartOffset}",
                    DeltaExecs: d.DeltaExecs,
                    DeltaTotalCpuMs: d.DeltaCpuMs,
                    DeltaAvgCpuMs: d.DeltaExecs > 0 ? d.DeltaCpuMs / d.DeltaExecs : 0,
                    DeltaReads: d.DeltaReads,
                    DeltaWrites: d.DeltaWrites,
                    DisplayName: d.Row.SnippetFirst200,
                    Kind: null))
                .OrderByDescending(r => r.DeltaTotalCpuMs)
                .ToList(),

            _ => new List<DeltaRow>()
        };
    }

    private static string StatementKey(SnapshotRow r) =>
        r.SqlHandleHex + "|" + r.StatementStartOffset + "|" + (r.DbId ?? -1);

    /// <summary>
    /// INV-B6 (one consistent read; lane hotspots-cache-db-size fix round 1, gate finding F4, 2026-10-21): the two
    /// snapshots a delta compares are read in ONE consistent read; a concurrent capture can never make a delta read see
    /// one snapshot of the pair. So the pair is chosen and its rows loaded by ONE SQL statement: the
    /// <c>captured_at IN (... DESC LIMIT 2)</c> subquery picks the two newest (unfiltered, as before) and the outer
    /// filters (database id, object id) apply to the rows only. One statement reads one view of the file (one WAL read
    /// snapshot, and under <c>Cache=Shared</c> one table read-lock held to the statement's end), so INV-B1's delete in a
    /// capture that commits mid-read cannot remove the older snapshot from under it. The old shape (pair query, then one
    /// row query per snapshot on separate connections) returned HasDelta=true and an empty delta in 11 of 2,748 page
    /// reads under load (gate phase A). Every reader of the pair goes through here: <see cref="MovedStatements"/>, which
    /// serves <see cref="ComputeDeltaDatabases"/>, <see cref="ComputeDeltaObjects"/>, <see cref="ComputeDeltaStatements"/>
    /// and <see cref="ComputeDeltaLeftOut"/>. With fewer than two snapshots, or when a filter leaves rows of only one
    /// snapshot, a side is empty, so the delta is empty, as before. A failed read throws to the page (gate F10). Guard:
    /// CodeHotspotsCacheSizeTests.A_delta_read_racing_captures_never_sees_half_a_pair.
    /// </summary>
    private (List<SnapshotRow> S1, List<SnapshotRow> S2)? LoadLatestPair(string server, int? dbFilter, bool objFilter, int? objectId)
    {
        var byTime = new SortedDictionary<long, List<SnapshotRow>>();
        // No catch here (gate F10): a failed read reaches the page, which shows "Live query failed: ..." as the row
        // load did before this lane; a swallowed failure would show an empty Delta grid that reads as "nothing moved".
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            var sql = @"SELECT captured_at, sql_handle_hex, statement_start_offset, statement_end_offset,
                               db_id, db_name, object_id, schema_qualified, snippet_first200,
                               execution_count, total_worker_time_us, total_logical_reads, total_logical_writes,
                               vad_at_capture, is_monitoring
                        FROM snapshots
                        WHERE server = $server
                          AND captured_at IN (SELECT DISTINCT captured_at FROM snapshots
                                              WHERE server = $server ORDER BY captured_at DESC LIMIT 2)";
            // By id, never by name: a NULL name can never match a name filter (the dead end of 2026-10-12).
            if (dbFilter != null) sql += " AND db_id = $db_id";
            if (objFilter) sql += objectId is null ? " AND object_id IS NULL" : " AND object_id = $object_id";
            sql += ";";
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$server", server);
            if (dbFilter != null) cmd.Parameters.AddWithValue("$db_id", dbFilter.Value);
            if (objFilter && objectId != null) cmd.Parameters.AddWithValue("$object_id", objectId.Value);
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                var at = rdr.GetInt64(0);
                if (!byTime.TryGetValue(at, out var rows)) byTime[at] = rows = new List<SnapshotRow>();
                rows.Add(new SnapshotRow
                {
                    SqlHandleHex = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
                    StatementStartOffset = rdr.IsDBNull(2) ? 0 : (int)rdr.GetInt64(2),
                    StatementEndOffset = rdr.IsDBNull(3) ? 0 : (int)rdr.GetInt64(3),
                    DbId = rdr.IsDBNull(4) ? (int?)null : (int)rdr.GetInt64(4),
                    DbName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    ObjectId = rdr.IsDBNull(6) ? (int?)null : (int)rdr.GetInt64(6),
                    SchemaQualified = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    SnippetFirst200 = rdr.IsDBNull(8) ? null : rdr.GetString(8),
                    ExecutionCount = rdr.IsDBNull(9) ? 0 : rdr.GetInt64(9),
                    TotalWorkerTimeUs = rdr.IsDBNull(10) ? 0 : rdr.GetInt64(10),
                    TotalLogicalReads = rdr.IsDBNull(11) ? 0 : rdr.GetInt64(11),
                    TotalLogicalWrites = rdr.IsDBNull(12) ? 0 : rdr.GetInt64(12),
                    CanViewAnyDatabase = !rdr.IsDBNull(13) && rdr.GetInt64(13) == 1,
                    IsMonitoring = !rdr.IsDBNull(14) && rdr.GetInt64(14) == 1
                });
            }
        }
        // Fewer than two snapshots in the filtered rows: one side is empty, so no statement moved (as before).
        if (byTime.Count < 2) return (new List<SnapshotRow>(), new List<SnapshotRow>());
        return (byTime.First().Value, byTime.Last().Value);
    }

    /// <summary>Test seam — insert one snapshot row directly into the cache,
    /// bypassing the live DMV. ONLY for unit tests of the delta math. Public so
    /// tests don't need InternalsVisibleTo (per feedback_test_seam_pattern).</summary>
    public void InsertTestRow(string server, long capturedAt, string sqlHandleHex, int startOffset,
        int? dbId, string? dbName, int? objectId, string? schemaQualified, string? snippet,
        long execCount, long workerUs, long reads, long writes, bool canViewAnyDatabase = true, bool isMonitoring = false)
    {
        WriteSnapshot(server, capturedAt, new List<SnapshotRow>
        {
            new()
            {
                SqlHandleHex = sqlHandleHex,
                StatementStartOffset = startOffset,
                StatementEndOffset = startOffset + 100,
                DbId = dbId,
                DbName = dbName,
                ObjectId = objectId,
                SchemaQualified = schemaQualified,
                SnippetFirst200 = snippet,
                ExecutionCount = execCount,
                TotalWorkerTimeUs = workerUs,
                TotalLogicalReads = reads,
                TotalLogicalWrites = writes,
                CanViewAnyDatabase = canViewAnyDatabase,
                IsMonitoring = isMonitoring
            }
        });
    }

    /// <summary>Test seam — insert multiple snapshot rows directly in a single capture call.
    /// Used by unit tests to verify pre-insert merging of multiple plans for the same statement.
    /// Public so tests don't need InternalsVisibleTo (per feedback_test_seam_pattern).</summary>
    public void InsertTestSnapshot(string server, long capturedAt, IReadOnlyList<TestSnapshotRow> rows)
    {
        var snapshotRows = rows.Select(r => new SnapshotRow
        {
            SqlHandleHex = r.SqlHandleHex,
            StatementStartOffset = r.StatementStartOffset,
            StatementEndOffset = r.StatementEndOffset,
            DbId = r.DbId,
            DbName = r.DbName,
            ObjectId = r.ObjectId,
            SchemaQualified = r.SchemaQualified,
            SnippetFirst200 = r.SnippetFirst200,
            ExecutionCount = r.ExecutionCount,
            TotalWorkerTimeUs = r.TotalWorkerTimeUs,
            TotalLogicalReads = r.TotalLogicalReads,
            TotalLogicalWrites = r.TotalLogicalWrites,
            CanViewAnyDatabase = r.CanViewAnyDatabase,
            IsMonitoring = r.IsMonitoring
        }).ToList();

        WriteSnapshot(server, capturedAt, snapshotRows);
    }

    /// <summary>Test seam: write <paramref name="rows"/> exactly as a CAPTURE writes them (<see cref="WriteCapture"/>, so the
    /// I5 spacing guard applies), bypassing only the live DMV read. Returns the rows kept, 0 when the guard skipped it.</summary>
    internal int InsertTestCapture(string server, long capturedAt, IReadOnlyList<TestSnapshotRow> rows)
        => WriteCapture(server, capturedAt, rows.Select(r => new SnapshotRow
        {
            SqlHandleHex = r.SqlHandleHex,
            StatementStartOffset = r.StatementStartOffset,
            StatementEndOffset = r.StatementEndOffset,
            DbId = r.DbId,
            DbName = r.DbName,
            ObjectId = r.ObjectId,
            SchemaQualified = r.SchemaQualified,
            SnippetFirst200 = r.SnippetFirst200,
            ExecutionCount = r.ExecutionCount,
            TotalWorkerTimeUs = r.TotalWorkerTimeUs,
            TotalLogicalReads = r.TotalLogicalReads,
            TotalLogicalWrites = r.TotalLogicalWrites,
            CanViewAnyDatabase = r.CanViewAnyDatabase,
            IsMonitoring = r.IsMonitoring
        }).ToList(), sqlMs: null);

    /// <summary>Row representation for the multi-row test seam <see cref="InsertTestSnapshot"/>.</summary>
    public sealed record TestSnapshotRow(
        string SqlHandleHex,
        int StatementStartOffset,
        int StatementEndOffset,
        int? DbId,
        string? DbName,
        int? ObjectId,
        string? SchemaQualified,
        string? SnippetFirst200,
        long ExecutionCount,
        long TotalWorkerTimeUs,
        long TotalLogicalReads,
        long TotalLogicalWrites,
        bool CanViewAnyDatabase = true,
        bool IsMonitoring = false);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { /* already disposed: there is nothing left to cancel */ }
        try { _cts.Dispose(); } catch { /* best effort: a source that cannot be disposed twice is already gone */ }
        GC.SuppressFinalize(this);
    }

    private sealed class SnapshotRow
    {
        public string SqlHandleHex { get; set; } = "";
        public int StatementStartOffset { get; set; }
        public int StatementEndOffset { get; set; }
        public int? DbId { get; set; }
        public string? DbName { get; set; }
        public int? ObjectId { get; set; }
        public string? SchemaQualified { get; set; }
        public string? SnippetFirst200 { get; set; }
        public long ExecutionCount { get; set; }
        public long TotalWorkerTimeUs { get; set; }
        public long TotalLogicalReads { get; set; }
        public long TotalLogicalWrites { get; set; }
        public bool CanViewAnyDatabase { get; set; }
        /// <summary>The capture's <see cref="MonitoringStatementRule.IsMonitoring"/> flag.</summary>
        public bool IsMonitoring { get; set; }
    }
}
