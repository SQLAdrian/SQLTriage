/* In the name of God, the Merciful, the Compassionate */
/*
 * HistoricalPerformanceService — hourly + daily rollup of wait-stats raw history.
 *
 * Reads from wait_stats_history (WaitStatsHistoryService) and aggregates into
 * wait_stats_hourly and wait_stats_daily in the same governance-history.db.
 *
 * Retention (defaults): raw 7 d (lane wait-history-five-minute-sums, F17; was 14), hourly 90 d, daily 365 d.
 * Background loop ticks every hour; each tick catches up from the data's watermark (INV-2 below), then compacts the
 * raw rows the pass has consumed into 5-minute rows (WaitStatsHistoryService.CompactOld), then purges.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

// ── Public DTOs ─────────────────────────────────────────────────────────────

public class HourlyWaitStat
{
    public string ServerName { get; set; } = "";
    public DateTime HourUtc { get; set; }
    public string WaitType { get; set; } = "";
    public double AvgWaitMs { get; set; }
    public double MaxWaitMs { get; set; }
    public int SampleCount { get; set; }
}

public class DailyWaitStat
{
    public string ServerName { get; set; } = "";
    public DateTime DayUtc { get; set; }
    public string WaitType { get; set; } = "";
    public double AvgWaitMs { get; set; }
    public double MaxWaitMs { get; set; }
    public int SampleCount { get; set; }
}

/// <summary>One bucket (hour or UTC day) of a server's CPU history, derived at read from the stored sums and maxima (R1),
/// clamped to 0..100 with SQL Server never above the whole machine (C2). <see cref="BusyAvg"/> and <see cref="BusyMax"/>
/// are null when the bucket holds a sample with no idle figure (a Linux server, C11).</summary>
public sealed record CpuHistoryPoint(DateTime BucketUtc, int Samples, double SqlAvg, double SqlMax, double? BusyAvg, double? BusyMax);

/// <summary>What one CPU history write did: rows offered, rows written (the ring mark or the 30 s rule kept), and whether
/// the write failed and wrote nothing (E2).</summary>
internal sealed record CpuWriteResult(int Offered, int Written, bool Failed);

/// <summary>One bucket (an hour or a UTC day) of one drive's activity (lane live-timeline-drive-capture-4c, step 4c): the
/// sums of the bucket's reads as the server counted them, the seconds those reads covered (server ms_ticks), the worst
/// single read's ms per read and ms per write (null when no read of the bucket had any), the drive's size and free space
/// as last mapped with that mapping's server time, and how many file reads were counted, could not be placed on a drive,
/// or were skipped as new or reset. ms per read is StallReadMs / Reads, and only where Reads is above 0.</summary>
public sealed record DriveHistoryPoint(DateTime BucketUtc, int Samples, long Reads, long Writes, long ReadBytes, long WriteBytes,
    long StallReadMs, long StallWriteMs, double CoveredSeconds, double? WorstReadMs, double? WorstWriteMs,
    long? TotalBytes, long? AvailableBytes, DateTime? FreeUtc, long FilesCounted, long FilesUnplaced, long FilesSkipped);

/// <summary>The drives a server has history for in a range, in name order, with the newest drive read's two statuses (the
/// server's own numbers: 1 read, 2 failed, 4 not permitted; null: no read has answered yet) and how many files that read
/// could not place on a drive.</summary>
public sealed record DriveVolumes(IReadOnlyList<string> Volumes, int? IoStatus, int? VolStatus, int UnplacedLast);

/// <summary>What the collector reads before a server's batches: the volume cursor (@vol_skip) and when the CPU batch last
/// answered, on the server's clock and on the app's.</summary>
internal sealed record DriveServerState(int VolSkip, DateTime? CpuReadUtc, DateTime? CpuReadAppUtc);

/// <summary>What one drive history write did: raw rows written (one per volume), file reads it could not place on a drive
/// (and how many of those because their folder's volume call failed), whether every baseline restarted, the span when it
/// restarted for being over the limit (S16b), and whether the write failed and wrote nothing (S27).</summary>
internal sealed record DriveWriteResult(int Rows, int Unplaced, int NoVolume, bool Restarted, double? GapSeconds, bool Failed);

// ── Service ──────────────────────────────────────────────────────────────────

public sealed class HistoricalPerformanceService : IDisposable
{
    private readonly ILogger<HistoricalPerformanceService> _logger;
    private readonly string _connectionString;

    private readonly int _rawRetentionDays;
    private readonly int _hourlyRetentionDays;
    private readonly int _dailyRetentionDays;

    /// <summary>The writer's cadence (WaitStats:SnapshotIntervalSeconds, default 30): the compaction's gap cap, the same
    /// one the window reader uses (lane wait-history-five-minute-sums, D3).</summary>
    private readonly int _snapshotIntervalSeconds;

    private readonly System.Timers.Timer _rollupTimer;

    // ── Constructor ──────────────────────────────────────────────────────────

    public HistoricalPerformanceService(
        ILogger<HistoricalPerformanceService> logger,
        int rawRetentionDays = 7,
        int hourlyRetentionDays = 90,
        int dailyRetentionDays = 365,
        string? dbPath = null,
        int snapshotIntervalSeconds = 30)
    {
        _logger = logger;
        _rawRetentionDays = rawRetentionDays;
        _snapshotIntervalSeconds = snapshotIntervalSeconds;
        _hourlyRetentionDays = hourlyRetentionDays;
        _dailyRetentionDays = dailyRetentionDays;

        var resolvedPath = dbPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "governance-history.db");
        _connectionString = $"Data Source={resolvedPath};Mode=ReadWriteCreate;Cache=Shared";

        InitializeSchema();
        InitializeCpuSchema();
        InitializeOwnImpactSchema();
        InitializeDriveSchema();

        // Tick every hour. The initial rollup is kicked explicitly at app startup
        // (App.xaml.cs) so the hourly/daily tables populate from already-collected
        // raw snapshots immediately rather than waiting a full hour for the first tick.
        _rollupTimer = new System.Timers.Timer(TimeSpan.FromHours(1).TotalMilliseconds);
        _rollupTimer.Elapsed += (_, _) => _ = RunRollupAsync(CancellationToken.None);
        _rollupTimer.Start();
    }

    // ── Schema ───────────────────────────────────────────────────────────────

    private void InitializeSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                PRAGMA auto_vacuum=INCREMENTAL;

                CREATE TABLE IF NOT EXISTS wait_stats_hourly (
                    server_name      TEXT    NOT NULL,
                    hour_utc         TEXT    NOT NULL,
                    wait_type        TEXT    NOT NULL,
                    avg_wait_time_ms REAL    NOT NULL,
                    max_wait_time_ms REAL    NOT NULL,
                    sample_count     INTEGER NOT NULL,
                    PRIMARY KEY (server_name, hour_utc, wait_type)
                );

                CREATE INDEX IF NOT EXISTS idx_wait_hourly_server_hour
                    ON wait_stats_hourly (server_name, hour_utc DESC);

                CREATE TABLE IF NOT EXISTS wait_stats_daily (
                    server_name      TEXT    NOT NULL,
                    day_utc          TEXT    NOT NULL,
                    wait_type        TEXT    NOT NULL,
                    avg_wait_time_ms REAL    NOT NULL,
                    max_wait_time_ms REAL    NOT NULL,
                    sample_count     INTEGER NOT NULL,
                    PRIMARY KEY (server_name, day_utc, wait_type)
                );

                CREATE INDEX IF NOT EXISTS idx_wait_daily_server_day
                    ON wait_stats_daily (server_name, day_utc DESC);
            ";
            cmd.ExecuteNonQuery();
            _logger.LogInformation("[ROLLUP] Historical performance schema initialised (hourly + daily tables)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ROLLUP] Failed to initialise historical performance schema");
        }
    }

    // ── CPU history (lane resource-history-capture, 2026-11-20) ───────────────
    //
    // R1: raw rows hold SQL % and idle % as the server sent them; the hourly and daily rows hold samples, sums and maxima,
    // never an average (derived at read). R2: a gap is no row. R3: a ring record is stored once: inside one SQL Server run
    // by its own ring timestamp against the stored mark (cpu_ring_mark, one row per server), else by the 30 s rule
    // (CpuRingRecord.SelectNew), both inside the write's own transaction, INSERT OR IGNORE behind them. R7: the three
    // retentions this service already holds; a mark goes with its server's last cpu_history row.
    // Its OWN DDL literal with no CREATE INDEX (IndexDdlEmissionCensusTests: a literal with index DDL would need a frozen
    // row); the primary keys serve every read here. cpu_hourly, cpu_daily and cpu_ring_mark are registered in
    // CacheKeyRowIdentityCensusTests.ReviewedTables (INSERT OR REPLACE); cpu_history is INSERT OR IGNORE and has no row.

    internal const string CpuSchemaSql = @"
                CREATE TABLE IF NOT EXISTS cpu_history (
                    server_name  TEXT    NOT NULL,
                    sample_utc   TEXT    NOT NULL,
                    sql_pct      INTEGER NOT NULL,
                    idle_pct     INTEGER,
                    PRIMARY KEY (server_name, sample_utc)
                );

                CREATE TABLE IF NOT EXISTS cpu_hourly (
                    server_name  TEXT    NOT NULL,
                    hour_utc     TEXT    NOT NULL,
                    samples      INTEGER NOT NULL,
                    sql_pct_sum  INTEGER NOT NULL,
                    sql_pct_max  INTEGER NOT NULL,
                    idle_pct_sum INTEGER,
                    busy_pct_max INTEGER,
                    PRIMARY KEY (server_name, hour_utc)
                );

                CREATE TABLE IF NOT EXISTS cpu_daily (
                    server_name  TEXT    NOT NULL,
                    day_utc      TEXT    NOT NULL,
                    samples      INTEGER NOT NULL,
                    sql_pct_sum  INTEGER NOT NULL,
                    sql_pct_max  INTEGER NOT NULL,
                    idle_pct_sum INTEGER,
                    busy_pct_max INTEGER,
                    PRIMARY KEY (server_name, day_utc)
                );

                CREATE TABLE IF NOT EXISTS cpu_ring_mark (
                    server_name  TEXT    NOT NULL PRIMARY KEY,
                    run_id       TEXT    NOT NULL,
                    ring_ms      INTEGER NOT NULL
                );
            ";

    private void InitializeCpuSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = CpuSchemaSql;
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ROLLUP] Failed to initialise the CPU history tables");
        }
    }

    internal const string CpuNewestSql = "SELECT MAX(sample_utc) FROM cpu_history WHERE server_name = @s;";

    internal const string CpuInsertSql =
        "INSERT OR IGNORE INTO cpu_history (server_name, sample_utc, sql_pct, idle_pct) VALUES (@s, @t, @p, @i);";

    internal const string CpuMarkReadSql = "SELECT run_id, ring_ms FROM cpu_ring_mark WHERE server_name = @s;";

    /// <summary>One row per server (key server_name): the run last read and the highest ring timestamp that read saw.</summary>
    internal const string CpuMarkWriteSql =
        "INSERT OR REPLACE INTO cpu_ring_mark (server_name, run_id, ring_ms) VALUES (@s, @r, @m);";

    /// <summary>Re-aggregates ONE hour of one server from cpu_history. The idle sum and the busiest minute are NULL unless
    /// every sample of the hour has an idle figure.</summary>
    internal const string CpuHourlyRollupSql = @"
                INSERT OR REPLACE INTO cpu_hourly
                    (server_name, hour_utc, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max)
                SELECT server_name, @h, COUNT(*), SUM(sql_pct), MAX(sql_pct),
                       CASE WHEN COUNT(idle_pct) = COUNT(*) THEN SUM(idle_pct) END,
                       CASE WHEN COUNT(idle_pct) = COUNT(*) THEN MAX(100 - idle_pct) END
                FROM cpu_history
                WHERE server_name = @s AND sample_utc >= @from AND sample_utc < @to
                GROUP BY server_name;";

    /// <summary>Re-aggregates ONE UTC day of one server from cpu_hourly (sums of sums, maxima of maxima).</summary>
    internal const string CpuDailyRollupSql = @"
                INSERT OR REPLACE INTO cpu_daily
                    (server_name, day_utc, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max)
                SELECT server_name, @d, SUM(samples), SUM(sql_pct_sum), MAX(sql_pct_max),
                       CASE WHEN COUNT(idle_pct_sum) = COUNT(*) THEN SUM(idle_pct_sum) END,
                       CASE WHEN COUNT(busy_pct_max) = COUNT(*) THEN MAX(busy_pct_max) END
                FROM cpu_hourly
                WHERE server_name = @s AND hour_utc >= @from AND hour_utc < @to
                GROUP BY server_name;";

    /// <summary>Test seam (E2): thrown inside the write's transaction after the rows are inserted, before the rollup.
    /// Production never sets it.</summary>
    internal Action? CpuWriteFaultForTests { get; set; }

    /// <summary>
    /// Stores one read's CPU samples (oldest first) for <paramref name="serverName"/> in ONE transaction: reads the ring
    /// mark and the newest stored second (R6), keeps only the samples <see cref="CpuRingRecord.SelectNew"/> calls new (the
    /// mark inside one run, else the 30 s rule), inserts them (INSERT OR IGNORE), re-aggregates every hour they touch from
    /// cpu_history and every UTC day those hours touch from cpu_hourly, then, when <paramref name="runId"/> is not empty,
    /// writes the mark (the run and the highest ring timestamp among ALL samples offered), new samples or none. Never the
    /// wait rollup's watermark: a record arrives up to 256 minutes late. A failure rolls everything back, the mark too,
    /// logs one Warning and returns Failed; the next read offers the same records again (E2, C18).
    /// Caller: ResourceHistoryCollectorService.CollectServerAsync. Tests: CpuHistoryStoreTests.
    /// </summary>
    internal CpuWriteResult WriteCpuSamples(string serverName, IReadOnlyList<CpuSample> oldestFirst, string? runId = null)
    {
        if (oldestFirst.Count == 0) return new CpuWriteResult(0, 0, false);
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var tx = conn.BeginTransaction();   // BEGIN IMMEDIATE: the newest read and the writes are one unit (C12)

            DateTime? newest = null;
            using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = CpuNewestSql;
                q.Parameters.AddWithValue("@s", serverName);
                if (q.ExecuteScalar() is string s) newest = CpuRingRecord.ParseKey(s);
            }
            CpuRingMark? mark = null;
            using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = CpuMarkReadSql;
                q.Parameters.AddWithValue("@s", serverName);
                using var mr = q.ExecuteReader();
                if (mr.Read()) mark = new CpuRingMark(mr.GetString(0), mr.GetInt64(1));
            }

            var accepted = CpuRingRecord.SelectNew(oldestFirst, newest, mark, runId);
            var written = 0;
            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = CpuInsertSql;
                var ps = ins.Parameters.AddWithValue("@s", serverName);
                var pt = ins.Parameters.Add("@t", SqliteType.Text);
                var pp = ins.Parameters.Add("@p", SqliteType.Integer);
                var pi = ins.Parameters.Add("@i", SqliteType.Integer);
                foreach (var sample in accepted)
                {
                    pt.Value = CpuRingRecord.SecondKey(sample.SampleUtc);
                    pp.Value = sample.SqlPct;
                    pi.Value = sample.IdlePct.HasValue ? sample.IdlePct.Value : DBNull.Value;
                    written += ins.ExecuteNonQuery();
                }
            }

            CpuWriteFaultForTests?.Invoke();

            // The rollup: every hour the new rows touch, then every UTC day those hours touch (F4: late rows land in
            // their own hour, whatever its age).
            var hours = accepted.Select(a => CpuRingRecord.HourKey(a.SampleUtc)).Distinct(StringComparer.Ordinal).ToList();
            using (var h = conn.CreateCommand())
            {
                h.Transaction = tx;
                h.CommandText = CpuHourlyRollupSql;
                h.Parameters.AddWithValue("@s", serverName);
                var ph = h.Parameters.Add("@h", SqliteType.Text);
                var pf = h.Parameters.Add("@from", SqliteType.Text);
                var pto = h.Parameters.Add("@to", SqliteType.Text);
                foreach (var hour in hours)
                {
                    var start = CpuRingRecord.ParseKey(hour);
                    ph.Value = hour;
                    pf.Value = CpuRingRecord.SecondKey(start);
                    pto.Value = CpuRingRecord.SecondKey(start.AddHours(1));
                    h.ExecuteNonQuery();
                }
            }
            var days = hours.Select(k => CpuRingRecord.DayKey(CpuRingRecord.ParseKey(k))).Distinct(StringComparer.Ordinal).ToList();
            using (var d = conn.CreateCommand())
            {
                d.Transaction = tx;
                d.CommandText = CpuDailyRollupSql;
                d.Parameters.AddWithValue("@s", serverName);
                var pd = d.Parameters.Add("@d", SqliteType.Text);
                var pf = d.Parameters.Add("@from", SqliteType.Text);
                var pto = d.Parameters.Add("@to", SqliteType.Text);
                foreach (var day in days)
                {
                    var start = CpuRingRecord.ParseKey(day);
                    pd.Value = day;
                    pf.Value = CpuRingRecord.HourKey(start);
                    pto.Value = CpuRingRecord.HourKey(start.AddDays(1));
                    d.ExecuteNonQuery();
                }
            }

            // The mark (C13 to C18): this read's run and the highest ring timestamp it saw, written even when nothing was new.
            if (!string.IsNullOrEmpty(runId))
            {
                using var m = conn.CreateCommand();
                m.Transaction = tx;
                m.CommandText = CpuMarkWriteSql;
                m.Parameters.AddWithValue("@s", serverName);
                m.Parameters.AddWithValue("@r", runId);
                m.Parameters.AddWithValue("@m", oldestFirst.Max(x => x.RingMs));
                m.ExecuteNonQuery();
            }

            tx.Commit();
            return new CpuWriteResult(oldestFirst.Count, written, false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CPU-HISTORY] Storing {N} CPU sample(s) for {Server} failed; nothing was written, the next read retries",
                oldestFirst.Count, serverName);
            return new CpuWriteResult(oldestFirst.Count, 0, true);
        }
    }

    // ── Own impact (lane service-heavy-collectors-cadence-and-history-size, Part G; meta BRIEF-2026-11-23-own-impact-part-g.md,
    // critic ruling C2-11 is the table) ──────────────────────────────────────────────────────────────────────────────────────
    //
    // ONE row per server per finished UTC hour (I1, I6: at most 24 rows per server per day). hour_utc = CpuRingRecord.SecondKey of
    // the hour's start, the format the purge cutoff compares. Written with a plain INSERT ... ON CONFLICT DO UPDATE (never INSERT
    // OR REPLACE, so CacheKeyRowIdentityCensusTests needs no row); no index beyond the primary key (IndexDdlEmissionCensusTests:
    // none). Purged with cpu_hourly's retention (Historical:HourlyRetentionDays) in PurgeAsync, before the one vacuum helper
    // (GovernanceHistoryPurgeVacuumCensusTests). Tests: OwnImpactStoreTests.

    internal const string OwnImpactSchemaSql = @"
                CREATE TABLE IF NOT EXISTS own_impact_hourly (
                    server_name            TEXT    NOT NULL,
                    hour_utc               TEXT    NOT NULL,
                    status                 TEXT    NOT NULL,
                    measured_by            TEXT    NOT NULL,
                    samples                INTEGER NOT NULL,
                    covered_seconds        INTEGER NOT NULL,
                    partial                INTEGER NOT NULL,
                    state_after            TEXT    NOT NULL,
                    process_cpu_ms         INTEGER,
                    computer_cpu_ms        INTEGER,
                    all_cpu_ms             INTEGER,
                    method_cpu_ms          INTEGER,
                    server_process_cpu_ms  INTEGER,
                    server_sched_cpu_ms    INTEGER,
                    computer_logical_reads INTEGER,
                    computer_elapsed_ms    INTEGER,
                    computer_tempdb_pages  INTEGER,
                    computer_max_grant_kb  INTEGER,
                    computer_max_sessions  INTEGER,
                    all_max_sessions       INTEGER,
                    top3_json              TEXT,
                    server_cpu_count       INTEGER,
                    PRIMARY KEY (server_name, hour_utc)
                );
            ";

    private void InitializeOwnImpactSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = OwnImpactSchemaSql;
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ROLLUP] Failed to initialise the own impact table");
        }
    }

    private const string OwnImpactColumns =
        "server_name, hour_utc, status, measured_by, samples, covered_seconds, partial, state_after, process_cpu_ms, computer_cpu_ms, "
        + "all_cpu_ms, method_cpu_ms, server_process_cpu_ms, server_sched_cpu_ms, computer_logical_reads, computer_elapsed_ms, "
        + "computer_tempdb_pages, computer_max_grant_kb, computer_max_sessions, all_max_sessions, top3_json, server_cpu_count";

    internal const string OwnImpactUpsertSql =
        // The column list is spelled out (not OwnImpactColumns) so no DDL/INSERT line is built from a hole
        // (LiveQueriesPanelProvisioningRemovedTests.NoProductSourceBuildsDdlFromAnIdentifierHoleOutsideTheAllowlist);
        // OwnImpactStoreTests round-trips every column, so the two lists cannot drift silently.
        "INSERT INTO own_impact_hourly (server_name, hour_utc, status, measured_by, samples, covered_seconds, partial, state_after, "
        + "process_cpu_ms, computer_cpu_ms, all_cpu_ms, method_cpu_ms, server_process_cpu_ms, server_sched_cpu_ms, computer_logical_reads, "
        + "computer_elapsed_ms, computer_tempdb_pages, computer_max_grant_kb, computer_max_sessions, all_max_sessions, top3_json, server_cpu_count) "
        + "VALUES (@s, @h, @status, @by, @samples, @covered, @partial, @state, "
        + "@pcpu, @ccpu, @acpu, @mcpu, @spcpu, @sscpu, @reads, @elapsed, @tempdb, @grant, @csess, @asess, @top3, @cpus) "
        + "ON CONFLICT(server_name, hour_utc) DO UPDATE SET status = excluded.status, measured_by = excluded.measured_by, "
        + "samples = excluded.samples, covered_seconds = excluded.covered_seconds, partial = excluded.partial, state_after = excluded.state_after, "
        + "process_cpu_ms = excluded.process_cpu_ms, computer_cpu_ms = excluded.computer_cpu_ms, all_cpu_ms = excluded.all_cpu_ms, "
        + "method_cpu_ms = excluded.method_cpu_ms, server_process_cpu_ms = excluded.server_process_cpu_ms, "
        + "server_sched_cpu_ms = excluded.server_sched_cpu_ms, computer_logical_reads = excluded.computer_logical_reads, "
        + "computer_elapsed_ms = excluded.computer_elapsed_ms, computer_tempdb_pages = excluded.computer_tempdb_pages, "
        + "computer_max_grant_kb = excluded.computer_max_grant_kb, computer_max_sessions = excluded.computer_max_sessions, "
        + "all_max_sessions = excluded.all_max_sessions, top3_json = excluded.top3_json, server_cpu_count = excluded.server_cpu_count;";

    /// <summary>
    /// Stores one finished hour of one server (C2-11): ONE row per (server_name, hour_utc), the server keyed by its configured
    /// name (S24). A failure writes nothing, logs one Warning and returns false; the hour is not retried (the collector holds
    /// no closed hour). Caller: OwnImpactCollectorService. Tests: OwnImpactStoreTests.
    /// </summary>
    internal bool WriteOwnImpactHour(OwnImpactHourRow row)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = OwnImpactUpsertSql;
            static object Db(object? v) => v ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@s", row.ServerName);
            cmd.Parameters.AddWithValue("@h", CpuRingRecord.SecondKey(row.HourUtc));
            cmd.Parameters.AddWithValue("@status", row.Status);
            cmd.Parameters.AddWithValue("@by", row.MeasuredBy);
            cmd.Parameters.AddWithValue("@samples", row.Samples);
            cmd.Parameters.AddWithValue("@covered", row.CoveredSeconds);
            cmd.Parameters.AddWithValue("@partial", row.Partial ? 1 : 0);
            cmd.Parameters.AddWithValue("@state", row.StateAfter);
            cmd.Parameters.AddWithValue("@pcpu", Db(row.ProcessCpuMs));
            cmd.Parameters.AddWithValue("@ccpu", Db(row.ComputerCpuMs));
            cmd.Parameters.AddWithValue("@acpu", Db(row.AllCpuMs));
            cmd.Parameters.AddWithValue("@mcpu", Db(row.MethodCpuMs));
            cmd.Parameters.AddWithValue("@spcpu", Db(row.ServerProcessCpuMs));
            cmd.Parameters.AddWithValue("@sscpu", Db(row.ServerSchedCpuMs));
            cmd.Parameters.AddWithValue("@reads", Db(row.ComputerLogicalReads));
            cmd.Parameters.AddWithValue("@elapsed", Db(row.ComputerElapsedMs));
            cmd.Parameters.AddWithValue("@tempdb", Db(row.ComputerTempdbPages));
            cmd.Parameters.AddWithValue("@grant", Db(row.ComputerMaxGrantKb));
            cmd.Parameters.AddWithValue("@csess", Db(row.ComputerMaxSessions));
            cmd.Parameters.AddWithValue("@asess", Db(row.AllMaxSessions));
            cmd.Parameters.AddWithValue("@top3", Db(row.Top3Json));
            cmd.Parameters.AddWithValue("@cpus", Db(row.ServerCpuCount));
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[OWN-IMPACT] Storing the hour {Hour:o} for {Server} failed; that hour has no row", row.HourUtc, row.ServerName);
            return false;
        }
    }

    /// <summary>
    /// One server's own-impact hour rows whose hour starts in [fromUtc, toUtc], oldest first. CouldNotRead when the store
    /// failed (INV-H2), so a page or a report never shows "nothing stored" for a failed read (C1-10). Census:
    /// HistoryReadCensusTests. Tests: OwnImpactStoreTests.
    /// </summary>
    public HistoryRead<IReadOnlyList<OwnImpactHourRow>> TryGetOwnImpactHours(string serverName, DateTime fromUtc, DateTime toUtc)
    {
        var rows = new List<OwnImpactHourRow>();
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT " + OwnImpactColumns + " FROM own_impact_hourly "
                + "WHERE server_name = @s AND hour_utc >= @from AND hour_utc <= @to ORDER BY hour_utc ASC;";
            cmd.Parameters.AddWithValue("@s", serverName);
            cmd.Parameters.AddWithValue("@from", CpuRingRecord.SecondKey(OwnImpactMath.HourStart(fromUtc)));
            cmd.Parameters.AddWithValue("@to", CpuRingRecord.SecondKey(toUtc));
            using var r = cmd.ExecuteReader();
            static long? L(SqliteDataReader x, int i) => x.IsDBNull(i) ? null : x.GetInt64(i);
            static int? I(SqliteDataReader x, int i) => x.IsDBNull(i) ? null : x.GetInt32(i);
            while (r.Read())
                rows.Add(new OwnImpactHourRow(r.GetString(0), CpuRingRecord.ParseKey(r.GetString(1)), r.GetString(2), r.GetString(3),
                    r.GetInt32(4), r.GetInt32(5), r.GetInt64(6) != 0, r.GetString(7), L(r, 8), L(r, 9), L(r, 10), L(r, 11), L(r, 12),
                    L(r, 13), L(r, 14), L(r, 15), L(r, 16), L(r, 17), I(r, 18), I(r, 19), r.IsDBNull(20) ? null : r.GetString(20), I(r, 21)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[OWN-IMPACT] TryGetOwnImpactHours failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<OwnImpactHourRow>>(new List<OwnImpactHourRow>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<OwnImpactHourRow>>(rows);
    }

    /// <summary>The page's own rule (PerformanceTrends' Auto granularity): hourly points for a range of 14 days or less,
    /// daily points beyond.</summary>
    public static bool IsCpuHourly(DateTime fromUtc, DateTime toUtc) => (toUtc - fromUtc).TotalDays <= 14;

    /// <summary>
    /// A server's CPU history for [fromUtc, toUtc]: hourly rows for a range of 14 days or less, daily rows beyond
    /// (<see cref="IsCpuHourly"/>), oldest first, averages and the whole machine (100 - idle) derived here from the stored
    /// sums (R1) and clamped (C2). CouldNotRead when the store failed (INV-H2), so the page never shows "no data" for a
    /// failed read (G3). Census: HistoryReadCensusTests; RbacPageGateCensusTests.IlReviewedMembers. Tests: CpuHistoryStoreTests.
    /// </summary>
    public HistoryRead<IReadOnlyList<CpuHistoryPoint>> TryGetCpuHistory(string serverName, DateTime fromUtc, DateTime toUtc)
    {
        var rows = new List<CpuHistoryPoint>();
        var hourly = IsCpuHourly(fromUtc, toUtc);
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = hourly
                ? @"SELECT hour_utc, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max FROM cpu_hourly
                    WHERE server_name = @s AND hour_utc >= @from AND hour_utc <= @to ORDER BY hour_utc ASC;"
                : @"SELECT day_utc, samples, sql_pct_sum, sql_pct_max, idle_pct_sum, busy_pct_max FROM cpu_daily
                    WHERE server_name = @s AND day_utc >= @from AND day_utc <= @to ORDER BY day_utc ASC;";
            cmd.Parameters.AddWithValue("@s", serverName);
            cmd.Parameters.AddWithValue("@from", hourly ? CpuRingRecord.HourKey(fromUtc) : CpuRingRecord.DayKey(fromUtc));
            cmd.Parameters.AddWithValue("@to", hourly ? CpuRingRecord.HourKey(toUtc) : CpuRingRecord.DayKey(toUtc));
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                var samples = rdr.GetInt32(1);
                if (samples <= 0) continue;
                rows.Add(ToCpuPoint(CpuRingRecord.ParseKey(rdr.GetString(0)), samples, rdr.GetInt64(2), rdr.GetInt64(3),
                    rdr.IsDBNull(4) ? null : rdr.GetInt64(4), rdr.IsDBNull(5) ? null : rdr.GetInt64(5)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CPU-HISTORY] TryGetCpuHistory failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<CpuHistoryPoint>>(new List<CpuHistoryPoint>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<CpuHistoryPoint>>(rows);
    }

    /// <summary>C2: averages derived from the sums; busy = 100 - idle; every figure clamped to 0..100 and SQL Server never
    /// above the whole machine.</summary>
    internal static CpuHistoryPoint ToCpuPoint(DateTime bucketUtc, int samples, long sqlSum, long sqlMax, long? idleSum, long? busyMax)
    {
        static double Clamp(double v) => v < 0 ? 0 : v > 100 ? 100 : v;
        double? busyAvg = idleSum is { } i ? Clamp(100.0 - (double)i / samples) : null;
        double? bMax = busyMax is { } b ? Clamp(b) : null;
        var sqlAvg = Clamp((double)sqlSum / samples);
        var sMax = Clamp(sqlMax);
        if (busyAvg is { } ba && sqlAvg > ba) sqlAvg = ba;
        if (bMax is { } bm && sMax > bm) sMax = bm;
        return new CpuHistoryPoint(DateTime.SpecifyKind(bucketUtc, DateTimeKind.Utc), samples, sqlAvg, sMax, busyAvg, bMax);
    }

    // ── Drive activity history (lane live-timeline-drive-capture-4c, step 4c of the Live Timeline, 2026-12-03; meta
    // evidence/live-sessions-timeline-2026-11-19/BRIEF-step4c-live-timeline-drive-capture.md, with its two critic rulings) ──
    //
    // INVARIANTS (tests: DriveHistoryStoreTests, by shape row):
    //  R6  the collector holds no state: each file's counter baseline (drive_file_baseline), the folder-to-volume map
    //      (drive_folder_volume) and the per-server base, run and cursor (drive_server_state) are read and written inside
    //      WriteDriveSample's ONE transaction, so a restarted app, a deferred desktop and the Windows service continue from
    //      the store and never count one span twice.
    //  I1  could not read is never zero: a read that failed, a first sight, a reset file or a restart writes NO row for what
    //      it could not measure; a real zero (no IO in the span) is a row. files_unplaced and files_skipped say what a row
    //      does not hold.
    //  I2  time is the server's: sampled_utc is the batch's SYSUTCDATETIME(), covered_seconds its ms_ticks difference.
    //  I4  ONE delta (LiveTileMath.Deltas, with IsReset), ONE span rule (LiveTileMath.SpanSeconds) and ONE map merge
    //      (LiveTileMath.ApplyVolumes): the live tiles' own; no second copy here.
    // Registrations: drive_io_hourly and drive_io_daily are INSERT OR REPLACE rollups (CacheKeyRowIdentityCensusTests.
    // ReviewedTables); drive_io_history is a plain INSERT and drive_server_state ONLY "INSERT ... ON CONFLICT DO UPDATE SET
    // <the writer's own columns>" (it has two writers, WriteDriveSample and NoteCpuRead: INSERT OR REPLACE would delete the
    // other's columns). WriteDriveSample's two replace-deletes are one AllowList row of GovernanceHistoryPurgeVacuumCensusTests;
    // the retention deletes sit in PurgeAsync before the vacuum helper. Its OWN DDL literal with no CREATE INDEX
    // (IndexDdlEmissionCensusTests): the primary keys serve every read.

    internal const string DriveSchemaSql = @"
                CREATE TABLE IF NOT EXISTS drive_file_baseline (
                    server_name    TEXT    NOT NULL,
                    database_id    INTEGER NOT NULL,
                    file_id        INTEGER NOT NULL,
                    folder_key     TEXT,
                    reads          INTEGER NOT NULL,
                    writes         INTEGER NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    stall_read_ms  INTEGER NOT NULL,
                    stall_write_ms INTEGER NOT NULL,
                    file_handle    INTEGER,
                    PRIMARY KEY (server_name, database_id, file_id)
                );

                CREATE TABLE IF NOT EXISTS drive_folder_volume (
                    server_name     TEXT    NOT NULL,
                    folder_key      TEXT    NOT NULL,
                    ok              INTEGER NOT NULL,
                    volume          TEXT,
                    total_bytes     INTEGER,
                    available_bytes INTEGER,
                    mapped_utc      TEXT,
                    PRIMARY KEY (server_name, folder_key)
                );

                CREATE TABLE IF NOT EXISTS drive_server_state (
                    server_name      TEXT    NOT NULL PRIMARY KEY,
                    run_id           TEXT,
                    base_server_utc  TEXT,
                    base_ms_ticks    INTEGER,
                    vol_skip         INTEGER NOT NULL DEFAULT 0,
                    cpu_read_utc     TEXT,
                    cpu_read_app_utc TEXT,
                    io_status        INTEGER,
                    vol_status       INTEGER,
                    status_utc       TEXT,
                    unplaced_last    INTEGER
                );

                CREATE TABLE IF NOT EXISTS drive_io_history (
                    server_name     TEXT    NOT NULL,
                    sampled_utc     TEXT    NOT NULL,
                    volume          TEXT    NOT NULL,
                    read_bytes      INTEGER NOT NULL,
                    write_bytes     INTEGER NOT NULL,
                    reads           INTEGER NOT NULL,
                    writes          INTEGER NOT NULL,
                    stall_read_ms   INTEGER NOT NULL,
                    stall_write_ms  INTEGER NOT NULL,
                    covered_seconds REAL    NOT NULL,
                    total_bytes     INTEGER,
                    available_bytes INTEGER,
                    free_utc        TEXT,
                    files_counted   INTEGER NOT NULL,
                    files_unplaced  INTEGER NOT NULL,
                    files_skipped   INTEGER NOT NULL,
                    PRIMARY KEY (server_name, sampled_utc, volume)
                );

                CREATE TABLE IF NOT EXISTS drive_io_hourly (
                    server_name     TEXT    NOT NULL,
                    hour_utc        TEXT    NOT NULL,
                    volume          TEXT    NOT NULL,
                    samples         INTEGER NOT NULL,
                    read_bytes      INTEGER NOT NULL,
                    write_bytes     INTEGER NOT NULL,
                    reads           INTEGER NOT NULL,
                    writes          INTEGER NOT NULL,
                    stall_read_ms   INTEGER NOT NULL,
                    stall_write_ms  INTEGER NOT NULL,
                    covered_seconds REAL    NOT NULL,
                    worst_read_ms   REAL,
                    worst_write_ms  REAL,
                    total_bytes     INTEGER,
                    available_bytes INTEGER,
                    free_utc        TEXT,
                    files_counted   INTEGER NOT NULL,
                    files_unplaced  INTEGER NOT NULL,
                    files_skipped   INTEGER NOT NULL,
                    PRIMARY KEY (server_name, hour_utc, volume)
                );

                CREATE TABLE IF NOT EXISTS drive_io_daily (
                    server_name     TEXT    NOT NULL,
                    day_utc         TEXT    NOT NULL,
                    volume          TEXT    NOT NULL,
                    samples         INTEGER NOT NULL,
                    read_bytes      INTEGER NOT NULL,
                    write_bytes     INTEGER NOT NULL,
                    reads           INTEGER NOT NULL,
                    writes          INTEGER NOT NULL,
                    stall_read_ms   INTEGER NOT NULL,
                    stall_write_ms  INTEGER NOT NULL,
                    covered_seconds REAL    NOT NULL,
                    worst_read_ms   REAL,
                    worst_write_ms  REAL,
                    total_bytes     INTEGER,
                    available_bytes INTEGER,
                    free_utc        TEXT,
                    files_counted   INTEGER NOT NULL,
                    files_unplaced  INTEGER NOT NULL,
                    files_skipped   INTEGER NOT NULL,
                    PRIMARY KEY (server_name, day_utc, volume)
                );
            ";

    private void InitializeDriveSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = DriveSchemaSql;
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ROLLUP] Failed to initialise the drive history tables");
        }
    }

    internal const string DriveStateReadSql =
        "SELECT run_id, base_server_utc, base_ms_ticks, vol_skip, cpu_read_utc, cpu_read_app_utc, unplaced_last FROM drive_server_state WHERE server_name = @s;";

    /// <summary>WriteDriveSample's columns of drive_server_state, and only those (cpu_read_utc and cpu_read_app_utc are
    /// NoteCpuRead's, row S28). Never INSERT OR REPLACE.</summary>
    internal const string DriveStateWriteSql =
        "INSERT INTO drive_server_state (server_name, run_id, base_server_utc, base_ms_ticks, vol_skip, io_status, vol_status, status_utc, unplaced_last) "
        + "VALUES (@s, @r, @b, @m, @k, @io, @vol, @t, @u) "
        + "ON CONFLICT(server_name) DO UPDATE SET run_id = excluded.run_id, base_server_utc = excluded.base_server_utc, "
        + "base_ms_ticks = excluded.base_ms_ticks, vol_skip = excluded.vol_skip, io_status = excluded.io_status, "
        + "vol_status = excluded.vol_status, status_utc = excluded.status_utc, unplaced_last = excluded.unplaced_last;";

    /// <summary>NoteCpuRead's columns of drive_server_state, and only those (row S29). Never INSERT OR REPLACE.</summary>
    internal const string DriveCpuReadWriteSql =
        "INSERT INTO drive_server_state (server_name, cpu_read_utc, cpu_read_app_utc) VALUES (@s, @u, @a) "
        + "ON CONFLICT(server_name) DO UPDATE SET cpu_read_utc = excluded.cpu_read_utc, cpu_read_app_utc = excluded.cpu_read_app_utc;";

    internal const string DriveBaselineReadSql =
        "SELECT database_id, file_id, folder_key, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, file_handle "
        + "FROM drive_file_baseline WHERE server_name = @s;";

    internal const string DriveBaselineInsertSql =
        "INSERT INTO drive_file_baseline (server_name, database_id, file_id, folder_key, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, file_handle) "
        + "VALUES (@s, @d, @f, @k, @r, @w, @rb, @wb, @sr, @sw, @h);";

    internal const string DriveMapReadSql =
        "SELECT folder_key, ok, volume, total_bytes, available_bytes, mapped_utc FROM drive_folder_volume WHERE server_name = @s;";

    internal const string DriveMapInsertSql =
        "INSERT INTO drive_folder_volume (server_name, folder_key, ok, volume, total_bytes, available_bytes, mapped_utc) "
        + "VALUES (@s, @k, @ok, @v, @tb, @ab, @t);";

    /// <summary>A plain INSERT: one row per (server, read second, volume). A second read inside the same second fails the
    /// whole write, which stores nothing and is retried by the next read (row S27).</summary>
    internal const string DriveRawInsertSql =
        "INSERT INTO drive_io_history (server_name, sampled_utc, volume, read_bytes, write_bytes, reads, writes, stall_read_ms, stall_write_ms, "
        + "covered_seconds, total_bytes, available_bytes, free_utc, files_counted, files_unplaced, files_skipped) "
        + "VALUES (@s, @t, @v, @rb, @wb, @r, @w, @sr, @sw, @c, @tb, @ab, @fu, @fc, @fn, @fs);";

    /// <summary>Re-aggregates ONE hour of one server from drive_io_history, one row per volume (key server_name, hour_utc,
    /// volume): sums, the WORST per-sample ms per read and per write (over raw rows with reads, or writes, above 0), and the
    /// free-space figures of the hour's NEWEST raw row.</summary>
    internal const string DriveHourlyRollupSql = @"
                INSERT OR REPLACE INTO drive_io_hourly
                    (server_name, hour_utc, volume, samples, read_bytes, write_bytes, reads, writes, stall_read_ms, stall_write_ms,
                     covered_seconds, worst_read_ms, worst_write_ms, total_bytes, available_bytes, free_utc,
                     files_counted, files_unplaced, files_skipped)
                SELECT h.server_name, @h, h.volume, COUNT(*), SUM(h.read_bytes), SUM(h.write_bytes), SUM(h.reads), SUM(h.writes),
                       SUM(h.stall_read_ms), SUM(h.stall_write_ms), SUM(h.covered_seconds),
                       MAX(CASE WHEN h.reads > 0 THEN CAST(h.stall_read_ms AS REAL) / h.reads END),
                       MAX(CASE WHEN h.writes > 0 THEN CAST(h.stall_write_ms AS REAL) / h.writes END),
                       (SELECT n.total_bytes FROM drive_io_history AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.sampled_utc >= @from AND n.sampled_utc < @to ORDER BY n.sampled_utc DESC LIMIT 1),
                       (SELECT n.available_bytes FROM drive_io_history AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.sampled_utc >= @from AND n.sampled_utc < @to ORDER BY n.sampled_utc DESC LIMIT 1),
                       (SELECT n.free_utc FROM drive_io_history AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.sampled_utc >= @from AND n.sampled_utc < @to ORDER BY n.sampled_utc DESC LIMIT 1),
                       SUM(h.files_counted), SUM(h.files_unplaced), SUM(h.files_skipped)
                FROM drive_io_history AS h
                WHERE h.server_name = @s AND h.sampled_utc >= @from AND h.sampled_utc < @to
                GROUP BY h.server_name, h.volume;";

    /// <summary>Re-aggregates ONE UTC day of one server from drive_io_hourly, one row per volume: sums of sums, the worst
    /// of the hours' worsts, and the free-space figures of the day's NEWEST hour.</summary>
    internal const string DriveDailyRollupSql = @"
                INSERT OR REPLACE INTO drive_io_daily
                    (server_name, day_utc, volume, samples, read_bytes, write_bytes, reads, writes, stall_read_ms, stall_write_ms,
                     covered_seconds, worst_read_ms, worst_write_ms, total_bytes, available_bytes, free_utc,
                     files_counted, files_unplaced, files_skipped)
                SELECT h.server_name, @d, h.volume, SUM(h.samples), SUM(h.read_bytes), SUM(h.write_bytes), SUM(h.reads), SUM(h.writes),
                       SUM(h.stall_read_ms), SUM(h.stall_write_ms), SUM(h.covered_seconds),
                       MAX(h.worst_read_ms), MAX(h.worst_write_ms),
                       (SELECT n.total_bytes FROM drive_io_hourly AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.hour_utc >= @from AND n.hour_utc < @to ORDER BY n.hour_utc DESC LIMIT 1),
                       (SELECT n.available_bytes FROM drive_io_hourly AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.hour_utc >= @from AND n.hour_utc < @to ORDER BY n.hour_utc DESC LIMIT 1),
                       (SELECT n.free_utc FROM drive_io_hourly AS n WHERE n.server_name = h.server_name AND n.volume = h.volume
                            AND n.hour_utc >= @from AND n.hour_utc < @to ORDER BY n.hour_utc DESC LIMIT 1),
                       SUM(h.files_counted), SUM(h.files_unplaced), SUM(h.files_skipped)
                FROM drive_io_hourly AS h
                WHERE h.server_name = @s AND h.hour_utc >= @from AND h.hour_utc < @to
                GROUP BY h.server_name, h.volume;";

    /// <summary>Test seam (S27): thrown inside the write's transaction after the rows are inserted, before the rollup.
    /// Production never sets it.</summary>
    internal Action? DriveWriteFaultForTests { get; set; }

    private static SqliteCommand DriveCommand(SqliteConnection conn, SqliteTransaction? tx, string sql, string serverName)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@s", serverName);
        return cmd;
    }

    private static object DbValue(object? v) => v ?? DBNull.Value;

    private sealed class DriveAcc
    {
        public long Reads, Writes, ReadBytes, WriteBytes, StallReadMs, StallWriteMs;
        public int Counted, Skipped;
    }

    /// <summary>
    /// as @vol_skip, and when the CPU batch last answered, on the server's clock and on the app's (C1-5, C2-21). No row, or
    /// a store that cannot be read: (0, null, null), so the cursor starts at 0 and the CPU read is due. Internal: not a
    /// page's history read (HistoryReadCensusTests reads public methods).
    /// </summary>
    internal DriveServerState ReadDriveServerState(string serverName)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var q = DriveCommand(conn, null, DriveStateReadSql, serverName);
            using var r = q.ExecuteReader();
            if (!r.Read()) return new DriveServerState(0, null, null);
            return new DriveServerState(r.IsDBNull(3) ? 0 : r.GetInt32(3),
                r.IsDBNull(4) ? null : CpuRingRecord.ParseKey(r.GetString(4)),
                r.IsDBNull(5) ? null : CpuRingRecord.ParseKey(r.GetString(5)));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[DRIVE-HISTORY] The stored state of {Server} could not be read; starting from none", serverName);
            return new DriveServerState(0, null, null);
        }
    }

    /// <summary>
    /// clock of that batch, and the app's clock for the tick whose drive batch threw (C2-21). Sets only its own two columns
    /// (row S29). A failure logs at Debug and the CPU read is simply due again on the next tick.
    /// </summary>
    internal void NoteCpuRead(string serverName, DateTime serverUtc, DateTime appUtc)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = DriveCommand(conn, null, DriveCpuReadWriteSql, serverName);
            cmd.Parameters.AddWithValue("@u", CpuRingRecord.SecondKey(serverUtc));
            cmd.Parameters.AddWithValue("@a", CpuRingRecord.SecondKey(appUtc));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[DRIVE-HISTORY] The CPU read time of {Server} could not be stored", serverName);
        }
    }

    /// <summary>
    /// Stores one drive batch that ANSWERED for <paramref name="serverName"/>, in ONE transaction (R6). It reads the stored
    /// state, baselines and map; merges the volume read through <see cref="LiveTileMath.ApplyVolumes"/> (only when
    /// vol_status is Read: the map rows are replaced and the cursor becomes (<paramref name="sentVolSkip"/> + the cap) % the
    /// folders of this read; a failed or refused volume read changes neither, C2-2); then, when io_status is Read, takes
    /// the span from <see cref="LiveTileMath.SpanSeconds"/> (over <paramref name="maxSpanSeconds"/>, a clock or ms_ticks
    /// that went back, or no base: every baseline restarts and no row is written, S1, S16b, S17) and the per-file deltas
    /// from <see cref="LiveTileMath.Deltas"/> (a run id known on both sides and different restarts all, S4), writes ONE raw
    /// row per volume that has at least one file with a delta, replaces the server's baselines with exactly
    /// <see cref="LiveDeltaResult.Baselines"/>, and rebuilds the hour and the day the rows touch. A file is placed by this
    /// read's folder key when the volume read worked, else by its stored one (S14c); a file with no folder, or whose folder
    /// has no volume, is counted in files_unplaced on every row of the read, never guessed onto a drive (S10, S11, S15).
    /// With vol_status NotPermitted the baselines advance and no row is written. io_status not Read: baselines and base
    /// are kept (S14). The status columns are written on every call. A failure rolls everything back, logs one Warning and
    /// returns Failed; the next read covers the span (S27).
    /// Caller: ResourceHistoryCollectorService.CollectDriveAsync, under its write lock. Tests: DriveHistoryStoreTests.
    /// </summary>
    internal DriveWriteResult WriteDriveSample(string serverName, DriveBatch read, int sentVolSkip, double maxSpanSeconds)
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var tx = conn.BeginTransaction();   // BEGIN IMMEDIATE: the stored baselines and the writes are one unit (R6)

            string? storedRun = null;
            DateTime? baseUtc = null;
            long? baseMs = null;
            int storedSkip = 0;
            long unplacedLast = 0;
            using (var q = DriveCommand(conn, tx, DriveStateReadSql, serverName))
            using (var r = q.ExecuteReader())
            {
                if (r.Read())
                {
                    storedRun = r.IsDBNull(0) ? null : r.GetString(0);
                    baseUtc = r.IsDBNull(1) ? null : CpuRingRecord.ParseKey(r.GetString(1));
                    baseMs = r.IsDBNull(2) ? null : r.GetInt64(2);
                    storedSkip = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                    unplacedLast = r.IsDBNull(6) ? 0 : r.GetInt64(6);
                }
            }

            var baselines = new Dictionary<(int, int), LiveFileCounters>();
            var storedHomes = new Dictionary<(int, int), LiveFileHome>();
            using (var q = DriveCommand(conn, tx, DriveBaselineReadSql, serverName))
            using (var r = q.ExecuteReader())
            {
                while (r.Read())
                {
                    var key = (r.GetInt32(0), r.GetInt32(1));
                    baselines[key] = new LiveFileCounters(key.Item1, key.Item2, r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6),
                        r.GetInt64(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetInt64(9));
                    if (!r.IsDBNull(2)) storedHomes[key] = new LiveFileHome(r.GetString(2), null);
                }
            }

            var storedDirs = new Dictionary<string, LiveDirVolume>(StringComparer.Ordinal);
            var mappedUtc = new Dictionary<string, string?>(StringComparer.Ordinal);
            using (var q = DriveCommand(conn, tx, DriveMapReadSql, serverName))
            using (var r = q.ExecuteReader())
            {
                while (r.Read())
                {
                    var key = r.GetString(0);
                    storedDirs[key] = new LiveDirVolume(r.GetInt64(1) != 0, null, r.IsDBNull(2) ? null : r.GetString(2), null,
                        r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4));
                    mappedUtc[key] = r.IsDBNull(5) ? null : r.GetString(5);
                }
            }

            bool ioRead = read.IoStatus == LiveTileReadStatus.Read;
            bool volRead = read.VolStatus == LiveTileReadStatus.Read;
            var nowKey = CpuRingRecord.SecondKey(read.UtcNow);

            // The map: 4a's own merge (C2-7 b). Not Read: ApplyVolumes keeps the stored map and the cursor is not advanced.
            var merged = LiveTileMath.ApplyVolumes(
                new LiveTileState { Dirs = storedDirs, Files = storedHomes, VolSkip = sentVolSkip },
                new LiveTileBatch(read.IoStatus, read.IoError, LiveTileReadStatus.NotAsked, null, read.VolStatus, read.VolError, null,
                    read.DbsSkipped, read.Files, Array.Empty<LiveAgReplica>(), read.Volumes) { IoMode = read.IoMode });
            int newSkip = volRead ? merged.VolSkip : storedSkip;
            if (volRead)
            {
                foreach (var v in read.Volumes)
                    if (v.Mapped.HasValue) mappedUtc[v.DirKey] = nowKey;   // the folders this read CALLED
                using (var del = DriveCommand(conn, tx, "DELETE FROM drive_folder_volume WHERE server_name = @s;", serverName))
                    del.ExecuteNonQuery();
                using var ins = DriveCommand(conn, tx, DriveMapInsertSql, serverName);
                var pk = ins.Parameters.Add("@k", SqliteType.Text);
                var pok = ins.Parameters.Add("@ok", SqliteType.Integer);
                var pv = ins.Parameters.Add("@v", SqliteType.Text);
                var ptb = ins.Parameters.Add("@tb", SqliteType.Integer);
                var pab = ins.Parameters.Add("@ab", SqliteType.Integer);
                var pt = ins.Parameters.Add("@t", SqliteType.Text);
                foreach (var kv in merged.Dirs)
                {
                    pk.Value = kv.Key;
                    pok.Value = kv.Value.Ok ? 1 : 0;
                    pv.Value = DbValue(kv.Value.Ok ? kv.Value.MountPoint : null);
                    ptb.Value = DbValue(kv.Value.TotalBytes);
                    pab.Value = DbValue(kv.Value.AvailableBytes);
                    pt.Value = DbValue(mappedUtc.TryGetValue(kv.Key, out var t) ? t : null);
                    ins.ExecuteNonQuery();
                }
            }

            // Where a file lives: this read's folder key when the volume read worked, else the stored one (S14c), else none.
            string? FolderOf((int, int) key) => merged.Files.TryGetValue(key, out var home) ? home.DirKey : null;

            int rows = 0, unplaced = 0, noVolume = 0;
            bool restarted = false;
            double? gapSeconds = null;
            if (ioRead)
            {
                bool first = baseUtc == null;
                double? span = first ? null : LiveTileMath.SpanSeconds(read.MsTicks, baseMs, read.UtcNow, baseUtc, maxSpanSeconds);
                bool runMoved = storedRun != null && read.RunId != null && !string.Equals(storedRun, read.RunId, StringComparison.Ordinal);
                LiveDeltaResult d;
                if (first || span == null)
                {
                    d = LiveTileMath.Deltas(new Dictionary<(int, int), LiveFileCounters>(), read.Files, false);
                    restarted = !first;
                    if (baseUtc is { } b0)
                    {
                        // For the collector's one log line only (S16b); the DECISION above is SpanSeconds'.
                        var sinceBase = read.MsTicks is { } m1 && baseMs is { } m0 && m1 >= m0 ? (m1 - m0) / 1000.0 : (read.UtcNow - b0).TotalSeconds;
                        if (sinceBase > maxSpanSeconds) gapSeconds = sinceBase;
                    }
                }
                else
                {
                    d = LiveTileMath.Deltas(baselines, read.Files, runMoved);
                    restarted = runMoved;
                }

                if (read.VolStatus == LiveTileReadStatus.NotPermitted)
                {
                    unplaced = d.Deltas.Count;   // no map at all: nothing can be placed, and no row is written
                }
                else if (d.Deltas.Count > 0 && span is { } seconds)
                {
                    var accs = new Dictionary<string, DriveAcc>(StringComparer.Ordinal);
                    DriveAcc? AccOf(int db, int file, bool count)
                    {
                        var folder = FolderOf((db, file));
                        if (folder == null || !merged.Dirs.TryGetValue(folder, out var dir)) { if (count) unplaced++; return null; }
                        if (!dir.Ok || string.IsNullOrEmpty(dir.MountPoint)) { if (count) { unplaced++; noVolume++; } return null; }
                        if (!accs.TryGetValue(dir.MountPoint, out var a)) accs[dir.MountPoint] = a = new DriveAcc();
                        return a;
                    }
                    foreach (var x in d.Deltas)
                    {
                        if (AccOf(x.DatabaseId, x.FileId, true) is not { } a) continue;
                        a.Counted++;
                        a.Reads += x.Reads; a.Writes += x.Writes; a.ReadBytes += x.BytesRead; a.WriteBytes += x.BytesWritten;
                        a.StallReadMs += x.StallReadMs; a.StallWriteMs += x.StallWriteMs;
                    }
                    foreach (var f in d.Reset.Concat(d.New))
                        if (AccOf(f.DatabaseId, f.FileId, false) is { } a) a.Skipped++;

                    // Each volume's free space: the newest-mapped of its folders (free_utc = that folder's mapped_utc).
                    var free = new Dictionary<string, (string? Utc, long? Total, long? Available)>(StringComparer.Ordinal);
                    foreach (var kv in merged.Dirs)
                    {
                        if (!kv.Value.Ok || string.IsNullOrEmpty(kv.Value.MountPoint)) continue;
                        var at = mappedUtc.TryGetValue(kv.Key, out var u) ? u : null;
                        if (!free.TryGetValue(kv.Value.MountPoint, out var had) || string.CompareOrdinal(at ?? "", had.Utc ?? "") > 0)
                            free[kv.Value.MountPoint] = (at, kv.Value.TotalBytes, kv.Value.AvailableBytes);
                    }

                    using var ins = DriveCommand(conn, tx, DriveRawInsertSql, serverName);
                    ins.Parameters.AddWithValue("@t", nowKey);
                    ins.Parameters.AddWithValue("@c", seconds);
                    var pv = ins.Parameters.Add("@v", SqliteType.Text);
                    var prb = ins.Parameters.Add("@rb", SqliteType.Integer);
                    var pwb = ins.Parameters.Add("@wb", SqliteType.Integer);
                    var pr = ins.Parameters.Add("@r", SqliteType.Integer);
                    var pw = ins.Parameters.Add("@w", SqliteType.Integer);
                    var psr = ins.Parameters.Add("@sr", SqliteType.Integer);
                    var psw = ins.Parameters.Add("@sw", SqliteType.Integer);
                    var ptb = ins.Parameters.Add("@tb", SqliteType.Integer);
                    var pab = ins.Parameters.Add("@ab", SqliteType.Integer);
                    var pfu = ins.Parameters.Add("@fu", SqliteType.Text);
                    var pfc = ins.Parameters.Add("@fc", SqliteType.Integer);
                    var pfn = ins.Parameters.Add("@fn", SqliteType.Integer);
                    var pfs = ins.Parameters.Add("@fs", SqliteType.Integer);
                    foreach (var kv in accs.OrderBy(e => e.Key, StringComparer.Ordinal))
                    {
                        var a = kv.Value;
                        if (a.Counted == 0) continue;   // only New or Reset files on it: nothing measured, no row (I1)
                        free.TryGetValue(kv.Key, out var fr);
                        pv.Value = kv.Key;
                        prb.Value = a.ReadBytes; pwb.Value = a.WriteBytes; pr.Value = a.Reads; pw.Value = a.Writes;
                        psr.Value = a.StallReadMs; psw.Value = a.StallWriteMs;
                        ptb.Value = DbValue(fr.Total); pab.Value = DbValue(fr.Available); pfu.Value = DbValue(fr.Utc);
                        pfc.Value = a.Counted; pfn.Value = unplaced; pfs.Value = a.Skipped;
                        rows += ins.ExecuteNonQuery();
                    }
                }
                unplacedLast = unplaced;

                // The baselines: exactly this read's (C1-3). A file not in this read has none and returns as New (S6, S7).
                using (var del = DriveCommand(conn, tx, "DELETE FROM drive_file_baseline WHERE server_name = @s;", serverName))
                    del.ExecuteNonQuery();
                using (var ins = DriveCommand(conn, tx, DriveBaselineInsertSql, serverName))
                {
                    var pd = ins.Parameters.Add("@d", SqliteType.Integer);
                    var pf = ins.Parameters.Add("@f", SqliteType.Integer);
                    var pk = ins.Parameters.Add("@k", SqliteType.Text);
                    var pr = ins.Parameters.Add("@r", SqliteType.Integer);
                    var pw = ins.Parameters.Add("@w", SqliteType.Integer);
                    var prb = ins.Parameters.Add("@rb", SqliteType.Integer);
                    var pwb = ins.Parameters.Add("@wb", SqliteType.Integer);
                    var psr = ins.Parameters.Add("@sr", SqliteType.Integer);
                    var psw = ins.Parameters.Add("@sw", SqliteType.Integer);
                    var ph = ins.Parameters.Add("@h", SqliteType.Integer);
                    foreach (var f in d.Baselines.Values)
                    {
                        pd.Value = f.DatabaseId; pf.Value = f.FileId;
                        pk.Value = DbValue(FolderOf((f.DatabaseId, f.FileId)));
                        pr.Value = f.Reads; pw.Value = f.Writes; prb.Value = f.BytesRead; pwb.Value = f.BytesWritten;
                        psr.Value = f.StallReadMs; psw.Value = f.StallWriteMs;
                        ph.Value = DbValue(f.FileHandle);
                        ins.ExecuteNonQuery();
                    }
                }
            }

            DriveWriteFaultForTests?.Invoke();

            if (rows > 0)
            {
                // The rollup: the hour this read's rows are in, from the raw rows; then its UTC day, from the hourly rows.
                var hour = CpuRingRecord.ParseKey(CpuRingRecord.HourKey(read.UtcNow));
                using (var h = DriveCommand(conn, tx, DriveHourlyRollupSql, serverName))
                {
                    h.Parameters.AddWithValue("@h", CpuRingRecord.HourKey(hour));
                    h.Parameters.AddWithValue("@from", CpuRingRecord.SecondKey(hour));
                    h.Parameters.AddWithValue("@to", CpuRingRecord.SecondKey(hour.AddHours(1)));
                    h.ExecuteNonQuery();
                }
                var day = CpuRingRecord.ParseKey(CpuRingRecord.DayKey(hour));
                using (var dd = DriveCommand(conn, tx, DriveDailyRollupSql, serverName))
                {
                    dd.Parameters.AddWithValue("@d", CpuRingRecord.DayKey(day));
                    dd.Parameters.AddWithValue("@from", CpuRingRecord.HourKey(day));
                    dd.Parameters.AddWithValue("@to", CpuRingRecord.HourKey(day.AddDays(1)));
                    dd.ExecuteNonQuery();
                }
            }

            using (var st = DriveCommand(conn, tx, DriveStateWriteSql, serverName))
            {
                st.Parameters.AddWithValue("@r", DbValue(ioRead ? read.RunId ?? storedRun : storedRun));
                st.Parameters.AddWithValue("@b", DbValue(ioRead ? nowKey : baseUtc is { } b ? CpuRingRecord.SecondKey(b) : null));
                st.Parameters.AddWithValue("@m", DbValue(ioRead ? read.MsTicks : baseMs));
                st.Parameters.AddWithValue("@k", newSkip);
                st.Parameters.AddWithValue("@io", (int)read.IoStatus);
                st.Parameters.AddWithValue("@vol", (int)read.VolStatus);
                st.Parameters.AddWithValue("@t", nowKey);
                st.Parameters.AddWithValue("@u", unplacedLast);
                st.ExecuteNonQuery();
            }

            tx.Commit();
            return new DriveWriteResult(rows, unplaced, noVolume, restarted, gapSeconds, false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DRIVE-HISTORY] Storing the drive read of {Server} failed; nothing was written, the next read covers the span",
                serverName);
            return new DriveWriteResult(0, 0, 0, false, null, true);
        }
    }

    /// <summary>
    /// The drives of <paramref name="serverName"/> with any row in [fromUtc, toUtc], in name order, read from the table
    /// <see cref="IsCpuHourly"/> picks for that range, with the newest drive read's statuses (the server's own numbers: 1
    /// read, 2 failed, 4 not permitted; null when no read has answered) and how many files its last read could not place.
    /// CouldNotRead when the store failed (INV-H2). Census: HistoryReadCensusTests; RbacPageGateCensusTests.IlReviewedMembers.
    /// </summary>
    public HistoryRead<DriveVolumes> TryGetDriveVolumes(string serverName, DateTime fromUtc, DateTime toUtc)
    {
        var volumes = new List<string>();
        int? ioStatus = null, volStatus = null;
        var unplacedLast = 0;
        var hourly = IsCpuHourly(fromUtc, toUtc);
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = hourly
                    ? "SELECT DISTINCT volume FROM drive_io_hourly WHERE server_name = @s AND hour_utc >= @from AND hour_utc <= @to ORDER BY volume ASC;"
                    : "SELECT DISTINCT volume FROM drive_io_daily WHERE server_name = @s AND day_utc >= @from AND day_utc <= @to ORDER BY volume ASC;";
                cmd.Parameters.AddWithValue("@s", serverName);
                cmd.Parameters.AddWithValue("@from", hourly ? CpuRingRecord.HourKey(fromUtc) : CpuRingRecord.DayKey(fromUtc));
                cmd.Parameters.AddWithValue("@to", hourly ? CpuRingRecord.HourKey(toUtc) : CpuRingRecord.DayKey(toUtc));
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) volumes.Add(rdr.GetString(0));
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT io_status, vol_status, unplaced_last FROM drive_server_state WHERE server_name = @s;";
                cmd.Parameters.AddWithValue("@s", serverName);
                using var rdr = cmd.ExecuteReader();
                if (rdr.Read())
                {
                    ioStatus = rdr.IsDBNull(0) ? null : rdr.GetInt32(0);
                    volStatus = rdr.IsDBNull(1) ? null : rdr.GetInt32(1);
                    unplacedLast = rdr.IsDBNull(2) ? 0 : rdr.GetInt32(2);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DRIVE-HISTORY] TryGetDriveVolumes failed for {Server}", serverName);
            return HistoryRead.Failed(new DriveVolumes(Array.Empty<string>(), null, null, 0), ex);
        }
        return HistoryRead.Read(new DriveVolumes(volumes, ioStatus, volStatus, unplacedLast));
    }

    /// <summary>
    /// One drive's history for [fromUtc, toUtc]: hourly rows for a range of 14 days or less, daily rows beyond
    /// (<see cref="IsCpuHourly"/>: the one 14-day rule), oldest first, the sums as stored (ms per read is derived by the
    /// caller, and only where reads is above 0). CouldNotRead when the store failed (INV-H2). Census: HistoryReadCensusTests;
    /// RbacPageGateCensusTests.IlReviewedMembers. Tests: DriveHistoryStoreTests, HistoryLaneChartMappingTests.
    /// </summary>
    public HistoryRead<IReadOnlyList<DriveHistoryPoint>> TryGetDriveHistory(string serverName, string volume, DateTime fromUtc, DateTime toUtc)
    {
        var rows = new List<DriveHistoryPoint>();
        var hourly = IsCpuHourly(fromUtc, toUtc);
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = hourly
                ? @"SELECT hour_utc, samples, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, covered_seconds,
                           worst_read_ms, worst_write_ms, total_bytes, available_bytes, free_utc, files_counted, files_unplaced, files_skipped
                    FROM drive_io_hourly WHERE server_name = @s AND volume = @v AND hour_utc >= @from AND hour_utc <= @to ORDER BY hour_utc ASC;"
                : @"SELECT day_utc, samples, reads, writes, read_bytes, write_bytes, stall_read_ms, stall_write_ms, covered_seconds,
                           worst_read_ms, worst_write_ms, total_bytes, available_bytes, free_utc, files_counted, files_unplaced, files_skipped
                    FROM drive_io_daily WHERE server_name = @s AND volume = @v AND day_utc >= @from AND day_utc <= @to ORDER BY day_utc ASC;";
            cmd.Parameters.AddWithValue("@s", serverName);
            cmd.Parameters.AddWithValue("@v", volume);
            cmd.Parameters.AddWithValue("@from", hourly ? CpuRingRecord.HourKey(fromUtc) : CpuRingRecord.DayKey(fromUtc));
            cmd.Parameters.AddWithValue("@to", hourly ? CpuRingRecord.HourKey(toUtc) : CpuRingRecord.DayKey(toUtc));
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                rows.Add(new DriveHistoryPoint(CpuRingRecord.ParseKey(rdr.GetString(0)), rdr.GetInt32(1), rdr.GetInt64(2), rdr.GetInt64(3),
                    rdr.GetInt64(4), rdr.GetInt64(5), rdr.GetInt64(6), rdr.GetInt64(7), rdr.GetDouble(8),
                    rdr.IsDBNull(9) ? null : rdr.GetDouble(9), rdr.IsDBNull(10) ? null : rdr.GetDouble(10),
                    rdr.IsDBNull(11) ? null : rdr.GetInt64(11), rdr.IsDBNull(12) ? null : rdr.GetInt64(12),
                    rdr.IsDBNull(13) ? null : CpuRingRecord.ParseKey(rdr.GetString(13)),
                    rdr.GetInt64(14), rdr.GetInt64(15), rdr.GetInt64(16)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DRIVE-HISTORY] TryGetDriveHistory failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<DriveHistoryPoint>>(new List<DriveHistoryPoint>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<DriveHistoryPoint>>(rows);
    }

    // ── Background rollup entry point ────────────────────────────────────────
    //
    // INV-2 (lane desktop-service-folder-hang, 2026-10-09): no rollup holds the governance-history write lock
    // for an unbounded time. Until then the desktop start passed fullBackfill:true, which re-aggregated ALL raw
    // history (~1.4M rows on a 14-day install) in ONE INSERT ... SELECT, and the daily pass re-aggregated every
    // day present on every tick; measured 57.7 s on a service folder. Now, on every call (start, the hourly
    // timer, Performance Trends' on-demand refresh):
    //   (a) the hourly pass starts from a watermark derived from the DATA: min(max(hour_utc), cutoffHour) minus
    //       the 2-hour margin, compared in the hour_utc string format so a future-dated row cannot stall it;
    //       the oldest raw row's hour when the hourly table is empty, and never earlier than that row;
    //   (b) it commits at most ONE UTC day per transaction;
    //   (c) the daily pass re-aggregates only the days the hourly window spanned (plus today), and never a day
    //       already part-purged from the hourly table (re-aggregating it would overwrite a whole-day row with a
    //       partial one);
    //   (d) the log line says how many rows each pass wrote, and nothing about a backfill.
    // Pinned by HistoricalPerformanceServiceTests (watermark, empty table, batching, touched days, clamp,
    // retention boundary).

    /// <summary>Clock seam for tests; production reads the system clock.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Test seam: the transactions the last hourly pass committed (one per UTC day it spanned).</summary>
    internal int LastHourlyTransactionCount { get; private set; }

    /// <summary>Test seam: the inclusive lower bound (yyyy-MM-dd) the last daily pass re-aggregated from.</summary>
    internal string? LastDailyFromDay { get; private set; }

    private const string HourKeyFormat = "yyyy-MM-dd'T'HH':00:00.0000000Z'";

    /// <summary>Test seam: the bound the last run's compaction used (null = it did not run, R1).</summary>
    internal DateTime? LastCompactBound { get; private set; }

    /// <summary>Test seam: what the last run's compaction did (null = it did not run or failed).</summary>
    internal WaitStatsHistoryService.CompactionResult? LastCompaction { get; private set; }

    /// <summary>Test seam: what the last purge's batched page return did (null = the purge failed before it).</summary>
    internal PageReturn? LastPageReturn { get; private set; }

    /// <summary>Test seam: what the last purge's one-hour batches of raw rows did (null = that purge failed, S28).</summary>
    internal WaitStatsHistoryService.RawPurgeResult? LastRawPurge { get; private set; }

    public async Task RunRollupAsync(CancellationToken ct)
    {
        try
        {
            var now = DateTime.SpecifyKind(UtcNow(), DateTimeKind.Utc);
            var (hourlyCount, windowStart, compactBound) = await RollupHourlyAsync(now, ct).ConfigureAwait(false);
            var dailyCount = await RollupDailyAsync(now, windowStart, ct).ConfigureAwait(false);

            // F5/F6 (lane wait-history-five-minute-sums): compaction after the daily pass, bounded by the window start
            // THIS run's hourly pass returned (R1), then the purge, whose page return also gives back what it freed.
            Compact(compactBound, ct);

            await PurgeAsync(now, ct).ConfigureAwait(false);

            _logger.LogInformation("[ROLLUP] hourly +{H} rows ({T} transaction(s) from {From:o}), daily +{D} rows",
                hourlyCount, LastHourlyTransactionCount, windowStart, dailyCount);
        }
        catch (Exception tickEx) when (CancellationClassifier.IsCancelled(tickEx, ct))
        {
            // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled rollup is not a failed one. It returns quietly, as this
            // method always has (it never throws to the timer).
            CancellationClassifier.LogCoincident(_logger, tickEx);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Rollup tick failed");
        }
    }

    // ── Hourly rollup ────────────────────────────────────────────────────────
    // Aggregates completed hours from wait_stats_history into wait_stats_hourly.
    // Uses ISO-truncated hour string "YYYY-MM-DDTHH:00:00.0000000Z" as key.

    private static DateTime ParseUtc(string s) =>
        DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    private static DateTime TruncateToHour(DateTime t) =>
        DateTime.SpecifyKind(new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0), DateTimeKind.Utc);

    // ── Compaction of consumed raw rows ──────────────────────────────────────

    /// <summary>
    /// R1 (lane wait-history-five-minute-sums): runs <see cref="WaitStatsHistoryService.CompactOld"/> only with a bound
    /// the hourly pass of THIS run returned after completing over a file whose hourly table already held rows; with no
    /// bound (the rollup has never run on this file, or its pass failed) it does nothing. A failure logs one Warning and
    /// the purge still runs.
    /// </summary>
    private void Compact(DateTime? bound, CancellationToken ct)
    {
        LastCompactBound = bound;
        LastCompaction = null;
        if (bound == null) return;
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            var r = WaitStatsHistoryService.CompactOld(conn, bound.Value, _snapshotIntervalSeconds,
                WaitStatsHistoryService.CompactionTimeBudget, ct);
            LastCompaction = r;
            if (r.Buckets > 0)
                _logger.LogInformation("[ROLLUP] compacted {B} 5-minute wait buckets older than {Bound:o}: {S} rows into {W}, "
                    + "{D} ms of waits under 10 ms per 5 minutes not kept, {T} transaction(s){More}",
                    r.Buckets, bound.Value, r.SourceRows, r.RowsWritten, r.DroppedWaitMs, r.Transactions,
                    r.OutOfTime ? "; the rest at the next run" : "");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Compaction of the raw wait history failed");
        }
    }

    // ── The raw readers' SQL, one text each (F12: WaitHistoryCompactionTests.S14 runs EXPLAIN QUERY PLAN over these). ──

    internal const string MinRawSql = "SELECT MIN(recorded_at) FROM wait_stats_history;";

    // F7: the rollup reads 30 s rows only; a compacted row (covered_seconds set) is never an input, so a re-read of a
    // compacted range writes nothing and the hourly rows keep their bytes (I2).
    internal const string HourlyRollupSql = @"
                    INSERT OR REPLACE INTO wait_stats_hourly
                        (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                    SELECT
                        server_name,
                        strftime('%Y-%m-%dT%H:00:00.0000000Z', recorded_at) AS hour_utc,
                        wait_type,
                        AVG(delta_wait_ms)  AS avg_wait_time_ms,
                        MAX(delta_wait_ms)  AS max_wait_time_ms,
                        COUNT(*)            AS sample_count
                    FROM wait_stats_history
                    WHERE recorded_at >= @from
                      AND recorded_at <  @to
                      AND covered_seconds IS NULL
                    GROUP BY server_name, hour_utc, wait_type;
                ";

    internal const string RawPurgeSql = "DELETE FROM wait_stats_history WHERE recorded_at < @cutoff;";

    /// <summary>Returns rows written, the start of the window the pass covered (UTC), and the compaction bound: that
    /// start when the pass completed and the hourly table held rows when it began, else null (R1).</summary>
    private async Task<(int Rows, DateTime WindowStart, DateTime? CompactBound)> RollupHourlyAsync(DateTime now, CancellationToken ct)
    {
        LastHourlyTransactionCount = 0;

        // Process only completed hours (current hour is excluded — still accumulating).
        var cutoffHour = TruncateToHour(now);
        var cutoffKey = cutoffHour.ToString(HourKeyFormat, System.Globalization.CultureInfo.InvariantCulture);
        var windowStart = cutoffHour.AddHours(-2); // used if the watermark cannot be read

        int rowsWritten = 0;
        DateTime? compactBound = null;
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString).ConfigureAwait(false);

            // (a) The watermark, from the hourly table this service owns (always present).
            string? maxHour;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT MAX(hour_utc) FROM wait_stats_hourly;";
                maxHour = await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            }

            // The oldest raw row (wait_stats_history belongs to WaitStatsHistoryService and may not exist yet:
            // then there is nothing to roll up, and the daily pass still runs from the watermark day).
            string? minRaw;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = MinRawSql;
                try { minRaw = await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string; }
                catch (SqliteException) { minRaw = null; }
            }

            if (maxHour != null)
            {
                // Clamp in the key format: a future-dated row must not push the start past the cutoff.
                var anchor = string.CompareOrdinal(maxHour, cutoffKey) < 0 ? maxHour : cutoffKey;
                try { windowStart = TruncateToHour(ParseUtc(anchor)).AddHours(-2); }
                catch (FormatException) { windowStart = cutoffHour.AddHours(-2); }
            }

            DateTime? oldestRawHour = null;
            if (minRaw != null)
            {
                try { oldestRawHour = TruncateToHour(ParseUtc(minRaw)); }
                catch (FormatException) { oldestRawHour = null; }
            }

            if (maxHour == null)
            {
                // Empty hourly table: start at the oldest raw row.
                if (oldestRawHour == null) return (0, windowStart, null);
                windowStart = oldestRawHour.Value;
            }
            else if (oldestRawHour != null && oldestRawHour.Value > windowStart)
            {
                // Never walk empty days older than the oldest raw row.
                windowStart = oldestRawHour.Value;
            }

            if (minRaw == null) return (0, windowStart, null);

            // (b) One UTC day per transaction.
            for (var start = windowStart; start < cutoffHour;)
            {
                ct.ThrowIfCancellationRequested();
                var end = start.Date.AddDays(1);
                if (end > cutoffHour) end = cutoffHour;

                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = HourlyRollupSql;
                cmd.Parameters.AddWithValue("@from", start.ToString("o"));
                cmd.Parameters.AddWithValue("@to", end.ToString("o"));
                rowsWritten += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                tx.Commit();
                LastHourlyTransactionCount++;
                start = end;
            }
            // R1: every raw row before windowStart was consumed by an earlier pass (the hourly table held rows when this
            // one began), and this pass re-read the rest. An empty hourly table (never rolled up) gives no bound.
            if (maxHour != null) compactBound = windowStart;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Hourly rollup query failed");
        }
        return (rowsWritten, windowStart, compactBound);
    }

    // ── Daily rollup ─────────────────────────────────────────────────────────
    // Re-aggregates, from the hourly table, the days the hourly window touched plus today.

    private async Task<int> RollupDailyAsync(DateTime now, DateTime windowStart, CancellationToken ct)
    {
        // (c) Lower bound = the latest of: the hourly window's first day; the daily retention cutoff; the first
        // day still WHOLE in the hourly table (the hourly purge cuts at now - hourlyRetentionDays, mid-day).
        var today = now.Date;
        var fromDay = windowStart.Date < today ? windowStart.Date : today;
        var retentionDay = now.Date.AddDays(-_dailyRetentionDays);
        if (retentionDay > fromDay) fromDay = retentionDay;
        var hourlyCut = now.AddDays(-_hourlyRetentionDays);
        var firstWholeDay = hourlyCut.TimeOfDay == TimeSpan.Zero ? hourlyCut.Date : hourlyCut.Date.AddDays(1);
        if (firstWholeDay > fromDay) fromDay = firstWholeDay;

        var fromKey = fromDay.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        LastDailyFromDay = fromKey;
        int rowsWritten = 0;
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO wait_stats_daily
                    (server_name, day_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                SELECT
                    server_name,
                    substr(hour_utc, 1, 10) AS day_utc,
                    wait_type,
                    SUM(avg_wait_time_ms * sample_count) / SUM(sample_count) AS avg_wait_time_ms,
                    MAX(max_wait_time_ms)                                     AS max_wait_time_ms,
                    SUM(sample_count)                                         AS sample_count
                FROM wait_stats_hourly
                WHERE hour_utc >= @from
                GROUP BY server_name, day_utc, wait_type;
            ";
            // hour_utc keys sort as strings; the day's first key is "yyyy-MM-ddT00:00:00.0000000Z" > "yyyy-MM-dd".
            cmd.Parameters.AddWithValue("@from", fromKey);
            rowsWritten = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Daily rollup query failed");
        }
        return rowsWritten;
    }

    // ── Retention purge ──────────────────────────────────────────────────────

    private async Task PurgeAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString).ConfigureAwait(false);

            // Each purge is independent: a failure in one (e.g. wait_stats_history is
            // owned by WaitStatsHistoryService and may not exist yet on this connection)
            // must NOT abort the others. Previously a single missing-table exception
            // bubbled to the method-level catch and silently skipped hourly+daily purge
            // entirely — retention then never ran. Fail loud per statement, continue.
            // S28 (lane wait-history-five-minute-sums, gate G1): the raw rows go in one-hour batches, each followed by a
            // WAL checkpoint, within a 20 s budget; the next run resumes. A failure skips only this table, as before.
            var rawDel = 0;
            LastRawPurge = null;
            try
            {
                var raw = WaitStatsHistoryService.PurgeRawInBatches(conn, RawPurgeSql, now.AddDays(-_rawRetentionDays),
                    WaitStatsHistoryService.PurgeTimeBudget, ct);
                LastRawPurge = raw;
                rawDel = raw.Deleted;
                if (!raw.Finished)
                    _logger.LogInformation("[ROLLUP] Raw wait purge stopped after {B} one-hour batch(es) ({Why}); the next run resumes",
                        raw.Batches, raw.OutOfTime ? "time budget spent" : "another connection is reading the file");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct); throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[ROLLUP] Purge of {Table} skipped (continuing with other tables)", "wait_stats_history");
            }

            var hrDel = await PurgeOneAsync(conn, "wait_stats_hourly",
                "DELETE FROM wait_stats_hourly WHERE hour_utc < @cutoff;",
                now.AddDays(-_hourlyRetentionDays).ToString("o"), ct).ConfigureAwait(false);

            var dayDel = await PurgeOneAsync(conn, "wait_stats_daily",
                "DELETE FROM wait_stats_daily WHERE day_utc < @cutoff;",
                now.AddDays(-_dailyRetentionDays).ToString("yyyy-MM-dd"), ct).ConfigureAwait(false);

            if (rawDel + hrDel + dayDel > 0)
                _logger.LogInformation("[ROLLUP] Purged raw={R}, hourly={H}, daily={D} expired rows", rawDel, hrDel, dayDel);

            // R7 (lane resource-history-capture): the CPU history keeps the same three retentions as the wait history.
            var cpuDel = await PurgeOneAsync(conn, "cpu_history",
                "DELETE FROM cpu_history WHERE sample_utc < @cutoff;",
                CpuRingRecord.SecondKey(now.AddDays(-_rawRetentionDays)), ct).ConfigureAwait(false);
            cpuDel += await PurgeOneAsync(conn, "cpu_hourly",
                "DELETE FROM cpu_hourly WHERE hour_utc < @cutoff;",
                CpuRingRecord.SecondKey(now.AddDays(-_hourlyRetentionDays)), ct).ConfigureAwait(false);
            cpuDel += await PurgeOneAsync(conn, "cpu_daily",
                "DELETE FROM cpu_daily WHERE day_utc < @cutoff;",
                CpuRingRecord.DayKey(now.AddDays(-_dailyRetentionDays)), ct).ConfigureAwait(false);
            cpuDel += await PurgeOneAsync(conn, "cpu_ring_mark",
                "DELETE FROM cpu_ring_mark WHERE server_name NOT IN (SELECT server_name FROM cpu_history);",
                "", ct).ConfigureAwait(false);
            if (cpuDel > 0)
                _logger.LogInformation("[ROLLUP] Purged {N} expired CPU history row(s)", cpuDel);

            // Part G (C1-14): own_impact_hourly keeps the store's one hourly retention, beside cpu_hourly's.
            var ownDel = await PurgeOneAsync(conn, "own_impact_hourly",
                "DELETE FROM own_impact_hourly WHERE hour_utc < @cutoff;",
                CpuRingRecord.SecondKey(now.AddDays(-_hourlyRetentionDays)), ct).ConfigureAwait(false);
            if (ownDel > 0)
                _logger.LogInformation("[ROLLUP] Purged {N} expired own impact hour row(s)", ownDel);

            // Step 4c (lane live-timeline-drive-capture-4c): the drive history keeps the same three retentions. A server's
            // state row goes when its drive base, its CPU read time and its status time are ALL older than the raw cutoff
            var driveRawCutoff = CpuRingRecord.SecondKey(now.AddDays(-_rawRetentionDays));
            var driveDel = await PurgeOneAsync(conn, "drive_io_history",
                "DELETE FROM drive_io_history WHERE sampled_utc < @cutoff;", driveRawCutoff, ct).ConfigureAwait(false);
            driveDel += await PurgeOneAsync(conn, "drive_io_hourly",
                "DELETE FROM drive_io_hourly WHERE hour_utc < @cutoff;",
                CpuRingRecord.SecondKey(now.AddDays(-_hourlyRetentionDays)), ct).ConfigureAwait(false);
            driveDel += await PurgeOneAsync(conn, "drive_io_daily",
                "DELETE FROM drive_io_daily WHERE day_utc < @cutoff;",
                CpuRingRecord.DayKey(now.AddDays(-_dailyRetentionDays)), ct).ConfigureAwait(false);
            driveDel += await PurgeOneAsync(conn, "drive_server_state",
                "DELETE FROM drive_server_state WHERE COALESCE(base_server_utc, '') < @cutoff AND COALESCE(cpu_read_utc, '') < @cutoff "
                + "AND COALESCE(status_utc, '') < @cutoff;", driveRawCutoff, ct).ConfigureAwait(false);
            driveDel += await PurgeOneAsync(conn, "drive_file_baseline",
                "DELETE FROM drive_file_baseline WHERE server_name NOT IN (SELECT server_name FROM drive_server_state);",
                "", ct).ConfigureAwait(false);
            driveDel += await PurgeOneAsync(conn, "drive_folder_volume",
                "DELETE FROM drive_folder_volume WHERE server_name NOT IN (SELECT server_name FROM drive_server_state);",
                "", ct).ConfigureAwait(false);
            if (driveDel > 0)
                _logger.LogInformation("[ROLLUP] Purged {N} expired drive history row(s)", driveDel);

            // Reclaim space through the one helper (census GovernanceHistoryPurgeVacuumCensusTests), in guarded batches
            // (D5/F8, lane wait-history-five-minute-sums): this also returns the pages the compaction freed.
            ct.ThrowIfCancellationRequested();
            LastPageReturn = null;
            var pages = SqliteIncrementalVacuum.Run(conn, conn.DataSource, SqliteCipherHelper.FreeDiskBytes);
            LastPageReturn = pages;
            if (pages.Deferred)
                _logger.LogInformation("[ROLLUP] Purge left {Left} free pages in the file ({Why}); the next purge returns them",
                    pages.Left, pages.Stop);
        }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Purge failed");
        }
    }

    /// <summary>
    /// Runs one retention DELETE in isolation. A failure (e.g. the target table is
    /// owned by another service and not yet created) is logged but does not abort
    /// sibling purges. Returns rows deleted, or 0 on failure.
    /// </summary>
    private async Task<int> PurgeOneAsync(
        SqliteConnection conn, string table, string sql, string cutoff, CancellationToken ct)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] Purge of {Table} skipped (continuing with other tables)", table);
            return 0;
        }
    }

    // ── Public query API ─────────────────────────────────────────────────────

    /// <summary>
    /// Returns hourly rollup rows for a server within [fromUtc, toUtc]; the caller filters by wait_type if needed (pass
    /// null for all types). CouldNotRead when the store failed, so a caller can tell "could not read" from "nothing in
    /// range" (critic B3-C6; INV-H2, lane bundle-history-stores-honest, which deleted the folding wrapper
    /// GetHourlyWaitStats). Census: HistoryReadCensusTests. Tests: PerformanceBaselineServiceTests,
    /// HistoryReadCouldNotReadTests.
    /// </summary>
    public HistoryRead<IReadOnlyList<HourlyWaitStat>> TryGetHourlyWaitStats(
        string serverName, DateTime fromUtc, DateTime toUtc, string? waitType = null)
    {
        var rows = new List<HourlyWaitStat>();
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();

            var whereType = waitType != null ? "AND wait_type = @w " : "";
            cmd.CommandText = $@"
                SELECT server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count
                FROM wait_stats_hourly
                WHERE server_name = @s
                  AND hour_utc >= @from
                  AND hour_utc <= @to
                  {whereType}
                ORDER BY hour_utc ASC;
            ";
            cmd.Parameters.AddWithValue("@s", serverName);
            cmd.Parameters.AddWithValue("@from", fromUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@to", toUtc.ToString("o"));
            if (waitType != null) cmd.Parameters.AddWithValue("@w", waitType);

            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                rows.Add(new HourlyWaitStat
                {
                    ServerName = rdr.GetString(0),
                    HourUtc = DateTime.Parse(rdr.GetString(1), null,
                                      System.Globalization.DateTimeStyles.RoundtripKind),
                    WaitType = rdr.GetString(2),
                    AvgWaitMs = rdr.GetDouble(3),
                    MaxWaitMs = rdr.GetDouble(4),
                    SampleCount = rdr.GetInt32(5),
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] GetHourlyWaitStats failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<HourlyWaitStat>>(new List<HourlyWaitStat>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<HourlyWaitStat>>(rows);
    }

    /// <summary>
    /// Returns daily rollup rows for a server within [fromUtc, toUtc]; CouldNotRead when the store failed (INV-H2).
    /// </summary>
    public HistoryRead<IReadOnlyList<DailyWaitStat>> GetDailyWaitStats(
        string serverName, DateTime fromUtc, DateTime toUtc, string? waitType = null)
    {
        var rows = new List<DailyWaitStat>();
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();

            var whereType = waitType != null ? "AND wait_type = @w " : "";
            cmd.CommandText = $@"
                SELECT server_name, day_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count
                FROM wait_stats_daily
                WHERE server_name = @s
                  AND day_utc >= @from
                  AND day_utc <= @to
                  {whereType}
                ORDER BY day_utc ASC;
            ";
            cmd.Parameters.AddWithValue("@s", serverName);
            cmd.Parameters.AddWithValue("@from", fromUtc.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("@to", toUtc.ToString("yyyy-MM-dd"));
            if (waitType != null) cmd.Parameters.AddWithValue("@w", waitType);

            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                rows.Add(new DailyWaitStat
                {
                    ServerName = rdr.GetString(0),
                    DayUtc = DateTime.Parse(rdr.GetString(1) + "T00:00:00Z", null,
                                      System.Globalization.DateTimeStyles.RoundtripKind),
                    WaitType = rdr.GetString(2),
                    AvgWaitMs = rdr.GetDouble(3),
                    MaxWaitMs = rdr.GetDouble(4),
                    SampleCount = rdr.GetInt32(5),
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] GetDailyWaitStats failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<DailyWaitStat>>(new List<DailyWaitStat>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<DailyWaitStat>>(rows);
    }

    /// <summary>
    /// Returns distinct wait types present in hourly rollup for a server.
    /// Used by the Trends UI to populate the filter dropdown. CouldNotRead when the store failed (INV-H2).
    /// </summary>
    public HistoryRead<IReadOnlyList<string>> GetKnownWaitTypes(string serverName)
    {
        var types = new List<string>();
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT wait_type FROM wait_stats_hourly
                WHERE server_name = @s
                ORDER BY wait_type;
            ";
            cmd.Parameters.AddWithValue("@s", serverName);
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) types.Add(rdr.GetString(0));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ROLLUP] GetKnownWaitTypes failed for {Server}", serverName);
            return HistoryRead.Failed<IReadOnlyList<string>>(new List<string>(), ex);
        }
        return HistoryRead.Read<IReadOnlyList<string>>(types);
    }

    public void Dispose() => _rollupTimer?.Dispose();
}
