/* In the name of God, the Merciful, the Compassionate */
/*
 * WaitStatsHistoryService — SQLite persistence for the wait-stats trend rows.
 * Models on GovernanceHistoryService. Shares the governance-history.db so the
 * existing nightly retention sweep cleans it up for free.
 *
 * P1 of WAIT_STATS_DESIGN.md. Pure backend. No UI binding yet.
 *
 * drop waits under 10 ms; raw kept 7 days, not 14"): rows older than the hourly rollup's window are compacted into
 * one row per wait type per 5-minute UTC bucket (CompactOld), and raw rows of both grains are kept
 * Historical:RawWaitRetentionDays (default 7; RawRetentionDaysFrom, the one reader of the number), purged in batches of
 * one hour (PurgeRawInBatches). INVARIANTS I1-I5 of the lane brief; guard WaitHistoryCompactionTests.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;

namespace SQLTriage.Data.Services;

public class WaitStatsHistoryService : IDisposable
{
    private static readonly Microsoft.Extensions.Configuration.IConfiguration EmptyConfiguration =
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
    private readonly int _snapshotIntervalSeconds;
    private readonly ILogger<WaitStatsHistoryService> _logger;
    private readonly string _connectionString;
    private readonly int _retentionDays;
    private readonly System.Timers.Timer _purgeTimer;
    private readonly object _writeLock = new();

    /// <summary>Clock seam (lane wait-history-five-minute-sums, F3): null reads the system clock. Used by
    /// <see cref="GetWindowTotals"/> and <see cref="PurgeOld"/>.</summary>
    internal Func<DateTime>? UtcNow { get; set; }

    private DateTime Now() => DateTime.SpecifyKind(UtcNow?.Invoke() ?? DateTime.UtcNow, DateTimeKind.Utc);

    /// <summary>
    /// <paramref name="retentionDays"/> is the default when <see cref="RawRetentionKey"/> is absent: the same key
    /// <see cref="HistoricalPerformanceService"/>'s raw purge reads (ServiceCollectionExtensions passes it the value of
    /// <see cref="RawRetentionDaysFrom"/>), so the two purges keep one number (lane wait-history-five-minute-sums,
    /// D4/F16/F17, gate G1).
    /// </summary>
    public WaitStatsHistoryService(ILogger<WaitStatsHistoryService> logger, int retentionDays = 7,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
        : this(logger, retentionDays, configuration, null)
    {
    }

    /// <summary>Test and harness constructor: <paramref name="dbPath"/> null is the install folder's file.</summary>
    internal WaitStatsHistoryService(ILogger<WaitStatsHistoryService> logger, int retentionDays,
        Microsoft.Extensions.Configuration.IConfiguration? configuration, string? dbPath)
    {
        _logger = logger;
        var config = configuration ?? EmptyConfiguration;
        // The writer's cadence (WaitStatsService reads the same key), for the window reader's gap cap.
        _snapshotIntervalSeconds = ConfigInt.Read(config, "WaitStats:SnapshotIntervalSeconds", WaitStatsService.DefaultSnapshotIntervalSeconds);
        _retentionDays = RawRetentionDaysFrom(config, retentionDays);
        var resolvedPath = dbPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "governance-history.db");
        _connectionString = $"Data Source={resolvedPath};Mode=ReadWriteCreate;Cache=Shared";
        InitializeSchema();

        _purgeTimer = new System.Timers.Timer(TimeSpan.FromHours(24).TotalMilliseconds);
        _purgeTimer.Elapsed += (_, _) => PurgeOld();
        _purgeTimer.Start();
    }

    /// <summary>
    /// The raw wait history's retention key (lane wait-history-five-minute-sums, gate G1, shape rows S25-S27). It is NOT
    /// <c>Historical:RawRetentionDays</c>: every install made before this lane keeps its own <c>config/appsettings.json</c>
    /// (the installer copies it only if it does not exist, and ConfigDefaultsSeeder never overwrites it), which holds that
    /// key's old shipped value 14, and a stored 14 cannot be told from the old default. So that key is no longer read for
    /// raw wait rows (nothing else read it), and a client who wants another raw retention sets this one (S26).
    /// </summary>
    public const string RawRetentionKey = "Historical:RawWaitRetentionDays";

    /// <summary>Raw wait history is kept this many days when <see cref="RawRetentionKey"/> is absent (Adrian's ruling,
    /// ruling 2026-11-17-0146: "raw kept 7 days, not 14").</summary>
    public const int DefaultRawRetentionDays = 7;

    /// <summary>The ONE reader of the raw wait retention, for both raw purges (<see cref="PurgeOld"/> through
    /// <c>_retentionDays</c>, and <see cref="HistoricalPerformanceService"/>'s PurgeAsync through the value
    /// ServiceCollectionExtensions passes it). A value that is not a number reads as absent (<see cref="ConfigInt"/>).
    /// Guard: WaitHistoryCompactionTests S25-S27.</summary>
    public static int RawRetentionDaysFrom(Microsoft.Extensions.Configuration.IConfiguration? configuration,
        int defaultDays = DefaultRawRetentionDays) =>
        ConfigInt.Read(configuration, RawRetentionKey, defaultDays);

    private void InitializeSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                -- DE-C3: MUST be set before any tables are created (no-op on existing DBs with auto_vacuum=NONE).
                PRAGMA auto_vacuum=INCREMENTAL;

                CREATE TABLE IF NOT EXISTS wait_stats_history (
                    server_name      TEXT    NOT NULL,
                    recorded_at      TEXT    NOT NULL,
                    wait_type        TEXT    NOT NULL,
                    category         TEXT    NOT NULL,
                    delta_wait_ms    INTEGER NOT NULL,
                    delta_tasks      INTEGER NOT NULL,
                    delta_signal_ms  INTEGER NOT NULL,
                    snapshot_id      TEXT    NOT NULL,
                    covered_seconds  REAL,
                    PRIMARY KEY (server_name, snapshot_id, wait_type)
                );

                -- 2026-11-19 (lane wait-history-five-minute-sums, D6/F12): no reader filters on category, and the one
                -- reader of (server_name, wait_type, recorded_at) was the dead GetTrend (deleted). EXPLAIN QUERY PLAN
                -- for every raw reader on the SQLCipher build: WaitHistoryCompactionTests.S14.
                DROP INDEX IF EXISTS idx_wait_history_lookup;
                DROP INDEX IF EXISTS idx_wait_history_category;
                -- 2026-10-09 (lane desktop-service-folder-hang, INV-2e): the rollup's time-range SELECT, its
                -- MIN(recorded_at) and both retention DELETEs filter on recorded_at alone.
                CREATE INDEX IF NOT EXISTS idx_wait_history_recorded
                    ON wait_stats_history (recorded_at);
                -- The window reader, its prior lookup and the compaction filter on server_name and a recorded_at range.
                CREATE INDEX IF NOT EXISTS idx_wait_history_server_recorded
                    ON wait_stats_history (server_name, recorded_at);
            ";
                cmd.ExecuteNonQuery();
            }
            // D1: an existing file gains the grain column once. NULL = a live 30 s row; a value = a compacted bucket.
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('wait_stats_history') WHERE name = 'covered_seconds';";
                if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                {
                    cmd.CommandText = "ALTER TABLE wait_stats_history ADD COLUMN covered_seconds REAL;";
                    cmd.ExecuteNonQuery();
                }
            }
            _logger.LogInformation("WaitStats history schema initialised");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialise wait_stats_history schema");
        }
    }

    public async Task RecordSnapshotAsync(string serverName, WaitStatsSnapshot snap, CancellationToken ct = default)
    {
        if (snap?.Deltas == null || snap.Deltas.Count == 0) return;
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO wait_stats_history
                    (server_name, recorded_at, wait_type, category,
                     delta_wait_ms, delta_tasks, delta_signal_ms, snapshot_id)
                VALUES
                    (@s, @t, @w, @c, @dw, @dt, @ds, @sid);
            ";
            var recordedAt = snap.RecordedAtUtc.ToString("o");
            foreach (var d in snap.Deltas)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@s", serverName);
                cmd.Parameters.AddWithValue("@t", recordedAt);
                cmd.Parameters.AddWithValue("@w", d.WaitType);
                cmd.Parameters.AddWithValue("@c", d.Category.ToString());
                cmd.Parameters.AddWithValue("@dw", d.DeltaWaitMs);
                cmd.Parameters.AddWithValue("@dt", d.DeltaTasks);
                cmd.Parameters.AddWithValue("@ds", d.DeltaSignalMs);
                cmd.Parameters.AddWithValue("@sid", snap.SnapshotId);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist wait-stats snapshot for {Server}", serverName);
        }
    }

    // ── The raw readers' SQL, one text each (lane wait-history-five-minute-sums, F12: WaitHistoryCompactionTests.S14 runs
    // EXPLAIN QUERY PLAN over these same constants, so a plan is read for the statement the product runs).

    internal const string WindowSelectSql = @"
                    SELECT snapshot_id, recorded_at, wait_type, category, delta_wait_ms, delta_tasks, delta_signal_ms, covered_seconds
                    FROM wait_stats_history
                    WHERE server_name = @s AND recorded_at >= @from AND recorded_at <= @to;";

    internal const string PriorLookupSql = @"
                    SELECT MAX(recorded_at) FROM wait_stats_history
                    WHERE server_name = @s AND recorded_at < @oldest;";

    internal const string PurgeSql = "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff;";

    /// <summary>The oldest raw row a purge has left to delete (S28: the start of its next one-hour batch).</summary>
    internal const string PurgeNextSql = "SELECT MIN(recorded_at) FROM wait_stats_history WHERE recorded_at < @cutoff;";

    /// <summary>
    /// Per-wait sums over the last <paramref name="minutes"/> for one server, for the wait analysis panel
    /// (lane live-wait-stats R3). The SQL reads EVERY row in the window, idle included, and never filters on the
    /// stored category: <see cref="SQLTriage.Data.Services.WaitAnalysis.WaitWindowSummer"/> drops idle waits by
    /// <see cref="WaitCategoryClassifier.IsIdleBenign"/> at read time (C2) and computes the covered minutes (C3).
    /// Null when no snapshot covers the window (fewer than two 30 s snapshots and no compacted row), or on any read
    /// failure: the caller then falls back to since-restart totals and says so. <paramref name="serverName"/> is the same
    /// string WaitStatsService records (an entry of ServerConnection.GetServerList(), which SelectedServerResolver also
    /// returns). A compacted 5-minute row is in the window when its recorded_at (the MAX of its source rows) is, so a
    /// window whose start is not on a 5-minute boundary may read one whole bucket at its start: never fewer rows than
    /// the 30 s rows it replaced (I1, F3).
    /// </summary>
    public HistoryRead<SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals?> GetWindowTotals(string serverName, int minutes)
    {
        if (string.IsNullOrWhiteSpace(serverName) || minutes <= 0)
            return HistoryRead.Read<SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals?>(null);
        try
        {
            var toUtc = Now();
            var fromUtc = toUtc.AddMinutes(-minutes);
            var rows = new List<SQLTriage.Data.Services.WaitAnalysis.WaitHistoryRow>();
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = WindowSelectSql;
                cmd.Parameters.AddWithValue("@s", serverName);
                cmd.Parameters.AddWithValue("@from", fromUtc.ToString("o"));
                cmd.Parameters.AddWithValue("@to", toUtc.ToString("o"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new SQLTriage.Data.Services.WaitAnalysis.WaitHistoryRow(
                        reader.GetString(0),
                        ParseUtc(reader.GetString(1)),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt64(4),
                        reader.GetInt64(5),
                        reader.GetInt64(6),
                        reader.IsDBNull(7) ? (double?)null : reader.GetDouble(7)));
                }
            }
            if (rows.Count == 0)
                return HistoryRead.Read<SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals?>(null);

            DateTime? prior = null;
            var oldest = rows.Min(r => r.RecordedAtUtc);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = PriorLookupSql;
                cmd.Parameters.AddWithValue("@s", serverName);
                cmd.Parameters.AddWithValue("@oldest", oldest.ToString("o"));
                var v = cmd.ExecuteScalar();
                if (v is string text)
                    prior = ParseUtc(text);
            }
            return HistoryRead.Read<SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals?>(
                SQLTriage.Data.Services.WaitAnalysis.WaitWindowSummer.Sum(rows, prior, _snapshotIntervalSeconds));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the wait window for {Server}", serverName);
            return HistoryRead.Failed<SQLTriage.Data.Services.WaitAnalysis.WaitWindowTotals?>(null, ex);
        }
    }

    private static DateTime ParseUtc(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    /// <summary>The raw retention purge (24 h timer). Purges only: the compaction runs on the rollup timer
    /// (<see cref="HistoricalPerformanceService.RunRollupAsync"/>, F5). Signature and the field <c>_retentionDays</c> are
    /// read by reflection in StoreIncrementalFormatTests (F16); any field it reads is null-tolerant there. It deletes in
    /// one-hour batches (<see cref="PurgeRawInBatches"/>, S28).</summary>
    private void PurgeOld()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            var purge = PurgeRawInBatches(conn, PurgeSql, Now().AddDays(-_retentionDays), PurgeTimeBudget);
            if (purge.Deleted > 0)
                _logger.LogInformation("Purged {Count} wait-stats rows older than {Days}d in {Batches} one-hour batch(es){More}",
                    purge.Deleted, _retentionDays, purge.Batches, purge.Finished ? "" : "; the rest at the next purge");
            // DE-C3: reclaim space after purge, through the one helper (census GovernanceHistoryPurgeVacuumCensusTests),
            // in guarded batches (D5/F8).
            var pages = SqliteIncrementalVacuum.Run(conn, conn.DataSource, SqliteCipherHelper.FreeDiskBytes);
            if (pages.Deferred)
                _logger.LogInformation("Wait-stats purge left {Left} free pages in the file ({Why}); the next purge returns them",
                    pages.Left, pages.Stop);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Wait-stats purge failed");
        }
    }

    // ── Batched raw purge (lane wait-history-five-minute-sums, gate G1, shape row S28) ──────────────────────────────

    /// <summary>One <see cref="PurgeRawInBatches"/> call starts no batch after this, past its first (S28).</summary>
    internal static readonly TimeSpan PurgeTimeBudget = TimeSpan.FromSeconds(20);

    /// <summary>What one batched raw purge did: rows deleted, batches (transactions) committed, the largest WAL file seen
    /// just before one of its checkpoints, and why it stopped early, if it did. That WAL figure is what one batch wrote,
    /// except that the first batch's also holds any frames the caller's earlier writes left un-truncated (in
    /// HistoricalPerformanceService.PurgeAsync, the compaction's, which runs just before it).</summary>
    internal readonly record struct RawPurgeResult(int Deleted, int Batches, long MaxWalBytes, bool OutOfTime, bool CheckpointBusy)
    {
        /// <summary>True when nothing older than the cutoff is left.</summary>
        public bool Finished => !OutOfTime && !CheckpointBusy;
    }

    /// <summary>
    /// S28: deletes the raw rows older than <paramref name="cutoffUtc"/> in BATCHES of at most one hour of recorded_at,
    /// oldest first: each batch is one <c>BEGIN IMMEDIATE</c> transaction running <paramref name="deleteSql"/> (the
    /// caller's own <c>DELETE FROM wait_stats_history WHERE recorded_at &lt; @cutoff</c> literal, bound to the batch's
    /// end, so GovernanceHistoryPurgeVacuumCensusTests sees the purge at the caller, which then returns the freed pages
    /// through SqliteIncrementalVacuum), then <c>PRAGMA wal_checkpoint(TRUNCATE)</c>. A busy checkpoint (a reader holds
    /// the WAL) stops it, and so does <paramref name="budget"/> (checked before every batch after the first, so each call
    /// makes progress); the next purge resumes from the oldest row left. Before this lane one DELETE removed every expired
    /// row at once: on the first purge after the update (days 8 to 14 of a 14-day file) that one statement wrote a
    /// 322,950,352-byte WAL on a copy of a live store (the gate's probe). A recorded_at that does not parse as a time is
    /// deleted with the rest of the expired rows in one batch. Guard: WaitHistoryCompactionTests S28.
    /// </summary>
    internal static RawPurgeResult PurgeRawInBatches(SqliteConnection conn, string deleteSql, DateTime cutoffUtc,
        TimeSpan budget, CancellationToken ct = default)
    {
        var cutoff = DateTime.SpecifyKind(cutoffUtc, DateTimeKind.Utc);
        var cutoffText = cutoff.ToString("o");
        var walPath = conn.DataSource + "-wal";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int deleted = 0, batches = 0;
        long maxWal = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? oldest;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = PurgeNextSql;
                cmd.Parameters.AddWithValue("@cutoff", cutoffText);
                oldest = cmd.ExecuteScalar() as string;
            }
            if (oldest == null) return new RawPurgeResult(deleted, batches, maxWal, OutOfTime: false, CheckpointBusy: false);
            if (batches > 0 && sw.Elapsed > budget)
                return new RawPurgeResult(deleted, batches, maxWal, OutOfTime: true, CheckpointBusy: false);

            DateTime at;
            try { at = ParseUtc(oldest); }
            catch (FormatException) { at = cutoff; }
            var hourEnd = DateTime.SpecifyKind(new DateTime(at.Year, at.Month, at.Day, at.Hour, 0, 0), DateTimeKind.Utc).AddHours(1);
            var to = hourEnd < cutoff ? hourEnd : cutoff;

            int n;
            using (var tx = conn.BeginTransaction(deferred: false))
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = deleteSql;
                del.Parameters.AddWithValue("@cutoff", to == cutoff ? cutoffText : to.ToString("o"));
                n = del.ExecuteNonQuery();
                tx.Commit();
            }
            deleted += n;
            batches++;

            if (File.Exists(walPath)) maxWal = Math.Max(maxWal, new FileInfo(walPath).Length);
            long busy;
            using (var cp = conn.CreateCommand())
            {
                cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var r = cp.ExecuteReader();
                busy = r.Read() && !r.IsDBNull(0) ? r.GetInt64(0) : 0;
            }
            if (busy != 0) return new RawPurgeResult(deleted, batches, maxWal, OutOfTime: false, CheckpointBusy: true);
            if (n == 0) return new RawPurgeResult(deleted, batches, maxWal, OutOfTime: false, CheckpointBusy: false);
        }
    }

    // ── Compaction (lane wait-history-five-minute-sums, D1/D2/R1/F4-F6/F14/F15/F23) ─────────────────────────────────

    /// <summary>The bucket width in seconds: 5-minute buckets on the UTC epoch (floor(epoch / 300) * 300).</summary>
    internal const int BucketSeconds = 300;

    /// <summary>A wait type whose 5-minute SUM of delta_wait_ms is under this is not kept once the bucket is compacted
    /// (the test is per wait type per bucket sum, never per sample; F14 keeps the bucket's largest type when all are under).</summary>
    internal const long KeepWaitMsFrom = 10;

    /// <summary>A compacted row's snapshot_id is this prefix plus its bucket's start epoch: deterministic, never a Guid.</summary>
    internal const string BucketIdPrefix = "b5:";

    /// <summary>One <see cref="CompactOld"/> call stops starting server-hours after this (F5).</summary>
    internal static readonly TimeSpan CompactionTimeBudget = TimeSpan.FromSeconds(20);

    // The unary + keeps the planner on idx_wait_history_recorded (a range on recorded_at) instead of a full scan of
    // idx_wait_history_server_recorded for the DISTINCT (EXPLAIN QUERY PLAN, WaitHistoryCompactionTests.S14).
    internal const string CompactServersSql = @"
                    SELECT DISTINCT +server_name AS server_name FROM wait_stats_history
                    WHERE recorded_at < @bound AND covered_seconds IS NULL;";

    internal const string CompactNextSql = @"
                    SELECT MIN(recorded_at) FROM wait_stats_history
                    WHERE server_name = @s AND recorded_at >= @from AND recorded_at < @bound AND covered_seconds IS NULL;";

    internal const string CompactHourSql = @"
                    SELECT snapshot_id, recorded_at, wait_type, category, delta_wait_ms, delta_tasks, delta_signal_ms, covered_seconds
                    FROM wait_stats_history
                    WHERE server_name = @s AND recorded_at >= @from AND recorded_at < @to;";

    internal const string CompactInsertSql = @"
                    INSERT INTO wait_stats_history
                        (server_name, recorded_at, wait_type, category, delta_wait_ms, delta_tasks, delta_signal_ms, snapshot_id, covered_seconds)
                    VALUES (@s, @t, @w, @c, @dw, @dt, @ds, @sid, @cov);";

    internal const string CompactDeleteSql = @"
                    DELETE FROM wait_stats_history
                    WHERE server_name = @s AND recorded_at >= @from AND recorded_at < @to AND covered_seconds IS NULL;";

    /// <summary>What one <see cref="CompactOld"/> call did.</summary>
    internal readonly record struct CompactionResult(int Buckets, int SourceRows, int RowsWritten, long DroppedWaitMs,
        int Transactions, bool OutOfTime);

    private sealed record HourRow(string SnapshotId, string AtText, DateTime At, string WaitType, string Category,
        long WaitMs, long Tasks, long SignalMs, double? Covered);

    /// <summary>
    /// D2: replaces, for every server, the 30 s rows (covered_seconds NULL) of every 5-minute UTC bucket whose END is at or
    /// before <paramref name="boundUtc"/> by ONE row per wait type: the sums of delta_wait_ms, delta_tasks and
    /// delta_signal_ms; covered_seconds = the sum of its source snapshots' gap-capped seconds exactly as
    /// <see cref="SQLTriage.Data.Services.WaitAnalysis.WaitWindowSummer"/> counts them (each measured against its own
    /// predecessor, possibly outside the bucket; a source snapshot with no predecessor for the server keeps its deltas out
    /// and adds no seconds, as the summer drops it, F4); recorded_at = the MAX recorded_at of the source rows (so the next
    /// live row's gap is unchanged); snapshot_id = <see cref="BucketIdPrefix"/> + the bucket's start epoch; category =
    /// that wait type's latest source row. A wait type whose bucket sum is under <see cref="KeepWaitMsFrom"/> ms is not
    /// written; when every type is under, the largest is kept (ties by ordinal name, F14), so a bucket keeps its seconds.
    /// <para>R1/F6: the caller passes the window start its own hourly rollup pass returned in the same run, so a row is
    /// compacted only after the rollup has consumed it (and the rollup reads only covered_seconds NULL rows, F7).</para>
    /// <para>One <c>BEGIN IMMEDIATE</c> transaction per server-hour, oldest first, the source SELECT inside it (F23),
    /// until nothing is eligible or <paramref name="budget"/> is spent. A bucket that already has a compacted row for the
    /// server is skipped and any stray 30 s rows in it stay live (F15): a second process running the same compaction
    /// writes nothing, and the plain INSERT plus the primary key refuse a duplicate bucket row (S7).</para>
    /// <para>S6b: rows are bucketed by their recorded_at VALUE; a clock that stepped back puts a row in an earlier
    /// bucket, never a crash. Guard: WaitHistoryCompactionTests.</para>
    /// </summary>
    internal static CompactionResult CompactOld(SqliteConnection conn, DateTime boundUtc, double intervalSeconds,
        TimeSpan budget, CancellationToken ct = default)
    {
        var bound = BucketStart(DateTime.SpecifyKind(boundUtc, DateTimeKind.Utc));
        var boundText = bound.ToString("o");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int buckets = 0, sourceRows = 0, written = 0, transactions = 0;
        long dropped = 0;

        var servers = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = CompactServersSql;
            cmd.Parameters.AddWithValue("@bound", boundText);
            using var r = cmd.ExecuteReader();
            while (r.Read()) servers.Add(r.GetString(0));
        }

        foreach (var server in servers.OrderBy(s => s, StringComparer.Ordinal))
        {
            var cursor = NextLive(conn, null, server, DateTime.MinValue, boundText);
            while (cursor != null)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.Elapsed > budget)
                    return new CompactionResult(buckets, sourceRows, written, dropped, transactions, OutOfTime: true);
                var hourStart = DateTime.SpecifyKind(
                    new DateTime(cursor.Value.Year, cursor.Value.Month, cursor.Value.Day, cursor.Value.Hour, 0, 0), DateTimeKind.Utc);
                var hourEnd = hourStart.AddHours(1) < bound ? hourStart.AddHours(1) : bound;

                using (var tx = conn.BeginTransaction(deferred: false))
                {
                    var rows = ReadHour(conn, tx, server, hourStart, hourEnd);
                    DateTime? prior = null;
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = PriorLookupSql;
                        cmd.Parameters.AddWithValue("@s", server);
                        cmd.Parameters.AddWithValue("@oldest", hourStart.ToString("o"));
                        if (cmd.ExecuteScalar() is string text) prior = ParseUtc(text);
                    }

                    // Every snapshot in the hour, live and compacted, in time order: each source's predecessor comes from here.
                    var timeline = rows.GroupBy(r => r.SnapshotId, StringComparer.Ordinal)
                        .Select(g => (Id: g.Key, At: g.Min(r => r.At), Compacted: g.Any(r => r.Covered.HasValue)))
                        .OrderBy(s => s.At).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
                    var previousOf = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
                    for (int i = 0; i < timeline.Count; i++)
                        previousOf[timeline[i].Id] = i > 0 ? timeline[i - 1].At : prior;
                    var compactedBuckets = new HashSet<long>(timeline.Where(s => s.Compacted).Select(s => BucketEpoch(s.At)));

                    foreach (var bucket in rows.Where(r => !r.Covered.HasValue)
                                 .GroupBy(r => BucketEpoch(r.At)).OrderBy(g => g.Key))
                    {
                        if (compactedBuckets.Contains(bucket.Key)) continue;   // F15: compacted already; strays stay live

                        double covered = 0;
                        var counted = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var snap in bucket.GroupBy(r => r.SnapshotId, StringComparer.Ordinal)
                                     .Select(g => (Id: g.Key, At: g.Min(r => r.At))))
                        {
                            var previous = previousOf[snap.Id];
                            if (previous == null) continue;   // F4: no predecessor for this server: deltas left out, as the summer does
                            covered += SQLTriage.Data.Services.WaitAnalysis.WaitWindowSummer.CappedGapSeconds(previous.Value, snap.At, intervalSeconds);
                            counted.Add(snap.Id);
                        }

                        var latest = bucket.OrderBy(r => r.At).ThenBy(r => r.SnapshotId, StringComparer.Ordinal).Last();
                        var perType = bucket.GroupBy(r => r.WaitType, StringComparer.Ordinal)
                            .Select(g =>
                            {
                                var c = g.Where(r => counted.Contains(r.SnapshotId)).ToList();
                                return (Type: g.Key,
                                        Category: g.OrderBy(r => r.At).Last().Category,
                                        WaitMs: c.Sum(r => r.WaitMs), Tasks: c.Sum(r => r.Tasks), SignalMs: c.Sum(r => r.SignalMs));
                            })
                            .ToList();
                        var keep = perType.Where(t => t.WaitMs >= KeepWaitMsFrom).ToList();
                        if (keep.Count == 0)
                            keep = perType.OrderByDescending(t => t.WaitMs).ThenBy(t => t.Type, StringComparer.Ordinal).Take(1).ToList();
                        dropped += perType.Where(t => !keep.Contains(t)).Sum(t => t.WaitMs);

                        var bucketStart = DateTime.UnixEpoch.AddSeconds(bucket.Key);
                        using (var ins = conn.CreateCommand())
                        {
                            ins.Transaction = tx;
                            ins.CommandText = CompactInsertSql;
                            foreach (var t in keep)
                            {
                                ins.Parameters.Clear();
                                ins.Parameters.AddWithValue("@s", server);
                                ins.Parameters.AddWithValue("@t", latest.AtText);
                                ins.Parameters.AddWithValue("@w", t.Type);
                                ins.Parameters.AddWithValue("@c", t.Category);
                                ins.Parameters.AddWithValue("@dw", t.WaitMs);
                                ins.Parameters.AddWithValue("@dt", t.Tasks);
                                ins.Parameters.AddWithValue("@ds", t.SignalMs);
                                ins.Parameters.AddWithValue("@sid", BucketIdPrefix + bucket.Key.ToString(CultureInfo.InvariantCulture));
                                ins.Parameters.AddWithValue("@cov", covered);
                                ins.ExecuteNonQuery();
                                written++;
                            }
                        }
                        using (var del = conn.CreateCommand())
                        {
                            del.Transaction = tx;
                            del.CommandText = CompactDeleteSql;
                            del.Parameters.AddWithValue("@s", server);
                            del.Parameters.AddWithValue("@from", bucketStart.ToString("o"));
                            del.Parameters.AddWithValue("@to", bucketStart.AddSeconds(BucketSeconds).ToString("o"));
                            sourceRows += del.ExecuteNonQuery();
                        }
                        buckets++;
                    }
                    tx.Commit();
                    transactions++;
                }
                cursor = NextLive(conn, null, server, hourEnd, boundText);
            }
        }
        return new CompactionResult(buckets, sourceRows, written, dropped, transactions, OutOfTime: false);
    }

    private static DateTime? NextLive(SqliteConnection conn, SqliteTransaction? tx, string server, DateTime fromUtc, string boundText)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = CompactNextSql;
        cmd.Parameters.AddWithValue("@s", server);
        cmd.Parameters.AddWithValue("@from", fromUtc == DateTime.MinValue ? "" : DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).ToString("o"));
        cmd.Parameters.AddWithValue("@bound", boundText);
        return cmd.ExecuteScalar() is string text ? ParseUtc(text) : null;
    }

    private static List<HourRow> ReadHour(SqliteConnection conn, SqliteTransaction tx, string server, DateTime fromUtc, DateTime toUtc)
    {
        var rows = new List<HourRow>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = CompactHourSql;
        cmd.Parameters.AddWithValue("@s", server);
        cmd.Parameters.AddWithValue("@from", fromUtc.ToString("o"));
        cmd.Parameters.AddWithValue("@to", toUtc.ToString("o"));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var atText = r.GetString(1);
            rows.Add(new HourRow(r.GetString(0), atText, ParseUtc(atText), r.GetString(2), r.GetString(3),
                r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.IsDBNull(7) ? (double?)null : r.GetDouble(7)));
        }
        return rows;
    }

    /// <summary>The start epoch (seconds, UTC) of the 5-minute bucket that holds <paramref name="utc"/> (S6: the UTC
    /// epoch, so a daylight-saving change moves nothing).</summary>
    internal static long BucketEpoch(DateTime utc)
    {
        var seconds = (long)Math.Floor((DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds);
        return seconds - (((seconds % BucketSeconds) + BucketSeconds) % BucketSeconds);
    }

    private static DateTime BucketStart(DateTime utc) =>
        DateTime.SpecifyKind(DateTime.UnixEpoch.AddSeconds(BucketEpoch(utc)), DateTimeKind.Utc);

    public void Dispose() => _purgeTimer?.Dispose();
}

public class WaitStatsSnapshot
{
    public string SnapshotId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime RecordedAtUtc { get; set; } = DateTime.UtcNow;
    public List<WaitDelta> Deltas { get; set; } = new();
}

public class WaitDelta
{
    public string WaitType { get; set; } = "";
    public WaitCategory Category { get; set; }
    public long DeltaWaitMs { get; set; }
    public long DeltaTasks { get; set; }
    public long DeltaSignalMs { get; set; }
}
